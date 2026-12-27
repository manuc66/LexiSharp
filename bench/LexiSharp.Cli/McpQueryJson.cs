using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using JsonSubTypes.Text.Json.Aot.Generated;
using LexiSharp.Core;

namespace LexiSharp.Cli;

[JsonSerializable(typeof(LexiSharpJsonQueryFilter))]
[JsonSerializable(typeof(LexiSharpJsonComparisonFilter))]
[JsonSerializable(typeof(LexiSharpJsonRangeFilter))]
[JsonSerializable(typeof(LexiSharpJsonExistsFilter))]
[JsonSerializable(typeof(LexiSharpJsonAndFilter))]
[JsonSerializable(typeof(LexiSharpJsonOrFilter))]
[JsonSerializable(typeof(LexiSharpJsonNotFilter))]
[JsonSerializable(typeof(LexiSharpJsonNumericFacet))]
[JsonSerializable(typeof(LexiSharpJsonHistogramFacet))]
[JsonSerializable(typeof(LexiSharpJsonRangeFacet))]
[JsonSerializable(typeof(List<LexiSharpJsonQueryFilter>))]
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
        options.Converters.Add(JsonSubTypesAotConverters.LexiSharpJsonQueryFilter);
        options.Converters.Add(JsonSubTypesAotConverters.LexiSharpJsonNumericFacet);
        return options;
    }

    public static FilterExpression ReadFilter(JsonElement element)
    {
        ValidateFilterElement(element, "where");

        LexiSharpJsonQueryFilter? filter;

        try
        {
            filter = JsonSerializer.Deserialize<LexiSharpJsonQueryFilter>(element.GetRawText(), Context.LexiSharpJsonQueryFilter);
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
            LexiSharpJsonNumericFacet? spec;

            try
            {
                spec = JsonSerializer.Deserialize<LexiSharpJsonNumericFacet>(item.GetRawText(), Context.LexiSharpJsonNumericFacet);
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
