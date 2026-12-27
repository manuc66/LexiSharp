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

public class AspNetCoreJsonFacetValuesEndpointTests
{
    private static LexiSharpIndex<SearchDocument> CreateIndex()
    {
        var index = new LexiSharpIndex<SearchDocument>();
        index.AddRange(
        [
            new SearchDocument("1", "alpha", new Dictionary<string, string> { ["kind"] = "article" }),
            new SearchDocument("2", "alpha", new Dictionary<string, string> { ["kind"] = "article" }),
            new SearchDocument("3", "alpha", new Dictionary<string, string> { ["kind"] = "note" }),
        ]);
        return index;
    }

    [Fact]
    public void Handle_ReturnsFilteredFacetValuesWithCountsAndTotals()
    {
        var index = CreateIndex();
        var request = new LexiSharpJsonFacetValuesRequest
        {
            Query = "alpha",
            Field = "kind",
            Text = "art",
            Limit = 1,
            Sort = "count",
            Where = new LexiSharpJsonComparisonFilter { Field = "kind", Operator = "=", Value = "article" },
        };

        var ok = Assert.IsType<Ok<LexiSharpJsonFacetValuesResponse>>(
            LexiSharpJsonFacetValuesEndpoint.Handle(index, request));

        var response = ok.Value!;
        Assert.Equal("alpha", response.Query);
        Assert.Equal("kind", response.Field);
        Assert.Equal("art", response.Text);
        Assert.Equal("count", response.Sort);
        Assert.Equal(1, response.Limit);
        Assert.Equal(2, Assert.Single(response.Values).Count);
        Assert.Equal(1, response.TotalMatched);
        Assert.Equal(1, response.TotalValues);
        Assert.False(response.HasMore);
    }

    [Fact]
    public void Handle_ValidatesFacetValueRequests()
    {
        var index = CreateIndex();

        AssertError(new LexiSharpJsonFacetValuesRequest(), "query");
        AssertError(new LexiSharpJsonFacetValuesRequest { Query = "alpha" }, "field");
        AssertError(new LexiSharpJsonFacetValuesRequest { Query = "alpha", Field = "kind", Limit = 0 }, "limit");
        AssertError(new LexiSharpJsonFacetValuesRequest { Query = "alpha", Field = "kind", Limit = LexiSharpJsonFacetValuesEndpoint.MaxLimit + 1 }, "limit");
        AssertError(new LexiSharpJsonFacetValuesRequest { Query = "alpha", Field = "kind", Sort = "nope" }, "sort");
        AssertError(new LexiSharpJsonFacetValuesRequest { Query = "alpha", Field = "kind", Filter = "kind =" }, "filter");
        AssertError(new LexiSharpJsonFacetValuesRequest
        {
            Query = "alpha",
            Field = "kind",
            Where = new LexiSharpJsonAndFilter(),
        }, "where");
        Assert.Throws<ArgumentNullException>(() => LexiSharpJsonFacetValuesEndpoint.Handle<SearchDocument>(null!, new LexiSharpJsonFacetValuesRequest()));
        Assert.Throws<ArgumentNullException>(() => LexiSharpJsonFacetValuesEndpoint.Handle(index, null!));
    }

    private static void AssertError(LexiSharpJsonFacetValuesRequest request, string expectedField)
    {
        var bad = Assert.IsType<BadRequest<LexiSharpSearchError>>(
            LexiSharpJsonFacetValuesEndpoint.Handle(CreateIndex(), request));

        Assert.Equal(expectedField, bad.Value!.Field);
        Assert.NotEmpty(bad.Value.Message);
    }

    [Fact]
    public async Task MappedPostEndpoint_BindsRequestBodyAndReturnsValues()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(CreateIndex());
        var app = builder.Build();
        app.MapLexiSharpJsonFacetValues<SearchDocument>();
        await app.StartAsync();

        try
        {
            var client = app.GetTestClient();
            var response = await client.PostAsync(
                "/search/facet-values",
                new StringContent("""
                    {
                      "query": "alpha",
                      "field": "kind",
                      "text": "a",
                      "limit": 10,
                      "sort": "alpha"
                    }
                    """, Encoding.UTF8, "application/json"));
            string body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"unexpected {response.StatusCode}: {body}");
            using var json = JsonDocument.Parse(body);
            JsonElement root = json.RootElement;
            Assert.Equal("kind", root.GetProperty("field").GetString());
            Assert.Equal("article", root.GetProperty("values")[0].GetProperty("value").GetString());
            Assert.Equal(2, root.GetProperty("totalValues").GetInt32());
            Assert.False(root.GetProperty("hasMore").GetBoolean());

            var bad = await client.PostAsync(
                "/search/facet-values",
                new StringContent("""{"query":"alpha","field":"kind","sort":"nope"}""", Encoding.UTF8, "application/json"));
            string badBody = await bad.Content.ReadAsStringAsync();
            Assert.True(bad.StatusCode == HttpStatusCode.BadRequest, $"unexpected {bad.StatusCode}: {badBody}");
            Assert.Contains("\"field\":\"sort\"", badBody);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
