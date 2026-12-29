using System.Text.Json;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Cli;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Properties for the incremental MCP watch machinery: the delta log's merged semantics, the
/// diff/inverse invariant, the vector snapshot round trip, and ApplyChanges against a plain
/// reference dictionary across arbitrary sequences of additions, replacements and removals.
/// </summary>
public class McpWatchPropertiesTests
{
    private static readonly string[] Ids = ["a", "b", "c", "d", "e"];
    private static readonly string[] Texts = ["alpha", "beta", "gamma", "alpha beta"];

    private static Gen<string[]> IdSubset() =>
        from mask in Gen.ArrayOf(Gen.Choose(0, 2), Ids.Length)
        select Ids.Where((_, index) => mask[index] != 0).ToArray();

    private static Gen<SearchDocument[]> Corpus() =>
        from ids in IdSubset()
        from texts in Gen.ArrayOf(Gen.Elements(Texts), ids.Length)
        from flags in Gen.ArrayOf(Gen.Choose(0, 1), ids.Length)
        select ids.Select((id, index) => new SearchDocument(
            id,
            texts[index],
            flags[index] == 1
                ? new Dictionary<string, string> { ["path"] = id + ".md" }
                : null)).ToArray();

    private static int DocumentCount(McpServer server)
    {
        string request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "stats" },
        });

        using JsonDocument json = JsonDocument.Parse(server.HandleMessage(request)!);
        return json.RootElement.GetProperty("result")
            .GetProperty("structuredContent").GetProperty("documents").GetInt32();
    }

    [Property(MaxTest = 60)]
    public Property DeltaLog_MergeMatchesSequentialReplayFromEveryCursor() =>
        Prop.ForAll(
            Arb.From(
                from count in Gen.Choose(1, 12)
                from steps in Gen.ArrayOf(
                    from removed in IdSubset()
                    from upserted in IdSubset()
                    select (Removed: removed, Upserted: upserted),
                    count)
                select steps),
            steps =>
            {
                using var store = TempDirectory.Create("lexisharp-prop-delta");

                foreach ((string[] removed, string[] upserted) in steps)
                    SegmentCommands.AppendDelta(store.Path, removed, upserted);

                for (int cursor = 0; cursor < steps.Length; cursor++)
                {
                    var expected = new HashSet<string>(StringComparer.Ordinal);

                    for (int i = cursor; i < steps.Length; i++)
                    {
                        expected.ExceptWith(steps[i].Removed);
                        expected.UnionWith(steps[i].Upserted);
                    }

                    bool read = SegmentCommands.TryReadDeltasSince(
                        store.Path, cursor,
                        out List<string> removed, out List<string> upserted, out long version);

                    if (!read || version != steps.Length
                        || removed.Intersect(upserted, StringComparer.Ordinal).Any()
                        || !new HashSet<string>(upserted, StringComparer.Ordinal).SetEquals(expected))
                        return false;
                }

                return !SegmentCommands.TryReadDeltasSince(
                    store.Path, steps.Length, out _, out _, out _);
            });

    [Property(MaxTest = 100)]
    public Property Diff_ApplyingChangeToServedYieldsNext() =>
        Prop.ForAll(
            Arb.From(from served in Corpus() from next in Corpus() select (Served: served, Next: next)),
            pair =>
            {
                McpCorpusChange change = McpCorpusReloader.Diff(pair.Served, pair.Next);
                var state = pair.Served.ToDictionary(document => document.Id, StringComparer.Ordinal);

                foreach (string id in change.RemovedIds)
                    state.Remove(id);

                foreach (SearchDocument document in change.UpsertedDocuments)
                    state[document.Id] = document;

                var expected = pair.Next.ToDictionary(document => document.Id, StringComparer.Ordinal);

                if (state.Count != expected.Count)
                    return false;

                foreach ((string id, SearchDocument document) in expected)
                {
                    if (!state.TryGetValue(id, out SearchDocument? actual)
                        || !SegmentDiff.DocumentsEqual(actual, document))
                        return false;
                }

                return true;
            });

    [Property(MaxTest = 100)]
    public Property VectorSnapshotFile_RoundTripsDocumentsVectorsSignatureAndVersion() =>
        Prop.ForAll(
            Arb.From(
                from count in Gen.Choose(0, 6)
                from ids in Gen.ArrayOf(Gen.Elements(Ids), count)
                from texts in Gen.ArrayOf(Gen.Elements(Texts), count)
                from dimensions in Gen.ArrayOf(Gen.Choose(1, 6), count)
                from matrices in Gen.ArrayOf(Gen.ArrayOf(Gen.Choose(-100, 100), 6), count)
                from signature in Gen.Elements("model-v1", "model-v2")
                from version in Gen.Choose(0, 1000)
                select (Entries: Enumerable.Range(0, count).Select(index => new VectorIndexEntry(
                        new SearchDocument(ids[index], texts[index]),
                        matrices[index].Take(dimensions[index]).Select(x => x / 10f).ToArray())).ToList(),
                    Signature: signature,
                    Version: version)),
            sample =>
            {
                using var temp = TempDirectory.Create("lexisharp-prop-vectors");
                string path = Path.Combine(temp.Path, "nested", "embeddings.bin");
                var snapshot = new VectorIndexSnapshot(sample.Entries, sample.Signature);

                VectorSnapshotFile.Save(path, snapshot, sample.Version);
                // Saving again must overwrite atomically, not leave the first snapshot behind.
                VectorSnapshotFile.Save(path, snapshot, sample.Version + 1);
                VectorIndexSnapshot? loaded = VectorSnapshotFile.TryLoad(path, out long version);

                if (loaded is null || version != sample.Version + 1
                    || loaded.EmbeddingSignature != sample.Signature
                    || loaded.Entries.Count != sample.Entries.Count)
                    return false;

                for (int i = 0; i < sample.Entries.Count; i++)
                {
                    VectorIndexEntry expected = sample.Entries[i];
                    VectorIndexEntry actual = loaded.Entries[i];

                    if (actual.Document.Id != expected.Document.Id
                        || actual.Document.Text != expected.Document.Text
                        || actual.Vector.Length != expected.Vector.Length
                        || !actual.Vector.Span.SequenceEqual(expected.Vector.Span))
                        return false;
                }

                return true;
            });

    [Property(MaxTest = 60)]
    public Property ApplyChanges_TracksAReferenceDictionaryAcrossArbitrarySequences() =>
        Prop.ForAll(
            Arb.From(
                from count in Gen.Choose(1, 8)
                from steps in Gen.ArrayOf(
                    from removed in IdSubset()
                    from upserted in Corpus()
                    select (Removed: removed, Upserted: upserted),
                    count)
                select steps),
            steps =>
            {
                var expected = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);
                var server = new McpServer([], Tokenizer.Default, "default");

                foreach ((string[] removed, SearchDocument[] upserted) in steps)
                {
                    server.ApplyChanges(new McpCorpusChange(removed, upserted));

                    foreach (string id in removed)
                        expected.Remove(id);

                    foreach (SearchDocument document in upserted)
                        expected[document.Id] = document;

                    if (DocumentCount(server) != expected.Count)
                        return false;

                    foreach (string id in Ids)
                    {
                        string? response = server.HandleMessage(JsonSerializer.Serialize(new
                        {
                            jsonrpc = "2.0",
                            id = 1,
                            method = "tools/call",
                            @params = new { name = "fetch", arguments = new { id } },
                        }));

                        if (response is null)
                            return false;

                        using JsonDocument json = JsonDocument.Parse(response);
                        JsonElement result = json.RootElement.GetProperty("result");

                        if (expected.TryGetValue(id, out SearchDocument? wanted))
                        {
                            if (result.GetProperty("isError").GetBoolean()
                                || result.GetProperty("structuredContent").GetProperty("text").GetString()
                                    != wanted.Text)
                                return false;
                        }
                        else if (!result.GetProperty("isError").GetBoolean())
                        {
                            return false;
                        }
                    }
                }

                return true;
            });
}
