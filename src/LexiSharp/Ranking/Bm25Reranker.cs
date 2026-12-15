using System.Globalization;
using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Ranking;

/// <summary>
/// Standalone Okapi BM25 reranker: scores any shortlist of texts or <see cref="SearchResult"/>
/// candidates without requiring a LexiSharp index, using the same BM25 arithmetic and explanation
/// as <see cref="Bm25Scorer"/>.
/// </summary>
/// <remarks>
/// <para>
/// The reranker exists for pipelines whose retrieval stage lives elsewhere — a vector store, a SQL
/// query, a language model's candidate list — and that need a lexical precision pass over a small
/// shortlist. It only needs each candidate's text; nothing has to be indexed first.
/// </para>
/// <para>
/// <b>Where the corpus statistics come from matters.</b> Without a
/// <see cref="Bm25CorpusStatistics"/> snapshot the candidate shortlist is treated as its own
/// corpus: its document frequencies and average length describe the candidates, not the collection
/// they came from. That is the self-contained mode, and it is enough to rank arbitrary standalone
/// texts, but the inverse document frequency then depends on which candidates happen to be present.
/// Build a snapshot once from the full corpus and pass it to the constructor when the shortlist is
/// a slice of a larger collection; both modes use the same formula, only the statistics differ.
/// </para>
/// <para>
/// Scores are computed over distinct query terms with the classic saturation constant
/// <c>k1 + 1</c> and double-precision arithmetic, exactly like a default
/// <see cref="Bm25Scorer"/>. A candidate matching no query term scores <c>0</c> and is dropped, as
/// are non-finite scores and scores below <c>minimumScore</c>. The incoming order settles ties.
/// For <see cref="IReranker"/> candidates only <see cref="SearchDocument.Text"/> is scored;
/// <see cref="SearchDocument.TextFields"/> are ignored so this reranker is a single-field BM25,
/// not a field-weighted one. The input list is never mutated.
/// </para>
/// <para>
/// The reranker also accepts raw strings through <see cref="RankTopK(string, IEnumerable{string}, int)"/>
/// and its asynchronous counterpart, returning original indices and scores without wrapping them in
/// a <see cref="SearchResult"/>. It implements <see cref="IRerankerExplainer"/>: explanations
/// decompose the rerank score into one signal per matched query term named <c>bm25:&lt;term&gt;</c>.
/// </para>
/// <para>
/// All fields are immutable; a shared instance is safe for concurrent calls as long as the supplied
/// tokenizer is safe for concurrent use (the built-in tokenizer is).
/// </para>
/// </remarks>
public sealed class Bm25Reranker : IReranker, IRerankerExplainer
{
    private readonly double _k1;
    private readonly double _b;
    private readonly double _saturation;
    private readonly ITokenizer _tokenizer;
    private readonly Bm25CorpusStatistics? _statistics;
    private readonly int? _limit;
    private readonly double _minimumScore;

    /// <summary>Creates a BM25 reranker with explicit parameters.</summary>
    /// <param name="k1">Term-frequency saturation; must be non-negative and finite. Defaults to 1.5.</param>
    /// <param name="b">Document-length normalization in <c>[0, 1]</c>; must be finite. Defaults to 0.75.</param>
    /// <param name="tokenizer">
    /// Tokenizer used for the query and every candidate. Pass the same tokenizer used to build any
    /// supplied <paramref name="statistics"/>; left null this falls back to
    /// <see cref="Tokenizer.Default"/>.
    /// </param>
    /// <param name="statistics">
    /// Optional corpus statistics snapshot. Left null, each call derives its statistics from the
    /// texts it is given.
    /// </param>
    /// <param name="limit">
    /// Optional final cut: only the first <paramref name="limit"/> re-ranked results are returned.
    /// Must be null or at least 1; null keeps every match.
    /// </param>
    /// <param name="minimumScore">Candidates scoring below this after the rerank are dropped; must not be NaN.</param>
    public Bm25Reranker(
        double k1 = 1.5,
        double b = 0.75,
        ITokenizer? tokenizer = null,
        Bm25CorpusStatistics? statistics = null,
        int? limit = null,
        double minimumScore = double.NegativeInfinity)
    {
        ValidateK1(k1, nameof(k1));
        ValidateB(b, nameof(b));
        ValidateLimitAndMinimum(limit, minimumScore);

        _k1 = k1;
        _b = b;
        _saturation = k1 + 1.0;
        _tokenizer = tokenizer ?? Tokenizer.Default;
        _statistics = statistics;
        _limit = limit;
        _minimumScore = minimumScore;
    }

    /// <summary>Creates a BM25 reranker from a preset or tuned <see cref="Bm25Parameters"/> profile.</summary>
    /// <param name="parameters">The <c>(k1, b)</c> profile to use.</param>
    /// <param name="tokenizer">Tokenizer for the query and candidates; null uses <see cref="Tokenizer.Default"/>.</param>
    /// <param name="statistics">Optional corpus statistics snapshot; null derives statistics from each call's texts.</param>
    /// <param name="limit">Optional final cut; null keeps every match.</param>
    /// <param name="minimumScore">Candidates scoring below this after the rerank are dropped; must not be NaN.</param>
    public Bm25Reranker(
        Bm25Parameters parameters,
        ITokenizer? tokenizer = null,
        Bm25CorpusStatistics? statistics = null,
        int? limit = null,
        double minimumScore = double.NegativeInfinity)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        ValidateK1(parameters.K1, nameof(parameters));
        ValidateB(parameters.B, nameof(parameters));
        ValidateLimitAndMinimum(limit, minimumScore);

        _k1 = parameters.K1;
        _b = parameters.B;
        _saturation = parameters.K1 + 1.0;
        _tokenizer = tokenizer ?? Tokenizer.Default;
        _statistics = statistics;
        _limit = limit;
        _minimumScore = minimumScore;
    }

    /// <inheritdoc />
    public string Name => "BM25";

    /// <inheritdoc />
    public IReadOnlyList<SearchResult> Rerank(string query, IReadOnlyList<SearchResult> candidates)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(candidates);

        if (candidates.Count == 0)
            return Array.Empty<SearchResult>();

        var texts = new string[candidates.Count];

        for (int i = 0; i < texts.Length; i++)
            texts[i] = candidates[i].Document.Text;

        var outcome = RankTexts(query, texts, _limit ?? texts.Length, captureBreakdown: false);

        if (outcome.Results.Count == 0)
            return Array.Empty<SearchResult>();

        var results = new SearchResult[outcome.Results.Count];

        for (int i = 0; i < results.Length; i++)
        {
            var entry = outcome.Results[i];
            results[i] = candidates[entry.Index] with { Score = entry.Score };
        }

        return results;
    }

    /// <inheritdoc />
    public RerankExplanation? ExplainRerank(
        string query,
        IReadOnlyList<SearchResult> candidates,
        string documentId)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(candidates);

        if (candidates.Count == 0)
            return null;

        int candidateIndex = -1;

        for (int i = 0; i < candidates.Count; i++)
        {
            if (string.Equals(candidates[i].DocumentId, documentId, StringComparison.Ordinal))
            {
                candidateIndex = i;
                break;
            }
        }

        if (candidateIndex < 0)
            return null;

        var texts = new string[candidates.Count];

        for (int i = 0; i < texts.Length; i++)
            texts[i] = candidates[i].Document.Text;

        var outcome = RankTexts(query, texts, _limit ?? texts.Length, captureBreakdown: true);

        RankedEntry entry = default;
        bool found = false;

        foreach (var passing in outcome.Passing)
        {
            if (passing.Index == candidateIndex)
            {
                entry = passing;
                found = true;
                break;
            }
        }

        if (!found || outcome.Breakdowns is null ||
            !outcome.Breakdowns.TryGetValue(candidateIndex, out var breakdown) ||
            breakdown.Count == 0)
        {
            return null;
        }

        int rankAfter = 0;

        for (int i = 0; i < outcome.Results.Count; i++)
        {
            if (outcome.Results[i].Index == candidateIndex)
            {
                rankAfter = i + 1;
                break;
            }
        }

        var signals = new List<RerankSignal>(breakdown.Count);

        foreach (var (term, contribution) in breakdown)
            signals.Add(new RerankSignal($"bm25:{term}", 1.0, contribution, contribution));

        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"BM25 scored '{documentId}' = {entry.Score:0.0000}; rank {candidateIndex + 1} → {rankAfter}.");

        return new RerankExplanation(documentId, entry.Score, signals, summary);
    }

    /// <summary>
    /// Ranks an arbitrary list of raw texts for <paramref name="query"/> and returns the best
    /// <paramref name="topK"/> matches, each carrying its original zero-based index and text.
    /// </summary>
    /// <param name="query">The raw query text.</param>
    /// <param name="documents">Candidate texts, in any order; null elements are rejected.</param>
    /// <param name="topK">Maximum number of results to return; must be at least 1.</param>
    /// <returns>
    /// Matches ordered best-first; unmatched candidates are omitted. The reranker's
    /// <c>minimumScore</c> also applies, and the effective cut is the smaller of <paramref name="topK"/>
    /// and the configured limit when one was supplied.
    /// </returns>
    public IReadOnlyList<Bm25RankedText> RankTopK(
        string query,
        IEnumerable<string> documents,
        int topK)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(documents);

        if (topK < 1)
            throw new ArgumentOutOfRangeException(nameof(topK), topK, "topK must be at least 1.");

        var texts = Materialize(documents, nameof(documents));
        int limit = _limit.HasValue ? Math.Min(_limit.Value, topK) : topK;
        var outcome = RankTexts(query, texts, limit, captureBreakdown: false);

        if (outcome.Results.Count == 0)
            return Array.Empty<Bm25RankedText>();

        var results = new Bm25RankedText[outcome.Results.Count];

        for (int i = 0; i < results.Length; i++)
        {
            var entry = outcome.Results[i];
            results[i] = new Bm25RankedText(entry.Index, texts[entry.Index], entry.Score);
        }

        return results;
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="RankTopK(string, IEnumerable{string}, int)"/>: consumes
    /// candidate texts from an <see cref="IAsyncEnumerable{T}"/> and returns the best matches with
    /// their original positions in enumeration order.
    /// </summary>
    /// <param name="query">The raw query text.</param>
    /// <param name="documents">Candidate texts, in any order; null elements are rejected.</param>
    /// <param name="topK">Maximum number of results to return; must be at least 1.</param>
    /// <param name="cancellationToken">Cancels enumeration.</param>
    /// <returns>
    /// Matches ordered best-first; unmatched candidates are omitted. The reranker's
    /// <c>minimumScore</c> also applies, and the effective cut is the smaller of <paramref name="topK"/>
    /// and the configured limit when one was supplied.
    /// </returns>
    public Task<IReadOnlyList<Bm25RankedText>> RankTopKAsync(
        string query,
        IAsyncEnumerable<string> documents,
        int topK,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(documents);

        if (topK < 1)
            throw new ArgumentOutOfRangeException(nameof(topK), topK, "topK must be at least 1.");

        return RankTopKAsyncCore(query, documents, topK, cancellationToken);
    }

    private async Task<IReadOnlyList<Bm25RankedText>> RankTopKAsyncCore(
        string query,
        IAsyncEnumerable<string> documents,
        int topK,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var texts = new List<string>();
        IAsyncEnumerator<string> enumerator = documents.GetAsyncEnumerator(cancellationToken);

        try
        {
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();

                string text = enumerator.Current;

                if (text is null)
                    throw new ArgumentException("Documents must not contain null text.", nameof(documents));

                texts.Add(text);
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }

        return RankTopK(query, texts, topK);
    }

    private static IReadOnlyList<string> Materialize(IEnumerable<string> documents, string parameterName)
    {
        if (documents is IReadOnlyList<string> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is null)
                    throw new ArgumentException("Documents must not contain null text.", parameterName);
            }

            return list;
        }

        var texts = new List<string>();

        foreach (string document in documents)
        {
            if (document is null)
                throw new ArgumentException("Documents must not contain null text.", parameterName);

            texts.Add(document);
        }

        return texts;
    }

    /// <summary>
    /// The shared ranking pass over candidate texts. One tokenization per candidate, one per query;
    /// query-term frequencies live in one flat array so the hot path allocates neither a dictionary
    /// per candidate nor a token list per candidate.
    /// </summary>
    private RankingOutcome RankTexts(
        string query,
        IReadOnlyList<string> texts,
        int limit,
        bool captureBreakdown)
    {
        var queryTerms = TermDeduplicator.Distinct(_tokenizer.Tokenize(query));

        if (queryTerms.Count == 0 || texts.Count == 0 || limit <= 0)
            return RankingOutcome.Empty;

        int width = queryTerms.Count;
        int candidateCount = texts.Count;
        int documentCount;
        double averageLength;
        int[] documentFrequencies;

        if (_statistics is not null)
        {
            documentCount = _statistics.DocumentCount;
            averageLength = _statistics.AverageDocumentLength;

            if (documentCount <= 0 || averageLength <= 0)
                return RankingOutcome.Empty;

            documentFrequencies = new int[width];

            for (int i = 0; i < width; i++)
                documentFrequencies[i] = _statistics.DocumentFrequency(queryTerms[i]);
        }
        else
        {
            documentCount = candidateCount;
            averageLength = 0;
            documentFrequencies = new int[width];
        }

        int[] frequencies = new int[candidateCount * width];
        int[] lengths = new int[candidateCount];
        int[]? derivedDocumentFrequencies = _statistics is null ? documentFrequencies : null;
        var termIndices = new Dictionary<string, int>(width, StringComparer.Ordinal);

        for (int i = 0; i < width; i++)
            termIndices[queryTerms[i]] = i;

        var tokens = new List<string>(16);
        long totalTokens = 0;

        for (int d = 0; d < candidateCount; d++)
        {
            tokens.Clear();
            _tokenizer.TokenizeInto(texts[d].AsSpan(), tokens);

            int length = tokens.Count;
            lengths[d] = length;
            totalTokens += length;

            int offset = d * width;

            for (int t = 0; t < tokens.Count; t++)
            {
                if (termIndices.TryGetValue(tokens[t], out int termIndex))
                {
                    int position = offset + termIndex;

                    if (frequencies[position]++ == 0 && derivedDocumentFrequencies is not null)
                        derivedDocumentFrequencies[termIndex]++;
                }
            }
        }

        if (_statistics is null)
        {
            averageLength = documentCount == 0 ? 0 : (double)totalTokens / documentCount;

            if (averageLength <= 0)
                return RankingOutcome.Empty;
        }

        var passing = new List<RankedEntry>(candidateCount);
        Dictionary<int, List<(string Term, double Contribution)>>? breakdowns =
            captureBreakdown ? new Dictionary<int, List<(string Term, double Contribution)>>() : null;

        for (int d = 0; d < candidateCount; d++)
        {
            int length = lengths[d];

            if (length == 0)
                continue;

            double normalization = 1.0 - _b + (_b * length / averageLength);
            double score = 0;
            List<(string Term, double Contribution)>? breakdown = null;
            int offset = d * width;

            for (int termIndex = 0; termIndex < width; termIndex++)
            {
                int termFrequency = frequencies[offset + termIndex];

                if (termFrequency == 0)
                    continue;

                int documentFrequency = documentFrequencies[termIndex];
                double idf = Math.Log(1.0 + ((documentCount - documentFrequency + 0.5) / (documentFrequency + 0.5)));
                double contribution = idf * termFrequency * _saturation / (termFrequency + (_k1 * normalization));
                score += contribution;

                if (captureBreakdown)
                    (breakdown ??= []).Add((queryTerms[termIndex], contribution));
            }

            if (!double.IsFinite(score) || score <= 0 || score < _minimumScore)
                continue;

            passing.Add(new RankedEntry(d, score));

            if (breakdowns is not null && breakdown is not null)
                breakdowns[d] = breakdown;
        }

        passing.Sort(static (left, right) =>
        {
            int byScore = right.Score.CompareTo(left.Score);
            return byScore != 0 ? byScore : left.Index.CompareTo(right.Index);
        });

        var results = passing.Count <= limit ? passing : passing.GetRange(0, limit);

        return new RankingOutcome(passing, results, breakdowns);
    }

    private static void ValidateK1(double k1, string parameterName)
    {
        if (!double.IsFinite(k1) || k1 < 0)
            throw new ArgumentOutOfRangeException(parameterName, k1, "k1 must be non-negative and finite.");
    }

    private static void ValidateB(double b, string parameterName)
    {
        if (!double.IsFinite(b) || b is < 0 or > 1)
            throw new ArgumentOutOfRangeException(parameterName, b, "b must be within [0, 1] and finite.");
    }

    private static void ValidateLimitAndMinimum(int? limit, double minimumScore)
    {
        if (limit is < 1)
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "limit must be at least 1.");

        if (double.IsNaN(minimumScore))
            throw new ArgumentOutOfRangeException(nameof(minimumScore), minimumScore, "minimumScore must not be NaN.");
    }

    private readonly record struct RankedEntry(int Index, double Score);

    private sealed class RankingOutcome(
        List<RankedEntry> passing,
        List<RankedEntry> results,
        Dictionary<int, List<(string Term, double Contribution)>>? breakdowns)
    {
        public static RankingOutcome Empty { get; } = new([], [], null);

        public List<RankedEntry> Passing { get; } = passing;

        public List<RankedEntry> Results { get; } = results;

        public Dictionary<int, List<(string Term, double Contribution)>>? Breakdowns { get; } = breakdowns;
    }
}
