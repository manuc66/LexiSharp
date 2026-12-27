using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// The public immutable block-max sparse engine: exact Float32 pages should agree with
/// <see cref="SparseTextSearchEngine"/> whatever the block size or document order, while the
/// snapshot refuses writes and the Uint8 precision is an explicit opt-in with its own scale.
/// </summary>
public class SparseBlockMaxSearchEngineTests
{
    private sealed class Provider : ISparseEmbeddingProvider
    {
        private readonly Dictionary<string, IReadOnlyDictionary<string, float>> _vectors;
        private int _calls;

        public Provider(Dictionary<string, IReadOnlyDictionary<string, float>> vectors) => _vectors = vectors;

        public int Calls => Volatile.Read(ref _calls);

        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(
            string text,
            EmbeddingUse use,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(
                _vectors.TryGetValue(text, out var vector)
                    ? vector
                    : new Dictionary<string, float>());
        }
    }

    private static SearchDocument Doc(string id, string topic = "a", string? text = null) =>
        new(id, text ?? id, Fields: new Dictionary<string, string> { ["topic"] = topic });

    private static SparseIndexEntry Entry(string id, SearchDocument? document = null, params (string Term, float Weight)[] terms)
    {
        var weights = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach ((string term, float weight) in terms)
            weights[term] = weight;

        return new SparseIndexEntry(document ?? Doc(id), weights);
    }

    private static (SparseTextSearchEngine Sparse, SparseBlockMaxSearchEngine Block, Provider Provider) Pair(
        IReadOnlyList<SparseIndexEntry> entries,
        IReadOnlyDictionary<string, float>? query = null,
        SparseBlockMaxOptions? options = null)
    {
        var vectors = new Dictionary<string, IReadOnlyDictionary<string, float>>(StringComparer.Ordinal)
        {
            ["q"] = query ?? new Dictionary<string, float> { ["cat"] = 1f, ["dog"] = 2f },
        };
        var provider = new Provider(vectors);
        var sparse = new SparseTextSearchEngine(provider);
        sparse.Import(entries);
        var block = new SparseBlockMaxSearchEngine(entries, provider, options);
        return (sparse, block, provider);
    }

    private static IReadOnlyList<SparseIndexEntry> SampleEntries() =>
    [
        Entry("d1", terms: [("cat", 3f), ("dog", 1f)]),
        Entry("d2", terms: [("cat", 2f)]),
        Entry("d3", terms: [("cat", 2f)]),
        Entry("d4", terms: [("dog", 4f)]),
        Entry("d5", terms: [("cat", 1f), ("dog", 5f)]),
        Entry("d6", terms: [("cat", 10f)]),
        Entry("d7", terms: [("cat", 0.5f), ("bird", 7f)]),
    ];

    public static TheoryData<int, SparseBlockOrder, int> Configurations => new()
    {
        { 8, SparseBlockOrder.Insertion, 10 },
        { 8, SparseBlockOrder.Cluster, 10 },
        { 2, SparseBlockOrder.Insertion, 3 },
        { 1, SparseBlockOrder.Cluster, 2 },
        { 128, SparseBlockOrder.Insertion, 10 },
    };

    [Theory]
    [MemberData(nameof(Configurations))]
    public void Float32PagesScoresAndOrderMatchTheDictionaryEngine(
        int blockSize,
        SparseBlockOrder order,
        int limit)
    {
        var (sparse, block, _) = Pair(
            SampleEntries(),
            new Dictionary<string, float> { ["cat"] = 1f, ["dog"] = 2f, ["bird"] = 0.5f },
            new SparseBlockMaxOptions
            {
                BlockSize = blockSize,
                Order = order,
            });

        foreach (var options in new[]
                 {
                     new SearchOptions(Limit: limit),
                     new SearchOptions(Limit: limit, Offset: 2),
                     new SearchOptions(Limit: limit, MinimumScore: 2.0),
                     new SearchOptions(Limit: limit, ExcludedDocumentIds: new HashSet<string> { "d5", "d6" }),
                     new SearchOptions(
                         Limit: limit,
                         Filters: [new MetadataFilter("topic", MetadataFilterOperator.Equal, "a")]),
                     new SearchOptions(
                         Limit: limit,
                         TieBreak: TieBreak.InsertionOrder),
                     new SearchOptions(
                         Limit: limit,
                         Offset: 1,
                         TieBreak: TieBreak.InsertionOrder,
                         ExcludedDocumentIds: new HashSet<string> { "d4" }),
                 })
        {
            var expected = sparse.Search("q", options);
            var actual = block.Search("q", options);

            Assert.Equal(expected.Select(result => result.DocumentId), actual.Select(result => result.DocumentId));
            Assert.Equal(expected.Count, actual.Count);

            for (int i = 0; i < expected.Count; i++)
            {
                Assert.Equal(expected[i].Score, actual[i].Score, 1e-9);
                Assert.Same(expected[i].Document, actual[i].Document);
            }
        }
    }

    [Fact]
    public void FiltersExclusionsPagingAndMinimumScoreAgreeOnTies()
    {
        var entries = new List<SparseIndexEntry>
        {
            Entry("d4", Doc("d4", "a"), ("cat", 4f)),
            Entry("d2", Doc("d2", "b"), ("cat", 4f)),
            Entry("d3", Doc("d3", "a"), ("cat", 2f)),
            Entry("d1", Doc("d1", "a"), ("cat", 4f)),
        };
        var (sparse, block, _) = Pair(entries, new Dictionary<string, float> { ["cat"] = 1f });

        var options = new SearchOptions(
            Limit: 10,
            Filters: [new MetadataFilter("topic", MetadataFilterOperator.Equal, "a")],
            ExcludedDocumentIds: new HashSet<string> { "d4" },
            MinimumScore: 2.0);
        Assert.Equal(
            sparse.Search("q", options).Select(result => result.DocumentId),
            block.Search("q", options).Select(result => result.DocumentId));

        var insertion = options with { TieBreak = TieBreak.InsertionOrder };
        Assert.Equal(["d1", "d3"], block.Search("q", insertion).Select(result => result.DocumentId));
    }

    [Fact]
    public void ClusterOrderIsDeterministicAcrossSnapshotBuilds()
    {
        var entries = new List<SparseIndexEntry>();
        for (int i = 0; i < 20; i++)
        {
            entries.Add(Entry(
                $"d{i}",
                terms:
                [
                    ("a", 1f + (i % 3)),
                    ("b", (i % 5) * 0.25f),
                    ("c", i % 2 == 0 ? 2f : 0f),
                ]));
        }

        var query = new Dictionary<string, float> { ["a"] = 1f, ["b"] = 1f, ["c"] = 1f };
        var options = new SparseBlockMaxOptions { BlockSize = 4, Order = SparseBlockOrder.Cluster };
        var (_, first, _) = Pair(entries, query, options);
        var (_, second, _) = Pair(entries, query, options);

        for (int run = 0; run < 3; run++)
        {
            var left = first.Search("q", new SearchOptions(Limit: 10));
            var right = second.Search("q", new SearchOptions(Limit: 10));
            Assert.Equal(left.Select(result => result.DocumentId), right.Select(result => result.DocumentId));
            Assert.Equal(left.Select(result => result.Score), right.Select(result => result.Score));
        }
    }

    [Fact]
    public void Uint8PrecisionIsAnExplicitOptInWithItsOwnScale()
    {
        var entries = new List<SparseIndexEntry>
        {
            Entry("max", Doc("max"), ("cat", 2f)),
            Entry("half", Doc("half"), ("cat", 1f)),
            Entry("tiny", Doc("tiny"), ("cat", 0.001f)),
            Entry("zero", Doc("zero"), ("cat", 0f)),
        };
        var query = new Dictionary<string, float> { ["cat"] = 1f };
        var options = new SparseBlockMaxOptions { Precision = SparseBlockPrecision.Uint8 };
        var (_, block, _) = Pair(entries, query, options);

        var results = block.Search("q", new SearchOptions(Limit: 10));

        Assert.Equal(["max", "half"], results.Select(result => result.DocumentId));
        Assert.Equal(255.0, results[0].Score);
        Assert.Equal(128.0, results[1].Score);

        // The tiny weight rounds to zero and is dropped before posting; it should not score.
        Assert.DoesNotContain(results, result => result.DocumentId is "tiny" or "zero");
    }

    [Theory]
    [InlineData(0, SparseBlockOrder.Insertion, SparseBlockPrecision.Float32)]
    [InlineData(-1, SparseBlockOrder.Insertion, SparseBlockPrecision.Float32)]
    [InlineData(8, (SparseBlockOrder)99, SparseBlockPrecision.Float32)]
    [InlineData(8, SparseBlockOrder.Cluster, (SparseBlockPrecision)99)]
    public void InvalidOptionsAreRejected(
        int blockSize,
        SparseBlockOrder order,
        SparseBlockPrecision precision)
    {
        var options = new SparseBlockMaxOptions
        {
            BlockSize = blockSize,
            Order = order,
            Precision = precision,
        };
        var provider = new Provider(new Dictionary<string, IReadOnlyDictionary<string, float>>());

        Assert.ThrowsAny<ArgumentException>(
            () => new SparseBlockMaxSearchEngine([], provider, options));
    }

    [Fact]
    public void SnapshotRejectsNullArgumentsAndWrites()
    {
        var provider = new Provider(new Dictionary<string, IReadOnlyDictionary<string, float>>());
        Assert.Throws<ArgumentNullException>(() => new SparseBlockMaxSearchEngine(null!, provider));
        Assert.Throws<ArgumentNullException>(() => new SparseBlockMaxSearchEngine([], null!));
        Assert.Throws<ArgumentNullException>(
            () => new SparseBlockMaxSearchEngine([null!], provider));
        Assert.Throws<ArgumentNullException>(
            () => new SparseBlockMaxSearchEngine([new SparseIndexEntry(null!, new Dictionary<string, float>())], provider));
        Assert.Throws<ArgumentNullException>(
            () => new SparseBlockMaxSearchEngine([new SparseIndexEntry(Doc("d"), null!)], provider));

        var engine = new SparseBlockMaxSearchEngine([], provider);
        Assert.Throws<NotSupportedException>(() => engine.Index([Doc("d")]));
        Assert.Throws<NotSupportedException>(() => engine.Add(Doc("d")));
        Assert.Throws<NotSupportedException>(() => engine.Remove("d"));
        Assert.Throws<NotSupportedException>(() => engine.Clear());
    }

    [Fact]
    public void DuplicateIdsKeepTheLastEntryAndTheSameOrdinalAsImport()
    {
        var entries = new List<SparseIndexEntry>
        {
            Entry("first", terms: [("cat", 1f)]),
            Entry("second", terms: [("cat", 2f)]),
            Entry("first", terms: [("cat", 5f)]),
        };
        var query = new Dictionary<string, float> { ["cat"] = 1f };
        var (sparse, block, _) = Pair(entries, query);

        var options = new SearchOptions(Limit: 10, TieBreak: TieBreak.InsertionOrder);
        var expected = sparse.Search("q", options);
        var actual = block.Search("q", options);

        Assert.Equal(expected.Select(result => result.DocumentId), actual.Select(result => result.DocumentId));
        Assert.Equal(expected.Select(result => result.Score), actual.Select(result => result.Score));
        Assert.Equal(["first", "second"], actual.Select(result => result.DocumentId));
    }

    [Fact]
    public async Task SearchIntoAndAsyncSearchUseTheSameRanking()
    {
        var entries = SampleEntries();
        var (sparse, block, provider) = Pair(entries);
        var options = new SearchOptions(Limit: 3);

        var expected = sparse.Search("q", options);
        var buffer = new SearchResult[3];
        int count = block.SearchInto("q", buffer, options);

        Assert.Equal(3, count);
        Assert.Equal(expected.Select(result => result.DocumentId), buffer.Take(count).Select(result => result.DocumentId));
        Assert.Equal(expected.Select(result => result.Score), buffer.Take(count).Select(result => result.Score));

        var async = await block.SearchAsync("q", options);
        Assert.Equal(expected.Select(result => result.DocumentId), async.Select(result => result.DocumentId));

        int calls = provider.Calls;
        block.Search("q", options);
        Assert.Equal(calls, provider.Calls);
    }

    [Fact]
    public void SearchTraceRecordsTheScoreStage()
    {
        var (_, block, _) = Pair(SampleEntries());
        var trace = new SearchTrace();

        var results = block.Search("q", new SearchOptions(Limit: 2, Trace: trace));
        var steps = trace.Steps.Where(step => step.Stage == TraceStage.Score).ToArray();

        Assert.Equal(results.Count, steps.Length);
        Assert.All(steps, step => Assert.Equal("SparseBlockMax", step.Detail));
    }

    [Fact]
    public void ResultsAreStableUnderConcurrentSearches()
    {
        var (_, block, _) = Pair(SampleEntries());
        var expected = block.Search("q", new SearchOptions(Limit: 5)).Select(result => result.DocumentId).ToArray();

        var outcomes = new string[32][];
        Parallel.For(0, outcomes.Length, i =>
            outcomes[i] = block.Search("q", new SearchOptions(Limit: 5))
                .Select(result => result.DocumentId)
                .ToArray());

        Assert.All(outcomes, outcome => Assert.Equal(expected, outcome));
    }

    [Fact]
    public void DefaultOptionsAndSnapshotSurfaceMatchTheMeasuredLayout()
    {
        Assert.Equal(8, SparseBlockMaxOptions.Default.BlockSize);
        Assert.Equal(SparseBlockOrder.Cluster, SparseBlockMaxOptions.Default.Order);
        Assert.Equal(SparseBlockPrecision.Float32, SparseBlockMaxOptions.Default.Precision);
        Assert.Equal(SparseBlockQueryPlan.Auto, SparseBlockMaxOptions.Default.Plan);

        var entries = SampleEntries();
        var provider = new Provider(new Dictionary<string, IReadOnlyDictionary<string, float>>());
        var engine = new SparseBlockMaxSearchEngine(entries, provider);

        Assert.Equal(7, engine.Count);
        Assert.Equal(1, engine.BlockCount);
        Assert.Equal(entries.Count, engine.Documents.Count);
        Assert.Equal(SparseBlockMaxOptions.Default, engine.Options);
    }

    [Fact]
    public void InvalidPlanIsRejected()
    {
        var provider = new Provider(new Dictionary<string, IReadOnlyDictionary<string, float>>());
        var options = new SparseBlockMaxOptions { Plan = (SparseBlockQueryPlan)99 };

        Assert.Throws<ArgumentOutOfRangeException>(
            () => new SparseBlockMaxSearchEngine([], provider, options));
    }

    [Theory]
    [InlineData(SparseBlockQueryPlan.BlockMax)]
    [InlineData(SparseBlockQueryPlan.PostingFold)]
    public void ForcedPlanProducesTheSamePagesScoresFiltersAndTrace(SparseBlockQueryPlan plan)
    {
        var query = new Dictionary<string, float> { ["cat"] = 1f, ["dog"] = 2f, ["bird"] = 0.5f };
        var options = new SparseBlockMaxOptions { Plan = plan };
        var (sparse, block, _) = Pair(SampleEntries(), query, options);

        foreach (var searchOptions in new[]
                 {
                     new SearchOptions(Limit: 10),
                     new SearchOptions(Limit: 3, Offset: 2, MinimumScore: 1.0),
                     new SearchOptions(
                         Limit: 10,
                         Filters: [new MetadataFilter("topic", MetadataFilterOperator.Equal, "a")],
                         ExcludedDocumentIds: new HashSet<string> { "d5" },
                         TieBreak: TieBreak.InsertionOrder),
                 })
        {
            var expected = sparse.Search("q", searchOptions);
            var actual = block.Search("q", searchOptions);

            Assert.Equal(expected.Select(result => result.DocumentId), actual.Select(result => result.DocumentId));

            for (int i = 0; i < expected.Count; i++)
                Assert.Equal(expected[i].Score, actual[i].Score, 1e-9);
        }

        var trace = new SearchTrace();
        var results = block.Search("q", new SearchOptions(Limit: 2, Trace: trace));
        var scoreSteps = trace.Steps.Where(step => step.Stage == TraceStage.Score).ToArray();
        Assert.Equal(results.Count, scoreSteps.Length);
        Assert.All(scoreSteps, step => Assert.Equal("SparseBlockMax", step.Detail));

        var buffer = new SearchResult[2];
        int count = block.SearchInto("q", buffer, new SearchOptions(Limit: 2));
        Assert.Equal(results.Select(result => result.DocumentId), buffer.Take(count).Select(result => result.DocumentId));
    }

    [Fact]
    public void ForcedPostingFoldUsesTheQuantizedScaleForUint8()
    {
        var entries = new List<SparseIndexEntry>
        {
            Entry("max", Doc("max"), ("cat", 2f)),
            Entry("half", Doc("half"), ("cat", 1f)),
            Entry("tiny", Doc("tiny"), ("cat", 0.001f)),
        };
        var query = new Dictionary<string, float> { ["cat"] = 1f };
        var (_, block, _) = Pair(
            entries,
            query,
            new SparseBlockMaxOptions
            {
                Precision = SparseBlockPrecision.Uint8,
                Plan = SparseBlockQueryPlan.PostingFold,
            });

        var results = block.Search("q", new SearchOptions(Limit: 10));

        Assert.Equal(["max", "half"], results.Select(result => result.DocumentId));
        Assert.Equal(255.0, results[0].Score);
        Assert.Equal(128.0, results[1].Score);
    }

    [Fact]
    public void AutoPlanMatchesTheDictionaryEngineOnLongBroadQueries()
    {
        const int documentCount = 900;
        const int termCount = 100;
        var entries = new List<SparseIndexEntry>(documentCount);

        for (int d = 0; d < documentCount; d++)
            entries.Add(Entry($"d{d}", Doc($"d{d}"), [.. Enumerable.Range(0, termCount).Select(t => ($"t{t}", 1f + (t % 7) * 0.1f))]));

        var query = Enumerable.Range(0, termCount).ToDictionary(t => $"t{t}", _ => 1f, StringComparer.Ordinal);
        var provider = new Provider(new Dictionary<string, IReadOnlyDictionary<string, float>> { ["q"] = query });
        var sparse = new SparseTextSearchEngine(provider);
        sparse.Import(entries);
        var block = new SparseBlockMaxSearchEngine(
            entries,
            provider,
            new SparseBlockMaxOptions
            {
                BlockSize = 8,
                Order = SparseBlockOrder.Insertion,
                Plan = SparseBlockQueryPlan.Auto,
            });

        Assert.True(SparseQueryPlanner.PrefersPostingFold(8, termCount, documentCount * termCount, 113 * termCount));

        foreach (var options in new[]
                 {
                     new SearchOptions(Limit: 10),
                     new SearchOptions(Limit: 5, Offset: 3, ExcludedDocumentIds: new HashSet<string> { "d3" }),
                     new SearchOptions(Limit: 10, TieBreak: TieBreak.InsertionOrder),
                 })
        {
            var expected = sparse.Search("q", options);
            var actual = block.Search("q", options);

            Assert.Equal(expected.Select(result => result.DocumentId), actual.Select(result => result.DocumentId));

            for (int i = 0; i < expected.Count; i++)
                Assert.Equal(expected[i].Score, actual[i].Score, 1e-9);
        }
    }

    [Theory]
    [InlineData(SparseBlockPrecision.Float32, SparseBlockOrder.Cluster, 8)]
    [InlineData(SparseBlockPrecision.Uint8, SparseBlockOrder.Cluster, 32)]
    [InlineData(SparseBlockPrecision.Float32, SparseBlockOrder.Insertion, 1)]
    public void StorageSnapshotRestoresTheBuiltLayoutWithoutRecomputing(
        SparseBlockPrecision precision, SparseBlockOrder order, int blockSize)
    {
        var query = new Dictionary<string, float> { ["cat"] = 1f, ["dog"] = 2f, ["bird"] = 0.5f };
        var options = new SparseBlockMaxOptions { Precision = precision, Order = order, BlockSize = blockSize };
        var (_, engine, provider) = Pair(SampleEntries(), query, options);
        var snapshot = engine.ExportStorageSnapshot();
        var restored = new SparseBlockMaxSearchEngine(snapshot, provider);

        Assert.Equal(engine.Options, restored.Options);
        Assert.Equal(engine.BlockCount, restored.BlockCount);
        Assert.Equal(snapshot.Order, restored.ExportStorageSnapshot().Order);
        Assert.Equal(snapshot.QuantizationMaxWeight, restored.ExportStorageSnapshot().QuantizationMaxWeight);
        if (precision == SparseBlockPrecision.Uint8)
            Assert.True(snapshot.QuantizationMaxWeight > 0);

        foreach (var searchOptions in new[]
                 {
                     new SearchOptions(Limit: 10),
                     new SearchOptions(Limit: 3, Offset: 1, MinimumScore: 1.0, TieBreak: TieBreak.InsertionOrder),
                     new SearchOptions(
                         Limit: 10,
                         Filters: [new MetadataFilter("topic", MetadataFilterOperator.Equal, "a")],
                         ExcludedDocumentIds: new HashSet<string> { "d5" }),
                 })
        {
            var expected = engine.Search("q", searchOptions);
            var actual = restored.Search("q", searchOptions);
            Assert.Equal(expected.Select(r => r.DocumentId), actual.Select(r => r.DocumentId));

            for (int i = 0; i < expected.Count; i++)
                Assert.Equal(expected[i].Score, actual[i].Score, 1e-9);
        }
    }

    [Fact]
    public void EmptySnapshotAndEmptyQueryReturnEmpty()
    {
        var provider = new Provider(new Dictionary<string, IReadOnlyDictionary<string, float>>());
        var engine = new SparseBlockMaxSearchEngine([], provider);

        Assert.Empty(engine.Search("q"));
        Assert.Equal(0, engine.Count);
        Assert.Equal(0, engine.VocabularySize);

        var (_, populated, _) = Pair(SampleEntries());
        Assert.Empty(populated.Search("missing", new SearchOptions(Limit: 10)));
    }
}
