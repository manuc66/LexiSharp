using System.Globalization;
using LexiSharp.Core;

namespace LexiSharp.Compression;

/// <summary>
/// Reads a hit's chunk provenance — its source document id and source span — from the fields
/// the chunking helper stamps. Shared by the packers, which must agree on what a chunk hit
/// cites; absent or malformed stamps yield the hit itself as its source and no span, because
/// provenance is metadata and must never fail a pack.
/// </summary>
internal static class ChunkProvenance
{
    /// <summary>The id of the document the hit was cut from, or the hit's own id when unstamped.</summary>
    public static string SourceId(SearchResult hit)
    {
        var fields = hit.Document?.Fields;

        return fields is not null
            && fields.TryGetValue(TextChunk.SourceField, out string? source)
            && !string.IsNullOrWhiteSpace(source)
                ? source
                : hit.DocumentId;
    }

    /// <summary>The hit's span in its source document, when both stamps parse and are non-negative.</summary>
    public static (int? Start, int? Length) Span(SearchResult hit)
    {
        var fields = hit.Document?.Fields;

        if (fields is not null
            && fields.TryGetValue(TextChunk.ChunkStartField, out string? startText)
            && int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int start)
            && start >= 0
            && fields.TryGetValue(TextChunk.ChunkLengthField, out string? lengthText)
            && int.TryParse(lengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int length)
            && length >= 0)
        {
            return (start, length);
        }

        return (null, null);
    }
}
