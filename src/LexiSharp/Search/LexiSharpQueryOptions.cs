using LexiSharp.Core;

namespace LexiSharp;

/// <summary>
/// Per-search options for <see cref="LexiSharpIndex{TDocument}.Search(string, LexiSharpQueryOptions?)"/> and friends.
/// </summary>
/// <param name="Limit">Maximum number of results to return (default: 10).</param>
/// <param name="MinimumScore">Results with a score below this value are discarded.</param>
/// <param name="Offset">Number of top-ranked results to skip, for deep pagination.</param>
/// <param name="Highlight">
/// Wrap query-term occurrences in the returned <see cref="LexiSharpHit{TDocument}.HighlightedText"/>
/// (default: <c>false</c>). Requires a span-capable tokenizer, which the default one is.
/// </param>
/// <param name="Trace">
/// Optional <see cref="SearchTrace"/> to record each ranking stage into (default: <c>null</c> — no
/// engine records anything). See <see cref="SearchTrace"/> for the bounds and the thread-safety
/// contract.
/// </param>
public sealed record LexiSharpQueryOptions(
    int Limit = 10,
    double MinimumScore = double.NegativeInfinity,
    int Offset = 0,
    bool Highlight = false,
    SearchTrace? Trace = null)
{
    /// <summary>A default configuration: <c>Limit = 10</c>, no filters, no highlighting.</summary>
    public static readonly LexiSharpQueryOptions Default = new();

    /// <summary>
    /// How <see cref="Highlight"/> marks its matches; <c>null</c> uses
    /// <see cref="LexiSharp.Highlighting.HighlightOptions.Default"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ignored when <see cref="Highlight"/> is false. This is the only way to reach
    /// <see cref="LexiSharp.Highlighting.HighlightOptions.EscapeHtml"/> through this facade, and that
    /// option is why it exists: <see cref="LexiSharpHit{TDocument}.HighlightedText"/> is markup, so a
    /// caller that inserts it into a web page has to encode the document's own characters — and
    /// without a way to say so here, the facade's highlight would be the one path that could not.
    /// </para>
    /// <para>
    /// An init-only property rather than a sixth constructor parameter: adding a parameter changes
    /// the primary constructor's signature and breaks callers compiled against it, and this is not a
    /// change that should cost a recompile.
    /// </para>
    /// </remarks>
    public LexiSharp.Highlighting.HighlightOptions? HighlightOptions { get; init; }

    /// <summary>Optional structured filter expression; combined with the engine's filters by AND.</summary>
    public FilterExpression? Filter { get; init; }

    /// <summary>Optional field sort order replacing relevance order; <c>null</c> means relevance.</summary>
    public IReadOnlyList<SortField>? Sort { get; init; }

    /// <summary>Opaque cursor from a previous <see cref="LexiSharpSearchPage{TDocument}.NextCursor"/>.</summary>
    public string? SearchAfter { get; init; }

    /// <summary>Optional field whose value collapses matches to one result per distinct value.</summary>
    public string? Distinct { get; init; }

    /// <summary>Whether the query text uses query syntax. Default <c>true</c>.</summary>
    public bool ParseQuerySyntax { get; init; } = true;

    /// <summary>Converts these options to the engine-level <see cref="SearchOptions"/>.</summary>
    internal SearchOptions ToCore() => new(Limit, MinimumScore, Offset: Offset, Trace: Trace, ParseQuerySyntax: ParseQuerySyntax)
    {
        Filter = Filter,
        Sort = Sort,
        SearchAfter = SearchAfter,
        Distinct = Distinct,
    };
}