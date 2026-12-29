using System.Globalization;
using LexiSharp.Core;

namespace LexiSharp.Cli;

/// <summary>
/// Pure passage selection for MCP dual-level context: file-level hits decide which files matter
/// and in what order, while passage hits supply up to <see cref="MaxPassagesPerFile"/> cited spans
/// per file, with a deterministic fallback to the file's first chunk when no passage matched.
/// </summary>
internal static class PassageSelection
{
    internal const int MaxPassagesPerFile = 3;

    /// <summary>The source path a passage belongs to: its <c>source</c> field, else the id before <c>#</c>.</summary>
    internal static string PassageSource(SearchDocument passage) =>
        passage.Fields is { } fields
        && fields.TryGetValue(TextChunk.SourceField, out string? source)
        && !string.IsNullOrEmpty(source)
            ? source
            : passage.Id.Split('#')[0];

    /// <summary>The file path of a file-level hit: its <c>path</c> field, else its passage source.</summary>
    internal static string FileSource(SearchDocument file) =>
        file.Fields is { } fields
        && fields.TryGetValue("path", out string? path)
        && !string.IsNullOrEmpty(path)
            ? path
            : PassageSource(file);

    /// <summary>
    /// Selects cited passages for <paramref name="fileHits"/> in file-rank order. Each file keeps
    /// at most <see cref="MaxPassagesPerFile"/> unique passage hits, scored with the file's score;
    /// when a file has no passage hit, its first chunk by <c>chunk_index</c> is selected instead.
    /// </summary>
    internal static IReadOnlyList<SearchResult> Select(
        IReadOnlyList<SearchResult> fileHits,
        IReadOnlyList<SearchResult> passageHits,
        IReadOnlyDictionary<string, List<SearchDocument>>? passagesBySource)
    {
        if (fileHits.Count == 0)
            return fileHits;

        var bySource = new Dictionary<string, List<SearchResult>>(StringComparer.Ordinal);

        foreach (SearchResult hit in passageHits)
        {
            string source = PassageSource(hit.Document);

            if (!bySource.TryGetValue(source, out List<SearchResult>? list))
            {
                list = new List<SearchResult>();
                bySource[source] = list;
            }

            list.Add(hit);
        }

        var selected = new List<SearchResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (SearchResult fileHit in fileHits)
        {
            string source = FileSource(fileHit.Document);
            int added = 0;

            if (bySource.TryGetValue(source, out List<SearchResult>? chunkHits))
            {
                foreach (SearchResult chunkHit in chunkHits)
                {
                    if (seen.Add(chunkHit.DocumentId))
                    {
                        selected.Add(new SearchResult(chunkHit.DocumentId, fileHit.Score, chunkHit.Document));
                        added++;
                    }

                    if (added >= MaxPassagesPerFile)
                        break;
                }
            }

            if (added == 0
                && passagesBySource is not null
                && passagesBySource.TryGetValue(source, out List<SearchDocument>? fallback)
                && fallback.Count > 0)
            {
                SearchDocument first = fallback.OrderBy(passage => ChunkOrder(passage)).First();

                if (seen.Add(first.Id))
                    selected.Add(new SearchResult(first.Id, fileHit.Score, first));
            }
        }

        return selected;
    }

    private static int ChunkOrder(SearchDocument passage)
    {
        if (passage.Fields is { } fields
            && fields.TryGetValue(TextChunk.ChunkIndexField, out string? text)
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
            return index;

        return 0;
    }
}
