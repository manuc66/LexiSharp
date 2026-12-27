using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class DistinctSearchTests
{
    private static RankedTextSearchEngine Engine()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("d1", "alpha", new Dictionary<string, string> { ["sku"] = "a", ["price"] = "10" }));
        index.Add(new SearchDocument("d2", "alpha", new Dictionary<string, string> { ["sku"] = "a", ["price"] = "2" }));
        index.Add(new SearchDocument("d3", "alpha", new Dictionary<string, string> { ["sku"] = "b", ["price"] = "5" }));
        index.Add(new SearchDocument("d4", "alpha", new Dictionary<string, string> { ["sku"] = "b", ["price"] = "1" }));
        index.Add(new SearchDocument("d5", "alpha", new Dictionary<string, string> { ["price"] = "9" }));
        index.Add(new SearchDocument("d6", "alpha"));
        return new RankedTextSearchEngine(index, new Bm25Scorer());
    }

    [Fact]
    public void Search_Distinct_KeepsBestDocumentPerValueAndKeepsMissingValuesSeparate()
    {
        var engine = Engine();

        var results = engine.Search("alpha", new SearchOptions { Distinct = "sku", Limit = 10 });

        Assert.Equal(["d1", "d3", "d5", "d6"], results.Select(r => r.DocumentId));
    }

    [Fact]
    public void Search_Distinct_KeepsBestDocumentInSortOrderAndAppliesPagingAfterCollapse()
    {
        var engine = Engine();
        var options = new SearchOptions
        {
            Distinct = "sku",
            Sort = [new SortField("price")],
            Limit = 2,
        };

        var first = engine.Search("alpha", options);
        var second = engine.Search("alpha", options with { Offset = 2 });

        Assert.Equal(["d4", "d2"], first.Select(r => r.DocumentId));
        Assert.Equal(["d5", "d6"], second.Select(r => r.DocumentId));
    }

    [Fact]
    public void Search_Distinct_HonoursTieBreak()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("z", "alpha", new Dictionary<string, string> { ["sku"] = "same" }));
        index.Add(new SearchDocument("a", "alpha", new Dictionary<string, string> { ["sku"] = "same" }));
        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());

        var byId = engine.Search("alpha", new SearchOptions { Distinct = "sku" });
        var byInsertion = engine.Search("alpha", new SearchOptions
        {
            Distinct = "sku",
            TieBreak = TieBreak.InsertionOrder,
        });

        Assert.Equal("a", Assert.Single(byId).DocumentId);
        Assert.Equal("z", Assert.Single(byInsertion).DocumentId);
    }

    [Fact]
    public void SearchSorted_DistinctCursorPagesTileTheCollapsedResult()
    {
        var engine = Engine();
        var sort = new[] { new SortField("price") };
        string? cursor = null;
        var collected = new List<string>();

        for (int pageIndex = 0; pageIndex < 10; pageIndex++)
        {
            SearchPage page = engine.SearchSorted(
                "alpha",
                new SearchOptions { Distinct = "sku", Sort = sort, Limit = 2, SearchAfter = cursor });

            collected.AddRange(page.Results.Select(r => r.DocumentId));
            cursor = page.NextCursor;

            if (cursor is null)
                break;
        }

        Assert.Equal(["d4", "d2", "d5", "d6"], collected);
        Assert.Null(cursor);
    }

    [Fact]
    public void Search_Distinct_AppliesFiltersAndQueryGatesBeforeCollapsing()
    {
        var engine = Engine();

        var filtered = engine.Search("alpha", new SearchOptions
        {
            Distinct = "sku",
            Filters = [new MetadataFilter("price", MetadataFilterOperator.NotEqual, "1")],
        });

        Assert.Equal(["d1", "d3", "d5", "d6"], filtered.Select(r => r.DocumentId));
    }

    [Fact]
    public void SearchWithFacets_CountsTheWholeMatchSetIndependentlyOfDistinct()
    {
        var engine = Engine();

        var faceted = engine.SearchWithFacets(
            "alpha",
            new SearchOptions { Distinct = "sku", Limit = 10 },
            ["sku"]);

        Assert.Equal(["d1", "d3", "d5", "d6"], faceted.Results.Select(r => r.DocumentId));
        var bucket = Assert.Single(faceted.Buckets);
        Assert.Equal(2, bucket.DistinctCount);
        Assert.Equal(4, bucket.Values.Sum(v => v.Count));
    }

    [Fact]
    public void Search_Distinct_RejectsBlankFieldName()
    {
        var engine = Engine();

        Assert.Throws<ArgumentException>(() => engine.Search("alpha", new SearchOptions { Distinct = "" }));
        Assert.Throws<ArgumentException>(() => engine.Search("alpha", new SearchOptions { Distinct = "  " }));
    }
}
