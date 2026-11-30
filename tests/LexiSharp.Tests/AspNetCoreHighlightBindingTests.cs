using System.Net;
using System.Text.Json;
using LexiSharp;
using LexiSharp.AspNetCore;
using LexiSharp.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LexiSharp.Tests;

public sealed class AspNetCoreHighlightBindingTests
{
    [Fact]
    public async Task SearchRoute_BindsHighlightSnippetCountAndPadding()
    {
        string text = string.Join(' ', Enumerable.Repeat("before", 20))
            + " alpha "
            + string.Join(' ', Enumerable.Repeat("after", 20));
        var index = new LexiSharpIndex<SearchDocument>();
        index.Add(new SearchDocument("d", text));

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(index);

        await using WebApplication app = builder.Build();
        app.MapLexiSharpSearch<SearchDocument>();
        await app.StartAsync();
        HttpClient client = app.GetTestClient();

        using HttpResponseMessage disabledResponse = await client.GetAsync(
            "/search?q=alpha&highlight=true&highlightMaxSnippets=0&highlightPadding=0");
        Assert.Equal(HttpStatusCode.OK, disabledResponse.StatusCode);
        using JsonDocument disabled = JsonDocument.Parse(await disabledResponse.Content.ReadAsStringAsync());
        JsonElement disabledHit = disabled.RootElement.GetProperty("hits")[0];
        Assert.Equal(0, disabledHit.GetProperty("snippets").GetArrayLength());
        Assert.Contains("<em>alpha</em>", disabledHit.GetProperty("highlightedText").GetString());
        Assert.True(disabledHit.GetProperty("ranges").GetArrayLength() > 0);

        using HttpResponseMessage compactResponse = await client.GetAsync(
            "/search?q=alpha&highlight=true&highlightMaxSnippets=1&highlightPadding=0");
        using HttpResponseMessage paddedResponse = await client.GetAsync(
            "/search?q=alpha&highlight=true&highlightMaxSnippets=1&highlightPadding=40");
        Assert.Equal(HttpStatusCode.OK, compactResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, paddedResponse.StatusCode);

        using JsonDocument compact = JsonDocument.Parse(await compactResponse.Content.ReadAsStringAsync());
        using JsonDocument padded = JsonDocument.Parse(await paddedResponse.Content.ReadAsStringAsync());
        string compactText = compact.RootElement.GetProperty("hits")[0].GetProperty("snippets")[0]
            .GetProperty("text").GetString()!;
        string paddedText = padded.RootElement.GetProperty("hits")[0].GetProperty("snippets")[0]
            .GetProperty("text").GetString()!;

        Assert.Equal("<em>alpha</em>", compactText);
        Assert.True(paddedText.Length > compactText.Length);
        Assert.Contains("<em>alpha</em>", paddedText);
    }
}
