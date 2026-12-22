using LexiSharp.Core;
using LexiSharp.Embeddings;
using LexiSharp.Indexing;
using Xunit;

namespace LexiSharp.Tests;

public class VectorQueryEmbeddingCacheTests
{
    [Fact]
    public void RepeatedSearch_DoesNotReEmbedQuery()
    {
        var provider = new CountingEmbeddingProvider(8);
        var engine = new InMemoryVectorSearchEngine(provider);
        engine.Add(new SearchDocument("d", "hello world"));

        engine.Search("q");
        engine.Search("q");

        Assert.Equal(1, provider.QueryEmbeddingCalls);
    }

    [Fact]
    public void Mutation_InvalidatesQueryCache()
    {
        var provider = new CountingEmbeddingProvider(8);
        var engine = new InMemoryVectorSearchEngine(provider);
        engine.Add(new SearchDocument("d", "hello world"));

        engine.Search("q");
        engine.Add(new SearchDocument("e", "another doc"));
        engine.Search("q");

        Assert.Equal(2, provider.QueryEmbeddingCalls);
    }

    [Fact]
    public async Task ConcurrentSearches_ShareQueryCacheWithoutCorruption()
    {
        var provider = new CountingEmbeddingProvider(8);
        var engine = new InMemoryVectorSearchEngine(provider);
        engine.Add(new SearchDocument("d", "hello world oauth token"));
        engine.Add(new SearchDocument("e", "another document about sessions"));

        // More distinct queries than the cache holds, so the bounded cache clears repeatedly while
        // other threads read and write it. Before the cache was synchronized this corrupted the
        // dictionary or threw "operations that change non-concurrent collections".
        string[] queries = Enumerable.Range(0, 192).Select(i => $"query {i}").ToArray();

        await Task.WhenAll(queries.Select((query, i) => Task.Run(() =>
        {
            if (i % 3 == 0)
            {
                Span<SearchResult> buffer = new SearchResult[4];
                engine.SearchInto(query, buffer);
            }
            else
            {
                Assert.NotNull(engine.Search(query));
            }
        })));

        // The cache is still usable afterwards: a repeated query is served from it.
        int before = provider.QueryEmbeddingCalls;
        engine.Search("q");
        engine.Search("q");
        Assert.Equal(before + 1, provider.QueryEmbeddingCalls);
    }

    private sealed class CountingEmbeddingProvider : IEmbeddingProvider
    {
        private readonly HashingEmbeddingProvider _inner;
        public int QueryEmbeddingCalls;
        public CountingEmbeddingProvider(int dimension) => _inner = new HashingEmbeddingProvider(dimension);
        public int Dimension => _inner.Dimension;
        public Task<ReadOnlyMemory<float>> GetTextEmbeddingAsync(string text, EmbeddingUse use, CancellationToken cancellationToken = default)
        {
            if (use == EmbeddingUse.Query) Interlocked.Increment(ref QueryEmbeddingCalls);
            return _inner.GetTextEmbeddingAsync(text, use, cancellationToken);
        }
    }
}