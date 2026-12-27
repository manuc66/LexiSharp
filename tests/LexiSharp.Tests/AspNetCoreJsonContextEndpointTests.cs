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

public class AspNetCoreJsonContextEndpointTests
{
    private static LexiSharpIndex<SearchDocument> CreateIndex()
    {
        var index = new LexiSharpIndex<SearchDocument>();
        index.AddRange(
        [
            new SearchDocument("d1", "distributed systems consensus replication", new Dictionary<string, string>
            {
                ["kind"] = "article",
            }),
            new SearchDocument("d2", "web application security performance", new Dictionary<string, string>
            {
                ["kind"] = "article",
            }),
            new SearchDocument("d3", "distributed storage fault tolerance", new Dictionary<string, string>
            {
                ["kind"] = "note",
            }),
        ]);
        return index;
    }

    [Fact]
    public void Handle_StructuredContext_AppliesWhereFilterAndSyntax()
    {
        var index = CreateIndex();
        var request = new LexiSharpJsonContextRequest
        {
            Query = "distributed",
            Budget = 500,
            Where = new LexiSharpJsonComparisonFilter { Field = "kind", Operator = "=", Value = "article" },
        };

        var ok = Assert.IsType<Ok<LexiSharpContextResponse>>(
            LexiSharpJsonContextEndpoint.Handle(index, request));

        Assert.Equal("distributed", ok.Value!.Query);
        Assert.Equal(500, ok.Value.Budget);
        Assert.Equal("d1", Assert.Single(ok.Value.Sources).DocumentId);
        Assert.Contains("distributed systems consensus", ok.Value.Context);

        var filtered = Assert.IsType<Ok<LexiSharpContextResponse>>(
            LexiSharpJsonContextEndpoint.Handle(index, new LexiSharpJsonContextRequest
            {
                Query = "distributed",
                Filter = "kind = \"note\"",
            }));
        Assert.Equal("d3", Assert.Single(filtered.Value!.Sources).DocumentId);
    }

    [Fact]
    public void Handle_ValidatesStructuredContextFields()
    {
        var index = CreateIndex();

        AssertError(new LexiSharpJsonContextRequest(), "query");
        AssertError(new LexiSharpJsonContextRequest { Query = "distributed", Budget = 0 }, "budget");
        AssertError(new LexiSharpJsonContextRequest { Query = "distributed", Budget = LexiSharpContextEndpoint.MaxBudget + 1 }, "budget");
        AssertError(new LexiSharpJsonContextRequest { Query = "distributed", TopK = 0 }, "topK");
        AssertError(new LexiSharpJsonContextRequest { Query = "distributed", TopK = LexiSharpContextEndpoint.MaxTopK + 1 }, "topK");
        AssertError(new LexiSharpJsonContextRequest { Query = "distributed", Filter = "kind =" }, "filter");
        AssertError(new LexiSharpJsonContextRequest
        {
            Query = "distributed",
            Where = new LexiSharpJsonAndFilter(),
        }, "where");
        Assert.Throws<ArgumentNullException>(() => LexiSharpJsonContextEndpoint.Handle<SearchDocument>(null!, new LexiSharpJsonContextRequest()));
        Assert.Throws<ArgumentNullException>(() => LexiSharpJsonContextEndpoint.Handle(index, null!));
    }

    private static void AssertError(LexiSharpJsonContextRequest request, string expectedField)
    {
        var bad = Assert.IsType<BadRequest<LexiSharpContextError>>(
            LexiSharpJsonContextEndpoint.Handle(CreateIndex(), request));

        Assert.Equal(expectedField, bad.Value!.Field);
        Assert.NotEmpty(bad.Value.Message);
    }

    [Fact]
    public async Task MappedPostContextEndpoint_BindsStructuredBodyAndRejectsInvalidWhere()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(CreateIndex());
        var app = builder.Build();
        app.MapLexiSharpContext<SearchDocument>();
        app.MapLexiSharpJsonContext<SearchDocument>();
        await app.StartAsync();

        try
        {
            var client = app.GetTestClient();
            var response = await client.PostAsync(
                "/context",
                new StringContent("""
                    {
                      "query": "distributed",
                      "budget": 400,
                      "where": { "kind": "comparison", "field": "kind", "op": "=", "value": "note" }
                    }
                    """, Encoding.UTF8, "application/json"));
            string body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"unexpected {response.StatusCode}: {body}");
            using var json = JsonDocument.Parse(body);
            Assert.Equal("d3", Assert.Single(json.RootElement.GetProperty("sources").EnumerateArray()).GetProperty("documentId").GetString());

            var bad = await client.PostAsync(
                "/context",
                new StringContent("""{"query":"distributed","where":{"kind":"comparison","field":"kind","op":"~","value":"x"}}""", Encoding.UTF8, "application/json"));
            string badBody = await bad.Content.ReadAsStringAsync();
            Assert.True(bad.StatusCode == HttpStatusCode.BadRequest, $"unexpected {bad.StatusCode}: {badBody}");
            Assert.Contains("\"field\":\"where\"", badBody);

            var get = await client.GetAsync("/context?q=distributed");
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
