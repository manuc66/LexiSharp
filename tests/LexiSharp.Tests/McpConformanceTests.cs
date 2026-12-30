using System.Text;
using System.Text.Json;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Cli;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Black-box MCP protocol/contract expectations over a deterministic synthetic corpus.
/// No external or user documents are used.
/// </summary>
public sealed class McpConformanceTests
{
    private static SearchDocument[] Corpus() =>
    [
        new SearchDocument(
            "docs/auth.md",
            "OAuth refresh token rotation for API clients.",
            new Dictionary<string, string>
            {
                ["title"] = "Auth guide",
                ["category"] = "security",
                ["lang"] = "en",
            },
            TextFields: new Dictionary<string, string> { ["title"] = "Auth guide" }),
        new SearchDocument(
            "docs/cookbook.md",
            "Sourdough bread recipe with starter and flour.",
            new Dictionary<string, string>
            {
                ["title"] = "Bread recipe",
                ["category"] = "cooking",
                ["lang"] = "en",
            },
            TextFields: new Dictionary<string, string> { ["title"] = "Bread recipe" }),
        new SearchDocument(
            "docs/notes.txt",
            "Refresh database credentials after rotation.",
            new Dictionary<string, string>
            {
                ["title"] = "Ops notes",
                ["category"] = "security",
                ["lang"] = "en",
            },
            TextFields: new Dictionary<string, string> { ["title"] = "Ops notes" }),
    ];

    private static McpServer CreateServer() => new(Corpus(), Tokenizer.Default, "default", model: null, defaultTopK: 5);

    [Fact]
    public void Stdio_IsProtocolOnly_AndResponsesAreSingleLineJson()
    {
        McpServer server = CreateServer();
        string input = string.Join('\n',
        [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"search","arguments":{"query":"refresh token","top_k":2}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"unknown/method"}""",
        ]);

        using var inputStream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var outputStream = new MemoryStream();
        server.Run(inputStream, outputStream);

        string output = Encoding.UTF8.GetString(outputStream.ToArray());
        string[] lines = output.Split('\n');
        Assert.Equal(string.Empty, lines[^1]); // trailing newline
        string[] frames = lines[..^1];
        Assert.Equal(4, frames.Length); // notification gets no response

        foreach (string frame in frames)
        {
            Assert.DoesNotContain("\r", frame);
            using JsonDocument doc = JsonDocument.Parse(frame);
            Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
        }

        using JsonDocument error = JsonDocument.Parse(frames[3]);
        Assert.Equal(-32601, error.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void ToolsList_ExposesExpectedContractWithoutModel()
    {
        JsonElement result = Request("tools/list").GetProperty("result");
        string[] names = result.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()!)
            .ToArray();

        Assert.Equal(["search", "context", "fetch", "explain", "facets", "facet_values", "stats"], names);

        foreach (JsonElement tool in result.GetProperty("tools").EnumerateArray())
        {
            Assert.Equal(JsonValueKind.String, tool.GetProperty("name").ValueKind);
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("description").GetString()));
            JsonElement schema = tool.GetProperty("inputSchema");
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.Equal(JsonValueKind.Object, schema.GetProperty("properties").ValueKind);
        }

        JsonElement search = result.GetProperty("tools").EnumerateArray().First(t => t.GetProperty("name").GetString() == "search");
        JsonElement required = search.GetProperty("inputSchema").GetProperty("required");
        Assert.Contains("query", required.EnumerateArray().Select(v => v.GetString()));
        Assert.False(search.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("mode", out _));
    }

    [Fact]
    public void ToolResults_HaveContentAndStructuredPayload_OnSuccess()
    {
        McpServer server = CreateServer();

        AssertSuccessPayload(server, "search", new Dictionary<string, object?> { ["query"] = "refresh", ["top_k"] = 2 }, payload =>
        {
            Assert.Equal("refresh", payload.GetProperty("query").GetString());
            Assert.Equal("lexical", payload.GetProperty("mode").GetString());
            Assert.Equal(JsonValueKind.Array, payload.GetProperty("results").ValueKind);
            Assert.True(payload.GetProperty("count").GetInt32() <= 2);
        });

        AssertSuccessPayload(server, "context", new Dictionary<string, object?> { ["query"] = "refresh token", ["budget"] = 400 }, payload =>
        {
            Assert.Equal("lexical", payload.GetProperty("mode").GetString());
            Assert.True(payload.GetProperty("used_chars").GetInt32() <= 400);
            Assert.Equal(JsonValueKind.Array, payload.GetProperty("sources").ValueKind);
        });

        AssertSuccessPayload(server, "fetch", new Dictionary<string, object?> { ["id"] = "docs/auth.md", ["max_chars"] = 20 }, payload =>
        {
            Assert.Equal("docs/auth.md", payload.GetProperty("id").GetString());
            Assert.True(payload.GetProperty("text").GetString()!.Length <= 20);
        });

        AssertSuccessPayload(server, "explain", new Dictionary<string, object?> { ["id"] = "docs/auth.md", ["query"] = "refresh token" }, payload =>
        {
            Assert.Equal("docs/auth.md", payload.GetProperty("id").GetString());
            Assert.Equal(JsonValueKind.Array, payload.GetProperty("lexical").GetProperty("terms").ValueKind);
        });

        AssertSuccessPayload(server, "facets", new Dictionary<string, object?> { ["query"] = "refresh", ["fields"] = new[] { "category" } }, payload =>
        {
            Assert.True(payload.TryGetProperty("facets", out JsonElement facets));
            Assert.Equal(JsonValueKind.Array, facets.ValueKind);
        });

        AssertSuccessPayload(server, "facet_values", new Dictionary<string, object?> { ["query"] = "refresh", ["field"] = "category" }, payload =>
        {
            Assert.Equal("category", payload.GetProperty("field").GetString());
            Assert.Equal(JsonValueKind.Array, payload.GetProperty("values").ValueKind);
        });

        AssertSuccessPayload(server, "stats", new Dictionary<string, object?>(), payload =>
        {
            // Minimal expected contract.
            Assert.Equal(3, payload.GetProperty("documents").GetInt32());
            Assert.Equal("default", payload.GetProperty("analyzer").GetString());
            Assert.Equal(5, payload.GetProperty("default_top_k").GetInt32());
            Assert.False(payload.GetProperty("has_model").GetBoolean());
        });
    }

    [Fact]
    public void InvalidCalls_ReturnJsonRpcOrToolErrors_NotCrashes()
    {
        McpServer server = CreateServer();

        Assert.Equal(-32601, Request("nope").GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, Request("tools/call", new Dictionary<string, object?>()).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, Request("tools/call", new Dictionary<string, object?> { ["name"] = "missing" }).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32602, Request("tools/call", new Dictionary<string, object?> { ["name"] = "search" }).GetProperty("error").GetProperty("code").GetInt32());

        JsonElement missingDoc = ToolError(server, "fetch", new Dictionary<string, object?> { ["id"] = "missing.md" });
        Assert.Contains("Document not found", missingDoc.GetProperty("text").GetString(), StringComparison.Ordinal);

        // Expected contract: unknown field is reported explicitly (not silently ignored as empty result).
        JsonElement unknownFacetValueField = Call(server, "facet_values", new Dictionary<string, object?> { ["query"] = "refresh", ["field"] = "nope" });
        Assert.Equal(-32602, unknownFacetValueField.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("unknown facet field", unknownFacetValueField.GetProperty("error").GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        JsonElement unknownFacetField = Call(server, "facets", new Dictionary<string, object?> { ["query"] = "refresh", ["fields"] = new[] { "nope" } });
        Assert.Equal(-32602, unknownFacetField.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("unknown facet field", unknownFacetField.GetProperty("error").GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        JsonElement unknownSortField = Call(server, "search", new Dictionary<string, object?> { ["query"] = "refresh", ["sort"] = new[] { new { field = "nope" } } });
        Assert.Equal(-32602, unknownSortField.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("unknown sort field", unknownSortField.GetProperty("error").GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        JsonElement unknownDistinctField = Call(server, "search", new Dictionary<string, object?> { ["query"] = "refresh", ["distinct"] = "nope" });
        Assert.Equal(-32602, unknownDistinctField.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("unknown distinct field", unknownDistinctField.GetProperty("error").GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        JsonElement unknownNumericFacetField = Call(server, "search", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["numeric_facets"] = new[] { new { kind = "histogram", field = "nope", buckets = 3 } },
        });
        Assert.Equal(-32602, unknownNumericFacetField.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("unknown numeric facet field", unknownNumericFacetField.GetProperty("error").GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InvalidStructuredArguments_AreReportedAsJsonRpcInvalidParams()
    {
        McpServer server = CreateServer();

        static void ExpectInvalid(string name, JsonElement response)
        {
            Assert.True(response.TryGetProperty("error", out JsonElement error), name + ": " + response);
            Assert.Equal(-32602, error.GetProperty("code").GetInt32());
        }

        ExpectInvalid("where", Call(server, "search", new Dictionary<string, object?> { ["query"] = "alpha", ["where"] = new { kind = "nope" } }));
        ExpectInvalid("sort", Call(server, "search", new Dictionary<string, object?> { ["query"] = "alpha", ["sort"] = "bad" }));
        ExpectInvalid("numeric_facets", Call(server, "search", new Dictionary<string, object?> { ["query"] = "alpha", ["numeric_facets"] = "bad" }));
        ExpectInvalid("parse_query_syntax", Call(server, "search", new Dictionary<string, object?> { ["query"] = "\"unterminated", ["parse_query_syntax"] = true }));
        ExpectInvalid("context.where", Call(server, "context", new Dictionary<string, object?> { ["query"] = "alpha", ["where"] = new { kind = "nope" } }));
        ExpectInvalid("search_after_without_sort", Call(server, "search", new Dictionary<string, object?> { ["query"] = "alpha", ["search_after"] = "cursor" }));
        ExpectInvalid("search_after_invalid_cursor", Call(server, "search", new Dictionary<string, object?> { ["query"] = "alpha", ["sort"] = new[] { new { field = "category" } }, ["search_after"] = "not-a-cursor" }));
    }

    private static void AssertSuccessPayload(McpServer server, string name, Dictionary<string, object?> args, Action<JsonElement> assertPayload)
    {
        JsonElement response = Call(server, name, args);
        JsonElement result = response.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.Equal("text", result.GetProperty("content")[0].GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("content")[0].GetProperty("text").GetString()));
        JsonElement payload = result.GetProperty("structuredContent");
        assertPayload(payload);
    }

    private static JsonElement ToolError(McpServer server, string name, Dictionary<string, object?> args)
    {
        JsonElement response = Call(server, name, args);
        if (response.TryGetProperty("error", out _))
            return response;
        JsonElement result = response.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean(), response.ToString());
        return result.GetProperty("content")[0];
    }

    private static JsonElement Call(McpServer server, string name, Dictionary<string, object?> args)
    {
        string response = server.HandleMessage(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name, arguments = args },
        }))!;
        using JsonDocument doc = JsonDocument.Parse(response);
        return doc.RootElement.Clone();
    }

    private static JsonElement Request(string method, object? parameters = null)
    {
        McpServer server = CreateServer();
        string response = server.HandleMessage(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = method,
            ["params"] = parameters,
        }))!;
        using JsonDocument doc = JsonDocument.Parse(response);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void RealProcess_StdioMcp_EndToEnd_OnSyntheticCorpus()
    {
        string root = Path.Combine(Path.GetTempPath(), "lexisharp-mcp-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "alpha.md"), "# Alpha\n\nrefresh token rotation guide\n");
            File.WriteAllText(Path.Combine(root, "beta.txt"), "bread recipe starter flour\n");

            string cliDll = Path.Combine(AppContext.BaseDirectory, "LexiSharp.Cli.dll");
            Assert.True(File.Exists(cliDll), "CLI dll not found: " + cliDll);

            using var process = new System.Diagnostics.Process();
            process.StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            process.StartInfo.ArgumentList.Add(cliDll);
            process.StartInfo.ArgumentList.Add("mcp");
            process.StartInfo.ArgumentList.Add(root);
            process.StartInfo.ArgumentList.Add("--no-default-excludes");

            Assert.True(process.Start());
            var stderr = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };
            process.BeginErrorReadLine();

            JsonDocument Send(object message)
            {
                string line = JsonSerializer.Serialize(message);
                process.StandardInput.WriteLine(line);
                process.StandardInput.Flush();
                string? response = process.StandardOutput.ReadLine();
                Assert.False(string.IsNullOrWhiteSpace(response), "No MCP response. stderr: " + stderr);
                return JsonDocument.Parse(response!);
            }

            using (JsonDocument init = Send(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1.0" } } }))
            {
                Assert.Equal("lexisharp", init.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
            }

            using (JsonDocument list = Send(new { jsonrpc = "2.0", id = 2, method = "tools/list" }))
            {
                Assert.Contains(list.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()), n => n == "search");
            }

            using (JsonDocument search = Send(new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "search", arguments = new { query = "refresh token", top_k = 2 } } }))
            {
                JsonElement result = search.RootElement.GetProperty("result");
                Assert.False(result.GetProperty("isError").GetBoolean());
                Assert.True(result.GetProperty("structuredContent").GetProperty("count").GetInt32() >= 1);
            }

            using (JsonDocument unknownField = Send(new { jsonrpc = "2.0", id = 4, method = "tools/call", @params = new { name = "facet_values", arguments = new { query = "refresh", field = "nope" } } }))
            {
                Assert.Equal(-32602, unknownField.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            }

            process.StandardInput.Close();
            bool exited = process.WaitForExit(10000);
            if (!exited)
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail("MCP process did not exit after stdin closed. stderr: " + stderr);
            }

            Assert.Equal(0, process.ExitCode);
            // Diagnostics allowed on stderr, but no protocol frames.
            Assert.DoesNotContain("\"jsonrpc\"", stderr.ToString());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Property(MaxTest = 50)]
    public Property Search_Response_RespectsLimits_AndUsesKnownDocuments() =>
        Prop.ForAll(
            Arb.From(Gen.Elements("refresh", "token", "bread", "recipe", "database", "oauth", "missingterm")),
            Arb.From(Gen.Choose(1, 10)),
            Arb.From(Gen.Choose(1, 200)),
            (query, topK, maxChars) =>
            {
                McpServer server = CreateServer();
                JsonElement result = Call(server, "search", new Dictionary<string, object?>
                {
                    ["query"] = query,
                    ["top_k"] = topK,
                    ["max_chars"] = maxChars,
                }).GetProperty("result");

                if (result.GetProperty("isError").GetBoolean())
                    return false;

                JsonElement payload = result.GetProperty("structuredContent");
                JsonElement results = payload.GetProperty("results");
                int count = payload.GetProperty("count").GetInt32();
                if (count != results.GetArrayLength() || count > topK)
                    return false;

                var knownIds = Corpus().Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
                foreach (JsonElement item in results.EnumerateArray())
                {
                    string? id = item.GetProperty("id").GetString();
                    if (id is null || !knownIds.Contains(id))
                        return false;

                    string? snippet = item.GetProperty("snippet").GetString();
                    if (snippet is null || snippet.Length > maxChars)
                        return false;
                }

                return true;
            });

    [Property(MaxTest = 50)]
    public Property Context_Response_RespectsBudget_AndHasCoherentSources() =>
        Prop.ForAll(
            Arb.From(Gen.Elements("refresh", "token", "bread", "recipe", "database", "oauth", "missingterm")),
            Arb.From(Gen.Choose(1, 10)),
            Arb.From(Gen.Choose(20, 500)),
            (query, topK, budget) =>
            {
                McpServer server = CreateServer();
                JsonElement result = Call(server, "context", new Dictionary<string, object?>
                {
                    ["query"] = query,
                    ["top_k"] = topK,
                    ["budget"] = budget,
                }).GetProperty("result");

                if (result.GetProperty("isError").GetBoolean())
                    return false;

                JsonElement payload = result.GetProperty("structuredContent");
                int usedChars = payload.GetProperty("used_chars").GetInt32();
                int count = payload.GetProperty("count").GetInt32();
                JsonElement sources = payload.GetProperty("sources");
                if (usedChars > budget || usedChars < 0)
                    return false;
                if (count != sources.GetArrayLength() || count > topK)
                    return false;

                var knownIds = Corpus().Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
                var seenCites = new HashSet<int>();
                for (int i = 0; i < sources.GetArrayLength(); i++)
                {
                    JsonElement source = sources[i];
                    int cite = source.GetProperty("cite").GetInt32();
                    string? id = source.GetProperty("id").GetString();
                    string? sourceId = source.GetProperty("source").GetString();
                    if (cite != i + 1 || !seenCites.Add(cite))
                        return false;
                    if (id is null || !knownIds.Contains(id))
                        return false;
                    if (sourceId is null || !knownIds.Contains(sourceId))
                        return false;
                }

                string? context = payload.GetProperty("context").GetString();
                return context is not null && (count == 0 || context.Length > 0);
            });

    [Property(MaxTest = 30)]
    public Property Fetch_Response_RespectsMaxChars_AndKnownIds() =>
        Prop.ForAll(
            Arb.From(Gen.Elements(Corpus().Select(d => d.Id).ToArray())),
            Arb.From(Gen.Choose(1, 200)),
            (id, maxChars) =>
            {
                McpServer server = CreateServer();
                JsonElement result = Call(server, "fetch", new Dictionary<string, object?>
                {
                    ["id"] = id,
                    ["max_chars"] = maxChars,
                }).GetProperty("result");

                if (result.GetProperty("isError").GetBoolean())
                    return false;

                JsonElement payload = result.GetProperty("structuredContent");
                string? text = payload.GetProperty("text").GetString();
                return payload.GetProperty("id").GetString() == id
                    && text is not null
                    && text.Length <= maxChars;
            });

    [Fact]
    public void Explain_And_Facets_ReturnExpectedShape()
    {
        McpServer server = CreateServer();

        JsonElement explain = Call(server, "explain", new Dictionary<string, object?>
        {
            ["id"] = "docs/auth.md",
            ["query"] = "refresh token",
        }).GetProperty("result");
        Assert.False(explain.GetProperty("isError").GetBoolean());
        JsonElement explainPayload = explain.GetProperty("structuredContent");
        Assert.Equal("docs/auth.md", explainPayload.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Array, explainPayload.GetProperty("lexical").GetProperty("terms").ValueKind);

        JsonElement facets = Call(server, "facets", new Dictionary<string, object?>
        {
            ["query"] = "refresh",
            ["fields"] = new[] { "category", "lang" },
        }).GetProperty("result");
        Assert.False(facets.GetProperty("isError").GetBoolean());
        JsonElement facetList = facets.GetProperty("structuredContent").GetProperty("facets");
        Assert.Equal(JsonValueKind.Array, facetList.ValueKind);
        Assert.Contains(facetList.EnumerateArray(), f => f.GetProperty("field").GetString() == "category");
    }
}
