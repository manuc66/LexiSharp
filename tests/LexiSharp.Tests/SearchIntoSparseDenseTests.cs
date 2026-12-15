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
