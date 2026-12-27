using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using JsonSubTypes.Text.Json.Aot.Generated;

namespace LexiSharp.Core;

/// <summary>
/// A search request as data: the raw query text, an optional filter string or structured filter
/// tree, sorting, cursor paging, distinct collapsing, facets, paging and query-syntax flags. Use
/// <see cref="QueryJson"/> to read or write its canonical JSON form.
/// </summary>
/// <remarks>
/// <see cref="Query"/> is the same query language accepted by <c>ITextSearchEngine.Search</c>.
/// <see cref="Filter"/> is a <see cref="FilterString"/> expression and <see cref="Where"/> is the
/// equivalent polymorphic tree (<see cref="QueryFilter"/>); when both are present they combine by
/// AND. An empty request matches every document under the engine's default options.
/// </remarks>
public sealed record QueryRequest
{
    /// <summary>The JSON format version written and read by <see cref="QueryJson"/>.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Format version. Must be <see cref="CurrentVersion"/>.</summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Raw query text, or <c>null</c> for no query.</summary>
    public string? Query { get; init; }

    /// <summary>Filter string expression, or <c>null</c> for no string filter.</summary>
    public string? Filter { get; init; }

    /// <summary>Structured filter tree, or <c>null</c> for no structured filter.</summary>
    public QueryFilter? Where { get; init; }

    /// <summary>Optional field sort order; <c>null</c>/empty keeps relevance order.</summary>
    public IReadOnlyList<SortField>? Sort { get; init; }

    /// <summary>Opaque cursor from a previous sorted page; requires <see cref="Sort"/>.</summary>
    public string? SearchAfter { get; init; }

    /// <summary>Optional field whose value collapses matches to one result per distinct value.</summary>
    public string? Distinct { get; init; }

    /// <summary>String-facet fields to count over the whole match set.</summary>
    public IReadOnlyList<string>? Facets { get; init; }

    /// <summary>Numeric facet specifications counted over the whole match set.</summary>
    public IReadOnlyList<NumericFacetSpec>? NumericFacets { get; init; }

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
    /// <returns>Options carrying the request's paging, syntax flag, filter, sort, distinct and cursor.</returns>
    /// <exception cref="ArgumentException"><see cref="Where"/> is invalid.</exception>
    /// <exception cref="FormatException"><see cref="Filter"/> is not a valid filter string.</exception>
    public SearchOptions ToSearchOptions(SearchOptions? baseline = null)
    {
        SearchOptions options = baseline ?? SearchOptions.Default;
        FilterExpression? filter = string.IsNullOrWhiteSpace(Filter)
            ? options.Filter
            : FilterString.Parse(Filter);
        FilterExpression? structured = Where?.ToFilterExpression();

        if (structured is not null)
            filter = filter is null ? structured : FilterExpression.And(filter, structured);

        return options with
        {
            Limit = Limit,
            Offset = Offset,
            ParseQuerySyntax = ParseQuerySyntax,
            Filter = filter,
            Sort = Sort,
            SearchAfter = SearchAfter,
            Distinct = Distinct,
        };
    }

    internal IReadOnlyList<NumericFacetRequest>? ToNumericFacetRequests()
    {
        if (NumericFacets is not { Count: > 0 } specs)
            return null;

        var requests = new List<NumericFacetRequest>(specs.Count);

        for (int i = 0; i < specs.Count; i++)
        {
            NumericFacetSpec spec = specs[i]
                ?? throw new ArgumentException($"$.numericFacets[{i}] cannot be null.", nameof(NumericFacets));

            requests.Add(spec.ToRequest());
        }

        return requests;
    }
}

/// <summary>
/// Reads and writes the canonical JSON form of a <see cref="QueryRequest"/>.
/// </summary>
/// <remarks>
/// <para>
/// The document is versioned by <c>v</c> (currently <c>1</c>) and accepts
/// <c>v</c>, <c>q</c>, <c>filter</c>, <c>where</c>, <c>sort</c>, <c>searchAfter</c>,
/// <c>distinct</c>, <c>facets</c>, <c>numericFacets</c>, <c>limit</c>, <c>offset</c> and
/// <c>parseQuerySyntax</c>. Unknown properties and wrong types are rejected with a message naming
/// the offending path.
/// </para>
/// <para>
/// <c>where</c> is a <see cref="QueryFilter"/> tree discriminated by <c>kind</c> and
/// <c>numericFacets</c> is an array of <see cref="NumericFacetSpec"/> discriminated by <c>kind</c>,
/// deserialized through <c>JsonSubTypes.Text.Json</c>'s AOT generators.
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
    private const string WhereProperty = "where";
    private const string SortProperty = "sort";
    private const string SearchAfterProperty = "searchAfter";
    private const string DistinctProperty = "distinct";
    private const string FacetsProperty = "facets";
    private const string NumericFacetsProperty = "numericFacets";
    private const string LimitProperty = "limit";
    private const string OffsetProperty = "offset";
    private const string ParseSyntaxProperty = "parseQuerySyntax";

    private static readonly JsonSerializerOptions StructuredOptions = CreateStructuredOptions();
    private static readonly QueryJsonStructuredContext StructuredContext = new(StructuredOptions);

    private static JsonSerializerOptions CreateStructuredOptions()
    {
        var options = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        options.Converters.Add(JsonSubTypesAotConverters.QueryFilter);
        options.Converters.Add(JsonSubTypesAotConverters.NumericFacetSpec);
        return options;
    }

    /// <summary>Writes a canonical JSON document for <paramref name="request"/>.</summary>
    /// <param name="request">The request to serialize.</param>
    /// <returns>A compact JSON object.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="request"/> has an unsupported version or an invalid field.</exception>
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

        ValidateScalar(request.SearchAfter, "SearchAfter", nameof(request));
        ValidateScalar(request.Distinct, "Distinct", nameof(request));
        ValidateSort(request.Sort);
        ValidateFacets(request.Facets);
        _ = request.ToNumericFacetRequests();
        string? whereJson = null;

        if (request.Where is not null)
        {
            _ = request.Where.ToFilterExpression();
            whereJson = JsonSerializer.Serialize<QueryFilter>(request.Where, StructuredContext.QueryFilter);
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

            if (whereJson is not null)
            {
                writer.WritePropertyName(WhereProperty);
                writer.WriteRawValue(whereJson);
            }

            if (request.Sort is { Count: > 0 } sort)
            {
                writer.WritePropertyName(SortProperty);
                writer.WriteStartArray();

                for (int i = 0; i < sort.Count; i++)
                {
                    writer.WriteStartObject();
                    writer.WriteString("field", sort[i].Field);

                    if (sort[i].Direction != SortDirection.Ascending)
                        writer.WriteString("direction", DirectionText(sort[i].Direction));

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (request.SearchAfter is not null)
                writer.WriteString(SearchAfterProperty, request.SearchAfter);

            if (request.Distinct is not null)
                writer.WriteString(DistinctProperty, request.Distinct);

            if (request.Facets is { Count: > 0 } facets)
            {
                writer.WritePropertyName(FacetsProperty);
                writer.WriteStartArray();

                for (int i = 0; i < facets.Count; i++)
                    writer.WriteStringValue(facets[i]);

                writer.WriteEndArray();
            }

            if (request.NumericFacets is { Count: > 0 } numericFacets)
            {
                writer.WritePropertyName(NumericFacetsProperty);
                writer.WriteStartArray();

                for (int i = 0; i < numericFacets.Count; i++)
                {
                    string item = JsonSerializer.Serialize<NumericFacetSpec>(
                        numericFacets[i], StructuredContext.NumericFacetSpec);
                    writer.WriteRawValue(item);
                }

                writer.WriteEndArray();
            }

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
        QueryFilter? where = null;
        IReadOnlyList<SortField>? sort = null;
        string? searchAfter = null;
        string? distinct = null;
        IReadOnlyList<string>? facets = null;
        IReadOnlyList<NumericFacetSpec>? numericFacets = null;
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
                case WhereProperty:
                    where = ReadWhere(property);
                    break;
                case SortProperty:
                    sort = ReadSort(property);
                    break;
                case SearchAfterProperty:
                    searchAfter = RequireString(property, "$.searchAfter");
                    if (string.IsNullOrWhiteSpace(searchAfter))
                        throw new ArgumentException("$.searchAfter must be a non-empty string.");
                    break;
                case DistinctProperty:
                    distinct = RequireString(property, "$.distinct");
                    if (string.IsNullOrWhiteSpace(distinct))
                        throw new ArgumentException("$.distinct must be a non-empty string.");
                    break;
                case FacetsProperty:
                    facets = ReadFacets(property);
                    break;
                case NumericFacetsProperty:
                    numericFacets = ReadNumericFacets(property);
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
            Where = where,
            Sort = sort,
            SearchAfter = searchAfter,
            Distinct = distinct,
            Facets = facets,
            NumericFacets = numericFacets,
            Limit = limit ?? 10,
            Offset = offset ?? 0,
            ParseQuerySyntax = parseSyntax ?? true,
        };
    }

    private static QueryFilter ReadWhere(JsonProperty property)
    {
        ValidateFilterElement(property.Value, "$.where");
        QueryFilter? filter;

        try
        {
            filter = JsonSerializer.Deserialize<QueryFilter>(
                property.Value.GetRawText(), StructuredContext.QueryFilter);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException(StructuredError("$.where", property.Value, exception), exception);
        }

        if (filter is null)
            throw new ArgumentException("$.where must be a filter object.");

        try
        {
            _ = filter.ToFilterExpression();
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"$.where: {exception.Message}", exception);
        }

        return filter;
    }

    private static IReadOnlyList<SortField>? ReadSort(JsonProperty property)
    {
        if (property.Value.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("$.sort must be an array.");

        var fields = new List<SortField>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;

        foreach (JsonElement element in property.Value.EnumerateArray())
        {
            string path = $"$.sort[{index}]";

            if (element.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"{path} must be an object.");

            string? field = null;
            SortDirection direction = SortDirection.Ascending;

            foreach (JsonProperty item in element.EnumerateObject())
            {
                switch (item.Name)
                {
                    case "field":
                        field = RequireString(item, $"{path}.field");
                        if (string.IsNullOrWhiteSpace(field))
                            throw new ArgumentException($"{path}.field must be a non-empty string.");
                        break;

                    case "direction":
                        string text = RequireString(item, $"{path}.direction");
                        direction = text.Equals("ascending", StringComparison.OrdinalIgnoreCase)
                            ? SortDirection.Ascending
                            : text.Equals("descending", StringComparison.OrdinalIgnoreCase)
                                ? SortDirection.Descending
                                : throw new ArgumentException($"{path}.direction must be 'ascending' or 'descending'.");
                        break;

                    default:
                        throw new ArgumentException($"Unknown sort property '{path}.{item.Name}'.");
                }
            }

            if (field is null)
                throw new ArgumentException($"{path} requires 'field'.");

            if (!seen.Add(field))
                throw new ArgumentException($"Sort field '{field}' is repeated.");

            fields.Add(new SortField(field, direction));
            index++;
        }

        return fields.Count == 0 ? null : fields;
    }

    private static IReadOnlyList<string>? ReadFacets(JsonProperty property)
    {
        if (property.Value.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("$.facets must be an array of strings.");

        var fields = new List<string>();
        int index = 0;

        foreach (JsonElement element in property.Value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"$.facets[{index}] must be a string.");

            string? field = element.GetString();

            if (string.IsNullOrWhiteSpace(field))
                throw new ArgumentException($"$.facets[{index}] must be a non-empty string.");

            fields.Add(field);
            index++;
        }

        return fields.Count == 0 ? null : fields;
    }

    private static IReadOnlyList<NumericFacetSpec>? ReadNumericFacets(JsonProperty property)
    {
        if (property.Value.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("$.numericFacets must be an array.");

        var specs = new List<NumericFacetSpec>();
        int index = 0;

        foreach (JsonElement element in property.Value.EnumerateArray())
        {
            string path = $"$.numericFacets[{index}]";

            if (element.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"{path} must be an object.");

            ValidateNumericFacetElement(element, path);
            NumericFacetSpec? spec;

            try
            {
                spec = JsonSerializer.Deserialize<NumericFacetSpec>(
                    element.GetRawText(), StructuredContext.NumericFacetSpec);
            }
            catch (JsonException exception)
            {
                throw new ArgumentException(StructuredError(path, element, exception), exception);
            }

            if (spec is null)
                throw new ArgumentException($"{path} must be a numeric facet object.");

            try
            {
                _ = spec.ToRequest();
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException($"{path}: {exception.Message}", exception);
            }

            specs.Add(spec);
            index++;
        }

        return specs.Count == 0 ? null : specs;
    }

    private static void ValidateFilterElement(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"{path} must be a filter object.");

        string kind = RequireKind(element, path);

        switch (kind)
        {
            case "comparison":
                ValidateKeys(element, path, ["kind", "field", "op", "value"]);
                break;

            case "range":
                ValidateKeys(element, path, ["kind", "field", "lower", "upper", "includeLower", "includeUpper"]);
                break;

            case "exists":
                ValidateKeys(element, path, ["kind", "field"]);
                break;

            case "and":
            case "or":
                ValidateKeys(element, path, ["kind", "operands"]);

                if (element.TryGetProperty("operands", out JsonElement operands)
                    && operands.ValueKind == JsonValueKind.Array)
                {
                    int index = 0;

                    foreach (JsonElement operand in operands.EnumerateArray())
                    {
                        ValidateFilterElement(operand, $"{path}.operands[{index}]");
                        index++;
                    }
                }

                break;

            case "not":
                ValidateKeys(element, path, ["kind", "operand"]);

                if (element.TryGetProperty("operand", out JsonElement operandElement))
                    ValidateFilterElement(operandElement, $"{path}.operand");

                break;

            default:
                throw new ArgumentException($"{path}: unknown filter kind '{kind}'.");
        }
    }

    private static void ValidateNumericFacetElement(JsonElement element, string path)
    {
        string kind = RequireKind(element, path);

        switch (kind)
        {
            case "histogram":
                ValidateKeys(element, path, ["kind", "field", "buckets"]);
                break;

            case "ranges":
                ValidateKeys(element, path, ["kind", "field", "boundaries"]);
                break;

            default:
                throw new ArgumentException($"{path}: unknown numeric facet kind '{kind}'.");
        }
    }

    private static string RequireKind(JsonElement element, string path)
    {
        if (!element.TryGetProperty("kind", out JsonElement kindElement)
            || kindElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(kindElement.GetString()))
        {
            throw new ArgumentException($"{path} requires a non-empty string 'kind'.");
        }

        return kindElement.GetString()!;
    }

    private static void ValidateKeys(JsonElement element, string path, string[] allowed)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (Array.IndexOf(allowed, property.Name) < 0)
                throw new ArgumentException($"Unknown property '{path}.{property.Name}'.");
        }
    }

    private static string StructuredError(string path, JsonElement element, JsonException exception)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("kind", out JsonElement kind)
            && kind.ValueKind == JsonValueKind.String)
        {
            return $"{path}: invalid or unknown kind '{kind.GetString()}' ({exception.Message})";
        }

        return $"{path}: {exception.Message}";
    }

    private static void ValidateScalar(string? text, string propertyName, string paramName)
    {
        if (text is not null && string.IsNullOrWhiteSpace(text))
            throw new ArgumentException($"{propertyName} must be a non-empty string.", paramName);
    }

    private static void ValidateSort(IReadOnlyList<SortField>? sort)
    {
        if (sort is not { Count: > 0 })
            return;

        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < sort.Count; i++)
        {
            SortField field = sort[i]
                ?? throw new ArgumentException($"sort[{i}] cannot be null.");

            if (string.IsNullOrWhiteSpace(field.Field))
                throw new ArgumentException("A sort field name cannot be blank.");

            if (!seen.Add(field.Field))
                throw new ArgumentException($"Sort field '{field.Field}' is repeated.");

            if (field.Direction is not (SortDirection.Ascending or SortDirection.Descending))
                throw new ArgumentException($"Unknown sort direction '{field.Direction}'.");
        }
    }

    private static void ValidateFacets(IReadOnlyList<string>? facets)
    {
        if (facets is null)
            return;

        for (int i = 0; i < facets.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(facets[i]))
                throw new ArgumentException($"facets[{i}] must be a non-empty field name.");
        }
    }

    private static string DirectionText(SortDirection direction) => direction switch
    {
        SortDirection.Ascending => "ascending",
        SortDirection.Descending => "descending",
        _ => throw new ArgumentException($"Unknown sort direction '{direction}'."),
    };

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
