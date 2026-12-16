namespace LexiSharp.Core;

/// <summary>
/// Packs an already-ranked page of hits into the bounded context handed to a generation model
/// — the stage after retrieval and reranking, complementing <see cref="IContextCompressor"/>
/// (which shrinks each hit's text on its own) with a budget across hits. <b>LexiSharp never
/// runs a model itself</b>: the packer only selects and joins text; what the model does with
/// the packed context is the caller's.
/// </summary>
/// <remarks>
/// <para>
/// The input order is the ranking and stands: a packer does not re-rank (compose an
/// <see cref="IReranker"/> before it for diversity or a second scoring stage), does not mutate
/// its input, and returns a subset of it in the same order. Each included hit keeps its id,
/// score and provenance on the returned <see cref="PackedContextItem"/>, which is the citation
/// surface for the packed text.
/// </para>
/// <para>
/// The budget is measured by the caller (see <see cref="ContextPackOptions.Measure"/>), so
/// LexiSharp owns no model's tokenizer: the reference implementation
/// (<c>LexiSharp.Compression.ContextPacker</c>) counts characters by default and takes whatever
/// unit the caller measures in.
/// </para>
/// </remarks>
public interface IContextPacker
{
    /// <summary>Human readable name of the strategy, e.g. <c>"context-packer"</c>.</summary>
    string Name { get; }

    /// <summary>
    /// Selects the hits that fit <paramref name="options"/>', best-first, and joins their texts
    /// into one context string. Must not mutate <paramref name="rankedHits"/>.
    /// </summary>
    /// <param name="rankedHits">Hits best-first, as a search (and any reranker) returned them.</param>
    /// <param name="options">The budget, its measure and the join separator.</param>
    /// <returns>The packed context and the hits it was packed from.</returns>
    PackedContext Pack(IReadOnlyList<SearchResult> rankedHits, ContextPackOptions options);
}
