using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class SortedSearchTests
{
    private static InMemoryTextIndex Index()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("d1", "alpha beta", new Dictionary<string, string> { ["price"] = "10", ["kind"] = "b" }));
        index.Add(new SearchDocument("d2", "alpha", new Dictionary<string, string> { ["price"] = "2", ["kind"] = "a" }));
        index.Add(new SearchDocument("d3", "alpha gamma", new Dictionary<string, string> { ["price"] = "9", ["kind"] = "a" }));
        index.Add(new SearchDocument("d4", "alpha", new Dictionary<string, string> { ["kind"] = "c" }));
        index.Add(new SearchDocument("d5", "other", new Dictionary<string, string> { ["price"] = "1", ["kind"] = "z" }));
        return index;
    }

    private static RankedTextSearchEngine Engine() => new(Index(), new Bm25Scorer());

    [Fact]
    public void Search_SortsByFieldAscendingAndDescendingWithMissingLast()
    {
        var engine = Engine();

        var ascending = engine.Search("alpha", new SearchOptions { Sort = [new SortField("price")] });
        Assert.Equal(["d2", "d3", "d1", "d4"], ascending.Select(r => r.DocumentId));

        var descending = engine.Search("alpha", new SearchOptions { Sort = [new SortField("price", SortDirection.Descending)] });
        Assert.Equal(["d1", "d3", "d2", "d4"], descending.Select(r => r.DocumentId));
    }

    [Fact]
    public void Search_SortsByMultipleFieldsAndTieBreaksById()
    {
        var engine = Engine();

        var results = engine.Search("alpha", new SearchOptions
        {
            Sort =
            [
                new SortField("kind"),
                new SortField("price", SortDirection.Descending),
            ],
        });

        Assert.Equal(["d3", "d2", "d1", "d4"], results.Select(r => r.DocumentId));
    }

    [Fact]
    public void Search_SortingStillAppliesQueryFiltersGatesAndMinimumScore()
    {
        var engine = Engine();

        var filtered = engine.Search("alpha", new SearchOptions
        {
            Sort = [new SortField("price")],
            Filter = FilterString.Parse("kind != \"c\""),
        });
        Assert.Equal(["d2", "d3", "d1"], filtered.Select(r => r.DocumentId));

        var paged = engine.Search("alpha", new SearchOptions
        {
            Sort = [new SortField("price")],
            Offset = 1,
            Limit = 2,
        });
        Assert.Equal(["d3", "d1"], paged.Select(r => r.DocumentId));
    }

    [Fact]
    public void SearchSorted_PagesTileTheFullSortedResult()
    {
        var engine = Engine();
        var sort = new[] { new SortField("price") };

        var full = engine.Search("alpha", new SearchOptions { Sort = sort });
        var collected = new List<string>();
        string? cursor = null;
        int pages = 0;

        do
        {
            SearchPage page = engine.SearchSorted(
                "alpha",
                new SearchOptions { Sort = sort, SearchAfter = cursor, Limit = 2 });

            Assert.True(page.Results.Count <= 2);
            collected.AddRange(page.Results.Select(r => r.DocumentId));
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null && pages < 10);

        Assert.Equal(2, pages);
        Assert.Equal(full.Select(r => r.DocumentId), collected);
        Assert.Null(cursor);
    }

    [Fact]
    public void SearchSorted_CursorRecordsMultipleSortFieldsIncludingMissing()
    {
        var engine = Engine();
        var sort = new[]
        {
            new SortField("kind"),
            new SortField("price"),
        };

        var first = engine.SearchSorted("alpha", new SearchOptions { Sort = sort, Limit = 1 });
        var second = engine.SearchSorted("alpha", new SearchOptions { Sort = sort, Limit = 1, SearchAfter = first.NextCursor });
        var third = engine.SearchSorted("alpha", new SearchOptions { Sort = sort, Limit = 1, SearchAfter = second.NextCursor });
        var fourth = engine.SearchSorted("alpha", new SearchOptions { Sort = sort, Limit = 1, SearchAfter = third.NextCursor });

        Assert.Equal("d2", first.Results.Single().DocumentId);
        Assert.Equal("d3", second.Results.Single().DocumentId);
        Assert.Equal("d1", third.Results.Single().DocumentId);
        Assert.Equal("d4", fourth.Results.Single().DocumentId);
        Assert.Null(fourth.NextCursor);
    }

    [Fact]
    public void SearchSorted_RequiresSortAndRejectsInvalidCursorAndOffset()
    {
        var engine = Engine();

        Assert.Throws<ArgumentException>(() => engine.SearchSorted("alpha"));
        Assert.Throws<ArgumentException>(() => engine.SearchSorted("alpha", new SearchOptions { Sort = [] }));
        Assert.Throws<ArgumentException>(() => engine.SearchSorted(
            "alpha", new SearchOptions { Sort = [new SortField("price")], SearchAfter = "bad" }));
        Assert.Throws<ArgumentException>(() => engine.SearchSorted(
            "alpha", new SearchOptions { Sort = [new SortField("price")], SearchAfter = "a.b", Offset = 1 }));
        Assert.Throws<ArgumentException>(() => engine.Search("alpha",
            new SearchOptions { Sort = [new SortField("")] }));
        Assert.Throws<ArgumentException>(() => engine.Search("alpha",
            new SearchOptions { Sort = [new SortField("price"), new SortField("price")] }));
        Assert.Throws<ArgumentException>(() => engine.Search("alpha",
            new SearchOptions { SearchAfter = "anything" }));
    }

    [Fact]
    public void SearchWithFacets_KeepsSortOrderAndCountsTheWholeMatchSet()
    {
        var engine = Engine();

        var faceted = engine.SearchWithFacets(
            "alpha",
            new SearchOptions { Sort = [new SortField("price")], Limit = 1 },
            ["kind"]);

        Assert.Equal(["d2"], faceted.Results.Select(r => r.DocumentId));
        Assert.Equal(4, faceted.Buckets.Single().Values.Sum(v => v.Count));
    }
}
