using LexiSharp.Core;
using Microsoft.AspNetCore.Http;

namespace LexiSharp.AspNetCore;

/// <summary>
/// JSON body of a structured <c>POST /context</c> request: the query, character budget and
/// candidate count of the GET route plus an optional filter string or structured
/// <see cref="Where"/> tree and a query-syntax flag.
/// </summary>
public sealed record LexiSharpJsonContextRequest
{
    /// <summary>Raw query text. Required and non-blank.</summary>
    public string? Query { get; init; }

    /// <summary>Character budget for the packed context; defaults to <see cref="LexiSharpContextEndpoint.DefaultBudget"/>.</summary>
    public int Budget { get; init; } = LexiSharpContextEndpoint.DefaultBudget;

    /// <summary>Maximum ranked candidates considered; defaults to <see cref="LexiSharpContextEndpoint.DefaultTopK"/>.</summary>
    public int TopK { get; init; } = LexiSharpContextEndpoint.DefaultTopK;

    /// <summary>Optional <see cref="FilterString"/> expression over metadata fields.</summary>
    public string? Filter { get; init; }

    /// <summary>Optional structured filter tree, combined with <see cref="Filter"/> by AND.</summary>
    public LexiSharpJsonQueryFilter? Where { get; init; }

    /// <summary>Whether to parse query syntax. Default true.</summary>
    public bool ParseQuerySyntax { get; init; } = true;
}

/// <summary>
/// The testable heart of the structured JSON context endpoint: an HTTP-agnostic function from an
/// index and a <see cref="LexiSharpJsonContextRequest"/> to an <see cref="IResult"/>.
/// </summary>
public static class LexiSharpJsonContextEndpoint
{
    /// <summary>Runs a structured JSON context request and builds the HTTP response.</summary>
    /// <param name="index">The index to search.</param>
    /// <param name="request">The structured context request.</param>
    /// <returns>200 with the context response, or 400 with a typed error.</returns>
    public static IResult Handle<TDocument>(
        LexiSharpIndex<TDocument> index,
        LexiSharpJsonContextRequest request)
        where TDocument : class =>
        Handle(index, request, CancellationToken.None);

    /// <summary>
    /// Runs a structured JSON context request and builds the HTTP response, stopping when
    /// <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    /// <param name="index">The index to search.</param>
    /// <param name="request">The structured context request.</param>
    /// <param name="cancellationToken">Token observed by the search.</param>
    /// <returns>200 with the context response, or 400 with a typed error.</returns>
    public static IResult Handle<TDocument>(
        LexiSharpIndex<TDocument> index,
        LexiSharpJsonContextRequest request,
        CancellationToken cancellationToken)
        where TDocument : class
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);

        string query = request.Query ?? string.Empty;

        if (string.IsNullOrWhiteSpace(query))
            return BadRequest("query", "The 'query' field is required.");

        if (request.Budget < 1 || request.Budget > LexiSharpContextEndpoint.MaxBudget)
        {
            return BadRequest(
                "budget",
                $"The 'budget' field must be between 1 and {LexiSharpContextEndpoint.MaxBudget}; {request.Budget} was requested.");
        }

        if (request.TopK < 1 || request.TopK > LexiSharpContextEndpoint.MaxTopK)
        {
            return BadRequest(
                "topK",
                $"The 'topK' field must be between 1 and {LexiSharpContextEndpoint.MaxTopK}; {request.TopK} was requested.");
        }

        FilterExpression? filter = null;

        if (!string.IsNullOrWhiteSpace(request.Filter))
        {
            try
            {
                filter = FilterString.Parse(request.Filter);
            }
            catch (FormatException exception)
            {
                return BadRequest("filter", exception.Message);
            }
        }

        if (request.Where is not null)
        {
            FilterExpression where;

            try
            {
                where = request.Where.ToFilterExpression();
            }
            catch (ArgumentException exception)
            {
                return BadRequest("where", exception.Message);
            }

            filter = filter is null ? where : FilterExpression.And(filter, where);
        }

        var options = new LexiSharpQueryOptions(Limit: request.TopK)
        {
            Filter = filter,
            ParseQuerySyntax = request.ParseQuerySyntax,
        };

        IReadOnlyList<LexiSharpHit<TDocument>> hits;

        try
        {
            hits = index.Search(query, options, cancellationToken);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return BadRequest("query", exception.Message);
        }

        return Results.Ok(LexiSharpContextEndpoint.BuildResponse(index, query, request.Budget, hits));
    }

    private static IResult BadRequest(string field, string message) =>
        Results.BadRequest(new LexiSharpContextError(field, message));
}
