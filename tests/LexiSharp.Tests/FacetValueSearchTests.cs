using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class FacetValueSearchTests
{
    private static readonly FacetValue[] Values =
    [
        new("Shoes", 12),
        new("Shoe care", 3),
        new("New York", 7),
        new("New Balance", 5),
        new("Sports shoes", 9),
        new("Éclair", 2),
    ];

    [Fact]
    public void Match_FiltersByPrefixWordAndCaseAccentNormalization()
    {
        Assert.Equal(
            ["Shoe care", "Shoes", "Sports shoes"],
            FacetValueSearch.Match(Values, "sho").Select(v => v.Value));

        Assert.Equal(
            ["New York"],
            FacetValueSearch.Match(Values, "york").Select(v => v.Value));

        Assert.Equal(
            ["Éclair"],
            FacetValueSearch.Match(Values, "ecl").Select(v => v.Value));
    }

    [Fact]
    public void Match_AllowsSmallTypoByWordLength()
    {
        Assert.Equal(
            ["Shoe care", "Shoes", "Sports shoes"],
            FacetValueSearch.Match(Values, "shoee").Select(v => v.Value));
        Assert.Empty(FacetValueSearch.Match(Values, "shx"));
        Assert.Equal(
            ["Shoes"],
            FacetValueSearch.Match([new FacetValue("Shoes", 1), new FacetValue("Boot", 1)], "shoee").Select(v => v.Value));
    }

    [Fact]
    public void Match_EmptyTextReturnsAllInRequestedOrderAndLimit()
    {
        Assert.Equal(
            ["New Balance", "New York", "Shoe care", "Shoes", "Sports shoes", "Éclair"],
            FacetValueSearch.Match(Values, null).Select(v => v.Value));

        Assert.Equal(
            ["Shoes", "Sports shoes", "New York"],
            FacetValueSearch.Match(Values, "", limit: 3, sortBy: FacetSort.Count).Select(v => v.Value));

        Assert.Equal(
            ["Shoe care", "Shoes"],
            FacetValueSearch.Match(Values, "sho", limit: 2).Select(v => v.Value));
    }

    [Fact]
    public void Search_ReportsPreLimitMatchAndDistinctCounts()
    {
        var result = FacetValueSearch.Search(Values, "sho", limit: 2);

        Assert.Equal(["Shoe care", "Shoes"], result.Values.Select(v => v.Value));
        Assert.Equal(3, result.TotalMatched);
        Assert.Equal(Values.Length, result.TotalValues);
        Assert.True(result.HasMore);

        var complete = FacetValueSearch.Search(Values, null, limit: 100);
        Assert.Equal(Values.Length, complete.TotalMatched);
        Assert.Equal(Values.Length, complete.TotalValues);
        Assert.False(complete.HasMore);
    }

    [Fact]
    public void Match_RejectsNullValuesAndNonPositiveLimit()
    {
        Assert.Throws<ArgumentNullException>(() => FacetValueSearch.Match(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => FacetValueSearch.Match(Values, limit: 0));
    }

    [Fact]
    public void Engine_SearchFacetValues_CountsOverWholeMatchSetIgnoringPaging()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("1", "fast car", new Dictionary<string, string> { ["kind"] = "article" }));
        index.Add(new SearchDocument("2", "fast car", new Dictionary<string, string> { ["kind"] = "article" }));
        index.Add(new SearchDocument("3", "fast car", new Dictionary<string, string> { ["kind"] = "talk" }));
        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());

        var values = ((IFacetedSearchEngine)engine).SearchFacetValues(
            "fast",
            "kind",
            "art",
            options: new SearchOptions { Limit = 1 });

        var value = Assert.Single(values);
        Assert.Equal("article", value.Value);
        Assert.Equal(2, value.Count);
    }

    [Fact]
    public void EngineAndTypedIndex_SearchFacetValuesPage_ExposeTotals()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("1", "fast car", new Dictionary<string, string> { ["kind"] = "article" }));
        index.Add(new SearchDocument("2", "fast car", new Dictionary<string, string> { ["kind"] = "article" }));
        index.Add(new SearchDocument("3", "fast car", new Dictionary<string, string> { ["kind"] = "talk" }));
        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());

        var page = ((IFacetedSearchEngine)engine).SearchFacetValuesPage("fast", "kind", limit: 1);

        Assert.Equal("article", Assert.Single(page.Values).Value);
        Assert.Equal(2, page.TotalMatched);
        Assert.Equal(2, page.TotalValues);
        Assert.True(page.HasMore);

        var empty = ((IFacetedSearchEngine)engine).SearchFacetValuesPage(
            "fast", "missing", "a", limit: 1);
        Assert.Empty(empty.Values);
        Assert.Equal(0, empty.TotalMatched);
        Assert.Equal(0, empty.TotalValues);
    }

    [Fact]
    public void TypedIndex_SearchFacetValues_ReturnsMatchingCounts()
    {
        var index = new LexiSharpIndex<Document>(o =>
        {
            o.Id = d => d.Id;
            o.Text = d => d.Text;
            o.Fields = d => new Dictionary<string, string> { ["kind"] = d.Kind };
        });
        index.Add(new Document("1", "fast car", "article"));
        index.Add(new Document("2", "fast car", "article"));
        index.Add(new Document("3", "fast car", "talk"));

        var values = index.SearchFacetValues("fast", "kind", text: "ar");

        Assert.Equal(new FacetValue("article", 2), Assert.Single(values));

        var page = index.SearchFacetValuesPage("fast", "kind", text: "a", limit: 1);
        Assert.Equal("article", Assert.Single(page.Values).Value);
        Assert.Equal(1, page.TotalMatched);
        Assert.Equal(2, page.TotalValues);
    }

    private sealed record Document(string Id, string Text, string Kind);
}
