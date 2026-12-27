using LexiSharp.Core;
using LexiSharp.Highlighting;
using LexiSharp.Linguistics;

namespace LexiSharp;

/// <summary>
/// One search hit over a user document, as returned by <see cref="LexiSharpIndex{TDocument}"/>.
/// </summary>
/// <param name="DocumentId">Identifier of the matched document, as configured on the index.</param>
/// <param name="Score">Relevance score produced by the underlying scorer. Higher is better.</param>
/// <param name="Document">The original, unconverted caller document that matched.</param>
/// <param name="HighlightedText">
/// The indexed text with query terms wrapped in highlight tags, when highlighting was
/// requested on the query; <c>null</c> otherwise, or when the configured tokenizer does
/// not expose span information (<see cref="ISpanTokenizer"/>).
/// </param>
public sealed record LexiSharpHit<TDocument>(
    string DocumentId,
    double Score,
    TDocument Document,
    string? HighlightedText = null)
    where TDocument : class
{
    /// <summary>
    /// Word-snapped excerpts with query terms wrapped in highlight tags, when highlighting was
    /// requested and the configured tokenizer exposes spans; empty otherwise. Snippet count and
    /// padding follow <see cref="LexiSharpQueryOptions.HighlightOptions"/>.
    /// </summary>
    public IReadOnlyList<HighlightSnippet> Snippets { get; init; } = Array.Empty<HighlightSnippet>();

    /// <summary>
    /// Source ranges <c>[Start, End)</c> of every query-term occurrence in <see cref="SearchDocument.Text"/>,
    /// merged and in reading order; empty when highlighting was not requested or nothing matches.
    /// </summary>
    public IReadOnlyList<Range> Ranges { get; init; } = Array.Empty<Range>();
}

/// <summary>
/// Ranked hits plus one facet bucket per requested field, as returned by
/// <see cref="LexiSharpIndex{TDocument}.SearchWithFacets(string, LexiSharpQueryOptions?, IReadOnlyList{string}?)"/>.
/// </summary>
/// <param name="Results">The ranked, paginated page.</param>
/// <param name="Buckets">
/// Value counts over the whole match set, independent of the page window; empty when no
/// facet field was requested or no counted document carries any.
/// </param>
public sealed record LexiSharpFacetedResult<TDocument>(
    IReadOnlyList<LexiSharpHit<TDocument>> Results,
    IReadOnlyList<FacetBucket> Buckets)
    where TDocument : class
{
    /// <summary>
    /// Numeric buckets in requested order; empty when no numeric facet was requested, or when no
    /// counted document carries any requested field.
    /// </summary>
    public IReadOnlyList<NumericFacetBucket> NumericBuckets { get; init; } =
        Array.Empty<NumericFacetBucket>();
}
/// <summary>
/// One page of a typed search with its facet buckets and optional cursor for the next sorted page,
/// as returned by <see cref="LexiSharpIndex{TDocument}.SearchPage"/> and <see cref="SearchTool{TDocument}"/>.
/// </summary>
/// <typeparam name="TDocument">The caller's document type.</typeparam>
/// <param name="Results">The page of hits.</param>
/// <param name="NextCursor">
/// Cursor to pass as <see cref="LexiSharpQueryOptions.SearchAfter"/> for the next page when a
/// sorted search has more matches; <c>null</c> otherwise or when the page reached the end.
/// </param>
public sealed record LexiSharpSearchPage<TDocument>(
    IReadOnlyList<LexiSharpHit<TDocument>> Results,
    string? NextCursor)
    where TDocument : class
{
    /// <summary>String facet buckets in requested order; empty when none requested or no field was carried.</summary>
    public IReadOnlyList<FacetBucket> Buckets { get; init; } = Array.Empty<FacetBucket>();

    /// <summary>Numeric facet buckets in requested order; empty when none requested or no field was carried.</summary>
    public IReadOnlyList<NumericFacetBucket> NumericBuckets { get; init; } = Array.Empty<NumericFacetBucket>();
}
