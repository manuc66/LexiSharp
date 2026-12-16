namespace LexiSharp.Core;

/// <summary>
/// One piece of a document, cut by an <see cref="ITextChunker"/> — the unit a RAG pipeline
/// indexes and later cites. A chunk carries its text and, when it is a verbatim slice of its
/// source, where that slice sits in the source, so a packed context can cite
/// <c>source[Start..Start+Length]</c> instead of a bare chunk id.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Start"/> is a zero-based UTF-16 index into the source document's text, the same
/// convention as <see cref="LexiSharp.Linguistics.SentenceSpan"/>. A chunker that synthesizes
/// text instead of slicing the source (a chunk rewritten with a heading prepended, say) sets
/// <see cref="Start"/> to <c>-1</c>: the span then means "not a slice of the source" rather
/// than pointing at characters the chunk does not contain, and downstream consumers report no
/// span for it.
/// </para>
/// <para>
/// <see cref="Id"/> is the indexing convention the sources chunking helper
/// (<c>LexiSharp.Sources.DocumentChunking</c>) stamps on each chunk document:
/// <c>"&lt;document id&gt;#&lt;index&gt;"</c>. It is a convention for documents the caller indexes
/// as chunks, not a promise every chunker makes — a caller who brings their own chunks brings
/// their own ids.
/// </para>
/// </remarks>
/// <param name="DocumentId">Id of the source document this chunk was cut from.</param>
/// <param name="Index">Zero-based position of the chunk within its source document, in reading order.</param>
/// <param name="Text">The chunk's text, as it should be indexed and shown.</param>
/// <param name="Start">
/// Zero-based UTF-16 index of the chunk's first character in the source document's text, or
/// <c>-1</c> when the chunk is not a slice of the source.
/// </param>
/// <param name="Length">
/// Number of source characters the chunk covers (<see cref="Text"/>'s length for a verbatim
/// slice).
/// </param>
public sealed record TextChunk(
    string DocumentId,
    int Index,
    string Text,
    int Start,
    int Length)
{
    /// <summary>Field name under which a chunk document carries its source document's id.</summary>
    public const string SourceField = "source";

    /// <summary>Field name under which a chunk document carries its <see cref="Index"/>.</summary>
    public const string ChunkIndexField = "chunk_index";

    /// <summary>Field name under which a chunk document carries its <see cref="Start"/>.</summary>
    public const string ChunkStartField = "chunk_start";

    /// <summary>Field name under which a chunk document carries its <see cref="Length"/>.</summary>
    public const string ChunkLengthField = "chunk_length";

    /// <summary>Exclusive end index (<c>Start + Length</c>) in the source document's text.</summary>
    public int End => Start + Length;

    /// <summary>
    /// The id a chunk document is indexed under by convention:
    /// <c>"&lt;document id&gt;#&lt;index&gt;"</c>.
    /// </summary>
    public string Id => $"{DocumentId}#{Index}";
}
