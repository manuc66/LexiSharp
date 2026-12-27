using System.Text.Json.Serialization;
using JsonSubTypes.Text.Json;

namespace LexiSharp.Core;

/// <summary>
/// Structured filter tree accepted by <see cref="QueryRequest.Where"/>. The JSON discriminator is
/// <c>kind</c>, mapped to the concrete node by <c>JsonSubTypes.Text.Json</c>.
/// </summary>
[JsonSubTypesAotConverter("kind")]
[KnownSubType(typeof(QueryComparisonFilter), "comparison")]
[KnownSubType(typeof(QueryRangeFilter), "range")]
[KnownSubType(typeof(QueryExistsFilter), "exists")]
[KnownSubType(typeof(QueryAndFilter), "and")]
[KnownSubType(typeof(QueryOrFilter), "or")]
[KnownSubType(typeof(QueryNotFilter), "not")]
public abstract record QueryFilter
{
    /// <summary>Translates this node to the engine's <see cref="FilterExpression"/>.</summary>
    /// <returns>The equivalent filter expression.</returns>
    /// <exception cref="ArgumentException">The node is incomplete or holds an invalid operator.</exception>
    public abstract FilterExpression ToFilterExpression();

    internal static string RequireField(string? field)
    {
        if (string.IsNullOrWhiteSpace(field))
            throw new ArgumentException("A query filter field name cannot be blank.");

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
            _ => throw new ArgumentException(
                $"Unknown filter operator '{text}'. Use =, !=, >, >=, <, <= or contains."),
        };
    }
}

/// <summary>A comparison leaf (<c>field op value</c>) in the structured query filter tree.</summary>
public sealed record QueryComparisonFilter : QueryFilter
{
    /// <summary>Metadata field name to compare.</summary>
    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    /// <summary>Comparison operator: <c>=</c>, <c>!=</c>, <c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c> or <c>contains</c>.</summary>
    [JsonPropertyName("op")]
    public string Operator { get; init; } = "=";

    /// <summary>Value compared against the field; empty strings are allowed.</summary>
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

/// <summary>A range leaf over one metadata field; omitted bounds are open.</summary>
public sealed record QueryRangeFilter : QueryFilter
{
    /// <summary>Metadata field name to compare.</summary>
    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    /// <summary>Lower bound, or <c>null</c> when open.</summary>
    [JsonPropertyName("lower")]
    public string? Lower { get; init; }

    /// <summary>Upper bound, or <c>null</c> when open.</summary>
    [JsonPropertyName("upper")]
    public string? Upper { get; init; }

    /// <summary>Whether <see cref="Lower"/> is inclusive; defaults to <c>true</c>.</summary>
    [JsonPropertyName("includeLower")]
    public bool? IncludeLower { get; init; }

    /// <summary>Whether <see cref="Upper"/> is inclusive; defaults to <c>true</c>.</summary>
    [JsonPropertyName("includeUpper")]
    public bool? IncludeUpper { get; init; }

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression() =>
        FilterExpression.Range(
            RequireField(Field),
            Lower,
            Upper,
            IncludeLower ?? true,
            IncludeUpper ?? true);
}

/// <summary>A leaf testing that a metadata field is present on the document.</summary>
public sealed record QueryExistsFilter : QueryFilter
{
    /// <summary>Metadata field name that must exist.</summary>
    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression() =>
        FilterExpression.Range(RequireField(Field), null, null);
}

/// <summary>A logical AND of structured filters.</summary>
public sealed record QueryAndFilter : QueryFilter
{
    /// <summary>Operands; at least one is required.</summary>
    [JsonPropertyName("operands")]
    public IReadOnlyList<QueryFilter> Operands { get; init; } = Array.Empty<QueryFilter>();

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression() =>
        FilterExpression.And(QueryFilterOperands.OperandsOrThrow(Operands));
}

/// <summary>A logical OR of structured filters.</summary>
public sealed record QueryOrFilter : QueryFilter
{
    /// <summary>Operands; at least one is required.</summary>
    [JsonPropertyName("operands")]
    public IReadOnlyList<QueryFilter> Operands { get; init; } = Array.Empty<QueryFilter>();

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression() =>
        FilterExpression.Or(QueryFilterOperands.OperandsOrThrow(Operands));
}

/// <summary>A logical negation of one structured filter.</summary>
public sealed record QueryNotFilter : QueryFilter
{
    /// <summary>The negated filter; required.</summary>
    [JsonPropertyName("operand")]
    public QueryFilter? Operand { get; init; }

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression()
    {
        QueryFilter operand = Operand
            ?? throw new ArgumentException("A 'not' filter requires an operand.");

        return FilterExpression.Not(operand.ToFilterExpression());
    }
}

/// <summary>A polymorphic numeric facet request for structured query JSON.</summary>
[JsonSubTypesAotConverter("kind")]
[KnownSubType(typeof(QueryHistogramFacet), "histogram")]
[KnownSubType(typeof(QueryRangeFacet), "ranges")]
public abstract record NumericFacetSpec
{
    /// <summary>Metadata field the numeric facet counts.</summary>
    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    /// <summary>Translates this spec to <see cref="NumericFacetRequest"/>.</summary>
    /// <returns>The numeric facet request.</returns>
    public abstract NumericFacetRequest ToRequest();

    internal string RequireField() => QueryFilter.RequireField(Field);
}

/// <summary>Histogram numeric facet with a derived bucket count.</summary>
public sealed record QueryHistogramFacet : NumericFacetSpec
{
    /// <summary>Number of equal-width buckets, at least 1.</summary>
    [JsonPropertyName("buckets")]
    public int Buckets { get; init; } = 1;

    /// <inheritdoc />
    public override NumericFacetRequest ToRequest() => NumericFacetRequest.Histogram(RequireField(), Buckets);
}

/// <summary>Numeric facet with explicit ascending range boundaries.</summary>
public sealed record QueryRangeFacet : NumericFacetSpec
{
    /// <summary>At least two strictly ascending finite boundaries.</summary>
    [JsonPropertyName("boundaries")]
    public IReadOnlyList<double> Boundaries { get; init; } = Array.Empty<double>();

    /// <inheritdoc />
    public override NumericFacetRequest ToRequest() => NumericFacetRequest.Ranges(RequireField(), Boundaries);
}

[JsonSerializable(typeof(QueryFilter))]
[JsonSerializable(typeof(QueryComparisonFilter))]
[JsonSerializable(typeof(QueryRangeFilter))]
[JsonSerializable(typeof(QueryExistsFilter))]
[JsonSerializable(typeof(QueryAndFilter))]
[JsonSerializable(typeof(QueryOrFilter))]
[JsonSerializable(typeof(QueryNotFilter))]
[JsonSerializable(typeof(NumericFacetSpec))]
[JsonSerializable(typeof(QueryHistogramFacet))]
[JsonSerializable(typeof(QueryRangeFacet))]
[JsonSerializable(typeof(List<QueryFilter>))]
[JsonSerializable(typeof(List<double>))]
internal partial class QueryJsonStructuredContext : JsonSerializerContext
{
}

internal static class QueryFilterOperands
{
    public static FilterExpression[] OperandsOrThrow(IReadOnlyList<QueryFilter>? operands)
    {
        if (operands is null || operands.Count == 0)
            throw new ArgumentException("An 'and'/'or' filter requires at least one operand.");

        var result = new FilterExpression[operands.Count];

        for (int i = 0; i < operands.Count; i++)
        {
            QueryFilter operand = operands[i]
                ?? throw new ArgumentException("A filter operand cannot be null.");

            result[i] = operand.ToFilterExpression();
        }

        return result;
    }
}
