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

    [Fact]
    public void Write_StructuredWhereSortCursorDistinctFacetsAndNumericFacets_IsCanonical()
    {
        var request = new QueryRequest
        {
            Query = "machine",
            Where = new QueryAndFilter
            {
                Operands =
                [
                    new QueryComparisonFilter { Field = "kind", Operator = "=", Value = "article" },
                    new QueryNotFilter
                    {
                        Operand = new QueryRangeFilter
                        {
                            Field = "year",
                            Lower = "2020",
                            Upper = "2024",
                            IncludeLower = true,
                            IncludeUpper = false,
                        },
                    },
                    new QueryExistsFilter { Field = "tags" },
                ],
            },
            Sort = [new SortField("year", SortDirection.Descending), new SortField("kind")],
            SearchAfter = "cursor-1",
            Distinct = "sku",
            Facets = ["kind", "tags"],
            NumericFacets =
            [
                new QueryHistogramFacet { Field = "year", Buckets = 5 },
                new QueryRangeFacet { Field = "price", Boundaries = [0, 10, 50] },
            ],
        };

        string json = QueryJson.Write(request);

        Assert.Contains("\"where\":{\"kind\":\"and\",\"operands\":[{\"kind\":\"comparison\",\"field\":\"kind\",\"op\":\"=\",\"value\":\"article\"}", json, StringComparison.Ordinal);
        Assert.Contains("{\"kind\":\"not\",\"operand\":{\"kind\":\"range\",\"field\":\"year\",\"lower\":\"2020\",\"upper\":\"2024\",\"includeLower\":true,\"includeUpper\":false}}", json, StringComparison.Ordinal);
        Assert.Contains("{\"kind\":\"exists\",\"field\":\"tags\"}", json, StringComparison.Ordinal);
        Assert.Contains("\"sort\":[{\"field\":\"year\",\"direction\":\"descending\"},{\"field\":\"kind\"}]", json, StringComparison.Ordinal);
        Assert.Contains("\"searchAfter\":\"cursor-1\"", json, StringComparison.Ordinal);
        Assert.Contains("\"distinct\":\"sku\"", json, StringComparison.Ordinal);
        Assert.Contains("\"facets\":[\"kind\",\"tags\"]", json, StringComparison.Ordinal);
        Assert.Contains("\"numericFacets\":[{\"kind\":\"histogram\",\"buckets\":5,\"field\":\"year\"},{\"kind\":\"ranges\",\"boundaries\":[0,10,50],\"field\":\"price\"}]", json, StringComparison.Ordinal);

        QueryRequest read = QueryJson.Read(json);
        Assert.Equal(json, QueryJson.Write(read));
        Assert.Equal("article", Assert.IsType<QueryComparisonFilter>(Assert.IsType<QueryAndFilter>(read.Where).Operands[0]).Value);
        Assert.Equal(5, Assert.IsType<QueryHistogramFacet>(read.NumericFacets![0]).Buckets);
        Assert.Equal([0, 10, 50], Assert.IsType<QueryRangeFacet>(read.NumericFacets![1]).Boundaries);
        Assert.Equal(SortDirection.Descending, read.Sort![0].Direction);
        Assert.Equal("cursor-1", read.SearchAfter);
        Assert.Equal("sku", read.Distinct);
    }

    [Fact]
    public void ToSearchOptions_CombinesFilterStringAndWhereAndMapsStructuredOptions()
    {
        var request = new QueryRequest
        {
            Filter = "year >= 2020",
            Where = new QueryComparisonFilter { Field = "kind", Operator = "=", Value = "article" },
            Sort = [new SortField("year")],
            SearchAfter = "c",
            Distinct = "sku",
            Limit = 4,
        };

        var options = request.ToSearchOptions();
        var match = new SearchDocument("1", "x", new Dictionary<string, string>
        {
            ["year"] = "2023",
            ["kind"] = "article",
        });

        Assert.True(options.Filter!.Matches(match));
        Assert.False(options.Filter.Matches(new SearchDocument("2", "x", new Dictionary<string, string>
        {
            ["year"] = "2023",
            ["kind"] = "draft",
        })));
        Assert.Equal([new SortField("year")], options.Sort);
        Assert.Equal("c", options.SearchAfter);
        Assert.Equal("sku", options.Distinct);
        Assert.Equal(4, options.Limit);
    }

    [Theory]
    [InlineData("""{"v":1,"where":{"kind":"comparison","field":"kind","op":"~","value":"a"}}""", "Unknown filter operator")]
    [InlineData("""{"v":1,"where":{"kind":"comparison","field":" ","op":"=","value":"a"}}""", "field name")]
    [InlineData("""{"v":1,"where":{"kind":"and","operands":[]}}""", "at least one operand")]
    [InlineData("""{"v":1,"where":{"kind":"not"}}""", "requires an operand")]
    [InlineData("""{"v":1,"where":{"kind":"comparison","field":"kind","op":"=","value":"a","extra":1}}""", "extra")]
    [InlineData("""{"v":1,"where":{"kind":"missing"}}""", "missing")]
    [InlineData("""{"v":1,"numericFacets":[{"kind":"histogram","field":"year","buckets":0}]}""", "bucketCount")]
    [InlineData("""{"v":1,"numericFacets":[{"kind":"ranges","field":"price","boundaries":[0]}]}""", "boundaries")]
    public void Read_StructuredFiltersAndFacets_RejectInvalidNodes(string json, string expectedText)
    {
        var exception = Assert.Throws<ArgumentException>(() => QueryJson.Read(json));

        Assert.Contains(expectedText, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Write_RejectsInvalidStructuredFields()
    {
        Assert.Throws<ArgumentException>(() => QueryJson.Write(new QueryRequest { SearchAfter = " " }));
        Assert.Throws<ArgumentException>(() => QueryJson.Write(new QueryRequest { Distinct = " " }));
        Assert.Throws<ArgumentException>(() => QueryJson.Write(new QueryRequest { Facets = ["kind", " "] }));
        Assert.Throws<ArgumentException>(() => QueryJson.Write(new QueryRequest { Sort = [new SortField("kind"), new SortField("kind")] }));
        Assert.Throws<ArgumentException>(() => QueryJson.Write(new QueryRequest
        {
            Sort = [new SortField("kind", (SortDirection)99)],
        }));
        Assert.ThrowsAny<ArgumentException>(() => QueryJson.Write(new QueryRequest
        {
            NumericFacets = [new QueryHistogramFacet { Field = "year", Buckets = 0 }],
        }));
    }

    [Fact]
    public void SearchWithFacetsExtension_UsesFacetsNumericFacetsAndAdvancedOptions()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("1", "machine", new Dictionary<string, string>
        {
            ["kind"] = "article", ["year"] = "2024", ["sku"] = "a",
        }));
        index.Add(new SearchDocument("2", "machine", new Dictionary<string, string>
        {
            ["kind"] = "article", ["year"] = "2022", ["sku"] = "b",
        }));
        index.Add(new SearchDocument("3", "machine", new Dictionary<string, string>
        {
            ["kind"] = "draft", ["year"] = "2023", ["sku"] = "c",
        }));
        var engine = new LexiSharp.Ranking.RankedTextSearchEngine(index, new LexiSharp.Ranking.Bm25Scorer());
        var request = new QueryRequest
        {
            Query = "machine",
            Where = new QueryComparisonFilter { Field = "kind", Operator = "=", Value = "article" },
            NumericFacets = [new QueryHistogramFacet { Field = "year", Buckets = 2 }],
            Sort = [new SortField("year", SortDirection.Descending)],
            Limit = 1,
        };

        FacetedSearchResult result = engine.SearchWithFacets(request);

        Assert.Equal("1", Assert.Single(result.Results).DocumentId);
        var bucket = Assert.Single(result.NumericBuckets);
        Assert.Equal(2022, bucket.Min);
        Assert.Equal(2024, bucket.Max);
    }

}
