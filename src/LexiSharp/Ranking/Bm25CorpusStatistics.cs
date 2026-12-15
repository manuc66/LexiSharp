using LexiSharp.Linguistics;

namespace LexiSharp.Ranking;

/// <summary>
/// An immutable snapshot of the corpus-level statistics Okapi BM25 needs: document count,
/// average document length and document frequency per term.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="Bm25Reranker"/> built without statistics uses the shortlist it is handed as its
/// corpus, which is enough to rank an arbitrary list of texts but makes the inverse document
/// frequencies depend on which candidates happen to be on that shortlist. Build this snapshot once
/// from the full corpus when the shortlist is a slice of a larger collection, then pass it to the
/// reranker: every query is scored against the same corpus-wide figures.
/// </para>
/// <para>
/// <see cref="DocumentCount"/> counts every document, including documents whose text yields no
/// tokens, and <see cref="AverageDocumentLength"/> divides <see cref="CorpusTokenCount"/> by that
/// count — the same conventions as the in-memory index by default. Build the snapshot with the same
/// <see cref="ITokenizer"/> the reranker uses, or the query terms and the recorded terms will not
/// match.
/// </para>
/// <para>
/// The snapshot is immutable once built and safe for concurrent reads from multiple queries.
/// </para>
/// </remarks>
public sealed class Bm25CorpusStatistics
{
    private readonly IReadOnlyDictionary<string, int> _documentFrequencies;

    /// <summary>An empty corpus: zero documents, zero tokens, no terms.</summary>
    public static Bm25CorpusStatistics Empty { get; } = new(
        0,
        0,
        0,
        new Dictionary<string, int>(StringComparer.Ordinal));

    private Bm25CorpusStatistics(
        int documentCount,
        long corpusTokenCount,
        double averageDocumentLength,
        IReadOnlyDictionary<string, int> documentFrequencies)
    {
        DocumentCount = documentCount;
        CorpusTokenCount = corpusTokenCount;
        AverageDocumentLength = averageDocumentLength;
        _documentFrequencies = documentFrequencies;
        VocabularySize = documentFrequencies.Count;
    }

    /// <summary>Number of documents the statistics were built from.</summary>
    public int DocumentCount { get; }

    /// <summary>Total number of tokens across all documents in the corpus.</summary>
    public long CorpusTokenCount { get; }

    /// <summary>
    /// Average number of tokens per document; <c>0</c> for an empty corpus.
    /// </summary>
    public double AverageDocumentLength { get; }

    /// <summary>Number of distinct terms seen in the corpus.</summary>
    public int VocabularySize { get; }

    /// <summary>The number of documents containing <paramref name="term"/>, or <c>0</c> when absent.</summary>
    /// <param name="term">A normalized term, as produced by the tokenizer used to build the snapshot.</param>
    public int DocumentFrequency(string term)
    {
        ArgumentNullException.ThrowIfNull(term);

        return _documentFrequencies.TryGetValue(term, out int frequency) ? frequency : 0;
    }

    /// <summary>
    /// Tokenizes <paramref name="documents"/> and builds their BM25 corpus statistics in one pass.
    /// </summary>
    /// <param name="documents">The texts of the corpus, in any order.</param>
    /// <param name="tokenizer">
    /// Tokenizer used to split each document. Pass the one the reranker will use; left null this
    /// falls back to <see cref="Tokenizer.Default"/>.
    /// </param>
    /// <returns>An immutable statistics snapshot.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="documents"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="documents"/> contains a null element.</exception>
    public static Bm25CorpusStatistics Create(
        IEnumerable<string> documents,
        ITokenizer? tokenizer = null)
    {
        ArgumentNullException.ThrowIfNull(documents);

        var builder = new Builder(tokenizer ?? Tokenizer.Default);

        foreach (string text in documents)
            builder.Add(text, nameof(documents));

        return builder.Build();
    }

    /// <summary>
    /// Asynchronous counterpart of <see cref="Create"/>: reads an <see cref="IAsyncEnumerable{T}"/>
    /// of texts and builds the same immutable snapshot without blocking the caller's stream.
    /// </summary>
    /// <param name="documents">The texts of the corpus, in any order.</param>
    /// <param name="tokenizer">
    /// Tokenizer used to split each document; left null this falls back to
    /// <see cref="Tokenizer.Default"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels enumeration and building.</param>
    /// <returns>An immutable statistics snapshot.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="documents"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="documents"/> contains a null element.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static async Task<Bm25CorpusStatistics> CreateAsync(
        IAsyncEnumerable<string> documents,
        ITokenizer? tokenizer = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);

        cancellationToken.ThrowIfCancellationRequested();

        var builder = new Builder(tokenizer ?? Tokenizer.Default);
        IAsyncEnumerator<string> enumerator = documents.GetAsyncEnumerator(cancellationToken);

        try
        {
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                builder.Add(enumerator.Current, nameof(documents));
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }

        return builder.Build();
    }

    /// <summary>Mutable accumulation pass; only <see cref="Build"/> returns an immutable snapshot.</summary>
    private sealed class Builder
    {
        private readonly ITokenizer _tokenizer;
        private readonly List<string> _tokens = [];
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _documentFrequencies = new(StringComparer.Ordinal);
        private int _documentCount;
        private long _corpusTokenCount;

        public Builder(ITokenizer tokenizer) => _tokenizer = tokenizer;

        public void Add(string? text, string parameterName)
        {
            if (text is null)
                throw new ArgumentException("Documents must not contain null text.", parameterName);

            _tokens.Clear();
            _tokenizer.TokenizeInto(text.AsSpan(), _tokens);

            _documentCount++;
            _corpusTokenCount += _tokens.Count;

            if (_tokens.Count == 0)
                return;

            _seen.Clear();

            foreach (string term in _tokens)
            {
                if (_seen.Add(term))
                    _documentFrequencies[term] = _documentFrequencies.GetValueOrDefault(term) + 1;
            }
        }

        public Bm25CorpusStatistics Build()
        {
            double averageLength = _documentCount == 0
                ? 0
                : (double)_corpusTokenCount / _documentCount;

            return new Bm25CorpusStatistics(
                _documentCount,
                _corpusTokenCount,
                averageLength,
                _documentFrequencies);
        }
    }
}
