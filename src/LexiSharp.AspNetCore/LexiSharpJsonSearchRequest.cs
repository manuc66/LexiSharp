using System.Text.Json.Serialization;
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
