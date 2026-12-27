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

    private readonly IReadOnlyList<SearchDocument> _documents;
    private readonly Dictionary<string, SearchDocument> _documentById;
    private readonly string _analyzerName;
    private readonly int _defaultTopK;
    private readonly ITokenizer _tokenizer;
    private readonly RankedTextSearchEngine _lexical;
    private readonly InMemoryVectorSearchEngine? _dense;
    private readonly HybridTextSearchEngine? _hybrid;
    private readonly StaticEmbeddingModel? _model;

    /// <summary>Builds the engines over <paramref name="documents"/>.</summary>
    /// <param name="documents">Corpus documents.</param>
    /// <param name="tokenizer">Tokenizer used by the lexical engine.</param>
    /// <param name="analyzerName">Analyzer name reported by <c>stats</c>.</param>
    /// <param name="model">Optional embeddings producer; when present adds the semantic lane.</param>
    /// <param name="defaultTopK">Default result count when a tool call omits <c>top_k</c>.</param>
    public McpServer(
        IReadOnlyList<SearchDocument> documents,
        Tokenizer tokenizer,
        string analyzerName = "default",
        StaticEmbeddingModel? model = null,
        int defaultTopK = 10)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(tokenizer);

        if (defaultTopK < 1 || defaultTopK > MaxTopK)
            throw new ArgumentOutOfRangeException(nameof(defaultTopK), defaultTopK, $"defaultTopK must be between 1 and {MaxTopK}.");

        _documents = documents.ToList();
        _analyzerName = analyzerName;
        _defaultTopK = defaultTopK;
        _model = model;

        _documentById = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);

        foreach (SearchDocument document in _documents)
            _documentById[document.Id] = document;

        var index = new InMemoryTextIndex(tokenizer);
        index.Index(_documents);
        _tokenizer = tokenizer;
        _lexical = new RankedTextSearchEngine(index, new Bm25Scorer(), tokenizer);

        if (model is not null)
        {
            _dense = new InMemoryVectorSearchEngine(model);
            _dense.Index(_documents);
            _hybrid = new HybridTextSearchEngine(
                new ITextSearchEngine[] { _lexical, _dense },
                new ReciprocalRankFusionMerger(),
                sourceNames: new[] { "lexical", "semantic" });
        }
    }

    /// <summary>Whether a semantic model was supplied and the semantic tools are available.</summary>
    public bool HasModel => _model is not null;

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
                object result = HandleRequest(method, root);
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

        try
        {
            return name switch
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
        }
        catch (McpRpcException)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (exception is not McpToolException)
                Console.Error.WriteLine($"lexisharp mcp: tool '{name}' failed: {exception.Message}");

            return ToolError(exception.Message);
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
        IReadOnlyList<NumericFacetSpec>? numericFacetSpecs = ReadNumericFacetSpecs(input.OptionalElement("numeric_facets"));
        IReadOnlyList<SortField>? sort = ReadSortFields(input.OptionalElement("sort"));
        QueryFilter? where = ReadStructuredFilter(input.OptionalElement("where"));
        string? filterText = input.OptionalString("filter");
        string? searchAfter = input.OptionalString("search_after");
        string? distinct = input.OptionalString("distinct");

        if (mode != "lexical"
            && (sort is not null || searchAfter is not null || distinct is not null
                || facetFields is not null || numericFacetSpecs is not null))
        {
            throw new McpRpcException(
                -32602,
                "Invalid params: sort, search_after, distinct, facets and numeric_facets are only supported in lexical mode.");
        }

        var request = new QueryRequest
        {
            Query = query,
            Filter = filterText,
            Where = where,
            Sort = sort,
            SearchAfter = searchAfter,
            Distinct = distinct,
            Limit = topK,
            Offset = offset,
            ParseQuerySyntax = parseSyntax,
        };

        SearchOptions options;

        try
        {
            options = request.ToSearchOptions();
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
        }

        var entries = new List<(SearchResult Result, IReadOnlyDictionary<string, double>? Contributions)>();
        string usedMode = mode;
        FacetedSearchResult? faceted = null;
        string? nextCursor = null;

        switch (mode)
        {
            case "lexical":
                var lexicalRun = _lexical.SearchWithNumericFacetsAndCursor(
                    query,
                    options,
                    facetFields,
                    ToNumericRequests(numericFacetSpecs),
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
                ["snippet"] = MakeSnippet(result.Document.Text, maxChars),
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

        if (faceted is not null && numericFacetSpecs is not null)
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

                text.Append('\n').Append("   ").Append(MakeSnippet(result.Document.Text, maxChars));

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

        var options = new SearchOptions(Limit: topK, ParseQuerySyntax: false);
        IReadOnlyList<SearchResult> hits = mode switch
        {
            "lexical" => _lexical.Search(query, options),
            "semantic" => _dense!.Search(query, options),
            _ => _hybrid!.Search(query, options),
        };

        PackedContext packed = new ContextPacker().Pack(hits, new ContextPackOptions(Budget: budget));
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
                ["snippet"] = MakeSnippet(result.Document.Text, maxChars),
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
                    .Append("   ").Append(MakeSnippet(result.Document.Text, maxChars));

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
            var options = new SearchOptions(Limit: Math.Max(1, _documents.Count), ParseQuerySyntax: false);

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
        IReadOnlyList<NumericFacetSpec>? numericSpecs = ReadNumericFacetSpecs(input.OptionalElement("numeric_facets"));
        IReadOnlyList<string> fields;

        if (requestedFields is not null)
        {
            fields = requestedFields;
        }
        else
        {
            var inferred = new SortedSet<string>(StringComparer.Ordinal);

            foreach (SearchDocument document in _documents)
            {
                if (document.Fields is null)
                    continue;

                foreach (string field in document.Fields.Keys)
                    inferred.Add(field);
            }

            fields = inferred.ToList();
        }

        var request = new QueryRequest
        {
            Query = query,
            Filter = input.OptionalString("filter"),
            Where = ReadStructuredFilter(input.OptionalElement("where")),
            Limit = 1,
            ParseQuerySyntax = parseSyntax,
        };

        SearchOptions options;

        try
        {
            options = request.ToSearchOptions();
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
        }

        FacetedSearchResult faceted = _lexical.SearchWithNumericFacets(
            query,
            options,
            fields,
            ToNumericRequests(numericSpecs));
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

        if (numericSpecs is not null)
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
        var request = new QueryRequest
        {
            Query = query,
            Filter = input.OptionalString("filter"),
            Where = ReadStructuredFilter(input.OptionalElement("where")),
            Limit = 1,
            ParseQuerySyntax = parseSyntax,
        };

        SearchOptions options;

        try
        {
            options = request.ToSearchOptions();
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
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

    private static IReadOnlyList<NumericFacetRequest>? ToNumericRequests(IReadOnlyList<NumericFacetSpec>? specs)
    {
        if (specs is null)
            return null;

        var requests = new List<NumericFacetRequest>(specs.Count);

        foreach (NumericFacetSpec spec in specs)
        {
            try
            {
                requests.Add(spec.ToRequest());
            }
            catch (ArgumentException exception)
            {
                throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
            }
        }

        return requests;
    }

    private static IReadOnlyList<NumericFacetSpec>? ReadNumericFacetSpecs(JsonElement? element)
    {
        if (element is null)
            return null;

        try
        {
            return QueryJson.Read($"{{\"v\":1,\"numericFacets\":{element.Value.GetRawText()}}}").NumericFacets;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
        }
    }

    private static QueryFilter? ReadStructuredFilter(JsonElement? element)
    {
        if (element is null)
            return null;

        try
        {
            return QueryJson.Read($"{{\"v\":1,\"where\":{element.Value.GetRawText()}}}").Where;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new McpRpcException(-32602, "Invalid params: " + exception.Message);
        }
    }

    private static IReadOnlyList<SortField>? ReadSortFields(JsonElement? element)
    {
        if (element is null)
            return null;

        try
        {
            return QueryJson.Read($"{{\"v\":1,\"sort\":{element.Value.GetRawText()}}}").Sort;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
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
            ["documents"] = _documents.Count,
            ["analyzer"] = _analyzerName,
            ["default_top_k"] = _defaultTopK,
            ["has_model"] = _model is not null,
        };

        var text = new StringBuilder();
        text.Append(_documents.Count).Append(" document(s), analyzer ").Append(_analyzerName);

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

    private static string MakeSnippet(string text, int maxChars)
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
