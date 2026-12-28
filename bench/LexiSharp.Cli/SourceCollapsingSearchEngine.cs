using LexiSharp.Core;

namespace LexiSharp.Cli;

/// <summary>
/// Wraps a chunk-level engine for file-level evaluation: fetches a larger candidate pool and keeps
/// the first (best-scored) chunk per <c>source</c> file, returning results with the source path as
/// their document id so file-level qrels and TREC runs score the chunked retriever fairly.
/// </summary>
internal sealed class SourceCollapsingSearchEngine : ITextSearchEngine
{
    private readonly ITextSearchEngine _inner;

    public SourceCollapsingSearchEngine(ITextSearchEngine inner) => _inner = inner;

    public void Index(IEnumerable<SearchDocument> documents) => _inner.Index(documents);

    public void Add(SearchDocument document) => _inner.Add(document);

    public bool Remove(string documentId) => _inner.Remove(documentId);

    public void Clear() => _inner.Clear();

    public IReadOnlyList<SearchResult> Search(
        string query,
        SearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= SearchOptions.Default;

        if (options.IsEmpty)
            return Array.Empty<SearchResult>();

        int pool = Math.Clamp(Math.Max(options.Limit * 8, 200), 200, 2000);
        SearchOptions innerOptions = options with { Limit = pool, Offset = 0 };
        IReadOnlyList<SearchResult> hits = _inner.Search(query, innerOptions, cancellationToken);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var collapsed = new List<SearchResult>(Math.Min(options.Limit, hits.Count));

        foreach (SearchResult hit in hits)
        {
            string source = hit.Document.Fields is { } fields
                && fields.TryGetValue(TextChunk.SourceField, out string? value)
                && !string.IsNullOrEmpty(value)
                ? value
                : hit.DocumentId.Split('#')[0];

            if (!seen.Add(source))
                continue;

            collapsed.Add(new SearchResult(
                source,
                hit.Score,
                new SearchDocument(
                    source,
                    hit.Document.Text,
                    hit.Document.Fields,
                    hit.Document.Category,
                    hit.Document.TextFields)));

            if (collapsed.Count >= options.Limit)
                break;
        }

        return collapsed;
    }
}
