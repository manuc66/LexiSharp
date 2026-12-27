using System.Text.Json.Serialization;
using JsonSubTypes.Text.Json;
using LexiSharp.Core;

namespace LexiSharp.AspNetCore;

/// <summary>
/// JSON body of a structured <c>POST /search</c> request. Supports filters, a polymorphic
/// <see cref="Where"/> tree, sorting, cursor paging, distinct collapsing, string/numeric facets,
/// highlighting, statistics and the usual paging options.
/// </summary>
public sealed record LexiSharpJsonSearchRequest
{
    /// <summary>Raw query text. Required and non-blank.</summary>
    public string? Query { get; init; }

    /// <summary>Optional <see cref="FilterString"/> expression over metadata fields.</summary>
    public string? Filter { get; init; }

    /// <summary>Optional structured filter tree, combined with <see cref="Filter"/> by AND.</summary>
    public LexiSharpJsonQueryFilter? Where { get; init; }

    /// <summary>Optional field sort order; ties break by ordinal document id.</summary>
    public IReadOnlyList<LexiSharpJsonSortField>? Sort { get; init; }

    /// <summary>Optional opaque cursor from a previous response's <c>nextCursor</c>.</summary>
    public string? SearchAfter { get; init; }

    /// <summary>Optional metadata field whose value collapses matches to one result per value.</summary>
    public string? Distinct { get; init; }

    /// <summary>Optional string-facet fields to count over the whole match set.</summary>
    public IReadOnlyList<string>? Facets { get; init; }

    /// <summary>Optional numeric facets to count over the whole match set.</summary>
    public IReadOnlyList<LexiSharpJsonNumericFacet>? NumericFacets { get; init; }

    /// <summary>Maximum number of hits to return. Default 10, at most <see cref="LexiSharpSearchEndpoint.MaxLimit"/>.</summary>
    public int Limit { get; init; } = 10;

    /// <summary>Number of top-ranked hits to skip. Default 0, at most <see cref="LexiSharpSearchEndpoint.MaxOffset"/>.</summary>
    public int Offset { get; init; }

    /// <summary>Discard hits with a score below this value. Default negative infinity.</summary>
    public double MinimumScore { get; init; } = double.NegativeInfinity;

    /// <summary>Whether to highlight query terms in the returned hit text. Default false.</summary>
    public bool Highlight { get; init; }

    /// <summary>Maximum snippets per hit when highlighting; defaults to 3.</summary>
    public int HighlightMaxSnippets { get; init; } = 3;

    /// <summary>Characters of context around a highlight cluster; defaults to 40.</summary>
    public int HighlightPadding { get; init; } = 40;

    /// <summary>Whether to include query-term corpus statistics. Default false.</summary>
    public bool Stats { get; init; }

    /// <summary>Whether to parse query syntax. Default true.</summary>
    public bool ParseQuerySyntax { get; init; } = true;
}

/// <summary>One sort field in a JSON search request.</summary>
public sealed record LexiSharpJsonSortField
{
    /// <summary>Metadata field to sort by.</summary>
    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    /// <summary>Sort direction: <c>ascending</c> (default) or <c>descending</c>.</summary>
    [JsonPropertyName("direction")]
    public string? Direction { get; init; }

    internal SortField ToSortField()
    {
        if (string.IsNullOrWhiteSpace(Field))
            throw new ArgumentException("A sort field name cannot be blank.");

        SortDirection direction = Direction switch
        {
            null => SortDirection.Ascending,
            _ when Direction.Equals("ascending", StringComparison.OrdinalIgnoreCase) => SortDirection.Ascending,
            _ when Direction.Equals("descending", StringComparison.OrdinalIgnoreCase) => SortDirection.Descending,
            _ => throw new ArgumentException($"Unknown sort direction '{Direction}'. Use 'ascending' or 'descending'."),
        };

        return new SortField(Field, direction);
    }
}

/// <summary>Structured filter tree accepted by <see cref="LexiSharpJsonSearchRequest.Where"/>.</summary>
[JsonSubTypeConverter("kind")]
[KnownSubType(typeof(LexiSharpJsonComparisonFilter), "comparison")]
[KnownSubType(typeof(LexiSharpJsonRangeFilter), "range")]
[KnownSubType(typeof(LexiSharpJsonExistsFilter), "exists")]
[KnownSubType(typeof(LexiSharpJsonAndFilter), "and")]
[KnownSubType(typeof(LexiSharpJsonOrFilter), "or")]
[KnownSubType(typeof(LexiSharpJsonNotFilter), "not")]
public abstract record LexiSharpJsonQueryFilter
{
    /// <summary>Translates this node to the core filter expression.</summary>
    /// <returns>The equivalent <see cref="FilterExpression"/>.</returns>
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

/// <summary>A comparison leaf in a structured JSON filter.</summary>
public sealed record LexiSharpJsonComparisonFilter : LexiSharpJsonQueryFilter
{
    /// <summary>Metadata field name to compare.</summary>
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

/// <summary>A range leaf in a structured JSON filter.</summary>
public sealed record LexiSharpJsonRangeFilter : LexiSharpJsonQueryFilter
{
    /// <summary>Metadata field name to compare.</summary>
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

/// <summary>An exists leaf in a structured JSON filter.</summary>
public sealed record LexiSharpJsonExistsFilter : LexiSharpJsonQueryFilter
{
    /// <summary>Metadata field that must be present.</summary>
    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression() =>
        FilterExpression.Range(RequireField(Field), null, null);
}

/// <summary>A logical AND in a structured JSON filter.</summary>
public sealed record LexiSharpJsonAndFilter : LexiSharpJsonQueryFilter
{
    /// <summary>Operands; at least one is required.</summary>
    [JsonPropertyName("operands")]
    public IReadOnlyList<LexiSharpJsonQueryFilter> Operands { get; init; } = Array.Empty<LexiSharpJsonQueryFilter>();

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression() =>
        FilterExpression.And(LexiSharpFilterOperands.OperandsOrThrow(Operands));
}

/// <summary>A logical OR in a structured JSON filter.</summary>
public sealed record LexiSharpJsonOrFilter : LexiSharpJsonQueryFilter
{
    /// <summary>Operands; at least one is required.</summary>
    [JsonPropertyName("operands")]
    public IReadOnlyList<LexiSharpJsonQueryFilter> Operands { get; init; } = Array.Empty<LexiSharpJsonQueryFilter>();

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression() =>
        FilterExpression.Or(LexiSharpFilterOperands.OperandsOrThrow(Operands));
}

/// <summary>A logical NOT in a structured JSON filter.</summary>
public sealed record LexiSharpJsonNotFilter : LexiSharpJsonQueryFilter
{
    /// <summary>The negated filter; required.</summary>
    [JsonPropertyName("operand")]
    public LexiSharpJsonQueryFilter? Operand { get; init; }

    /// <inheritdoc />
    public override FilterExpression ToFilterExpression()
    {
        LexiSharpJsonQueryFilter operand = Operand
            ?? throw new ArgumentException("A 'not' filter requires an operand.");

        return FilterExpression.Not(operand.ToFilterExpression());
    }
}

internal static class LexiSharpFilterOperands
{
    public static FilterExpression[] OperandsOrThrow(IReadOnlyList<LexiSharpJsonQueryFilter>? operands)
    {
        if (operands is null || operands.Count == 0)
            throw new ArgumentException("An 'and'/'or' filter requires at least one operand.");

        var result = new FilterExpression[operands.Count];

        for (int i = 0; i < operands.Count; i++)
        {
            LexiSharpJsonQueryFilter operand = operands[i]
                ?? throw new ArgumentException("A filter operand cannot be null.");
            result[i] = operand.ToFilterExpression();
        }

        return result;
    }
}

/// <summary>Numeric facet request accepted by <see cref="LexiSharpJsonSearchRequest.NumericFacets"/>.</summary>
[JsonSubTypeConverter("kind")]
[KnownSubType(typeof(LexiSharpJsonHistogramFacet), "histogram")]
[KnownSubType(typeof(LexiSharpJsonRangeFacet), "ranges")]
public abstract record LexiSharpJsonNumericFacet
{
    /// <summary>Metadata field holding numeric values.</summary>
    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    /// <summary>Translates this facet to the core numeric facet request.</summary>
    /// <returns>The equivalent <see cref="NumericFacetRequest"/>.</returns>
    public abstract NumericFacetRequest ToRequest();

    internal string RequireField() => LexiSharpJsonQueryFilter.RequireField(Field);
}

/// <summary>A histogram numeric facet in a JSON search request.</summary>
public sealed record LexiSharpJsonHistogramFacet : LexiSharpJsonNumericFacet
{
    /// <summary>Number of equal-width buckets, at least 1.</summary>
    [JsonPropertyName("buckets")]
    public int Buckets { get; init; } = 1;

    /// <inheritdoc />
    public override NumericFacetRequest ToRequest() => NumericFacetRequest.Histogram(RequireField(), Buckets);
}

/// <summary>A ranges numeric facet in a JSON search request.</summary>
public sealed record LexiSharpJsonRangeFacet : LexiSharpJsonNumericFacet
{
    /// <summary>Strictly ascending range boundaries.</summary>
    [JsonPropertyName("boundaries")]
    public IReadOnlyList<double> Boundaries { get; init; } = Array.Empty<double>();

    /// <inheritdoc />
    public override NumericFacetRequest ToRequest() => NumericFacetRequest.Ranges(RequireField(), Boundaries);
}
