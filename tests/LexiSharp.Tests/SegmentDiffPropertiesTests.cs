using System.Linq;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Cli;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Properties for the pure document-set diff used by <c>segment sync</c>: applying the diff to the
/// stored corpus must reproduce the target corpus, including metadata-only changes.
/// </summary>
public class SegmentDiffPropertiesTests
{
    private static readonly string[] Ids = ["a.md#0", "a.md#1", "b.md#0", "c.md#0"];
    private static readonly string[] Texts = ["alpha", "beta", "alpha beta"];
    private static readonly string[] Paths = ["a.md", "b.md", "c.md"];

    private static Gen<SearchDocument> Document() =>
        from id in Gen.Elements(Ids)
        from text in Gen.Elements(Texts)
        from fields in Gen.Choose(0, 3)
        from category in Gen.Elements(new string?[] { null, "tech", "food" })
        select new SearchDocument(
            id,
            text,
            fields == 0
                ? null
                : new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["path"] = id.Split('#')[0],
                    ["title"] = fields == 1 ? "TitleA" : "TitleB",
                    ["extra"] = fields == 2 ? "yes" : "no",
                },
            category,
            fields == 3
                ? new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = "Heading" }
                : null);

    private static Gen<Dictionary<string, SearchDocument>> Corpus() =>
        from count in Gen.Choose(0, 6)
        from documents in Gen.ArrayOf(Document(), count)
        select (documents.GroupBy(document => document.Id, StringComparer.Ordinal)
            .ToDictionary(entry => entry.Key, entry => entry.Last(), StringComparer.Ordinal));

    [Property(MaxTest = 100)]
    public Property ComputeDiff_ApplyingToExistingYieldsNext() =>
        Prop.ForAll(
            Arb.From(from existing in Corpus() from next in Corpus() select (Existing: existing, Next: next)),
            sample =>
            {
                SegmentDiffResult diff = SegmentDiff.ComputeDiff(sample.Existing, sample.Next);

                var actual = new Dictionary<string, SearchDocument>(sample.Existing, StringComparer.Ordinal);

                foreach (string id in diff.RemovedIds)
                    actual.Remove(id);

                foreach (SearchDocument document in diff.UpsertedDocuments)
                    actual[document.Id] = document;

                if (actual.Count != sample.Next.Count
                    || diff.Added + diff.Updated != diff.UpsertedDocuments.Count
                    || diff.Changes != diff.RemovedIds.Count + diff.UpsertedDocuments.Count
                    || diff.Added + diff.Updated + diff.Unchanged != sample.Next.Count)
                    return false;

                foreach ((string id, SearchDocument wanted) in sample.Next)
                    if (!actual.TryGetValue(id, out SearchDocument? got)
                        || !SegmentDiff.DocumentsEqual(got, wanted))
                        return false;

                return true;
            });

    [Property(MaxTest = 100)]
    public Property ComputeDiff_DetectsMetadataOnlyChanges() =>
        Prop.ForAll(Arb.From(Document()), document =>
        {
            var existing = new Dictionary<string, SearchDocument>(StringComparer.Ordinal) { [document.Id] = document };
            var revisedFields = document.Fields is null
                ? new Dictionary<string, string>(StringComparer.Ordinal) { ["meta_changed"] = "1" }
                : new Dictionary<string, string>(document.Fields, StringComparer.Ordinal) { ["meta_changed"] = "1" };
            var next = new Dictionary<string, SearchDocument>(StringComparer.Ordinal)
            {
                [document.Id] = document with { Fields = revisedFields },
            };

            SegmentDiffResult diff = SegmentDiff.ComputeDiff(existing, next);
            return diff.Updated == 1
                && diff.Added == 0
                && diff.Unchanged == 0
                && diff.UpsertedDocuments.Count == 1;
        });

    [Property(MaxTest = 100)]
    public Property MergeNext_KeepsUnchangedSourcesAndReplacesReloadedOnes() =>
        Prop.ForAll(
            Arb.From(
                from existing in Corpus()
                from reloadCount in Gen.Choose(0, 3)
                from loadedCount in Gen.Choose(0, 3)
                from reloadPaths in Gen.ArrayOf(Gen.Elements(Paths), reloadCount)
                from loaded in Gen.ArrayOf(Document(), loadedCount)
                select (Existing: existing, ReloadPaths: reloadPaths, Loaded: loaded)),
            sample =>
            {
                var loadedById = sample.Loaded.GroupBy(document => document.Id, StringComparer.Ordinal)
                    .ToDictionary(entry => entry.Key, entry => entry.Last(), StringComparer.Ordinal);
                var next = SegmentDiff.MergeNext(sample.Existing.Values, sample.ReloadPaths, sample.Loaded);

                foreach ((string id, SearchDocument wanted) in loadedById)
                    if (!next.TryGetValue(id, out SearchDocument? got)
                        || !SegmentDiff.DocumentsEqual(got, wanted))
                        return false;

                foreach ((string id, SearchDocument document) in sample.Existing)
                {
                    bool reloadedSource = sample.ReloadPaths.Contains(SegmentDiff.SourcePath(document));
                    bool overwritten = loadedById.ContainsKey(id);
                    bool present = next.TryGetValue(id, out SearchDocument? got);

                    if (reloadedSource && !overwritten && present)
                        return false;

                    if (!reloadedSource && !overwritten
                        && (!present || !SegmentDiff.DocumentsEqual(got!, document)))
                        return false;
                }

                return true;
            });

    [Fact]
    public void SourcePath_PrefersPathFieldAndFallsBackToIdPrefix()
    {
        Assert.Equal("docs/a.md", SegmentDiff.SourcePath(new SearchDocument(
            "docs/a.md#0", "text", new Dictionary<string, string> { ["path"] = "docs/a.md" })));
        Assert.Equal("docs/a.md", SegmentDiff.SourcePath(new SearchDocument("docs/a.md#0", "text")));
    }
}
