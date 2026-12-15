using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Classification;

/// <summary>The score a permutation-importance pass measures.</summary>
public enum PermutationMetric
{
    /// <summary>Top-1 accuracy over the labelled corpus. The default.</summary>
    Accuracy = 0,

    /// <summary>Unweighted mean of per-category F1 over the categories present in the corpus.</summary>
    MacroF1 = 1,
}

/// <summary>How much one term's presence contributes to a classifier's score.</summary>
/// <param name="Term">The normalized term, as the tokenizer produced it.</param>
/// <param name="DocumentFrequency">Documents in the corpus carrying the term.</param>
/// <param name="Importance">Baseline score minus the mean score with the term's presence permuted.</param>
/// <param name="PermutedScore">The mean score over the permutations, for the reader who wants the two numbers.</param>
public sealed record TermImportance(
    string Term,
    int DocumentFrequency,
    double Importance,
    double PermutedScore);

/// <summary>The outcome of one permutation-importance pass.</summary>
/// <param name="Baseline">The model's score on the unperturbed corpus.</param>
/// <param name="Metric">The metric that was measured.</param>
/// <param name="Repeats">Permutations per term.</param>
/// <param name="Seed">The seed that fixes the permutations.</param>
/// <param name="Terms">Per-term results, by decreasing importance then term order.</param>
public sealed record PermutationImportanceReport(
    double Baseline,
    PermutationMetric Metric,
    int Repeats,
    int Seed,
    IReadOnlyList<TermImportance> Terms);

/// <summary>Options for <see cref="PermutationImportance.Compute"/>.</summary>
public sealed record PermutationImportanceOptions
{
    /// <summary>
    /// The tokenizer the model was trained with. Null uses a default <see cref="Tokenizer"/>, which
    /// is the right choice only for a model that also uses one.
    /// </summary>
    /// <remarks>
    /// A model does not expose its tokenizer, so this cannot be inferred. Stemming, a stop-word
    /// list or a custom normalizer changes what a term is, and a pass run in a different space
    /// measures a different model.
    /// </remarks>
    public ITokenizer? Tokenizer { get; init; }

    /// <summary>
    /// Terms to test. Null or an empty list selects the most frequent terms automatically, up to
    /// <see cref="MaxTerms"/>; an explicit list is measured as given.
    /// </summary>
    public IReadOnlyList<string>? Terms { get; init; }

    /// <summary>How many terms the automatic selection tests. Default: <c>20</c>.</summary>
    public int MaxTerms { get; init; } = 20;

    /// <summary>Permutations per term. Default: <c>5</c>.</summary>
    public int Repeats { get; init; } = 5;

    /// <summary>Fixed seed, so the report is reproducible. Default: <c>7</c>.</summary>
    public int Seed { get; init; } = 7;

    /// <summary>Which score to measure. Default: <see cref="PermutationMetric.Accuracy"/>.</summary>
    public PermutationMetric Metric { get; init; } = PermutationMetric.Accuracy;
}

/// <summary>
/// Measures how much a trained text classifier relies on each term, by permuting the term's
/// presence across the corpus and watching the score fall.
/// </summary>
/// <remarks>
/// <para>
/// Permutation importance (Breiman, 2001) answers a question a coefficient list does not: a
/// coefficient says what the model <b>is</b>, this says what the model <b>uses</b>. It is
/// model-agnostic on purpose, so the same pass covers Naive Bayes, the linear model, a tree, a
/// forest and a blend — the models that have no per-term weight at all.
/// </para>
/// <para>
/// The perturbation is a permutation, not a deletion: for a term carried by <c>df</c> documents,
/// a permutation moves those <c>df</c> presences to another set of documents, so the corpus keeps
/// its document frequency and the term's total weight. A deletion would also change the
/// denominator of every score that depends on length or vocabulary size, and the drop would then
/// mix importance with corpus size.
/// </para>
/// <para>
/// A permuted document is rebuilt from its token stream, with the term removed or appended, so the
/// model sees exactly the intended tokens and nothing else — punctuation is not preserved. A
/// tokenizer whose normalization is not idempotent (a stemmer that stems its own output
/// differently) is therefore measured together with the model; the default tokenizer is idempotent.
/// </para>
/// <para>
/// Cost is <c>terms × repeats</c> full prediction passes over the corpus, plus one baseline pass.
/// Only the documents whose presence actually changed are rebuilt and re-predicted, so a term in
/// a tenth of the corpus costs about a fifth of a pass per repeat.
/// </para>
/// <para>
/// A term carried by every document (or by none) cannot be permuted: its importance is exactly
/// <c>0</c>, which means "this pass could not test it", not "the model ignores it". The automatic
/// selection skips those terms for that reason; an explicit <see cref="PermutationImportanceOptions.Terms"/>
/// list reports them.
/// </para>
/// </remarks>
public static class PermutationImportance
{
    /// <summary>
    /// Measures the importance of the selected terms for an already trained model.
    /// </summary>
    /// <param name="model">The trained classifier; this method neither trains nor mutates it.</param>
    /// <param name="documents">Labelled corpus; every document needs a non-empty <see cref="SearchDocument.Category"/>.</param>
    /// <param name="options">Tokenizer, term selection, repeats, seed and metric; null uses the defaults.</param>
    /// <returns>Per-term importances, ordered by decreasing importance.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">
    /// The corpus is empty, a document is null or unlabelled, or a selected term is null or empty.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">A repeat or term count is below one.</exception>
    public static PermutationImportanceReport Compute(
        ITextClassifier model,
        IReadOnlyList<SearchDocument> documents,
        PermutationImportanceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(documents);

        options ??= new PermutationImportanceOptions();
        Validate(documents, options);

        ITokenizer tokenizer = options.Tokenizer ?? new Tokenizer();
        (string[][] tokens, string[] originals, string[] actual) = Read(documents, tokenizer);

        IReadOnlyList<string> candidates = SelectTerms(options, tokens, documents.Count);
        double baseline = Score(model, originals, actual, options.Metric);

        var random = new Random(options.Seed); // NOSONAR:S2245 (fixed seed: the report is reproducible)
        var results = new List<TermImportance>(candidates.Count);

        foreach (string term in candidates)
        {
            bool[] carries = Carries(tokens, term);
            int documentFrequency = carries.Count(carried => carried);
            double permuted = Permute(
                model,
                term,
                tokens,
                originals,
                actual,
                carries,
                options,
                random);

            results.Add(new TermImportance(term, documentFrequency, baseline - permuted, permuted));
        }

        return new PermutationImportanceReport(
            baseline,
            options.Metric,
            options.Repeats,
            options.Seed,
            results
                .OrderByDescending(result => result.Importance)
                .ThenBy(result => result.Term, StringComparer.Ordinal)
                .ToArray());
    }

    private static void Validate(
        IReadOnlyList<SearchDocument> documents,
        PermutationImportanceOptions options)
    {
        if (documents.Count == 0)
            throw new ArgumentException("The corpus is empty.", nameof(documents));

        if (options.Repeats < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "At least one repeat is required.");

        if (options.MaxTerms < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxTerms must be at least 1.");

        if (options.Terms is { } terms)
        {
            foreach (string term in terms)
            {
                if (string.IsNullOrEmpty(term))
                    throw new ArgumentException("The term list contains a null or empty term.", nameof(options));
            }
        }

        foreach (SearchDocument document in documents)
        {
            ArgumentNullException.ThrowIfNull(document, nameof(documents));

            if (string.IsNullOrEmpty(document.Category))
                throw new ArgumentException($"Document '{document.Id}' has no category.", nameof(documents));
        }
    }

    private static (string[][] Tokens, string[] Originals, string[] Actual) Read(
        IReadOnlyList<SearchDocument> documents,
        ITokenizer tokenizer)
    {
        var tokens = new string[documents.Count][];
        var originals = new string[documents.Count];
        var actual = new string[documents.Count];

        for (int i = 0; i < documents.Count; i++)
        {
            tokens[i] = tokenizer.Tokenize(documents[i].Text).ToArray();
            originals[i] = documents[i].Text;
            actual[i] = documents[i].Category!;
        }

        return (tokens, originals, actual);
    }

    private static IReadOnlyList<string> SelectTerms(
        PermutationImportanceOptions options,
        string[][] tokens,
        int documentCount)
    {
        if (options.Terms is { Count: > 0 } explicitTerms)
            return explicitTerms.Distinct(StringComparer.Ordinal).ToArray();

        var documentFrequency = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (string[] documentTokens in tokens)
        {
            foreach (string term in documentTokens.Distinct(StringComparer.Ordinal))
                documentFrequency[term] = documentFrequency.GetValueOrDefault(term) + 1;
        }

        // A term in every document has nothing to permute to; offering it as "importance 0" would
        // read as a finding about the model rather than about the corpus.
        return documentFrequency
            .Where(entry => entry.Value < documentCount)
            .OrderByDescending(entry => entry.Value)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Take(options.MaxTerms)
            .Select(entry => entry.Key)
            .ToArray();
    }

    private static bool[] Carries(string[][] tokens, string term)
    {
        var carries = new bool[tokens.Length];

        for (int i = 0; i < tokens.Length; i++)
            carries[i] = Array.IndexOf(tokens[i], term) >= 0;

        return carries;
    }

    private static double Permute(
        ITextClassifier model,
        string term,
        string[][] tokens,
        string[] originals,
        string[] actual,
        bool[] carries,
        PermutationImportanceOptions options,
        Random random)
    {
        var present = new bool[carries.Length];
        double total = 0;

        for (int repeat = 0; repeat < options.Repeats; repeat++)
        {
            Array.Copy(carries, present, carries.Length);
            Shuffle(present, random);

            var texts = new string[originals.Length];

            for (int i = 0; i < texts.Length; i++)
            {
                if (present[i] == carries[i])
                {
                    texts[i] = originals[i];
                    continue;
                }

                texts[i] = present[i]
                    ? Append(originals[i], term)
                    : Remove(tokens[i], term);
            }

            total += Score(model, texts, actual, options.Metric);
        }

        return total / options.Repeats;
    }

    private static string Append(string text, string term) =>
        text.Length == 0 ? term : string.Concat(text, " ", term);

    private static string Remove(string[] tokens, string term) =>
        string.Join(' ', tokens.Where(token => !string.Equals(token, term, StringComparison.Ordinal)));

    private static double Score(
        ITextClassifier model,
        IReadOnlyList<string> texts,
        IReadOnlyList<string> actual,
        PermutationMetric metric)
    {
        var predicted = new string?[texts.Count];

        for (int i = 0; i < texts.Count; i++)
            predicted[i] = model.PredictBest(texts[i]);

        return metric == PermutationMetric.MacroF1
            ? ClassificationMetrics.MacroF1(actual, predicted)
            : ClassificationMetrics.Accuracy(actual, predicted);
    }

    private static void Shuffle(bool[] values, Random random)
    {
        for (int i = values.Length - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }
    }
}
