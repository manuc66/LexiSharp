using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using JsonSubTypes.Text.Json;
using JsonSubTypes.Text.Json.Aot.Generated;
using LexiSharp.Core;

namespace LexiSharp.Cli;

/// <summary>Structured filter tree accepted by the MCP <c>search</c> and <c>facets</c> tools.</summary>
[JsonSubTypesAotConverter("kind")]
[KnownSubType(typeof(McpComparisonFilter), "comparison")]
[KnownSubType(typeof(McpRangeFilter), "range")]
[KnownSubType(typeof(McpExistsFilter), "exists")]
[KnownSubType(typeof(McpAndFilter), "and")]
[KnownSubType(typeof(McpOrFilter), "or")]
[KnownSubType(typeof(McpNotFilter), "not")]
public abstract record McpQueryFilter
{
    /// <summary>Translates this MCP filter node to the core filter expression.</summary>
    public abstract FilterExpression ToFilterExpression();

    internal static string RequireField(string? field)
    {
        if (string.IsNullOrWhiteSpace(field))
            throw new ArgumentException("A filter field name cannot be blank.");

        return field;
    }

    internal static MetadataFilterOperator ParseOperator(string? text)
    {
        string value = (text ?? "=").Trim().ToLowerInvariant();

        return value switch
        {
            "=" or "==" or "eq" or "equal" => MetadataFilterOperator.Equal,
            "!=" or "<>" or "ne" or "notequal" => MetadataFilterOperator.NotEqual,
            ">" or "gt" => MetadataFilterOperator.GreaterThan,
            ">=" or "gte" => MetadataFilterOperator.GreaterThanOrEqual,
            "<" or "lt" => MetadataFilterOperator.LessThan,
            "<=" or "lte" => MetadataFilterOperator.LessThanOrEqual,
            "contains" => MetadataFilterOperator.Contains,
            _ => throw new ArgumentException($"Unknown filter operator '{text}'. Use =, !=, >, >=, <, <= or contains."),
        };
    }
}

/// <summary>A comparison leaf in an MCP structured filter.</summary>
public sealed record McpComparisonFilter : McpQueryFilter
{
    /// <summary>Field name to compare.</summary>
    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    /// <summary>Comparison operator.</summary>
    [JsonPropertyName("op")]
    public string Operator { get; init; } = "=";

    /// <summary>Value to compare against.</summary>
    [JsonPropertyName("value")]
    public string Value { get; init; } = string.Empty;

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression()
    {
        if (Value is null)
            throw new ArgumentException("A comparison filter value cannot be null.");

        return FilterExpression.Compare(RequireField(Field), ParseOperator(Operator), Value);
    }
}

/// <summary>A range leaf in an MCP structured filter.</summary>
public sealed record McpRangeFilter : McpQueryFilter
{
    /// <summary>Field name to compare.</summary>
    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    /// <summary>Lower bound, or null when open.</summary>
    [JsonPropertyName("lower")]
    public string? Lower { get; init; }

    /// <summary>Upper bound, or null when open.</summary>
    [JsonPropertyName("upper")]
    public string? Upper { get; init; }

    /// <summary>Whether the lower bound is inclusive; defaults to true.</summary>
    [JsonPropertyName("includeLower")]
    public bool IncludeLower { get; init; } = true;

    /// <summary>Whether the upper bound is inclusive; defaults to true.</summary>
    [JsonPropertyName("includeUpper")]
    public bool IncludeUpper { get; init; } = true;

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression() =>
        FilterExpression.Range(RequireField(Field), Lower, Upper, IncludeLower, IncludeUpper);
}

/// <summary>An exists leaf in an MCP structured filter.</summary>
public sealed record McpExistsFilter : McpQueryFilter
{
    /// <summary>Field that must be present.</summary>
    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression() =>
        FilterExpression.Range(RequireField(Field), null, null);
}

/// <summary>A logical AND in an MCP structured filter.</summary>
public sealed record McpAndFilter : McpQueryFilter
{
    /// <summary>Operands; at least one is required.</summary>
    [JsonPropertyName("operands")]
    public IReadOnlyList<McpQueryFilter> Operands { get; init; } = Array.Empty<McpQueryFilter>();

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression() =>
        FilterExpression.And(McpFilterOperands.OperandsOrThrow(Operands));
}

/// <summary>A logical OR in an MCP structured filter.</summary>
public sealed record McpOrFilter : McpQueryFilter
{
    /// <summary>Operands; at least one is required.</summary>
    [JsonPropertyName("operands")]
    public IReadOnlyList<McpQueryFilter> Operands { get; init; } = Array.Empty<McpQueryFilter>();

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression() =>
        FilterExpression.Or(McpFilterOperands.OperandsOrThrow(Operands));
}

/// <summary>A logical NOT in an MCP structured filter.</summary>
public sealed record McpNotFilter : McpQueryFilter
{
    /// <summary>The negated filter; required.</summary>
    [JsonPropertyName("operand")]
    public McpQueryFilter? Operand { get; init; }

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression()
    {
        McpQueryFilter operand = Operand ?? throw new ArgumentException("A 'not' filter requires an operand.");
        return FilterExpression.Not(operand.ToFilterExpression());
    }
}

/// <summary>Numeric facet specification accepted by MCP tools.</summary>
[JsonSubTypesAotConverter("kind")]
[KnownSubType(typeof(McpHistogramFacet), "histogram")]
[KnownSubType(typeof(McpRangeFacet), "ranges")]
public abstract record McpNumericFacet
{
    /// <summary>Field holding numeric values.</summary>
    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    /// <summary>Translates this MCP facet to the core numeric facet request.</summary>
    public abstract NumericFacetRequest ToRequest();

    internal string RequireField() => McpQueryFilter.RequireField(Field);
}

/// <summary>Histogram numeric facet accepted by MCP tools.</summary>
public sealed record McpHistogramFacet : McpNumericFacet
{
    /// <summary>Number of equal-width buckets, at least 1.</summary>
    [JsonPropertyName("buckets")]
    public int Buckets { get; init; } = 1;

    /// <inheritdoc />
    public override NumericFacetRequest ToRequest() => NumericFacetRequest.Histogram(RequireField(), Buckets);
}

/// <summary>Ranges numeric facet accepted by MCP tools.</summary>
public sealed record McpRangeFacet : McpNumericFacet
{
    /// <summary>Strictly ascending range boundaries.</summary>
    [JsonPropertyName("boundaries")]
    public IReadOnlyList<double> Boundaries { get; init; } = Array.Empty<double>();

    /// <inheritdoc />
    public override NumericFacetRequest ToRequest() => NumericFacetRequest.Ranges(RequireField(), Boundaries);
}

internal static class McpFilterOperands
{
    public static FilterExpression[] OperandsOrThrow(IReadOnlyList<McpQueryFilter>? operands)
    {
        if (operands is null || operands.Count == 0)
            throw new ArgumentException("An 'and'/'or' filter requires at least one operand.");

        var result = new FilterExpression[operands.Count];

        for (int i = 0; i < operands.Count; i++)
        {
            McpQueryFilter operand = operands[i]
                ?? throw new ArgumentException("A filter operand cannot be null.");
            result[i] = operand.ToFilterExpression();
        }

        return result;
    }
}

[JsonSerializable(typeof(McpQueryFilter))]
[JsonSerializable(typeof(McpComparisonFilter))]
[JsonSerializable(typeof(McpRangeFilter))]
[JsonSerializable(typeof(McpExistsFilter))]
[JsonSerializable(typeof(McpAndFilter))]
[JsonSerializable(typeof(McpOrFilter))]
[JsonSerializable(typeof(McpNotFilter))]
[JsonSerializable(typeof(McpNumericFacet))]
[JsonSerializable(typeof(McpHistogramFacet))]
[JsonSerializable(typeof(McpRangeFacet))]
[JsonSerializable(typeof(List<McpQueryFilter>))]
internal partial class McpJsonContext : JsonSerializerContext
{
}

/// <summary>JSON boundary helpers for MCP tool arguments; JsonSubTypes converts the polymorphic nodes.</summary>
internal static class McpJson
{
    private static readonly JsonSerializerOptions Options = CreateOptions();
    private static readonly McpJsonContext Context = new(Options);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(JsonSubTypesAotConverters.McpQueryFilter);
        options.Converters.Add(JsonSubTypesAotConverters.McpNumericFacet);
        return options;
    }

    public static FilterExpression ReadFilter(JsonElement element)
    {
        ValidateFilterElement(element, "where");

        McpQueryFilter? filter;

        try
        {
            filter = JsonSerializer.Deserialize<McpQueryFilter>(element.GetRawText(), Context.McpQueryFilter);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException($"where: {exception.Message}", exception);
        }

        if (filter is null)
            throw new ArgumentException("where must be a filter object.");

        try
        {
            return filter.ToFilterExpression();
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"where: {exception.Message}", exception);
        }
    }

    public static IReadOnlyList<NumericFacetRequest>? ReadNumericFacetRequests(JsonElement? element)
    {
        if (element is null)
            return null;

        JsonElement value = element.Value;

        if (value.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("numeric_facets must be an array.");

        var requests = new List<NumericFacetRequest>();
        int index = 0;

        foreach (JsonElement item in value.EnumerateArray())
        {
            string path = $"numeric_facets[{index}]";

            if (item.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"{path} must be an object.");

            ValidateNumericFacetElement(item, path);
            McpNumericFacet? spec;

            try
            {
                spec = JsonSerializer.Deserialize<McpNumericFacet>(item.GetRawText(), Context.McpNumericFacet);
            }
            catch (JsonException exception)
            {
                throw new ArgumentException($"{path}: {exception.Message}", exception);
            }

            if (spec is null)
                throw new ArgumentException($"{path} must be a numeric facet object.");

            try
            {
                requests.Add(spec.ToRequest());
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException($"{path}: {exception.Message}", exception);
            }

            index++;
        }

        return requests;
    }

    public static IReadOnlyList<SortField>? ReadSortFields(JsonElement? element)
    {
        if (element is null)
            return null;

        JsonElement value = element.Value;

        if (value.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("sort must be an array.");

        var fields = new List<SortField>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;

        foreach (JsonElement item in value.EnumerateArray())
        {
            string path = $"sort[{index}]";

            if (item.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"{path} must be an object.");

            string? field = null;
            SortDirection direction = SortDirection.Ascending;

            foreach (JsonProperty property in item.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "field":
                        if (property.Value.ValueKind != JsonValueKind.String)
                            throw new ArgumentException($"{path}.field must be a string.");
                        field = property.Value.GetString();
                        if (string.IsNullOrWhiteSpace(field))
                            throw new ArgumentException($"{path}.field must be a non-empty string.");
                        break;

                    case "direction":
                        if (property.Value.ValueKind != JsonValueKind.String)
                            throw new ArgumentException($"{path}.direction must be a string.");
                        string text = property.Value.GetString() ?? string.Empty;
                        direction = text.Equals("ascending", StringComparison.OrdinalIgnoreCase)
                            ? SortDirection.Ascending
                            : text.Equals("descending", StringComparison.OrdinalIgnoreCase)
                                ? SortDirection.Descending
                                : throw new ArgumentException($"{path}.direction must be 'ascending' or 'descending'.");
                        break;

                    default:
                        throw new ArgumentException($"Unknown sort property '{path}.{property.Name}'.");
                }
            }

            if (field is null)
                throw new ArgumentException($"{path} requires 'field'.");

            if (!seen.Add(field))
                throw new ArgumentException($"Sort field '{field}' is repeated.");

            fields.Add(new SortField(field, direction));
            index++;
        }

        return fields;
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
}
