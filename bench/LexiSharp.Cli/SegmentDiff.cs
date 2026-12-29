using LexiSharp.Core;
using LexiSharp.Indexing;

namespace LexiSharp.Cli;

internal sealed record SegmentDiffResult(
    List<string> RemovedIds,
    List<SearchDocument> UpsertedDocuments,
    int Added,
    int Updated,
    int Unchanged)
{
    internal int Changes => RemovedIds.Count + UpsertedDocuments.Count;
}

/// <summary>
/// Pure document-set diffing for <c>segment sync</c>: carries unchanged sources over from the
/// stored corpus, then computes the exact additions, replacements and removals against the live
/// store. No filesystem or index I/O: all inputs are explicit so the invariants are testable.
/// </summary>
internal static class SegmentDiff
{
    internal static string SourcePath(SearchDocument document) =>
        document.Fields is { } fields
        && fields.TryGetValue("path", out string? path)
        && !string.IsNullOrEmpty(path)
            ? path
            : document.Id.Split('#')[0];

    internal static bool DocumentsEqual(SearchDocument left, SearchDocument right)
    {
        if (!string.Equals(left.Text, right.Text, StringComparison.Ordinal)
            || !string.Equals(left.Category, right.Category, StringComparison.Ordinal))
            return false;

        return FieldsEqual(left.Fields, right.Fields) && FieldsEqual(left.TextFields, right.TextFields);
    }

    internal static Dictionary<string, SearchDocument> MergeNext(
        IEnumerable<SearchDocument> existing,
        IReadOnlyCollection<string>? reloadPaths,
        IEnumerable<SearchDocument> loaded)
    {
        var next = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);

        if (reloadPaths is null)
        {
            foreach (SearchDocument document in loaded)
                next[document.Id] = document;

            return next;
        }

        // Documents from unchanged files are carried over, so only changed files are compared.
        foreach (SearchDocument document in existing)
            if (!reloadPaths.Contains(SourcePath(document)))
                next[document.Id] = document;

        foreach (SearchDocument document in loaded)
            next[document.Id] = document;

        return next;
    }

    internal static SegmentDiffResult ComputeDiff(
        IReadOnlyDictionary<string, SearchDocument> existing,
        IReadOnlyDictionary<string, SearchDocument> next)
    {
        var removedIds = new List<string>();
        var upserted = new List<SearchDocument>();
        int added = 0;
        int unchanged = 0;

        foreach (string id in existing.Keys)
            if (!next.ContainsKey(id))
                removedIds.Add(id);

        foreach ((string id, SearchDocument document) in next)
        {
            if (!existing.TryGetValue(id, out SearchDocument? previous))
            {
                upserted.Add(document);
                added++;
            }
            else if (!DocumentsEqual(previous, document))
            {
                upserted.Add(document);
            }
            else
            {
                unchanged++;
            }
        }

        return new SegmentDiffResult(removedIds, upserted, added, upserted.Count - added, unchanged);
    }

    private static bool FieldsEqual(
        IReadOnlyDictionary<string, string>? left,
        IReadOnlyDictionary<string, string>? right)
    {
        if (ReferenceEquals(left, right))
            return true;

        if (left is null || right is null || left.Count != right.Count)
            return false;

        foreach ((string key, string value) in left)
            if (!right.TryGetValue(key, out string? other)
                || !string.Equals(value, other, StringComparison.Ordinal))
                return false;

        return true;
    }
}
