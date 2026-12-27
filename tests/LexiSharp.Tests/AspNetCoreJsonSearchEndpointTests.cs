using System.Net;
using System.Text;
using System.Text.Json;
using LexiSharp;
using LexiSharp.AspNetCore;
using LexiSharp.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LexiSharp.Tests;

public class AspNetCoreJsonSearchEndpointTests
{
    private static LexiSharpIndex<SearchDocument> CreateIndex()
    {
        var index = new LexiSharpIndex<SearchDocument>();
        index.AddRange(
        [
            new SearchDocument("1", "alpha beta", new Dictionary<string, string>
            {
                ["kind"] = "article", ["rank"] = "2", ["sku"] = "a", ["year"] = "2024",
            }),
            new SearchDocument("2", "alpha", new Dictionary<string, string>
            {
                ["kind"] = "article", ["rank"] = "1", ["sku"] = "a", ["year"] = "2022",
            }),
            new SearchDocument("3", "alpha", new Dictionary<string, string>
            {
                ["kind"] = "note", ["rank"] = "3", ["sku"] = "b", ["year"] = "2023",
            }),
        ]);
        return index;
    }

    private static LexiSharpJsonSearchRequest FindArticles(int limit = 1) => new()
    {
        Query = "alpha",
        Where = new LexiSharpJsonAndFilter
        {
            Operands =
            [
                new LexiSharpJsonComparisonFilter { Field = "kind", Operator = "=", Value = "article" },
                new LexiSharpJsonRangeFilter { Field = "sku", Lower = "a", Upper = "a" },
            ],
        },
        Sort = [new LexiSharpJsonSortField { Field = "rank", Direction = "ascending" }],
        Facets = ["kind"],
        NumericFacets = [new LexiSharpJsonHistogramFacet { Field = "rank", Buckets = 2 }],
        Stats = true,
        Limit = limit,
    };

    [Fact]
    public void Handle_StructuredRequest_ReturnsHitsFacetsNumericFacetsCursorAndTerms()
    {
        var index = CreateIndex();

        var ok = Assert.IsType<Ok<LexiSharpSearchResponse<SearchDocument>>>(
            LexiSharpJsonSearchEndpoint.Handle(index, FindArticles()));

        var response = ok.Value!;
        Assert.Equal("alpha", response.Query);
        Assert.Equal("2", Assert.Single(response.Hits).DocumentId);
        Assert.NotNull(response.NextCursor);
        Assert.Equal("article", Assert.Single(Assert.Single(response.Facets!).Values).Value);
        var numeric = Assert.Single(response.NumericFacets!);
        Assert.Equal(1, numeric.Min);
        Assert.Equal(2, numeric.Max);
        Assert.Contains(response.Terms!, term => term.Term == "alpha");

        var next = Assert.IsType<Ok<LexiSharpSearchResponse<SearchDocument>>>(
            LexiSharpJsonSearchEndpoint.Handle(index, FindArticles() with { SearchAfter = response.NextCursor }));

        Assert.Equal("1", Assert.Single(next.Value!.Hits).DocumentId);
        Assert.Null(next.Value.NextCursor);
    }

    [Fact]
    public void Handle_CombinesFilterStringAndWhere_AndHighlights()
    {
        var index = CreateIndex();
        var request = new LexiSharpJsonSearchRequest
        {
            Query = "alpha",
            Filter = "rank >= 2",
            Where = new LexiSharpJsonComparisonFilter { Field = "kind", Operator = "=", Value = "note" },
            Highlight = true,
        };

        var ok = Assert.IsType<Ok<LexiSharpSearchResponse<SearchDocument>>>(
            LexiSharpJsonSearchEndpoint.Handle(index, request));

        var hit = Assert.Single(ok.Value!.Hits);
        Assert.Equal("3", hit.DocumentId);
        Assert.Contains("<em>", hit.HighlightedText);
    }

    [Fact]
    public void Handle_SupportsDistinctAndAllFilterNodeKinds()
    {
        var index = CreateIndex();
        var request = new LexiSharpJsonSearchRequest
        {
            Query = "alpha",
            Where = new LexiSharpJsonOrFilter
            {
                Operands =
                [
                    new LexiSharpJsonNotFilter
                    {
                        Operand = new LexiSharpJsonExistsFilter { Field = "missing" },
                    },
                    new LexiSharpJsonExistsFilter { Field = "missing" },
                ],
            },
            Distinct = "sku",
            Sort = [new LexiSharpJsonSortField { Field = "rank", Direction = "descending" }],
        };

        var ok = Assert.IsType<Ok<LexiSharpSearchResponse<SearchDocument>>>(
            LexiSharpJsonSearchEndpoint.Handle(index, request));

        Assert.Equal(["3", "1"], ok.Value!.Hits.Select(hit => hit.DocumentId));
    }

    [Fact]
    public void Handle_ValidatesStructuredRequestFields()
    {
        var index = CreateIndex();

        AssertError(new LexiSharpJsonSearchRequest(), "query");
        AssertError(new LexiSharpJsonSearchRequest { Query = "alpha", Limit = LexiSharpSearchEndpoint.MaxLimit + 1 }, "limit");
        AssertError(new LexiSharpJsonSearchRequest { Query = "alpha", Offset = LexiSharpSearchEndpoint.MaxOffset + 1 }, "offset");
        AssertError(new LexiSharpJsonSearchRequest { Query = "alpha", Facets = [" "] }, "facets");
        AssertError(new LexiSharpJsonSearchRequest
        {
            Query = "alpha",
            Facets = Enumerable.Range(0, LexiSharpSearchEndpoint.MaxFacetFields + 1).Select(i => $"f{i}").ToArray(),
        }, "facets");
        AssertError(new LexiSharpJsonSearchRequest
        {
            Query = "alpha",
            NumericFacets = [new LexiSharpJsonHistogramFacet { Field = "rank", Buckets = 0 }],
        }, "numericFacets");
        AssertError(new LexiSharpJsonSearchRequest
        {
            Query = "alpha",
            NumericFacets = Enumerable.Range(0, LexiSharpJsonSearchEndpoint.MaxNumericFacets + 1)
                .Select(_ => (LexiSharpJsonNumericFacet)new LexiSharpJsonHistogramFacet { Field = "rank" })
                .ToArray(),
        }, "numericFacets");
        AssertError(new LexiSharpJsonSearchRequest { Query = "alpha", Filter = "kind =" }, "filter");
        AssertError(new LexiSharpJsonSearchRequest
        {
            Query = "alpha",
            Where = new LexiSharpJsonComparisonFilter { Field = "kind", Operator = "~", Value = "a" },
        }, "where");
        AssertError(new LexiSharpJsonSearchRequest
        {
            Query = "alpha",
            Where = new LexiSharpJsonAndFilter(),
        }, "where");
        AssertError(new LexiSharpJsonSearchRequest
        {
            Query = "alpha",
            Sort = [new LexiSharpJsonSortField { Field = "rank", Direction = "up" }],
        }, "sort");
        AssertError(new LexiSharpJsonSearchRequest
        {
            Query = "alpha",
            Sort = [new LexiSharpJsonSortField { Field = "rank" }, new LexiSharpJsonSortField { Field = "rank" }],
        }, "sort");
        AssertError(new LexiSharpJsonSearchRequest { Query = "alpha", SearchAfter = "cursor" }, "searchAfter");
        AssertError(new LexiSharpJsonSearchRequest
        {
            Query = "alpha",
            SearchAfter = "cursor",
            Sort = [new LexiSharpJsonSortField { Field = "rank" }],
            Offset = 1,
        }, "searchAfter");
        AssertError(new LexiSharpJsonSearchRequest
        {
            Query = "alpha",
            SearchAfter = "not-a-cursor",
            Sort = [new LexiSharpJsonSortField { Field = "rank" }],
        }, "searchAfter");
        AssertError(new LexiSharpJsonSearchRequest { Query = "alpha", Distinct = " " }, "distinct");
        Assert.Throws<ArgumentNullException>(() => LexiSharpJsonSearchEndpoint.Handle<SearchDocument>(null!, new LexiSharpJsonSearchRequest()));
        Assert.Throws<ArgumentNullException>(() => LexiSharpJsonSearchEndpoint.Handle(index, null!));
    }

    private static void AssertError(LexiSharpJsonSearchRequest request, string expectedField)
    {
        var bad = Assert.IsType<BadRequest<LexiSharpSearchError>>(
            LexiSharpJsonSearchEndpoint.Handle(CreateIndex(), request));

        Assert.Equal(expectedField, bad.Value!.Field);
        Assert.NotEmpty(bad.Value.Message);
    }

    [Fact]
    public async Task MappedPostEndpoint_BindsPolymorphicJsonBodyAndReturnsStructuredResponse()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(CreateIndex());
        var app = builder.Build();
        app.MapLexiSharpSearch<SearchDocument>();
        app.MapLexiSharpJsonSearch<SearchDocument>();
        await app.StartAsync();

        try
        {
            var client = app.GetTestClient();
            const string body = """
                {
                  "query": "alpha",
                  "where": {
                    "kind": "and",
                    "operands": [
                      { "kind": "comparison", "field": "kind", "op": "=", "value": "article" },
                      { "kind": "not", "operand": { "kind": "exists", "field": "missing" } }
                    ]
                  },
                  "sort": [{ "field": "rank", "direction": "ascending" }],
                  "facets": ["kind"],
                  "numericFacets": [
                    { "kind": "histogram", "field": "rank", "buckets": 2 },
                    { "kind": "ranges", "field": "year", "boundaries": [2020, 2025] }
                  ],
                  "limit": 1
                }
                """;

            var response = await client.PostAsync(
                "/search", new StringContent(body, Encoding.UTF8, "application/json"));
            string raw = await response.Content.ReadAsStringAsync();

            Assert.True(response.StatusCode == HttpStatusCode.OK, $"unexpected {response.StatusCode}: {raw}");
            using var json = JsonDocument.Parse(raw);
            JsonElement root = json.RootElement;
            Assert.Equal("2", Assert.Single(root.GetProperty("hits").EnumerateArray()).GetProperty("documentId").GetString());
            Assert.Equal("article", root.GetProperty("facets")[0].GetProperty("values")[0].GetProperty("value").GetString());
            Assert.Equal(1, root.GetProperty("numericFacets")[0].GetProperty("min").GetDouble());
            Assert.Equal(2024, root.GetProperty("numericFacets")[1].GetProperty("max").GetDouble());
            Assert.True(root.TryGetProperty("nextCursor", out _));

            var bad = await client.PostAsync(
                "/search",
                new StringContent("""{"query":"alpha","where":{"kind":"comparison","field":"kind","op":"~","value":"x"}}""", Encoding.UTF8, "application/json"));
            string badBody = await bad.Content.ReadAsStringAsync();
            Assert.True(bad.StatusCode == HttpStatusCode.BadRequest, $"unexpected {bad.StatusCode}: {badBody}");
            Assert.Contains("\"field\":\"where\"", badBody);

            var get = await client.GetAsync("/search?q=alpha");
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
