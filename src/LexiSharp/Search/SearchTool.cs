using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LexiSharp.Core;

namespace LexiSharp;

/// <summary>Options for the JSON tool schema and invocation exposed by <see cref="SearchTool{TDocument}"/>.</summary>
public sealed record SearchToolOptions
{
    /// <summary>Tool name written to the schema. Default <c>"search"</c>.</summary>
    public string Name { get; init; } = "search";

    /// <summary>Tool description written to the schema.</summary>
    public string Description { get; init; } =
        "Search the corpus and return ranked documents with optional facet counts.";

    /// <summary>Result limit used when the tool call omits <c>limit</c>. Default <c>10</c>.</summary>
    public int DefaultLimit { get; init; } = 10;

    /// <summary>Maximum accepted <c>limit</c>. Default <c>100</c>.</summary>
    public int MaxLimit { get; init; } = 100;

    /// <summary>
    /// Explicit metadata field names to publish in the schema. When <c>null</c> the fields are
    /// discovered from the indexed documents' <see cref="SearchDocument.Fields"/> keys.
    /// </summary>
    public IReadOnlyList<string>? Fields { get; init; }

    /// <summary>Optional descriptions for metadata fields, shown in the filter/schema descriptions.</summary>
    public IReadOnlyDictionary<string, string>? FieldDescriptions { get; init; }
}

/// <summary>
/// A JSON tool descriptor generated from a <see cref="LexiSharpIndex{TDocument}"/>: its name,
/// description and JSON Schema for the arguments accepted by <see cref="SearchTool{TDocument}.Invoke(string, CancellationToken)"/>.
/// </summary>
/// <param name="Name">Tool name.</param>
/// <param name="Description">Human-readable tool description.</param>
/// <param name="InputSchema">Compact JSON Schema for the arguments object.</param>
public sealed record SearchToolSchema(string Name, string Description, string InputSchema)
{
    /// <summary>
    /// Serializes the descriptor as <c>{"name":...,"description":...,"inputSchema":{...}}</c>,
    /// with the schema embedded as an object rather than an escaped string.
    /// </summary>
    /// <returns>Compact JSON for the tool descriptor.</returns>
    public string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();
            writer.WriteString("name", Name);
            writer.WriteString("description", Description);
            writer.WritePropertyName("inputSchema");
            writer.WriteRawValue(InputSchema, skipInputValidation: true);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}

/// <summary>
/// Exposes a <see cref="LexiSharpIndex{TDocument}"/> as a JSON-schema-described search tool for
/// LLMs and programmatic tool runners: <see cref="Schema"/> advertises the accepted arguments and
/// <see cref="Invoke(string, CancellationToken)"/> parses a JSON arguments object and runs the search.
/// </summary>
/// <remarks>
/// The schema is generated from the index mapping: field enums for facets, filters, sorting and
/// distinct come from <see cref="SearchToolOptions.Fields"/> or, when omitted, from the metadata
/// keys carried by the indexed documents. The tool accepts the same query text, strict filter
/// syntax, sorting, cursor pagination, distinct collapsing, facets, numeric facets and highlighting
/// as the typed facade.
/// </remarks>
/// <typeparam name="TDocument">The caller's document type.</typeparam>
public sealed class SearchTool<TDocument>
    where TDocument : class
{
    private const int MaxFacetFields = 16;

    private readonly LexiSharpIndex<TDocument> _index;
    private readonly SearchToolOptions _options;

    /// <summary>Creates a search tool over <paramref name="index"/>.</summary>
    /// <param name="index">The typed index to search.</param>
    /// <param name="options">Optional tool schema/invocation options.</param>
    /// <exception cref="ArgumentNullException"><paramref name="index"/> is null.</exception>
    /// <exception cref="ArgumentException">The options are invalid.</exception>
    public SearchTool(LexiSharpIndex<TDocument> index, SearchToolOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(index);

        var resolved = options ?? new SearchToolOptions();

        if (string.IsNullOrWhiteSpace(resolved.Name))
            throw new ArgumentException("The tool name cannot be blank.", nameof(options));

        if (string.IsNullOrWhiteSpace(resolved.Description))
            throw new ArgumentException("The tool description cannot be blank.", nameof(options));

        if (resolved.MaxLimit < 1)
            throw new ArgumentOutOfRangeException(nameof(options), resolved.MaxLimit, "MaxLimit must be at least 1.");

        if (resolved.DefaultLimit < 1 || resolved.DefaultLimit > resolved.MaxLimit)
            throw new ArgumentOutOfRangeException(nameof(options), resolved.DefaultLimit, "DefaultLimit must be between 1 and MaxLimit.");

        _index = index;
        _options = resolved;
    }

    /// <summary>The current tool descriptor, with field names discovered from the index when not configured.</summary>
    public SearchToolSchema Schema
    {
        get
        {
            IReadOnlyList<string> fields = KnownFields();
            string inputSchema = BuildInputSchema(fields);
            return new SearchToolSchema(_options.Name, _options.Description, inputSchema);
        }
    }

    /// <summary>Invokes the tool with a JSON arguments object.</summary>
    /// <param name="argumentsJson">A JSON object matching <see cref="Schema"/>'s input schema.</param>
    /// <param name="cancellationToken">Token observed by the search.</param>
    /// <returns>The typed page, its facets and optional next cursor.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="argumentsJson"/> is null.</exception>
    /// <exception cref="ArgumentException">The JSON is malformed, has unknown/wrongly typed properties or invalid values.</exception>
    /// <exception cref="FormatException">The filter expression is invalid.</exception>
    public LexiSharpSearchPage<TDocument> Invoke(string argumentsJson, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(argumentsJson);

        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("Invalid search tool arguments JSON: " + exception.Message, nameof(argumentsJson));
        }

        using var owned = document;
        return Invoke(owned.RootElement, cancellationToken);
    }

    /// <summary>Invokes the tool with an already-parsed JSON arguments object.</summary>
    /// <param name="arguments">A JSON object matching <see cref="Schema"/>'s input schema.</param>
    /// <param name="cancellationToken">Token observed by the search.</param>
    /// <returns>The typed page, its facets and optional next cursor.</returns>
    /// <exception cref="ArgumentException">The arguments object is invalid.</exception>
    /// <exception cref="FormatException">The filter expression is invalid.</exception>
    public LexiSharpSearchPage<TDocument> Invoke(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("The search tool arguments must be a JSON object.", nameof(arguments));

        string? query = null;
        int? limit = null;
        int offset = 0;
        double minimumScore = double.NegativeInfinity;
        bool highlight = false;
        FilterExpression? filter = null;
        List<string>? facetFields = null;
        List<NumericFacetRequest>? numericFacets = null;
        List<SortField>? sort = null;
        string? distinct = null;
        string? searchAfter = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (JsonProperty property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                throw new ArgumentException($"Duplicate search tool argument '$.{property.Name}'.");

            switch (property.Name)
            {
                case "query":
                    query = RequireString(property, "$.query");
                    if (string.IsNullOrWhiteSpace(query))
                        throw new ArgumentException("$.query must be a non-empty string.");
                    break;

                case "limit":
                    limit = RequireInt(property, "$.limit");
                    if (limit < 1 || limit > _options.MaxLimit)
                        throw new ArgumentException($"$.limit must be between 1 and {_options.MaxLimit}.");
                    break;

                case "offset":
                    offset = RequireInt(property, "$.offset");
                    if (offset < 0)
                        throw new ArgumentException("$.offset must be non-negative.");
                    break;

                case "minimum_score":
                    minimumScore = RequireFiniteDouble(property, "$.minimum_score");
                    break;

                case "highlight":
                    highlight = RequireBool(property, "$.highlight");
                    break;

                case "filter":
                    filter = FilterString.Parse(RequireString(property, "$.filter"));
                    break;

                case "facets":
                    facetFields = ReadStringArray(property, "$.facets");
                    if (facetFields.Count > MaxFacetFields)
                        throw new ArgumentException($"$.facets accepts at most {MaxFacetFields} fields.");
                    break;

                case "numeric_facets":
                    numericFacets = ReadNumericFacets(property);
                    break;

                case "sort":
                    sort = ReadSort(property);
                    break;

                case "distinct":
                    distinct = RequireString(property, "$.distinct");
                    if (string.IsNullOrWhiteSpace(distinct))
                        throw new ArgumentException("$.distinct must be a non-empty string.");
                    break;

                case "search_after":
                    searchAfter = RequireString(property, "$.search_after");
                    if (string.IsNullOrWhiteSpace(searchAfter))
                        throw new ArgumentException("$.search_after must be a non-empty string.");
                    break;

                default:
                    throw new ArgumentException($"Unknown search tool argument '$.{property.Name}'.");
            }
        }

        if (query is null)
            throw new ArgumentException("Missing required search tool argument '$.query'.");

        var options = new LexiSharpQueryOptions(
            Limit: limit ?? _options.DefaultLimit,
            MinimumScore: minimumScore,
            Offset: offset,
            Highlight: highlight)
        {
            Filter = filter,
            Sort = sort,
            SearchAfter = searchAfter,
            Distinct = distinct,
        };

        return _index.SearchPage(query, options, facetFields, numericFacets, cancellationToken);
    }

    private IReadOnlyList<string> KnownFields()
    {
        if (_options.Fields is { } configured)
        {
            var distinct = new SortedSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < configured.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(configured[i]))
                    distinct.Add(configured[i]);
            }

            return distinct.ToArray();
        }

        var discovered = new SortedSet<string>(StringComparer.Ordinal);

        foreach (SearchDocument document in _index.TextIndex.Documents)
        {
            if (document.Fields is null)
                continue;

            foreach (string field in document.Fields.Keys)
            {
                if (!string.IsNullOrWhiteSpace(field))
                    discovered.Add(field);
            }
        }

        return discovered.ToArray();
    }

    private string BuildInputSchema(IReadOnlyList<string> fields)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "object");
            writer.WritePropertyName("properties");
            writer.WriteStartObject();

            WriteStringProperty(writer, "query", "Query text. Supports phrases, fields, ranges, qualifiers, wildcards and fuzzy operators.");

            writer.WritePropertyName("limit");
            writer.WriteStartObject();
            writer.WriteString("type", "integer");
            writer.WriteNumber("minimum", 1);
            writer.WriteNumber("maximum", _options.MaxLimit);
            writer.WriteNumber("default", _options.DefaultLimit);
            writer.WriteString("description", "Maximum number of results to return.");
            writer.WriteEndObject();

            writer.WritePropertyName("offset");
            writer.WriteStartObject();
            writer.WriteString("type", "integer");
            writer.WriteNumber("minimum", 0);
            writer.WriteNumber("default", 0);
            writer.WriteString("description", "Number of top-ranked results to skip.");
            writer.WriteEndObject();

            writer.WritePropertyName("minimum_score");
            writer.WriteStartObject();
            writer.WriteString("type", "number");
            writer.WriteString("description", "Discard hits with a score below this value.");
            writer.WriteEndObject();

            writer.WritePropertyName("highlight");
            writer.WriteStartObject();
            writer.WriteString("type", "boolean");
            writer.WriteBoolean("default", false);
            writer.WriteString("description", "Wrap matched query terms in the returned hit text.");
            writer.WriteEndObject();

            WriteStringProperty(writer, "filter", BuildFilterDescription(fields));

            writer.WritePropertyName("facets");
            writer.WriteStartObject();
            writer.WriteString("type", "array");
            writer.WriteNumber("maxItems", MaxFacetFields);
            writer.WritePropertyName("items");
            writer.WriteStartObject();
            writer.WriteString("type", "string");
            WriteOptionalEnum(writer, fields);
            writer.WriteEndObject();
            writer.WriteString("description", "Metadata fields whose value counts are returned over the whole match set.");
            writer.WriteEndObject();

            writer.WritePropertyName("numeric_facets");
            writer.WriteStartObject();
            writer.WriteString("type", "array");
            writer.WriteString("description", "Numeric facets over metadata fields; each item asks for histogram buckets or explicit boundaries.");
            writer.WritePropertyName("items");
            writer.WriteStartObject();
            writer.WriteString("type", "object");
            writer.WritePropertyName("properties");
            writer.WriteStartObject();

            writer.WritePropertyName("field");
            writer.WriteStartObject();
            writer.WriteString("type", "string");
            WriteOptionalEnum(writer, fields);
            writer.WriteString("description", "Metadata field holding numeric values.");
            writer.WriteEndObject();

            writer.WritePropertyName("buckets");
            writer.WriteStartObject();
            writer.WriteString("type", "integer");
            writer.WriteNumber("minimum", 1);
            writer.WriteNumber("maximum", 200);
            writer.WriteString("description", "Number of equal-width histogram buckets derived from the match set.");
            writer.WriteEndObject();

            writer.WritePropertyName("boundaries");
            writer.WriteStartObject();
            writer.WriteString("type", "array");
            writer.WriteNumber("minItems", 2);
            writer.WritePropertyName("items");
            writer.WriteStartObject();
            writer.WriteString("type", "number");
            writer.WriteEndObject();
            writer.WriteString("description", "Strictly ascending explicit range boundaries [b0, b1, ...].");
            writer.WriteEndObject();

            writer.WriteEndObject();
            writer.WritePropertyName("required");
            writer.WriteStartArray();
            writer.WriteStringValue("field");
            writer.WriteEndArray();
            writer.WriteBoolean("additionalProperties", false);
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WritePropertyName("sort");
            writer.WriteStartObject();
            writer.WriteString("type", "array");
            writer.WriteString("description", "Field sort order; ties break by ordinal document id.");
            writer.WritePropertyName("items");
            writer.WriteStartObject();
            writer.WriteString("type", "object");
            writer.WritePropertyName("properties");
            writer.WriteStartObject();

            writer.WritePropertyName("field");
            writer.WriteStartObject();
            writer.WriteString("type", "string");
            WriteOptionalEnum(writer, fields);
            writer.WriteString("description", "Metadata field to sort by.");
            writer.WriteEndObject();

            writer.WritePropertyName("direction");
            writer.WriteStartObject();
            writer.WriteString("type", "string");
            writer.WriteString("description", "Sort direction.");
            writer.WritePropertyName("enum");
            writer.WriteStartArray();
            writer.WriteStringValue("ascending");
            writer.WriteStringValue("descending");
            writer.WriteEndArray();
            writer.WriteEndObject();

            writer.WriteEndObject();
            writer.WritePropertyName("required");
            writer.WriteStartArray();
            writer.WriteStringValue("field");
            writer.WriteEndArray();
            writer.WriteBoolean("additionalProperties", false);
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WritePropertyName("distinct");
            writer.WriteStartObject();
            writer.WriteString("type", "string");
            WriteOptionalEnum(writer, fields);
            writer.WriteString("description", "Metadata field whose value collapses matches to one result per distinct value.");
            writer.WriteEndObject();

            WriteStringProperty(
                writer,
                "search_after",
                "Opaque cursor from a previous result's nextCursor; requires sort and an offset of 0.");

            writer.WriteEndObject();

            writer.WritePropertyName("required");
            writer.WriteStartArray();
            writer.WriteStringValue("query");
            writer.WriteEndArray();
            writer.WriteBoolean("additionalProperties", false);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private string BuildFilterDescription(IReadOnlyList<string> fields)
    {
        string available = string.Empty;

        if (fields.Count > 0)
        {
            var parts = new string[fields.Count];

            for (int i = 0; i < fields.Count; i++)
            {
                string name = fields[i];
                parts[i] = _options.FieldDescriptions is { } descriptions
                    && descriptions.TryGetValue(name, out string? description)
                    && !string.IsNullOrWhiteSpace(description)
                        ? $"{name} ({description})"
                        : name;
            }

            available = " Available fields: " + string.Join(", ", parts) + ".";
        }

        return "Filter expression over metadata fields, e.g. kind = \"article\" AND year >= 2023." + available;
    }

    private static void WriteStringProperty(Utf8JsonWriter writer, string name, string description)
    {
        writer.WritePropertyName(name);
        writer.WriteStartObject();
        writer.WriteString("type", "string");
        writer.WriteString("description", description);
        writer.WriteEndObject();
    }

    private static void WriteOptionalEnum(Utf8JsonWriter writer, IReadOnlyList<string> fields)
    {
        if (fields.Count == 0)
            return;

        writer.WritePropertyName("enum");
        writer.WriteStartArray();

        for (int i = 0; i < fields.Count; i++)
            writer.WriteStringValue(fields[i]);

        writer.WriteEndArray();
    }

    private static string RequireString(JsonProperty property, string path) =>
        property.Value.ValueKind == JsonValueKind.String
            ? property.Value.GetString() ?? throw new ArgumentException($"{path} must not be null.")
            : throw new ArgumentException($"{path} must be a string.");

    private static int RequireInt(JsonProperty property, string path)
    {
        if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out int value))
            throw new ArgumentException($"{path} must be a 32-bit integer.");

        return value;
    }

    private static double RequireFiniteDouble(JsonProperty property, string path)
    {
        if (property.Value.ValueKind != JsonValueKind.Number
            || !property.Value.TryGetDouble(out double value)
            || !double.IsFinite(value))
        {
            throw new ArgumentException($"{path} must be a finite number.");
        }

        return value;
    }

    private static bool RequireBool(JsonProperty property, string path)
    {
        if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException($"{path} must be a boolean.");

        return property.Value.GetBoolean();
    }

    private static List<string> ReadStringArray(JsonProperty property, string path)
    {
        if (property.Value.ValueKind != JsonValueKind.Array)
            throw new ArgumentException($"{path} must be an array of strings.");

        var result = new List<string>();
        int index = 0;

        foreach (JsonElement element in property.Value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"{path}[{index}] must be a string.");

            string value = element.GetString() ?? throw new ArgumentException($"{path}[{index}] must not be null.");

            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"{path}[{index}] must be a non-empty field name.");

            result.Add(value);
            index++;
        }

        return result;
    }

    private static List<NumericFacetRequest> ReadNumericFacets(JsonProperty property)
    {
        if (property.Value.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("$.numeric_facets must be an array.");

        var result = new List<NumericFacetRequest>();
        int index = 0;

        foreach (JsonElement element in property.Value.EnumerateArray())
        {
            string path = $"$.numeric_facets[{index}]";

            if (element.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"{path} must be an object.");

            string? field = null;
            int? buckets = null;
            List<double>? boundaries = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (JsonProperty item in element.EnumerateObject())
            {
                if (!seen.Add(item.Name))
                    throw new ArgumentException($"Duplicate property '{path}.{item.Name}'.");

                switch (item.Name)
                {
                    case "field":
                        field = RequireString(item, $"{path}.field");
                        if (string.IsNullOrWhiteSpace(field))
                            throw new ArgumentException($"{path}.field must be a non-empty string.");
                        break;

                    case "buckets":
                        buckets = RequireInt(item, $"{path}.buckets");
                        if (buckets < 1 || buckets > 200)
                            throw new ArgumentException($"{path}.buckets must be between 1 and 200.");
                        break;

                    case "boundaries":
                        boundaries = ReadBoundaries(item, $"{path}.boundaries");
                        break;

                    default:
                        throw new ArgumentException($"Unknown property '{path}.{item.Name}'.");
                }
            }

            if (field is null)
                throw new ArgumentException($"{path} requires 'field'.");

            if (buckets.HasValue == boundaries is not null)
                throw new ArgumentException($"{path} must specify exactly one of 'buckets' or 'boundaries'.");

            if (buckets.HasValue)
            {
                result.Add(NumericFacetRequest.Histogram(field, buckets.Value));
            }
            else
            {
                try
                {
                    result.Add(NumericFacetRequest.Ranges(field, boundaries!));
                }
                catch (ArgumentException exception)
                {
                    throw new ArgumentException($"{path}.boundaries: {exception.Message}", exception);
                }
            }

            index++;
        }

        return result;
    }

    private static List<double> ReadBoundaries(JsonProperty property, string path)
    {
        if (property.Value.ValueKind != JsonValueKind.Array)
            throw new ArgumentException($"{path} must be an array of numbers.");

        var values = new List<double>();
        int index = 0;

        foreach (JsonElement element in property.Value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Number
                || !element.TryGetDouble(out double value)
                || !double.IsFinite(value))
            {
                throw new ArgumentException($"{path}[{index}] must be a finite number.");
            }

            values.Add(value);
            index++;
        }

        return values;
    }

    private static List<SortField> ReadSort(JsonProperty property)
    {
        if (property.Value.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("$.sort must be an array.");

        var result = new List<SortField>();
        int index = 0;

        foreach (JsonElement element in property.Value.EnumerateArray())
        {
            string path = $"$.sort[{index}]";

            if (element.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"{path} must be an object.");

            string? field = null;
            SortDirection direction = SortDirection.Ascending;
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (JsonProperty item in element.EnumerateObject())
            {
                if (!seen.Add(item.Name))
                    throw new ArgumentException($"Duplicate property '{path}.{item.Name}'.");

                switch (item.Name)
                {
                    case "field":
                        field = RequireString(item, $"{path}.field");
                        if (string.IsNullOrWhiteSpace(field))
                            throw new ArgumentException($"{path}.field must be a non-empty string.");
                        break;

                    case "direction":
                        string text = RequireString(item, $"{path}.direction");

                        direction = string.Equals(text, "ascending", StringComparison.OrdinalIgnoreCase)
                            ? SortDirection.Ascending
                            : string.Equals(text, "descending", StringComparison.OrdinalIgnoreCase)
                                ? SortDirection.Descending
                                : throw new ArgumentException($"{path}.direction must be 'ascending' or 'descending'.");
                        break;

                    default:
                        throw new ArgumentException($"Unknown property '{path}.{item.Name}'.");
                }
            }

            if (field is null)
                throw new ArgumentException($"{path} requires 'field'.");

            result.Add(new SortField(field, direction));
            index++;
        }

        return result;
    }
}
