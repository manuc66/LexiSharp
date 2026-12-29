using System.Text.Json;
using LexiSharp.Cli;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using Xunit;
using CliProgram = LexiSharp.Cli.Program;

namespace LexiSharp.Tests;

[Collection("segment-cli")]
public sealed class McpReloadTests
{
    private static string StatsCall(McpServer server)
    {
        string request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "stats" },
        });

        return server.HandleMessage(request)!;
    }

    private static int DocumentCount(McpServer server)
    {
        using JsonDocument document = JsonDocument.Parse(StatsCall(server));
        return document.RootElement.GetProperty("result")
            .GetProperty("structuredContent").GetProperty("documents").GetInt32();
    }

    private static JsonElement Search(McpServer server, string query)
    {
        string request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "search", arguments = new { query } },
        });

        string? response = server.HandleMessage(request);
        Assert.NotNull(response);
        using JsonDocument document = JsonDocument.Parse(response!);
        return document.RootElement.Clone();
    }

    private static McpServer BuildFromDirectory(string directory)
    {
        (IReadOnlyList<SearchDocument> files, IReadOnlyList<SearchDocument>? passages) =
            CliProgram.LoadWorkspaceCorpusDual(directory, includeDocuments: false);
        return CliProgram.CreateServer(files, Tokenizer.Default, "default", null, 10, null, 1.0, passages);
    }

    private static McpServer BuildFromStore(string store)
    {
        Assert.True(SegmentCommands.TryReadStore(
            store, out Tokenizer tokenizer, out string analyzer, out IReadOnlyList<SearchDocument> documents));

        bool chunked = documents.Any(WorkspaceChunkCollapse.IsChunkDocument);
        IReadOnlyList<SearchDocument>? passages = chunked ? documents : null;
        IReadOnlyList<SearchDocument> files = chunked
            ? WorkspaceChunkCollapse.CollapseChunksToFiles(documents)
            : documents;

        return CliProgram.CreateServer(files, tokenizer, analyzer, null, 10, null, 1.0, passages);
    }

    private static async Task WaitForDocumentCount(McpServer server, int expected)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (DocumentCount(server) >= expected)
                return;

            await Task.Delay(100);
        }

        Assert.Fail($"the incremental update never reached {expected} documents");
    }

    [Fact]
    public void ApplyChangesAddsUpdatesAndRemovesFileDocuments()
    {
        var alpha = new SearchDocument("alpha.md", "AlphaRareToken");
        var beta = new SearchDocument("beta.md", "BetaRareToken");
        var server = new McpServer([alpha], Tokenizer.Default, "default");

        server.ApplyChanges(new McpCorpusChange([], [beta]));
        Assert.Equal(2, DocumentCount(server));
        Assert.Contains("beta.md", Search(server, "BetaRareToken").GetRawText(), StringComparison.Ordinal);

        var revised = new SearchDocument("beta.md", "RevisedRareToken");
        server.ApplyChanges(new McpCorpusChange([], [revised]));
        Assert.Equal(2, DocumentCount(server));
        Assert.Contains("RevisedRareToken", Search(server, "RevisedRareToken").GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, Search(server, "BetaRareToken").GetProperty("result")
            .GetProperty("structuredContent").GetProperty("count").GetInt32());

        server.ApplyChanges(new McpCorpusChange(["alpha.md"], []));
        Assert.Equal(1, DocumentCount(server));
        Assert.Equal(0, Search(server, "AlphaRareToken").GetProperty("result")
            .GetProperty("structuredContent").GetProperty("count").GetInt32());
    }

    [Fact]
    public void ApplyChangesRebuildsTheCollapsedFileWhenChunksChange()
    {
        var first = new SearchDocument(
            "notes.md#0",
            "AlphaRareToken\n",
            new Dictionary<string, string>
            {
                ["path"] = "notes.md",
                [LexiSharp.Core.TextChunk.ChunkIndexField] = "0",
                [LexiSharp.Core.TextChunk.ChunkStartField] = "0",
                [LexiSharp.Core.TextChunk.ChunkLengthField] = "15",
            });
        var server = new McpServer(
            [new SearchDocument("notes.md", first.Text)],
            Tokenizer.Default,
            "default",
            passages: [first]);

        var second = new SearchDocument(
            "notes.md#1",
            "BetaRareToken\n",
            new Dictionary<string, string>
            {
                ["path"] = "notes.md",
                [LexiSharp.Core.TextChunk.ChunkIndexField] = "1",
                [LexiSharp.Core.TextChunk.ChunkStartField] = "15",
                [LexiSharp.Core.TextChunk.ChunkLengthField] = "14",
            });

        server.ApplyChanges(new McpCorpusChange([], [second]));

        Assert.Equal(1, DocumentCount(server));
        string search = Search(server, "BetaRareToken").GetRawText();
        Assert.True(search.Contains("notes.md", StringComparison.Ordinal), search);

        string context = server.HandleMessage(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = "context", arguments = new { query = "BetaRareToken" } },
        }))!;
        Assert.Contains("BetaRareToken", context, StringComparison.Ordinal);

        server.ApplyChanges(new McpCorpusChange(["notes.md#0", "notes.md#1"], []));
        Assert.Equal(0, DocumentCount(server));
        Assert.Equal(0, Search(server, "BetaRareToken").GetProperty("result")
            .GetProperty("structuredContent").GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task DirectoryWatchAppliesAnIncrementalDiffWithoutWritingToStdout()
    {
        using var corpus = TempDirectory.Create("lexisharp-mcp-corpus");
        using var store = TempDirectory.Create("lexisharp-mcp-store");
        File.WriteAllText(Path.Combine(corpus.Path, "alpha.md"), "# Alpha\n\n note AlphaRareToken");

        Assert.Equal(0, CliProgram.Main([
            "segment", "build", corpus.Path, "--store", store.Path, "--workspace",
        ]));

        McpServer server = BuildFromStore(store.Path);
        int initialCount = DocumentCount(server);
        TextWriter previousOut = Console.Out;
        TextWriter previousError = Console.Error;
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);

            using var reloader = McpCorpusReloader.ForDirectory(
                corpus.Path, store.Path, server, [], noDefaultExcludes: false, includeDocuments: false);

            await Task.Delay(300);
            File.WriteAllText(Path.Combine(corpus.Path, "beta.md"), "# Beta\n\n note BetaRareToken");
            await WaitForDocumentCount(server, initialCount + 1);

            string search = Search(server, "BetaRareToken").GetRawText();
            Assert.True(search.Contains("beta.md", StringComparison.Ordinal), search);
            Assert.Equal(string.Empty, stdout.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    [Fact]
    public void SignatureCacheSkipsUnchangedFilesAndDiffsOnlyNewOnes()
    {
        using var corpus = TempDirectory.Create("lexisharp-mcp-sig-corpus");
        using var store = TempDirectory.Create("lexisharp-mcp-sig-store");
        string signatures = Path.Combine(store.Path, "files.json");
        string alpha = Path.Combine(corpus.Path, "alpha.md");
        File.WriteAllText(alpha, "# Alpha\n\n note AlphaRareToken\n");

        Assert.Equal(0, CliProgram.Main(["segment", "build", corpus.Path, "--store", store.Path, "--workspace"]));
        Assert.True(SegmentCommands.TryReadStore(store.Path, out _, out _, out _));

        // First sync with a fresh signature cache loads everything and writes signatures.
        SegmentCommands.Sync(store.Path, corpus.Path, workspace: true, [], false,
            output: TextWriter.Null, signatureCachePath: signatures);
        Assert.True(File.Exists(signatures));

        // Touching the file without changing its content produces no diff.
        File.SetLastWriteTimeUtc(alpha, DateTime.UtcNow.AddMinutes(1));
        int touchedRemoved = -1, touchedUpserted = -1;
        SegmentCommands.Sync(store.Path, corpus.Path, workspace: true, [], false,
            onDiff: (removed, upserted) => { touchedRemoved = removed.Count; touchedUpserted = upserted.Count; },
            output: TextWriter.Null, signatureCachePath: signatures);
        Assert.Equal(0, touchedRemoved);
        Assert.Equal(0, touchedUpserted);

        // Adding one file emits only that file's chunk(s).
        File.WriteAllText(Path.Combine(corpus.Path, "beta.md"), "# Beta\n\n note BetaRareToken\n");
        var addedIds = new List<string>();
        SegmentCommands.Sync(store.Path, corpus.Path, workspace: true, [], false,
            onDiff: (_, upserted) => addedIds.AddRange(upserted.Select(d => d.Id)),
            output: TextWriter.Null, signatureCachePath: signatures);
        Assert.NotEmpty(addedIds);
        Assert.All(addedIds, id => Assert.StartsWith("beta.md#", id, StringComparison.Ordinal));
    }

    [Fact]
    public void FailedDiffApplicationLeavesTheStoreAndSignatureCacheUntouched()
    {
        using var corpus = TempDirectory.Create("lexisharp-mcp-fail-corpus");
        using var store = TempDirectory.Create("lexisharp-mcp-fail-store");
        string signatures = Path.Combine(store.Path, "files.json");
        File.WriteAllText(Path.Combine(corpus.Path, "alpha.md"), "# Alpha\n\n note AlphaRareToken\n");

        Assert.Equal(0, CliProgram.Main(["segment", "build", corpus.Path, "--store", store.Path, "--workspace"]));
        SegmentCommands.Sync(store.Path, corpus.Path, workspace: true, [], false,
            output: TextWriter.Null, signatureCachePath: signatures);

        File.WriteAllText(Path.Combine(corpus.Path, "beta.md"), "# Beta\n\n note BetaRareToken\n");
        string signaturesBefore = File.ReadAllText(signatures);
        long versionBefore = SegmentCommands.CurrentDeltaVersion(store.Path);

        Assert.Throws<InvalidOperationException>(() => SegmentCommands.Sync(
            store.Path, corpus.Path, workspace: true, [], false,
            onDiff: (_, _) => throw new InvalidOperationException("boom"),
            output: TextWriter.Null, signatureCachePath: signatures));
        Assert.Equal(signaturesBefore, File.ReadAllText(signatures));
        Assert.Equal(versionBefore, SegmentCommands.CurrentDeltaVersion(store.Path));

        var applied = new List<string>();
        SegmentCommands.Sync(store.Path, corpus.Path, workspace: true, [], false,
            onDiff: (_, upserted) => applied.AddRange(upserted.Select(d => d.Id)),
            output: TextWriter.Null, signatureCachePath: signatures);
        Assert.NotEmpty(applied);
        Assert.All(applied, id => Assert.StartsWith("beta.md#", id, StringComparison.Ordinal));
    }

    [Fact]
    public void MetadataOnlyEditProducesADiff()
    {
        using var corpus = TempDirectory.Create("lexisharp-mcp-meta-corpus");
        using var store = TempDirectory.Create("lexisharp-mcp-meta-store");
        string signatures = Path.Combine(store.Path, "files.json");
        string alpha = Path.Combine(corpus.Path, "alpha.md");
        File.WriteAllText(alpha, "---\ntitle: OldTitle\n---\n\n note AlphaRareToken\n");

        Assert.Equal(0, CliProgram.Main(["segment", "build", corpus.Path, "--store", store.Path, "--workspace"]));
        SegmentCommands.Sync(store.Path, corpus.Path, workspace: true, [], false,
            output: TextWriter.Null, signatureCachePath: signatures);

        File.WriteAllText(alpha, "---\ntitle: NewTitle\n---\n\n note AlphaRareToken\n");
        var upserted = new List<string>();
        SegmentCommands.Sync(store.Path, corpus.Path, workspace: true, [], false,
            onDiff: (_, docs) => upserted.AddRange(docs.Select(d => d.Id)),
            output: TextWriter.Null, signatureCachePath: signatures);
        Assert.NotEmpty(upserted);
    }

    [Fact]
    public void HashVerificationCatchesSameMtimeSameSizeModification()
    {
        using var corpus = TempDirectory.Create("lexisharp-mcp-hash-corpus");
        using var store = TempDirectory.Create("lexisharp-mcp-hash-store");
        string signatures = Path.Combine(store.Path, "files.json");
        string alpha = Path.Combine(corpus.Path, "alpha.md");
        File.WriteAllText(alpha, "# Alpha\n\n note AlphaRareToken\n");

        Assert.Equal(0, CliProgram.Main(["segment", "build", corpus.Path, "--store", store.Path, "--workspace"]));
        SegmentCommands.Sync(store.Path, corpus.Path, workspace: true, [], false,
            output: TextWriter.Null, signatureCachePath: signatures, verifyHashes: true);

        var before = CliProgram.ResolveChangedFiles(
            corpus.Path, [], true, false,
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, CliProgram.FileSignature>>(
                File.ReadAllText(signatures))!,
            verifyHashes: true);
        Assert.Empty(before.ChangedPaths);

        // Same length, same mtime: only the content hash can see this.
        string original = File.ReadAllText(alpha);
        DateTime mtime = File.GetLastWriteTimeUtc(alpha);
        File.WriteAllText(alpha, original.Replace("AlphaRareToken", "ZebraRareToken"));
        File.SetLastWriteTimeUtc(alpha, mtime);

        var after = CliProgram.ResolveChangedFiles(
            corpus.Path, [], true, false,
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, CliProgram.FileSignature>>(
                File.ReadAllText(signatures))!,
            verifyHashes: true);
        Assert.Single(after.ChangedPaths);
    }

    [Fact]
    public void VectorSnapshotFileRoundTripsAndRefusesSignatureMismatch()
    {
        using var temp = TempDirectory.Create("lexisharp-mcp-vectors");
        string path = Path.Combine(temp.Path, "embeddings.bin");
        var entry = new VectorIndexEntry(
            new SearchDocument("a.md", "AlphaRareToken", new Dictionary<string, string> { ["path"] = "a.md" }),
            new float[] { 0.1f, 0.2f, 0.3f });
        var snapshot = new VectorIndexSnapshot([entry], "model-v1");

        VectorSnapshotFile.Save(path, snapshot, deltaVersion: 7);
        VectorIndexSnapshot? loaded = VectorSnapshotFile.TryLoad(path, out long loadedVersion);
        Assert.NotNull(loaded);
        Assert.Equal(7, loadedVersion);
        Assert.Equal("model-v1", loaded!.EmbeddingSignature);
        Assert.Single(loaded.Entries);
        Assert.Equal("a.md", loaded.Entries[0].Document.Id);
        Assert.Equal(3, loaded.Entries[0].Vector.Length);
        Assert.Equal(0.2f, loaded.Entries[0].Vector.Span[1]);

        var engine = new InMemoryVectorSearchEngine(new SignedProvider("model-v2", 3));
        Assert.Throws<InvalidOperationException>(() => engine.ImportSnapshot(loaded, allowSignatureMismatch: false));

        var matching = new InMemoryVectorSearchEngine(new SignedProvider("model-v1", 3));
        matching.ImportSnapshot(loaded, allowSignatureMismatch: false);
        Assert.Equal(1, matching.Count);
    }

    private sealed class SignedProvider(string signature, int dimension)
        : IEmbeddingProvider, IEmbeddingSignatureProvider
    {
        public int Dimension => dimension;
        public string EmbeddingSignature => signature;

        public Task<ReadOnlyMemory<float>> GetTextEmbeddingAsync(
            string text, EmbeddingUse use, CancellationToken cancellationToken = default) =>
            Task.FromResult<ReadOnlyMemory<float>>(new float[dimension]);
    }

    [Fact]
    public void DeltaLogSupportsTwoIndependentReaders()
    {
        using var store = TempDirectory.Create("lexisharp-mcp-delta");
        SegmentCommands.AppendDelta(store.Path, [], ["alpha.md#0"]);
        Assert.Equal(1, SegmentCommands.CurrentDeltaVersion(store.Path));

        Assert.True(SegmentCommands.TryReadDeltasSince(store.Path, 0,
            out var removed1, out var upserted1, out long version1));
        Assert.Empty(removed1);
        Assert.Equal(["alpha.md#0"], upserted1);
        Assert.Equal(1, version1);

        SegmentCommands.AppendDelta(store.Path, ["alpha.md#0"], ["beta.md#0"]);
        Assert.True(SegmentCommands.TryReadDeltasSince(store.Path, 1,
            out var removed2, out var upserted2, out long version2));
        Assert.Equal(["alpha.md#0"], removed2);
        Assert.Equal(["beta.md#0"], upserted2);
        Assert.Equal(2, version2);

        // A second server that has applied nothing yet still receives both versions merged.
        Assert.True(SegmentCommands.TryReadDeltasSince(store.Path, 0,
            out var removedBoth, out var upsertedBoth, out long bothVersion));
        Assert.Equal(["alpha.md#0"], removedBoth);
        Assert.Equal(["beta.md#0"], upsertedBoth);
        Assert.Equal(2, bothVersion);

        Assert.False(SegmentCommands.TryReadDeltasSince(store.Path, 2,
            out _, out _, out _));
    }

    [Fact]
    public void ImportVectorSnapshotDropsOrphansAndDefersEmbedding()
    {
        var live = new SearchDocument("live.md", "LiveRareToken");
        var orphan = new SearchDocument("gone.md", "GoneRareToken");
        var provider = new SignedProvider("model-v1", 3);
        var engine = new InMemoryVectorSearchEngine(provider);
        var snapshot = new VectorIndexSnapshot(
            [
                new VectorIndexEntry(live, new float[] { 0.1f, 0.2f, 0.3f }),
                new VectorIndexEntry(orphan, new float[] { 0.4f, 0.5f, 0.6f }),
            ],
            "model-v1");
        engine.ImportSnapshot(snapshot, allowSignatureMismatch: false);

        VectorIndexSnapshot filtered = McpServer.FilterToLive(snapshot, ["live.md"]);
        Assert.Single(filtered.Entries);
        Assert.Equal("live.md", filtered.Entries[0].Document.Id);

        var server = new McpServer([live], Tokenizer.Default, "default", deferDenseIndexing: true);
        Assert.True(server.HasModel == false);
        server.ImportVectorSnapshot(filtered);
        Assert.Null(server.ExportVectorSnapshot());
    }

    [Fact]
    public void IdleSyncDoesNotRewriteTheStoreOrDelta()
    {
        using var corpus = TempDirectory.Create("lexisharp-mcp-idle-corpus");
        using var store = TempDirectory.Create("lexisharp-mcp-idle-store");
        string signatures = Path.Combine(store.Path, "files.json");
        File.WriteAllText(Path.Combine(corpus.Path, "alpha.md"), "# Alpha\n\n note AlphaRareToken\n");

        Assert.Equal(0, CliProgram.Main(["segment", "build", corpus.Path, "--store", store.Path, "--workspace"]));
        SegmentCommands.Sync(store.Path, corpus.Path, workspace: true, [], false,
            output: TextWriter.Null, signatureCachePath: signatures);

        string manifest = Path.Combine(store.Path, "store.json");
        string delta = Path.Combine(store.Path, "delta.json");
        long manifestBefore = File.GetLastWriteTimeUtc(manifest).Ticks;
        long deltaBefore = File.GetLastWriteTimeUtc(delta).Ticks;
        long versionBefore = SegmentCommands.CurrentDeltaVersion(store.Path);

        SegmentCommands.Sync(store.Path, corpus.Path, workspace: true, [], false,
            output: TextWriter.Null, signatureCachePath: signatures);

        Assert.Equal(manifestBefore, File.GetLastWriteTimeUtc(manifest).Ticks);
        Assert.Equal(deltaBefore, File.GetLastWriteTimeUtc(delta).Ticks);
        Assert.Equal(versionBefore, SegmentCommands.CurrentDeltaVersion(store.Path));
    }

    [Fact]
    public void SegmentAddAndRemovePublishDeltas()
    {
        using var corpus = TempDirectory.Create("lexisharp-mcp-add-corpus");
        using var store = TempDirectory.Create("lexisharp-mcp-add-store");
        File.WriteAllText(Path.Combine(corpus.Path, "alpha.md"), "# Alpha\n\n note AlphaRareToken\n");

        Assert.Equal(0, CliProgram.Main(["segment", "build", corpus.Path, "--store", store.Path, "--workspace"]));
        long versionAfterBuild = SegmentCommands.CurrentDeltaVersion(store.Path);
        Assert.True(versionAfterBuild > 0);

        File.WriteAllText(Path.Combine(corpus.Path, "beta.md"), "# Beta\n\n note BetaRareToken\n");
        Assert.Equal(0, CliProgram.Main(["segment", "add", store.Path, "--corpus", corpus.Path, "--workspace"]));
        Assert.True(SegmentCommands.TryReadDeltasSince(store.Path, versionAfterBuild,
            out var removedAfterAdd, out var upsertedAfterAdd, out long versionAfterAdd));
        Assert.Empty(removedAfterAdd);
        Assert.Contains(upsertedAfterAdd, id => id.StartsWith("beta.md#", StringComparison.Ordinal));

        string chunkId = upsertedAfterAdd.First(id => id.StartsWith("beta.md#", StringComparison.Ordinal));
        Assert.Equal(0, CliProgram.Main(["segment", "remove", store.Path, "--id", chunkId]));
        Assert.True(SegmentCommands.TryReadDeltasSince(store.Path, versionAfterAdd,
            out var removedAfterDelete, out _, out _));
        Assert.Contains(chunkId, removedAfterDelete);
    }

    [Fact]
    public async Task StoreWatchAppliesAnExternalSyncWithoutRebuildingTheServer()
    {
        using var corpus = TempDirectory.Create("lexisharp-mcp-corpus");
        using var store = TempDirectory.Create("lexisharp-mcp-store");
        File.WriteAllText(Path.Combine(corpus.Path, "alpha.md"), "# Alpha\n\n note AlphaRareToken");

        Assert.Equal(0, CliProgram.Main(["segment", "build", corpus.Path, "--store", store.Path, "--workspace"]));

        McpServer server = BuildFromStore(store.Path);
        int initialCount = DocumentCount(server);
        TextWriter previousOut = Console.Out;
        TextWriter previousError = Console.Error;
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);

            using var reloader = McpCorpusReloader.ForStore(store.Path, server);

            await Task.Delay(300);
            File.WriteAllText(Path.Combine(corpus.Path, "beta.md"), "# Beta\n\n note BetaRareToken");

            // In production the sync runs in another process; route its stdout to stderr so it
            // does not pollute the reloader's stdout assertion.
            Console.SetOut(stderr);
            int syncExit = CliProgram.Main(["segment", "sync", store.Path, "--corpus", corpus.Path, "--workspace"]);
            Console.SetOut(stdout);
            Assert.Equal(0, syncExit);

            await WaitForDocumentCount(server, initialCount + 1);
            string search = Search(server, "BetaRareToken").GetRawText();
            Assert.True(search.Contains("beta.md", StringComparison.Ordinal), search);
            Assert.Equal(string.Empty, stdout.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }
}
