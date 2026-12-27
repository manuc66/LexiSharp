using System.Text.Json.Serialization;
using LexiSharp.Core;
using Microsoft.AspNetCore.Http;

namespace LexiSharp.AspNetCore;

/// <summary>
/// JSON body of a structured facet-value search: searches within the values of one facet over the
/// whole match set and returns matching values and counts in the requested order.
/// </summary>
public sealed record LexiSharpJsonFacetValuesRequest
{
    /// <summary>Raw query text. Required and non-blank.</summary>
    public string? Query { get; init; }

    /// <summary>Facet field to search. Required and non-blank.</summary>
    public string? Field { get; init; }

    /// <summary>Text to match values against; null or empty keeps every value.</summary>
    public string? Text { get; init; }

    /// <summary>Maximum number of values returned; at least 1 and at most <see cref="LexiSharpJsonFacetValuesEndpoint.MaxLimit"/>.</summary>
    public int Limit { get; init; } = FacetValueSearch.DefaultLimit;

    /// <summary>Value ordering: <c>alpha</c> (default) or <c>count</c>.</summary>
    public string? Sort { get; init; }

    /// <summary>Optional <see cref="FilterString"/> expression over metadata fields.</summary>
    public string? Filter { get; init; }

    /// <summary>Optional structured filter tree, combined with <see cref="Filter"/> by AND.</summary>
    public LexiSharpJsonQueryFilter? Where { get; init; }

    /// <summary>Whether to parse query syntax. Default true.</summary>
    public bool ParseQuerySyntax { get; init; } = true;
}

/// <summary>The payload of a successful facet-value search response.</summary>
/// <param name="Query">The query that was searched, echoed back.</param>
/// <param name="Field">The facet field searched, echoed back.</param>
/// <param name="Values">Matching values, limited and in the requested order.</param>
/// <param name="TotalMatched">Number of matching values before the limit.</param>
/// <param name="TotalValues">Number of distinct values in the facet before text filtering.</param>
/// <param name="HasMore">Whether more matching values exist beyond <paramref name="Values"/>.</param>
public sealed record LexiSharpJsonFacetValuesResponse(
    string Query,
    string Field,
    IReadOnlyList<FacetValue> Values,
    int TotalMatched,
    int TotalValues,
    bool HasMore)
{
    /// <summary>Text used to filter values, or <c>null</c> when every value was kept.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    /// <summary>Ordering used: <c>alpha</c> or <c>count</c>.</summary>
    public string Sort { get; init; } = "alpha";

    /// <summary>Maximum number of values requested.</summary>
    public int Limit { get; init; }
}

/// <summary>
/// The testable heart of the structured facet-value JSON endpoint: an HTTP-agnostic function from
/// an index and a <see cref="LexiSharpJsonFacetValuesRequest"/> to an <see cref="IResult"/>.
/// </summary>
public static class LexiSharpJsonFacetValuesEndpoint
{
    /// <summary>Largest value limit this endpoint will honor.</summary>
    public const int MaxLimit = 1000;

    /// <summary>Runs a structured facet-value search and builds the HTTP response.</summary>
    /// <param name="index">The index to search.</param>
    /// <param name="request">The structured facet-value request.</param>
    /// <returns>200 with the matching values, or 400 with a typed error.</returns>
    public static IResult Handle<TDocument>(
        LexiSharpIndex<TDocument> index,
        LexiSharpJsonFacetValuesRequest request)
        where TDocument : class =>
        Handle(index, request, CancellationToken.None);

    /// <summary>
    /// Runs a structured facet-value search and builds the HTTP response, stopping when
    /// <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    /// <param name="index">The index to search.</param>
    /// <param name="request">The structured facet-value request.</param>
    /// <param name="cancellationToken">Token observed by the search.</param>
    /// <returns>200 with the matching values, or 400 with a typed error.</returns>
    public static IResult Handle<TDocument>(
        LexiSharpIndex<TDocument> index,
        LexiSharpJsonFacetValuesRequest request,
        CancellationToken cancellationToken)
        where TDocument : class
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string query = request.Query ?? string.Empty;

        if (string.IsNullOrWhiteSpace(query))
            return BadRequest("query", "The 'query' field is required.");

        if (string.IsNullOrWhiteSpace(request.Field))
            return BadRequest("field", "The 'field' field is required.");

        if (request.Limit < 1 || request.Limit > MaxLimit)
        {
            return BadRequest(
                "limit",
                $"The 'limit' field must be between 1 and {MaxLimit}; {request.Limit} was requested.");
        }

        string? sortText = request.Sort;
        bool sortValid = sortText is null
            || sortText.Equals("alpha", StringComparison.OrdinalIgnoreCase)
            || sortText.Equals("count", StringComparison.OrdinalIgnoreCase);

        if (!sortValid)
            return BadRequest("sort", "Invalid sort; use 'alpha' or 'count'.");

        sortText ??= "alpha";
        sortText = sortText.ToLowerInvariant();

        FacetSort sort = sortText == "count" ? FacetSort.Count : FacetSort.Alpha;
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

        var options = new LexiSharpQueryOptions(Limit: 1)
        {
            Filter = filter,
            ParseQuerySyntax = request.ParseQuerySyntax,
        };

        FacetValueSearchResult result;

        try
        {
            result = index.SearchFacetValuesPage(query, request.Field, request.Text, request.Limit, sort, options);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            return BadRequest("query", exception.Message);
        }

        var response = new LexiSharpJsonFacetValuesResponse(
            query,
            request.Field,
            result.Values,
            result.TotalMatched,
            result.TotalValues,
            result.HasMore)
        {
            Text = request.Text,
            Sort = sortText,
            Limit = request.Limit,
        };

        return Results.Ok(response);
    }

    private static IResult BadRequest(string field, string message) =>
        Results.BadRequest(new LexiSharpSearchError(field, message));
}
