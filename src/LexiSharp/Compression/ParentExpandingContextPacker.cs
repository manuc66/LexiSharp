using LexiSharp.Core;

namespace LexiSharp.Compression;

/// <summary>
/// Retrieve-small, pack-big: an <see cref="IContextPacker"/> decorator that replaces each chunk
/// hit with its parent document's full text before packing, so the context a generation model
/// sees carries the surroundings the chunk was cut from — the mitigation for the context a
/// chunk loses (anaphora, the section the passage belongs to, evidence split across a chunk
/// boundary). Composes with any inner packer: expansion decides *what* the hits are, the inner
/// packer still owns the budget.
/// </summary>
/// <remarks>
/// <para>
/// The parent's text comes from the caller, never from the library: LexiSharp loads and chunks
/// documents but keeps no document store of its own, so the resolver is the caller's ledger
/// (a dictionary of source texts, a repository, the segment store they loaded from) keyed by
/// the source id the chunking helper stamps (<see cref="TextChunk.SourceField"/>), falling back
/// to the hit's own id for hits that carry no stamp. The first hit of each parent sets its
/// place and score in the packing; later hits of the same parent are absorbed into that one
/// passage rather than spending budget twice. A source the resolver cannot produce (<c>null</c>
/// or blank) keeps its chunks untouched, spans included — expansion is an upgrade to the
/// context, never a filter on it. The resolver is consulted once per distinct source per
/// <see cref="Pack"/> call; an exception it throws propagates, because a broken ledger is the
/// caller's to surface, not to pack around silently.
/// </para>
/// <para>
/// The trade is stated plainly: an expanded passage cites its parent document, not the chunk's
/// span — the span that described the chunk no longer describes the parent text, so the packed
/// item reports no span. Callers who need character-precise citations pack the chunks
/// themselves (<see cref="ContextPacker"/>) and accept the narrower context; callers who need
/// the surroundings accept document-level citations. What expansion does not do: re-rank (the
/// input order stands, per parent at its best hit), or choose the parent's granularity — the
/// resolver returns whatever unit the caller keeps (whole document, or a section if their
/// ledger is keyed by section id and their chunks stamp it as <c>source</c>).
/// </para>
/// </remarks>
public sealed class ParentExpandingContextPacker : IContextPacker
{
    private readonly IContextPacker _inner;
    private readonly Func<string, string?> _parentTextBySourceId;

    /// <param name="inner">The packer that applies the budget to the expanded hits.</param>
    /// <param name="parentTextBySourceId">
    /// Resolves a source document id to its full text, or <c>null</c> when the ledger has no
    /// such document (the chunk is then packed unchanged). Called once per distinct source.
    /// </param>
    public ParentExpandingContextPacker(IContextPacker inner, Func<string, string?> parentTextBySourceId)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(parentTextBySourceId);

        _inner = inner;
        _parentTextBySourceId = parentTextBySourceId;
    }

    /// <inheritdoc />
    public string Name => $"expanding({_inner.Name})";

    /// <inheritdoc />
    public PackedContext Pack(IReadOnlyList<SearchResult> rankedHits, ContextPackOptions options)
    {
        ArgumentNullException.ThrowIfNull(rankedHits);
        ArgumentNullException.ThrowIfNull(options);

        var expanded = new List<SearchResult>(rankedHits.Count);
        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal);
        var expandedParents = new HashSet<string>(StringComparer.Ordinal);

        foreach (SearchResult hit in rankedHits)
        {
            // A hit the inner packer will reject as "not a match" (score 0 or non-finite) must not
            // claim its parent first: otherwise a later valid chunk of the same parent is skipped by
            // expandedParents and the whole parent disappears from the packed context.
            if (!double.IsFinite(hit.Score) || hit.Score == 0)
                continue;

            string sourceId = ChunkProvenance.SourceId(hit);

            if (expandedParents.Contains(sourceId))
                continue;

            if (!resolved.TryGetValue(sourceId, out string? parentText))
            {
                parentText = _parentTextBySourceId(sourceId);
                resolved[sourceId] = parentText;
            }

            if (string.IsNullOrWhiteSpace(parentText))
            {
                expanded.Add(hit);
                continue;
            }

            expandedParents.Add(sourceId);
            expanded.Add(new SearchResult(sourceId, hit.Score, new SearchDocument(sourceId, parentText)));
        }

        return _inner.Pack(expanded, options);
    }
}
