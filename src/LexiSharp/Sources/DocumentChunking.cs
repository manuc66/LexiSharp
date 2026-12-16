using System.Globalization;
using LexiSharp.Core;

namespace LexiSharp.Sources;

/// <summary>
/// Applies an <see cref="ITextChunker"/> to loaded documents: the folder-to-chunks path
/// (<c>MarkdownLoader.LoadDirectory(...)</c> then chunking) without the loaders themselves
/// growing a chunked overload each. Chunking is a stage over <see cref="LoadedDocument"/>s
/// whichever loader produced them, so one helper here serves every loader — and a caller who
/// arrives with their own chunks skips it entirely and indexes their own documents.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ToSearchDocuments(LoadedDocument, ITextChunker)"/> stamps each chunk document
/// with the source's fields, category and text fields copied over, plus the provenance fields
/// that make a hit citable: <see cref="TextChunk.SourceField"/> (the source document id),
/// <see cref="TextChunk.ChunkIndexField"/>, <see cref="TextChunk.ChunkStartField"/> and
/// <see cref="TextChunk.ChunkLengthField"/>. The chunk's id is <see cref="TextChunk.Id"/>.
/// A source field named <c>source</c> is overwritten with the source id — the loaders already
/// treat that key as "the document this came from", and a chunk document inherits the same
/// meaning.
/// </para>
/// <para>
/// The chunk returned for a document is validated against the <see cref="ITextChunker"/>
/// contract before anything is indexed from it: a null list or entry, a chunk stamped with
/// another document's id, a negative index or a duplicated index is rejected with an
/// <see cref="InvalidOperationException"/> naming the chunker. Indexing such output would
/// silently collide chunk ids or attribute a passage to the wrong source.
/// </para>
/// </remarks>
public static class DocumentChunking
{
    /// <summary>
    /// Cuts <paramref name="document"/> with <paramref name="chunker"/>, validating the result
    /// against the chunker contract.
    /// </summary>
    /// <exception cref="InvalidOperationException">The chunker broke its contract (see remarks).</exception>
    public static IReadOnlyList<TextChunk> Chunk(LoadedDocument document, ITextChunker chunker)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(chunker);

        var chunks = chunker.Chunk(document.Id, document.Text);
        Validate(document, chunker, chunks);

        return chunks;
    }

    /// <summary>
    /// Chunks <paramref name="document"/> into searchable documents ready to index: chunk text
    /// as the text, the source's fields/category/text fields carried over, provenance stamped.
    /// </summary>
    /// <exception cref="InvalidOperationException">The chunker broke its contract (see remarks).</exception>
    public static IReadOnlyList<SearchDocument> ToSearchDocuments(LoadedDocument document, ITextChunker chunker)
    {
        var chunks = Chunk(document, chunker);
        var documents = new List<SearchDocument>(chunks.Count);

        foreach (TextChunk chunk in chunks)
        {
            var fields = document.Fields is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(document.Fields, StringComparer.Ordinal);

            fields[TextChunk.SourceField] = document.Id;
            fields[TextChunk.ChunkIndexField] = chunk.Index.ToString(CultureInfo.InvariantCulture);
            fields[TextChunk.ChunkStartField] = chunk.Start.ToString(CultureInfo.InvariantCulture);
            fields[TextChunk.ChunkLengthField] = chunk.Length.ToString(CultureInfo.InvariantCulture);

            documents.Add(new SearchDocument(chunk.Id, chunk.Text, fields, document.Category, document.TextFields));
        }

        return documents;
    }

    /// <summary>
    /// Chunks every document in <paramref name="documents"/> (a folder scan's worth) into one
    /// flat, index-ready list, in input order then chunk order.
    /// </summary>
    /// <exception cref="InvalidOperationException">A chunker broke its contract (see remarks).</exception>
    public static IReadOnlyList<SearchDocument> ToSearchDocuments(IEnumerable<LoadedDocument> documents, ITextChunker chunker)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(chunker);

        var result = new List<SearchDocument>();

        foreach (LoadedDocument document in documents)
            result.AddRange(ToSearchDocuments(document, chunker));

        return result;
    }

    private static void Validate(LoadedDocument document, ITextChunker chunker, IReadOnlyList<TextChunk>? chunks)
    {
        if (chunks is null)
            throw new InvalidOperationException($"The chunker '{chunker.Name}' returned null chunks for document '{document.Id}'.");

        var seen = new HashSet<int>();

        foreach (TextChunk chunk in chunks)
        {
            if (chunk is null)
                throw new InvalidOperationException($"The chunker '{chunker.Name}' returned a null chunk for document '{document.Id}'.");

            if (!string.Equals(chunk.DocumentId, document.Id, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"The chunker '{chunker.Name}' returned a chunk for document '{chunk.DocumentId}' while chunking '{document.Id}'.");

            if (chunk.Index < 0)
                throw new InvalidOperationException(
                    $"The chunker '{chunker.Name}' returned a chunk with a negative index ({chunk.Index}) for document '{document.Id}'.");

            if (!seen.Add(chunk.Index))
                throw new InvalidOperationException(
                    $"The chunker '{chunker.Name}' returned two chunks with index {chunk.Index} for document '{document.Id}'.");
        }
    }
}
