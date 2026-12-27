using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace LexiSharp.AspNetCore;

/// <summary>
/// Minimal-API wiring for the <see cref="LexiSharpSearchEndpoint"/> handler.
/// </summary>
public static class LexiSharpSearchEndpointBuilder
{
    /// <summary>
    /// Maps a <c>GET</c> search route backed by a <see cref="LexiSharpIndex{TDocument}"/>
    /// resolved from the application services.
    /// </summary>
    /// <remarks>
    /// Register the index in DI first, for example
    /// <c>builder.Services.AddSingleton(new LexiSharpIndex&lt;MyDocument&gt;(o =&gt; { ... }));</c>.
    /// Query-string parameters mirror <see cref="LexiSharpSearchParameters"/>: <c>q</c>,
    /// <c>limit</c>, <c>offset</c>, <c>minimumScore</c>, <c>highlight</c>,
    /// <c>highlightMaxSnippets</c>, <c>highlightPadding</c>, <c>stats</c> and <c>facets</c>.
    /// </remarks>
    /// <param name="endpoints">The route builder of the application or a convention group.</param>
    /// <param name="pattern">Route pattern, default <c>/search</c>.</param>
    public static IEndpointConventionBuilder MapLexiSharpSearch<TDocument>(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/search")
        where TDocument : class
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        return endpoints.MapGet(
            pattern,
            (
                LexiSharpIndex<TDocument> index,
                CancellationToken cancellationToken,
                [FromQuery(Name = "q")] string q,
                [FromQuery] int limit = 10,
                [FromQuery] int offset = 0,
                [FromQuery] double minimumScore = double.NegativeInfinity,
                [FromQuery] bool highlight = false,
                [FromQuery] int highlightMaxSnippets = 3,
                [FromQuery] int highlightPadding = 40,
                [FromQuery] bool stats = false,
                [FromQuery] string? facets = null) =>
                LexiSharpSearchEndpoint.Handle(
                    index,
                    new LexiSharpSearchParameters
                    {
                        Query = q ?? string.Empty,
                        Limit = limit,
                        Offset = offset,
                        MinimumScore = minimumScore,
                        Highlight = highlight,
                        HighlightMaxSnippets = highlightMaxSnippets,
                        HighlightPadding = highlightPadding,
                        Stats = stats,
                        Facets = facets,
                    },
                    cancellationToken));
    }

    /// <summary>
    /// Maps a <c>POST</c> structured JSON search route backed by a <see cref="LexiSharpIndex{TDocument}"/>
    /// resolved from the application services.
    /// </summary>
    /// <remarks>
    /// The body is a <see cref="LexiSharpJsonSearchRequest"/>: query, optional filter string or
    /// structured polymorphic <c>where</c> tree, sort, cursor paging, distinct collapsing,
    /// string/numeric facets, highlighting and statistics.
    /// </remarks>
    /// <param name="endpoints">The route builder of the application or a convention group.</param>
    /// <param name="pattern">Route pattern, default <c>/search</c>.</param>
    public static IEndpointConventionBuilder MapLexiSharpJsonSearch<TDocument>(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/search")
        where TDocument : class
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        return endpoints.MapPost(
            pattern,
            (
                LexiSharpIndex<TDocument> index,
                LexiSharpJsonSearchRequest request,
                CancellationToken cancellationToken) =>
                LexiSharpJsonSearchEndpoint.Handle(index, request, cancellationToken));
    }

    /// <summary>
    /// Maps a <c>POST</c> structured facet-value search route backed by a
    /// <see cref="LexiSharpIndex{TDocument}"/> resolved from the application services.
    /// </summary>
    /// <param name="endpoints">The route builder of the application or a convention group.</param>
    /// <param name="pattern">Route pattern, default <c>/search/facet-values</c>.</param>
    public static IEndpointConventionBuilder MapLexiSharpJsonFacetValues<TDocument>(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/search/facet-values")
        where TDocument : class
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        return endpoints.MapPost(
            pattern,
            (
                LexiSharpIndex<TDocument> index,
                LexiSharpJsonFacetValuesRequest request,
                CancellationToken cancellationToken) =>
                LexiSharpJsonFacetValuesEndpoint.Handle(index, request, cancellationToken));
    }
}