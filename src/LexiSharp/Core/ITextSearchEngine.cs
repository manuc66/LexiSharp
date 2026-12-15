namespace LexiSharp.Core;

/// <summary>
/// The public search surface of the library: index documents and rank them against a query.
/// </summary>
/// <remarks>
/// Thread-safety: concurrent <see cref="Search(string, SearchOptions?, CancellationToken)"/> calls are supported.
/// <see cref="Index"/>,
/// <see cref="Add"/>, <see cref="Remove"/> and <see cref="Clear"/> must not run concurrently with
/// each other or with a <see cref="Search(string, SearchOptions?, CancellationToken)"/>. Engines do not synchronize writes internally;
/// synchronize externally (e.g. train off-lock on a snapshot, then atomically swap the engine
/// instance — <see cref="AtomicEngineReference"/> is the publish point for that swap) when writes
/// and reads can overlap.
/// </remarks>
public interface ITextSearchEngine
{
    /// <summary>Indexes a batch of documents, replacing any previously indexed content.</summary>
    void Index(IEnumerable<SearchDocument> documents);

    /// <summary>Adds a single document to the engine.</summary>
    void Add(SearchDocument document);

    /// <summary>
    /// Removes the document with the given id; returns <c>true</c> when the document was present
    /// and has been removed, <c>false</c> when the id was unknown — the same « if present »
    /// answer <see cref="ITextIndex.Remove"/> gives, so a caller can tell a removal from a miss.
    /// </summary>
    bool Remove(string documentId);

    /// <summary>Drops every document from the engine.</summary>
    void Clear();

    /// <summary>
    /// Searches the index for the query and returns the top-ranked documents.
    /// </summary>
    /// <param name="query">Raw query text; it is tokenized internally.</param>
    /// <param name="options">Optional search options (<see cref="SearchOptions.Default"/> when null).</param>
    /// <param name="cancellationToken">Token to cancel the search.</param>
    IReadOnlyList<SearchResult> Search(string query, SearchOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches the index for the query and returns the top-ranked documents, without
    /// materializing the query as a string.
    /// </summary>
    /// <remarks>
    /// The default implementation copies the span into a string and forwards to
    /// <see cref="Search(string, SearchOptions?, CancellationToken)"/>; engines that can tokenize a span directly
    /// should override it. A <c>null</c> literal still binds to the <see cref="string"/>
    /// overload, so the span path never needs a null check.
    /// </remarks>
    /// <param name="query">Raw query text; it is tokenized internally.</param>
    /// <param name="options">Optional search options (<see cref="SearchOptions.Default"/> when null).</param>
    /// <param name="cancellationToken">Token to cancel the search.</param>
    IReadOnlyList<SearchResult> Search(ReadOnlySpan<char> query, SearchOptions? options = null, CancellationToken cancellationToken = default) =>
        Search(query.ToString(), options, cancellationToken);

    /// <summary>
    /// Searches the index for the query and writes the ranked page into <paramref name="destination"/>,
    /// returning the number of results written.
    /// </summary>
    /// <remarks>
    /// The destination is an output buffer owned by the caller. A page larger than
    /// <paramref name="destination"/> is truncated to its length; size it to at least
    /// <see cref="SearchOptions.Limit"/> to receive the whole requested page. The default
    /// implementation forwards to <see cref="Search(string, SearchOptions?, CancellationToken)"/> and
    /// copies its page, so an engine that does not override it allocates a page just as before;
    /// built-in in-process engines override the method and write directly into the destination.
    /// </remarks>
    /// <param name="query">Raw query text; it is tokenized internally.</param>
    /// <param name="destination">Buffer that receives the ranked page, best first.</param>
    /// <param name="options">Optional search options (<see cref="SearchOptions.Default"/> when null).</param>
    /// <param name="cancellationToken">Token to cancel the search.</param>
    /// <returns>The number of rows written to <paramref name="destination"/>.</returns>
    int SearchInto(
        ReadOnlySpan<char> query,
        Span<SearchResult> destination,
        SearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<SearchResult> results = Search(query, options, cancellationToken);
        int count = Math.Min(results.Count, destination.Length);

        for (int i = 0; i < count; i++)
            destination[i] = results[i];

        return count;
    }
}
