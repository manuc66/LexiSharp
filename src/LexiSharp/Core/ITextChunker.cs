namespace LexiSharp.Core;

/// <summary>
/// Cuts a document's text into <see cref="TextChunk"/>s — the seam between whole documents and
/// the pieces a RAG pipeline indexes, retrieves and cites. <b>LexiSharp owns the seam and one
/// deliberately small reference implementation</b>
/// (<c>LexiSharp.Sources.SentenceTextChunker</c>); how a document is chunked — by paragraph,
/// by heading, by tokens of a particular model, semantically — is the caller's choice, and a
/// caller who already has chunks wraps their own cutting in this interface or indexes the
/// chunks directly without it.
/// </summary>
/// <remarks>
/// <para>
/// Contract: <see cref="Chunk"/> returns the chunks in reading order, each stamped with the
/// document id it was given and a unique zero-based
/// <see cref="TextChunk.Index"/>. Blank text yields an empty list. Returning <c>null</c>, a
/// null entry, a chunk for another document, a negative index or a duplicated index breaks the
/// contract; the sources helper that consumes a chunker (<c>DocumentChunking</c>) rejects each
/// of those by naming the chunker, rather than indexing a corpus whose chunk ids collide.
/// </para>
/// <para>
/// Spans are the chunker's to keep honest: a chunk that is a slice of the input reports its
/// <see cref="TextChunk.Start"/>/<see cref="TextChunk.Length"/> in it; a chunk that rewrites
/// the text reports <c>Start = -1</c>. Nothing downstream re-slices a chunk's text out of the
/// source — the span is provenance for citations, not an indexing input.
/// </para>
/// </remarks>
public interface ITextChunker
{
    /// <summary>Human readable name of the strategy, e.g. <c>"sentence-chunks(1200)"</c>.</summary>
    string Name { get; }

    /// <summary>
    /// Cuts <paramref name="text"/> into chunks belonging to <paramref name="documentId"/>, in
    /// reading order. Empty for blank text.
    /// </summary>
    /// <param name="documentId">Id of the document <paramref name="text"/> belongs to.</param>
    /// <param name="text">The document's full text.</param>
    /// <returns>The document's chunks; never null.</returns>
    IReadOnlyList<TextChunk> Chunk(string documentId, string text);
}
