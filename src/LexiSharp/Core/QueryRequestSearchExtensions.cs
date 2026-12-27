namespace LexiSharp.Core;

/// <summary>Runs a <see cref="QueryRequest"/> read from JSON or built by a caller against an engine.</summary>
public static class QueryRequestSearchExtensions
{
    /// <summary>
    /// Searches <paramref name="engine"/> with the query and options carried by
    /// <paramref name="request"/>.
    /// </summary>
    /// <param name="engine">The engine to search.</param>
    /// <param name="request">The request whose query, filter, limit, offset and syntax flag are used.</param>
    /// <param name="baseline">Optional options to preserve for fields the request does not name.</param>
    /// <param name="cancellationToken">Token to cancel the search.</param>
    /// <returns>The ranked hits.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="engine"/> or <paramref name="request"/> is null.</exception>
    public static IReadOnlyList<SearchResult> Search(
        this ITextSearchEngine engine,
        QueryRequest request,
        SearchOptions? baseline = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(request);

        return engine.Search(
            request.Query ?? string.Empty,
            request.ToSearchOptions(baseline),
            cancellationToken);
    }
}
