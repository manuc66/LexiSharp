using System.IO;

using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Classification;

/// <summary>
/// Multinomial Naive Bayes trained on labelled documents.
/// </summary>
/// <remarks>
/// Model parameters: class priors and per-class term probabilities
    /// <c>P(t | c) = (count(c, t) + 1) / (size(c) + |V|)</c> — i.e. Laplace (add-1)
    /// smoothing over the shared training vocabulary. Documents without a
    /// <see cref="SearchDocument.Category"/> are ignored during training.
    /// <para>
    /// The behavior is tunable through <see cref="NaiveBayesOptions"/>: a softmax
    /// <c>temperature</c> that sharpens or flattens the posterior, an <see cref="IdfMode"/> that
    /// discounts corpus-wide vocabulary, an <see cref="NaiveBayesOptions.Alpha"/> smoothing
    /// coefficient (optionally applied to the priors), a mode that skips out-of-vocabulary
    /// query tokens instead of letting Laplace smoothing penalize them, and a
    /// <see cref="NaiveBayesOptions.Complement"/> mode that learns each class from its
    /// complement — use it when the training classes are severely imbalanced.
    /// </para>
/// </remarks>
/// <remarks>
/// Categories with equal probability are ordered by category name, so the output of
/// <see cref="Predict(string, int, IReadOnlySet{string})"/> is deterministic for a given model.
/// </remarks>
/// <remarks>
/// Two optional capabilities sit on top of retraining, and they are deliberately different things.
/// <see cref="Learn"/> and <see cref="Unlearn"/> move the corpus itself: a model fed one document at
/// a time is indistinguishable from one trained on the whole corpus at once, under every options
/// setting, because <c>Train</c> and <c>Learn</c> write through the same code path. See
/// <see cref="IIncrementalTextClassifier"/>.
/// <para/>
/// <see cref="Reinforce"/> and <see cref="Unreinforce"/> instead record user feedback in a ledger
/// beside those counts, never in them, weighted and signed so that a user can say "this is that
/// category", "this is not", or change their mind, with no retrain. Keeping the two apart is what
/// makes cancelling feedback exact and keeps the corpus model reachable only through
/// <see cref="Train"/>, <see cref="Learn"/> and <see cref="Unlearn"/>. See
/// <see cref="IReinforceableTextClassifier"/> for the contract, and
/// <see cref="SynchronizedTextClassifier"/> for the opt-in synchronization to use when mutation and
/// prediction genuinely overlap.
/// </remarks>
/// <remarks>
/// <para>
/// A prediction is always available, never earned: <see cref="Predict(string, int,
/// IReadOnlySet{string})"/> returns a distribution over classes whether or not the input says
/// anything about them, so text sharing no token with the training vocabulary is still classified
/// and the figure it returns is the class prior or the Laplace artifact, not a probability of
/// relevance. <see cref="NaiveBayesOptions.AbstainWithoutVocabularyOverlap"/> makes it return
/// nothing instead, and <see cref="HasAnyVocabularyOverlap(string)"/> reports the condition
/// directly for a caller whose fallback is not "nothing".
/// </para>
/// <para>
/// The three surfaces are deliberately separable: the corpus (<see cref="Train"/>,
/// <see cref="Learn"/>, <see cref="Unlearn"/>), the ledger (<see cref="Reinforce"/>,
/// <see cref="Unreinforce"/>, <see cref="ForgetReinforcement"/>), and the decision to answer at
/// all. Each can be used without the others.
/// </para>
/// </remarks>
public sealed class NaiveBayesClassifier
    : IWeightedPredictor, IIncrementalTextClassifier, IReinforceableTextClassifier,
      IExplainableTextClassifier, ITermWeightedClassifier
{
    private readonly ITokenizer _tokenizer;
    private readonly NaiveBayesOptions _options;

    private readonly Dictionary<string, int> _classDocumentCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _classTokenCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, int>> _termCountsByClass = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _globalTermCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _termDocumentFrequencies = new(StringComparer.Ordinal);

    // Category -> term -> signed mass. Deliberately kept apart from the counts above: Train is the
    // only writer of the corpus model, which is what makes Unreinforce an exact inverse and
    // ForgetReinforcement a clean reset rather than a reconstruction.
    private readonly Dictionary<string, Dictionary<string, double>> _reinforcementByClass = new(StringComparer.Ordinal);

    private int _documentCount;
    private int _totalTokenCount;
    private int _classCount;
    private int _vocabularySize;

    // Per-class document frequencies: how many training documents of each class contain each term.
    // Used by the class-specific (Bernoulli-style) variant.
    private readonly Dictionary<string, Dictionary<string, int>> _termDocumentCountsByClass =
        new(StringComparer.Ordinal);

    // Class-specific Naive Bayes (XNB-style): the terms retained for each class.
    private readonly Dictionary<string, HashSet<string>> _selectedTermsByClass =
        new(StringComparer.Ordinal);
    /// <param name="tokenizer">Tokenizer used both at training and prediction time (default: <see cref="Tokenizer.Default"/>).</param>
    /// <param name="options">Tunable knobs; when null, <see cref="NaiveBayesOptions.Default"/> (classic behavior) applies.</param>
    public NaiveBayesClassifier(ITokenizer? tokenizer = null, NaiveBayesOptions? options = null)
    {
        _tokenizer = tokenizer ?? Tokenizer.Default;
        _options = options ?? NaiveBayesOptions.Default;

        if (!_options.IsValid)
            throw new ArgumentException("Temperature must be a finite number greater than 0.", nameof(options));
    }

    /// <inheritdoc />
    public void Train(IEnumerable<SearchDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);

        ResetModel();

        foreach (var document in documents)
            Accumulate(document);

        if (_options.ClassSpecific)
            RecomputeSelection();
    }

    /// <inheritdoc />
    public void Learn(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        Accumulate(document);

        if (_options.ClassSpecific)
            RecomputeSelection();
    }

    /// <inheritdoc />
    public void Unlearn(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (string.IsNullOrEmpty(document.Category))
            return;

        // Same guard as Train: a category the model does not hold has no counts to subtract from,
        // and inventing one here is how a stray call would leave a phantom label behind.
        if (!_termCountsByClass.TryGetValue(document.Category, out var classTerms))
            return;

        // document.Category is non-empty here, checked above.
        Decumulate(document.Category, document.Text, classTerms);

        if (_options.ClassSpecific)
            RecomputeSelection();
    }

    private void ResetModel()
    {
        _classDocumentCounts.Clear();
        _classTokenCounts.Clear();
        _termCountsByClass.Clear();
        _globalTermCounts.Clear();
        _termDocumentFrequencies.Clear();
        _selectedTermsByClass.Clear();
        _termDocumentCountsByClass.Clear();
        _documentCount = 0;
        _totalTokenCount = 0;
        _classCount = 0;
        _vocabularySize = 0;
    }

    /// <summary>
    /// Adds one document to the corpus counts. This is the only place the per-class term counts,
    /// the corpus-wide counts, the document frequencies and the priors are written, and
    /// <see cref="Train"/> and <see cref="Learn"/> both go through it — which is what makes learning
    /// one document at a time identical to training on the whole corpus, rather than merely close.
    /// </summary>
    private void Accumulate(SearchDocument document)
    {
        if (string.IsNullOrEmpty(document.Category))
            return;

        string category = document.Category;

        if (!_termCountsByClass.TryGetValue(category, out var classTerms))
        {
            classTerms = new Dictionary<string, int>(StringComparer.Ordinal);
            _termCountsByClass[category] = classTerms;
            _classCount++;
        }

        _classDocumentCounts.TryGetValue(category, out int documentCount);
        _classDocumentCounts[category] = documentCount + 1;
        _documentCount++;

        var documentTerms = new HashSet<string>(StringComparer.Ordinal);

        foreach (var term in _tokenizer.Tokenize(document.Text))
        {
            classTerms.TryGetValue(term, out int termCount);
            classTerms[term] = termCount + 1;

            _globalTermCounts.TryGetValue(term, out int globalTermCount);
            _globalTermCounts[term] = globalTermCount + 1;
            _totalTokenCount++;

            _classTokenCounts.TryGetValue(category, out int classTokenCount);
            _classTokenCounts[category] = classTokenCount + 1;

            if (documentTerms.Add(term))
            {
                _termDocumentFrequencies.TryGetValue(term, out int docFrequency);
                _termDocumentFrequencies[term] = docFrequency + 1;
            }
        }

        // Derived from the counts rather than tracked separately, so it cannot drift out of step the
        // way an independent counter would.
        _vocabularySize = _globalTermCounts.Count;

        if (!_termDocumentCountsByClass.TryGetValue(category, out var classDocTerms))
        {
            classDocTerms = new Dictionary<string, int>(StringComparer.Ordinal);
            _termDocumentCountsByClass[category] = classDocTerms;
        }

        foreach (string term in documentTerms)
        {
            classDocTerms.TryGetValue(term, out int df);
            classDocTerms[term] = df + 1;
        }
    }

    /// <summary>
    /// The exact inverse of <see cref="Accumulate"/> for one document, on a category already known
    /// to exist.
    /// </summary>
    /// <remarks>
    /// Two invariants are restored unconditionally rather than conditionally, because they describe
    /// the document count and not its content: the class loses a document, and the corpus loses one.
    /// A text whose terms are absent from the class therefore still costs the class a document of
    /// prior. That is the documented arithmetic contract, and it is what makes this the exact inverse
    /// of <see cref="Learn"/> for the case that matters — a document that really was learned.
    /// </remarks>
    private void Decumulate(string category, string text, Dictionary<string, int> classTerms)
    {
        var documentTerms = new HashSet<string>(StringComparer.Ordinal);

        foreach (var term in _tokenizer.Tokenize(text))
        {
            // A term this class never counted is not this class's to subtract: it may well belong to
            // another class, where its corpus-wide count is still owed.
            if (!classTerms.TryGetValue(term, out int termCount) || termCount <= 0)
                continue;

            if (termCount <= 1)
                classTerms.Remove(term);
            else
                classTerms[term] = termCount - 1;

            _totalTokenCount--;

            _classTokenCounts.TryGetValue(category, out int classTokenCount);
            _classTokenCounts[category] = classTokenCount - 1;

            if (_globalTermCounts.TryGetValue(term, out int globalTermCount))
            {
                if (globalTermCount <= 1)
                    _globalTermCounts.Remove(term);
                else
                    _globalTermCounts[term] = globalTermCount - 1;
            }

            // Once per distinct term, mirroring how Accumulate raised it.
            if (documentTerms.Add(term) &&
                _termDocumentFrequencies.TryGetValue(term, out int documentFrequency))
            {
                if (documentFrequency <= 1)
                    _termDocumentFrequencies.Remove(term);
                else
                    _termDocumentFrequencies[term] = documentFrequency - 1;
            }
        }

        if (_termDocumentCountsByClass.TryGetValue(category, out var classDocTerms))
        {
            foreach (string term in documentTerms)
            {
                if (classDocTerms.TryGetValue(term, out int df))
                {
                    if (df <= 1)
                        classDocTerms.Remove(term);
                    else
                        classDocTerms[term] = df - 1;
                }
            }

            if (classDocTerms.Count == 0)
                _termDocumentCountsByClass.Remove(category);
        }

        if (_classDocumentCounts.TryGetValue(category, out int documents))
        {
            if (documents <= 1)
            {
                // The last document of this class: retire it entirely, rather than leave behind the
                // zero-count entries a fresh Train over the remaining corpus would never produce.
                _classDocumentCounts.Remove(category);
                _classTokenCounts.Remove(category);
                _termCountsByClass.Remove(category);
                _classCount--;
            }
            else
            {
                _classDocumentCounts[category] = documents - 1;
            }
        }

        if (_documentCount > 0)
            _documentCount--;

        _vocabularySize = _globalTermCounts.Count;
    }

    /// <inheritdoc />
    public void Reinforce(string text, string category, double weight = 1.0) =>
        AdjustReinforcement(text, category, weight, add: true);

    /// <inheritdoc />
    public void Unreinforce(string text, string category, double weight = 1.0) =>
        AdjustReinforcement(text, category, weight, add: false);

    /// <inheritdoc />
    public void ForgetReinforcement() => _reinforcementByClass.Clear();

    /// <summary>
    /// Moves <paramref name="weight"/> units of evidence for every distinct term of
    /// <paramref name="text"/> in or out of the ledger entry for <paramref name="category"/>.
    /// </summary>
    /// <param name="add">
    /// True to reinforce, false to unreinforce — which is the same as reinforcing by
    /// <c>-weight</c>, because the ledger is additive and keeps no history.
    /// </param>
    /// <param name="text">The text the feedback is about.</param>
    /// <param name="category">The category whose ledger entry is adjusted.</param>
    /// <param name="weight">Signed strength; validated here so the reported parameter name matches the public one.</param>
    private void AdjustReinforcement(string text, string category, double weight, bool add)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (double.IsNaN(weight) || double.IsInfinity(weight))
            throw new ArgumentOutOfRangeException(
                nameof(weight), weight, "Reinforcement weight must be a finite number.");

        double massChange = add ? weight : -weight;

        if (massChange == 0 || string.IsNullOrEmpty(category))
            return;

        // The label set is the corpus's. A category that was never trained has neither a prior nor
        // a class-conditional distribution, so there is nothing here for evidence to adjust.
        if (!_termCountsByClass.ContainsKey(category))
            return;

        if (!_reinforcementByClass.TryGetValue(category, out var ledger))
        {
            ledger = new Dictionary<string, double>(StringComparer.Ordinal);
            _reinforcementByClass[category] = ledger;
        }

        // Distinct terms only: a user repeating a word in a search box is not asserting it twice,
        // and letting repetition scale the correction would make the weight parameter redundant.
        var counted = new HashSet<string>(StringComparer.Ordinal);

        foreach (string term in _tokenizer.Tokenize(text))
        {
            if (!counted.Add(term))
                continue;

            ledger.TryGetValue(term, out double mass);
            mass += massChange;

            // Pruning at zero is what makes a cancelled reinforcement indistinguishable from one
            // that never happened, right down to the scoring path, which pays for the ledger only
            // while the ledger holds something.
            if (mass == 0)
                ledger.Remove(term);
            else
                ledger[term] = mass;
        }

        if (ledger.Count == 0)
            _reinforcementByClass.Remove(category);
    }

    /// <summary>
    /// The terms retained for <paramref name="category"/> when <see cref="NaiveBayesOptions.ClassSpecific"/>
    /// is enabled; an empty set otherwise or for an unknown/untrained category. Exposed for
    /// explainability and tests.
    /// </summary>
    public IReadOnlySet<string> SelectedTerms(string category)
    {
        if (string.IsNullOrEmpty(category))
            return new HashSet<string>(StringComparer.Ordinal);

        return _selectedTermsByClass.TryGetValue(category, out var selected)
            ? new HashSet<string>(selected, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// All retained term sets, keyed by category, when <see cref="NaiveBayesOptions.ClassSpecific"/>
    /// is enabled; empty otherwise.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> SelectedTermsByClass =>
        _selectedTermsByClass.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlySet<string>)new HashSet<string>(pair.Value, StringComparer.Ordinal),
            StringComparer.Ordinal);

    /// <summary>
    /// Recomputes the per-class term sets from the current counts. Called after every structural
    /// change to the corpus when <see cref="NaiveBayesOptions.ClassSpecific"/> is enabled.
    /// </summary>
    private void RecomputeSelection()
    {
        _selectedTermsByClass.Clear();

        if (!_options.ClassSpecific || _classCount == 0)
            return;

        double threshold = _options.ClassSpecificThreshold;

        foreach (var category in _termCountsByClass.Keys)
        {
            int docCount = _classDocumentCounts.TryGetValue(category, out int dc) ? dc : 0;
            var classDocTerms = _termDocumentCountsByClass.TryGetValue(category, out var cdt)
                ? cdt
                : new Dictionary<string, int>(StringComparer.Ordinal);

            var selected = new HashSet<string>(StringComparer.Ordinal);

            string? bestTerm = null;
            double bestScore = double.NegativeInfinity;

            // Candidate terms: those that appear in at least one document of this class. Walk them
            // in ordinal order rather than dictionary insertion order: the fallback best term and
            // the selected set's iteration order (which the scoring loop sums over, so it decides
            // floating-point rounding and exact-tie ranking) must not depend on whether the model
            // was trained in one batch or learned document by document.
            foreach (string term in classDocTerms.Keys.Order(StringComparer.Ordinal))
            {
                int dfInClass = classDocTerms[term];
                if (dfInClass <= 0)
                    continue;

                int globalDf = _termDocumentFrequencies.TryGetValue(term, out int gdf) ? gdf : 0;
                int dfInComplement = globalDf - dfInClass;

                double pInClass = (dfInClass + _options.Alpha)
                    / (docCount + (2.0 * _options.Alpha));
                double complementDocs = _documentCount - docCount;
                double pInComplement = complementDocs > 0
                    ? (dfInComplement + _options.Alpha) / (complementDocs + (2.0 * _options.Alpha))
                    : _options.Alpha / (2.0 * _options.Alpha);

                double score = Math.Abs(Math.Log(pInClass / pInComplement));

                if (score > bestScore
                    || (score == bestScore && // NOSONAR:S1244 (tie-break on an exact score tie)
                        (bestTerm is null || string.CompareOrdinal(term, bestTerm) < 0)))
                {
                    bestScore = score;
                    bestTerm = term;
                }

                if (score >= threshold)
                    selected.Add(term);
            }

            if (selected.Count == 0 && bestTerm is not null)
                selected.Add(bestTerm);

            _selectedTermsByClass[category] = selected;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ClassificationResult> Predict(
        string text,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (limit <= 0 || _classCount == 0)
            return Array.Empty<ClassificationResult>();

        IReadOnlyList<string> rawTokens = _tokenizer.Tokenize(text);

        if (_options.AbstainWithoutVocabularyOverlap && !HasAnyVocabularyOverlap(rawTokens))
            return Array.Empty<ClassificationResult>();

        return PredictCore(weightedTokens: null, rawTokens, limit, excludedCategories);
    }

    /// <inheritdoc />
    /// <remarks>
    /// When <see cref="NaiveBayesOptions.AbstainWithoutVocabularyOverlap"/> is set and no token
    /// here is in the training vocabulary, the result is empty rather than a prior-driven answer.
    /// </remarks>
    public IReadOnlyList<ClassificationResult> Predict(
        IEnumerable<WeightedToken> tokens,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);

        if (limit <= 0 || _classCount == 0)
            return Array.Empty<ClassificationResult>();

        var materialized = tokens as IReadOnlyList<WeightedToken> ?? tokens.ToList();

        if (_options.AbstainWithoutVocabularyOverlap && !HasAnyVocabularyOverlap(materialized))
            return Array.Empty<ClassificationResult>();

        return PredictCore(materialized, plainTokens: null, limit, excludedCategories);
    }

    /// <inheritdoc />
    public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (_classCount == 0)
            return null;

        IReadOnlyList<string> tokens = _tokenizer.Tokenize(text);

        if (_options.AbstainWithoutVocabularyOverlap && !HasAnyVocabularyOverlap(tokens))
            return null;

        var query = ResolveQueryTerms(weightedTokens: null, tokens);
        string? best = null;
        double bestScore = double.NegativeInfinity;

        foreach (var pair in _termCountsByClass)
        {
            if (excludedCategories is not null && excludedCategories.Contains(pair.Key))
                continue;

            double score = LogProbability(pair.Key, pair.Value, query);

            if (best is null ||
                score > bestScore ||
                (score == bestScore && string.CompareOrdinal(pair.Key, best) < 0)) // NOSONAR:S1244 (tie-break on an exact score tie)
            {
                best = pair.Key;
                bestScore = score;
            }
        }

        return best;
    }

    private bool HasAnyVocabularyOverlap(IReadOnlyList<string> tokens)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            if (IsVocabularyTerm(tokens[i]))
                return true;
        }

        return false;
    }

    /// <inheritdoc />
    public double TermWeight(string category, string term)
    {
        ArgumentNullException.ThrowIfNull(category);
        ArgumentNullException.ThrowIfNull(term);

        if (!_termCountsByClass.TryGetValue(category, out Dictionary<string, int>? classTerms))
        {
            return 0;
        }

        int count = classTerms.TryGetValue(term, out int value) ? value : 0;
        int total = _classTokenCounts.TryGetValue(category, out int classTokenCount) ? classTokenCount : 0;

        if (total == 0)
        {
            return 0;
        }

        return count / (double)total;
    }

    /// <inheritdoc />
    public ClassificationExplanation? Explain(
        string text,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        IReadOnlyList<ClassificationResult> results = Predict(text, limit, excludedCategories);

        if (results.Count == 0 && _classCount == 0)
            return null;

        IReadOnlyList<string> tokens = _tokenizer.Tokenize(text);
        var termContributions = new List<TermContribution>(tokens.Count);

        foreach (string token in tokens.Distinct(StringComparer.Ordinal))
        {
            termContributions.Add(new TermContribution(
                token,
                TermFrequency: 0,
                DocumentFrequency: _termDocumentFrequencies.TryGetValue(token, out int df) ? df : 0,
                InverseDocumentFrequency: 0,
                Score: 0));
        }

        return new ClassificationExplanation(
            results,
            new[] { new LaneContribution("NaiveBayes", 1.0, results) },
            termContributions);
    }

    /// <summary>
    /// Whether <paramref name="text"/> shares at least one token with the vocabulary this model
    /// was trained on.
    /// </summary>
    /// <remarks>
    /// This is the guard <see cref="NaiveBayesOptions.AbstainWithoutVocabularyOverlap"/> applies.
    /// Reach for it when a prediction should decline rather than guess but the fallback is not
    /// "nothing": call it first, and decide.
    /// <para>
    /// A token counts as in-vocabulary when at least one training document carried it, on the
    /// tokenizer this model uses — the same tokenization <see cref="Predict(string, int,
    /// IReadOnlySet{string})"/> performs, so the two agree. Text that tokenizes to nothing (empty
    /// string, whitespace, punctuation only) has no overlap and returns <c>false</c>, which is
    /// the intent: there is nothing here for the model to have seen.
    /// </para>
    /// <para>
    /// An untrained model returns <c>false</c> for every input, because it has no vocabulary.
    /// </para>
    /// <para>
    /// Reinforced terms count as vocabulary, though the training corpus never carried them.
    /// <see cref="Reinforce"/> writes to a ledger rather than to the corpus counts, and a term the
    /// corpus never saw still contributes its evidence at full weight there — a user asserting
    /// "this text means that category" outranks whatever the corpus happened to contain. Treating
    /// such a term as unseen would let this abstain on the one input the user explicitly taught the
    /// model about. The check is skipped entirely when nothing has been reinforced, which is the
    /// usual state and costs one count test.
    /// </para>
    /// </remarks>
    /// <param name="text">Raw text; tokenized internally with this model's tokenizer.</param>
    public bool HasAnyVocabularyOverlap(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        foreach (string token in _tokenizer.Tokenize(text))
        {
            if (IsVocabularyTerm(token))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="tokens"/> shares at least one token with the vocabulary this model
    /// was trained on.
    /// </summary>
    /// <remarks>
    /// Weight is not consulted: a token at any weight still counts as overlap, because the
    /// question is whether the model has seen the word, not how much the caller trusts it.
    /// </remarks>
    /// <param name="tokens">Tokens, already in the tokenizer's normalized form.</param>
    public bool HasAnyVocabularyOverlap(IEnumerable<WeightedToken> tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);

        foreach (var token in tokens)
        {
            if (IsVocabularyTerm(token.Token))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="text"/> shares at least one token with the vocabulary learned for
    /// <paramref name="category"/>.
    /// </summary>
    public bool HasVocabularyOverlap(string text, string category)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(category);

        if (!_termCountsByClass.TryGetValue(category, out Dictionary<string, int>? classTerms))
            return false;

        foreach (string token in _tokenizer.Tokenize(text))
        {
            if (classTerms.ContainsKey(token))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns the categories, among those learned, that share at least one token with
    /// <paramref name="text"/>.
    /// </summary>
    public IReadOnlyList<string> CategoriesWithVocabularyOverlap(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var tokens = new HashSet<string>(_tokenizer.Tokenize(text), StringComparer.Ordinal);
        var result = new List<string>();

        foreach (var (category, classTerms) in _termCountsByClass)
        {
            if (classTerms.Keys.Any(tokens.Contains))
                result.Add(category);
        }

        result.Sort(StringComparer.Ordinal);
        return result;
    }

    /// <summary>Writes the trained state; the caller writes the envelope.</summary>
    internal void WriteState(BinaryWriter writer)
    {
        // Options.
        writer.Write(_options.Temperature);
        writer.Write((int)_options.IdfMode);
        writer.Write(_options.Alpha);
        writer.Write(_options.SmoothPriors);
        writer.Write(_options.SkipOutOfVocabularyTokens);
        writer.Write(_options.AbstainWithoutVocabularyOverlap);
        writer.Write(_options.Complement);
        writer.Write(_options.ClassSpecific);
        writer.Write(_options.ClassSpecificThreshold);

        writer.Write(_documentCount);
        writer.Write(_totalTokenCount);
        writer.Write(_classCount);
        writer.Write(_vocabularySize);

        // _classDocumentCounts
        WriteStringIntDict(writer, _classDocumentCounts);
        // _classTokenCounts
        WriteStringIntDict(writer, _classTokenCounts);
        // _globalTermCounts
        WriteStringIntDict(writer, _globalTermCounts);
        // _termDocumentFrequencies
        WriteStringIntDict(writer, _termDocumentFrequencies);

        // _termCountsByClass
        writer.Write(_termCountsByClass.Count);
        foreach (var (cls, dict) in _termCountsByClass.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            ModelFormat.WriteString(writer, cls);
            WriteStringIntDict(writer, dict);
        }

        // _termDocumentCountsByClass
        writer.Write(_termDocumentCountsByClass.Count);
        foreach (var (cls, dict) in _termDocumentCountsByClass.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            ModelFormat.WriteString(writer, cls);
            WriteStringIntDict(writer, dict);
        }

        // _selectedTermsByClass
        writer.Write(_selectedTermsByClass.Count);
        foreach (var (cls, set) in _selectedTermsByClass.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            ModelFormat.WriteString(writer, cls);
            ModelFormat.WriteStrings(writer, set.OrderBy(s => s, StringComparer.Ordinal).ToArray());
        }

        // _reinforcementByClass
        writer.Write(_reinforcementByClass.Count);
        foreach (var (cls, dict) in _reinforcementByClass.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            ModelFormat.WriteString(writer, cls);
            writer.Write(dict.Count);
            foreach (var (term, mass) in dict.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                ModelFormat.WriteString(writer, term);
                writer.Write(mass);
            }
        }
    }

    /// <summary>Reads the trained state into a new model.</summary>
    internal static NaiveBayesClassifier ReadState(BinaryReader reader, ITokenizer? tokenizer)
    {
        double temperature = reader.ReadDouble();
        var idfMode = (IdfMode)reader.ReadInt32();
        double alpha = reader.ReadDouble();
        bool smoothPriors = reader.ReadBoolean();
        bool skipOov = reader.ReadBoolean();
        bool abstain = reader.ReadBoolean();
        bool complement = reader.ReadBoolean();
        bool classSpecific = reader.ReadBoolean();
        double threshold = reader.ReadDouble();

        var options = new NaiveBayesOptions
        {
            Temperature = temperature,
            IdfMode = idfMode,
            Alpha = alpha,
            SmoothPriors = smoothPriors,
            SkipOutOfVocabularyTokens = skipOov,
            AbstainWithoutVocabularyOverlap = abstain,
            Complement = complement,
            ClassSpecific = classSpecific,
            ClassSpecificThreshold = threshold,
        };

        if (!options.IsValid)
            throw new InvalidDataException("The stored Naive Bayes options are not valid.");

        int documentCount = reader.ReadInt32();
        int totalTokenCount = reader.ReadInt32();
        int classCount = reader.ReadInt32();
        int vocabularySize = reader.ReadInt32();

        var model = new NaiveBayesClassifier(tokenizer, options);

        // Use reflection? Fields are private. We'll set via a helper that populates through public? 
        // NaiveBayesClassifier has no bulk load; instead reconstruct by re-training is not possible without corpus.
        // Therefore add an internal loader method.
        model.LoadState(
            documentCount, totalTokenCount, classCount, vocabularySize,
            ReadStringIntDict(reader),
            ReadStringIntDict(reader),
            ReadStringIntDict(reader),
            ReadStringIntDict(reader),
            ReadNestedStringIntDict(reader),
            ReadNestedStringIntDict(reader),
            ReadSelectedTerms(reader),
            ReadReinforcement(reader));

        return model;
    }

    private static void WriteStringIntDict(BinaryWriter writer, Dictionary<string, int> dict)
    {
        writer.Write(dict.Count);
        foreach (var (key, value) in dict.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            ModelFormat.WriteString(writer, key);
            writer.Write(value);
        }
    }

    private static Dictionary<string, int> ReadStringIntDict(BinaryReader reader)
    {
        int count = ModelFormat.ReadCount(reader);
        var dict = new Dictionary<string, int>(count, StringComparer.Ordinal);

        for (int i = 0; i < count; i++)
        {
            string key = ModelFormat.ReadString(reader) ?? throw new InvalidDataException("A Naive Bayes key is null.");
            int value = reader.ReadInt32();
            dict[key] = value;
        }

        return dict;
    }

    private static Dictionary<string, Dictionary<string, int>> ReadNestedStringIntDict(BinaryReader reader)
    {
        int count = ModelFormat.ReadCount(reader);
        var outer = new Dictionary<string, Dictionary<string, int>>(count, StringComparer.Ordinal);

        for (int i = 0; i < count; i++)
        {
            string key = ModelFormat.ReadString(reader) ?? throw new InvalidDataException("A Naive Bayes key is null.");
            outer[key] = ReadStringIntDict(reader);
        }

        return outer;
    }

    private static Dictionary<string, HashSet<string>> ReadSelectedTerms(BinaryReader reader)
    {
        int count = ModelFormat.ReadCount(reader);
        var outer = new Dictionary<string, HashSet<string>>(count, StringComparer.Ordinal);

        for (int i = 0; i < count; i++)
        {
            string key = ModelFormat.ReadString(reader) ?? throw new InvalidDataException("A Naive Bayes key is null.");
            string[] values = ModelFormat.ReadStrings(reader);
            outer[key] = new HashSet<string>(values, StringComparer.Ordinal);
        }

        return outer;
    }

    private static Dictionary<string, Dictionary<string, double>> ReadReinforcement(BinaryReader reader)
    {
        int count = ModelFormat.ReadCount(reader);
        var outer = new Dictionary<string, Dictionary<string, double>>(count, StringComparer.Ordinal);

        for (int i = 0; i < count; i++)
        {
            string key = ModelFormat.ReadString(reader) ?? throw new InvalidDataException("A Naive Bayes key is null.");
            int innerCount = ModelFormat.ReadCount(reader);
            var inner = new Dictionary<string, double>(innerCount, StringComparer.Ordinal);

            for (int j = 0; j < innerCount; j++)
            {
                string term = ModelFormat.ReadString(reader) ?? throw new InvalidDataException("A Naive Bayes term is null.");
                double mass = reader.ReadDouble();
                inner[term] = mass;
            }

            outer[key] = inner;
        }

        return outer;
    }

    internal void LoadState(
        int documentCount,
        int totalTokenCount,
        int classCount,
        int vocabularySize,
        Dictionary<string, int> classDocumentCounts,
        Dictionary<string, int> classTokenCounts,
        Dictionary<string, int> globalTermCounts,
        Dictionary<string, int> termDocumentFrequencies,
        Dictionary<string, Dictionary<string, int>> termCountsByClass,
        Dictionary<string, Dictionary<string, int>> termDocumentCountsByClass,
        Dictionary<string, HashSet<string>> selectedTermsByClass,
        Dictionary<string, Dictionary<string, double>> reinforcementByClass)
    {
        _classDocumentCounts.Clear();
        foreach (var (k, v) in classDocumentCounts) _classDocumentCounts[k] = v;

        _classTokenCounts.Clear();
        foreach (var (k, v) in classTokenCounts) _classTokenCounts[k] = v;

        _globalTermCounts.Clear();
        foreach (var (k, v) in globalTermCounts) _globalTermCounts[k] = v;

        _termDocumentFrequencies.Clear();
        foreach (var (k, v) in termDocumentFrequencies) _termDocumentFrequencies[k] = v;

        _termCountsByClass.Clear();
        foreach (var (k, v) in termCountsByClass) _termCountsByClass[k] = new Dictionary<string, int>(v, StringComparer.Ordinal);

        _termDocumentCountsByClass.Clear();
        foreach (var (k, v) in termDocumentCountsByClass) _termDocumentCountsByClass[k] = new Dictionary<string, int>(v, StringComparer.Ordinal);

        _selectedTermsByClass.Clear();
        foreach (var (k, v) in selectedTermsByClass) _selectedTermsByClass[k] = new HashSet<string>(v, StringComparer.Ordinal);

        _reinforcementByClass.Clear();
        foreach (var (k, v) in reinforcementByClass) _reinforcementByClass[k] = new Dictionary<string, double>(v, StringComparer.Ordinal);

        _documentCount = documentCount;
        _totalTokenCount = totalTokenCount;
        _classCount = classCount;
        _vocabularySize = vocabularySize;
    }

    /// <summary>
    /// Whether this model has seen <paramref name="term"/>: in the training corpus's document
    /// frequencies, or in some category's reinforcement ledger. The ledger is consulted only when
    /// one exists, so a classifier nobody has reinforced never pays for that probe.
    /// </summary>
    private bool IsVocabularyTerm(string term)
    {
        if (_termDocumentFrequencies.TryGetValue(term, out int documentFrequency) && documentFrequency > 0)
            return true;

        if (_reinforcementByClass.Count == 0)
            return false;

        foreach (var ledger in _reinforcementByClass.Values)
        {
            if (ledger.ContainsKey(term))
                return true;
        }

        return false;
    }

    private IReadOnlyList<ClassificationResult> PredictCore(
        IReadOnlyList<WeightedToken>? weightedTokens,
        IReadOnlyList<string>? plainTokens,
        int limit,
        IReadOnlySet<string>? excludedCategories)
    {
        // Everything that depends only on the query token is resolved once here, not once per
        // class: the class loop below is the outer one, so leaving these lookups inside it
        // re-hashed every term once per class.
        var query = ResolveQueryTerms(weightedTokens, plainTokens);

        var logProbabilities = new double[_classCount];
        var categories = new string[_classCount];

        int idx = 0;

        foreach (var pair in _termCountsByClass)
        {
            if (excludedCategories is not null && excludedCategories.Contains(pair.Key))
                continue;

            logProbabilities[idx] = LogProbability(pair.Key, pair.Value, query);
            categories[idx] = pair.Key;
            idx++;
        }

        return NormalizeAndRank(categories, logProbabilities, idx, limit, _options.Temperature);
    }

    /// <summary>
    /// The per-token quantities a prediction needs, resolved in a single pass over the query.
    /// Building this up front turns the per-class scoring loop into arithmetic over an array
    /// instead of a dictionary lookup per (class, token) pair.
    /// </summary>
    /// <remarks>
    /// Only the lookups the active options actually use are materialized. The idf weight is always
    /// resolved because it is a function of the term alone and would otherwise be recomputed once
    /// per class; the corpus count, the vocabulary flag and the reinforcement weights are resolved
    /// only when <see cref="NaiveBayesOptions.Complement"/>,
    /// <see cref="NaiveBayesOptions.SkipOutOfVocabularyTokens"/> or a non-empty reinforcement
    /// ledger calls for them, so a default model on a default classifier pays for one array per
    /// prediction. Vocabulary membership itself is always looked up (see the loop below) because the
    /// idf weight needs it whatever the options say.
    /// </remarks>
    private QueryTerms ResolveQueryTerms(
        IReadOnlyList<WeightedToken>? weightedTokens,
        IReadOnlyList<string>? plainTokens)
    {
        bool needsGlobalCounts = _options.Complement;
        bool needsVocabulary = _options.SkipOutOfVocabularyTokens;

        // The ledger is usually empty, and the caller reads one array per active feature per
        // prediction, so it is only asked for when there is something in it to weight.
        var query = new QueryTerms(
            weightedTokens, plainTokens, needsGlobalCounts, needsVocabulary, _reinforcementByClass.Count > 0);

        // Local, non-nullable handles: the arrays only exist when the matching option is on, and
        // holding them here keeps the loop free of null checks.
        var globalCounts = query.GlobalCounts;
        var inVocabularyFlags = query.InVocabulary;
        var reinforcementWeights = query.ReinforcementWeights;

        for (int i = 0; i < query.Count; i++)
        {
            string term = query.TokenAt(i);

            if (globalCounts is not null)
                globalCounts[i] = _globalTermCounts.TryGetValue(term, out int global) ? global : 0;

            // Resolved for every query token, whatever the options are. The idf weight below is a
            // function of the term alone and is read from the document-frequency table, so a term
            // the corpus never saw has to be recognized as such here — gating this on
            // SkipOutOfVocabularyTokens reported corpus-unknown terms as in-vocabulary, and the
            // idf lookup then indexed a key that was not there.
            bool inVocabulary = _termDocumentFrequencies.TryGetValue(term, out int df) && df > 0;

            if (inVocabularyFlags is not null)
                inVocabularyFlags[i] = inVocabulary;

            // A function of the term alone, so it is identical for every class: resolved once here
            // rather than inside the class loop.
            query.IdfWeights[i] = _options.IdfMode == IdfMode.None ? 1.0 : IdfWeight(term, inVocabulary);

            if (reinforcementWeights is not null)
            {
                // A term the corpus never saw has no document frequency to be discounted by, and a
                // user asserting "this text means that category" outranks whatever the corpus
                // happened to contain. So such a term counts at full strength for reinforcement,
                // even under ClassCount, where the likelihood path zeroes it. Deliberate, and
                // pinned by a test: a correction made entirely of unfamiliar words still has to
                // say something.
                reinforcementWeights[i] = inVocabulary ? query.IdfWeights[i] : 1.0;
            }
        }

        return query;
    }

    private double LogProbability(
        string category,
        Dictionary<string, int> classTerms,
        QueryTerms query)
    {
        _classTokenCounts.TryGetValue(category, out int classTokenCount);
        _classDocumentCounts.TryGetValue(category, out int classDocumentCount);

        if (_options.ClassSpecific
            && _selectedTermsByClass.TryGetValue(category, out var selectedTerms)
            && selectedTerms is { Count: > 0 })
        {
            return ClassSpecificLogProbability(category, selectedTerms, query, classDocumentCount)
                + ReinforcedEvidence(category, query);
        }

        // Parenthesized deliberately: `?:` binds looser than `+`, so without them the reinforcement
        // would only ever be added on the classic path.
        return _options.Complement
            ? ComplementLogProbability(classTerms, classTokenCount, query)
              + ReinforcedEvidence(category, query)
            : ClassicLogProbability(classTerms, classTokenCount, classDocumentCount, query, category)
              + ReinforcedEvidence(category, query);
    }

    /// <summary>
    /// The reinforcement ledger's contribution to one category's log score: the sum over the query's
    /// terms of the query weight, the term's reinforcement weight, and the mass recorded for this
    /// category. Added identically under both scoring variants, so what a user asserted does not
    /// depend on which variant they configured.
    /// </summary>
    /// <remarks>
    /// Guarded by the per-category lookup, so a classifier nobody has reinforced pays one failed
    /// dictionary probe per category and nothing else — and when the ledger is empty the caller
    /// never reaches the token loop at all.
    /// </remarks>
    private double ReinforcedEvidence(string category, QueryTerms query)
    {
        var weights = query.ReinforcementWeights;

        if (weights is null || !_reinforcementByClass.TryGetValue(category, out var ledger))
            return 0.0;

        double total = 0.0;

        for (int i = 0; i < query.Count; i++)
        {
            if (ledger.TryGetValue(query.TokenAt(i), out double mass))
                total += query.WeightAt(i) * weights[i] * mass;
        }

        return total;
    }

    private double ComplementLogProbability(
        Dictionary<string, int> classTerms,
        int classTokenCount,
        QueryTerms query)
    {
        // A query is scored as the negative log-likelihood of its tokens in the complement
        // distribution, so the class whose complement explains the query least is the best pick
        // (Rennie et al., 2003 as implemented by scikit-learn's ComplementNB, which also leaves
        // the priors out). Complement statistics: term and token totals over the other classes
        // are smoothed by Alpha over the vocabulary.
        int complementTokenCount = _totalTokenCount - classTokenCount;
        double complementDenominator = complementTokenCount + (_options.Alpha * _vocabularySize);
        double logProbability = 0.0;

        if (complementDenominator <= 0)
            return logProbability;

        // The corpus-wide counts are resolved only when the complement model is on, which is the
        // configuration that calls this — both read the same _options.Complement, from the same
        // options this classifier holds. A missing array is therefore a broken classifier rather
        // than a null to index, and saying which of the two is wrong beats a NullReferenceException.
        if (query.GlobalCounts is not { } globalCounts)
            throw new InvalidOperationException(
                "the complement score needs the corpus-wide counts, which this query did not resolve");

        for (int i = 0; i < query.Count; i++)
        {
            if (query.InVocabulary is not null && !query.InVocabulary[i])
                continue;

            classTerms.TryGetValue(query.TokenAt(i), out int termCount);
            int complementTermCount = globalCounts[i] - termCount;

            logProbability += query.WeightAt(i) * query.IdfWeights[i]
                * -Math.Log((complementTermCount + _options.Alpha) / complementDenominator);
        }

        return logProbability;
    }

    private double ClassicLogProbability(
        Dictionary<string, int> classTerms,
        int classTokenCount,
        int classDocumentCount,
        QueryTerms query,
        string category)
    {
        double smoothingDenominator = classTokenCount + (_options.Alpha * _vocabularySize);

        double logProbability = _options.SmoothPriors
            ? Math.Log((classDocumentCount + _options.Alpha)
                       / (_documentCount + (_options.Alpha * _classCount)))
            : Math.Log((double)classDocumentCount / _documentCount);

        if (smoothingDenominator <= 0)
            return logProbability;

        for (int i = 0; i < query.Count; i++)
        {
            if (query.InVocabulary is not null && !query.InVocabulary[i])
                continue;

            string term = query.TokenAt(i);

            classTerms.TryGetValue(term, out int termCount);

            logProbability += query.WeightAt(i) * query.IdfWeights[i]
                * Math.Log((termCount + _options.Alpha) / smoothingDenominator);
        }

        return logProbability;
    }

    /// <summary>
    /// Class-specific (Bernoulli-style) scoring over the terms retained for <paramref name="category"/>.
    /// Every retained term contributes, whether or not it appears in the query: a present term
    /// contributes <c>log P(t = 1 | c)</c>, an absent one <c>log P(t = 0 | c)</c>. This keeps
    /// the classes comparable even when their retained vocabularies are disjoint, which is the
    /// whole point of the class-specific variant.
    /// </summary>
    private double ClassSpecificLogProbability(
        string category,
        HashSet<string> selectedTerms,
        QueryTerms query,
        int classDocumentCount)
    {
        double alpha = _options.Alpha;

        double logProbability = _options.SmoothPriors
            ? Math.Log((classDocumentCount + alpha) / (_documentCount + (alpha * _classCount)))
            : (classDocumentCount > 0 ? Math.Log((double)classDocumentCount / _documentCount) : 0.0);

        if (classDocumentCount <= 0 || selectedTerms.Count == 0)
            return logProbability;

        // Fractional token weights interpolate between absence and full presence. Repeated
        // tokens add evidence, but a Bernoulli feature is still bounded by full presence.
        var presenceWeights = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int i = 0; i < query.Count; i++)
        {
            string token = query.TokenAt(i);
            presenceWeights.TryGetValue(token, out double weight);
            presenceWeights[token] = Math.Min(1.0, weight + query.WeightAt(i));
        }

        var classDocTerms = _termDocumentCountsByClass.TryGetValue(category, out var cdt)
            ? cdt
            : new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (string term in selectedTerms)
        {
            int dfInClass = classDocTerms.TryGetValue(term, out int d) ? d : 0;

            double pPresent = (dfInClass + alpha) / (classDocumentCount + (2.0 * alpha));
            if (pPresent <= 0.0) pPresent = alpha / (classDocumentCount + (2.0 * alpha));
            if (pPresent >= 1.0) pPresent = 1.0 - (alpha / (classDocumentCount + (2.0 * alpha)));

            double presenceWeight = presenceWeights.GetValueOrDefault(term);
            double presentFactor = pPresent > 0.0
                ? pPresent
                : alpha / (classDocumentCount + (2.0 * alpha));
            double absentFactor = 1.0 - pPresent;
            if (absentFactor <= 0.0)
                absentFactor = alpha / (classDocumentCount + (2.0 * alpha));

            logProbability += (presenceWeight * Math.Log(presentFactor))
                + ((1.0 - presenceWeight) * Math.Log(absentFactor));
        }

        return logProbability;
    }

    /// <summary>
    /// A prediction's query tokens with every term-only lookup the active options use already
    /// resolved. Holds the caller's token list rather than copying it.
    /// </summary>
    private sealed class QueryTerms
    {
        private readonly IReadOnlyList<WeightedToken>? _weightedTokens;
        private readonly IReadOnlyList<string>? _plainTokens;

        public QueryTerms(
            IReadOnlyList<WeightedToken>? weightedTokens,
            IReadOnlyList<string>? plainTokens,
            bool needsGlobalCounts,
            bool needsVocabulary,
            bool hasReinforcement)
        {
            _weightedTokens = weightedTokens;
            _plainTokens = plainTokens;

            int count = weightedTokens?.Count ?? plainTokens!.Count;
            IdfWeights = new double[count];
            GlobalCounts = needsGlobalCounts ? new int[count] : null;
            InVocabulary = needsVocabulary ? new bool[count] : null;
            ReinforcementWeights = hasReinforcement ? new double[count] : null;
        }

        /// <summary>Number of tokens.</summary>
        public int Count => _weightedTokens?.Count ?? _plainTokens!.Count;

        /// <summary>The token at <paramref name="index"/>, in query order.</summary>
        public string TokenAt(int index) =>
            _weightedTokens is { } weighted ? weighted[index].Token : _plainTokens![index];

        /// <summary>The token's weight: 1.0 on the plain-text path.</summary>
        public double WeightAt(int index) =>
            _weightedTokens is { } weighted ? weighted[index].Weight : 1.0;

        /// <summary>Per-token idf weight, identical across classes.</summary>
        public double[] IdfWeights { get; }

        /// <summary>Corpus-wide occurrence count, for the complement model; null when unused.</summary>
        public int[]? GlobalCounts { get; }

        /// <summary>Vocabulary membership, for the out-of-vocabulary skip; null when unused.</summary>
        public bool[]? InVocabulary { get; }

        /// <summary>
        /// Per-token weight applied to the reinforcement ledger, identical across classes; null when
        /// the ledger is empty, which is how the whole feature stays off the hot path by default.
        /// </summary>
        public double[]? ReinforcementWeights { get; }
    }

    /// <summary>
    /// Inverse-document-frequency weight for a term, per <see cref="NaiveBayesOptions.IdfMode"/>:
    /// <c>DocumentCount</c> uses <c>log(1 + N / df)</c>, <c>ClassCount</c> uses
    /// <c>max(0, log(C / df))</c>, <c>None</c> returns 1. A term the corpus never saw carries no
    /// document frequency, so it is weighted as an unseen term: 1.0 under <c>DocumentCount</c> and
    /// under <c>None</c>, 0.0 under <c>ClassCount</c>.
    /// </summary>
    /// <param name="term">The term to weight.</param>
    /// <param name="inVocabulary">
    /// Whether the term is in the corpus vocabulary, resolved by the caller so this stays a pure
    /// computation on the scoring path.
    /// </param>
    private double IdfWeight(string term, bool inVocabulary)
    {
        switch (_options.IdfMode)
        {
            case IdfMode.ClassCount:
            {
                if (!inVocabulary || _classCount <= 0)
                    return 0.0;

                return Math.Max(0.0, Math.Log((double)_classCount / _termDocumentFrequencies[term]));
            }

            case IdfMode.DocumentCount:
            {
                if (_documentCount == 0 || !inVocabulary)
                    return 1.0;

                return Math.Log(1.0 + (_documentCount / (double)_termDocumentFrequencies[term]));
            }

            default:
                return 1.0;
        }
    }

    private static IReadOnlyList<ClassificationResult> NormalizeAndRank(
        string[] categories, double[] logProbabilities, int count, int limit, double temperature)
    {
        if (count <= 0)
            return Array.Empty<ClassificationResult>();

        double max = logProbabilities[0];
        for (int i = 1; i < count; i++)
            max = Math.Max(max, logProbabilities[i]);

        double sum = 0;

        for (int i = 0; i < count; i++)
        {
            // Center before dividing by temperature. With a very small positive temperature,
            // dividing the raw negative log-likelihoods first overflows every entry to -infinity;
            // centering keeps the maximum at zero and the softmax a valid point mass.
            logProbabilities[i] = Math.Exp((logProbabilities[i] - max) / temperature);
            sum += logProbabilities[i];
        }

        // The arrays are ours and the class count is small, so insertion sort them in place:
        // probability descending, category ordinal ascending for ties. No LINQ chain, no parallel
        // probability array, and only the requested page of results is allocated.
        for (int i = 1; i < count; i++)
        {
            double probability = logProbabilities[i];
            string category = categories[i];
            int j = i - 1;

            while (j >= 0 &&
                   (logProbabilities[j] < probability ||
                    (logProbabilities[j] == probability && // NOSONAR:S1244 (tie-break on an exact score tie)
                     string.CompareOrdinal(categories[j], category) > 0)))
            {
                logProbabilities[j + 1] = logProbabilities[j];
                categories[j + 1] = categories[j];
                j--;
            }

            logProbabilities[j + 1] = probability;
            categories[j + 1] = category;
        }

        int page = Math.Min(limit, count);
        var ranked = new List<ClassificationResult>(page);

        for (int i = 0; i < page; i++)
            ranked.Add(new ClassificationResult(categories[i], logProbabilities[i] / sum));

        return ranked;
    }
}