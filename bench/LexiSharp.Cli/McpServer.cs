using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LexiSharp.Compression;
using LexiSharp.Core;
using LexiSharp.Hybrid;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using LexiSharp.StaticEmbeddings;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SdkMcpServer = ModelContextProtocol.Server.McpServer;

namespace LexiSharp.Cli;

/// <summary>
/// A Model Context Protocol server over a local corpus: JSON-RPC 2.0 on newline-delimited
/// stdin/stdout, exposing lexical or hybrid search, document fetch, similarity, explanation,
/// facets and server statistics as MCP tools.
/// </summary>
/// <remarks>
/// The server keeps stdout strictly for protocol frames; diagnostics go to stderr. It is
/// constructed with the already-loaded corpus and optional embedding model, so tests drive
/// <see cref="HandleMessage"/> or <see cref="Run"/> in-process without spawning a process.
/// </remarks>
/// <summary>
/// An incremental store update: ids deleted from the store and documents added or replaced.
/// </summary>
internal sealed record McpCorpusChange(
    IReadOnlyList<string> RemovedIds,
    IReadOnlyList<SearchDocument> UpsertedDocuments);

internal sealed class McpServer
{
    private const string ServerName = "lexisharp";
    private const string DefaultProtocolVersion = "2025-06-18";
    private const int DefaultSnippetChars = 240;
    private const int DefaultContextBudget = 1200;
    private const int MaxCharacters = 100_000;
    private const int MaxTopK = 100;

    private static readonly HashSet<string> SupportedProtocolVersions = new(StringComparer.Ordinal)
    {
        "2024-11-05",
        "2025-03-26",
        "2025-06-18",
    };

    private readonly Dictionary<string, SearchDocument> _fileDocuments;
    private readonly Dictionary<string, SearchDocument> _documentById;
    private readonly Dictionary<string, SearchDocument>? _chunkById;
    private readonly Dictionary<string, List<SearchDocument>>? _passagesBySource;
    private readonly InMemoryTextIndex _fileIndex;
    private readonly InMemoryTextIndex? _passageIndex;
    private readonly string _analyzerName;
    private readonly int _defaultTopK;
    private readonly ITokenizer _tokenizer;
    private readonly RankedTextSearchEngine _lexical;
    private readonly ITextSearchEngine? _boostedLexical;
    private readonly RankedTextSearchEngine? _passageEngine;
    private readonly InMemoryVectorSearchEngine? _dense;
    private readonly HybridTextSearchEngine? _hybrid;
    private readonly StaticEmbeddingModel? _model;
    private readonly double _testBoost;
    private readonly TextWriter? _requestLog;
    private readonly object _requestLogLock = new();
    private readonly object _mutationLock = new();

    /// <summary>Builds the engines over <paramref name="documents"/>.</summary>
    /// <param name="documents">Corpus documents.</param>
    /// <param name="tokenizer">Tokenizer used by the lexical engine.</param>
    /// <param name="analyzerName">Analyzer name reported by <c>stats</c>.</param>
    /// <param name="model">Optional embeddings producer; when present adds the semantic lane.</param>
    /// <param name="defaultTopK">Default result count when a tool call omits <c>top_k</c>.</param>
    /// <param name="requestLog">Optional JSON-lines writer receiving one record per tool call.</param>
    /// <param name="testBoost">Opt-in multiplicative boost for documents with <c>is_test=true</c>; 1.0 disables it.</param>
    /// <param name="passages">
    /// Optional chunk corpus for dual-level workspace mode: <paramref name="documents"/> ranks
    /// files, while these chunks are searched to pick cited passages for <c>context</c>.
    /// </param>
    /// <param name="scorer">Optional lexical scorer; defaults to stock BM25.</param>
    public McpServer(
        IReadOnlyList<SearchDocument> documents,
        Tokenizer tokenizer,
        string analyzerName = "default",
        StaticEmbeddingModel? model = null,
        int defaultTopK = 10,
        TextWriter? requestLog = null,
        double testBoost = 1.0,
        IReadOnlyList<SearchDocument>? passages = null,
        ITextScorer? scorer = null,
        bool deferDenseIndexing = false)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(tokenizer);

        if (defaultTopK < 1 || defaultTopK > MaxTopK)
            throw new ArgumentOutOfRangeException(nameof(defaultTopK), defaultTopK, $"defaultTopK must be between 1 and {MaxTopK}.");

        if (double.IsNaN(testBoost) || double.IsInfinity(testBoost) || testBoost < 0)
            throw new ArgumentOutOfRangeException(nameof(testBoost), testBoost, "testBoost must be non-negative and finite.");

        _fileDocuments = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);
        _documentById = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);
        _analyzerName = analyzerName;
        _defaultTopK = defaultTopK;
        _model = model;
        _testBoost = testBoost;
        _requestLog = requestLog;

        foreach (SearchDocument document in documents)
        {
            _fileDocuments[document.Id] = document;
            _documentById[document.Id] = document;
        }

        if (passages is not null)
        {
            _chunkById = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);
            _passagesBySource = new Dictionary<string, List<SearchDocument>>(StringComparer.Ordinal);

            foreach (SearchDocument passage in passages)
            {
                _documentById[passage.Id] = passage;
                _chunkById[passage.Id] = passage;
                string source = PassageSelection.PassageSource(passage);

                if (!_passagesBySource.TryGetValue(source, out List<SearchDocument>? list))
                {
                    list = new List<SearchDocument>();
                    _passagesBySource[source] = list;
                }

                list.Add(passage);
            }

            _passageIndex = new InMemoryTextIndex(tokenizer);
            _passageIndex.Index(passages);
            _passageEngine = new RankedTextSearchEngine(
                _passageIndex, scorer ?? new Bm25Scorer(), tokenizer);
        }

        _fileIndex = new InMemoryTextIndex(tokenizer);
        _fileIndex.Index(_fileDocuments.Values);
        _tokenizer = tokenizer;
        _lexical = new RankedTextSearchEngine(_fileIndex, scorer ?? new Bm25Scorer(), tokenizer);
        _boostedLexical = testBoost == 1.0
            ? null
            : new BoostedTextSearchEngine(
                _lexical,
                result => WorkspaceBoost.Apply(result, testBoost),
                maxCandidates: 200);

        if (model is not null)
        {
            _dense = new InMemoryVectorSearchEngine(model);

            if (!deferDenseIndexing)
                _dense.Index(_fileDocuments.Values);

            _hybrid = new HybridTextSearchEngine(
                new ITextSearchEngine[] { _lexical, _dense },
                new ReciprocalRankFusionMerger(),
                sourceNames: new[] { "lexical", "semantic" });
        }
    }

    /// <summary>Whether a semantic model was supplied and the semantic tools are available.</summary>
    public bool HasModel => _model is not null;

    /// <summary>Embeds the live corpus into the dense lane when no compatible cached vectors exist.</summary>
    internal void IndexDenseCorpus()
    {
        lock (_mutationLock)
            _dense?.Index(_fileDocuments.Values);
    }

    /// <summary>Exports the current dense vectors for persistence across restarts and syncs.</summary>
    internal VectorIndexSnapshot? ExportVectorSnapshot()
    {
        lock (_mutationLock)
            return _dense?.ExportSnapshot();
    }

    /// <summary>
    /// Imports previously persisted dense vectors, refusing a different model signature and
    /// discarding vectors for documents that no longer exist in the corpus.
    /// </summary>
    internal void ImportVectorSnapshot(VectorIndexSnapshot snapshot)
    {
        lock (_mutationLock)
        {
            if (_dense is null)
                return;

            _dense.ImportSnapshot(
                FilterToLive(snapshot, _fileDocuments.Keys),
                allowSignatureMismatch: false);
        }
    }

    /// <summary>Drops vectors for documents that are no longer in the live corpus.</summary>
    internal static VectorIndexSnapshot FilterToLive(
        VectorIndexSnapshot snapshot,
        IReadOnlyCollection<string> liveIds)
    {
        var live = new HashSet<string>(liveIds, StringComparer.Ordinal);
        return new VectorIndexSnapshot(
            snapshot.Entries.Where(entry => live.Contains(entry.Document.Id)).ToList(),
            snapshot.EmbeddingSignature);
    }

    /// <summary>
    /// Snapshot of the documents as stored (chunks in dual-level mode, files otherwise), used to
    /// compute an incremental diff when an external process updates the persistent store.
    /// </summary>
    internal IReadOnlyList<SearchDocument> ServedStoreDocuments()
    {
        lock (_mutationLock)
        {
            return (_chunkById ?? (IReadOnlyDictionary<string, SearchDocument>)_fileDocuments)
                .Values.ToList();
        }
    }

    /// <summary>
    /// Applies an incremental store diff to the live indexes under the same lock as tool calls,
    /// instead of rebuilding the whole server.
    /// </summary>
    internal void ApplyChanges(McpCorpusChange change)
    {
        ArgumentNullException.ThrowIfNull(change);

        lock (_mutationLock)
        {
            if (_chunkById is not null)
                ApplyChunkChanges(change);
            else
                ApplyFileChanges(change);
        }
    }

    private void ApplyFileChanges(McpCorpusChange change)
    {
        foreach (string id in change.RemovedIds)
        {
            if (!_fileDocuments.Remove(id))
                continue;

            _fileIndex.Remove(id);
            _dense?.Remove(id);
            _documentById.Remove(id);
        }

        foreach (SearchDocument document in change.UpsertedDocuments)
        {
            _fileDocuments[document.Id] = document;
            _fileIndex.Add(document);
            _dense?.Add(document);
            _documentById[document.Id] = document;
        }
    }

    private void ApplyChunkChanges(McpCorpusChange change)
    {
        var affectedSources = new HashSet<string>(StringComparer.Ordinal);

        foreach (string id in change.RemovedIds)
        {
            if (_chunkById!.Remove(id, out SearchDocument? removed))
            {
                _passageIndex!.Remove(id);
                _documentById.Remove(id);
                RemovePassageFromSource(removed);
                affectedSources.Add(PassageSelection.PassageSource(removed));
            }

            if (_fileDocuments.Remove(id))
            {
                _fileIndex.Remove(id);
                _dense?.Remove(id);
                _documentById.Remove(id);
            }
        }

        foreach (SearchDocument document in change.UpsertedDocuments)
        {
            if (WorkspaceChunkCollapse.IsChunkDocument(document))
            {
                if (_chunkById!.TryGetValue(document.Id, out SearchDocument? previous))
                    RemovePassageFromSource(previous);

                _chunkById[document.Id] = document;
                _passageIndex!.Add(document);
                _documentById[document.Id] = document;
                AddPassageToSource(document);
                affectedSources.Add(PassageSelection.PassageSource(document));
            }
            else
            {
                UpsertFileDocument(document);
            }
        }

        foreach (string source in affectedSources)
        {
            if (_passagesBySource!.TryGetValue(source, out List<SearchDocument>? chunks) && chunks.Count > 0)
            {
                UpsertFileDocument(WorkspaceChunkCollapse.CollapseChunkGroup(source, chunks));
            }
            else
            {
                _passagesBySource.Remove(source);

                if (_fileDocuments.Remove(source))
                {
                    _fileIndex.Remove(source);
                    _dense?.Remove(source);
                    _documentById.Remove(source);
                }
            }
        }
    }

    private void UpsertFileDocument(SearchDocument document)
    {
        _fileDocuments[document.Id] = document;
        _fileIndex.Add(document);
        _dense?.Add(document);
        _documentById[document.Id] = document;
    }

    private void RemovePassageFromSource(SearchDocument passage)
    {
        string source = PassageSelection.PassageSource(passage);

        if (_passagesBySource!.TryGetValue(source, out List<SearchDocument>? list))
            list.RemoveAll(p => string.Equals(p.Id, passage.Id, StringComparison.Ordinal));
    }

    private void AddPassageToSource(SearchDocument passage)
    {
        string source = PassageSelection.PassageSource(passage);

        if (!_passagesBySource!.TryGetValue(source, out List<SearchDocument>? list))
        {
            list = new List<SearchDocument>();
            _passagesBySource[source] = list;
        }

        list.RemoveAll(p => string.Equals(p.Id, passage.Id, StringComparison.Ordinal));
        list.Add(passage);
    }

    /// <summary>
    /// Serves the protocol loop on <paramref name="input"/> and <paramref name="output"/> until
    /// the input ends. One response line is written per request; notifications produce none.
    /// </summary>
    public void Run(Stream input, Stream output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        using var reader = new StreamReader(
            input,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096,
            leaveOpen: true);
        using var writer = new StreamWriter(
            output,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            bufferSize: 4096,
            leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };

        string? line;

        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string? response = HandleMessage(line);

            if (response is not null)
                writer.WriteLine(response);
        }
    }

    /// <summary>Runs the MCP server over stdio/streams using the official MCP SDK transport.</summary>
    internal async Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        McpServerOptions options = BuildSdkOptionsForHosting();
        await using var transport = new StreamServerTransport(input, output, ServerName);
        await using SdkMcpServer server = SdkMcpServer.Create(transport, options);
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    internal McpServerOptions BuildSdkOptionsForHosting()
    {
        return new McpServerOptions
        {
            ServerInfo = new Implementation
            {
                Name = ServerName,
                Version = typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
            },
            ServerInstructions = "Search a local corpus with LexiSharp. Use search to find documents, context to pack cited passages under a character budget in one call, fetch to read one by id, explain to inspect the per-term and per-source score breakdown, facets to count metadata values, and similar (when a model is loaded) to find dense neighbours of a document.",
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (ctx, cancellationToken) => ValueTask.FromResult(new ListToolsResult { Tools = BuildSdkTools() }),
                CallToolHandler = (ctx, cancellationToken) => ValueTask.FromResult(CallToolSdk(ctx.Params)),
            },
        };
    }

    private List<Tool> BuildSdkTools()
    {
        var tools = new List<Tool>();
        foreach (var obj in BuildTools())
        {
            string json = JsonSerializer.Serialize(obj);
            Tool? tool = JsonSerializer.Deserialize<Tool>(json);
            if (tool is not null)
                tools.Add(tool);
        }
        return tools;
    }

    private CallToolResult CallToolSdk(CallToolRequestParams? parameters)
    {
        try
        {
            string name = parameters?.Name ?? throw new McpProtocolException("Missing tool name", McpErrorCode.InvalidParams);
            JsonElement? args = parameters.Arguments is null
                ? null
                : JsonSerializer.SerializeToElement(parameters.Arguments);

            long started = Stopwatch.GetTimestamp();

            // HTTP serves many agents concurrently while --watch mutates the live indexes;
            // serialize tool execution with reloads exactly like the in-process message loop.
            lock (_mutationLock)
            {
                Dictionary<string, object?> result = name switch
                {
                    "search" => CallSearch(args),
                    "context" => CallContext(args),
                    "fetch" => CallFetch(args),
                    "similar" when _model is not null => CallSimilar(args),
                    "explain" => CallExplain(args),
                    "facets" => CallFacets(args),
                    "facet_values" => CallFacetValues(args),
                    "stats" => CallStats(args),
                    _ => throw new McpProtocolException(
                        name == "similar"
                            ? "Tool 'similar' requires a model; start the server with --model <checkpoint>."
                            : $"Unknown tool: {name}",
                        McpErrorCode.InvalidParams),
                };

                bool isError = result.TryGetValue("isError", out object? errorFlag) && errorFlag is true;
                LogToolCall(name, args, started, isError, result, isError ? "tool error" : null);

                object? contentObj = result.TryGetValue("content", out object? c) ? c : null;
                string text = string.Empty;
                if (contentObj is IEnumerable<object> blocks)
                {
                    object? first = blocks.FirstOrDefault();
                    if (first is Dictionary<string, object?> block && block.TryGetValue("text", out object? t))
                        text = t?.ToString() ?? string.Empty;
                }

                object? structured = result.TryGetValue("structuredContent", out object? sc) ? sc : null;
                return new CallToolResult
                {
                    Content = [new TextContentBlock { Text = text }],
                    StructuredContent = structured is null ? null : JsonSerializer.SerializeToElement(structured),
                    IsError = isError,
                };
            }
        }
        catch (McpProtocolException)
        {
            throw;
        }
        catch (McpRpcException ex)
        {
            throw new McpProtocolException(ex.Message, (McpErrorCode)ex.Code);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new McpProtocolException("Invalid params: " + ex.Message, McpErrorCode.InvalidParams);
        }
        catch (Exception ex)
        {
            if (ex is not McpToolException)
                Console.Error.WriteLine($"lexisharp mcp: tool failed: {ex.Message}");
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = "Error: " + ex.Message }],
                IsError = true,
            };
        }
    }

    /// <summary>
    /// Handles one JSON-RPC message and returns the serialized response, or <see langword="null"/>
    /// when the message is a notification and must not be answered.
    /// </summary>
    /// <param name="message">A single JSON-RPC message.</param>
    public string? HandleMessage(string message)
    {
        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(message);
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(ErrorResponse(null, -32700, "Parse error"));
        }

        using (document)
        {
            JsonElement root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
                return JsonSerializer.Serialize(ErrorResponse(null, -32600, "Invalid Request"));

            JsonElement? id = null;

            if (root.TryGetProperty("id", out JsonElement idElement))
            {
                if (idElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
                    return JsonSerializer.Serialize(ErrorResponse(null, -32600, "Invalid Request"));

                id = idElement;
            }

            if (!root.TryGetProperty("jsonrpc", out JsonElement versionElement)
                || versionElement.ValueKind != JsonValueKind.String
                || !string.Equals(versionElement.GetString(), "2.0", StringComparison.Ordinal)
                || !root.TryGetProperty("method", out JsonElement methodElement)
                || methodElement.ValueKind != JsonValueKind.String)
            {
                return JsonSerializer.Serialize(ErrorResponse(id, -32600, "Invalid Request"));
            }

            string method = methodElement.GetString()!;

            if (id is null || method.StartsWith("notifications/", StringComparison.Ordinal))
                return null;

            try
            {
                object result;

                lock (_mutationLock)
                {
                    result = HandleRequest(method, root);
                }

                var response = new Dictionary<string, object?>
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = result,
                };

                return JsonSerializer.Serialize(response);
            }
            catch (McpRpcException exception)
            {
                return JsonSerializer.Serialize(ErrorResponse(id, exception.Code, exception.Message));
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"lexisharp mcp: unexpected error handling '{method}': {exception.Message}");
                return JsonSerializer.Serialize(ErrorResponse(id, -32603, "Internal error"));
            }
        }
    }

    private object HandleRequest(string method, JsonElement root)
    {
        switch (method)
        {
            case "initialize":
                return Initialize(GetParams(root));
            case "ping":
                return new Dictionary<string, object?>();
            case "tools/list":
                return new Dictionary<string, object?> { ["tools"] = BuildTools() };
            case "tools/call":
                return CallTool(GetParams(root));
            default:
                throw new McpRpcException(-32601, $"Method not found: {method}");
        }
    }

    private static JsonElement? GetParams(JsonElement root)
    {
        if (!root.TryGetProperty("params", out JsonElement parameters) || parameters.ValueKind == JsonValueKind.Null)
            return null;

        if (parameters.ValueKind != JsonValueKind.Object)
            throw new McpRpcException(-32602, "Invalid params: 'params' must be an object.");

        return parameters;
    }

    private static Dictionary<string, object?> Initialize(JsonElement? parameters)
    {
        string? requestedVersion = null;

        if (parameters is JsonElement p
            && p.TryGetProperty("protocolVersion", out JsonElement versionElement)
            && versionElement.ValueKind == JsonValueKind.String)
        {
            requestedVersion = versionElement.GetString();
        }

        string protocolVersion = requestedVersion is not null && SupportedProtocolVersions.Contains(requestedVersion)
            ? requestedVersion
            : DefaultProtocolVersion;
        string assemblyVersion = typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

        return new Dictionary<string, object?>
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = new Dictionary<string, object?>
            {
                ["tools"] = new Dictionary<string, object?> { ["listChanged"] = false },
            },
            ["serverInfo"] = new Dictionary<string, object?>
            {
                ["name"] = ServerName,
                ["version"] = assemblyVersion,
            },
            ["instructions"] =
                "Search a local corpus with LexiSharp. Use search to find documents, context to pack cited passages "
                + "under a character budget in one call, fetch to read one by id, explain to inspect the per-term "
                + "and per-source score breakdown, facets to count metadata values, and similar (when a model is "
                + "loaded) to find dense neighbours of a document.",
        };
    }

    private List<object> BuildTools()
    {
        var tools = new List<object>
        {
            BuildSearchTool(),
            BuildContextTool(),
            BuildFetchTool(),
        };

        if (_model is not null)
            tools.Add(BuildSimilarTool());

        tools.Add(BuildExplainTool());
        tools.Add(BuildFacetsTool());
        tools.Add(BuildFacetValuesTool());
        tools.Add(BuildStatsTool());
        return tools;
    }

    private Dictionary<string, object?> BuildSearchTool()
    {
        var properties = new Dictionary<string, object?>
        {
            ["query"] = StringProperty("Query text."),
            ["top_k"] = IntegerProperty("Maximum number of results to return.", 1, MaxTopK),
            ["offset"] = IntegerProperty("Number of ranked results to skip.", 0, MaxCharacters),
            ["max_chars"] = IntegerProperty("Maximum snippet length in characters.", 1, MaxCharacters),
            ["filter"] = StringProperty("Optional FilterString expression over metadata fields."),
            ["where"] = StructuredFilterProperty(),
            ["sort"] = SortProperty(),
            ["search_after"] = StringProperty("Opaque cursor from a previous result's next_cursor; requires sort and offset 0."),
            ["distinct"] = StringProperty("Optional metadata field whose value collapses matches to one result per distinct value."),
            ["facets"] = StringArrayProperty("Metadata fields whose value counts are returned over the whole match set."),
            ["numeric_facets"] = NumericFacetsProperty(),
            ["parse_query_syntax"] = BooleanProperty("Parse and strictly validate query syntax instead of treating the query as literal text.", false),
        };

        if (_model is not null)
        {
            properties["mode"] = new Dictionary<string, object?>
            {
                ["type"] = "string",
                ["enum"] = new[] { "hybrid", "lexical", "semantic" },
                ["description"] = "Search lane. Defaults to hybrid (lexical + semantic RRF) when a model is loaded.",
            };
        }

        string description = _model is null
            ? "Search the corpus with BM25 lexical retrieval. Returns ranked documents with scores and snippets."
            : "Search the corpus. Defaults to hybrid retrieval: BM25 lexical and static-embedding semantic lanes merged with Reciprocal Rank Fusion. Use mode to query one lane only.";

        return Tool("search", description, properties, "query");
    }

    private Dictionary<string, object?> BuildContextTool()
    {
        var properties = new Dictionary<string, object?>
        {
            ["query"] = StringProperty("Query text."),
            ["budget"] = IntegerProperty(
                $"Maximum size of the packed context in characters (default {DefaultContextBudget}).",
                1,
                MaxCharacters),
            ["top_k"] = IntegerProperty("Maximum number of candidate passages to pack.", 1, MaxTopK),
            ["filter"] = StringProperty("Optional FilterString expression over metadata fields."),
            ["where"] = StructuredFilterProperty(),
            ["parse_query_syntax"] = BooleanProperty("Parse and strictly validate query syntax instead of treating the query as literal text.", false),
        };

        if (_model is not null)
        {
            properties["mode"] = new Dictionary<string, object?>
            {
                ["type"] = "string",
                ["enum"] = new[] { "hybrid", "lexical", "semantic" },
                ["description"] = "Search lane. Defaults to hybrid (lexical + semantic RRF) when a model is loaded.",
            };
        }

        string description = _model is null
            ? "Retrieve passages with BM25 and pack the best ones under a character budget in one call, "
                + "returning cited context ([n] passages) and source provenance."
            : "Retrieve passages with hybrid retrieval (BM25 + static-embedding semantic lane by RRF; use mode to query one lane) "
                + "and pack the best ones under a character budget in one call, returning cited context ([n] passages) "
                + "and source provenance.";

        return Tool("context", description, properties, "query");
    }

    private static Dictionary<string, object?> BuildFetchTool() =>
        Tool(
            "fetch",
            "Fetch a document by id: its full text and metadata fields.",
            new Dictionary<string, object?>
            {
                ["id"] = StringProperty("Document id returned by search or similar."),
                ["max_chars"] = IntegerProperty("Optional maximum number of characters to return; omit for the full text.", 1, MaxCharacters),
            },
            "id");

    private static Dictionary<string, object?> BuildSimilarTool() =>
        Tool(
            "similar",
            "Find dense semantic neighbours of a document (by id) or of arbitrary text. Uses the loaded static-embedding model only.",
            new Dictionary<string, object?>
            {
                ["id"] = StringProperty("Document id whose text to embed and whose neighbours to find; the document itself is excluded."),
                ["text"] = StringProperty("Arbitrary text to embed instead of a document id."),
                ["top_k"] = IntegerProperty("Maximum number of neighbours to return.", 1, MaxTopK),
                ["max_chars"] = IntegerProperty("Maximum snippet length in characters.", 1, MaxCharacters),
            });

    private static Dictionary<string, object?> BuildExplainTool() =>
        Tool(
            "explain",
            "Explain why a document matched a query: per-term BM25 contributions, and the lexical/semantic contributions that formed its hybrid rank when a model is loaded.",
            new Dictionary<string, object?>
            {
                ["id"] = StringProperty("Document id to explain."),
                ["query"] = StringProperty("Query text."),
            },
            "id",
            "query");

    private static Dictionary<string, object?> BuildFacetsTool() =>
        Tool(
            "facets",
            "Count metadata field values and numeric facets across the documents matching a lexical query. With no fields argument, facets every metadata field present in the corpus.",
            new Dictionary<string, object?>
            {
                ["query"] = StringProperty("Lexical query text."),
                ["fields"] = StringArrayProperty("Metadata fields to count; defaults to every field carried by the corpus."),
                ["filter"] = StringProperty("Optional FilterString expression over metadata fields."),
                ["where"] = StructuredFilterProperty(),
                ["numeric_facets"] = NumericFacetsProperty(),
                ["parse_query_syntax"] = BooleanProperty("Parse and strictly validate query syntax instead of treating the query as literal text.", false),
            },
            "query");

    private static Dictionary<string, object?> BuildFacetValuesTool() =>
        Tool(
            "facet_values",
            "Search within the values of one metadata facet over the whole match set, returning matching values and counts in the requested order.",
            new Dictionary<string, object?>
            {
                ["query"] = StringProperty("Lexical query text."),
                ["field"] = StringProperty("Facet field to search."),
                ["text"] = StringProperty("Text to match values against; omit to keep every value."),
                ["limit"] = IntegerProperty("Maximum number of values to return.", 1, 1000),
                ["sort"] = new Dictionary<string, object?>
                {
                    ["type"] = "string",
                    ["enum"] = new[] { "alpha", "count" },
                    ["description"] = "Value ordering: alphabetical or by document count descending.",
                },
                ["filter"] = StringProperty("Optional FilterString expression over metadata fields."),
                ["where"] = StructuredFilterProperty(),
                ["parse_query_syntax"] = BooleanProperty("Parse and strictly validate query syntax instead of treating the query as literal text.", false),
            },
            "query",
            "field");

    private static Dictionary<string, object?> StructuredFilterProperty() => new()
    {
        ["type"] = "object",
        ["description"] = "Structured filter tree (QueryFilter JSON: kind is comparison, range, exists, and, or or not).",
    };

    private static Dictionary<string, object?> SortProperty() => new()
    {
        ["type"] = "array",
        ["description"] = "Field sort order; ties break by ordinal document id.",
        ["items"] = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["field"] = StringProperty("Metadata field to sort by."),
                ["direction"] = new Dictionary<string, object?>
                {
                    ["type"] = "string",
                    ["enum"] = new[] { "ascending", "descending" },
                    ["description"] = "Sort direction; defaults to ascending.",
                },
            },
            ["required"] = new[] { "field" },
        },
    };

    private static Dictionary<string, object?> NumericFacetsProperty() => new()
    {
        ["type"] = "array",
        ["description"] = "Numeric facets over metadata fields; each item asks for histogram buckets or explicit boundaries.",
        ["items"] = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object?>
            {
                ["kind"] = new Dictionary<string, object?>
                {
                    ["type"] = "string",
                    ["enum"] = new[] { "histogram", "ranges" },
                },
                ["field"] = StringProperty("Metadata field holding numeric values."),
                ["buckets"] = IntegerProperty("Number of equal-width histogram buckets.", 1, 200),
                ["boundaries"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["items"] = new Dictionary<string, object?> { ["type"] = "number" },
                    ["description"] = "Strictly ascending explicit range boundaries.",
                },
            },
            ["required"] = new[] { "kind", "field" },
        },
    };

    private static Dictionary<string, object?> StringArrayProperty(string description) => new()
    {
        ["type"] = "array",
        ["items"] = new Dictionary<string, object?> { ["type"] = "string" },
        ["description"] = description,
    };

    private static Dictionary<string, object?> BooleanProperty(string description, bool defaultValue) => new()
    {
        ["type"] = "boolean",
        ["default"] = defaultValue,
        ["description"] = description,
    };

    private Dictionary<string, object?> BuildStatsTool() =>
        Tool(
            "stats",
            "Report corpus size, analyzer, available lanes and the loaded model identity.",
            new Dictionary<string, object?>());

    private static Dictionary<string, object?> Tool(
        string name,
        string description,
        Dictionary<string, object?> properties,
        params string[] required)
    {
        var schema = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = properties,
        };

        if (required.Length > 0)
            schema["required"] = required;

        return new Dictionary<string, object?>
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = schema,
        };
    }

    private static Dictionary<string, object?> StringProperty(string description) => new()
    {
        ["type"] = "string",
        ["description"] = description,
    };

    private static Dictionary<string, object?> IntegerProperty(string description, int minimum, int maximum) => new()
    {
        ["type"] = "integer",
        ["minimum"] = minimum,
        ["maximum"] = maximum,
        ["description"] = description,
    };

    private Dictionary<string, object?> CallTool(JsonElement? parameters)
    {
        if (parameters is null)
            throw new McpRpcException(-32602, "Invalid params: missing tool call parameters.");

        JsonElement p = parameters.Value;

        if (!p.TryGetProperty("name", out JsonElement nameElement) || nameElement.ValueKind != JsonValueKind.String)
            throw new McpRpcException(-32602, "Invalid params: missing tool name.");

        string name = nameElement.GetString()!;
        JsonElement? arguments = null;

        if (p.TryGetProperty("arguments", out JsonElement argumentsElement) && argumentsElement.ValueKind != JsonValueKind.Null)
        {
            if (argumentsElement.ValueKind != JsonValueKind.Object)
                throw new McpRpcException(-32602, "Invalid params: 'arguments' must be an object.");

            arguments = argumentsElement;
        }

        long started = Stopwatch.GetTimestamp();

        try
        {
            Dictionary<string, object?> result = name switch
            {
                "search" => CallSearch(arguments),
                "context" => CallContext(arguments),
                "fetch" => CallFetch(arguments),
                "similar" when _model is not null => CallSimilar(arguments),
                "explain" => CallExplain(arguments),
                "facets" => CallFacets(arguments),
                "facet_values" => CallFacetValues(arguments),
                "stats" => CallStats(arguments),
                _ => throw new McpRpcException(
                    -32602,
                    name == "similar"
                        ? "Tool 'similar' requires a model; start the server with --model <checkpoint>."
                        : $"Unknown tool: {name}"),
            };

            bool isError = result.TryGetValue("isError", out object? errorFlag) && errorFlag is true;
            LogToolCall(name, arguments, started, isError, result, isError ? "tool error" : null);
            return result;
        }
        catch (McpRpcException exception)
        {
            LogToolCall(name, arguments, started, isError: true, result: null, exception.Message);
            throw;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            LogToolCall(name, arguments, started, isError: true, result: null, exception.Message);
            throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
        }
        catch (Exception exception)
        {
            if (exception is not McpToolException)
                Console.Error.WriteLine($"lexisharp mcp: tool '{name}' failed: {exception.Message}");

            LogToolCall(name, arguments, started, isError: true, result: null, exception.Message);
            return ToolError(exception.Message);
        }
    }

    private void LogToolCall(
        string name,
        JsonElement? arguments,
        long started,
        bool isError,
        Dictionary<string, object?>? result,
        string? error)
    {
        if (_requestLog is null)
            return;

        double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        int? resultCount = null;

        if (result is not null
            && result.TryGetValue("structuredContent", out object? structured)
            && structured is Dictionary<string, object?> payload)
        {
            if (payload.TryGetValue("count", out object? count) && count is int countValue)
                resultCount = countValue;
            else if (payload.TryGetValue("results", out object? results) && results is IList<object> resultList)
                resultCount = resultList.Count;
            else if (payload.TryGetValue("sources", out object? sources) && sources is IList<object> sourceList)
                resultCount = sourceList.Count;
        }

        var record = new Dictionary<string, object?>
        {
            ["ts"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["tool"] = name,
            ["arguments"] = arguments is JsonElement args ? args : null,
            ["duration_ms"] = Math.Round(elapsedMs, 3),
            ["result_count"] = resultCount,
            ["is_error"] = isError,
        };

        if (error is not null)
            record["error"] = error;

        string line = JsonSerializer.Serialize(record);

        lock (_requestLogLock)
        {
            _requestLog.WriteLine(line);
            _requestLog.Flush();
        }
    }

    private Dictionary<string, object?> CallSearch(JsonElement? arguments)
    {
        var input = new ToolInput(arguments);
        string query = input.RequireString("query");
        int topK = input.OptionalInt("top_k", _defaultTopK, 1, MaxTopK);
        int offset = input.OptionalInt("offset", 0, 0, MaxCharacters);
        int maxChars = input.OptionalInt("max_chars", DefaultSnippetChars, 1, MaxCharacters);
        string mode = ResolveMode(input);
        bool parseSyntax = ResolveParseQuerySyntax(input, query);
        IReadOnlyList<string>? facetFields = input.OptionalStringArray("facets");
        IReadOnlyList<NumericFacetRequest>? numericFacetRequests = ReadNumericFacetRequests(input.OptionalElement("numeric_facets"));
        IReadOnlyList<SortField>? sort = ReadSortFields(input.OptionalElement("sort"));
        FilterExpression? where = ReadStructuredFilter(input.OptionalElement("where"));
        string? filterText = input.OptionalString("filter");
        string? searchAfter = input.OptionalString("search_after");
        string? distinct = input.OptionalString("distinct");
        ValidateKnownFieldNames(sort, distinct, numericFacetRequests);

        if (mode != "lexical"
            && (sort is not null || searchAfter is not null || distinct is not null
                || facetFields is not null || numericFacetRequests is not null))
        {
            throw new McpRpcException(
                -32602,
                "Invalid params: sort, search_after, distinct, facets and numeric_facets are only supported in lexical mode.");
        }

        SearchOptions options = BuildMcpSearchOptions(
            filterText, where, topK, offset, parseSyntax, sort, searchAfter, distinct);

        var entries = new List<(SearchResult Result, IReadOnlyDictionary<string, double>? Contributions)>();
        string usedMode = mode;
        FacetedSearchResult? faceted = null;
        string? nextCursor = null;

        switch (mode)
        {
            case "lexical" when _boostedLexical is not null
                && facetFields is null
                && numericFacetRequests is null
                && sort is null
                && searchAfter is null
                && distinct is null:
                foreach (SearchResult result in _boostedLexical.Search(query, options))
                    entries.Add((result, null));
                break;
            case "lexical":
                var lexicalRun = _lexical.SearchWithNumericFacetsAndCursor(
                    query,
                    options,
                    facetFields,
                    numericFacetRequests,
                    CancellationToken.None);
                faceted = lexicalRun.Result;
                nextCursor = lexicalRun.NextCursor;

                foreach (SearchResult result in faceted.Results)
                    entries.Add((result, null));
                break;
            case "semantic":
                foreach (SearchResult result in _dense!.Search(query, options))
                    entries.Add((result, null));
                break;
            default:
                foreach (DetailedSearchResult detailed in _hybrid!.SearchWithDetails(query, options))
                    entries.Add((detailed.ToSearchResult(), detailed.Contributions));
                break;
        }

        var items = new List<Dictionary<string, object?>>(entries.Count);

        foreach (var (result, contributions) in entries)
        {
            var item = new Dictionary<string, object?>
            {
                ["id"] = result.DocumentId,
                ["score"] = result.Score,
                ["snippet"] = MakeSnippet(result.Document.Text, maxChars, query),
            };

            if (contributions is { Count: > 0 })
                item["contributions"] = contributions;

            if (result.Document.Fields is { Count: > 0 })
                item["fields"] = result.Document.Fields;

            items.Add(item);
        }

        var payload = new Dictionary<string, object?>
        {
            ["query"] = query,
            ["mode"] = usedMode,
            ["top_k"] = topK,
            ["count"] = items.Count,
            ["results"] = items,
        };

        if (offset != 0)
            payload["offset"] = offset;

        if (faceted is not null && facetFields is not null)
            payload["facets"] = SerializeFacetBuckets(faceted.Buckets);

        if (faceted is not null && numericFacetRequests is not null)
            payload["numeric_facets"] = SerializeNumericBuckets(faceted.NumericBuckets);

        if (nextCursor is not null)
            payload["next_cursor"] = nextCursor;

        var text = new StringBuilder();
        text.Append(usedMode).Append(" search for \"").Append(query).Append("\": ")
            .Append(items.Count).Append(" result(s)");

        if (items.Count > 0)
        {
            text.AppendLine();

            for (int i = 0; i < entries.Count; i++)
            {
                var (result, contributions) = entries[i];
                text.Append(i + 1).Append(". ").Append(result.DocumentId)
                    .Append(" [").Append(result.Score.ToString("0.0000", CultureInfo.InvariantCulture)).Append(']');

                if (contributions is { Count: > 0 })
                {
                    text.Append(" (");
                    bool first = true;

                    foreach (var pair in contributions.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    {
                        if (!first)
                            text.Append(", ");

                        text.Append(pair.Key).Append('=')
                            .Append(pair.Value.ToString("0.0000", CultureInfo.InvariantCulture));
                        first = false;
                    }

                    text.Append(')');
                }

                text.Append('\n').Append("   ").Append(MakeSnippet(result.Document.Text, maxChars, query));

                if (i + 1 < entries.Count)
                    text.Append('\n');
            }
        }

        return ToolResult(text.ToString(), payload);
    }

    private Dictionary<string, object?> CallContext(JsonElement? arguments)
    {
        var input = new ToolInput(arguments);
        string query = input.RequireString("query");
        int budget = input.OptionalInt("budget", DefaultContextBudget, 1, MaxCharacters);
        int topK = input.OptionalInt("top_k", _defaultTopK, 1, MaxTopK);
        string mode = ResolveMode(input);
        bool parseSyntax = ResolveParseQuerySyntax(input, query);
        FilterExpression? where = ReadStructuredFilter(input.OptionalElement("where"));
        SearchOptions options = BuildMcpSearchOptions(
            input.OptionalString("filter"), where, topK, 0, parseSyntax);

        IReadOnlyList<SearchResult> hits = mode switch
        {
            "lexical" => (_boostedLexical ?? _lexical).Search(query, options),
            "semantic" => _dense!.Search(query, options),
            _ => _hybrid!.Search(query, options),
        };

        IReadOnlyList<SearchResult> contextHits = _passageEngine is null
            ? hits
            : SelectPassages(query, hits, parseSyntax);

        PackedContext packed = new ContextPacker().Pack(contextHits, new ContextPackOptions(Budget: budget));
        var sources = new List<Dictionary<string, object?>>(packed.Items.Count);

        for (int i = 0; i < packed.Items.Count; i++)
        {
            PackedContextItem item = packed.Items[i];
            var source = new Dictionary<string, object?>
            {
                ["cite"] = i + 1,
                ["id"] = item.DocumentId,
                ["source"] = item.SourceDocumentId,
                ["score"] = item.Score,
            };

            if (item.Start is int start && item.Length is int length)
            {
                source["start"] = start;
                source["length"] = length;
            }

            sources.Add(source);
        }

        string context = RenderContext(packed);

        var payload = new Dictionary<string, object?>
        {
            ["query"] = query,
            ["mode"] = mode,
            ["budget"] = budget,
            ["used_chars"] = packed.TotalCost,
            ["top_k"] = topK,
            ["count"] = packed.Items.Count,
            ["context"] = context,
            ["sources"] = sources,
        };

        string text;

        if (packed.Items.Count > 0)
        {
            text = context;
        }
        else if (hits.Count == 0)
        {
            text = $"No matching passages for \"{query}\" ({mode}).";
        }
        else
        {
            text = $"No passages fit the budget of {budget} characters ({mode}).";
        }

        return ToolResult(text, payload);
    }

    /// <summary>
    /// Dual-level context selection: file-level <paramref name="fileHits"/> decide which files
    /// matter and in what order; passage-level matches supply the cited chunk spans inside them.
    /// </summary>
    private IReadOnlyList<SearchResult> SelectPassages(
        string query,
        IReadOnlyList<SearchResult> fileHits,
        bool parseSyntax)
    {
        if (fileHits.Count == 0)
            return fileHits;

        int passagePool = Math.Clamp(fileHits.Count * 25, 100, 500);
        IReadOnlyList<SearchResult> passageHits = _passageEngine!.Search(
            query,
            new SearchOptions(Limit: passagePool, ParseQuerySyntax: parseSyntax));

        return PassageSelection.Select(fileHits, passageHits, _passagesBySource);
    }

    private static string RenderContext(PackedContext packed)
    {
        if (packed.Items.Count == 0)
            return string.Empty;

        var builder = new StringBuilder();

        for (int i = 0; i < packed.Items.Count; i++)
        {
            PackedContextItem item = packed.Items[i];

            if (i > 0)
                builder.Append("\n\n");

            builder.Append('[').Append(i + 1).Append("] ").Append(item.DocumentId);

            var details = new List<string>(3);

            if (!string.Equals(item.SourceDocumentId, item.DocumentId, StringComparison.Ordinal))
                details.Add("source: " + item.SourceDocumentId);

            if (item.Start is int start && item.Length is int length)
                details.Add($"chars {start}..{start + length}");

            details.Add("score " + item.Score.ToString("0.0000", CultureInfo.InvariantCulture));

            builder.Append(" (").Append(string.Join(", ", details)).Append(")\n").Append(item.Text);
        }

        return builder.ToString();
    }

    private Dictionary<string, object?> CallFetch(JsonElement? arguments)
    {
        var input = new ToolInput(arguments);
        string id = input.RequireString("id");
        int? maxChars = input.OptionalIntOrNull("max_chars", 1, MaxCharacters);

        if (!_documentById.TryGetValue(id, out SearchDocument? document))
            throw new McpToolException($"Document not found: {id}");

        string text = document.Text;
        bool truncated = false;

        if (maxChars is int limit && text.Length > limit)
        {
            text = TruncateText(text, limit);
            truncated = true;
        }

        var payload = new Dictionary<string, object?>
        {
            ["id"] = document.Id,
            ["text"] = text,
            ["truncated"] = truncated,
        };

        if (document.Category is not null)
            payload["category"] = document.Category;

        if (document.Fields is { Count: > 0 })
            payload["fields"] = document.Fields;

        if (document.TextFields is { Count: > 0 })
            payload["text_fields"] = document.TextFields;

        return ToolResult(text, payload);
    }

    private Dictionary<string, object?> CallSimilar(JsonElement? arguments)
    {
        var input = new ToolInput(arguments);
        string? id = input.OptionalString("id");
        string? text = input.OptionalString("text");

        if (id is null && text is null)
            throw new McpRpcException(-32602, "Invalid params: provide 'id' or 'text'.");

        if (id is not null && text is not null)
            throw new McpRpcException(-32602, "Invalid params: provide either 'id' or 'text', not both.");

        int topK = input.OptionalInt("top_k", _defaultTopK, 1, MaxTopK);
        int maxChars = input.OptionalInt("max_chars", DefaultSnippetChars, 1, MaxCharacters);
        string sourceText;
        IReadOnlySet<string>? excluded = null;

        if (id is not null)
        {
            if (!_documentById.TryGetValue(id, out SearchDocument? document))
                throw new McpToolException($"Document not found: {id}");

            sourceText = document.Text;
            excluded = new HashSet<string>(StringComparer.Ordinal) { id };
        }
        else
        {
            sourceText = text!;
        }

        var options = new SearchOptions(Limit: topK, ExcludedDocumentIds: excluded, ParseQuerySyntax: false);
        IReadOnlyList<SearchResult> results = _dense!.Search(sourceText, options);
        var items = new List<Dictionary<string, object?>>(results.Count);

        foreach (SearchResult result in results)
        {
            items.Add(new Dictionary<string, object?>
            {
                ["id"] = result.DocumentId,
                ["score"] = result.Score,
                ["snippet"] = MakeSnippet(result.Document.Text, maxChars, sourceText),
            });
        }

        var payload = new Dictionary<string, object?>
        {
            ["mode"] = "semantic",
            ["top_k"] = topK,
            ["count"] = items.Count,
            ["results"] = items,
        };

        if (id is not null)
            payload["source_id"] = id;
        else
            payload["text"] = sourceText;

        var summary = new StringBuilder();
        summary.Append("Similar documents (").Append(items.Count).Append(" result(s))");

        if (items.Count > 0)
        {
            summary.AppendLine();

            for (int i = 0; i < results.Count; i++)
            {
                SearchResult result = results[i];
                summary.Append(i + 1).Append(". ").Append(result.DocumentId)
                    .Append(" [").Append(result.Score.ToString("0.0000", CultureInfo.InvariantCulture)).Append("]\n")
                    .Append("   ").Append(MakeSnippet(result.Document.Text, maxChars, sourceText));

                if (i + 1 < results.Count)
                    summary.Append('\n');
            }
        }

        return ToolResult(summary.ToString(), payload);
    }

    private Dictionary<string, object?> CallExplain(JsonElement? arguments)
    {
        var input = new ToolInput(arguments);
        string id = input.RequireString("id");
        string query = input.RequireString("query");

        if (!_documentById.ContainsKey(id))
            throw new McpToolException($"Document not found: {id}");

        ScoreExplanation? lexicalExplanation = null;
        string? lexicalError = null;

        try
        {
            lexicalExplanation = ((IExplainableSearchEngine)_lexical).Explain(id, query);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            lexicalError = exception.Message;
        }

        Dictionary<string, double>? contributions = null;

        if (_hybrid is not null)
        {
            var options = new SearchOptions(Limit: Math.Max(1, _fileDocuments.Count), ParseQuerySyntax: false);

            foreach (DetailedSearchResult detailed in _hybrid.SearchWithDetails(query, options))
            {
                if (string.Equals(detailed.DocumentId, id, StringComparison.Ordinal))
                {
                    contributions = new Dictionary<string, double>(detailed.Contributions, StringComparer.Ordinal);
                    break;
                }
            }
        }

        var payload = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["query"] = query,
        };

        if (lexicalExplanation is not null)
            payload["lexical"] = SerializeExplanation(lexicalExplanation);
        else if (lexicalError is not null)
            payload["lexical_error"] = lexicalError;

        if (contributions is not null)
            payload["contributions"] = contributions;

        var text = new StringBuilder();
        text.Append("Explanation for ").Append(id).Append(" on query \"").Append(query).Append("\"");

        if (lexicalExplanation is not null)
        {
            text.Append('\n').Append("Lexical ").Append(lexicalExplanation.Algorithm)
                .Append(" total ").Append(lexicalExplanation.TotalScore.ToString("0.0000", CultureInfo.InvariantCulture))
                .Append("; document length ").Append(lexicalExplanation.DocumentLength)
                .Append(" (average ").Append(lexicalExplanation.AverageDocumentLength.ToString("0.0000", CultureInfo.InvariantCulture)).Append(')');

            foreach (TermContribution term in lexicalExplanation.Terms)
            {
                text.Append('\n').Append("  ").Append(term.Term)
                    .Append(": tf=").Append(term.TermFrequency.ToString("0.###", CultureInfo.InvariantCulture))
                    .Append(", df=").Append(term.DocumentFrequency.ToString("0.###", CultureInfo.InvariantCulture))
                    .Append(", score=").Append(term.Score.ToString("0.0000", CultureInfo.InvariantCulture));
            }
        }
        else if (lexicalError is not null)
        {
            text.Append('\n').Append("Lexical explanation unavailable: ").Append(lexicalError);
        }
        else
        {
            text.Append('\n').Append("No lexical explanation available for this document and query.");
        }

        if (contributions is not null)
        {
            foreach (var pair in contributions.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                text.Append('\n').Append("Contribution ").Append(pair.Key).Append(": ")
                    .Append(pair.Value.ToString("0.000000", CultureInfo.InvariantCulture));
            }
        }

        return ToolResult(text.ToString(), payload);
    }

    private static Dictionary<string, object?> SerializeExplanation(ScoreExplanation explanation)
    {
        var terms = new List<Dictionary<string, object?>>(explanation.Terms.Count);

        foreach (TermContribution term in explanation.Terms)
        {
            var item = new Dictionary<string, object?>
            {
                ["term"] = term.Term,
                ["term_frequency"] = term.TermFrequency,
                ["document_frequency"] = term.DocumentFrequency,
                ["inverse_document_frequency"] = term.InverseDocumentFrequency,
                ["score"] = term.Score,
            };

            if (term.Lane is not null)
                item["lane"] = term.Lane;

            terms.Add(item);
        }

        return new Dictionary<string, object?>
        {
            ["document_id"] = explanation.DocumentId,
            ["algorithm"] = explanation.Algorithm,
            ["total_score"] = explanation.TotalScore,
            ["document_length"] = explanation.DocumentLength,
            ["average_document_length"] = explanation.AverageDocumentLength,
            ["length_ratio"] = explanation.LengthRatio,
            ["length_normalization"] = explanation.LengthNormalization,
            ["terms"] = terms,
            ["parameters"] = explanation.Parameters,
        };
    }

    private Dictionary<string, object?> CallFacets(JsonElement? arguments)
    {
        var input = new ToolInput(arguments);
        string query = input.RequireString("query");
        bool parseSyntax = ResolveParseQuerySyntax(input, query);
        IReadOnlyList<string>? requestedFields = input.OptionalStringArray("fields");
        IReadOnlyList<NumericFacetRequest>? numericRequests = ReadNumericFacetRequests(input.OptionalElement("numeric_facets"));
        IReadOnlyList<string> knownFields = KnownFacetFieldNames();
        IReadOnlyList<string> fields;

        if (requestedFields is not null)
        {
            foreach (string requested in requestedFields)
            {
                if (!knownFields.Contains(requested, StringComparer.Ordinal))
                {
                    throw new McpRpcException(
                        -32602,
                        $"Invalid params: unknown facet field '{requested}'. Known fields: {FormatKnownFacetFields(knownFields)}.");
                }
            }

            fields = requestedFields;
        }
        else
        {
            fields = knownFields;
        }

        SearchOptions options = BuildMcpSearchOptions(
            input.OptionalString("filter"),
            ReadStructuredFilter(input.OptionalElement("where")),
            limit: 1,
            offset: 0,
            parseSyntax);

        FacetedSearchResult faceted = _lexical.SearchWithNumericFacets(
            query,
            options,
            fields,
            numericRequests);
        var buckets = SerializeFacetBuckets(faceted.Buckets);
        var text = new StringBuilder();
        text.Append("Facets for \"").Append(query).Append("\":");

        foreach (FacetBucket bucket in faceted.Buckets)
        {
            text.Append('\n').Append(bucket.Field).Append(':');

            if (bucket.Values.Count == 0)
            {
                text.Append(" (no values)");
            }
            else
            {
                for (int i = 0; i < bucket.Values.Count; i++)
                {
                    FacetValue value = bucket.Values[i];
                    text.Append(i == 0 ? " " : ", ").Append(value.Value).Append(" (").Append(value.Count).Append(')');
                }
            }
        }

        if (faceted.Buckets.Count == 0)
            text.Append(" (no metadata fields)");

        var payload = new Dictionary<string, object?>
        {
            ["query"] = query,
            ["facets"] = buckets,
        };

        if (numericRequests is not null)
        {
            payload["numeric_facets"] = SerializeNumericBuckets(faceted.NumericBuckets);

            foreach (NumericFacetBucket bucket in faceted.NumericBuckets)
            {
                text.Append('\n').Append(bucket.Field).Append(" (numeric): ");
                text.Append(bucket.Min?.ToString("0.###", CultureInfo.InvariantCulture) ?? "n/a")
                    .Append(" .. ")
                    .Append(bucket.Max?.ToString("0.###", CultureInfo.InvariantCulture) ?? "n/a");

                for (int i = 0; i < bucket.Ranges.Count; i++)
                {
                    NumericFacetRange range = bucket.Ranges[i];
                    text.Append(i == 0 ? " {" : ", {").Append(range.From.ToString("0.###", CultureInfo.InvariantCulture))
                        .Append("..").Append(range.To.ToString("0.###", CultureInfo.InvariantCulture))
                        .Append("}=").Append(range.Count);
                }
            }
        }

        return ToolResult(text.ToString(), payload);
    }

    private Dictionary<string, object?> CallFacetValues(JsonElement? arguments)
    {
        var input = new ToolInput(arguments);
        string query = input.RequireString("query");
        string field = input.RequireString("field");
        string? text = input.OptionalString("text");
        int limit = input.OptionalInt("limit", FacetValueSearch.DefaultLimit, 1, 1000);
        string sortText = input.OptionalString("sort") ?? "alpha";
        FacetSort sortBy = sortText switch
        {
            "alpha" => FacetSort.Alpha,
            "count" => FacetSort.Count,
            _ => throw new McpRpcException(-32602, "Invalid params: 'sort' must be 'alpha' or 'count'."),
        };
        bool parseSyntax = ResolveParseQuerySyntax(input, query);
        SearchOptions options = BuildMcpSearchOptions(
            input.OptionalString("filter"),
            ReadStructuredFilter(input.OptionalElement("where")),
            limit: 1,
            offset: 0,
            parseSyntax);

        IReadOnlyList<string> knownFields = KnownFacetFieldNames();
        if (!knownFields.Contains(field, StringComparer.Ordinal))
        {
            throw new McpRpcException(
                -32602,
                $"Invalid params: unknown facet field '{field}'. Known fields: {FormatKnownFacetFields(knownFields)}.");
        }

        FacetValueSearchResult page = ((IFacetedSearchEngine)_lexical).SearchFacetValuesPage(
            query,
            field,
            text,
            limit,
            sortBy,
            options);
        var values = new List<Dictionary<string, object?>>(page.Values.Count);
        var summary = new StringBuilder();
        summary.Append("Facet values for \"").Append(query).Append("\" on ").Append(field).Append(':');

        if (page.Values.Count == 0)
        {
            summary.Append(" (none)");
        }
        else
        {
            for (int i = 0; i < page.Values.Count; i++)
            {
                FacetValue value = page.Values[i];
                values.Add(new Dictionary<string, object?>
                {
                    ["value"] = value.Value,
                    ["count"] = value.Count,
                });

                summary.Append(i == 0 ? " " : ", ").Append(value.Value).Append(" (").Append(value.Count).Append(')');
            }
        }

        var payload = new Dictionary<string, object?>
        {
            ["query"] = query,
            ["field"] = field,
            ["sort"] = sortText,
            ["limit"] = limit,
            ["values"] = values,
            ["total_matched"] = page.TotalMatched,
            ["total_values"] = page.TotalValues,
            ["has_more"] = page.HasMore,
        };

        if (text is not null)
            payload["text"] = text;

        return ToolResult(summary.ToString(), payload);
    }

    private static List<Dictionary<string, object?>> SerializeFacetBuckets(IReadOnlyList<FacetBucket> buckets)
    {
        var result = new List<Dictionary<string, object?>>(buckets.Count);

        foreach (FacetBucket bucket in buckets)
        {
            var values = new List<Dictionary<string, object?>>(bucket.Values.Count);

            foreach (FacetValue value in bucket.Values)
            {
                values.Add(new Dictionary<string, object?>
                {
                    ["value"] = value.Value,
                    ["count"] = value.Count,
                });
            }

            result.Add(new Dictionary<string, object?>
            {
                ["field"] = bucket.Field,
                ["distinct_count"] = bucket.DistinctCount,
                ["values"] = values,
            });
        }

        return result;
    }

    private IReadOnlyList<string> KnownFacetFieldNames()
    {
        var inferred = new SortedSet<string>(StringComparer.Ordinal);

        foreach (SearchDocument document in _fileDocuments.Values)
        {
            if (document.Fields is null)
                continue;

            foreach (string field in document.Fields.Keys)
                inferred.Add(field);
        }

        return inferred.ToList();
    }

    private static string FormatKnownFacetFields(IReadOnlyList<string> fields) =>
        fields.Count == 0 ? "(none)" : string.Join(", ", fields);

    private void ValidateKnownFieldNames(
        IReadOnlyList<SortField>? sort,
        string? distinct,
        IReadOnlyList<NumericFacetRequest>? numericFacets = null)
    {
        if (sort is null && distinct is null && numericFacets is null)
            return;

        IReadOnlyList<string> knownFields = KnownFacetFieldNames();

        if (distinct is not null && !knownFields.Contains(distinct, StringComparer.Ordinal))
        {
            throw new McpRpcException(
                -32602,
                $"Invalid params: unknown distinct field '{distinct}'. Known fields: {FormatKnownFacetFields(knownFields)}.");
        }

        if (sort is not null)
        {
            foreach (SortField field in sort)
            {
                if (!knownFields.Contains(field.Field, StringComparer.Ordinal))
                {
                    throw new McpRpcException(
                        -32602,
                        $"Invalid params: unknown sort field '{field.Field}'. Known fields: {FormatKnownFacetFields(knownFields)}.");
                }
            }
        }

        if (numericFacets is null)
            return;

        foreach (NumericFacetRequest request in numericFacets)
        {
            if (!knownFields.Contains(request.Field, StringComparer.Ordinal))
            {
                throw new McpRpcException(
                    -32602,
                    $"Invalid params: unknown numeric facet field '{request.Field}'. Known fields: {FormatKnownFacetFields(knownFields)}.");
            }
        }
    }

    private static List<Dictionary<string, object?>> SerializeNumericBuckets(IReadOnlyList<NumericFacetBucket> buckets)
    {
        var result = new List<Dictionary<string, object?>>(buckets.Count);

        foreach (NumericFacetBucket bucket in buckets)
        {
            var ranges = new List<Dictionary<string, object?>>(bucket.Ranges.Count);

            foreach (NumericFacetRange range in bucket.Ranges)
            {
                ranges.Add(new Dictionary<string, object?>
                {
                    ["from"] = range.From,
                    ["to"] = range.To,
                    ["count"] = range.Count,
                    ["upper_inclusive"] = range.UpperInclusive,
                });
            }

            var item = new Dictionary<string, object?>
            {
                ["field"] = bucket.Field,
                ["ranges"] = ranges,
                ["unparseable_count"] = bucket.UnparseableCount,
            };

            if (bucket.Min is double min)
                item["min"] = min;

            if (bucket.Max is double max)
                item["max"] = max;

            result.Add(item);
        }

        return result;
    }

    private static SearchOptions BuildMcpSearchOptions(
        string? filterText,
        FilterExpression? where,
        int limit,
        int offset,
        bool parseSyntax,
        IReadOnlyList<SortField>? sort = null,
        string? searchAfter = null,
        string? distinct = null)
    {
        try
        {
            if (searchAfter is not null && (sort is null || sort.Count == 0))
            {
                throw new McpRpcException(
                    -32602,
                    "Invalid params: 'search_after' requires 'sort' with at least one field.");
            }

            FilterExpression? filter = string.IsNullOrWhiteSpace(filterText)
                ? null
                : FilterString.Parse(filterText);

            if (where is not null)
                filter = filter is null ? where : FilterExpression.And(filter, where);

            return new SearchOptions(Limit: limit, Offset: offset, ParseQuerySyntax: parseSyntax)
            {
                Filter = filter,
                Sort = sort,
                SearchAfter = searchAfter,
                Distinct = distinct,
            };
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
        }
    }

    private static IReadOnlyList<NumericFacetRequest>? ReadNumericFacetRequests(JsonElement? element)
    {
        try
        {
            return McpJson.ReadNumericFacetRequests(element);
        }
        catch (ArgumentException exception)
        {
            throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
        }
    }

    private static FilterExpression? ReadStructuredFilter(JsonElement? element)
    {
        if (element is null)
            return null;

        try
        {
            return McpJson.ReadFilter(element.Value);
        }
        catch (ArgumentException exception)
        {
            throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
        }
    }

    private static IReadOnlyList<SortField>? ReadSortFields(JsonElement? element)
    {
        try
        {
            return McpJson.ReadSortFields(element);
        }
        catch (ArgumentException exception)
        {
            throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
        }
    }

    private bool ResolveParseQuerySyntax(ToolInput input, string query)
    {
        bool parse = input.OptionalBool("parse_query_syntax", false);

        if (!parse)
            return false;

        try
        {
            _ = QueryParser.ParseStrict(query, _tokenizer);
        }
        catch (QueryParseException exception)
        {
            throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
        }

        return true;
    }

    private Dictionary<string, object?> CallStats(JsonElement? arguments)
    {
        _ = arguments;
        var payload = new Dictionary<string, object?>
        {
            ["documents"] = _fileDocuments.Count,
            ["analyzer"] = _analyzerName,
            ["default_top_k"] = _defaultTopK,
            ["has_model"] = _model is not null,
        };

        var text = new StringBuilder();
        text.Append(_fileDocuments.Count).Append(" document(s), analyzer ").Append(_analyzerName);

        if (_model is { } model)
        {
            payload["model"] = new Dictionary<string, object?>
            {
                ["name"] = model.Name,
                ["dimension"] = model.Dimension,
                ["normalize"] = model.Normalize,
                ["max_length"] = model.MaxLength,
                ["vocabulary_size"] = model.VocabularySize,
                ["embedded_token_count"] = model.EmbeddedTokenCount,
                ["embedding_signature"] = model.EmbeddingSignature,
            };

            text.Append("; semantic model ").Append(model.Name)
                .Append(" (").Append(model.Dimension).Append("D, normalize=")
                .Append(model.Normalize ? "true" : "false").Append(')');
        }
        else
        {
            text.Append("; lexical only (no model loaded)");
        }

        return ToolResult(text.ToString(), payload);
    }

    private string ResolveMode(ToolInput input)
    {
        string? requested = input.OptionalString("mode");

        if (_model is null)
        {
            if (requested is not null)
                throw new McpRpcException(-32602, "Invalid params: 'mode' requires a model; start the server with --model <checkpoint>.");

            return "lexical";
        }

        if (requested is null)
            return "hybrid";

        if (requested is not ("hybrid" or "lexical" or "semantic"))
            throw new McpRpcException(-32602, "Invalid params: 'mode' must be one of 'hybrid', 'lexical' or 'semantic'.");

        return requested;
    }

    private static string MakeSnippet(string text, int maxChars, string? query = null)
    {
        int start = query is null ? 0 : FindSnippetStart(text, query, maxChars);

        if (start <= 0 || maxChars <= 1)
            return MakeSnippetCore(text, maxChars);

        return "…" + MakeSnippetCore(text[start..], maxChars - 1);
    }

    /// <summary>
    /// Chooses a window around the longest query token found in the text, snapped forward to a
    /// word boundary so the snippet starts around the match instead of at the top of the file.
    /// </summary>
    private static int FindSnippetStart(string text, string query, int maxChars)
    {
        if (maxChars < 8 || text.Length <= maxChars)
            return 0;

        int bestIndex = -1;
        int bestLength = 0;

        for (int i = 0; i < query.Length;)
        {
            if (!char.IsLetterOrDigit(query[i]) && query[i] != '_')
            {
                i++;
                continue;
            }

            int tokenStart = i;
            while (i < query.Length && (char.IsLetterOrDigit(query[i]) || query[i] == '_'))
                i++;

            int tokenLength = i - tokenStart;
            if (tokenLength < 2)
                continue;

            int match = text.IndexOf(query.AsSpan(tokenStart, tokenLength), StringComparison.OrdinalIgnoreCase);
            if (match < 0)
                continue;

            if (tokenLength > bestLength || (tokenLength == bestLength && (bestIndex < 0 || match < bestIndex)))
            {
                bestIndex = match;
                bestLength = tokenLength;
            }
        }

        if (bestIndex < 0 || bestIndex <= maxChars / 2)
            return 0;

        int start = bestIndex - maxChars / 3;

        if (start <= 0)
            return 0;

        if (!char.IsWhiteSpace(text[start - 1]) && !char.IsWhiteSpace(text[start]))
        {
            while (start < bestIndex && !char.IsWhiteSpace(text[start]))
                start++;
        }

        while (start < text.Length && char.IsWhiteSpace(text[start]))
            start++;

        return start < text.Length ? start : 0;
    }

    private static string MakeSnippetCore(string text, int maxChars)
    {
        var builder = new StringBuilder(Math.Min(maxChars + 1, text.Length + 1));
        bool pendingSpace = false;
        bool truncated = false;

        foreach (Rune rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (builder.Length > 0)
                    pendingSpace = true;

                continue;
            }

            if (pendingSpace)
            {
                if (builder.Length + 1 > maxChars)
                {
                    truncated = true;
                    break;
                }

                builder.Append(' ');
                pendingSpace = false;
            }

            int width = rune.Utf16SequenceLength;

            if (builder.Length + width > maxChars)
            {
                truncated = true;
                break;
            }

            builder.Append(rune.ToString());
        }

        if (truncated)
        {
            if (builder.Length >= maxChars)
            {
                if (builder.Length >= 2
                    && char.IsLowSurrogate(builder[^1])
                    && char.IsHighSurrogate(builder[^2]))
                {
                    builder.Length -= 2;
                }
                else
                {
                    builder.Length -= 1;
                }
            }

            builder.Append('…');
        }

        return builder.ToString();
    }

    private static string TruncateText(string text, int maxChars)
    {
        var builder = new StringBuilder(maxChars);

        foreach (Rune rune in text.EnumerateRunes())
        {
            int width = rune.Utf16SequenceLength;

            if (builder.Length + width > maxChars)
                break;

            builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    private static Dictionary<string, object?> ToolResult(string text, Dictionary<string, object?> payload) => new()
    {
        ["content"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = text,
            },
        },
        ["structuredContent"] = payload,
        ["isError"] = false,
    };

    private static Dictionary<string, object?> ToolError(string message) => new()
    {
        ["content"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = "Error: " + message,
            },
        },
        ["isError"] = true,
    };

    private static Dictionary<string, object?> ErrorResponse(JsonElement? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new Dictionary<string, object?>
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    private sealed class ToolInput
    {
        private readonly JsonElement? _arguments;

        public ToolInput(JsonElement? arguments)
        {
            _arguments = arguments;
        }

        public string RequireString(string name)
        {
            if (!TryGetValue(name, out JsonElement value))
                throw new McpRpcException(-32602, $"Invalid params: missing required argument '{name}'.");

            if (value.ValueKind != JsonValueKind.String)
                throw new McpRpcException(-32602, $"Invalid params: argument '{name}' must be a string.");

            string text = value.GetString()!;

            if (string.IsNullOrWhiteSpace(text))
                throw new McpRpcException(-32602, $"Invalid params: argument '{name}' must be a non-empty string.");

            return text;
        }

        public string? OptionalString(string name)
        {
            if (!TryGetValue(name, out JsonElement value))
                return null;

            if (value.ValueKind != JsonValueKind.String)
                throw new McpRpcException(-32602, $"Invalid params: argument '{name}' must be a string.");

            string text = value.GetString()!;

            if (string.IsNullOrWhiteSpace(text))
                throw new McpRpcException(-32602, $"Invalid params: argument '{name}' must be a non-empty string.");

            return text;
        }

        public bool OptionalBool(string name, bool defaultValue)
        {
            if (!TryGetValue(name, out JsonElement element))
                return defaultValue;

            if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new McpRpcException(-32602, $"Invalid params: argument '{name}' must be a boolean.");

            return element.GetBoolean();
        }

        public JsonElement? OptionalElement(string name)
        {
            if (!TryGetValue(name, out JsonElement element))
                return null;

            return element;
        }

        public int OptionalInt(string name, int defaultValue, int minimum, int maximum)
        {
            int? value = OptionalIntOrNull(name, minimum, maximum);
            return value ?? defaultValue;
        }

        public int? OptionalIntOrNull(string name, int minimum, int maximum)
        {
            if (!TryGetValue(name, out JsonElement element))
                return null;

            if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int value))
                throw new McpRpcException(-32602, $"Invalid params: argument '{name}' must be an integer.");

            if (value < minimum || value > maximum)
            {
                throw new McpRpcException(
                    -32602,
                    $"Invalid params: argument '{name}' must be between {minimum} and {maximum}.");
            }

            return value;
        }

        public IReadOnlyList<string>? OptionalStringArray(string name)
        {
            if (!TryGetValue(name, out JsonElement element))
                return null;

            if (element.ValueKind != JsonValueKind.Array)
                throw new McpRpcException(-32602, $"Invalid params: argument '{name}' must be an array of strings.");

            var values = new List<string>(element.GetArrayLength());
            int index = 0;

            foreach (JsonElement item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    throw new McpRpcException(
                        -32602,
                        $"Invalid params: argument '{name}' must contain non-empty strings (item {index}).");
                }

                values.Add(item.GetString()!);
                index++;
            }

            return values;
        }

        private bool TryGetValue(string name, out JsonElement value)
        {
            if (_arguments is JsonElement arguments
                && arguments.TryGetProperty(name, out JsonElement found)
                && found.ValueKind != JsonValueKind.Null)
            {
                value = found;
                return true;
            }

            value = default;
            return false;
        }
    }

    private sealed class McpRpcException : Exception
    {
        public McpRpcException(int code, string message)
            : base(message)
        {
            Code = code;
        }

        public int Code { get; }
    }

    private sealed class McpToolException : Exception
    {
        public McpToolException(string message)
            : base(message)
        {
        }
    }
}
