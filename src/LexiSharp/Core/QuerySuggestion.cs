using System.Text;
using LexiSharp.Linguistics;
using LexiSharp.Similarity;

namespace LexiSharp.Core;

/// <summary>One word replaced by a query suggestion.</summary>
/// <param name="Original">The normalized query word as typed.</param>
/// <param name="Replacement">The vocabulary term that replaces it.</param>
/// <param name="StartOffset">UTF-16 start offset in the raw query, or <c>-1</c> when the tokenizer cannot report spans.</param>
/// <param name="EndOffset">UTF-16 exclusive end offset in the raw query, or <c>-1</c> when the tokenizer cannot report spans.</param>
/// <param name="Edits">Levenshtein distance between <paramref name="Original"/> and <paramref name="Replacement"/>.</param>
public sealed record TokenCorrection(
    string Original,
    string Replacement,
    int StartOffset,
    int EndOffset,
    int Edits);

/// <summary>A corrected version of a query, with the corrections that built it.</summary>
/// <param name="Text">The corrected query text; words without a correction are left as typed.</param>
/// <param name="Score">Ranking score of this suggestion among the others; higher is better.</param>
/// <param name="Edits">Total edit distance over all corrected words.</param>
/// <param name="Corrections">The corrections in query order; empty when nothing changed.</param>
public sealed record QuerySuggestion(
    string Text,
    double Score,
    int Edits,
    IReadOnlyList<TokenCorrection> Corrections);

/// <summary>Which words <see cref="QuerySuggester"/> is allowed to correct.</summary>
public enum QuerySuggestionMode
{
    /// <summary>Only words absent from the vocabulary are corrected. The default.</summary>
    Missing,

    /// <summary>
    /// Also correct a known word to a candidate at least <see cref="QuerySuggestionOptions.PopularFactor"/>
    /// times more frequent. Opt-in, because replacing a correctly spelled word changes its meaning.
    /// </summary>
    Popular,
}

/// <summary>Limits and weights used by <see cref="QuerySuggester"/>.</summary>
public sealed record QuerySuggestionOptions
{
    /// <summary>The shared defaults.</summary>
    public static QuerySuggestionOptions Default { get; } = new();

    /// <summary>Maximum suggestions returned. Default <c>3</c>.</summary>
    public int MaxSuggestions { get; init; } = 3;

    /// <summary>Shortest word eligible for a one-edit correction. Default <c>4</c>.</summary>
    public int OneEditMinLength { get; init; } = 4;

    /// <summary>Shortest word eligible for a two-edit correction. Default <c>6</c>.</summary>
    public int TwoEditsMinLength { get; init; } = 6;

    /// <summary>Maximum edit distance considered for a word. Default <c>2</c>.</summary>
    public int MaxEdits { get; init; } = 2;

    /// <summary>Maximum correction candidates kept per word. Default <c>4</c>.</summary>
    public int MaxCandidatesPerWord { get; init; } = 4;

    /// <summary>Maximum partial suggestions kept at each word of the beam search. Default <c>8</c>.</summary>
    public int BeamWidth { get; init; } = 8;

    /// <summary>
    /// Number of leading characters a candidate must share with the typed word; <c>0</c> allows
    /// correcting the first character too. Default <c>1</c>.
    /// </summary>
    public int PreservePrefixLength { get; init; } = 1;

    /// <summary>Score penalty per edit. Default <c>4.0</c>.</summary>
    public double EditPenalty { get; init; } = 4.0;

    /// <summary>Score weight of <c>ln(1 + document frequency)</c> of the chosen term. Default <c>1.0</c>.</summary>
    public double FrequencyWeight { get; init; } = 1.0;

    /// <summary>Which words may be corrected. Default <see cref="QuerySuggestionMode.Missing"/>.</summary>
    public QuerySuggestionMode Mode { get; init; } = QuerySuggestionMode.Missing;

    /// <summary>
    /// In <see cref="QuerySuggestionMode.Popular"/>, how many times more documents a replacement
    /// must have than the typed word before it is proposed. Default <c>10</c>.
    /// </summary>
    public int PopularFactor { get; init; } = 10;
}

/// <summary>
/// Builds "did you mean" suggestions for a query from the terms of an index vocabulary.
/// </summary>
/// <remarks>
/// <para>
/// Only words absent from the vocabulary are corrected; a correctly spelled word is kept as
/// typed. Each word contributes at most <see cref="QuerySuggestionOptions.MaxCandidatesPerWord"/>
/// candidates, and a beam search of width <see cref="QuerySuggestionOptions.BeamWidth"/> combines
/// them without enumerating the Cartesian product of all words.
/// </para>
/// <para>
/// Suggestions are ranked by total edit penalty plus the log document frequency of the chosen
/// terms, with ordinal text as the deterministic tie-break. No index is mutated and no search is
/// run: the caller can display <see cref="QuerySuggestion.Text"/> or pass it to a search engine.
/// </para>
/// </remarks>
public sealed class QuerySuggester
{
    private readonly IVocabularyIndex _vocabulary;
    private readonly ITokenizer _tokenizer;
    private readonly ITermCorrector? _corrector;

    /// <summary>Creates a suggester over an index vocabulary.</summary>
    /// <param name="index">The index whose vocabulary supplies candidates and frequencies.</param>
    /// <param name="tokenizer">Tokenizer used to split and normalize the query; defaults to <see cref="Tokenizer.Default"/>.</param>
    /// <param name="corrector">
    /// Optional per-word candidate source. When omitted, vocabulary terms within the edit budget are
    /// compared directly with <see cref="LevenshteinDistance"/>.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="index"/> does not implement <see cref="IVocabularyIndex"/>.</exception>
    public QuerySuggester(ITextIndex index, ITokenizer? tokenizer = null, ITermCorrector? corrector = null)
    {
        ArgumentNullException.ThrowIfNull(index);

        if (index is not IVocabularyIndex vocabulary)
        {
            throw new ArgumentException(
                $"{nameof(QuerySuggester)} needs an index that implements {nameof(IVocabularyIndex)}, " +
                $"but {index.GetType().Name} does not.",
                nameof(index));
        }

        _vocabulary = vocabulary;
        _tokenizer = tokenizer ?? Tokenizer.Default;
        _corrector = corrector;
    }

    /// <summary>
    /// Returns corrected versions of <paramref name="query"/>, best first. Empty when every word is
    /// already known to the vocabulary or no candidate is within the edit budget.
    /// </summary>
    /// <param name="query">The raw query text.</param>
    /// <param name="options">Optional limits and weights; <see cref="QuerySuggestionOptions.Default"/> when null.</param>
    /// <returns>Up to <see cref="QuerySuggestionOptions.MaxSuggestions"/> suggestions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    public IReadOnlyList<QuerySuggestion> Suggest(string query, QuerySuggestionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(query);

        options ??= QuerySuggestionOptions.Default;
        Validate(options);

        IReadOnlyList<TokenSpan> spans = TokenizeWithSpans(query);

        if (spans.Count == 0)
            return Array.Empty<QuerySuggestion>();

        var perToken = new List<Candidate>[spans.Count];

        for (int i = 0; i < spans.Count; i++)
            perToken[i] = CandidatesFor(spans[i].Term, options);

        // Every token offers at least its original form; a suggestion must change something.
        var beam = new List<BeamEntry> { BeamEntry.Empty };

        for (int token = 0; token < spans.Count; token++)
        {
            if (perToken[token].Count == 0)
                perToken[token].Add(new Candidate(spans[token].Term, 0, 0, false));

            var next = new List<BeamEntry>(beam.Count * perToken[token].Count);

            foreach (BeamEntry partial in beam)
            {
                foreach (Candidate candidate in perToken[token])
                {
                    int frequency = _vocabulary.DocumentFrequency(candidate.Term);
                    double editPenalty = candidate.PopularReplacement ? 0.0 : options.EditPenalty * candidate.Edits;
                    double score = partial.Score
                        + (options.FrequencyWeight * Math.Log(1.0 + frequency))
                        - editPenalty;

                    // Leaving an unknown word untouched is as costly as one edit: otherwise a
                    // suggestion correcting two words loses to one that corrects only one and
                    // leaves the other misspelt.
                    if (frequency == 0)
                        score -= options.EditPenalty;

                    next.Add(partial.Append(candidate.Term, candidate.Edits, score));
                }
            }

            next.Sort(static (left, right) =>
            {
                int byScore = right.Score.CompareTo(left.Score);
                return byScore != 0 ? byScore : left.CompareOrdinalTo(right);
            });

            if (next.Count > options.BeamWidth)
                next.RemoveRange(options.BeamWidth, next.Count - options.BeamWidth);

            beam = next;
        }

        var suggestions = new List<QuerySuggestion>(options.MaxSuggestions);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (BeamEntry entry in beam)
        {
            int edits = 0;
            var corrections = new List<TokenCorrection>();

            for (int i = 0; i < spans.Count; i++)
            {
                if (string.Equals(entry.Terms[i], spans[i].Term, StringComparison.Ordinal))
                    continue;

                int distance = entry.Edits[i];
                edits += distance;
                corrections.Add(new TokenCorrection(
                    spans[i].Term,
                    entry.Terms[i],
                    spans[i].Start,
                    spans[i].End,
                    distance));
            }

            if (corrections.Count == 0)
                continue;

            string text = BuildText(query, spans, entry.Terms);

            if (!seen.Add(text))
                continue;

            suggestions.Add(new QuerySuggestion(text, entry.Score, edits, corrections));

            if (suggestions.Count >= options.MaxSuggestions)
                break;
        }

        return suggestions;
    }

    private IReadOnlyList<TokenSpan> TokenizeWithSpans(string query)
    {
        if (_tokenizer is ISpanTokenizer spanTokenizer)
            return spanTokenizer.TokenizeWithSpans(query);

        IReadOnlyList<string> terms = _tokenizer.Tokenize(query);

        if (terms.Count == 0)
            return Array.Empty<TokenSpan>();

        var spans = new TokenSpan[terms.Count];
        int searchFrom = 0;

        for (int i = 0; i < terms.Count; i++)
        {
            string term = terms[i];
            int found = query.IndexOf(term, searchFrom, StringComparison.OrdinalIgnoreCase);

            if (found >= 0)
            {
                spans[i] = new TokenSpan(term, found, term.Length);
                searchFrom = found + term.Length;
            }
            else
            {
                spans[i] = new TokenSpan(term, -1, 0);
            }
        }

        return spans;
    }

    private List<Candidate> CandidatesFor(string term, QuerySuggestionOptions options)
    {
        int baseFrequency = _vocabulary.DocumentFrequency(term);
        bool known = baseFrequency > 0;
        var result = new List<Candidate> { new(term, 0, 0, false) };

        if (known && options.Mode == QuerySuggestionMode.Missing)
            return result;

        int maxEdits = term.Length >= options.TwoEditsMinLength
            ? Math.Min(2, options.MaxEdits)
            : term.Length >= options.OneEditMinLength
                ? Math.Min(1, options.MaxEdits)
                : 0;

        if (maxEdits <= 0)
            return result;

        var found = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { term };

        if (_corrector is not null)
        {
            foreach (var (candidate, _) in _corrector.Correct(term))
            {
                if (candidate.Length == 0 || !seen.Add(candidate))
                    continue;

                int distance = LevenshteinDistance.Distance(term, candidate);

                if (distance <= 0 || distance > maxEdits)
                    continue;

                int frequency = _vocabulary.DocumentFrequency(candidate);

                if (known && (long)frequency < (long)options.PopularFactor * baseFrequency)
                    continue;

                found.Add(new Candidate(candidate, distance, frequency, known));
            }
        }
        else
        {
            int prefix = Math.Min(Math.Max(0, options.PreservePrefixLength), term.Length);

            foreach (string candidate in _vocabulary.Vocabulary)
            {
                if (candidate.Length == 0 || !seen.Add(candidate))
                    continue;

                if (Math.Abs(candidate.Length - term.Length) > maxEdits)
                    continue;

                if (prefix > 0 && !SharesPrefix(term, candidate, prefix))
                    continue;

                int distance = LevenshteinDistance.Distance(term, candidate);

                if (distance <= 0 || distance > maxEdits)
                    continue;

                int frequency = _vocabulary.DocumentFrequency(candidate);

                if (known && (long)frequency < (long)options.PopularFactor * baseFrequency)
                    continue;

                found.Add(new Candidate(candidate, distance, frequency, known));
            }
        }

        found.Sort(static (left, right) =>
        {
            int byEdits = left.Edits.CompareTo(right.Edits);
            if (byEdits != 0)
                return byEdits;

            int byFrequency = right.DocumentFrequency.CompareTo(left.DocumentFrequency);
            return byFrequency != 0 ? byFrequency : string.CompareOrdinal(left.Term, right.Term);
        });

        int count = Math.Min(found.Count, options.MaxCandidatesPerWord);

        for (int i = 0; i < count; i++)
            result.Add(found[i]);

        return result;
    }

    private static bool SharesPrefix(string first, string second, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (first[i] != second[i])
                return false;
        }

        return true;
    }

    private static string BuildText(string query, IReadOnlyList<TokenSpan> spans, string[] terms)
    {
        for (int i = 0; i < spans.Count; i++)
        {
            if (spans[i].Start < 0 || spans[i].Length <= 0)
                return string.Join(' ', terms);
        }

        var builder = new StringBuilder(query.Length);
        int cursor = 0;

        for (int i = 0; i < spans.Count; i++)
        {
            TokenSpan span = spans[i];

            if (span.Start < cursor)
                return string.Join(' ', terms);

            builder.Append(query, cursor, span.Start - cursor);
            builder.Append(terms[i]);
            cursor = span.End;
        }

        builder.Append(query, cursor, query.Length - cursor);
        return builder.ToString();
    }

    private static void Validate(QuerySuggestionOptions options)
    {
        if (options.MaxSuggestions <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxSuggestions, "MaxSuggestions must be positive.");

        if (options.MaxEdits < 0 || options.MaxEdits > 2)
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxEdits, "MaxEdits must be between 0 and 2.");

        if (options.MaxCandidatesPerWord <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxCandidatesPerWord, "MaxCandidatesPerWord must be positive.");

        if (options.BeamWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.BeamWidth, "BeamWidth must be positive.");

        if (options.OneEditMinLength < 0 || options.TwoEditsMinLength < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Minimum lengths cannot be negative.");

        if (options.PreservePrefixLength < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.PreservePrefixLength, "PreservePrefixLength cannot be negative.");

        if (!double.IsFinite(options.EditPenalty) || options.EditPenalty < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.EditPenalty, "EditPenalty must be finite and non-negative.");

        if (!double.IsFinite(options.FrequencyWeight) || options.FrequencyWeight < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.FrequencyWeight, "FrequencyWeight must be finite and non-negative.");

        if (options.PopularFactor <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.PopularFactor, "PopularFactor must be positive.");
    }

    private readonly record struct Candidate(string Term, int Edits, int DocumentFrequency, bool PopularReplacement);

    private sealed class BeamEntry
    {
        public static readonly BeamEntry Empty = new(Array.Empty<string>(), Array.Empty<int>(), 0);

        private BeamEntry(string[] terms, int[] edits, double score)
        {
            Terms = terms;
            Edits = edits;
            Score = score;
        }

        public string[] Terms { get; }

        public int[] Edits { get; }

        public double Score { get; }

        public BeamEntry Append(string term, int edits, double score)
        {
            var terms = new string[Terms.Length + 1];
            var editCounts = new int[Edits.Length + 1];
            Array.Copy(Terms, terms, Terms.Length);
            Array.Copy(Edits, editCounts, Edits.Length);
            terms[^1] = term;
            editCounts[^1] = edits;
            return new BeamEntry(terms, editCounts, score);
        }

        public int CompareOrdinalTo(BeamEntry other)
        {
            int length = Math.Min(Terms.Length, other.Terms.Length);

            for (int i = 0; i < length; i++)
            {
                int byTerm = string.CompareOrdinal(Terms[i], other.Terms[i]);
                if (byTerm != 0)
                    return byTerm;
            }

            return Terms.Length.CompareTo(other.Terms.Length);
        }
    }
}
