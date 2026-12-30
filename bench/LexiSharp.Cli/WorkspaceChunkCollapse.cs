using System.Globalization;
using System.Text;
using LexiSharp.Core;

namespace LexiSharp.Cli;

/// <summary>
/// Reconstructs file-level workspace documents from chunked passages: pure grouping, ordering and
/// metadata cleanup shared by workspace indexing, MCP dual-level serving and incremental reload.
/// </summary>
internal static class WorkspaceChunkCollapse
{
    /// <summary>Whether <paramref name="document"/> is a chunk rather than a whole file.</summary>
    internal static bool IsChunkDocument(SearchDocument document) =>
        document.Fields is { } fields && fields.ContainsKey(TextChunk.ChunkIndexField);

    /// <summary>
    /// Reconstructs file-level documents from a chunked store's passages: groups chunks by source,
    /// orders them by source offset, concatenates their verbatim text and keeps the shared
    /// path/language/is_test metadata.
    /// </summary>
    internal static IReadOnlyList<SearchDocument> CollapseChunksToFiles(IReadOnlyList<SearchDocument> chunks)
    {
        var files = new List<SearchDocument>();
        var groups = new Dictionary<string, List<SearchDocument>>(StringComparer.Ordinal);

        foreach (SearchDocument chunk in chunks)
        {
            string source = SourcePath(chunk);

            if (!groups.TryGetValue(source, out List<SearchDocument>? list))
            {
                list = new List<SearchDocument>();
                groups[source] = list;
            }

            list.Add(chunk);
        }

        foreach ((string source, List<SearchDocument> sourceChunks) in groups)
            files.Add(CollapseChunkGroup(source, sourceChunks));

        return files;
    }

    /// <summary>Reconstructs one file-level document from the chunks of a single source, ordered by offset.</summary>
    internal static SearchDocument CollapseChunkGroup(string source, List<SearchDocument> sourceChunks)
    {
        sourceChunks.Sort((left, right) =>
        {
            int leftStart = ChunkStart(left);
            int rightStart = ChunkStart(right);
            int byStart = leftStart.CompareTo(rightStart);
            return byStart != 0 ? byStart : string.CompareOrdinal(left.Id, right.Id);
        });

        var text = new StringBuilder();
        foreach (SearchDocument chunk in sourceChunks)
            text.Append(chunk.Text);

        IReadOnlyDictionary<string, string>? sourceFields = sourceChunks[0].Fields;
        var fields = sourceFields is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(sourceFields, StringComparer.Ordinal);
        fields.Remove(TextChunk.ChunkIndexField);
        fields.Remove(TextChunk.ChunkStartField);
        fields.Remove(TextChunk.ChunkLengthField);
        fields.Remove("page");
        fields.Remove("sheet");
        fields.Remove("range");
        fields.Remove("slide");
        fields.Remove("heading");
        fields["path"] = source;
        fields["filename"] = WorkspaceMetadata.FileName(source);
        fields["extension"] = WorkspaceMetadata.Extension(source);
        fields["line_start"] = "1";
        fields["line_end"] = WorkspaceMetadata.LineNumberAt(text.ToString(), Math.Max(0, text.Length - 1))
            .ToString(CultureInfo.InvariantCulture);

        return new SearchDocument(source, text.ToString(), fields, sourceChunks[0].Category, sourceChunks[0].TextFields);
    }

    /// <summary>The source path a chunk belongs to: its <c>source</c> field, else the id before <c>#</c>.</summary>
    internal static string SourcePath(SearchDocument chunk) =>
        chunk.Fields is { } fields
        && fields.TryGetValue(TextChunk.SourceField, out string? value)
        && !string.IsNullOrEmpty(value)
            ? value
            : chunk.Id.Split('#')[0];

    private static int ChunkStart(SearchDocument chunk)
    {
        if (chunk.Fields is { } fields
            && fields.TryGetValue(TextChunk.ChunkStartField, out string? startText)
            && int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int start)
            && start >= 0)
            return start;

        return int.MaxValue;
    }
}
