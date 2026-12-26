using LexiSharp.Core;
using LexiSharp.Indexing;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Structured metadata filters and exclusions keep the same pages, scores and bounds when the
/// sparse engine gates documents before scoring their postings.
/// </summary>
public class SparseFilterBeforeScoringTests
{
    private sealed class Provider : ISparseEmbeddingProvider
    {
        private readonly Func<string, IReadOnlyDictionary<string, float>> _vectors;

        public Provider(Func<string, IReadOnlyDictionary<string, float>> vectors) => _vectors = vectors;

        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(
            string text, EmbeddingUse use, CancellationToken cancellationToken = default) =>
            Task.FromResult(_vectors(text));
    }

    private static SearchDocument Doc(string id, string topic, string? text = null) =>
        new(id, text ?? id, Fields: new Dictionary<string, string> { ["topic"] = topic });

    private static SparseTextSearchEngine Engine(params SearchDocument[] documents)
    {
        var provider = new Provider(text => text switch
        {
            "d1" => new Dictionary<string, float> { ["cat"] = 3f, ["dog"] = 1f },
            "d2" => new Dictionary<string, float> { ["cat"] = 2f },
            "d3" => new Dictionary<string, float> { ["cat"] = 2f },
            "d4" => new Dictionary<string, float> { ["dog"] = 4f },
            "d5" => new Dictionary<string, float> { ["cat"] = 1f, ["dog"] = 5f },
            "d6" => new Dictionary<string, float> { ["cat"] = 10f },
            "q" => new Dictionary<string, float> { ["cat"] = 1f, ["dog"] = 1f },
            "q-cat" => new Dictionary<string, float> { ["cat"] = 1f },
            _ => new Dictionary<string, float>(),
        });
        var engine = new SparseTextSearchEngine(provider);
        engine.Index(documents);
        return engine;
    }

    private static SparseTextSearchEngine FiveDocs() => Engine(
        Doc("d1", "a"),
        Doc("d2", "b"),
        Doc("d3", "a"),
        Doc("d4", "a"),
        Doc("d5", "b"));

    private static MetadataFilter TopicA => new("topic", MetadataFilterOperator.Equal, "a");

    [Fact]
    public void FilterAndExclusionPreserveRankingScoresAndPaging()
    {
        var engine = FiveDocs();

        // Unfiltered: d5 6, d1/d4 4 (id tie), d2/d3 2 (id tie).
        var all = engine.Search("q");
        Assert.Equal(["d5", "d1", "d4", "d2", "d3"], all.Select(result => result.DocumentId));

        // Filter topic=a leaves d1, d3, d4; excluding d1 leaves d4 4 then d3 2.
        var page = engine.Search("q", new SearchOptions(
            Limit: 10,
            Filters: new[] { TopicA },
            ExcludedDocumentIds: new HashSet<string> { "d1" }));

        Assert.Equal(["d4", "d3"], page.Select(result => result.DocumentId));
        Assert.Equal(4.0, page[0].Score, 1e-9);
        Assert.Equal(2.0, page[1].Score, 1e-9);

        var second = engine.Search("q", new SearchOptions(
            Limit: 1,
            Offset: 1,
            Filters: new[] { TopicA },
            ExcludedDocumentIds: new HashSet<string> { "d1" }));

        Assert.Equal(["d3"], second.Select(result => result.DocumentId));
    }

    [Fact]
    public void FilterWithMinimumScoreAndTieBreakStillMatchesThePageContract()
    {
        // d1 and d4 tie at 4 under the filter. d4 was added first so insertion breaks the tie
        // one way and the default document-id tie the other.
        var engine = Engine(
            Doc("d4", "a"),
            Doc("d2", "b"),
            Doc("d3", "a"),
            Doc("d1", "a"));
        var byId = engine.Search("q", new SearchOptions(
            Limit: 10,
            Filters: new[] { TopicA },
            MinimumScore: 3.0));
        Assert.Equal(["d1", "d4"], byId.Select(result => result.DocumentId));

        var byInsertion = engine.Search("q", new SearchOptions(
            Limit: 10,
            Filters: new[] { TopicA },
            MinimumScore: 3.0,
            TieBreak: LexiSharp.Ranking.TieBreak.InsertionOrder));
        Assert.Equal(["d4", "d1"], byInsertion.Select(result => result.DocumentId));
    }

    [Fact]
    public async Task AsyncSearchAndExcludedOnlyHonorTheGate()
    {
        var engine = FiveDocs();

        var excludedOnly = await engine.SearchAsync("q-cat", new SearchOptions(
            Limit: 10,
            ExcludedDocumentIds: new HashSet<string> { "d1", "d2" }));

        // cat scores: d1 3, d2 2, d3 2, d5 1. d1/d2 excluded -> d3 2, d5 1.
        Assert.Equal(["d3", "d5"], excludedOnly.Select(result => result.DocumentId));
        Assert.Equal([2.0, 1.0], excludedOnly.Select(result => result.Score));
    }

    [Fact]
    public void FilterGateHandlesTombstonesAndReusedOrdinals()
    {
        var engine = FiveDocs();

        // Remove d2 (ordinal 1) and add d6 (topic b) reusing the freed ordinal.
        Assert.True(engine.Remove("d2"));
        engine.Add(Doc("d6", "b"));

        var filtered = engine.Search("q", new SearchOptions(
            Limit: 10,
            Filters: new[] { TopicA },
            ExcludedDocumentIds: new HashSet<string> { "d1" }));

        Assert.Equal(["d4", "d3"], filtered.Select(result => result.DocumentId));
        Assert.DoesNotContain(filtered, result => result.DocumentId is "d2" or "d6");
    }

    [Fact]
    public void FilteredSearchNeverReturnsAFilteredOutDocumentAsAFallbackForAnUnderfullPage()
    {
        var engine = FiveDocs();

        var page = engine.Search("q", new SearchOptions(
            Limit: 10,
            Filters: new[] { new MetadataFilter("topic", MetadataFilterOperator.Equal, "missing") }));

        Assert.Empty(page);
    }

    [Fact]
    public void SearchIntoAppliesTheSameGate()
    {
        var engine = FiveDocs();
        var buffer = new SearchResult[3];

        int count = engine.SearchInto(
            "q",
            buffer,
            new SearchOptions(
                Limit: 3,
                Filters: [TopicA],
                ExcludedDocumentIds: new HashSet<string> { "d4" }));

        Assert.Equal(["d1", "d3"], buffer.Take(count).Select(result => result.DocumentId));
        Assert.Equal([4.0, 2.0], buffer.Take(count).Select(result => result.Score));
    }

    [Fact]
    public void FilterGateWithoutFiltersStillReturnsTheWholePage()
    {
        var engine = FiveDocs();

        var page = engine.Search("q", new SearchOptions(Limit: 3));

        Assert.Equal(["d5", "d1", "d4"], page.Select(result => result.DocumentId));
    }
}
