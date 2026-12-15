using LexiSharp.Core;
using LexiSharp.Embeddings;
using LexiSharp.Indexing;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// The caller-buffer search path on the two embedding-backed in-process engines: same page as the
/// list-returning search, truncated to the destination when it is shorter.
/// </summary>
public class SearchIntoSparseDenseTests
{
    private sealed class StubSparseProvider : ISparseEmbeddingProvider
    {
        private readonly Func<string, IReadOnlyDictionary<string, float>> _lookup;

        public StubSparseProvider(Func<string, IReadOnlyDictionary<string, float>> lookup) => _lookup = lookup;

        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(
            string text, EmbeddingUse use, CancellationToken cancellationToken = default) =>
            Task.FromResult(_lookup(text));
    }

    /// <summary>
    /// Skipping the parser for plain text must not skip the refusal: a query that does use the
    /// grammar still fails on the engine that cannot honor it.
    /// </summary>
    [Fact]
    public void DenseSearchIntoRefusesSyntaxTheEngineCannotHonor()
    {
        var engine = new InMemoryVectorSearchEngine(new HashingEmbeddingProvider(64));
        engine.Index(new[] { new SearchDocument("a", "alpha beta") });

        var destination = new SearchResult[1];

        Assert.Throws<NotSupportedException>(
            () => engine.SearchInto("\"alpha beta\"".AsSpan(), destination, new SearchOptions(Limit: 1)));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(1)]
    public void DenseSearchIntoMatchesSearch(int destinationLength)
    {
        var engine = new InMemoryVectorSearchEngine(new HashingEmbeddingProvider(128));
        engine.Index(new[]
        {
            new SearchDocument("auth", "oauth access token refresh session"),
            new SearchDocument("search", "bm25 ranking inverted index"),
            new SearchDocument("weather", "weather forecast sunny afternoon"),
        });
        var options = new SearchOptions(Limit: 10);
        IReadOnlyList<SearchResult> expected = engine.Search("oauth access", options);
        var destination = new SearchResult[destinationLength];

        int written = engine.SearchInto("oauth access", destination, options);

        Assert.Equal(Math.Min(expected.Count, destinationLength), written);
        Assert.Equal(expected.Take(written).ToArray(), destination.AsSpan(0, written).ToArray());
    }

    /// <summary>
    /// A warm cache hit on a plain query is the fixed cost of the page and nothing else: the syntax
    /// check must not parse and the cache must not materialize the slice. Measured at 72 B — the
    /// top window — against 456 B before both changes.
    /// </summary>
    [Fact]
    public void DenseSearchIntoStaysWithinItsFixedBudget()
    {
        const long Budget = 200;

        var engine = new InMemoryVectorSearchEngine(new HashingEmbeddingProvider(128));
        engine.Index(new[]
        {
            new SearchDocument("auth", "oauth access token refresh session"),
            new SearchDocument("search", "bm25 ranking inverted index"),
            new SearchDocument("weather", "weather forecast sunny afternoon"),
        });
        var options = new SearchOptions(Limit: 10);
        var destination = new SearchResult[10];

        engine.SearchInto("oauth access".AsSpan(), destination, options);

        for (int i = 0; i < 100; i++)
            engine.SearchInto("oauth access".AsSpan(), destination, options);

        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < 500; i++)
            engine.SearchInto("oauth access".AsSpan(), destination, options);

        long perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / 500;

        Assert.True(perCall <= Budget, $"a dense SearchInto allocated {perCall} bytes, over the {Budget}-byte budget");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(1)]
    public void SparseSearchIntoMatchesSearch(int destinationLength)
    {
        static IReadOnlyDictionary<string, float> Embed(string text) => text switch
        {
            "c1" => new Dictionary<string, float> { ["cat"] = 1f, ["dog"] = 0.5f },
            "c2" => new Dictionary<string, float> { ["cat"] = 2f },
            "c3" => new Dictionary<string, float> { ["fish"] = 1.5f },
            "q" => new Dictionary<string, float> { ["cat"] = 1f },
            _ => new Dictionary<string, float>(),
        };

        var engine = new SparseTextSearchEngine(new StubSparseProvider(Embed));
        engine.Index(new[] { new SearchDocument("c1", "c1"), new SearchDocument("c2", "c2"), new SearchDocument("c3", "c3") });
        var options = new SearchOptions(Limit: 10);
        IReadOnlyList<SearchResult> expected = engine.Search("q", options);
        var destination = new SearchResult[destinationLength];

        int written = engine.SearchInto("q".AsSpan(), destination, options);

        Assert.Equal(Math.Min(expected.Count, destinationLength), written);
        Assert.Equal(expected.Take(written).ToArray(), destination.AsSpan(0, written).ToArray());
    }
}
