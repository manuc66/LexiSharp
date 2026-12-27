using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LexiSharp.Core;

/// <summary>
/// A search request as data: the raw query text, an optional filter string, paging and query-syntax
/// flags. Use <see cref="QueryJson"/> to read or write its canonical JSON form.
/// </summary>
/// <remarks>
/// <see cref="Query"/> is the same query language accepted by <c>ITextSearchEngine.Search</c>.
/// <see cref="Filter"/> is a <see cref="FilterString"/> expression. Both are optional; an empty
/// request matches every document under the engine's default options.
/// </remarks>
public sealed record QueryRequest
{
    /// <summary>The JSON format version written and read by <see cref="QueryJson"/>.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Format version. Must be <see cref="CurrentVersion"/>.</summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Raw query text, or <c>null</c> for no query.</summary>
    public string? Query { get; init; }

    /// <summary>Filter string expression, or <c>null</c> for no filter.</summary>
    public string? Filter { get; init; }

    /// <summary>Maximum number of hits to return. Default <c>10</c>, matching <see cref="SearchOptions"/>.</summary>
    public int Limit { get; init; } = 10;

    /// <summary>Number of top-ranked hits to skip. Default <c>0</c>.</summary>
    public int Offset { get; init; }

    /// <summary>Whether <see cref="Query"/> uses the query syntax. Default <c>true</c>.</summary>
    public bool ParseQuerySyntax { get; init; } = true;

    /// <summary>
    /// Converts this request to <see cref="SearchOptions"/>, preserving any options from
    /// <paramref name="baseline"/> that the request does not name.
    /// </summary>
    /// <param name="baseline">Options to start from; <see cref="SearchOptions.Default"/> when null.</param>
    /// <returns>Options carrying the request's paging, syntax flag and parsed filter.</returns>
    /// <exception cref="FormatException"><see cref="Filter"/> is not a valid filter string.</exception>
    public SearchOptions ToSearchOptions(SearchOptions? baseline = null)
    {
        SearchOptions options = baseline ?? SearchOptions.Default;
        IReadOnlyList<MetadataFilter>? filters = string.IsNullOrWhiteSpace(Filter)
            ? options.Filters
            : FilterString.Parse(Filter);

        return options with
        {
            Limit = Limit,
            Offset = Offset,
            ParseQuerySyntax = ParseQuerySyntax,
            Filters = filters,
        };
    }
}

/// <summary>
/// Reads and writes the canonical JSON form of a <see cref="QueryRequest"/>.
/// </summary>
/// <remarks>
/// <para>
/// The document is versioned by <c>v</c> (currently <c>1</c>) and accepts
/// <c>v</c>, <c>q</c>, <c>filter</c>, <c>limit</c>, <c>offset</c> and <c>parseQuerySyntax</c>.
/// Unknown properties and wrong types are rejected with a message naming the offending path.
/// </para>
/// <para>
/// <see cref="Write"/> is deterministic: properties appear in a fixed order, defaults are omitted,
/// the filter string is normalized through <see cref="FilterString"/>, and the JSON is compact.
/// Reading a canonical document and writing it back produces the same bytes.
/// </para>
/// </remarks>
public static class QueryJson
{
    private const string VersionProperty = "v";
    private const string QueryProperty = "q";
    private const string FilterProperty = "filter";
    private const string LimitProperty = "limit";
    private const string OffsetProperty = "offset";
    private const string ParseSyntaxProperty = "parseQuerySyntax";

    /// <summary>Writes a canonical JSON document for <paramref name="request"/>.</summary>
    /// <param name="request">The request to serialize.</param>
    /// <returns>A compact JSON object.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="request"/> has an unsupported version or an invalid filter.</exception>
    public static string Write(QueryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Version != QueryRequest.CurrentVersion)
        {
            throw new ArgumentException(
                $"Unsupported query JSON version {request.Version}; expected {QueryRequest.CurrentVersion}.",
                nameof(request));
        }

        if (request.Limit < 0)
            throw new ArgumentException("Limit must be non-negative.", nameof(request));

        if (request.Offset < 0)
            throw new ArgumentException("Offset must be non-negative.", nameof(request));

        string? filter = null;

        if (!string.IsNullOrWhiteSpace(request.Filter))
        {
            filter = FilterString.Print(FilterString.Parse(request.Filter));

            if (filter.Length == 0)
                filter = null;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();
            writer.WriteNumber(VersionProperty, QueryRequest.CurrentVersion);

            if (!string.IsNullOrEmpty(request.Query))
                writer.WriteString(QueryProperty, request.Query);

            if (filter is not null)
                writer.WriteString(FilterProperty, filter);

            if (request.Limit != 10)
                writer.WriteNumber(LimitProperty, request.Limit);

            if (request.Offset != 0)
                writer.WriteNumber(OffsetProperty, request.Offset);

            if (!request.ParseQuerySyntax)
                writer.WriteBoolean(ParseSyntaxProperty, request.ParseQuerySyntax);

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Reads a query request from JSON.</summary>
    /// <param name="json">The JSON document.</param>
    /// <returns>The parsed request.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is null.</exception>
    /// <exception cref="ArgumentException">The document is malformed, has an unknown property or an invalid value.</exception>
    /// <exception cref="FormatException">The filter string is invalid.</exception>
    public static QueryRequest Read(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("Invalid query JSON: " + exception.Message, nameof(json));
        }

        using var owned = document;
        JsonElement root = owned.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("The query JSON must be an object.", nameof(json));

        int? version = null;
        string? query = null;
        string? filter = null;
        int? limit = null;
        int? offset = null;
        bool? parseSyntax = null;

        foreach (JsonProperty property in root.EnumerateObject())
        {
            switch (property.Name)
            {
                case VersionProperty:
                    version = RequireInt(property, "$.v");
                    break;
                case QueryProperty:
                    query = RequireString(property, "$.q");
                    break;
                case FilterProperty:
                    filter = RequireString(property, "$.filter");
                    break;
                case LimitProperty:
                    limit = RequireInt(property, "$.limit");
                    break;
                case OffsetProperty:
                    offset = RequireInt(property, "$.offset");
                    break;
                case ParseSyntaxProperty:
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new ArgumentException($"$.parseQuerySyntax must be a boolean.");
                    parseSyntax = property.Value.GetBoolean();
                    break;
                default:
                    throw new ArgumentException($"Unknown query JSON property '$.{property.Name}'.");
            }
        }

        if (version is null)
            throw new ArgumentException("The query JSON requires \"v\": 1.", nameof(json));

        if (version != QueryRequest.CurrentVersion)
            throw new ArgumentException($"Unsupported query JSON version {version}; expected {QueryRequest.CurrentVersion}.", nameof(json));

        if (limit is < 0)
            throw new ArgumentException("$.limit must be non-negative.", nameof(json));

        if (offset is < 0)
            throw new ArgumentException("$.offset must be non-negative.", nameof(json));

        if (!string.IsNullOrWhiteSpace(filter))
            filter = FilterString.Print(FilterString.Parse(filter));
        else
            filter = null;

        return new QueryRequest
        {
            Version = version.Value,
            Query = query,
            Filter = filter,
            Limit = limit ?? 10,
            Offset = offset ?? 0,
            ParseQuerySyntax = parseSyntax ?? true,
        };
    }

    private static int RequireInt(JsonProperty property, string path)
    {
        if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out int value))
            throw new ArgumentException($"{path} must be a 32-bit integer.");

        return value;
    }

    private static string RequireString(JsonProperty property, string path)
    {
        if (property.Value.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"{path} must be a string.");

        return property.Value.GetString() ?? throw new ArgumentException($"{path} must not be null.");
    }
}
