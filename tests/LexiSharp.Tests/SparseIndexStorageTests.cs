using LexiSharp.Core;
using System.Buffers.Binary;
using LexiSharp.Indexing;
using Xunit;

namespace LexiSharp.Tests;

public class SparseIndexStorageTests
{
    private static List<SparseIndexEntry> Entries() =>
    [
        new(new SearchDocument("d1", "first", Fields: new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" }, Category: "c", TextFields: new Dictionary<string, string> { ["title"] = "T" }), new Dictionary<string, float> { ["zeta"] = 1.5f, ["alpha"] = 2f }),
        new(new SearchDocument("d2", "second"), new Dictionary<string, float> { ["alpha"] = 0.25f }),
    ];

    [Fact]
    public void RoundtripPreservesDocumentsFieldsWeightsAndBytesAreDeterministic()
    {
        byte[] first = SparseIndexStorage.Save(Entries());
        byte[] second = SparseIndexStorage.Save(Entries());
        Assert.Equal(first, second);

        var loaded = SparseIndexStorage.Load(first);
        Assert.Equal(2, loaded.Count);
        Assert.Equal("d1", loaded[0].Document.Id);
        Assert.Equal("first", loaded[0].Document.Text);
        Assert.Equal("c", loaded[0].Document.Category);
        Assert.Equal("1", loaded[0].Document.Fields!["a"]);
        Assert.Equal("T", loaded[0].Document.TextFields!["title"]);
        Assert.Equal(2f, loaded[0].Weights["alpha"]);
        Assert.Equal(1.5f, loaded[0].Weights["zeta"]);
        Assert.Equal(0.25f, loaded[1].Weights["alpha"]);
        Assert.Null(loaded[1].Document.Fields);
        Assert.Null(loaded[1].Document.TextFields);
    }

    [Fact]
    public void StreamOverloadsRoundtrip()
    {
        using var stream = new MemoryStream();
        SparseIndexStorage.Save(Entries(), stream);
        stream.Position = 0;
        var loaded = SparseIndexStorage.Load(stream);
        Assert.Equal(2, loaded.Count);
    }

    [Fact]
    public void FileOverloadsRoundtripAtomically()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lexisharp-lxsp-{Guid.NewGuid():N}.bin");

        try
        {
            SparseIndexStorage.SaveFile(Entries(), path);
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"));
            Assert.Equal(2, SparseIndexStorage.LoadFile(path).Count);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void EmptyCorpusRoundtrips()
    {
        byte[] bytes = SparseIndexStorage.Save([]);
        Assert.Empty(SparseIndexStorage.Load(bytes));
    }

    [Fact]
    public void InvalidAndCorruptPayloadsAreRejected()
    {
        byte[] valid = SparseIndexStorage.Save(Entries());
        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.Load(valid[..10]));
        byte[] badMagic = valid.ToArray(); badMagic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.Load(badMagic));
        byte[] badVersion = valid.ToArray(); badVersion[4] = 2;
        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.Load(badVersion));
        byte[] badBody = valid.ToArray(); badBody[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.Load(badBody));
    }

    [Fact]
    public void ForgedStringLengthWithValidChecksumsThrowsInvalidData()
    {
        byte[] bytes = SparseIndexStorage.Save(Entries());
        int docsOffset = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(64 + 4));
        int docsLength = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(64 + 12));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(docsOffset), int.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(64 + 20), SegmentJournal.Crc32(bytes.AsSpan(docsOffset, docsLength)));
        byte[] headAndTable = [.. bytes.AsSpan(0, 56), .. bytes.AsSpan(64, 120)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56), SegmentJournal.Crc32(headAndTable));

        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.Load(bytes));
    }

    [Fact]
    public void SingleByteMutationsAreRejectedAsInvalidData()
    {
        byte[] valid = SparseIndexStorage.Save(Entries());
        for (int i = 0; i < valid.Length; i += Math.Max(1, valid.Length / 31))
        {
            byte[] mutated = valid.ToArray();
            mutated[i] ^= 0x40;
            Assert.Throws<InvalidDataException>(() => SparseIndexStorage.Load(mutated));
        }
    }

    private sealed class EmptyProvider : ISparseEmbeddingProvider
    {
        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(
            string text, EmbeddingUse use, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, float>>(new Dictionary<string, float>());
    }

    [Fact]
    public void EngineExportOrderedRoundtripsThroughLxspInInsertionOrder()
    {
        var entries = new List<SparseIndexEntry>
        {
            new(new SearchDocument("d2", "two"), new Dictionary<string, float> { ["b"] = 2f }),
            new(new SearchDocument("d1", "one"), new Dictionary<string, float> { ["a"] = 1f }),
            new(new SearchDocument("d2", "two replaced"), new Dictionary<string, float> { ["c"] = 3f }),
        };
        var engine = new SparseTextSearchEngine(new EmptyProvider());
        engine.Import(entries);

        var ordered = engine.ExportOrdered();
        Assert.Equal(["d2", "d1"], ordered.Select(entry => entry.Document.Id));
        Assert.Equal("two replaced", ordered[0].Document.Text);

        byte[] bytes = SparseIndexStorage.Save(ordered);
        var loaded = SparseIndexStorage.Load(bytes);
        Assert.Equal(ordered.Select(e => e.Document.Id), loaded.Select(e => e.Document.Id));
        Assert.Equal(3f, loaded[0].Weights["c"]);
        Assert.Equal(1f, loaded[1].Weights["a"]);
    }

    private sealed class QueryProvider(Dictionary<string, float> query) : ISparseEmbeddingProvider
    {
        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(
            string text, EmbeddingUse use, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, float>>(query);
    }

    [Fact]
    public void LoadTextRestoresSearchEngineWithoutReembedding()
    {
        var engine = new SparseTextSearchEngine(new QueryProvider(new Dictionary<string, float> { ["a"] = 1f }));
        engine.Import(Entries());
        byte[] bytes = SparseIndexStorage.Save(engine);

        var restored = SparseIndexStorage.LoadText(bytes, new QueryProvider(new Dictionary<string, float> { ["a"] = 1f }));
        var expected = engine.Search("q");
        var actual = restored.Search("q");

        Assert.Equal(expected.Select(result => result.DocumentId), actual.Select(result => result.DocumentId));
        Assert.Equal(expected.Select(result => result.Score), actual.Select(result => result.Score));
    }

    [Fact]
    public void UnsupportedHeaderFlagsAreRejectedEvenWithValidCrc()
    {
        byte[] bytes = SparseIndexStorage.Save(Entries());
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), 1);
        byte[] headAndTable = [.. bytes.AsSpan(0, 56), .. bytes.AsSpan(64, 120)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56), SegmentJournal.Crc32(headAndTable));

        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.Load(bytes));
    }

    [Theory]
    [InlineData(SparseBlockPrecision.Float32, SparseBlockOrder.Cluster, 8)]
    [InlineData(SparseBlockPrecision.Uint8, SparseBlockOrder.Cluster, 32)]
    [InlineData(SparseBlockPrecision.Float32, SparseBlockOrder.Insertion, 1)]
    public void BlockMaxEngineRoundtripsThroughLxspLayout(
        SparseBlockPrecision precision, SparseBlockOrder order, int blockSize)
    {
        var provider = new QueryProvider(new Dictionary<string, float> { ["alpha"] = 1f });
        var options = new SparseBlockMaxOptions { Precision = precision, Order = order, BlockSize = blockSize };
        var engine = new SparseBlockMaxSearchEngine(Entries(), provider, options);
        byte[] bytes = SparseIndexStorage.SaveBlockMax(engine);

        var restored = SparseIndexStorage.LoadBlockMax(bytes, provider);

        Assert.Equal(engine.Options, restored.Options);
        Assert.Equal(engine.BlockCount, restored.BlockCount);
        var expected = engine.Search("q");
        var actual = restored.Search("q");
        Assert.Equal(expected.Select(r => r.DocumentId), actual.Select(r => r.DocumentId));
        for (int i = 0; i < expected.Count; i++) Assert.Equal(expected[i].Score, actual[i].Score, 1e-9);

        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.Load(bytes));
    }

    [Fact]
    public void BlockMaxStreamAndFileOverloadsRoundtrip()
    {
        var provider = new QueryProvider(new Dictionary<string, float> { ["alpha"] = 1f });
        var engine = new SparseBlockMaxSearchEngine(Entries(), provider);
        using var stream = new MemoryStream();
        SparseIndexStorage.SaveBlockMax(engine, stream);
        stream.Position = 0;
        Assert.Equal(engine.Search("q").Count, SparseIndexStorage.LoadBlockMax(stream, provider).Search("q").Count);

        string path = Path.Combine(Path.GetTempPath(), $"lexisharp-lxsp-bm-{Guid.NewGuid():N}.bin");
        try
        {
            SparseIndexStorage.SaveBlockMaxFile(engine, path);
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"));
            var restored = SparseIndexStorage.LoadBlockMaxFile(path, provider);
            Assert.Equal(engine.Search("q").Select(r => r.DocumentId), restored.Search("q").Select(r => r.DocumentId));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void LoadBlockMaxRejectsNonLayoutPayloadsAndTruncation()
    {
        var provider = new QueryProvider(new Dictionary<string, float> { ["alpha"] = 1f });
        var engine = new SparseBlockMaxSearchEngine(Entries(), provider);
        byte[] block = SparseIndexStorage.SaveBlockMax(engine);
        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.LoadBlockMax(block[..20], provider));
        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.LoadBlockMax(SparseIndexStorage.Save(Entries()), provider));

        byte[] bad = block.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(12), 0);
        byte[] headAndTable = [.. bad.AsSpan(0, 56), .. bad.AsSpan(64, 120)];
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(56), SegmentJournal.Crc32(headAndTable));
        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.LoadBlockMax(bad, provider));
    }

    private static void Rehash(byte[] bytes, int section)
    {
        int at = 64 + section * 24;
        int off = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at + 4));
        int len = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at + 12));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + 20), SegmentJournal.Crc32(bytes.AsSpan(off, len)));
        byte[] headAndTable = [.. bytes.AsSpan(0, 56), .. bytes.AsSpan(64, 120)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56), SegmentJournal.Crc32(headAndTable));
    }

    [Fact]
    public void ForgedBlockMaxLayoutsWithValidChecksumsAreRejected()
    {
        var provider = new QueryProvider(new Dictionary<string, float> { ["alpha"] = 1f });
        var engine = new SparseBlockMaxSearchEngine(Entries(), provider);
        byte[] valid = SparseIndexStorage.SaveBlockMax(engine);
        int layoutOff = (int)BinaryPrimitives.ReadInt64LittleEndian(valid.AsSpan(64 + 3 * 24 + 4));
        int orderOff = (int)BinaryPrimitives.ReadInt64LittleEndian(valid.AsSpan(64 + 4 * 24 + 4));

        byte[] badBlockId = valid.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(badBlockId.AsSpan(layoutOff + 48), 77);
        Rehash(badBlockId, 3);
        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.LoadBlockMax(badBlockId, provider));

        byte[] badWeight = valid.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(badWeight.AsSpan(layoutOff + 24), BitConverter.SingleToInt32Bits(float.NaN));
        Rehash(badWeight, 3);
        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.LoadBlockMax(badWeight, provider));

        byte[] badOrder = valid.ToArray();
        int first = BinaryPrimitives.ReadInt32LittleEndian(badOrder.AsSpan(orderOff));
        BinaryPrimitives.WriteInt32LittleEndian(badOrder.AsSpan(orderOff + 4), first);
        Rehash(badOrder, 4);
        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.LoadBlockMax(badOrder, provider));

        byte[] badBlockSize = valid.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(badBlockSize.AsSpan(16), 0);
        byte[] headAndTable = [.. badBlockSize.AsSpan(0, 56), .. badBlockSize.AsSpan(64, 120)];
        BinaryPrimitives.WriteUInt32LittleEndian(badBlockSize.AsSpan(56), SegmentJournal.Crc32(headAndTable));
        Assert.Throws<InvalidDataException>(() => SparseIndexStorage.LoadBlockMax(badBlockSize, provider));
    }

    [Fact]
    public void SingleByteMutationsOnBlockMaxPayloadAreRejected()
    {
        var provider = new QueryProvider(new Dictionary<string, float> { ["alpha"] = 1f });
        var engine = new SparseBlockMaxSearchEngine(Entries(), provider);
        byte[] valid = SparseIndexStorage.SaveBlockMax(engine);
        int stride = Math.Max(1, valid.Length / 47);

        for (int i = 0; i < valid.Length; i += stride)
        {
            byte[] mutated = valid.ToArray();
            mutated[i] ^= 0x20;
            Assert.Throws<InvalidDataException>(() => SparseIndexStorage.LoadBlockMax(mutated, provider));
        }
    }

    private static void RehashAll(byte[] bytes)
    {
        for (int section = 0; section < 5; section++)
        {
            int at = 64 + section * 24;
            int off = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at + 4));
            int len = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at + 12));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + 20), SegmentJournal.Crc32(bytes.AsSpan(off, len)));
        }
        byte[] headAndTable = [.. bytes.AsSpan(0, 56), .. bytes.AsSpan(64, 120)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56), SegmentJournal.Crc32(headAndTable));
    }

    private static void AssertOnlyInvalidDataOrValid(Action<byte[]> load, byte[] valid, int stride)
    {
        for (int i = 0; i < valid.Length; i += stride)
        {
            byte[] mutated = valid.ToArray();
            mutated[i] ^= 0x01;
            RehashAll(mutated);
            try
            {
                load(mutated);
            }
            catch (InvalidDataException)
            {
                // Expected for malformed structural mutations.
            }
        }
    }

    [Fact]
    public void SignedMutationFuzz_OnlyParsesOrThrowsInvalidData()
    {
        var provider = new QueryProvider(new Dictionary<string, float> { ["alpha"] = 1f });
        var engine = new SparseBlockMaxSearchEngine(Entries(), provider);
        byte[] entries = SparseIndexStorage.Save(Entries());
        byte[] block = SparseIndexStorage.SaveBlockMax(engine);

        AssertOnlyInvalidDataOrValid(bytes => SparseIndexStorage.Load(bytes), entries, Math.Max(1, entries.Length / 37));
        AssertOnlyInvalidDataOrValid(bytes => SparseIndexStorage.LoadBlockMax(bytes, provider), block, Math.Max(1, block.Length / 41));
    }

    [Fact]
    public void Version1FixturesLoadAndSearch()
    {
        string dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../TestData/sparse"));
        string entriesPath = Path.Combine(dir, "entries-v1.lxsp");
        string blockPath = Path.Combine(dir, "blockmax-v1.lxsp");
        var provider = new QueryProvider(new Dictionary<string, float> { ["alpha"] = 1f });
        var engine = new SparseBlockMaxSearchEngine(Entries(), provider);

        if (Environment.GetEnvironmentVariable("LEXISHARP_WRITE_SPARSE_FIXTURES") == "1")
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(entriesPath, SparseIndexStorage.Save(Entries()));
            File.WriteAllBytes(blockPath, SparseIndexStorage.SaveBlockMax(engine));
        }

        Assert.Equal(2, SparseIndexStorage.LoadFile(entriesPath).Count);
        var restored = SparseIndexStorage.LoadBlockMaxFile(blockPath, provider);
        Assert.Equal(engine.Search("q").Select(r => r.DocumentId), restored.Search("q").Select(r => r.DocumentId));
    }

    [Fact]
    public void SaveRejectsNonStorableEntriesAndDuplicateIds()
    {
        Assert.Throws<ArgumentException>(() => SparseIndexStorage.Save([new SparseIndexEntry(new SearchDocument("d", "t"), new Dictionary<string, float> { ["a"] = -1f })]));
        Assert.Throws<ArgumentException>(() => SparseIndexStorage.Save([
            new SparseIndexEntry(new SearchDocument("d", "a"), new Dictionary<string, float> { ["x"] = 1 }),
            new SparseIndexEntry(new SearchDocument("d", "b"), new Dictionary<string, float> { ["x"] = 1 }),
        ]));
    }
}
