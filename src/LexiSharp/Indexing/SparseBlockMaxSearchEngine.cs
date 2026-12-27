using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;

using LexiSharp.Core;
using LexiSharp.Ranking;

namespace LexiSharp.Indexing;

/// <summary>
/// Document order used by <see cref="SparseBlockMaxSearchEngine"/> to group postings into
/// block-maximum windows.
/// </summary>
public enum SparseBlockOrder
{
    /// <summary>
    /// Keep the order the entries were passed in. The control order: documents that happen to be
    /// adjacent share a block even when their sparse vectors are unrelated.
    /// </summary>
    Insertion = 0,

    /// <summary>
    /// Group similar sparse vectors by a deterministic sparse k-means clustering, then by dominant
    /// term. The default, because clustering raises how tight the per-block maxima are and therefore
    /// how many blocks a query can skip.
    /// </summary>
    Cluster = 1,
}

/// <summary>
/// Weight representation stored in a <see cref="SparseBlockMaxSearchEngine"/> snapshot.
/// </summary>
public enum SparseBlockPrecision
{
    /// <summary>
    /// Exact <see cref="float"/> weights. The default; scores agree with
    /// <see cref="SparseTextSearchEngine"/> up to floating-point summation order.
    /// </summary>
    Float32 = 0,

    /// <summary>
    /// Document weights quantized to <c>0..255</c> relative to the corpus maximum and multiplied by
    /// unquantized query weights. Smaller layout and less memory; scores are in the quantized
    /// scale (<c>0..255</c> per term), not the original weight scale.
    /// </summary>
    Uint8 = 1,
}

/// <summary>
/// Execution plan chosen for one sparse query.
/// </summary>
public enum SparseBlockQueryPlan
{
    /// <summary>
    /// Let the engine pick between the block-max traversal and the inverted posting fold from the
    /// calibrated query-cost estimate. The default.
    /// </summary>
    Auto = 0,

    /// <summary>
    /// Always run the block-max traversal, even when the posting fold would be cheaper. Use this
    /// to measure or pin the block-max algorithm itself.
    /// </summary>
    BlockMax = 1,

    /// <summary>
    /// Always fold the inverted postings without block bounds. Use this to pin the exhaustive
    /// sparse scoring path.
    /// </summary>
    PostingFold = 2,
}

/// <summary>
/// Configuration for <see cref="SparseBlockMaxSearchEngine"/>.
/// </summary>
public sealed record SparseBlockMaxOptions
{
    /// <summary>The defaults: blocks of 8 documents, clustered order, exact Float32 weights, automatic plan.</summary>
    public static SparseBlockMaxOptions Default { get; } = new();

    /// <summary>Number of documents per block-maximum block. Must be positive; default: 8.</summary>
    public int BlockSize { get; init; } = 8;

    /// <summary>Document order before blocks are cut. Default: <see cref="SparseBlockOrder.Cluster"/>.</summary>
    public SparseBlockOrder Order { get; init; } = SparseBlockOrder.Cluster;

    /// <summary>Stored weight precision. Default: <see cref="SparseBlockPrecision.Float32"/>.</summary>
    public SparseBlockPrecision Precision { get; init; } = SparseBlockPrecision.Float32;

    /// <summary>Execution plan selection. Default: <see cref="SparseBlockQueryPlan.Auto"/>.</summary>
    public SparseBlockQueryPlan Plan { get; init; } = SparseBlockQueryPlan.Auto;
}

/// <summary>
/// Immutable in-memory sparse search engine with block-max pruning over an ordered snapshot.
/// </summary>
/// <remarks>
/// <para>
/// The engine is built once from stored sparse vectors (<see cref="SparseIndexEntry"/>), as
/// <see cref="SparseTextSearchEngine.Import"/> produces, and only queries call the
/// <see cref="ISparseEmbeddingProvider"/>. It never writes: <see cref="Index"/>,
/// <see cref="Add"/>, <see cref="Remove"/> and <see cref="Clear"/> throw
/// <see cref="NotSupportedException"/>. Concurrent <see cref="Search"/> calls are supported; the
/// query-embedding cache is concurrent and every scratch buffer is rented per call.
/// </para>
/// <para>
/// Documents are laid out in the configured <see cref="SparseBlockOrder"/> and cut into blocks of
/// <see cref="SparseBlockMaxOptions.BlockSize"/>. Each term keeps a sparse CSR list of the blocks
/// where it occurs and the maximum impact in each block — never a dense term × block array. For a
/// query, a block's upper bound is the sum over query terms of <c>queryWeight × blockMax</c>; blocks
/// are visited in descending bound order and skipped once the bound cannot beat the current
/// <c>Offset + Limit</c> window threshold. Filters and id exclusions are checked before a document
/// is scored.
/// </para>
/// <para>
/// With <see cref="SparseBlockPrecision.Float32"/> the ranking and scores match
/// <see cref="SparseTextSearchEngine"/> (scores within floating-point summation order). With
/// <see cref="SparseBlockPrecision.Uint8"/> document weights are quantized once at build time to
/// <c>0..255</c> relative to the corpus maximum; zero-quantized terms are dropped and scores use
/// that quantized scale.
/// </para>
/// </remarks>
public sealed class SparseBlockMaxSearchEngine : ITextSearchEngine, IQuerySyntaxSupport
{
    private const int QueryEmbeddingCacheCapacity = 64;

    private readonly ISparseEmbeddingProvider _embeddings;
    private readonly SparseBlockMaxOptions _options;
    private readonly Dictionary<string, int> _termIds;
    private readonly int _termCount;
    private readonly SearchDocument[] _documentArray;
    private readonly ReadOnlyCollection<SearchDocument> _documents;
    private readonly int[] _order;
    private readonly int[] _postingOffsets;
    private readonly int[] _postingPositions;
    private readonly float[]? _postingFloatWeights;
    private readonly byte[]? _postingByteWeights;
    private readonly int _blockCount;
    private readonly double _quantizationMaxWeight;
    private readonly int[] _blockOffsets;
    private readonly int[] _blockIds;
    private readonly int[] _blockPostingStarts;
    private readonly float[]? _floatMaxima;
    private readonly byte[]? _byteMaxima;
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, float>> _queryCache = new(StringComparer.Ordinal);
    private readonly Func<int, SearchDocument?> _documentAt;
    private readonly Func<int, string?> _idAt;

    /// <summary>
    /// Builds an immutable snapshot from stored sparse vectors.
    /// </summary>
    /// <param name="entries">
    /// Documents with their sparse vectors, as produced by <see cref="SparseTextSearchEngine.Export"/>
    /// or by a persistence layer. Entered in insertion order; a duplicate document id replaces the
    /// earlier vector in the same ordinal slot, mirroring <see cref="SparseTextSearchEngine.Import"/>.
    /// </param>
    /// <param name="embeddings">External sparse embedding producer used for incoming queries.</param>
    /// <param name="options">Layout and precision options; null selects <see cref="SparseBlockMaxOptions.Default"/>.</param>
    /// <exception cref="ArgumentNullException">An argument, entry, document or weight map is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="SparseBlockMaxOptions.BlockSize"/> is not positive or an enum option is undefined.
    /// </exception>
    public SparseBlockMaxSearchEngine(
        IEnumerable<SparseIndexEntry> entries,
        ISparseEmbeddingProvider embeddings,
        SparseBlockMaxOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(embeddings);

        options ??= SparseBlockMaxOptions.Default;

        if (options.BlockSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.BlockSize, "BlockSize must be positive.");

        if (!Enum.IsDefined(typeof(SparseBlockOrder), options.Order))
            throw new ArgumentOutOfRangeException(nameof(options), options.Order, "Unknown block order.");

        if (!Enum.IsDefined(typeof(SparseBlockPrecision), options.Precision))
            throw new ArgumentOutOfRangeException(nameof(options), options.Precision, "Unknown block precision.");

        if (!Enum.IsDefined(typeof(SparseBlockQueryPlan), options.Plan))
            throw new ArgumentOutOfRangeException(nameof(options), options.Plan, "Unknown query plan.");

        IReadOnlyList<SparseIndexEntry> list = entries as IReadOnlyList<SparseIndexEntry> ?? [.. entries];

        foreach (SparseIndexEntry entry in list)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentNullException.ThrowIfNull(entry.Document);
            ArgumentNullException.ThrowIfNull(entry.Weights);
        }

        _embeddings = embeddings;
        _options = options;
        _termIds = new Dictionary<string, int>(StringComparer.Ordinal);
        _documentAt = DocumentAt;
        _idAt = IdAt;

        var docList = new List<DocVector>(list.Count);
        var documentList = new List<SearchDocument>(list.Count);
        var ordinalById = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (SparseIndexEntry entry in list)
        {
            var termIds = new List<int>(entry.Weights.Count);
            var weights = new List<float>(entry.Weights.Count);

            foreach ((string term, float weight) in entry.Weights)
            {
                if (string.IsNullOrEmpty(term) || !float.IsFinite(weight) || weight <= 0)
                    continue;

                if (!_termIds.TryGetValue(term, out int termId))
                {
                    termId = _termIds.Count;
                    _termIds.Add(term, termId);
                }

                termIds.Add(termId);
                weights.Add(weight);
            }

            int[] ids = [.. termIds];
            float[] values = [.. weights];
            Array.Sort(ids, values);
            var vector = new DocVector(ids, values);

            if (ordinalById.TryGetValue(entry.Document.Id, out int ordinal))
            {
                docList[ordinal] = vector;
                documentList[ordinal] = entry.Document;
            }
            else
            {
                ordinal = docList.Count;
                ordinalById.Add(entry.Document.Id, ordinal);
                docList.Add(vector);
                documentList.Add(entry.Document);
            }
        }

        _termCount = _termIds.Count;
        _documentArray = [.. documentList];
        _documents = Array.AsReadOnly(_documentArray);
        DocVector[] docs = [.. docList];

        _quantizationMaxWeight = options.Precision == SparseBlockPrecision.Uint8
            ? QuantizeDocuments(docs)
            : 0;

        _order = options.Order == SparseBlockOrder.Cluster
            ? BuildClusterOrder(docs, _termCount)
            : IdentityOrder(docs.Length);

        int documentCount = docs.Length;
        _blockCount = documentCount == 0
            ? 0
            : (int)(((long)documentCount + options.BlockSize - 1) / options.BlockSize);

        SparseLayout layout = BuildLayout(
            docs,
            _order,
            options.BlockSize,
            _blockCount,
            _termCount,
            options.Precision);
        _postingOffsets = layout.PostingOffsets;
        _postingPositions = layout.PostingPositions;
        _postingFloatWeights = layout.PostingFloatWeights;
        _postingByteWeights = layout.PostingByteWeights;
        _blockOffsets = layout.BlockOffsets;
        _blockIds = layout.BlockIds;
        _blockPostingStarts = layout.BlockPostingStarts;
        _floatMaxima = layout.FloatMaxima;
        _byteMaxima = layout.ByteMaxima;
    }

    internal SparseBlockMaxSearchEngine(
        SparseBlockMaxStorageSnapshot snapshot,
        ISparseEmbeddingProvider embeddings)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(embeddings);
        _embeddings = embeddings;
        _options = snapshot.Options;
        _documentArray = snapshot.Documents;
        _documents = Array.AsReadOnly(_documentArray);
        _order = snapshot.Order;
        _termCount = snapshot.TermNames.Length;
        _termIds = new Dictionary<string, int>(_termCount, StringComparer.Ordinal);
        for (int i = 0; i < snapshot.TermNames.Length; i++)
            _termIds[snapshot.TermNames[i]] = i;
        _blockCount = snapshot.BlockCount;
        _quantizationMaxWeight = snapshot.QuantizationMaxWeight;
        _postingOffsets = snapshot.PostingOffsets;
        _postingPositions = snapshot.PostingPositions;
        _postingFloatWeights = snapshot.PostingFloatWeights;
        _postingByteWeights = snapshot.PostingByteWeights;
        _blockOffsets = snapshot.BlockOffsets;
        _blockIds = snapshot.BlockIds;
        _blockPostingStarts = snapshot.BlockPostingStarts;
        _floatMaxima = snapshot.FloatMaxima;
        _byteMaxima = snapshot.ByteMaxima;
        _documentAt = DocumentAt;
        _idAt = IdAt;
    }

    internal SparseBlockMaxStorageSnapshot ExportStorageSnapshot()
    {
        var names = new string[_termCount];
        foreach ((string name, int id) in _termIds)
            names[id] = name;

        return new SparseBlockMaxStorageSnapshot
        {
            Documents = _documentArray,
            TermNames = names,
            Order = _order,
            Options = _options,
            QuantizationMaxWeight = _quantizationMaxWeight,
            BlockCount = _blockCount,
            PostingOffsets = _postingOffsets,
            PostingPositions = _postingPositions,
            PostingFloatWeights = _postingFloatWeights,
            PostingByteWeights = _postingByteWeights,
            BlockOffsets = _blockOffsets,
            BlockIds = _blockIds,
            BlockPostingStarts = _blockPostingStarts,
            FloatMaxima = _floatMaxima,
            ByteMaxima = _byteMaxima,
        };
    }

    /// <inheritdoc />
    public QueryFeatures SupportedQueryFeatures => QueryFeatures.None;

    /// <summary>The options this snapshot was built with.</summary>
    public SparseBlockMaxOptions Options => _options;

    /// <summary>Documents in the snapshot, in insertion order.</summary>
    public IReadOnlyCollection<SearchDocument> Documents => _documents;

    /// <summary>Number of indexed documents.</summary>
    public int Count => _documentArray.Length;

    /// <summary>Number of distinct storable terms in the snapshot vocabulary.</summary>
    public int VocabularySize => _termCount;

    /// <summary>Number of block-maximum blocks in the layout.</summary>
    public int BlockCount => _blockCount;

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The snapshot is immutable.</exception>
    public void Index(IEnumerable<SearchDocument> documents) => throw new NotSupportedException(WriteMessage);

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The snapshot is immutable.</exception>
    public void Add(SearchDocument document) => throw new NotSupportedException(WriteMessage);

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The snapshot is immutable.</exception>
    public bool Remove(string documentId) => throw new NotSupportedException(WriteMessage);

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The snapshot is immutable.</exception>
    public void Clear() => throw new NotSupportedException(WriteMessage);

    /// <inheritdoc />
    public IReadOnlyList<SearchResult> Search(
        string query,
        SearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return SearchAsync(query, options, cancellationToken).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Writes the ranked sparse page into a caller-owned buffer, returning the number of rows
    /// written.
    /// </summary>
    /// <param name="query">Raw query text.</param>
    /// <param name="destination">Buffer that receives the ranked page, best first.</param>
    /// <param name="options">Optional search options.</param>
    /// <param name="cancellationToken">Token to cancel the search.</param>
    public int SearchInto(
        string query,
        Span<SearchResult> destination,
        SearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return SearchIntoCore(query, destination, options, cancellationToken);
    }

    /// <inheritdoc />
    public int SearchInto(
        ReadOnlySpan<char> query,
        Span<SearchResult> destination,
        SearchOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SearchIntoCore(query.ToString(), destination, options, cancellationToken);

    /// <summary>
    /// Embeds the query and returns the documents ranked by sparse dot product.
    /// </summary>
    /// <param name="query">Raw query text.</param>
    /// <param name="options">Optional search options.</param>
    /// <param name="cancellationToken">Token to cancel the search.</param>
    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query,
        SearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        options ??= SearchOptions.Default;

        if (options.IsEmpty || string.IsNullOrWhiteSpace(query))
            return Array.Empty<SearchResult>();

        if (options.ParseQuerySyntax)
            QuerySyntax.EnsureSupported(query, SupportedQueryFeatures, nameof(SparseBlockMaxSearchEngine), options.KnownFields);

        if (_documentArray.Length == 0)
            return Array.Empty<SearchResult>();

        IReadOnlyDictionary<string, float>? queryVector =
            await EmbedQueryAsync(query, cancellationToken).ConfigureAwait(false);

        return Rank(queryVector, options, default, writeInto: false).AsList();
    }

    private int SearchIntoCore(
        string query,
        Span<SearchResult> destination,
        SearchOptions? options,
        CancellationToken cancellationToken)
    {
        options ??= SearchOptions.Default;

        if (options.IsEmpty || string.IsNullOrWhiteSpace(query))
            return 0;

        if (options.ParseQuerySyntax)
            QuerySyntax.EnsureSupported(query, SupportedQueryFeatures, nameof(SparseBlockMaxSearchEngine), options.KnownFields);

        if (_documentArray.Length == 0)
            return 0;

        IReadOnlyDictionary<string, float>? queryVector =
            _queryCache.TryGetValue(query, out IReadOnlyDictionary<string, float>? cached)
                ? cached
                : EmbedQuery(query, cancellationToken);

        return Rank(queryVector, options, destination, writeInto: true).Count;
    }

    private async Task<IReadOnlyDictionary<string, float>?> EmbedQueryAsync(
        string text,
        CancellationToken cancellationToken)
    {
        if (_queryCache.TryGetValue(text, out IReadOnlyDictionary<string, float>? cached))
            return cached;

        IReadOnlyDictionary<string, float>? computed =
            await _embeddings.GetSparseEmbeddingAsync(text, EmbeddingUse.Query, cancellationToken)
                .ConfigureAwait(false);

        CacheQueryVector(text, computed);
        return computed;
    }

    private IReadOnlyDictionary<string, float>? EmbedQuery(string text, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, float>? computed =
            _embeddings.GetSparseEmbeddingAsync(text, EmbeddingUse.Query, cancellationToken)
                .GetAwaiter()
                .GetResult();

        CacheQueryVector(text, computed);
        return computed;
    }

    private void CacheQueryVector(string query, IReadOnlyDictionary<string, float>? vector)
    {
        if (vector is null)
            return;

        if (_queryCache.Count >= QueryEmbeddingCacheCapacity)
            _queryCache.Clear();

        _queryCache[query] = vector;
    }

    private SearchDocument? DocumentAt(int ordinal) =>
        ordinal >= 0 && ordinal < _documentArray.Length ? _documentArray[ordinal] : null;

    private string? IdAt(int ordinal) => DocumentAt(ordinal)?.Id;

    private static double QuantizeDocuments(DocVector[] docs)
    {
        double maxWeight = 0;

        foreach (DocVector doc in docs)
        {
            foreach (float weight in doc.Weights)
            {
                if (weight > maxWeight)
                    maxWeight = weight;
            }
        }

        if (maxWeight <= 0)
        {
            foreach (DocVector doc in docs)
            {
                doc.QuantizedTermIds = [];
                doc.QuantizedWeights = [];
            }

            return 0;
        }

        foreach (DocVector doc in docs)
        {
            var quantizedTermIds = new List<int>(doc.TermIds.Length);
            var quantizedWeights = new List<byte>(doc.Weights.Length);

            for (int i = 0; i < doc.TermIds.Length; i++)
            {
                int value = (int)Math.Round(doc.Weights[i] * 255.0 / maxWeight, MidpointRounding.AwayFromZero);
                byte quantized = (byte)Math.Clamp(value, 0, 255);

                if (quantized > 0)
                {
                    quantizedTermIds.Add(doc.TermIds[i]);
                    quantizedWeights.Add(quantized);
                }
            }

            doc.QuantizedTermIds = [.. quantizedTermIds];
            doc.QuantizedWeights = [.. quantizedWeights];
        }

        return maxWeight;
    }

    private ResultPage Rank(
        IReadOnlyDictionary<string, float>? queryVector,
        SearchOptions options,
        Span<SearchResult> destination,
        bool writeInto)
    {
        if (queryVector is null || queryVector.Count == 0 || _documentArray.Length == 0)
            return ResultPage.Empty;

        var queryTerms = new List<(int TermId, float Weight)>(queryVector.Count);
        long postingEntries = 0;
        long blockEntries = 0;

        foreach ((string term, float weight) in queryVector)
        {
            if (!float.IsFinite(weight) || weight <= 0)
                continue;

            if (_termIds.TryGetValue(term, out int termId))
            {
                queryTerms.Add((termId, weight));
                postingEntries += _postingOffsets[termId + 1] - _postingOffsets[termId];
                blockEntries += _blockOffsets[termId + 1] - _blockOffsets[termId];
            }
        }

        if (queryTerms.Count == 0)
            return ResultPage.Empty;

        bool usePostingFold = _options.Plan switch
        {
            SparseBlockQueryPlan.PostingFold => true,
            SparseBlockQueryPlan.BlockMax => false,
            _ => SparseQueryPlanner.PrefersPostingFold(
                _options.BlockSize,
                queryTerms.Count,
                postingEntries,
                blockEntries),
        };

        int documentCount = _documentArray.Length;
        int window = options.WindowFor(documentCount);
        bool needsFilter = options.HasFilters
            || options.ExcludedDocumentIds is { Count: > 0 };
        bool[]? eligible = null;

        if (needsFilter)
        {
            eligible = ArrayPool<bool>.Shared.Rent(documentCount);

            for (int ordinal = 0; ordinal < documentCount; ordinal++)
                eligible[ordinal] = options.PassesFilters(_documentArray[ordinal]);
        }

        float[]? queryWeights = null;
        double[]? bounds = null;
        int[]? heads = null;
        int[]? blockNext = null;
        int[]? entryTerms = null;
        int[]? entryNext = null;
        double[]? blockScores = null;

        try
        {
            if (usePostingFold)
                return RankPostingFold(queryTerms, options, window, eligible, destination, writeInto);

            queryWeights = ArrayPool<float>.Shared.Rent(_termCount);
            Array.Clear(queryWeights, 0, _termCount);

            foreach ((int termId, float weight) in queryTerms)
                queryWeights[termId] = weight;

            bounds = ArrayPool<double>.Shared.Rent(_blockCount);
            Array.Clear(bounds, 0, _blockCount);
            heads = ArrayPool<int>.Shared.Rent(_blockCount);
            blockNext = ArrayPool<int>.Shared.Rent(_blockCount);

            int entryCapacity = 0;

            foreach ((int termId, float weight) in queryTerms)
                entryCapacity += _blockOffsets[termId + 1] - _blockOffsets[termId];

            entryTerms = ArrayPool<int>.Shared.Rent(Math.Max(entryCapacity, 1));
            entryNext = ArrayPool<int>.Shared.Rent(Math.Max(entryCapacity, 1));
            int[]? entrySources = ArrayPool<int>.Shared.Rent(Math.Max(entryCapacity, 1));
            int entryCount = 0;
            var touchedBlocks = new List<int>(Math.Min(_blockCount, 256));

            try
            {
                if (_options.Precision == SparseBlockPrecision.Float32)
                {
                    float[] maxima = _floatMaxima!;

                    foreach ((int termId, float weight) in queryTerms)
                    {
                        int start = _blockOffsets[termId];
                        int end = _blockOffsets[termId + 1];

                        for (int p = start; p < end; p++)
                        {
                            int block = _blockIds[p];
                            double contribution = (double)weight * maxima[p];

                            if (bounds[block] == 0)
                            {
                                touchedBlocks.Add(block);
                                heads[block] = -1;
                            }

                            bounds[block] += contribution;
                            entryTerms[entryCount] = termId;
                            entrySources[entryCount] = p;
                            entryNext[entryCount] = heads[block];
                            heads[block] = entryCount;
                            entryCount++;
                        }
                    }
                }
                else
                {
                    byte[] maxima = _byteMaxima!;

                    foreach ((int termId, float weight) in queryTerms)
                    {
                        int start = _blockOffsets[termId];
                        int end = _blockOffsets[termId + 1];

                        for (int p = start; p < end; p++)
                        {
                            int block = _blockIds[p];
                            double contribution = (double)weight * maxima[p];

                            if (bounds[block] == 0)
                            {
                                touchedBlocks.Add(block);
                                heads[block] = -1;
                            }

                            bounds[block] += contribution;
                            entryTerms[entryCount] = termId;
                            entrySources[entryCount] = p;
                            entryNext[entryCount] = heads[block];
                            heads[block] = entryCount;
                            entryCount++;
                        }
                    }
                }

                blockScores = ArrayPool<double>.Shared.Rent(_options.BlockSize);
                using var top = TopRankedWindow.Rent(
                    window,
                    options.TieBreak,
                    _documentAt,
                    _idAt,
                    ordinalsAreInsertionPositions: true);

                if (touchedBlocks.Count > 0)
                {
                    double maxBound = 0;

                    foreach (int block in touchedBlocks)
                    {
                        if (bounds[block] > maxBound)
                            maxBound = bounds[block];
                    }

                    if (maxBound > 0)
                    {
                        double scale = maxBound / 255.0;
                        Span<int> bucketHeads = stackalloc int[256];
                        bucketHeads.Fill(-1);

                        foreach (int block in touchedBlocks)
                        {
                            double bound = bounds[block];

                            if (bound <= 0)
                                continue;

                            int bucket = (int)(bound / scale);

                            if (bucket > 255)
                                bucket = 255;

                            if (bucket < 0)
                                bucket = 0;

                            blockNext[block] = bucketHeads[bucket];
                            bucketHeads[bucket] = block;
                        }

                        double minimumScore = options.MinimumScore;
                        int blockSize = _options.BlockSize;

                        for (int bucket = 255; bucket >= 0; bucket--)
                        {
                            int head = bucketHeads[bucket];

                            if (head < 0)
                                continue;

                            double bucketUpper = (bucket + 1) * scale;
                            double threshold = top.Count >= window ? top.WorstScore : 0;

                            if (threshold > 0 && bucketUpper * (1 + 1e-12) < threshold)
                                break;

                            for (int block = head; block >= 0; block = blockNext[block])
                            {
                                double bound = bounds[block];
                                threshold = top.Count >= window ? top.WorstScore : 0;

                                if (threshold > 0 && bound * (1 + 1e-12) < threshold)
                                    continue;

                                int blockStart = block * blockSize;
                                int blockEnd = Math.Min(blockStart + blockSize, documentCount);
                                int length = blockEnd - blockStart;
                                Array.Clear(blockScores, 0, length);

                                for (int entry = heads[block]; entry >= 0; entry = entryNext[entry])
                                {
                                    int termId = entryTerms[entry];
                                    double queryWeight = queryWeights[termId];
                                    int source = entrySources[entry];
                                    int termLast = _blockOffsets[termId + 1];
                                    int postingStart = _blockPostingStarts[source];
                                    int postingEnd = source + 1 < termLast
                                        ? _blockPostingStarts[source + 1]
                                        : _postingOffsets[termId + 1];

                                    if (_options.Precision == SparseBlockPrecision.Float32)
                                    {
                                        float[] weights = _postingFloatWeights!;

                                        for (int p = postingStart; p < postingEnd; p++)
                                        {
                                            int position = _postingPositions[p];
                                            int ordinal = _order[position];

                                            if (eligible is not null && !eligible[ordinal])
                                                continue;

                                            blockScores[position - blockStart] += queryWeight * weights[p];
                                        }
                                    }
                                    else
                                    {
                                        byte[] weights = _postingByteWeights!;

                                        for (int p = postingStart; p < postingEnd; p++)
                                        {
                                            int position = _postingPositions[p];
                                            int ordinal = _order[position];

                                            if (eligible is not null && !eligible[ordinal])
                                                continue;

                                            blockScores[position - blockStart] += queryWeight * weights[p];
                                        }
                                    }
                                }

                                for (int offset = 0; offset < length; offset++)
                                {
                                    double score = blockScores[offset];

                                    if (!(score > 0) || score < minimumScore)
                                        continue;

                                    top.Add(score, _order[blockStart + offset]);
                                }
                            }
                        }
                    }
                }

                return CutPage(top, options, destination, writeInto);
            }
            finally
            {
                if (entrySources is not null)
                    ArrayPool<int>.Shared.Return(entrySources);
            }
        }
        finally
        {
            if (eligible is not null)
                ArrayPool<bool>.Shared.Return(eligible);

            if (queryWeights is not null)
                ArrayPool<float>.Shared.Return(queryWeights);

            if (bounds is not null)
                ArrayPool<double>.Shared.Return(bounds);

            if (heads is not null)
                ArrayPool<int>.Shared.Return(heads);

            if (blockNext is not null)
                ArrayPool<int>.Shared.Return(blockNext);

            if (entryTerms is not null)
                ArrayPool<int>.Shared.Return(entryTerms);

            if (entryNext is not null)
                ArrayPool<int>.Shared.Return(entryNext);

            if (blockScores is not null)
                ArrayPool<double>.Shared.Return(blockScores);
        }
    }

    /// <summary>
    /// Exhaustive inverted posting fold: every posting of the query terms is accumulated into the
    /// ordinal-indexed score accumulator, then the same top-k window cuts the page. Used when the
    /// calibrated planner finds the block-max traversal's entry setup more expensive than folding
    /// the postings directly.
    /// </summary>
    private ResultPage RankPostingFold(
        List<(int TermId, float Weight)> queryTerms,
        SearchOptions options,
        int window,
        bool[]? eligible,
        Span<SearchResult> destination,
        bool writeInto)
    {
        using var scores = ScoreAccumulator.Rent(_documentArray.Length);

        if (_options.Precision == SparseBlockPrecision.Float32)
        {
            float[] weights = _postingFloatWeights!;

            if (eligible is null)
            {
                foreach ((int termId, float weight) in queryTerms)
                {
                    int start = _postingOffsets[termId];
                    int end = _postingOffsets[termId + 1];

                    for (int p = start; p < end; p++)
                        scores.Record(_order[_postingPositions[p]], (double)weight * weights[p]);
                }
            }
            else
            {
                foreach ((int termId, float weight) in queryTerms)
                {
                    int start = _postingOffsets[termId];
                    int end = _postingOffsets[termId + 1];

                    for (int p = start; p < end; p++)
                    {
                        int ordinal = _order[_postingPositions[p]];

                        if (eligible[ordinal])
                            scores.Record(ordinal, (double)weight * weights[p]);
                    }
                }
            }
        }
        else
        {
            byte[] weights = _postingByteWeights!;

            if (eligible is null)
            {
                foreach ((int termId, float weight) in queryTerms)
                {
                    int start = _postingOffsets[termId];
                    int end = _postingOffsets[termId + 1];

                    for (int p = start; p < end; p++)
                        scores.Record(_order[_postingPositions[p]], (double)weight * weights[p]);
                }
            }
            else
            {
                foreach ((int termId, float weight) in queryTerms)
                {
                    int start = _postingOffsets[termId];
                    int end = _postingOffsets[termId + 1];

                    for (int p = start; p < end; p++)
                    {
                        int ordinal = _order[_postingPositions[p]];

                        if (eligible[ordinal])
                            scores.Record(ordinal, (double)weight * weights[p]);
                    }
                }
            }
        }

        using var top = TopRankedWindow.Rent(
            window,
            options.TieBreak,
            _documentAt,
            _idAt,
            ordinalsAreInsertionPositions: true);

        double minimumScore = options.MinimumScore;

        for (int i = 0; i < scores.Count; i++)
        {
            int ordinal = scores.OrdinalAt(i);
            double score = scores[ordinal];

            if (!(score > 0) || score < minimumScore)
                continue;

            top.Add(score, ordinal);
        }

        return CutPage(top, options, destination, writeInto);
    }

    private static ResultPage CutPage(
        TopRankedWindow top,
        SearchOptions options,
        Span<SearchResult> destination,
        bool writeInto)
    {
        int skip = Math.Min(options.Offset, top.Count);
        int available = Math.Min(options.Limit, top.Count - skip);
        SearchResult[]? allocated = null;
        Span<SearchResult> page;

        if (writeInto)
            page = destination[..Math.Min(available, destination.Length)];
        else
        {
            allocated = new SearchResult[available];
            page = allocated;
        }

        top.CopyBestTo(page, skip, page.Length);

        if (options.Trace is { } trace)
            trace.RecordScoreStage("SparseBlockMax", page);

        return allocated is not null ? ResultPage.Of(allocated) : ResultPage.Of(page);
    }

    private static SparseLayout BuildLayout(
        DocVector[] docs,
        int[] order,
        int blockSize,
        int blockCount,
        int termCount,
        SparseBlockPrecision precision)
    {
        int documentCount = docs.Length;
        var termCounts = new int[termCount];

        for (int position = 0; position < documentCount; position++)
        {
            DocVector doc = docs[order[position]];

            if (precision == SparseBlockPrecision.Float32)
            {
                for (int i = 0; i < doc.TermIds.Length; i++)
                    termCounts[doc.TermIds[i]]++;
            }
            else
            {
                int[] quantizedTermIds = doc.QuantizedTermIds!;

                for (int i = 0; i < quantizedTermIds.Length; i++)
                    termCounts[quantizedTermIds[i]]++;
            }
        }

        var postingOffsets = new int[termCount + 1];
        long postingTotal = 0;

        for (int term = 0; term < termCount; term++)
        {
            postingTotal += termCounts[term];

            if (postingTotal > int.MaxValue)
                throw new InvalidOperationException("Sparse postings exceed one int-indexed array.");

            postingOffsets[term + 1] = (int)postingTotal;
        }

        int totalPostings = (int)postingTotal;
        var postingPositions = new int[totalPostings];
        float[]? postingFloatWeights = precision == SparseBlockPrecision.Float32 ? new float[totalPostings] : null;
        byte[]? postingByteWeights = precision == SparseBlockPrecision.Uint8 ? new byte[totalPostings] : null;
        var cursors = new int[termCount];
        Array.Copy(postingOffsets, cursors, termCount);

        for (int position = 0; position < documentCount; position++)
        {
            DocVector doc = docs[order[position]];

            if (precision == SparseBlockPrecision.Float32)
            {
                for (int i = 0; i < doc.TermIds.Length; i++)
                {
                    int term = doc.TermIds[i];
                    int cursor = cursors[term]++;
                    postingPositions[cursor] = position;
                    postingFloatWeights![cursor] = doc.Weights[i];
                }
            }
            else
            {
                int[] quantizedTermIds = doc.QuantizedTermIds!;
                byte[] quantizedWeights = doc.QuantizedWeights!;

                for (int i = 0; i < quantizedTermIds.Length; i++)
                {
                    int term = quantizedTermIds[i];
                    int cursor = cursors[term]++;
                    postingPositions[cursor] = position;
                    postingByteWeights![cursor] = quantizedWeights[i];
                }
            }
        }

        var blockCounts = new int[termCount];
        long blockEntryTotal = 0;

        for (int term = 0; term < termCount; term++)
        {
            int start = postingOffsets[term];
            int end = postingOffsets[term + 1];
            int lastBlock = -1;

            for (int p = start; p < end; p++)
            {
                int block = postingPositions[p] / blockSize;

                if (block != lastBlock)
                {
                    blockCounts[term]++;
                    lastBlock = block;
                }
            }

            blockEntryTotal += blockCounts[term];

            if (blockEntryTotal > int.MaxValue)
                throw new InvalidOperationException("Sparse block-max entries exceed one int-indexed array.");
        }

        var blockOffsets = new int[termCount + 1];
        long running = 0;

        for (int term = 0; term < termCount; term++)
        {
            running += blockCounts[term];
            blockOffsets[term + 1] = (int)running;
        }

        int totalBlockEntries = (int)blockEntryTotal;
        var blockIds = new int[totalBlockEntries];
        var blockPostingStarts = new int[totalBlockEntries];
        float[]? floatMaxima = precision == SparseBlockPrecision.Float32 ? new float[totalBlockEntries] : null;
        byte[]? byteMaxima = precision == SparseBlockPrecision.Uint8 ? new byte[totalBlockEntries] : null;

        if (precision == SparseBlockPrecision.Float32)
        {
            float[] weights = postingFloatWeights!;
            float[] maxima = floatMaxima!;

            for (int term = 0; term < termCount; term++)
            {
                int start = postingOffsets[term];
                int end = postingOffsets[term + 1];
                int cursor = blockOffsets[term];
                int lastBlock = -1;
                int entryStart = start;
                float max = 0;

                for (int p = start; p < end; p++)
                {
                    int block = postingPositions[p] / blockSize;

                    if (block != lastBlock)
                    {
                        if (lastBlock >= 0)
                        {
                            blockIds[cursor] = lastBlock;
                            blockPostingStarts[cursor] = entryStart;
                            maxima[cursor] = max;
                            cursor++;
                        }

                        lastBlock = block;
                        entryStart = p;
                        max = 0;
                    }

                    if (weights[p] > max)
                        max = weights[p];
                }

                if (lastBlock >= 0)
                {
                    blockIds[cursor] = lastBlock;
                    blockPostingStarts[cursor] = entryStart;
                    maxima[cursor] = max;
                }
            }
        }
        else
        {
            byte[] weights = postingByteWeights!;
            byte[] maxima = byteMaxima!;

            for (int term = 0; term < termCount; term++)
            {
                int start = postingOffsets[term];
                int end = postingOffsets[term + 1];
                int cursor = blockOffsets[term];
                int lastBlock = -1;
                int entryStart = start;
                byte max = 0;

                for (int p = start; p < end; p++)
                {
                    int block = postingPositions[p] / blockSize;

                    if (block != lastBlock)
                    {
                        if (lastBlock >= 0)
                        {
                            blockIds[cursor] = lastBlock;
                            blockPostingStarts[cursor] = entryStart;
                            maxima[cursor] = max;
                            cursor++;
                        }

                        lastBlock = block;
                        entryStart = p;
                        max = 0;
                    }

                    if (weights[p] > max)
                        max = weights[p];
                }

                if (lastBlock >= 0)
                {
                    blockIds[cursor] = lastBlock;
                    blockPostingStarts[cursor] = entryStart;
                    maxima[cursor] = max;
                }
            }
        }

        return new SparseLayout(
            postingOffsets,
            postingPositions,
            postingFloatWeights,
            postingByteWeights,
            blockOffsets,
            blockIds,
            blockPostingStarts,
            floatMaxima,
            byteMaxima);
    }

    private static int[] IdentityOrder(int count)
    {
        var order = new int[count];

        for (int i = 0; i < count; i++)
            order[i] = i;

        return order;
    }

    /// <summary>
    /// Deterministic sparse k-means order: K ≈ documents / 64 clamped to [2, 128], five iterations
    /// of cosine assignment and centroid update, documents inside a cluster ordered by dominant term.
    /// </summary>
    private static int[] BuildClusterOrder(DocVector[] docs, int termCount)
    {
        int count = docs.Length;

        if (count < 4 || termCount == 0)
            return IdentityOrder(count);

        int clusters = Math.Min(Math.Clamp(count / 64, 2, 128), count);
        long slots = (long)termCount * clusters;

        if (slots > int.MaxValue)
            throw new InvalidOperationException(
                $"Sparse clustering needs {slots:N0} centroid slots, above one int-indexed array; use {nameof(SparseBlockOrder.Insertion)}.");

        var centroids = new float[(int)slots];
        var norms = new double[clusters];
        var scores = new double[clusters];
        var assignment = new int[count];

        for (int k = 0; k < clusters; k++)
        {
            DocVector doc = docs[(int)((long)k * count / clusters)];

            for (int i = 0; i < doc.TermIds.Length; i++)
                centroids[(long)doc.TermIds[i] * clusters + k] += doc.Weights[i];
        }

        ComputeNorms(centroids, norms, termCount, clusters);

        for (int iteration = 0; iteration < 5; iteration++)
        {
            Assign(docs, centroids, norms, clusters, scores, assignment);
            Array.Clear(centroids);
            Array.Fill(norms, 0);

            for (int d = 0; d < count; d++)
            {
                DocVector doc = docs[d];
                int cluster = assignment[d];

                for (int i = 0; i < doc.TermIds.Length; i++)
                    centroids[(long)doc.TermIds[i] * clusters + cluster] += doc.Weights[i];
            }

            ComputeNorms(centroids, norms, termCount, clusters);
        }

        Assign(docs, centroids, norms, clusters, scores, assignment);

        int[] dominant = new int[count];

        for (int d = 0; d < count; d++)
        {
            DocVector doc = docs[d];
            int term = doc.TermIds.Length > 0 ? doc.TermIds[0] : int.MaxValue;
            float weight = doc.TermIds.Length > 0 ? doc.Weights[0] : 0;

            for (int i = 1; i < doc.TermIds.Length; i++)
            {
                if (doc.Weights[i] > weight || (doc.Weights[i] == weight && doc.TermIds[i] < term))
                {
                    term = doc.TermIds[i];
                    weight = doc.Weights[i];
                }
            }

            dominant[d] = term;
        }

        int[] order = IdentityOrder(count);
        Array.Sort(order, (left, right) =>
        {
            int compared = assignment[left].CompareTo(assignment[right]);

            if (compared != 0)
                return compared;

            compared = dominant[left].CompareTo(dominant[right]);
            return compared != 0 ? compared : left.CompareTo(right);
        });

        return order;
    }

    private static void ComputeNorms(float[] centroids, double[] norms, int termCount, int clusters)
    {
        for (int term = 0; term < termCount; term++)
        {
            long offset = (long)term * clusters;

            for (int k = 0; k < clusters; k++)
            {
                float value = centroids[offset + k];
                norms[k] += value * value;
            }
        }

        for (int k = 0; k < clusters; k++)
            norms[k] = Math.Sqrt(norms[k]);
    }

    private static void Assign(
        DocVector[] docs,
        float[] centroids,
        double[] norms,
        int clusters,
        double[] scores,
        int[] assignment)
    {
        for (int d = 0; d < docs.Length; d++)
        {
            DocVector doc = docs[d];
            Array.Clear(scores);
            double selfDot = 0;

            for (int i = 0; i < doc.TermIds.Length; i++)
            {
                int term = doc.TermIds[i];
                float weight = doc.Weights[i];
                long offset = (long)term * clusters;
                selfDot += weight * weight;

                for (int k = 0; k < clusters; k++)
                    scores[k] += weight * centroids[offset + k];
            }

            double best = double.NegativeInfinity;
            int chosen = 0;

            for (int k = 0; k < clusters; k++)
            {
                double similarity = norms[k] > 0 && selfDot > 0
                    ? scores[k] / norms[k]
                    : 0;

                if (similarity > best)
                {
                    best = similarity;
                    chosen = k;
                }
            }

            assignment[d] = chosen;
        }
    }

    private const string WriteMessage =
        "SparseBlockMaxSearchEngine is an immutable snapshot; rebuild it with the new entries instead of writing.";

    private sealed class SparseLayout(
        int[] postingOffsets,
        int[] postingPositions,
        float[]? postingFloatWeights,
        byte[]? postingByteWeights,
        int[] blockOffsets,
        int[] blockIds,
        int[] blockPostingStarts,
        float[]? floatMaxima,
        byte[]? byteMaxima)
    {
        public int[] PostingOffsets { get; } = postingOffsets;

        public int[] PostingPositions { get; } = postingPositions;

        public float[]? PostingFloatWeights { get; } = postingFloatWeights;

        public byte[]? PostingByteWeights { get; } = postingByteWeights;

        public int[] BlockOffsets { get; } = blockOffsets;

        public int[] BlockIds { get; } = blockIds;

        public int[] BlockPostingStarts { get; } = blockPostingStarts;

        public float[]? FloatMaxima { get; } = floatMaxima;

        public byte[]? ByteMaxima { get; } = byteMaxima;
    }

    private sealed class DocVector(int[] termIds, float[] weights)
    {
        public int[] TermIds { get; } = termIds;

        public float[] Weights { get; } = weights;

        public int[]? QuantizedTermIds { get; set; }

        public byte[]? QuantizedWeights { get; set; }
    }

    private readonly ref struct ResultPage
    {
        private readonly SearchResult[]? _array;
        private readonly int _count;

        private ResultPage(SearchResult[]? array, int count)
        {
            _array = array;
            _count = count;
        }

        public static ResultPage Empty => default;

        public int Count => _count;

        public static ResultPage Of(SearchResult[] array) => new(array, array.Length);

        public static ResultPage Of(ReadOnlySpan<SearchResult> page) => new(null, page.Length);

        public IReadOnlyList<SearchResult> AsList() => _array ?? Array.Empty<SearchResult>();
    }
}
