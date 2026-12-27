using LexiSharp.Core;
using LexiSharp.Indexing;
using Xunit;

namespace LexiSharp.Tests;

public class QueryJsonTests
{
    [Fact]
    public void Write_OmitsDefaultsAndWritesCanonicalOrder()
    {
        string json = QueryJson.Write(new QueryRequest());

        Assert.Equal("{\"v\":1}", json);
    }

    [Fact]
    public void Write_IncludesQueryFilterAndPaging()
    {
        var request = new QueryRequest
        {
            Query = "machine -draft",
            Filter = "year>=2020 and kind = article",
            Limit = 20,
            Offset = 5,
            ParseQuerySyntax = false,
        };

        string json = QueryJson.Write(request);

        Assert.Equal(
            "{\"v\":1,\"q\":\"machine -draft\",\"filter\":\"year >= \\\"2020\\\" AND kind = \\\"article\\\"\",\"limit\":20,\"offset\":5,\"parseQuerySyntax\":false}",
            json);
    }

    [Fact]
    public void Read_AcceptsAnyPropertyOrderAndCanonicalWriteIsStable()
    {
        const string input = """
            {
              "limit": 20,
              "q": "machine -draft",
              "v": 1,
              "filter": "year >= 2020",
              "offset": 5,
              "parseQuerySyntax": false
            }
            """;

        var request = QueryJson.Read(input);
        string canonical = QueryJson.Write(request);

        Assert.Equal(new QueryRequest
        {
            Query = "machine -draft",
            Filter = "year >= \"2020\"",
            Limit = 20,
            Offset = 5,
            ParseQuerySyntax = false,
        }, QueryJson.Read(canonical));
        Assert.Equal(canonical, QueryJson.Write(QueryJson.Read(canonical)));
    }

    [Fact]
    public void RoundTrip_PreservesRequest()
    {
        var request = new QueryRequest
        {
            Query = "/mach?ne/ AND year:[2020 TO 2024]",
            Filter = "kind = \"article\" AND tags CONTAINS \"nlp\"",
            Limit = 3,
            Offset = 2,
            ParseQuerySyntax = true,
        };

        var roundTripped = QueryJson.Read(QueryJson.Write(request));

        Assert.Equal(request.Query, roundTripped.Query);
        Assert.Equal(FilterString.Print(FilterString.Parse(request.Filter)), FilterString.Print(FilterString.Parse(roundTripped.Filter!)));
        Assert.Equal(request.Limit, roundTripped.Limit);
        Assert.Equal(request.Offset, roundTripped.Offset);
        Assert.Equal(request.ParseQuerySyntax, roundTripped.ParseQuerySyntax);
    }

    [Fact]
    public void ToSearchOptions_AppliesRequestFieldsAndFilter()
    {
        var request = new QueryRequest
        {
            Filter = "year >= 2020 AND kind = article",
            Limit = 7,
            Offset = 3,
            ParseQuerySyntax = false,
        };

        var options = request.ToSearchOptions(new SearchOptions(MinimumScore: 1.5));

        Assert.Equal(7, options.Limit);
        Assert.Equal(3, options.Offset);
        Assert.False(options.ParseQuerySyntax);
        Assert.Equal(1.5, options.MinimumScore);
        Assert.NotNull(options.Filter);
        Assert.True(options.Filter!.Matches(new SearchDocument("1", "x", new Dictionary<string, string> { ["year"] = "2023", ["kind"] = "article" })));
    }

    [Fact]
    public void SearchExtension_AppliesQueryFilterAndPaging()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("1", "machine learning", Fields: new Dictionary<string, string> { ["kind"] = "article", ["year"] = "2024" }));
        index.Add(new SearchDocument("2", "machine translation", Fields: new Dictionary<string, string> { ["kind"] = "article", ["year"] = "2022" }));
        index.Add(new SearchDocument("3", "machine notes", Fields: new Dictionary<string, string> { ["kind"] = "draft", ["year"] = "2024" }));
        var engine = new LexiSharp.Ranking.RankedTextSearchEngine(index, new LexiSharp.Ranking.Bm25Scorer());

        var request = new QueryRequest
        {
            Query = "machine",
            Filter = "kind = article AND year >= 2023",
        };

        var hits = engine.Search(request);

        var hit = Assert.Single(hits);
        Assert.Equal("1", hit.DocumentId);
        Assert.Empty(engine.Search(request with { Offset = 1 }));
    }

    [Fact]
    public void Read_RejectsUnknownPropertiesAndBadValues()
    {
        Assert.Throws<ArgumentException>(() => QueryJson.Read("{}"));
        Assert.Throws<ArgumentException>(() => QueryJson.Read("{\"v\":2}"));
        Assert.Throws<ArgumentException>(() => QueryJson.Read("{\"v\":1,\"unknown\":1}"));
        Assert.Throws<ArgumentException>(() => QueryJson.Read("{\"v\":1,\"q\":1}"));
        Assert.Throws<ArgumentException>(() => QueryJson.Read("{\"v\":1,\"limit\":-1}"));
        Assert.Throws<ArgumentException>(() => QueryJson.Read("{\"v\":1,\"parseQuerySyntax\":\"yes\"}"));
        Assert.Throws<ArgumentException>(() => QueryJson.Read("[]"));
    }

    [Fact]
    public void Read_RejectsInvalidFilter()
    {
        Assert.Throws<FormatException>(() => QueryJson.Read("{\"v\":1,\"filter\":\"kind =\"}"));
    }

    [Fact]
    public void NullArgumentsAndNegativePaging_AreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => QueryJson.Write(null!));
        Assert.Throws<ArgumentNullException>(() => QueryJson.Read(null!));
        Assert.Throws<ArgumentException>(() => QueryJson.Write(new QueryRequest { Limit = -1 }));
        Assert.Throws<ArgumentException>(() => QueryJson.Write(new QueryRequest { Offset = -1 }));
        Assert.Throws<ArgumentException>(() => QueryJson.Read("{\"v\":1,\"offset\":-1}"));
        Assert.Throws<ArgumentException>(() => QueryJson.Read("{\"v\":1,\"filter\":1}"));
        Assert.Throws<ArgumentException>(() => QueryJson.Read("not json"));
    }

    [Fact]
    public void ToSearchOptions_WithNoFilter_PreservesTheBaselineFilter()
    {
        var baselineFilter = FilterExpression.Compare("kind", MetadataFilterOperator.Equal, "article");

        var options = new QueryRequest { Limit = 3 }.ToSearchOptions(new SearchOptions { Filter = baselineFilter });

        Assert.Same(baselineFilter, options.Filter);
        Assert.Equal(3, options.Limit);
    }

    [Fact]
    public void Write_RejectsUnsupportedVersion()
    {
        Assert.Throws<ArgumentException>(() => QueryJson.Write(new QueryRequest { Version = 2 }));
    }
}
