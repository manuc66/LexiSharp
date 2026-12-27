using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace LexiSharp.AspNetCore;

/// <summary>
/// Minimal-API wiring for the <see cref="LexiSharpContextEndpoint"/> handler.
/// </summary>
public static class LexiSharpContextEndpointBuilder
{
    /// <summary>
    /// Maps a <c>GET</c> context route backed by a <see cref="LexiSharpIndex{TDocument}"/>
    /// resolved from the application services.
    /// </summary>
    /// <remarks>
    /// Register the index in DI first, for example
    /// <c>builder.Services.AddSingleton(new LexiSharpIndex&lt;MyDocument&gt;(o =&gt; { ... }));</c>.
    /// Query-string parameters mirror <see cref="LexiSharpContextParameters"/>: <c>q</c>,
    /// <c>budget</c> and <c>topK</c>.
    /// </remarks>
    /// <param name="endpoints">The route builder of the application or a convention group.</param>
    /// <param name="pattern">Route pattern, default <c>/context</c>.</param>
    public static IEndpointConventionBuilder MapLexiSharpContext<TDocument>(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/context")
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
                [FromQuery] int budget = LexiSharpContextEndpoint.DefaultBudget,
                [FromQuery] int topK = LexiSharpContextEndpoint.DefaultTopK) =>
                LexiSharpContextEndpoint.Handle(
                    index,
                    new LexiSharpContextParameters
                    {
                        Query = q ?? string.Empty,
                        Budget = budget,
                        TopK = topK,
                    },
                    cancellationToken));
    }

    /// <summary>
    /// Maps a <c>POST</c> context route accepting a structured JSON
    /// <see cref="LexiSharpJsonContextRequest"/> body.
    /// </summary>
    /// <param name="endpoints">The route builder of the application or a convention group.</param>
    /// <param name="pattern">Route pattern, default <c>/context</c>.</param>
    public static IEndpointConventionBuilder MapLexiSharpJsonContext<TDocument>(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/context")
        where TDocument : class
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        return endpoints.MapPost(
            pattern,
            (
                LexiSharpIndex<TDocument> index,
                LexiSharpJsonContextRequest request,
                CancellationToken cancellationToken) =>
                LexiSharpJsonContextEndpoint.Handle(index, request, cancellationToken));
    }
}
