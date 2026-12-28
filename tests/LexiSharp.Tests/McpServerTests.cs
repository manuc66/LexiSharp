using System.Text;
using System.Text.Json;
using LexiSharp.Cli;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using LexiSharp.StaticEmbeddings;
using Xunit;
using CliProgram = LexiSharp.Cli.Program;

namespace LexiSharp.Tests;

public sealed class McpServerTests
{
    private static string TinyFixtureDirectory =>
        Path.Combine(AppContext.BaseDirectory, "TestData", "static-embeddings", "tiny");

    private static SearchDocument[] Documents() =>
    [
        new SearchDocument(
            "a.md",
            "refresh token",
            new Dictionary<string, string>
            {
                ["title"] = "OAuth token renewal",
                ["category"] = "auth",
                ["tags"] = "oauth",
            },
            TextFields: new Dictionary<string, string> { ["title"] = "OAuth token renewal" }),
        new SearchDocument(
            "b.md",
            "refresh credentials encrypted",
            new Dictionary<string, string> { ["category"] = "auth", ["tags"] = "security" }),
        new SearchDocument(
            "c.md",
            "hello world bread",
            new Dictionary<string, string> { ["category"] = "cooking", ["tags"] = "recipe" }),
    ];

    private static McpServer CreateLexicalServer(int defaultTopK = 10) =>
        new(Documents(), Tokenizer.Default, "default", null, defaultTopK);

    private static McpServer CreateHybridServer(int defaultTopK = 10) =>
        new(Documents(), Tokenizer.Default, "default", new StaticEmbeddingModel(TinyFixtureDirectory), defaultTopK);

    [Fact]
    public void InitializeNegotiatesTheProtocolVersionAndAdvertisesTools()
    {
        McpServer server = CreateLexicalServer();
        JsonElement response = Send(server, """{"jsonrpc":"2.0","id":"abc","method":"initialize","params":{"protocolVersion":"2024-11-05"}}""");

        Assert.Equal("2.0", response.GetProperty("jsonrpc").GetString());
        Assert.Equal("abc", response.GetProperty("id").GetString());
        JsonElement result = response.GetProperty("result");
        Assert.Equal("2024-11-05", result.GetProperty("protocolVersion").GetString());
        Assert.False(result.GetProperty("capabilities").GetProperty("tools").GetProperty("listChanged").GetBoolean());
        Assert.Equal("lexisharp", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("serverInfo").GetProperty("version").GetString()));
        Assert.Contains("search", result.GetProperty("instructions").GetString(), StringComparison.Ordinal);

        JsonElement fallback = Request(server, "initialize", new Dictionary<string, object?> { ["protocolVersion"] = "1999-01-01" }, 2);
        Assert.Equal("2025-06-18", fallback.GetProperty("result").GetProperty("protocolVersion").GetString());
    }

    [Fact]
    public void NotificationsProduceNoResponseAndPingIsEmpty()
    {
        McpServer server = CreateLexicalServer();

        Assert.Null(server.HandleMessage("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
        Assert.Null(server.HandleMessage("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}"""));

        JsonElement pong = Request(server, "ping", id: 7);
        Assert.Equal(7, pong.GetProperty("id").GetInt32());
        Assert.Equal(JsonValueKind.Object, pong.GetProperty("result").ValueKind);
        Assert.Empty(pong.GetProperty("result").EnumerateObject());
    }

    [Fact]
    public void ProtocolErrorsUseStandardJsonRpcCodes()
    {
        McpServer server = CreateLexicalServer();

        JsonElement parseError = Send(server, "{not json");
        Assert.Equal(-32700, parseError.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(JsonValueKind.Null, parseError.GetProperty("id").ValueKind);

        JsonElement invalidRequest = Send(server, "[]");
        Assert.Equal(-32600, invalidRequest.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement wrongVersion = Send(server, """{"jsonrpc":"1.0","id":1,"method":"ping"}""");
        Assert.Equal(-32600, wrongVersion.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement missingMethod = Send(server, """{"jsonrpc":"2.0","id":1}""");
        Assert.Equal(-32600, missingMethod.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement badId = Send(server, """{"jsonrpc":"2.0","id":{},"method":"ping"}""");
        Assert.Equal(-32600, badId.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement unknownMethod = Request(server, "resources/list");
        Assert.Equal(-32601, unknownMethod.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(1, unknownMethod.GetProperty("id").GetInt32());

        JsonElement badParams = Send(server, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":[]}""");
        Assert.Equal(-32602, badParams.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement missingToolName = Send(server, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{}}""");
        Assert.Equal(-32602, missingToolName.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement missingCallParams = Send(server, """{"jsonrpc":"2.0","id":1,"method":"tools/call"}""");
        Assert.Equal(-32602, missingCallParams.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement badArguments = ToolCall(server, "search", "not-an-object");
        Assert.Equal(-32602, badArguments.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement unknownTool = ToolCall(server, "nope", new Dictionary<string, object?>());
        Assert.Equal(-32602, unknownTool.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void ToolsListReflectsWhetherAModelIsLoaded()
    {
        JsonElement lexical = Request(CreateLexicalServer(), "tools/list");
        string[] lexNames = lexical.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()!).ToArray();
        Assert.Equal(["search", "context", "fetch", "explain", "facets", "facet_values", "stats"], lexNames);

        JsonElement hybrid = Request(CreateHybridServer(), "tools/list");
        string[] hybridNames = hybrid.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()!).ToArray();
        Assert.Equal(["search", "context", "fetch", "similar", "explain", "facets", "facet_values", "stats"], hybridNames);

        JsonElement search = hybrid.GetProperty("result").GetProperty("tools").EnumerateArray()
            .First(tool => tool.GetProperty("name").GetString() == "search");
        Assert.Equal("object", search.GetProperty("inputSchema").GetProperty("type").GetString());
        Assert.True(search.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("mode", out JsonElement mode));
        Assert.Contains("hybrid", mode.GetProperty("enum").EnumerateArray().Select(value => value.GetString()));

        JsonElement context = hybrid.GetProperty("result").GetProperty("tools").EnumerateArray()
            .First(tool => tool.GetProperty("name").GetString() == "context");
        JsonElement contextProperties = context.GetProperty("inputSchema").GetProperty("properties");
        Assert.True(contextProperties.TryGetProperty("query", out _));
        Assert.True(contextProperties.TryGetProperty("budget", out _));
        Assert.True(contextProperties.TryGetProperty("top_k", out _));
        Assert.True(contextProperties.TryGetProperty("mode", out _));
    }

    [Fact]
    public void LexicalSearchReturnsStructuredResultsWithSnippets()
    {
        McpServer server = CreateLexicalServer();
        JsonElement result = ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "refresh token",
            ["top_k"] = 2,
            ["max_chars"] = 20,
        }).GetProperty("result");

        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.Contains("lexical search", result.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        JsonElement payload = result.GetProperty("structuredContent");
        Assert.Equal("refresh token", payload.GetProperty("query").GetString());
        Assert.Equal("lexical", payload.GetProperty("mode").GetString());
        Assert.Equal(2, payload.GetProperty("top_k").GetInt32());
        Assert.Equal(2, payload.GetProperty("count").GetInt32());

        JsonElement first = payload.GetProperty("results")[0];
        Assert.Equal("a.md", first.GetProperty("id").GetString());
        Assert.True(first.GetProperty("score").GetDouble() > 0);
        Assert.True(first.GetProperty("snippet").GetString()!.Length <= 20);
        Assert.Equal("OAuth token renewal", first.GetProperty("fields").GetProperty("title").GetString());
        Assert.False(first.TryGetProperty("contributions", out _));
    }

    [Fact]
    public void SearchValidatesQueryTopKModeAndMaxChars()
    {
        McpServer lexical = CreateLexicalServer();

        Assert.Equal(-32602, ToolCall(lexical, "search", new Dictionary<string, object?>()).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "search", new Dictionary<string, object?> { ["query"] = "  " }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "search", new Dictionary<string, object?> { ["query"] = "x", ["top_k"] = 0 }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "search", new Dictionary<string, object?> { ["query"] = "x", ["top_k"] = 101 }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "search", new Dictionary<string, object?> { ["query"] = "x", ["max_chars"] = 0 }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "search", new Dictionary<string, object?> { ["query"] = "x", ["max_chars"] = "10" }).GetProperty("error").GetProperty("code").GetInt32());

        JsonElement modeWithoutModel = ToolCall(lexical, "search", new Dictionary<string, object?> { ["query"] = "refresh", ["mode"] = "lexical" });
        Assert.Equal(-32602, modeWithoutModel.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement shortSnippet = ToolCall(lexical, "search", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["max_chars"] = 5,
        }).GetProperty("result").GetProperty("structuredContent").GetProperty("results")[0];
        string snippet = shortSnippet.GetProperty("snippet").GetString()!;
        Assert.Equal(5, snippet.Length);
        Assert.EndsWith("…", snippet, StringComparison.Ordinal);

        JsonElement defaultTopK = ToolCall(CreateLexicalServer(defaultTopK: 1), "search", new Dictionary<string, object?> { ["query"] = "hello" })
            .GetProperty("result").GetProperty("structuredContent");
        Assert.Equal(1, defaultTopK.GetProperty("top_k").GetInt32());
        Assert.Equal(1, defaultTopK.GetProperty("count").GetInt32());
    }

    [Fact]
    public void HybridSearchDefaultsToRrfAndReportsPerSourceContributions()
    {
        McpServer server = CreateHybridServer();

        JsonElement result = ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "refresh token",
            ["top_k"] = 3,
        }).GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        JsonElement payload = result.GetProperty("structuredContent");
        Assert.Equal("hybrid", payload.GetProperty("mode").GetString());
        JsonElement first = payload.GetProperty("results")[0];
        Assert.Equal("a.md", first.GetProperty("id").GetString());
        JsonElement contributions = first.GetProperty("contributions");
        Assert.True(contributions.GetProperty("lexical").GetDouble() > 0);
        Assert.True(contributions.GetProperty("semantic").GetDouble() > 0.9);

        JsonElement lexical = ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "refresh token",
            ["mode"] = "lexical",
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("lexical", lexical.GetProperty("mode").GetString());
        Assert.False(lexical.GetProperty("results")[0].TryGetProperty("contributions", out _));

        JsonElement semantic = ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "refresh token",
            ["mode"] = "semantic",
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("semantic", semantic.GetProperty("mode").GetString());
        Assert.Equal("a.md", semantic.GetProperty("results")[0].GetProperty("id").GetString());
        Assert.False(semantic.GetProperty("results")[0].TryGetProperty("contributions", out _));

        Assert.Equal(-32602, ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["mode"] = "fuzzy",
        }).GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void SnippetsAreCenteredAroundTheQueryMatch()
    {
        string text = new string('a', 400) + " needleword " + new string('b', 400);
        McpServer server = new([new SearchDocument("long.md", text)], Tokenizer.Default, "default");

        JsonElement result = ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "needleword",
            ["max_chars"] = 80,
        }).GetProperty("result").GetProperty("structuredContent").GetProperty("results")[0];

        string snippet = result.GetProperty("snippet").GetString()!;
        Assert.True(snippet.Length <= 80);
        Assert.Contains("needleword", snippet, StringComparison.Ordinal);
        Assert.StartsWith("…", snippet, StringComparison.Ordinal);
    }

    [Fact]
    public void DualLevelSearchRanksFilesAndContextCitesPassagesFromThoseFiles()
    {
        SearchDocument sourceFile = new(
            "src/Foo.cs",
            "class Foo { void Needle() -> returns a needle result }",
            new Dictionary<string, string> { ["path"] = "src/Foo.cs", ["is_test"] = "false", ["language"] = "csharp" });
        SearchDocument testFile = new(
            "tests/FooTests.cs",
            "needle needle needle needle needle",
            new Dictionary<string, string> { ["path"] = "tests/FooTests.cs", ["is_test"] = "true", ["language"] = "csharp" });
        SearchDocument sourceChunk = new(
            "src/Foo.cs#1",
            "class Foo { void Needle() -> returns a needle result }",
            new Dictionary<string, string>
            {
                [TextChunk.SourceField] = "src/Foo.cs",
                [TextChunk.ChunkIndexField] = "1",
                [TextChunk.ChunkStartField] = "12",
                [TextChunk.ChunkLengthField] = "50",
            });
        SearchDocument testChunk = new(
            "tests/FooTests.cs#0",
            "needle needle needle needle needle",
            new Dictionary<string, string>
            {
                [TextChunk.SourceField] = "tests/FooTests.cs",
                [TextChunk.ChunkIndexField] = "0",
                [TextChunk.ChunkStartField] = "0",
                [TextChunk.ChunkLengthField] = "35",
            });

        McpServer server = new(
            [sourceFile, testFile],
            Tokenizer.Default,
            "default",
            defaultTopK: 10,
            passages: [sourceChunk, testChunk]);

        JsonElement search = ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "needle",
            ["filter"] = "is_test = false",
        }).GetProperty("result").GetProperty("structuredContent");

        Assert.Equal("src/Foo.cs", search.GetProperty("results")[0].GetProperty("id").GetString());
        Assert.DoesNotContain("#", search.GetProperty("results")[0].GetProperty("id").GetString(), StringComparison.Ordinal);

        JsonElement context = ToolCall(server, "context", new Dictionary<string, object?>
        {
            ["query"] = "needle",
            ["budget"] = 500,
            ["filter"] = "is_test = false",
        }).GetProperty("result").GetProperty("structuredContent");

        Assert.True(context.GetProperty("count").GetInt32() > 0);
        JsonElement first = context.GetProperty("sources")[0];
        Assert.Equal("src/Foo.cs#1", first.GetProperty("id").GetString());
        Assert.Equal("src/Foo.cs", first.GetProperty("source").GetString());
        Assert.Equal(12, first.GetProperty("start").GetInt32());
        Assert.Equal(50, first.GetProperty("length").GetInt32());
        Assert.Contains("needle", context.GetProperty("context").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TestBoostDampsTestDocumentsInSearchAndContext()
    {
        SearchDocument source = new(
            "src/Math.cs",
            "refresh token implementation",
            new Dictionary<string, string> { ["is_test"] = "false" });
        SearchDocument test = new(
            "tests/MathTests.cs",
            "refresh token test refresh token refresh token",
            new Dictionary<string, string> { ["is_test"] = "true" });

        McpServer plain = new([source, test], Tokenizer.Default, "default");
        McpServer boosted = new([source, test], Tokenizer.Default, "default", testBoost: 0.25);

        JsonElement plainFirst = ToolCall(plain, "search", new Dictionary<string, object?>
        {
            ["query"] = "refresh token",
        }).GetProperty("result").GetProperty("structuredContent").GetProperty("results")[0];
        Assert.Equal("tests/MathTests.cs", plainFirst.GetProperty("id").GetString());

        JsonElement boostedFirst = ToolCall(boosted, "search", new Dictionary<string, object?>
        {
            ["query"] = "refresh token",
        }).GetProperty("result").GetProperty("structuredContent").GetProperty("results")[0];
        Assert.Equal("src/Math.cs", boostedFirst.GetProperty("id").GetString());

        JsonElement context = ToolCall(boosted, "context", new Dictionary<string, object?>
        {
            ["query"] = "refresh token",
            ["budget"] = 200,
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("src/Math.cs", context.GetProperty("sources")[0].GetProperty("id").GetString());
    }

    [Fact]
    public void ToolCallsAreLoggedAsJsonLinesWhenARequestLogIsSupplied()
    {
        using var log = new StringWriter();
        McpServer server = new(Documents(), Tokenizer.Default, "default", null, 10, log);

        ToolCall(server, "search", new Dictionary<string, object?> { ["query"] = "refresh", ["top_k"] = 2 });
        ToolCall(server, "context", new Dictionary<string, object?> { ["query"] = "refresh", ["budget"] = 100 });
        ToolCall(server, "nope", new Dictionary<string, object?>());

        string[] lines = log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);

        using JsonDocument searchLog = JsonDocument.Parse(lines[0]);
        JsonElement first = searchLog.RootElement;
        Assert.Equal("search", first.GetProperty("tool").GetString());
        Assert.Equal("refresh", first.GetProperty("arguments").GetProperty("query").GetString());
        Assert.Equal(2, first.GetProperty("result_count").GetInt32());
        Assert.False(first.GetProperty("is_error").GetBoolean());
        Assert.True(first.GetProperty("duration_ms").GetDouble() >= 0);
        Assert.False(first.TryGetProperty("error", out _));

        using JsonDocument contextLog = JsonDocument.Parse(lines[1]);
        Assert.Equal("context", contextLog.RootElement.GetProperty("tool").GetString());
        Assert.Equal(2, contextLog.RootElement.GetProperty("result_count").GetInt32());

        using JsonDocument errorLog = JsonDocument.Parse(lines[2]);
        Assert.Equal("nope", errorLog.RootElement.GetProperty("tool").GetString());
        Assert.True(errorLog.RootElement.GetProperty("is_error").GetBoolean());
        Assert.Contains("Unknown tool", errorLog.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ContextPacksRankedPassagesUnderABudgetWithCitations()
    {
        McpServer server = CreateLexicalServer();

        JsonElement result = ToolCall(server, "context", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["budget"] = 100,
            ["top_k"] = 3,
        }).GetProperty("result");

        Assert.False(result.GetProperty("isError").GetBoolean());
        JsonElement payload = result.GetProperty("structuredContent");
        Assert.Equal("refresh", payload.GetProperty("query").GetString());
        Assert.Equal("lexical", payload.GetProperty("mode").GetString());
        Assert.Equal(100, payload.GetProperty("budget").GetInt32());
        Assert.Equal(2, payload.GetProperty("count").GetInt32());
        Assert.Equal(42, payload.GetProperty("used_chars").GetInt32());
        Assert.Equal(3, payload.GetProperty("top_k").GetInt32());

        string context = payload.GetProperty("context").GetString()!;
        Assert.Equal(context, result.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.StartsWith("[1] b.md (score ", context, StringComparison.Ordinal);
        Assert.Contains("[2] a.md (score ", context, StringComparison.Ordinal);
        Assert.Contains("refresh token", context, StringComparison.Ordinal);
        Assert.Contains("refresh credentials encrypted", context, StringComparison.Ordinal);

        JsonElement sources = payload.GetProperty("sources");
        Assert.Equal(2, sources.GetArrayLength());
        JsonElement first = sources[0];
        Assert.Equal(1, first.GetProperty("cite").GetInt32());
        Assert.Equal("b.md", first.GetProperty("id").GetString());
        Assert.Equal("b.md", first.GetProperty("source").GetString());
        Assert.True(first.GetProperty("score").GetDouble() > 0);
        Assert.False(first.TryGetProperty("start", out _));
        Assert.False(first.TryGetProperty("length", out _));
        Assert.Equal("a.md", sources[1].GetProperty("id").GetString());
        Assert.Equal(2, sources[1].GetProperty("cite").GetInt32());

        JsonElement tight = ToolCall(server, "context", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["budget"] = 20,
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal(1, tight.GetProperty("count").GetInt32());
        Assert.Equal(13, tight.GetProperty("used_chars").GetInt32());
        Assert.Equal("a.md", tight.GetProperty("sources")[0].GetProperty("id").GetString());
    }

    [Fact]
    public void ContextRendersSourceProvenanceForChunkedDocuments()
    {
        SearchDocument chunk = new(
            "notes/a.md#0",
            "refresh token",
            new Dictionary<string, string>
            {
                [TextChunk.SourceField] = "notes/a.md",
                [TextChunk.ChunkIndexField] = "0",
                [TextChunk.ChunkStartField] = "10",
                [TextChunk.ChunkLengthField] = "13",
            });
        McpServer server = new([chunk], Tokenizer.Default, "default");

        JsonElement result = ToolCall(server, "context", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["budget"] = 100,
        }).GetProperty("result");

        Assert.False(result.GetProperty("isError").GetBoolean());
        JsonElement payload = result.GetProperty("structuredContent");
        string context = payload.GetProperty("context").GetString()!;
        Assert.StartsWith("[1] notes/a.md#0 (source: notes/a.md, chars 10..23, score ", context, StringComparison.Ordinal);

        JsonElement source = payload.GetProperty("sources")[0];
        Assert.Equal(1, source.GetProperty("cite").GetInt32());
        Assert.Equal("notes/a.md#0", source.GetProperty("id").GetString());
        Assert.Equal("notes/a.md", source.GetProperty("source").GetString());
        Assert.Equal(10, source.GetProperty("start").GetInt32());
        Assert.Equal(13, source.GetProperty("length").GetInt32());
    }

    [Fact]
    public void ContextValidatesQueryBudgetTopKAndMode()
    {
        McpServer lexical = CreateLexicalServer();

        Assert.Equal(-32602, ToolCall(lexical, "context", new Dictionary<string, object?>()).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "context", new Dictionary<string, object?> { ["query"] = "  " }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "context", new Dictionary<string, object?> { ["query"] = "x", ["budget"] = 0 }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "context", new Dictionary<string, object?> { ["query"] = "x", ["budget"] = 100_001 }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "context", new Dictionary<string, object?> { ["query"] = "x", ["budget"] = "10" }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "context", new Dictionary<string, object?> { ["query"] = "x", ["top_k"] = 0 }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "context", new Dictionary<string, object?> { ["query"] = "x", ["top_k"] = 101 }).GetProperty("error").GetProperty("code").GetInt32());

        JsonElement modeWithoutModel = ToolCall(lexical, "context", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["mode"] = "lexical",
        });
        Assert.Equal(-32602, modeWithoutModel.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement defaults = ToolCall(lexical, "context", new Dictionary<string, object?> { ["query"] = "refresh" })
            .GetProperty("result").GetProperty("structuredContent");
        Assert.Equal(1200, defaults.GetProperty("budget").GetInt32());

        McpServer hybrid = CreateHybridServer();
        Assert.Equal("hybrid", ToolCall(hybrid, "context", new Dictionary<string, object?> { ["query"] = "refresh" })
            .GetProperty("result").GetProperty("structuredContent").GetProperty("mode").GetString());
        Assert.Equal("lexical", ToolCall(hybrid, "context", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["mode"] = "lexical",
        }).GetProperty("result").GetProperty("structuredContent").GetProperty("mode").GetString());
        Assert.Equal("semantic", ToolCall(hybrid, "context", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["mode"] = "semantic",
        }).GetProperty("result").GetProperty("structuredContent").GetProperty("mode").GetString());
        Assert.Equal(-32602, ToolCall(hybrid, "context", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["mode"] = "fuzzy",
        }).GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void ContextReportsNoMatchesOrNothingFittingTheBudget()
    {
        McpServer server = CreateLexicalServer();

        JsonElement none = ToolCall(server, "context", new Dictionary<string, object?> { ["query"] = "unmatchedword" })
            .GetProperty("result");
        Assert.False(none.GetProperty("isError").GetBoolean());
        Assert.Contains("No matching passages", none.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        JsonElement nonePayload = none.GetProperty("structuredContent");
        Assert.Equal(0, nonePayload.GetProperty("count").GetInt32());
        Assert.Equal(string.Empty, nonePayload.GetProperty("context").GetString());
        Assert.Empty(nonePayload.GetProperty("sources").EnumerateArray());

        JsonElement tooTight = ToolCall(server, "context", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["budget"] = 1,
        }).GetProperty("result");
        Assert.False(tooTight.GetProperty("isError").GetBoolean());
        Assert.Contains("fit the budget", tooTight.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        JsonElement tightPayload = tooTight.GetProperty("structuredContent");
        Assert.Equal(0, tightPayload.GetProperty("count").GetInt32());
        Assert.Equal(string.Empty, tightPayload.GetProperty("context").GetString());
        Assert.Empty(tightPayload.GetProperty("sources").EnumerateArray());
    }

    [Fact]
    public void FetchReturnsTheDocumentTextAndMetadataWithOptionalTruncation()
    {
        McpServer server = CreateLexicalServer();

        JsonElement full = ToolCall(server, "fetch", new Dictionary<string, object?> { ["id"] = "a.md" }).GetProperty("result");
        Assert.False(full.GetProperty("isError").GetBoolean());
        Assert.Equal("refresh token", full.GetProperty("content")[0].GetProperty("text").GetString());
        JsonElement payload = full.GetProperty("structuredContent");
        Assert.Equal("a.md", payload.GetProperty("id").GetString());
        Assert.Equal("refresh token", payload.GetProperty("text").GetString());
        Assert.False(payload.GetProperty("truncated").GetBoolean());
        Assert.Equal("OAuth token renewal", payload.GetProperty("fields").GetProperty("title").GetString());
        Assert.Equal("OAuth token renewal", payload.GetProperty("text_fields").GetProperty("title").GetString());

        JsonElement truncated = ToolCall(server, "fetch", new Dictionary<string, object?>
        {
            ["id"] = "a.md",
            ["max_chars"] = 5,
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("refre", truncated.GetProperty("text").GetString());
        Assert.True(truncated.GetProperty("truncated").GetBoolean());

        JsonElement missing = ToolCall(server, "fetch", new Dictionary<string, object?> { ["id"] = "missing.md" }).GetProperty("result");
        Assert.True(missing.GetProperty("isError").GetBoolean());
        Assert.StartsWith("Error:", missing.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.False(missing.TryGetProperty("structuredContent", out _));

        Assert.Equal(-32602, ToolCall(server, "fetch", new Dictionary<string, object?>()).GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void FacetsCountMetadataValuesAndInferFieldsWhenOmitted()
    {
        McpServer server = CreateLexicalServer();

        JsonElement inferred = ToolCall(server, "facets", new Dictionary<string, object?> { ["query"] = "refresh" })
            .GetProperty("result");
        Assert.False(inferred.GetProperty("isError").GetBoolean());
        JsonElement payload = inferred.GetProperty("structuredContent");
        Assert.Equal("refresh", payload.GetProperty("query").GetString());
        string[] fields = payload.GetProperty("facets").EnumerateArray()
            .Select(bucket => bucket.GetProperty("field").GetString()!).ToArray();
        Assert.Contains("category", fields);
        Assert.Contains("tags", fields);
        Assert.Contains("title", fields);

        JsonElement category = payload.GetProperty("facets").EnumerateArray()
            .Single(bucket => bucket.GetProperty("field").GetString() == "category");
        JsonElement topValue = category.GetProperty("values")[0];
        Assert.Equal("auth", topValue.GetProperty("value").GetString());
        Assert.Equal(2, topValue.GetProperty("count").GetInt32());

        JsonElement explicitField = ToolCall(server, "facets", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["fields"] = new[] { "tags" },
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Single(explicitField.GetProperty("facets").EnumerateArray());
        Assert.Equal("tags", explicitField.GetProperty("facets")[0].GetProperty("field").GetString());

        JsonElement none = ToolCall(server, "facets", new Dictionary<string, object?> { ["query"] = "unmatchedword" })
            .GetProperty("result").GetProperty("structuredContent");
        Assert.Empty(none.GetProperty("facets").EnumerateArray());

        Assert.Equal(-32602, ToolCall(server, "facets", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["fields"] = "category",
        }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(server, "facets", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["fields"] = new[] { "" },
        }).GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void ExplainReportsTermBreakdownAndHybridContributions()
    {
        JsonElement lexical = ToolCall(CreateLexicalServer(), "explain", new Dictionary<string, object?>
        {
            ["id"] = "a.md",
            ["query"] = "refresh token",
        }).GetProperty("result");
        Assert.False(lexical.GetProperty("isError").GetBoolean());
        JsonElement lexicalPayload = lexical.GetProperty("structuredContent");
        Assert.Equal("a.md", lexicalPayload.GetProperty("id").GetString());
        Assert.Equal("refresh token", lexicalPayload.GetProperty("query").GetString());
        JsonElement explanation = lexicalPayload.GetProperty("lexical");
        Assert.Equal("BM25", explanation.GetProperty("algorithm").GetString());
        Assert.Equal("a.md", explanation.GetProperty("document_id").GetString());
        string[] terms = explanation.GetProperty("terms").EnumerateArray()
            .Select(term => term.GetProperty("term").GetString()!).ToArray();
        Assert.Contains("refresh", terms);
        Assert.Contains("token", terms);
        JsonElement tokenTerm = explanation.GetProperty("terms").EnumerateArray()
            .Single(term => term.GetProperty("term").GetString() == "token");
        Assert.True(tokenTerm.GetProperty("score").GetDouble() > 0);
        Assert.True(tokenTerm.GetProperty("term_frequency").GetDouble() > 0);
        Assert.True(tokenTerm.GetProperty("document_frequency").GetDouble() > 0);
        Assert.True(tokenTerm.GetProperty("inverse_document_frequency").GetDouble() > 0);
        Assert.True(explanation.GetProperty("parameters").TryGetProperty("k1", out _));
        Assert.False(lexicalPayload.TryGetProperty("contributions", out _));

        JsonElement hybrid = ToolCall(CreateHybridServer(), "explain", new Dictionary<string, object?>
        {
            ["id"] = "a.md",
            ["query"] = "refresh token",
        }).GetProperty("result").GetProperty("structuredContent");
        JsonElement contributions = hybrid.GetProperty("contributions");
        Assert.True(contributions.GetProperty("lexical").GetDouble() > 0);
        Assert.True(contributions.GetProperty("semantic").GetDouble() > 0.9);
        Assert.True(hybrid.GetProperty("lexical").GetProperty("total_score").GetDouble() > 0);

        JsonElement missing = ToolCall(CreateLexicalServer(), "explain", new Dictionary<string, object?>
        {
            ["id"] = "missing.md",
            ["query"] = "refresh",
        }).GetProperty("result");
        Assert.True(missing.GetProperty("isError").GetBoolean());

        Assert.Equal(-32602, ToolCall(CreateLexicalServer(), "explain", new Dictionary<string, object?> { ["id"] = "a.md" })
            .GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void SimilarRequiresAModelAndFindsDenseNeighbours()
    {
        McpServer lexical = CreateLexicalServer();
        JsonElement unavailable = ToolCall(lexical, "similar", new Dictionary<string, object?> { ["id"] = "a.md" });
        Assert.Equal(-32602, unavailable.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("--model", unavailable.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);

        McpServer server = CreateHybridServer();
        JsonElement byId = ToolCall(server, "similar", new Dictionary<string, object?>
        {
            ["id"] = "a.md",
            ["top_k"] = 3,
        }).GetProperty("result");
        Assert.False(byId.GetProperty("isError").GetBoolean());
        Assert.Contains("Similar documents", byId.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        JsonElement payload = byId.GetProperty("structuredContent");
        Assert.Equal("semantic", payload.GetProperty("mode").GetString());
        Assert.Equal("a.md", payload.GetProperty("source_id").GetString());
        Assert.Equal(3, payload.GetProperty("top_k").GetInt32());
        string[] ids = payload.GetProperty("results").EnumerateArray().Select(item => item.GetProperty("id").GetString()!).ToArray();
        Assert.DoesNotContain("a.md", ids);
        Assert.Equal("b.md", ids[0]);
        Assert.False(payload.TryGetProperty("text", out _));

        JsonElement byText = ToolCall(server, "similar", new Dictionary<string, object?> { ["text"] = "refreshing" })
            .GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("refreshing", byText.GetProperty("text").GetString());
        Assert.False(byText.TryGetProperty("source_id", out _));
        Assert.Equal("a.md", byText.GetProperty("results")[0].GetProperty("id").GetString());

        JsonElement both = ToolCall(server, "similar", new Dictionary<string, object?>
        {
            ["id"] = "a.md",
            ["text"] = "refresh",
        });
        Assert.Equal(-32602, both.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement neither = ToolCall(server, "similar", new Dictionary<string, object?>());
        Assert.Equal(-32602, neither.GetProperty("error").GetProperty("code").GetInt32());

        JsonElement unknownId = ToolCall(server, "similar", new Dictionary<string, object?> { ["id"] = "nope" }).GetProperty("result");
        Assert.True(unknownId.GetProperty("isError").GetBoolean());

        Assert.Equal(-32602, ToolCall(server, "similar", new Dictionary<string, object?>
        {
            ["text"] = "refresh",
            ["top_k"] = 0,
        }).GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void StatsReportsCorpusAndModelIdentity()
    {
        JsonElement lexical = ToolCall(CreateLexicalServer(), "stats", new Dictionary<string, object?>())
            .GetProperty("result").GetProperty("structuredContent");
        Assert.Equal(3, lexical.GetProperty("documents").GetInt32());
        Assert.Equal("default", lexical.GetProperty("analyzer").GetString());
        Assert.Equal(10, lexical.GetProperty("default_top_k").GetInt32());
        Assert.False(lexical.GetProperty("has_model").GetBoolean());
        Assert.False(lexical.TryGetProperty("model", out _));

        JsonElement hybrid = ToolCall(CreateHybridServer(), "stats", new Dictionary<string, object?>())
            .GetProperty("result").GetProperty("structuredContent");
        Assert.True(hybrid.GetProperty("has_model").GetBoolean());
        JsonElement model = hybrid.GetProperty("model");
        Assert.Equal("Model2Vec(4)", model.GetProperty("name").GetString());
        Assert.Equal(4, model.GetProperty("dimension").GetInt32());
        Assert.True(model.GetProperty("normalize").GetBoolean());
        Assert.Equal(32, model.GetProperty("max_length").GetInt32());
        Assert.Equal(17, model.GetProperty("vocabulary_size").GetInt32());
        Assert.Equal(17, model.GetProperty("embedded_token_count").GetInt32());
        Assert.Matches("^[0-9A-F]{64}$", model.GetProperty("embedding_signature").GetString());
    }

    [Fact]
    public void ContextHonorsFilterWhereAndStrictSyntax()
    {
        McpServer server = CreateFilterableServer();

        JsonElement filtered = ToolCall(server, "context", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["filter"] = "kind = \"article\"",
            ["budget"] = 1000,
        }).GetProperty("result").GetProperty("structuredContent");
        string[] filteredIds = filtered.GetProperty("sources").EnumerateArray()
            .Select(source => source.GetProperty("id").GetString()!).ToArray();
        Assert.Equal(["1", "2"], filteredIds.Order(StringComparer.Ordinal).ToArray());

        JsonElement where = ToolCall(server, "context", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["where"] = new Dictionary<string, object?>
            {
                ["kind"] = "comparison",
                ["field"] = "kind",
                ["op"] = "=",
                ["value"] = "note",
            },
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("3", Assert.Single(where.GetProperty("sources").EnumerateArray()).GetProperty("id").GetString());

        Assert.Equal(-32602, ToolCall(server, "context", new Dictionary<string, object?>
        {
            ["query"] = "\"unterminated",
            ["parse_query_syntax"] = true,
        }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(server, "context", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["filter"] = "kind =",
        }).GetProperty("error").GetProperty("code").GetInt32());
    }

    private static McpServer CreateFilterableServer()
    {
        SearchDocument[] docs =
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
        ];

        return new McpServer(docs, Tokenizer.Default, "default");
    }

    [Fact]
    public void SearchExposesFilterSortCursorDistinctFacetsAndStructuredWhere()
    {
        McpServer server = CreateFilterableServer();

        JsonElement first = ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["filter"] = "kind = \"article\"",
            ["sort"] = new object[] { new Dictionary<string, object?> { ["field"] = "rank", ["direction"] = "ascending" } },
            ["facets"] = new[] { "kind" },
            ["numeric_facets"] = new object[] { new Dictionary<string, object?> { ["kind"] = "histogram", ["field"] = "year", ["buckets"] = 2 } },
            ["top_k"] = 1,
        }).GetProperty("result");
        Assert.False(first.GetProperty("isError").GetBoolean());
        JsonElement firstPayload = first.GetProperty("structuredContent");
        Assert.Equal("2", firstPayload.GetProperty("results")[0].GetProperty("id").GetString());
        Assert.NotNull(firstPayload.GetProperty("next_cursor").GetString());
        Assert.Equal("article", firstPayload.GetProperty("facets")[0].GetProperty("values")[0].GetProperty("value").GetString());
        Assert.Equal(2022, firstPayload.GetProperty("numeric_facets")[0].GetProperty("min").GetDouble());
        Assert.Equal(2024, firstPayload.GetProperty("numeric_facets")[0].GetProperty("max").GetDouble());

        JsonElement second = ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["filter"] = "kind = \"article\"",
            ["sort"] = new object[] { new Dictionary<string, object?> { ["field"] = "rank", ["direction"] = "ascending" } },
            ["search_after"] = firstPayload.GetProperty("next_cursor").GetString(),
            ["top_k"] = 1,
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("1", second.GetProperty("results")[0].GetProperty("id").GetString());
        Assert.False(second.TryGetProperty("next_cursor", out _));

        JsonElement distinct = ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["distinct"] = "sku",
            ["sort"] = new object[] { new Dictionary<string, object?> { ["field"] = "rank", ["direction"] = "descending" } },
            ["top_k"] = 10,
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal(["3", "1"], distinct.GetProperty("results").EnumerateArray().Select(item => item.GetProperty("id").GetString()));

        JsonElement where = ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["where"] = new Dictionary<string, object?>
            {
                ["kind"] = "comparison",
                ["field"] = "kind",
                ["op"] = "=",
                ["value"] = "note",
            },
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("3", Assert.Single(where.GetProperty("results").EnumerateArray()).GetProperty("id").GetString());

        JsonElement syntax = ToolCall(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "\"alpha beta\"",
            ["parse_query_syntax"] = true,
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("1", Assert.Single(syntax.GetProperty("results").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public void SearchValidatesAdvancedArgumentsAndModeRestrictions()
    {
        McpServer lexical = CreateFilterableServer();

        Assert.Equal(-32602, ToolCall(lexical, "search", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["filter"] = "kind =",
        }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "search", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["where"] = new Dictionary<string, object?> { ["kind"] = "nope" },
        }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "search", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["sort"] = new object[] { new Dictionary<string, object?> { ["field"] = "rank", ["direction"] = "up" } },
        }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "search", new Dictionary<string, object?>
        {
            ["query"] = "\"unterminated",
            ["parse_query_syntax"] = true,
        }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(lexical, "search", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["offset"] = -1,
        }).GetProperty("error").GetProperty("code").GetInt32());

        McpServer hybrid = CreateHybridServer();
        Assert.Equal(-32602, ToolCall(hybrid, "search", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["sort"] = new object[] { new Dictionary<string, object?> { ["field"] = "rank" } },
        }).GetProperty("error").GetProperty("code").GetInt32());

        JsonElement filtered = ToolCall(hybrid, "search", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["filter"] = "category = \"auth\"",
        }).GetProperty("result");
        Assert.False(filtered.GetProperty("isError").GetBoolean());
    }

    [Fact]
    public void FacetsAndFacetValuesExposeFiltersNumericStatsAndValueSearch()
    {
        McpServer server = CreateFilterableServer();

        JsonElement facets = ToolCall(server, "facets", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["filter"] = "kind = \"article\"",
            ["fields"] = new[] { "kind" },
            ["numeric_facets"] = new object[]
            {
                new Dictionary<string, object?> { ["kind"] = "ranges", ["field"] = "rank", ["boundaries"] = new[] { 0, 2, 10 } },
            },
        }).GetProperty("result").GetProperty("structuredContent");
        JsonElement kind = facets.GetProperty("facets")[0];
        Assert.Equal("article", kind.GetProperty("values")[0].GetProperty("value").GetString());
        Assert.Equal(1, kind.GetProperty("distinct_count").GetInt32());
        JsonElement numeric = facets.GetProperty("numeric_facets")[0];
        Assert.Equal(1, numeric.GetProperty("min").GetDouble());
        Assert.Equal(2, numeric.GetProperty("max").GetDouble());
        Assert.Equal(2, numeric.GetProperty("ranges").GetArrayLength());

        JsonElement values = ToolCall(server, "facet_values", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["field"] = "kind",
            ["text"] = "art",
            ["limit"] = 1,
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("article", Assert.Single(values.GetProperty("values").EnumerateArray()).GetProperty("value").GetString());
        Assert.Equal(1, values.GetProperty("total_matched").GetInt32());
        Assert.Equal(2, values.GetProperty("total_values").GetInt32());
        Assert.False(values.GetProperty("has_more").GetBoolean());

        JsonElement byCount = ToolCall(server, "facet_values", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["field"] = "kind",
            ["sort"] = "count",
        }).GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("article", byCount.GetProperty("values")[0].GetProperty("value").GetString());
        Assert.Equal(2, byCount.GetProperty("values")[0].GetProperty("count").GetInt32());

        Assert.Equal(-32602, ToolCall(server, "facet_values", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
            ["field"] = "kind",
            ["sort"] = "nope",
        }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, ToolCall(server, "facet_values", new Dictionary<string, object?>
        {
            ["query"] = "alpha",
        }).GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void RunServesNewlineDelimitedRequestsAndKeepsStdoutProtocolOnly()
    {
        McpServer server = CreateHybridServer();
        string input = string.Join('\n',
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""",
            "",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"search","arguments":{"query":"refresh token","top_k":1}}}""",
            """{broken""",
            """{"jsonrpc":"2.0","id":3,"method":"ping"}""",
        ]);
        using var inputStream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var outputStream = new MemoryStream();

        server.Run(inputStream, outputStream);

        string output = Encoding.UTF8.GetString(outputStream.ToArray());
        Assert.EndsWith("\n", output, StringComparison.Ordinal);
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);

        using JsonDocument first = JsonDocument.Parse(lines[0]);
        Assert.Equal(1, first.RootElement.GetProperty("id").GetInt32());
        using JsonDocument second = JsonDocument.Parse(lines[1]);
        Assert.Equal(2, second.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("hybrid", second.RootElement.GetProperty("result").GetProperty("structuredContent").GetProperty("mode").GetString());
        using JsonDocument third = JsonDocument.Parse(lines[2]);
        Assert.Equal(-32700, third.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        using JsonDocument fourth = JsonDocument.Parse(lines[3]);
        Assert.Equal(3, fourth.RootElement.GetProperty("id").GetInt32());
    }

    private static JsonElement Send(McpServer server, string message)
    {
        string? response = server.HandleMessage(message);
        Assert.NotNull(response);
        using JsonDocument document = JsonDocument.Parse(response!);
        Assert.DoesNotContain('\n', response!);
        return document.RootElement.Clone();
    }

    private static JsonElement Request(McpServer server, string method, object? parameters = null, int id = 1)
    {
        var message = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };

        if (parameters is not null)
            message["params"] = parameters;

        return Send(server, JsonSerializer.Serialize(message));
    }

    private static JsonElement ToolCall(McpServer server, string name, object? arguments)
    {
        var parameters = new Dictionary<string, object?> { ["name"] = name };

        if (arguments is not null)
            parameters["arguments"] = arguments;

        return Request(server, "tools/call", parameters);
    }

    private static JsonElement ToolCall(McpServer server, string name, Dictionary<string, object?> arguments) =>
        ToolCall(server, name, (object?)arguments);

    private static JsonElement ToolCall(McpServer server, string name) => ToolCall(server, name, (object?)null);
}

[Collection("segment-cli")]
public sealed class McpCliTests
{
    [Fact]
    public void HelpAndInvalidArgumentsFollowTheCliConventions()
    {
        (int exit, string output) = RegressionTestSupport.Capture(() => CliProgram.Main(["mcp", "--help"]));
        Assert.Equal(0, exit);
        Assert.Contains("Usage: lexisharp mcp", output, StringComparison.Ordinal);
        Assert.Contains("--model", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() => CliProgram.Main(["mcp", "--top-k", "nope"]));
        Assert.Equal(2, exit);
        Assert.Contains("--top-k", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() => CliProgram.Main(["mcp", "../escape"]));
        Assert.Equal(2, exit);
        Assert.Contains("Path must not contain", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() => CliProgram.Main(["mcp", "corpus", "extra"]));
        Assert.Equal(2, exit);
        Assert.Contains("Unknown argument", output, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownAnalyzerOrMissingModelFailsBeforeServing()
    {
        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);
        File.WriteAllText(Path.Combine(temp.Path, "doc.md"), "# Title\n\nHello world.\n");

        (int exit, string output) = RegressionTestSupport.Capture(() =>
            CliProgram.Main(["mcp", temp.Path, "--analyzer", "klingon"]));
        Assert.Equal(2, exit);
        Assert.Contains("Unknown analyzer", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() =>
            CliProgram.Main(["mcp", temp.Path, "--model", Path.Combine(temp.Path, "missing-model")]));
        Assert.Equal(1, exit);
        Assert.Contains("Error:", output, StringComparison.Ordinal);
    }
}
