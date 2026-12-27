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

public class AspNetCoreContextEndpointTests
{
    private static LexiSharpIndex<SearchDocument> CreateIndex()
    {
        var index = new LexiSharpIndex<SearchDocument>();
        index.AddRange(new[]
        {
            new SearchDocument("d1", "distributed systems consensus replication"),
            new SearchDocument("d2", "web application security performance"),
            new SearchDocument("d3", "distributed storage fault tolerance"),
        });
        return index;
    }

    [Fact]
    public void Handle_ReturnsCitedContextPackedUnderTheBudget()
    {
        var ok = Assert.IsType<Ok<LexiSharpContextResponse>>(
            LexiSharpContextEndpoint.Handle(
                CreateIndex(),
                new LexiSharpContextParameters { Query = "distributed", Budget = 100 }));

        var response = ok.Value!;
        Assert.Equal("distributed", response.Query);
        Assert.Equal(100, response.Budget);
        Assert.Equal(76, response.UsedCharacters);
        Assert.StartsWith("[1] d1 (score ", response.Context, StringComparison.Ordinal);
        Assert.Contains("[2] d3 (score ", response.Context, StringComparison.Ordinal);
        Assert.Contains("distributed systems consensus replication", response.Context, StringComparison.Ordinal);

        Assert.Equal(2, response.Sources.Count);
        var first = response.Sources[0];
        Assert.Equal(1, first.Cite);
        Assert.Equal("d1", first.DocumentId);
        Assert.Equal("d1", first.SourceDocumentId);
        Assert.True(first.Score > 0);
        Assert.Null(first.Start);
        Assert.Null(first.Length);
        Assert.Equal(2, response.Sources[1].Cite);
        Assert.Equal("d3", response.Sources[1].DocumentId);
    }

    [Fact]
    public void Handle_SkipsPassagesThatDoNotFitTheRemainingBudget()
    {
        var ok = Assert.IsType<Ok<LexiSharpContextResponse>>(
            LexiSharpContextEndpoint.Handle(
                CreateIndex(),
                new LexiSharpContextParameters { Query = "distributed", Budget = 50 }));

        var response = ok.Value!;
        Assert.Equal(41, response.UsedCharacters);
        var source = Assert.Single(response.Sources);
        Assert.Equal("d1", source.DocumentId);
        Assert.DoesNotContain("d3", response.Context, StringComparison.Ordinal);
    }

    [Fact]
    public void Handle_CarriesChunkProvenanceIntoCitations()
    {
        var index = new LexiSharpIndex<SearchDocument>();
        index.Add(new SearchDocument(
            "notes/a.md#0",
            "alpha beta",
            new Dictionary<string, string>
            {
                [TextChunk.SourceField] = "notes/a.md",
                [TextChunk.ChunkIndexField] = "0",
                [TextChunk.ChunkStartField] = "10",
                [TextChunk.ChunkLengthField] = "10",
            }));

        var ok = Assert.IsType<Ok<LexiSharpContextResponse>>(
            LexiSharpContextEndpoint.Handle(
                index,
                new LexiSharpContextParameters { Query = "alpha", Budget = 100 }));

        var response = ok.Value!;
        Assert.StartsWith(
            "[1] notes/a.md#0 (source: notes/a.md, chars 10..20, score ",
            response.Context,
            StringComparison.Ordinal);

        var source = Assert.Single(response.Sources);
        Assert.Equal(1, source.Cite);
        Assert.Equal("notes/a.md#0", source.DocumentId);
        Assert.Equal("notes/a.md", source.SourceDocumentId);
        Assert.Equal(10, source.Start);
        Assert.Equal(10, source.Length);
    }

    [Fact]
    public void Handle_RejectsBlankQueryAndOutOfRangeBudgetOrTopK()
    {
        var blank = Assert.IsType<BadRequest<LexiSharpContextError>>(
            LexiSharpContextEndpoint.Handle(CreateIndex(), new LexiSharpContextParameters()));
        Assert.Equal("q", blank.Value!.Field);
        Assert.NotEmpty(blank.Value.Message);

        var zeroBudget = Assert.IsType<BadRequest<LexiSharpContextError>>(
            LexiSharpContextEndpoint.Handle(
                CreateIndex(),
                new LexiSharpContextParameters { Query = "distributed", Budget = 0 }));
        Assert.Equal("budget", zeroBudget.Value!.Field);

        var hugeBudget = Assert.IsType<BadRequest<LexiSharpContextError>>(
            LexiSharpContextEndpoint.Handle(
                CreateIndex(),
                new LexiSharpContextParameters { Query = "distributed", Budget = LexiSharpContextEndpoint.MaxBudget + 1 }));
        Assert.Equal("budget", hugeBudget.Value!.Field);
        Assert.Contains(LexiSharpContextEndpoint.MaxBudget.ToString(), hugeBudget.Value.Message);

        var zeroTopK = Assert.IsType<BadRequest<LexiSharpContextError>>(
            LexiSharpContextEndpoint.Handle(
                CreateIndex(),
                new LexiSharpContextParameters { Query = "distributed", TopK = 0 }));
        Assert.Equal("topK", zeroTopK.Value!.Field);

        var hugeTopK = Assert.IsType<BadRequest<LexiSharpContextError>>(
            LexiSharpContextEndpoint.Handle(
                CreateIndex(),
                new LexiSharpContextParameters { Query = "distributed", TopK = LexiSharpContextEndpoint.MaxTopK + 1 }));
        Assert.Equal("topK", hugeTopK.Value!.Field);
        Assert.Contains(LexiSharpContextEndpoint.MaxTopK.ToString(), hugeTopK.Value.Message);
    }

    [Fact]
    public void Handle_HonorsTopKAsTheCandidateCount()
    {
        var ok = Assert.IsType<Ok<LexiSharpContextResponse>>(
            LexiSharpContextEndpoint.Handle(
                CreateIndex(),
                new LexiSharpContextParameters { Query = "distributed", Budget = 100, TopK = 1 }));

        var source = Assert.Single(ok.Value!.Sources);
        Assert.Equal("d1", source.DocumentId);
    }

    [Fact]
    public void Handle_ReturnsEmptyContextWhenNothingMatchesOrNothingFits()
    {
        var noMatch = Assert.IsType<Ok<LexiSharpContextResponse>>(
            LexiSharpContextEndpoint.Handle(
                CreateIndex(),
                new LexiSharpContextParameters { Query = "unmatchedword", Budget = 100 }));
        Assert.Equal(string.Empty, noMatch.Value!.Context);
        Assert.Equal(0, noMatch.Value.UsedCharacters);
        Assert.Empty(noMatch.Value.Sources);
        Assert.Equal(100, noMatch.Value.Budget);

        var tooTight = Assert.IsType<Ok<LexiSharpContextResponse>>(
            LexiSharpContextEndpoint.Handle(
                CreateIndex(),
                new LexiSharpContextParameters { Query = "distributed", Budget = 1 }));
        Assert.Equal(string.Empty, tooTight.Value!.Context);
        Assert.Equal(0, tooTight.Value.UsedCharacters);
        Assert.Empty(tooTight.Value.Sources);
    }

    [Fact]
    public void Handle_RefusesAQueryTheEngineWillNotRun_AsABadRequest()
    {
        string atoms = string.Join(' ', Enumerable.Range(0, LexiSharp.Ranking.RankedTextSearchEngine.MaxExpansionAtoms + 1)
            .Select(i => $"atom{i}~"));

        var badRequest = Assert.IsType<BadRequest<LexiSharpContextError>>(
            LexiSharpContextEndpoint.Handle(
                CreateIndex(),
                new LexiSharpContextParameters { Query = atoms }));

        Assert.Equal("q", badRequest.Value!.Field);
    }

    [Fact]
    public void Handle_StopsWhenTheRequestIsAborted()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => LexiSharpContextEndpoint.Handle(
                CreateIndex(),
                new LexiSharpContextParameters { Query = "distributed" },
                cancellation.Token));
    }

    [Fact]
    public async Task Endpoint_BindsRouteParametersAndSerializesTheContext()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();

        var index = new LexiSharpIndex<SearchDocument>();
        index.AddRange(new[]
        {
            new SearchDocument("d1", "distributed systems consensus replication"),
            new SearchDocument("d2", "web application security performance"),
            new SearchDocument("d3", "distributed storage fault tolerance"),
        });
        builder.Services.AddSingleton(index);

        var app = builder.Build();
        app.MapLexiSharpContext<SearchDocument>();

        await app.StartAsync();

        try
        {
            var client = app.GetTestClient();

            var response = await client.GetAsync("/context?q=distributed&budget=50&topK=3");
            string body = await response.Content.ReadAsStringAsync();

            Assert.True(
                response.StatusCode == System.Net.HttpStatusCode.OK,
                $"unexpected status {response.StatusCode}: {body}");

            using var document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            Assert.Equal("distributed", root.GetProperty("query").GetString());
            Assert.Equal(50, root.GetProperty("budget").GetInt32());
            Assert.Equal(41, root.GetProperty("usedCharacters").GetInt32());
            Assert.StartsWith("[1] d1 (score ", root.GetProperty("context").GetString(), StringComparison.Ordinal);

            JsonElement sources = root.GetProperty("sources");
            Assert.Equal(1, sources.GetArrayLength());
            Assert.Equal(1, sources[0].GetProperty("cite").GetInt32());
            Assert.Equal("d1", sources[0].GetProperty("documentId").GetString());
            Assert.Equal("d1", sources[0].GetProperty("sourceDocumentId").GetString());
            Assert.False(sources[0].TryGetProperty("start", out _));

            var bad = await client.GetAsync("/context?q=distributed&budget=0");
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
            string badBody = await bad.Content.ReadAsStringAsync();
            Assert.Contains("\"field\":\"budget\"", badBody);

            var missingQuery = await client.GetAsync("/context?budget=100");
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, missingQuery.StatusCode);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
