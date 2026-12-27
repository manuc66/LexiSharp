using System.Text.Json;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

public class SearchToolTests
{
    private sealed record Document(string Id, string Text, string Kind, string Year);

    private static LexiSharpIndex<Document> CreateIndex()
    {
        var index = new LexiSharpIndex<Document>(o =>
        {
            o.Id = d => d.Id;
            o.Text = d => d.Text;
            o.Fields = d => new Dictionary<string, string>
            {
                ["kind"] = d.Kind,
                ["year"] = d.Year,
                ["tags"] = d.Kind == "article" ? "search|ranking" : "news",
            };
        });

        index.AddRange(
        [
            new Document("1", "neural search ranking", "article", "2021"),
            new Document("2", "neural search ranking", "article", "2024"),
            new Document("3", "neural search news", "note", "2023"),
            new Document("4", "cooking recipe", "article", "2024"),
        ]);

        return index;
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    [Fact]
    public void Schema_IsGeneratedFromDiscoveredMappingFields()
    {
        var index = CreateIndex();
        var tool = index.CreateSearchTool(new SearchToolOptions
        {
            Name = "docs_search",
            Description = "Search docs.",
            DefaultLimit = 5,
            MaxLimit = 20,
            FieldDescriptions = new Dictionary<string, string> { ["kind"] = "Document kind" },
        });

        var schema = tool.Schema;
        Assert.Equal("docs_search", schema.Name);
        Assert.Equal("Search docs.", schema.Description);

        JsonElement input = Parse(schema.InputSchema);
        Assert.Equal("object", input.GetProperty("type").GetString());
        Assert.Equal(["query"], input.GetProperty("required").EnumerateArray().Select(v => v.GetString()));
        Assert.False(input.GetProperty("additionalProperties").GetBoolean());

        JsonElement properties = input.GetProperty("properties");
        Assert.Equal(5, properties.GetProperty("limit").GetProperty("default").GetInt32());
        Assert.Equal(20, properties.GetProperty("limit").GetProperty("maximum").GetInt32());
        Assert.Contains("kind (Document kind)", properties.GetProperty("filter").GetProperty("description").GetString());
        Assert.Contains("tags", properties.GetProperty("filter").GetProperty("description").GetString());

        Assert.Equal(
            ["kind", "tags", "year"],
            properties.GetProperty("facets").GetProperty("items").GetProperty("enum").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(
            ["kind", "tags", "year"],
            properties.GetProperty("sort").GetProperty("items").GetProperty("properties").GetProperty("field").GetProperty("enum").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(
            ["kind", "tags", "year"],
            properties.GetProperty("distinct").GetProperty("enum").EnumerateArray().Select(v => v.GetString()));
        Assert.True(properties.GetProperty("numeric_facets").TryGetProperty("items", out _));

        JsonElement descriptor = Parse(schema.ToJson());
        Assert.Equal("docs_search", descriptor.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Object, descriptor.GetProperty("inputSchema").ValueKind);
        Assert.Equal("object", descriptor.GetProperty("inputSchema").GetProperty("type").GetString());
    }

    [Fact]
    public void Schema_ExplicitFieldsAndEmptyIndexUseConfiguredOrDiscoveredNames()
    {
        var index = new LexiSharpIndex<Document>(o =>
        {
            o.Id = d => d.Id;
            o.Text = d => d.Text;
        });
        var tool = index.CreateSearchTool(new SearchToolOptions
        {
            Fields = ["zeta", "alpha", "alpha", " "],
        });

        JsonElement input = Parse(tool.Schema.InputSchema);
        Assert.Equal(
            ["alpha", "zeta"],
            input.GetProperty("properties").GetProperty("facets").GetProperty("items").GetProperty("enum").EnumerateArray().Select(v => v.GetString()));

        var emptyTool = new LexiSharpIndex<Document>(o =>
        {
            o.Id = d => d.Id;
            o.Text = d => d.Text;
        }).CreateSearchTool();
        JsonElement emptyInput = Parse(emptyTool.Schema.InputSchema);
        Assert.False(emptyInput.GetProperty("properties").GetProperty("facets").GetProperty("items").TryGetProperty("enum", out _));
    }

    [Fact]
    public void Schema_RejectsInvalidOptions()
    {
        var index = CreateIndex();

        Assert.Throws<ArgumentNullException>(() => new SearchTool<Document>(null!));
        Assert.Throws<ArgumentException>(() => index.CreateSearchTool(new SearchToolOptions { Name = " " }));
        Assert.Throws<ArgumentException>(() => index.CreateSearchTool(new SearchToolOptions { Description = " " }));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.CreateSearchTool(new SearchToolOptions { MaxLimit = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.CreateSearchTool(new SearchToolOptions { DefaultLimit = 11, MaxLimit = 10 }));
    }

    [Fact]
    public void Invoke_RunsQueryWithFilterFacetsAndNumericFacets()
    {
        var index = CreateIndex();
        var tool = index.CreateSearchTool();
        var page = tool.Invoke("""
            {
              "query": "neural search",
              "filter": "kind = \"article\" AND year >= 2023",
              "facets": ["kind", "tags"],
              "numeric_facets": [
                {"field": "year", "buckets": 2},
                {"field": "year", "boundaries": [2020, 2025]}
              ],
              "limit": 5
            }
            """);

        Assert.Equal(["2"], page.Results.Select(r => r.DocumentId));
        Assert.Equal(2, page.Buckets.Count);
        Assert.Equal("article", Assert.Single(page.Buckets[0].Values).Value);
        Assert.Equal(2, page.NumericBuckets.Count);
        Assert.Single(page.NumericBuckets[0].Ranges);
        Assert.True(page.NumericBuckets[0].Ranges[0].UpperInclusive);
        Assert.Equal(2024, page.NumericBuckets[0].Min);
        Assert.Equal(2024, page.NumericBuckets[0].Max);
        Assert.Equal(2024, page.NumericBuckets[1].Min);
        Assert.Null(page.NextCursor);
    }

    [Fact]
    public void Invoke_SupportsSortCursorDistinctAndHighlighting()
    {
        var index = CreateIndex();
        var tool = index.CreateSearchTool();

        var first = tool.Invoke("""
            {
              "query": "neural search",
              "sort": [{"field": "year", "direction": "descending"}],
              "facets": ["kind"],
              "limit": 1,
              "highlight": true
            }
            """);

        Assert.Equal("2", Assert.Single(first.Results).DocumentId);
        Assert.NotNull(first.Results[0].HighlightedText);
        Assert.NotNull(first.NextCursor);
        Assert.Single(first.Buckets);

        var second = tool.Invoke($$"""
            {
              "query": "neural search",
              "sort": [{"field": "year", "direction": "descending"}],
              "search_after": "{{first.NextCursor}}",
              "limit": 1
            }
            """);
        Assert.Equal("3", Assert.Single(second.Results).DocumentId);
        Assert.NotNull(second.NextCursor);

        var distinct = tool.Invoke("""
            {
              "query": "neural search",
              "distinct": "kind",
              "sort": [{"field": "year"}],
              "limit": 10
            }
            """);
        Assert.Equal(["1", "3"], distinct.Results.Select(r => r.DocumentId));
    }

    [Fact]
    public void Invoke_SupportsOffsetAndMinimumScore()
    {
        var index = CreateIndex();
        var tool = index.CreateSearchTool();

        var offset = tool.Invoke("""{"query":"neural","offset":1,"limit":2}""");
        Assert.Equal(2, offset.Results.Count);

        var floor = tool.Invoke("""{"query":"neural","minimum_score":1e9}""");
        Assert.Empty(floor.Results);
    }

    [Theory]
    [InlineData("not json", "Invalid search tool arguments JSON")]
    [InlineData("[]", "must be a JSON object")]
    [InlineData("{}", "query")]
    [InlineData("""{"query":1}""", "$.query")]
    [InlineData("""{"query":"x","limit":0}""", "$.limit")]
    [InlineData("""{"query":"x","limit":101}""", "$.limit")]
    [InlineData("""{"query":"x","offset":-1}""", "$.offset")]
    [InlineData("""{"query":"x","minimum_score":"high"}""", "$.minimum_score")]
    [InlineData("""{"query":"x","highlight":"yes"}""", "$.highlight")]
    [InlineData("""{"query":"x","facets":"kind"}""", "$.facets")]
    [InlineData("""{"query":"neural","facets":["kind","kind"],"limit":10}""", null)]
    [InlineData("""{"query":"x","facets":[1]}""", "$.facets[0]")]
    [InlineData("""{"query":"x","numeric_facets":[{"field":"year"}]}""", "exactly one")]
    [InlineData("""{"query":"x","numeric_facets":[{"field":"year","buckets":2,"boundaries":[0,1]}]}""", "exactly one")]
    [InlineData("""{"query":"x","numeric_facets":[{"field":"year","boundaries":[0]}]}""", "at least two")]
    [InlineData("""{"query":"x","numeric_facets":[{"field":"year","boundaries":[0,"1"]}]}""", "finite number")]
    [InlineData("""{"query":"x","numeric_facets":[{"field":"year","buckets":0}]}""", "between 1 and 200")]
    [InlineData("""{"query":"x","numeric_facets":[{"field":"year","buckets":2,"extra":1}]}""", "Unknown property")]
    [InlineData("""{"query":"x","sort":[{"field":"year","direction":"up"}]}""", "$.sort[0].direction")]
    [InlineData("""{"query":"x","sort":[{"direction":"ascending"}]}""", "requires 'field'")]
    [InlineData("""{"query":"x","distinct":" "}""", "$.distinct")]
    [InlineData("""{"query":"x","search_after":""}""", "$.search_after")]
    [InlineData("""{"query":"x","nope":1}""", "Unknown search tool argument")]
    [InlineData("""{"query":"x","query":"y"}""", "Duplicate search tool argument")]
    public void Invoke_RejectsInvalidArguments(string json, string? expectedMessage)
    {
        var tool = CreateIndex().CreateSearchTool();

        if (expectedMessage is null)
        {
            var page = tool.Invoke(json);
            Assert.Single(page.Buckets);
            return;
        }

        var exception = Assert.Throws<ArgumentException>(() => tool.Invoke(json));
        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Invoke_InvalidFilter_ThrowsFormatException()
    {
        var tool = CreateIndex().CreateSearchTool();

        Assert.Throws<FormatException>(() => tool.Invoke("""{"query":"neural","filter":"kind ="}"""));
    }

    [Fact]
    public void SearchPage_HonoursTypedFilterSortDistinctAndCursor()
    {
        var index = CreateIndex();

        var first = index.SearchPage(
            "neural search",
            new LexiSharpQueryOptions(Limit: 1)
            {
                Filter = FilterString.Parse("year >= 2021"),
                Sort = [new SortField("year")],
                Distinct = "kind",
            },
            facetFields: ["kind"]);

        Assert.Equal("1", Assert.Single(first.Results).DocumentId);
        Assert.NotNull(first.NextCursor);
        Assert.Single(first.Buckets);

        var second = index.SearchPage(
            "neural search",
            new LexiSharpQueryOptions(Limit: 1)
            {
                Filter = FilterString.Parse("year >= 2021"),
                Sort = [new SortField("year")],
                Distinct = "kind",
                SearchAfter = first.NextCursor,
            });

        Assert.Equal("3", Assert.Single(second.Results).DocumentId);
        Assert.Null(second.NextCursor);
    }
}
