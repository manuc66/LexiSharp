namespace LexiSharp.Core;

/// <summary>
/// One hit included in a <see cref="PackedContext"/>: the citation for one passage of the
/// packed text. A caller rendering citations for a generation model reads the chunk's id from
/// <see cref="DocumentId"/>, the document it was cut from from
/// <see cref="SourceDocumentId"/>, and the exact source characters from
/// <see cref="Start"/>/<see cref="Length"/> when the hit carries them.
/// </summary>
/// <remarks>
/// <see cref="SourceDocumentId"/> and the span come from the chunk fields the chunking helper
/// stamps (<see cref="TextChunk.SourceField"/>, <see cref="TextChunk.ChunkStartField"/>,
/// <see cref="TextChunk.ChunkLengthField"/>) when the packed hit carries them; a hit without
/// them cites itself (<see cref="SourceDocumentId"/> is its own id) and reports no span
/// (<c>null</c>). Malformed provenance fields yield no span rather than failing the pack —
/// they are metadata, and a pack that throws over a stamp would lose the context it exists to
/// bound.
/// </remarks>
/// <param name="DocumentId">Id of the ranked hit (the chunk's id, for chunk documents).</param>
/// <param name="Score">The score the hit carried into the pack, unchanged.</param>
/// <param name="Text">The hit's text, exactly as it appears in the packed context.</param>
/// <param name="SourceDocumentId">Id of the document this hit was cut from, or its own id.</param>
/// <param name="Start">Zero-based UTF-16 index of <paramref name="Text"/> in its source document; null when unknown.</param>
/// <param name="Length">Number of source characters <paramref name="Text"/> covers; null when unknown.</param>
public sealed record PackedContextItem(
    string DocumentId,
    double Score,
    string Text,
    string SourceDocumentId,
    int? Start,
    int? Length);
