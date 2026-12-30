using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// End-to-end Streamable HTTP MCP tests over a synthetic corpus: shared endpoint path,
/// concurrent agents, live reload, URL validation. No external/user documents are used.
/// </summary>
public sealed class McpHttpTests
{
    [Fact]
    public async Task HttpMcp_ServesInitializeToolsAndSearch_OnMcpEndpoint()
    {
        string root = CreateCorpus();
        using RunningMcpServer server = await RunningMcpServer.StartAsync(root, path: null, extraArgs: []);
        try
        {
            string url = server.EndpointUrl;

            using JsonDocument init = await SendRpcAsync(server.Http, url, new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-06-18",
                    capabilities = new { },
                    clientInfo = new { name = "http-test", version = "1.0" },
                },
            });
            Assert.Equal("lexisharp", init.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
            Assert.Equal("2025-06-18", init.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());

            await SendNotificationAsync(server.Http, url, new { jsonrpc = "2.0", method = "notifications/initialized" });

            using JsonDocument list = await SendRpcAsync(server.Http, url, new { jsonrpc = "2.0", id = 2, method = "tools/list" });
            Assert.Contains(
                list.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()),
                name => name == "search");

            using JsonDocument search = await SendRpcAsync(server.Http, url, new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new { name = "search", arguments = new { query = "refresh token", top_k = 2 } },
            });
            JsonElement result = search.RootElement.GetProperty("result");
            Assert.False(result.GetProperty("isError").GetBoolean());
            Assert.True(result.GetProperty("structuredContent").GetProperty("count").GetInt32() >= 1);

            using JsonDocument unknownField = await SendRpcAsync(server.Http, url, new
            {
                jsonrpc = "2.0",
                id = 4,
                method = "tools/call",
                @params = new { name = "facet_values", arguments = new { query = "refresh", field = "nope" } },
            });
            Assert.Equal(-32602, unknownField.RootElement.GetProperty("error").GetProperty("code").GetInt32());

            // Only the MCP endpoint is mapped, not the site root.
            using HttpResponseMessage rootResponse = await server.Http.GetAsync(server.BaseUrl + "/");
            Assert.Equal(HttpStatusCode.NotFound, rootResponse.StatusCode);

            Assert.Contains($"/mcp", server.Stderr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task HttpMcp_HonorsCustomEndpointPath_FromUrl()
    {
        string root = CreateCorpus();
        using RunningMcpServer server = await RunningMcpServer.StartAsync(root, path: "/agents/mcp", extraArgs: []);
        try
        {
            using JsonDocument init = await SendRpcAsync(server.Http, server.EndpointUrl, new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-06-18",
                    capabilities = new { },
                    clientInfo = new { name = "http-test", version = "1.0" },
                },
            });
            Assert.Equal("lexisharp", init.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

            using HttpResponseMessage defaultPath = await server.Http.GetAsync(server.BaseUrl + "/mcp");
            Assert.Equal(HttpStatusCode.NotFound, defaultPath.StatusCode);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task HttpMcp_HandlesConcurrentCalls_AndWatchReload()
    {
        string root = CreateCorpus();
        using RunningMcpServer server = await RunningMcpServer.StartAsync(root, path: null, extraArgs: ["--watch"]);
        try
        {
            using (JsonDocument init = await SendRpcAsync(server.Http, server.EndpointUrl, new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-06-18",
                    capabilities = new { },
                    clientInfo = new { name = "http-test", version = "1.0" },
                },
            }))
            {
                Assert.Equal("lexisharp", init.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
            }

            await SendNotificationAsync(server.Http, server.EndpointUrl, new { jsonrpc = "2.0", method = "notifications/initialized" });

            // Multiple agents sharing one server: concurrent tool calls must not race the index.
            Task<JsonDocument>[] concurrent = Enumerable.Range(0, 24)
                .Select(i => SendRpcAsync(server.Http, server.EndpointUrl, new
                {
                    jsonrpc = "2.0",
                    id = 100 + i,
                    method = "tools/call",
                    @params = new { name = "search", arguments = new { query = "refresh token", top_k = 2 } },
                }))
                .ToArray();
            JsonDocument[] responses = await Task.WhenAll(concurrent);
            foreach (JsonDocument response in responses)
            {
                JsonElement result = response.RootElement.GetProperty("result");
                Assert.False(result.GetProperty("isError").GetBoolean());
                Assert.True(result.GetProperty("structuredContent").GetProperty("count").GetInt32() >= 1);
                response.Dispose();
            }

            // Write while calling concurrently, then wait for the live watcher to publish the doc.
            File.WriteAllText(Path.Combine(root, "gamma.md"), "# Gamma\n\nmarimba calibration marker\n");

            Task<JsonDocument>[] duringReload = Enumerable.Range(0, 16)
                .Select(i => SendRpcAsync(server.Http, server.EndpointUrl, new
                {
                    jsonrpc = "2.0",
                    id = 200 + i,
                    method = "tools/call",
                    @params = new { name = "search", arguments = new { query = "bread recipe", top_k = 2 } },
                }))
                .ToArray();
            foreach (JsonDocument response in await Task.WhenAll(duringReload))
            {
                Assert.False(response.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
                response.Dispose();
            }

            JsonElement? found = null;
            Stopwatch reloadWatch = Stopwatch.StartNew();
            while (reloadWatch.Elapsed < TimeSpan.FromSeconds(20))
            {
                using JsonDocument search = await SendRpcAsync(server.Http, server.EndpointUrl, new
                {
                    jsonrpc = "2.0",
                    id = 300,
                    method = "tools/call",
                    @params = new { name = "search", arguments = new { query = "marker", top_k = 5 } },
                });
                JsonElement result = search.RootElement.GetProperty("result");
                JsonElement structured = result.GetProperty("structuredContent");
                if (!result.GetProperty("isError").GetBoolean() && structured.GetProperty("count").GetInt32() >= 1)
                {
                    found = structured.Clone();
                    break;
                }

                await Task.Delay(250);
            }

            Assert.True(found.HasValue, "Watched HTTP server never exposed the new document. stderr: " + server.Stderr);
            Assert.Contains(
                found.Value.GetProperty("results").EnumerateArray(),
                item => item.GetProperty("id").GetString() == "gamma.md");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData("not-a-url", "Invalid --http URL")]
    [InlineData("ftp://127.0.0.1:5178", "Invalid --http URL")]
    public async Task HttpMcp_RejectsInvalidUrl(string url, string expectedError)
    {
        string root = CreateCorpus();
        try
        {
            (int exitCode, string stderr) = await RunCliToExitAsync("mcp", root, "--no-default-excludes", "--http", url);
            Assert.Equal(2, exitCode);
            Assert.Contains(expectedError, stderr, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task HttpMcp_RejectsMissingUrl()
    {
        string root = CreateCorpus();
        try
        {
            (int exitCode, string stderr) = await RunCliToExitAsync("mcp", root, "--no-default-excludes", "--http");
            Assert.Equal(2, exitCode);
            Assert.Contains("--http requires a URL", stderr, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static string CreateCorpus()
    {
        string root = Path.Combine(Path.GetTempPath(), "lexisharp-mcp-http-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "alpha.md"), "# Alpha\n\nrefresh token rotation guide\n");
        File.WriteAllText(Path.Combine(root, "beta.txt"), "bread recipe starter flour\n");
        return root;
    }

    private static void TryDelete(string root)
    {
        try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<JsonDocument> SendRpcAsync(HttpClient http, string url, object message)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(message), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        using HttpResponseMessage response = await http.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode} from {url}: {body}");
        return JsonDocument.Parse(ExtractJson(body));
    }

    private static async Task SendNotificationAsync(HttpClient http, string url, object message)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(message), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        using HttpResponseMessage response = await http.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode} for notification: {body}");
    }

    private static string ExtractJson(string body)
    {
        string trimmed = body.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            return trimmed;

        string? payload = null;
        foreach (string line in trimmed.Split('\n'))
        {
            string candidate = line.TrimEnd('\r');
            if (candidate.StartsWith("data:", StringComparison.Ordinal))
                payload = candidate["data:".Length..].Trim();
        }

        Assert.False(string.IsNullOrWhiteSpace(payload), "No JSON payload in HTTP response: " + body);
        return payload!;
    }

    private static async Task<(int ExitCode, string Stderr)> RunCliToExitAsync(params string[] arguments)
    {
        string cliDll = GetCliDll();
        using var process = CreateProcess(cliDll, arguments);
        Assert.True(process.Start());
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("CLI did not exit in time. stderr: " + await stderrTask);
        }

        string stderr = await stderrTask;
        _ = await stdoutTask;
        return (process.ExitCode, stderr);
    }

    private static string GetCliDll()
    {
        string cliDll = Path.Combine(AppContext.BaseDirectory, "LexiSharp.Cli.dll");
        Assert.True(File.Exists(cliDll), "CLI dll not found: " + cliDll);
        return cliDll;
    }

    private static Process CreateProcess(string cliDll, IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(cliDll);
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return new Process { StartInfo = startInfo };
    }

    private sealed class RunningMcpServer : IDisposable
    {
        private RunningMcpServer(Process process, StringBuilder stderr, HttpClient http, string baseUrl, string path)
        {
            Process = process;
            Stderr = stderr;
            Http = http;
            BaseUrl = baseUrl;
            Path = path;
        }

        public Process Process { get; }

        public StringBuilder Stderr { get; }

        public HttpClient Http { get; }

        public string BaseUrl { get; }

        public string Path { get; }

        public string EndpointUrl => BaseUrl + Path;

        public static async Task<RunningMcpServer> StartAsync(string root, string? path, string[] extraArgs)
        {
            string cliDll = GetCliDll();
            int port = GetFreePort();
            string baseUrl = $"http://127.0.0.1:{port}";
            string? rawUrl = path is null ? baseUrl : baseUrl + path;

            var process = CreateProcess(
                cliDll,
                ["mcp", root, "--no-default-excludes", "--http", rawUrl!, .. extraArgs]);
            var stderr = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };
            Assert.True(process.Start());
            process.BeginErrorReadLine();

            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            string effectivePath = path ?? "/mcp";
            string endpoint = baseUrl + effectivePath;

            Stopwatch watch = Stopwatch.StartNew();
            Exception? lastError = null;
            while (watch.Elapsed < TimeSpan.FromSeconds(30))
            {
                if (process.HasExited)
                {
                    http.Dispose();
                    Assert.Fail($"HTTP MCP server exited early with {process.ExitCode}. stderr: {stderr}");
                }

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                    {
                        Content = new StringContent(
                            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"probe","version":"1"}}}""",
                            Encoding.UTF8,
                            "application/json"),
                    };
                    request.Headers.Accept.ParseAdd("application/json");
                    request.Headers.Accept.ParseAdd("text/event-stream");
                    using HttpResponseMessage response = await http.SendAsync(request);
                    if (response.IsSuccessStatusCode)
                    {
                        _ = await response.Content.ReadAsStringAsync();
                        return new RunningMcpServer(process, stderr, http, baseUrl, effectivePath);
                    }
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
                {
                    lastError = exception;
                }

                await Task.Delay(200);
            }

            process.Kill(entireProcessTree: true);
            http.Dispose();
            Assert.Fail($"HTTP MCP server did not answer on {endpoint}: {lastError}. stderr: {stderr}");
            throw new InvalidOperationException("unreachable");
        }

        public void Dispose()
        {
            Http.Dispose();
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                    Process.WaitForExit(5000);
                }
            }
            catch
            {
                // best effort cleanup
            }
            Process.Dispose();
        }
    }
}
