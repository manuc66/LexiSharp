using System.Text.Json.Serialization;
using LexiSharp.Core;
using Microsoft.AspNetCore.Http;

namespace LexiSharp.AspNetCore;

/// <summary>
/// The testable heart of the structured JSON search endpoint: an HTTP-agnostic function from an
/// index and a <see cref="LexiSharpJsonSearchRequest"/> to an <see cref="IResult"/>.
/// </summary>
public static class LexiSharpJsonSearchEndpoint
{
    /// <summary>Largest number of numeric facets one JSON request may ask for.</summary>
    public const int MaxNumericFacets = 8;

    /// <summary>Runs a structured JSON search and builds the HTTP response.</summary>
    /// <param name="index">The index to search.</param>
    /// <param name="request">The structured request.</param>
    /// <returns>200 with the search response, or 400 with a typed error.</returns>
    public static IResult Handle<TDocument>(
        LexiSharpIndex<TDocument> index,
        LexiSharpJsonSearchRequest request)
        where TDocument : class =>
        Handle(index, request, CancellationToken.None);

    /// <summary>
    /// Runs a structured JSON search and builds the HTTP response, stopping when
    /// <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    /// <param name="index">The index to search.</param>
    /// <param name="request">The structured request.</param>
    /// <param name="cancellationToken">Token observed by the search.</param>
    /// <returns>200 with the search response, or 400 with a typed error.</returns>
    public static IResult Handle<TDocument>(
        LexiSharpIndex<TDocument> index,
        LexiSharpJsonSearchRequest request,
        CancellationToken cancellationToken)
        where TDocument : class
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);

        string query = request.Query ?? string.Empty;

        if (string.IsNullOrWhiteSpace(query))
            return BadRequest("query", "The 'query' field is required.");

        if (request.Limit < 0 || request.Limit > LexiSharpSearchEndpoint.MaxLimit)
        {
            return BadRequest(
                "limit",
                $"The 'limit' field must be between 0 and {LexiSharpSearchEndpoint.MaxLimit}; {request.Limit} was requested.");
        }

        if (request.Offset < 0 || request.Offset > LexiSharpSearchEndpoint.MaxOffset)
        {
            return BadRequest(
                "offset",
                $"The 'offset' field must be between 0 and {LexiSharpSearchEndpoint.MaxOffset}; {request.Offset} was requested.");
        }

        IReadOnlyList<string>? facetFields = null;

        if (request.Facets is not null)
        {
            var distinct = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < request.Facets.Count; i++)
            {
                string field = request.Facets[i];

                if (string.IsNullOrWhiteSpace(field))
                    return BadRequest("facets", $"facets[{i}] must be a non-empty field name.");

                if (seen.Add(field))
                    distinct.Add(field);
            }

            if (distinct.Count > LexiSharpSearchEndpoint.MaxFacetFields)
            {
                return BadRequest(
                    "facets",
                    $"The 'facets' field names more than {LexiSharpSearchEndpoint.MaxFacetFields} fields.");
            }

            facetFields = distinct;
        }

        IReadOnlyList<NumericFacetRequest>? numericRequests = null;

        if (request.NumericFacets is not null)
        {
            if (request.NumericFacets.Count > MaxNumericFacets)
            {
                return BadRequest(
                    "numericFacets",
                    $"The 'numericFacets' field names more than {MaxNumericFacets} facets.");
            }

            var requests = new List<NumericFacetRequest>(request.NumericFacets.Count);

            for (int i = 0; i < request.NumericFacets.Count; i++)
            {
                LexiSharpJsonNumericFacet facet = request.NumericFacets[i]
                    ?? throw new ArgumentException($"numericFacets[{i}] cannot be null.");
                try
                {
                    requests.Add(facet.ToRequest());
                }
                catch (ArgumentException exception)
                {
                    return BadRequest("numericFacets", $"numericFacets[{i}]: {exception.Message}");
                }
            }

            numericRequests = requests;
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

        List<SortField>? sort = null;

        if (request.Sort is { Count: > 0 } sortFields)
        {
            var fields = new List<SortField>(sortFields.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < sortFields.Count; i++)
            {
                LexiSharpJsonSortField item = sortFields[i]
                    ?? throw new ArgumentException($"sort[{i}] cannot be null.");

                SortField sortField;

                try
                {
                    sortField = item.ToSortField();
                }
                catch (ArgumentException exception)
                {
                    return BadRequest("sort", $"sort[{i}]: {exception.Message}");
                }

                if (!seen.Add(sortField.Field))
                    return BadRequest("sort", $"Sort field '{sortField.Field}' is repeated.");

                fields.Add(sortField);
            }

            sort = fields;
        }

        if (request.SearchAfter is not null)
        {
            if (string.IsNullOrWhiteSpace(request.SearchAfter))
                return BadRequest("searchAfter", "The 'searchAfter' field must be a non-empty cursor.");

            if (sort is null)
                return BadRequest("searchAfter", "The 'searchAfter' field requires 'sort'.");

            if (request.Offset != 0)
                return BadRequest("searchAfter", "The 'searchAfter' field requires 'offset' to be 0.");
        }

        if (request.Distinct is not null && string.IsNullOrWhiteSpace(request.Distinct))
            return BadRequest("distinct", "The 'distinct' field must be a non-empty field name.");

        var queryOptions = new LexiSharpQueryOptions(
            Limit: request.Limit,
            MinimumScore: request.MinimumScore,
            Offset: request.Offset,
            Highlight: request.Highlight)
        {
            HighlightOptions = LexiSharpSearchEndpoint.EscapedHighlight with
            {
                MaxSnippets = request.HighlightMaxSnippets,
                Padding = request.HighlightPadding,
            },
            Filter = filter,
            Sort = sort,
            SearchAfter = request.SearchAfter,
            Distinct = request.Distinct,
        };

        IReadOnlyList<LexiSharpHit<TDocument>> hits;
        IReadOnlyList<FacetBucket>? facets = null;
        IReadOnlyList<NumericFacetBucket>? numericFacets = null;
        IReadOnlyList<QueryTermStatistic>? terms = null;
        string? nextCursor = null;

        try
        {
            LexiSharpSearchPage<TDocument> page = index.SearchPage(
                query,
                queryOptions,
                facetFields,
                numericRequests,
                cancellationToken);

            hits = page.Results;
            nextCursor = page.NextCursor;

            if (facetFields is not null)
                facets = page.Buckets;

            if (numericRequests is not null)
                numericFacets = page.NumericBuckets;

            if (request.Stats)
                terms = index.DescribeQuery(query);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            string field = exception.Message.Contains("SearchAfter", StringComparison.OrdinalIgnoreCase)
                ? "searchAfter"
                : exception.Message.Contains("sort", StringComparison.OrdinalIgnoreCase)
                    ? "sort"
                    : "query";

            return BadRequest(field, exception.Message);
        }

        var response = new LexiSharpSearchResponse<TDocument>(
            query,
            hits.Select(hit => new LexiSharpSearchHit<TDocument>(
                hit.DocumentId,
                hit.Score,
                hit.Document,
                hit.HighlightedText)
            {
                Snippets = hit.Snippets,
                Ranges = hit.Ranges,
            }).ToList())
        {
            Terms = terms,
            Facets = facets,
            NumericFacets = numericFacets,
            NextCursor = nextCursor,
        };

        return Results.Ok(response);
    }

    private static IResult BadRequest(string field, string message) =>
        Results.BadRequest(new LexiSharpSearchError(field, message));
}
