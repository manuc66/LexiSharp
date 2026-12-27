using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using LexiSharp;
using LexiSharp.Core;
using LexiSharp.Hybrid;
using LexiSharp.Linguistics;

namespace LexiSharp.VectorData;

/// <summary>
/// A <see cref="VectorStoreCollection{TKey, TRecord}"/> over LexiSharp: stores records with dense
/// vectors, metadata fields and a lexical BM25 index, and supports dense, lexical and RRF hybrid
/// search with LINQ filters.
/// </summary>
/// <typeparam name="TKey">Key type of the collection.</typeparam>
/// <typeparam name="TRecord">Record type, mapped by VectorData attributes or a collection definition.</typeparam>
/// <remarks>
/// <para>
/// Each record is mapped through <see cref="VectorStoreKeyAttribute"/>,
/// <see cref="VectorStoreDataAttribute"/> and <see cref="VectorStoreVectorAttribute"/> (or a
/// <see cref="VectorStoreCollectionDefinition"/>). Vectors may be supplied on the record as
/// <see cref="ReadOnlyMemory{T}"/>, <c>Memory&lt;float&gt;</c>, <c>float[]</c>,
/// <see cref="IReadOnlyList{T}"/>, <see cref="IEnumerable{T}"/> or <see cref="Embedding{T}"/>;
/// when one is missing and an <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> is configured,
/// the record text is embedded instead.
/// </para>
/// <para>
/// Search scores are cosine similarity or dot product similarity (higher is better), or the
/// configured distance function converted to a score where lower is better. Hybrid search fuses
/// lexical and dense results with reciprocal rank fusion and reports the RRF score.
/// </para>
/// </remarks>
public sealed class LexiSharpVectorStoreCollection<TKey, TRecord>
    : VectorStoreCollection<TKey, TRecord>,
      IKeywordHybridSearchable<TRecord>,
      LexiSharpVectorStoreCollectionState
    where TKey : notnull
    where TRecord : class
{
    private readonly RecordSchema<TRecord> _schema;
    private readonly IEmbeddingGenerator? _embeddingGenerator;
    private readonly LexiSharpIndex<TRecord> _lexical;
    private readonly ITokenizer _tokenizer;
    private readonly object _gate = new();
    private readonly Dictionary<string, TRecord> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SearchDocument> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, ReadOnlyMemory<float>>> _vectors = new(StringComparer.Ordinal);
    private readonly ReciprocalRankFusionMerger _merger = new();
    private readonly string _name;
    private bool _exists;
    private bool _disposed;

    internal LexiSharpVectorStoreCollection(
        string name,
        VectorStoreCollectionDefinition? definition,
        IEmbeddingGenerator? embeddingGenerator,
        ITokenizer tokenizer,
        ITextScorer scorer)
    {
        _name = name;
        _schema = RecordSchema<TRecord>.Create(definition);
        _embeddingGenerator = embeddingGenerator;
        _tokenizer = tokenizer;
        _lexical = new LexiSharpIndex<TRecord>(options =>
        {
            options.Id = record => _schema.GetId(record);
            options.Text = _ => string.Empty;
            options.Fields = record => _schema.GetFields(record);
            options.TextFields = record => _schema.GetTextFields(record);
            options.Tokenizer = tokenizer;
            options.Scorer = scorer;
        });
    }

    /// <inheritdoc />
    public override string Name => _name;

    bool LexiSharpVectorStoreCollectionState.Exists
    {
        get
        {
            lock (_gate)
                return _exists || _records.Count > 0;
        }
    }

    int LexiSharpVectorStoreCollectionState.Count
    {
        get
        {
            lock (_gate)
                return _records.Count;
        }
    }

    bool LexiSharpVectorStoreCollectionState.IsDisposed => Volatile.Read(ref _disposed);

    /// <inheritdoc />
    public override Task<bool> CollectionExistsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_exists || _records.Count > 0);
    }

    /// <inheritdoc />
    public override Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            _exists = true;

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task EnsureCollectionDeletedAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            _records.Clear();
            _documents.Clear();
            _vectors.Clear();
            _lexical.Clear();
            _exists = false;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override async Task UpsertAsync(TRecord record, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();

        string id = _schema.GetId(record);
        string text = _schema.GetText(record);
        IReadOnlyDictionary<string, string> fields = _schema.GetFields(record);
        var vectors = new Dictionary<string, ReadOnlyMemory<float>>(StringComparer.Ordinal);

        foreach (VectorPropertyMapping<TRecord> vectorProperty in _schema.Vectors)
        {
            ReadOnlyMemory<float> vector = vectorProperty.GetVector(record);

            if (vector.IsEmpty)
            {
                if (_embeddingGenerator is null || string.IsNullOrEmpty(text))
                {
                    throw new InvalidOperationException(
                        $"Record '{id}' has no value for vector property '{vectorProperty.Name}' and no text could be embedded. " +
                        "Supply a vector or configure an IEmbeddingGenerator<string, Embedding<float>>.");
                }

                vector = await GenerateEmbeddingAsync(text, cancellationToken).ConfigureAwait(false);
            }

            ValidateVector(vectorProperty, vector, id);

            if (vector.IsEmpty)
            {
                throw new InvalidOperationException(
                    $"The embedding generator returned an empty vector for record '{id}' and vector property '{vectorProperty.Name}'.");
            }

            vectors[vectorProperty.Name] = vector;
        }

        var document = new SearchDocument(id, text, fields);

        lock (_gate)
        {
            ThrowIfDisposed();
            TRecord stored = _schema.Clone(record, includeVectors: true);
            _records[id] = stored;
            _documents[id] = document;
            _vectors[id] = vectors;
            _lexical.Add(stored);
            _exists = true;
        }
    }

    /// <inheritdoc />
    public override async Task UpsertAsync(IEnumerable<TRecord> records, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(records);

        foreach (TRecord record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await UpsertAsync(record, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public override Task<TRecord?> GetAsync(
        TKey key,
        RecordRetrievalOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        string id = KeyToString(key);

        lock (_gate)
        {
            if (!_records.TryGetValue(id, out TRecord? record))
                return Task.FromResult<TRecord?>(null);

            bool includeVectors = options?.IncludeVectors ?? false;
            return Task.FromResult<TRecord?>(CloneStoredRecord(id, record, includeVectors));
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<TRecord> GetAsync(
        IEnumerable<TKey> keys,
        RecordRetrievalOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(keys);

        foreach (TKey key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TRecord? record = await GetAsync(key, options, cancellationToken).ConfigureAwait(false);

            if (record is not null)
                yield return record;
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<TRecord> GetAsync(
        Expression<Func<TRecord, bool>> filter,
        int top,
        FilteredRecordRetrievalOptions<TRecord>? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(filter);

        if (top < 0)
            throw new ArgumentOutOfRangeException(nameof(top), top, "top must be non-negative.");

        options ??= new FilteredRecordRetrievalOptions<TRecord>();

        if (options.Skip < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.Skip, "Skip must be non-negative.");

        if (top == 0)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }

        FilterExpression expression = FilterExpression.For(filter);
        var matches = new List<(string Id, TRecord Record)>();

        lock (_gate)
        {
            foreach (var pair in _records)
            {
                if (_documents.TryGetValue(pair.Key, out SearchDocument? document) && expression.Matches(document))
                    matches.Add((pair.Key, CloneStoredRecord(pair.Key, pair.Value, options.IncludeVectors)));
            }
        }

        matches.Sort((left, right) => string.CompareOrdinal(left.Id, right.Id));

        if (options.OrderBy is { } orderBy)
        {
            var definition = orderBy(new FilteredRecordRetrievalOptions<TRecord>.OrderByDefinition());

            foreach (var sort in definition.Values.Reverse())
            {
                bool ascending = sort.Ascending;
                matches.Sort((left, right) =>
                {
                    int comparison = CompareOrderValues(
                        EvaluateSelector(sort.PropertySelector, left.Record),
                        EvaluateSelector(sort.PropertySelector, right.Record));

                    return ascending ? comparison : -comparison;
                });
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);

        int skip = options.Skip;
        int remaining = top;

        for (int i = skip; i < matches.Count && remaining > 0; i++, remaining--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return matches[i].Record;
        }
    }

    /// <inheritdoc />
    public override Task DeleteAsync(TKey key, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        string id = KeyToString(key);

        lock (_gate)
        {
            if (_records.Remove(id))
            {
                _documents.Remove(id);
                _vectors.Remove(id);
                _lexical.Remove(id);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override async Task DeleteAsync(IEnumerable<TKey> keys, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(keys);

        foreach (TKey key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DeleteAsync(key, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<VectorSearchResult<TRecord>> SearchAsync<TInput>(
        TInput input,
        int top,
        VectorSearchOptions<TRecord>? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (top < 0)
            throw new ArgumentOutOfRangeException(nameof(top), top, "top must be non-negative.");

        if (top == 0)
            yield break;

        options ??= new VectorSearchOptions<TRecord>();

        if (options.Skip < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.Skip, "Skip must be non-negative.");

        VectorPropertyMapping<TRecord> vectorProperty = ResolveVectorProperty(options.VectorProperty);
        FilterExpression? filter = options.Filter is null ? null : FilterExpression.For(options.Filter);
        ReadOnlyMemory<float> queryVector = await ResolveQueryVectorAsync(input, cancellationToken).ConfigureAwait(false);
        int candidateLimit = CandidateLimit(options.Skip, top);

        List<(string Id, TRecord Record, double Score)> matches = DenseSearch(
            queryVector,
            vectorProperty,
            filter,
            options.ScoreThreshold,
            candidateLimit,
            cancellationToken);

        var page = new List<VectorSearchResult<TRecord>>();

        lock (_gate)
        {
            for (int i = options.Skip; i < matches.Count && i < candidateLimit; i++)
                page.Add(new VectorSearchResult<TRecord>(
                    CloneStoredRecord(matches[i].Id, matches[i].Record, options.IncludeVectors),
                    matches[i].Score));
        }

        await Task.CompletedTask.ConfigureAwait(false);

        foreach (VectorSearchResult<TRecord> result in page)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return result;
        }
    }

    /// <inheritdoc />
    IAsyncEnumerable<VectorSearchResult<TRecord>> IKeywordHybridSearchable<TRecord>.HybridSearchAsync<TInput>(
        TInput searchValue,
        ICollection<string> keywords,
        int top,
        HybridSearchOptions<TRecord>? options,
        CancellationToken cancellationToken) =>
        HybridSearchAsync(searchValue, keywords, top, options, cancellationToken);

    /// <summary>
    /// Searches records by combining dense vector similarity and lexical BM25 matching with
    /// reciprocal rank fusion.
    /// </summary>
    /// <typeparam name="TInput">Type of the search input (a string or a float vector).</typeparam>
    /// <param name="input">Search text (requires an embedding generator) or query vector.</param>
    /// <param name="keywords">Lexical keywords combined with the text input.</param>
    /// <param name="top">Maximum number of results to return.</param>
    /// <param name="options">Search options such as filter, skip, vector property, full-text property and score threshold (applied to the fused score).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Matching records with fused retrieval scores, ordered by decreasing score.</returns>
    public async IAsyncEnumerable<VectorSearchResult<TRecord>> HybridSearchAsync<TInput>(
        TInput input,
        ICollection<string> keywords,
        int top,
        HybridSearchOptions<TRecord>? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(keywords);

        if (top < 0)
            throw new ArgumentOutOfRangeException(nameof(top), top, "top must be non-negative.");

        if (top == 0)
            yield break;

        options ??= new HybridSearchOptions<TRecord>();

        if (options.Skip < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.Skip, "Skip must be non-negative.");

        VectorPropertyMapping<TRecord> vectorProperty = ResolveVectorProperty(options.VectorProperty);
        string fullTextField = ResolveHybridTextField(options.AdditionalProperty);
        FilterExpression? filter = options.Filter is null ? null : FilterExpression.For(options.Filter);
        ReadOnlyMemory<float> queryVector = await ResolveQueryVectorAsync(input, cancellationToken).ConfigureAwait(false);
        int candidateLimit = CandidateLimit(options.Skip, top);
        string lexicalQuery = BuildLexicalQuery(input, keywords);

        if (!string.IsNullOrWhiteSpace(lexicalQuery) && _schema.FullTextPropertyNames.Count > 1)
            lexicalQuery = ScopeQueryToField(lexicalQuery, fullTextField);

        var page = new List<(TRecord Record, double Score)>();

        lock (_gate)
        {
            List<(string Id, TRecord Record, double Score)> dense = DenseSearch(
                queryVector,
                vectorProperty,
                filter,
                scoreThreshold: null,
                candidateLimit,
                cancellationToken);

            var denseResults = new List<SearchResult>(dense.Count);

            foreach ((string id, _ /* record */, double score) in dense)
            {
                if (_documents.TryGetValue(id, out SearchDocument? document))
                    denseResults.Add(new SearchResult(id, score, document));
            }

            var lexicalResults = new List<SearchResult>();

            if (!string.IsNullOrWhiteSpace(lexicalQuery))
            {
                IReadOnlyList<LexiSharpHit<TRecord>> hits = _lexical.Search(
                    lexicalQuery,
                    new LexiSharpQueryOptions(Limit: Math.Max(candidateLimit, 1))
                    {
                        Filter = filter,
                    },
                    cancellationToken);

                foreach (LexiSharpHit<TRecord> hit in hits)
                {
                    if (_documents.TryGetValue(hit.DocumentId, out SearchDocument? document))
                        lexicalResults.Add(new SearchResult(hit.DocumentId, hit.Score, document));
                }
            }

            IReadOnlyList<SearchResult> merged = _merger.Merge(
                new IReadOnlyList<SearchResult>[] { lexicalResults, denseResults },
                lexicalQuery);

            var filtered = new List<SearchResult>(merged.Count);

            foreach (SearchResult result in merged)
            {
                if (options.ScoreThreshold is double threshold && result.Score < threshold)
                    continue;

                filtered.Add(result);
            }

            filtered.Sort(static (left, right) =>
            {
                int byScore = right.Score.CompareTo(left.Score);
                return byScore != 0 ? byScore : string.CompareOrdinal(left.DocumentId, right.DocumentId);
            });

            int end = Math.Min(filtered.Count, candidateLimit);

            for (int i = options.Skip; i < end; i++)
            {
                string id = filtered[i].DocumentId;

                if (_records.TryGetValue(id, out TRecord? record))
                    page.Add((CloneStoredRecord(id, record, options.IncludeVectors), filtered[i].Score));
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);

        foreach ((TRecord record, double score) in page)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new VectorSearchResult<TRecord>(record, score);
        }
    }

    /// <inheritdoc />
    public override object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceType.IsInstanceOfType(this))
            return this;

        return _embeddingGenerator?.GetService(serviceType, serviceKey);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _records.Clear();
                _documents.Clear();
                _vectors.Clear();
                _lexical.Dispose();
                _exists = false;
            }
        }

        base.Dispose(disposing);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static int CandidateLimit(int skip, int top) =>
        skip > int.MaxValue - top ? int.MaxValue : skip + top;

    private TRecord CloneStoredRecord(string id, TRecord record, bool includeVectors)
    {
        TRecord clone = _schema.Clone(record, includeVectors: false);

        if (includeVectors && _vectors.TryGetValue(id, out Dictionary<string, ReadOnlyMemory<float>>? vectors))
        {
            foreach (VectorPropertyMapping<TRecord> mapping in _schema.Vectors)
            {
                if (vectors.TryGetValue(mapping.Name, out ReadOnlyMemory<float> vector))
                    mapping.SetVector(clone, vector);
            }
        }

        return clone;
    }

    private List<(string Id, TRecord Record, double Score)> DenseSearch(
        ReadOnlyMemory<float> queryVector,
        VectorPropertyMapping<TRecord> vectorProperty,
        FilterExpression? filter,
        double? scoreThreshold,
        int limit,
        CancellationToken cancellationToken)
    {
        var matches = new List<(string Id, TRecord Record, double Score)>();

        if (queryVector.IsEmpty || limit == 0)
            return matches;

        ValidateQueryVector(queryVector, vectorProperty);
        ReadOnlySpan<float> querySpan = queryVector.Span;
        bool distance = IsDistanceFunction(vectorProperty.DistanceFunction);

        lock (_gate)
        {
            foreach (var pair in _records)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (filter is not null
                    && (!_documents.TryGetValue(pair.Key, out SearchDocument? document) || !filter.Matches(document)))
                {
                    continue;
                }

                if (!_vectors.TryGetValue(pair.Key, out Dictionary<string, ReadOnlyMemory<float>>? vectors)
                    || !vectors.TryGetValue(vectorProperty.Name, out ReadOnlyMemory<float> vector)
                    || vector.IsEmpty)
                {
                    continue;
                }

                double score = Score(querySpan, vector.Span, vectorProperty.DistanceFunction);

                if (double.IsNaN(score) || double.IsInfinity(score))
                    continue;

                if (scoreThreshold is double threshold)
                {
                    if (distance ? score > threshold : score < threshold)
                        continue;
                }

                matches.Add((pair.Key, pair.Value, score));
            }
        }

        matches.Sort((left, right) =>
        {
            int byScore = distance
                ? left.Score.CompareTo(right.Score)
                : right.Score.CompareTo(left.Score);

            return byScore != 0 ? byScore : string.CompareOrdinal(left.Id, right.Id);
        });

        if (matches.Count > limit)
            matches.RemoveRange(limit, matches.Count - limit);

        return matches;
    }

    private static bool IsDistanceFunction(string? distanceFunction) =>
        string.Equals(distanceFunction, DistanceFunction.CosineDistance, StringComparison.OrdinalIgnoreCase)
        || string.Equals(distanceFunction, DistanceFunction.NegativeDotProductSimilarity, StringComparison.OrdinalIgnoreCase)
        || string.Equals(distanceFunction, DistanceFunction.EuclideanDistance, StringComparison.OrdinalIgnoreCase)
        || string.Equals(distanceFunction, DistanceFunction.EuclideanSquaredDistance, StringComparison.OrdinalIgnoreCase)
        || string.Equals(distanceFunction, DistanceFunction.HammingDistance, StringComparison.OrdinalIgnoreCase)
        || string.Equals(distanceFunction, DistanceFunction.ManhattanDistance, StringComparison.OrdinalIgnoreCase);

    private static double Score(ReadOnlySpan<float> query, ReadOnlySpan<float> document, string? distanceFunction)
    {
        if (query.Length != document.Length)
        {
            throw new InvalidOperationException(
                $"The query vector has {query.Length} dimensions but the stored document vector has {document.Length}.");
        }

        if (string.IsNullOrWhiteSpace(distanceFunction)
            || string.Equals(distanceFunction, DistanceFunction.CosineSimilarity, StringComparison.OrdinalIgnoreCase))
        {
            return VectorSimilarity.CosineSimilarity(query, document);
        }

        if (string.Equals(distanceFunction, DistanceFunction.DotProductSimilarity, StringComparison.OrdinalIgnoreCase))
            return VectorSimilarity.DotProduct(query, document);

        if (string.Equals(distanceFunction, DistanceFunction.CosineDistance, StringComparison.OrdinalIgnoreCase))
            return 1d - VectorSimilarity.CosineSimilarity(query, document);

        if (string.Equals(distanceFunction, DistanceFunction.NegativeDotProductSimilarity, StringComparison.OrdinalIgnoreCase))
            return -VectorSimilarity.DotProduct(query, document);

        if (string.Equals(distanceFunction, DistanceFunction.EuclideanSquaredDistance, StringComparison.OrdinalIgnoreCase))
            return EuclideanSquaredDistance(query, document);

        if (string.Equals(distanceFunction, DistanceFunction.EuclideanDistance, StringComparison.OrdinalIgnoreCase))
            return Math.Sqrt(EuclideanSquaredDistance(query, document));

        if (string.Equals(distanceFunction, DistanceFunction.ManhattanDistance, StringComparison.OrdinalIgnoreCase))
        {
            double sum = 0;

            for (int i = 0; i < query.Length; i++)
                sum += Math.Abs(query[i] - document[i]);

            return sum;
        }

        if (string.Equals(distanceFunction, DistanceFunction.HammingDistance, StringComparison.OrdinalIgnoreCase))
        {
            int differences = 0;

            for (int i = 0; i < query.Length; i++)
            {
                if (query[i] != document[i])
                    differences++;
            }

            return differences;
        }

        throw new NotSupportedException(
            $"Distance function '{distanceFunction}' is not supported by LexiSharp.VectorData.");
    }

    private static double EuclideanSquaredDistance(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        double sum = 0;

        for (int i = 0; i < a.Length; i++)
        {
            double delta = a[i] - b[i];
            sum += delta * delta;
        }

        return sum;
    }

    private void ValidateQueryVector(ReadOnlyMemory<float> vector, VectorPropertyMapping<TRecord> property)
    {
        if (vector.IsEmpty)
            throw new InvalidOperationException("The query vector is empty.");

        if (property.Dimensions > 0 && vector.Length != property.Dimensions)
        {
            throw new InvalidOperationException(
                $"Vector property '{property.Name}' expects {property.Dimensions} dimensions but the query vector has {vector.Length}.");
        }

        ReadOnlySpan<float> span = vector.Span;

        for (int i = 0; i < span.Length; i++)
        {
            if (!float.IsFinite(span[i]))
                throw new InvalidOperationException($"The query vector contains a non-finite value at index {i}.");
        }
    }

    private static void ValidateVector(VectorPropertyMapping<TRecord> property, ReadOnlyMemory<float> vector, string id)
    {
        if (vector.IsEmpty)
            return;

        if (property.Dimensions > 0 && vector.Length != property.Dimensions)
        {
            throw new InvalidOperationException(
                $"Vector property '{property.Name}' expects {property.Dimensions} dimensions but record '{id}' has {vector.Length}.");
        }

        ReadOnlySpan<float> span = vector.Span;

        for (int i = 0; i < span.Length; i++)
        {
            if (!float.IsFinite(span[i]))
                throw new InvalidOperationException(
                    $"Vector property '{property.Name}' for record '{id}' contains a non-finite value at index {i}.");
        }
    }

    private async Task<ReadOnlyMemory<float>> ResolveQueryVectorAsync<TInput>(TInput input, CancellationToken cancellationToken)
    {
        if (input is null)
            throw new ArgumentNullException(nameof(input));

        if (input is string text)
        {
            if (_embeddingGenerator is null)
            {
                throw new InvalidOperationException(
                    "Text search requires an IEmbeddingGenerator<string, Embedding<float>> configured on the store or collection definition.");
            }

            return await GenerateEmbeddingAsync(text, cancellationToken).ConfigureAwait(false);
        }

        if (RecordSchema<TRecord>.TryReadVector(input, out ReadOnlyMemory<float> vector))
            return vector;

        throw new NotSupportedException(
            $"Search input type '{typeof(TInput).Name}' is not supported; pass a string with an embedding generator or a float vector.");
    }

    private async Task<ReadOnlyMemory<float>> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken)
    {
        if (_embeddingGenerator is IEmbeddingGenerator<string, Embedding<float>> floatGenerator)
        {
            GeneratedEmbeddings<Embedding<float>> embeddings = await floatGenerator
                .GenerateAsync(new[] { text }, options: null, cancellationToken)
                .ConfigureAwait(false);

            return embeddings.Count > 0 ? embeddings[0].Vector : default;
        }

        throw new InvalidOperationException(
            "The configured embedding generator must implement IEmbeddingGenerator<string, Embedding<float>>.");
    }

    private VectorPropertyMapping<TRecord> ResolveVectorProperty(Expression<Func<TRecord, object?>>? selector)
    {
        if (selector is null)
        {
            if (_schema.Vectors.Count == 1)
                return _schema.Vectors[0];

            throw new InvalidOperationException(
                $"Collection '{_name}' has {_schema.Vectors.Count} vector properties; set VectorProperty on the search options.");
        }

        string name = ExtractSelectedProperty(selector);
        VectorPropertyMapping<TRecord>? match = _schema.Vectors.FirstOrDefault(
            property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase));

        return match ?? throw new InvalidOperationException($"Vector property '{name}' does not exist on '{typeof(TRecord).Name}'.");
    }

    private string ResolveHybridTextField(Expression<Func<TRecord, object?>>? selector)
    {
        if (selector is not null)
        {
            string name = ExtractSelectedProperty(selector);

            if (!_schema.IsFullTextProperty(name))
            {
                throw new InvalidOperationException(
                    $"Additional property '{name}' is not a full-text-enabled data property of '{typeof(TRecord).Name}'.");
            }

            return name;
        }

        IReadOnlyList<string> candidates = _schema.FullTextPropertyNames;

        if (candidates.Count == 1)
            return candidates[0];

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                $"Record type '{typeof(TRecord).Name}' has no full-text-enabled property for hybrid search. " +
                "Mark a property with [VectorStoreData(IsFullTextIndexed = true)].");
        }

        throw new InvalidOperationException(
            $"Record type '{typeof(TRecord).Name}' has {candidates.Count} full-text-enabled properties; set AdditionalProperty on the hybrid search options.");
    }

    private string ScopeQueryToField(string query, string field)
    {
        var terms = new List<string>();
        _tokenizer.TokenizeInto(query.AsSpan(), terms);

        if (terms.Count == 0)
            return string.Empty;

        var builder = new StringBuilder();

        foreach (string term in terms)
        {
            if (builder.Length > 0)
                builder.Append(' ');

            builder.Append(field).Append(':').Append(term);
        }

        return builder.ToString();
    }

    private static string ExtractSelectedProperty(Expression<Func<TRecord, object?>> selector)
    {
        Expression body = selector.Body;

        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
            body = unary.Operand;

        if (body is MemberExpression member && member.Expression is ParameterExpression)
            return member.Member.Name;

        throw new NotSupportedException("Property selectors must select a property directly on the record.");
    }

    private static string BuildLexicalQuery<TInput>(TInput input, ICollection<string> keywords)
    {
        var parts = new List<string>();

        if (input is string text && !string.IsNullOrWhiteSpace(text))
            parts.Add(text);

        foreach (string keyword in keywords)
        {
            if (!string.IsNullOrWhiteSpace(keyword))
                parts.Add(keyword);
        }

        return string.Join(' ', parts);
    }

    private static object? EvaluateSelector(Expression<Func<TRecord, object?>> selector, TRecord record)
    {
        Expression body = selector.Body;

        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
            body = unary.Operand;

        if (body is MemberExpression { Expression: ParameterExpression } member)
        {
            return member.Member switch
            {
                PropertyInfo property => property.GetValue(record),
                FieldInfo field => field.GetValue(record),
                _ => null,
            };
        }

        return selector.Compile()(record);
    }

    private static int CompareOrderValues(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
            return 0;

        if (left is null)
            return -1;

        if (right is null)
            return 1;

        if (left is string leftText && right is string rightText)
            return string.CompareOrdinal(leftText, rightText);

        if (left is IComparable comparable && left.GetType().IsInstanceOfType(right))
            return comparable.CompareTo(right);

        return string.CompareOrdinal(
            Convert.ToString(left, CultureInfo.InvariantCulture),
            Convert.ToString(right, CultureInfo.InvariantCulture));
    }

    private static string KeyToString(TKey key)
    {
        if (key is null)
            throw new ArgumentNullException(nameof(key));

        return RecordSchema<TRecord>.KeyToString(key);
    }
}
