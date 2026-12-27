namespace LexiSharp.Core;

/// <summary>Direction of one <see cref="SortField"/>.</summary>
public enum SortDirection
{
    /// <summary>Smallest value first.</summary>
    Ascending,

    /// <summary>Largest value first.</summary>
    Descending,
}

/// <summary>
/// One field to sort search matches by. Values compare numerically when both parse as numbers
/// (invariant culture) and ordinally otherwise; a document missing the field sorts after every
/// document that carries it, whatever the direction. Ties fall back to ordinal document id.
/// </summary>
/// <param name="Field">Field name in <see cref="SearchDocument.Fields"/>.</param>
/// <param name="Direction">Sort direction. Default <see cref="SortDirection.Ascending"/>.</param>
public sealed record SortField(string Field, SortDirection Direction = SortDirection.Ascending);

/// <summary>One page of a sorted search and, when more matches remain, the cursor for the next page.</summary>
/// <param name="Results">The page in sort order.</param>
/// <param name="NextCursor">
/// Opaque cursor to pass as <see cref="SearchOptions.SearchAfter"/> for the next page, or
/// <c>null</c> when this page reaches the last match.
/// </param>
public sealed record SearchPage(IReadOnlyList<SearchResult> Results, string? NextCursor);

/// <summary>
/// Optional capability of an engine that can sort matches by fields and return a cursor for the
/// next page.
/// </summary>
/// <remarks>
/// Use <see cref="SearchOptions.Sort"/> to choose the order and pass the previous
/// <see cref="SearchPage.NextCursor"/> as <see cref="SearchOptions.SearchAfter"/> to continue.
/// A plain <see cref="ITextSearchEngine.Search(string, SearchOptions?, CancellationToken)"/> call
/// also honours <see cref="SearchOptions.Sort"/> and <see cref="SearchOptions.SearchAfter"/>; this
/// interface adds the cursor token for the page just returned.
/// </remarks>
public interface ISortedSearchEngine : ITextSearchEngine
{
    /// <summary>Searches and returns a sorted page plus the cursor for the next page.</summary>
    /// <param name="query">Raw query text.</param>
    /// <param name="options">Search options; must carry a non-empty <see cref="SearchOptions.Sort"/>.</param>
    /// <param name="cancellationToken">Token to cancel the search.</param>
    /// <returns>The page and next cursor.</returns>
    SearchPage SearchSorted(string query, SearchOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Same as <see cref="SearchSorted(string, SearchOptions?, CancellationToken)"/> without materializing the query.</summary>
    /// <param name="query">Raw query text.</param>
    /// <param name="options">Search options; must carry a non-empty <see cref="SearchOptions.Sort"/>.</param>
    /// <param name="cancellationToken">Token to cancel the search.</param>
    /// <returns>The page and next cursor.</returns>
    SearchPage SearchSorted(ReadOnlySpan<char> query, SearchOptions? options = null, CancellationToken cancellationToken = default) =>
        SearchSorted(query.ToString(), options, cancellationToken);
}
