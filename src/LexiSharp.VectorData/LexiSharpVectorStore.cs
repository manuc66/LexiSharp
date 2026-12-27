using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;

namespace LexiSharp.VectorData;

/// <summary>
/// In-process <see cref="VectorStore"/> backed by LexiSharp: collections hold typed records with
/// vector properties, metadata fields and full-text search.
/// </summary>
/// <remarks>
/// The store keeps collections in memory for the lifetime of the instance. Records are mapped by
/// <see cref="VectorStoreKeyAttribute"/>, <see cref="VectorStoreDataAttribute"/> and
/// <see cref="VectorStoreVectorAttribute"/> (or a <see cref="VectorStoreCollectionDefinition"/>).
/// An optional <see cref="IEmbeddingGenerator"/> generates missing document vectors and text query
/// embeddings.
/// </remarks>
public sealed class LexiSharpVectorStore : VectorStore
{
    private readonly IEmbeddingGenerator? _embeddingGenerator;
    private readonly ITokenizer _tokenizer;
    private readonly ITextScorer _scorer;
    private readonly object _gate = new();
    private readonly Dictionary<string, object> _collections = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>Creates a vector store over LexiSharp's in-memory engines.</summary>
    /// <param name="embeddingGenerator">
    /// Optional embedding generator used for text search and for records whose vector property is
    /// empty. Must implement <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> for
    /// <c>string</c> and <see cref="Embedding{TFloat}"/> or <c>ReadOnlyMemory&lt;float&gt;</c>.
    /// </param>
    /// <param name="tokenizer">Tokenizer used by the lexical index; defaults to <see cref="Tokenizer.Default"/>.</param>
    /// <param name="scorer">Scorer used by the lexical index; defaults to <see cref="Bm25FScorer"/> so field-scoped hybrid queries are supported.</param>
    public LexiSharpVectorStore(
        IEmbeddingGenerator? embeddingGenerator = null,
        ITokenizer? tokenizer = null,
        ITextScorer? scorer = null)
    {
        _embeddingGenerator = embeddingGenerator;
        _tokenizer = tokenizer ?? Tokenizer.Default;
        _scorer = scorer ?? new Bm25FScorer();
    }

    /// <inheritdoc />
    public override LexiSharpVectorStoreCollection<TKey, TRecord> GetCollection<TKey, TRecord>(
        string name,
        VectorStoreCollectionDefinition? definition = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        lock (_gate)
        {
            if (_collections.TryGetValue(name, out object? existing))
            {
                if (existing is LexiSharpVectorStoreCollectionState { IsDisposed: true })
                {
                    _collections.Remove(name);
                    if (existing is IDisposable disposed)
                        disposed.Dispose();
                }
                else if (existing is LexiSharpVectorStoreCollection<TKey, TRecord> typed)
                {
                    return typed;
                }
                else
                {
                    throw new InvalidOperationException(
                        $"Collection '{name}' already exists with a different key or record type.");
                }
            }

            var collection = new LexiSharpVectorStoreCollection<TKey, TRecord>(
                name,
                definition,
                definition?.EmbeddingGenerator ?? _embeddingGenerator,
                _tokenizer,
                _scorer);
            _collections[name] = collection;
            return collection;
        }
    }

    /// <inheritdoc />
    public override LexiSharpVectorStoreCollection<object, Dictionary<string, object?>> GetDynamicCollection(
        string name,
        VectorStoreCollectionDefinition? definition = null) =>
        GetCollection<object, Dictionary<string, object?>>(name, definition);

    /// <inheritdoc />
    public override async IAsyncEnumerable<string> ListCollectionNamesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string[] names;

        lock (_gate)
        {
            names = _collections
                .Where(pair => pair.Value is LexiSharpVectorStoreCollectionState state && state.Exists)
                .Select(pair => pair.Key)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        await Task.CompletedTask.ConfigureAwait(false);

        foreach (string name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return name;
        }
    }

    /// <inheritdoc />
    public override Task<bool> CollectionExistsAsync(string name, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(
                _collections.TryGetValue(name, out object? collection)
                && collection is LexiSharpVectorStoreCollectionState state
                && state.Exists);
        }
    }

    /// <inheritdoc />
    public override Task EnsureCollectionDeletedAsync(string name, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();

        object? removed = null;

        lock (_gate)
        {
            if (_collections.Remove(name, out object? collection))
                removed = collection;
        }

        if (removed is IDisposable disposable)
            disposable.Dispose();

        return Task.CompletedTask;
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
            List<object> collections;

            lock (_gate)
            {
                if (_disposed)
                    return;

                _disposed = true;
                collections = _collections.Values.ToList();
                _collections.Clear();
            }

            foreach (object collection in collections)
            {
                if (collection is IDisposable disposable)
                    disposable.Dispose();
            }
        }

        base.Dispose(disposing);
    }
}

internal interface LexiSharpVectorStoreCollectionState
{
    bool Exists { get; }

    int Count { get; }

    bool IsDisposed { get; }
}
