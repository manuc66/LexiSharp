using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Deterministic differential fuzzer for the scoring passes, pagination, filters, and the
/// in-memory and segmented index lifecycles. Every mismatch is a failure with the seed and the case
/// in the message so it can be minimised without a second run.
/// </summary>
/// <remarks>
/// This file found two segmented-index bugs: the tombstoned-term leak fixed in
/// <c>SegmentChain.CollectLiveDistinctTerms</c> (a term carried only by a deleted segment document
/// stayed in the compacted vocabulary with frequency zero), and the replacement token-count leak in
/// <c>SegmentOverlay.Add</c> (replacing a document kept the old revision's length in the overlay's
/// token total and the chain's average). Pinned regressions live beside the other segmented-index
/// tests; this fuzzer keeps the larger random surface under test.
/// </remarks>
public sealed class DifferentialFuzzerTests
{
    private static readonly string[] Vocabulary =
    {
        "common", "alpha", "beta", "gamma", "delta", "epsilon", "zeta",
    };

    private static readonly string[] TextTokens =
    {
        "common", "alpha", "beta", "gamma", "delta", "epsilon", "zeta",
        "Alpha", "BETA", "common-2", "don't", "a", "x",
    };

    private static ITextScorer BuildScorer(int kind) => kind switch
    {
        0 => new Bm25Scorer(),
        1 => new Bm25Scorer(0.9, 0.4),
        2 => new Bm25Scorer(1.2, 0.75, QueryTermWeighting.QueryFrequency),
        3 => new TfIdfScorer(),
        4 => new Bm25PlusScorer(),
        5 => new Bm25LScorer(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Fact]
    public void ScoringPassesAndPagination_AgreeOnRandomCorpora()
    {
        for (int seed = 0; seed < 120; seed++)
        {
            var rng = new Random(seed);
            int documentCount = rng.Next(8, 26);
            var documents = new List<SearchDocument>(documentCount);

            for (int i = 0; i < documentCount; i++)
            {
                string id = i switch
                {
                    0 => "doc-10",
                    1 => "doc-2",
                    _ => $"doc-{i}",
                };

                var tokens = new List<string>();
                if (i < 8 || rng.NextDouble() < 0.85)
                    tokens.Add("common");

                int extra = rng.Next(0, 8);
                for (int j = 0; j < extra; j++)
                    tokens.Add(TextTokens[rng.Next(TextTokens.Length)]);

                if (rng.NextDouble() < 0.1)
                    tokens.AddRange(Enumerable.Repeat("common", rng.Next(2, 8)));

                string text = string.Join(' ', tokens);
                var fields = new Dictionary<string, string>
                {
                    ["category"] = (i % 3).ToString(),
                    ["tier"] = i % 2 == 0 ? "even" : "odd",
                };
                Dictionary<string, string>? textFields = rng.NextDouble() < 0.7
                    ? new Dictionary<string, string>
                    {
                        ["title"] = $"{TextTokens[rng.Next(TextTokens.Length)]} {TextTokens[rng.Next(TextTokens.Length)]}",
                    }
                    : null;
                documents.Add(new SearchDocument(id, text, fields, TextFields: textFields));
            }

            var index = new InMemoryTextIndex();
            index.Index(documents);

            var queries = new List<string>
            {
                "", "common", "common alpha", "not-in-vocabulary",
                "\"common alpha\"", "alpha*", "comon~1", "+common -alpha", "-beta", "common +alpha -beta",
            };

            for (int q = 0; q < 6; q++)
            {
                int length = rng.Next(1, 6);
                var terms = new List<string>();
                for (int t = 0; t < length; t++)
                    terms.Add(Vocabulary[rng.Next(Vocabulary.Length)]);
                queries.Add(string.Join(' ', terms));
            }

            foreach (string query in queries)
            {
                foreach (int scorerKind in Enumerable.Range(0, 6))
                {
                    var optionsList = new List<SearchOptions>
                    {
                        new(Limit: 1),
                        new(Limit: 3),
                        new(Limit: documentCount),
                        new(Limit: documentCount + 5),
                        new(Limit: 4, Offset: 3),
                        new(Limit: 5, Offset: documentCount + 2),
                        new(Limit: 0),
                    };

                    foreach (var options in optionsList)
                    {
                        IReadOnlyList<SearchResult>? baseline = null;
                        foreach (var pass in new RankedTextSearchEngine.ScoringPass?[]
                                 {
                                     RankedTextSearchEngine.ScoringPass.PerDocument,
                                     RankedTextSearchEngine.ScoringPass.Accumulator,
                                     RankedTextSearchEngine.ScoringPass.Cursor,
                                 })
                        {
                            var engine = new RankedTextSearchEngine(index, BuildScorer(scorerKind))
                            {
                                ForcedPass = pass,
                            };
                            IReadOnlyList<SearchResult> results = engine.Search(query, options);

                            if (baseline is null)
                            {
                                baseline = results;
                            }
                            else
                            {
                                AssertSamePage(
                                    baseline,
                                    results,
                                    $"seed={seed} scorer={scorerKind} query='{query}' pass={pass} limit={options.Limit} offset={options.Offset}");
                            }
                        }
                    }

                    var defaultEngine = new RankedTextSearchEngine(index, BuildScorer(scorerKind));
                    var perDocument = new RankedTextSearchEngine(index, BuildScorer(scorerKind))
                    {
                        ForcedPass = RankedTextSearchEngine.ScoringPass.PerDocument,
                    };

                    IReadOnlyList<SearchResult> full = defaultEngine.Search(query, new SearchOptions(Limit: documentCount + 10));
                    AssertSamePage(
                        perDocument.Search(query, new SearchOptions(Limit: documentCount + 10)),
                        full,
                        $"seed={seed} scorer={scorerKind} query='{query}' default-vs-perdocument");

                    foreach (int offset in new[] { 0, 1, 3, documentCount })
                    {
                        foreach (int limit in new[] { 0, 1, 2, 5, documentCount })
                        {
                            var windowOptions = new SearchOptions(Limit: limit, Offset: offset);
                            IReadOnlyList<SearchResult> window = defaultEngine.Search(query, windowOptions);
                            IReadOnlyList<SearchResult> expected = full.Skip(offset).Take(limit).ToArray();

                            AssertSamePage(
                                expected,
                                window,
                                $"seed={seed} scorer={scorerKind} query='{query}' window={offset}+{limit}");
                        }
                    }

                    // Filters, exclusions and MinimumScore are pre-scoring gates: they must
                    // select exactly the matching subset of the full ranking, in the same order,
                    // with the same scores, whichever path serves the query.
                    var filter = new MetadataFilter("category", MetadataFilterOperator.Equal, "0");
                    IReadOnlyList<SearchResult> expectedFiltered = full
                        .Where(result => result.Document.Fields?["category"] == "0")
                        .ToArray();
                    foreach (bool accumulate in new[] { true, false })
                    {
                        IReadOnlyList<SearchResult> filtered = defaultEngine.Search(query, new SearchOptions(
                            Limit: documentCount + 10,
                            Filters: [filter],
                            AccumulateFilteredQueries: accumulate));
                        AssertSamePage(
                            expectedFiltered,
                            filtered,
                            $"seed={seed} scorer={scorerKind} query='{query}' filter accumulate={accumulate}");
                    }

                    var excluded = documents
                        .Where(_ => rng.NextDouble() < 0.25)
                        .Select(document => document.Id)
                        .ToHashSet(StringComparer.Ordinal);
                    IReadOnlyList<SearchResult> expectedExcluded = full
                        .Where(result => !excluded.Contains(result.DocumentId))
                        .ToArray();
                    foreach (bool accumulate in new[] { true, false })
                    {
                        IReadOnlyList<SearchResult> excludedResults = defaultEngine.Search(query, new SearchOptions(
                            Limit: documentCount + 10,
                            ExcludedDocumentIds: excluded,
                            AccumulateFilteredQueries: accumulate));
                        AssertSamePage(
                            expectedExcluded,
                            excludedResults,
                            $"seed={seed} scorer={scorerKind} query='{query}' excluded accumulate={accumulate}");
                    }

                    if (full.Count > 0)
                    {
                        double threshold = full[full.Count / 2].Score;
                        IReadOnlyList<SearchResult> expectedFloor = full
                            .Where(result => result.Score >= threshold)
                            .ToArray();
                        IReadOnlyList<SearchResult> floored = defaultEngine.Search(query, new SearchOptions(
                            Limit: documentCount + 10, MinimumScore: threshold));
                        AssertSamePage(
                            expectedFloor,
                            floored,
                            $"seed={seed} scorer={scorerKind} query='{query}' floor={threshold:R}");
                    }

                    // Field-scoped queries and the field-aware scorer on the same passes.
                    var bm25fDefault = new RankedTextSearchEngine(index, new Bm25FScorer());
                    var bm25fPerDocument = new RankedTextSearchEngine(index, new Bm25FScorer())
                    {
                        ForcedPass = RankedTextSearchEngine.ScoringPass.PerDocument,
                    };
                    foreach (string scopedQuery in new[]
                             {
                                 "title:common", "title:common alpha", "common title:alpha", "title:\"common alpha\"",
                             })
                    {
                        AssertSamePage(
                            bm25fPerDocument.Search(scopedQuery, new SearchOptions(Limit: documentCount + 10)),
                            bm25fDefault.Search(scopedQuery, new SearchOptions(Limit: documentCount + 10)),
                            $"seed={seed} query='{scopedQuery}' bm25f field-scope");
                    }
                }
            }
        }
    }

    [Fact]
    public void IncrementalLifecycle_MatchesRebuildAfterRandomOperations()
    {
        for (int seed = 0; seed < 80; seed++)
        {
            var rng = new Random(seed * 7919 + 17);
            var index = new InMemoryTextIndex();
            var live = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);
            var knownIds = Enumerable.Range(0, 18).Select(i => $"doc-{i}").ToArray();

            for (int step = 0; step < 40; step++)
            {
                double roll = rng.NextDouble();

                if (roll < 0.08)
                {
                    index.Clear();
                    live.Clear();
                }
                else if (roll < 0.62)
                {
                    string id = knownIds[rng.Next(knownIds.Length)];
                    if (live.ContainsKey(id) && rng.NextDouble() < 0.5)
                        id = $"extra-{step}";

                    var tokens = new List<string>();
                    int length = rng.Next(0, 10);
                    for (int t = 0; t < length; t++)
                        tokens.Add(TextTokens[rng.Next(TextTokens.Length)]);

                    var fields = new Dictionary<string, string>
                    {
                        ["category"] = rng.Next(3).ToString(),
                        ["tier"] = rng.Next(2) == 0 ? "even" : "odd",
                    };
                    Dictionary<string, string>? textFields = rng.NextDouble() < 0.7
                        ? new Dictionary<string, string>
                        {
                            ["title"] = $"{TextTokens[rng.Next(TextTokens.Length)]} {TextTokens[rng.Next(TextTokens.Length)]}",
                        }
                        : null;

                    var document = new SearchDocument(id, string.Join(' ', tokens), fields, TextFields: textFields);
                    index.Add(document);
                    live[id] = document;
                }
                else if (live.Count > 0)
                {
                    string[] ids = live.Keys.ToArray();
                    string id = ids[rng.Next(ids.Length)];
                    bool removed = index.Remove(id);
                    Assert.True(removed, $"seed={seed} step={step}: Remove('{id}') returned false");
                    live.Remove(id);
                }

                var rebuilt = new InMemoryTextIndex();
                rebuilt.Index(live.Values.OrderBy(document => document.Id, StringComparer.Ordinal));
                AssertSameIndexState(index, rebuilt, seed, step);
                AssertSameSearchResults(index, rebuilt, rng, seed, step);
            }
        }
    }

    [Fact]
    public void SegmentedLifecycle_MatchesRebuildAfterRandomOperations()
    {
        for (int seed = 0; seed < 20; seed++)
        {
            var rng = new Random(seed * 104729 + 31);
            using var temp = TempDirectory.Create();
            string directory = Path.Combine(temp.Path, $"store-{seed}");
            Directory.CreateDirectory(directory);

            var live = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);
            var knownIds = Enumerable.Range(0, 14).Select(i => $"doc-{i}").ToArray();
            var trace = new List<string>();
            SegmentedTextIndex current = new(directory, journal: JournalOptions.Disabled);

            try
            {
                for (int step = 0; step < 20; step++)
                {
                    double roll = rng.NextDouble();

                    if (roll < 0.05)
                    {
                        current.Clear();
                        live.Clear();
                        trace.Add($"{step}:clear");
                    }
                    else if (roll < 0.65)
                    {
                        string id = knownIds[rng.Next(knownIds.Length)];
                        if (live.ContainsKey(id) && rng.NextDouble() < 0.5)
                            id = $"extra-{step}";

                        var tokens = new List<string>();
                        int length = rng.Next(0, 9);
                        for (int t = 0; t < length; t++)
                            tokens.Add(TextTokens[rng.Next(TextTokens.Length)]);

                        var document = new SearchDocument(
                            id,
                            string.Join(' ', tokens),
                            new Dictionary<string, string> { ["category"] = rng.Next(2).ToString() },
                            TextFields: rng.NextDouble() < 0.6
                                ? new Dictionary<string, string> { ["title"] = TextTokens[rng.Next(TextTokens.Length)] }
                                : null);
                        current.Add(document);
                        live[id] = document;
                        trace.Add($"{step}:add {id} '{document.Text}' title={(document.TextFields is null ? "" : string.Join(",", document.TextFields.Values))}");
                    }
                    else if (live.Count > 0)
                    {
                        string[] ids = live.Keys.ToArray();
                        string id = ids[rng.Next(ids.Length)];
                        bool removed = current.Remove(id);
                        Assert.True(removed, $"seed={seed} step={step}: segment Remove('{id}') returned false");
                        live.Remove(id);
                        trace.Add($"{step}:remove {id}");
                    }

                    if (step % 4 == 3)
                    {
                        SegmentedTextIndex next = current.Commit();
                        current.Dispose();
                        current = next;
                        AssertSegmentMatchesRebuild(current, live, rng, seed, step, "after commit", trace);
                    }
                }
            }
            finally
            {
                current.Dispose();
            }

            using var reopened = new SegmentedTextIndex(directory, journal: JournalOptions.Disabled);
            AssertSegmentMatchesRebuild(reopened, live, rng, seed, 999, "after reopen", trace);

            using var mapped = new SegmentedTextIndex(
                directory, mode: SegmentSourceMode.Mapped, journal: JournalOptions.Disabled);
            AssertSegmentMatchesRebuild(mapped, live, rng, seed, 1000, "after mapped reopen", trace);
        }
    }

    [Fact]
    public void JournalReplay_MatchesLiveCorpusAfterRandomOperations()
    {
        for (int seed = 0; seed < 30; seed++)
        {
            var rng = new Random(seed * 15485863 + 7);
            using var temp = TempDirectory.Create();
            string directory = Path.Combine(temp.Path, $"journal-{seed}");
            Directory.CreateDirectory(directory);

            var live = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);
            var knownIds = Enumerable.Range(0, 10).Select(i => $"doc-{i}").ToArray();
            var trace = new List<string>();

            using (var store = new SegmentedTextIndex(directory))
            {
                for (int step = 0; step < 25; step++)
                {
                    double roll = rng.NextDouble();

                    if (roll < 0.06)
                    {
                        store.Clear();
                        live.Clear();
                        trace.Add($"{step}:clear");
                    }
                    else if (roll < 0.65)
                    {
                        string id = knownIds[rng.Next(knownIds.Length)];
                        if (live.ContainsKey(id) && rng.NextDouble() < 0.5)
                            id = $"extra-{step}";

                        var tokens = new List<string>();
                        int length = rng.Next(0, 8);
                        for (int t = 0; t < length; t++)
                            tokens.Add(TextTokens[rng.Next(TextTokens.Length)]);

                        var document = new SearchDocument(
                            id,
                            string.Join(' ', tokens),
                            new Dictionary<string, string> { ["category"] = rng.Next(2).ToString() },
                            TextFields: rng.NextDouble() < 0.5
                                ? new Dictionary<string, string> { ["title"] = TextTokens[rng.Next(TextTokens.Length)] }
                                : null);
                        store.Add(document);
                        live[id] = document;
                        trace.Add($"{step}:add {id} '{document.Text}' title={(document.TextFields is null ? "" : string.Join(",", document.TextFields.Values))}");
                    }
                    else if (live.Count > 0)
                    {
                        string[] ids = live.Keys.ToArray();
                        string id = ids[rng.Next(ids.Length)];
                        bool removed = store.Remove(id);
                        Assert.True(removed, $"seed={seed} step={step}: journal Remove('{id}') returned false");
                        live.Remove(id);
                        trace.Add($"{step}:remove {id}");
                    }
                }
            }

            using var reopened = new SegmentedTextIndex(directory);
            AssertSegmentMatchesRebuild(reopened, live, rng, seed, 999, "journal replay", trace);
        }
    }

    private static void AssertSegmentMatchesRebuild(
        SegmentedTextIndex store,
        Dictionary<string, SearchDocument> live,
        Random rng,
        int seed,
        int step,
        string phase,
        IReadOnlyList<string>? trace = null)
    {
        var rebuilt = new InMemoryTextIndex();
        rebuilt.Index(live.Values.OrderBy(document => document.Id, StringComparer.Ordinal));
        Assert.True(
            store.Count == rebuilt.Count,
            $"seed={seed} step={step} {phase}: Count {store.Count} != {rebuilt.Count}");
        Assert.True(
            store.VocabularySize == rebuilt.VocabularySize,
            $"seed={seed} step={step} {phase}: VocabularySize {store.VocabularySize} != {rebuilt.VocabularySize}; " +
            $"store=[{string.Join(",", ((IVocabularyIndex)store).Vocabulary.OrderBy(t => t, StringComparer.Ordinal))}] " +
            $"rebuilt=[{string.Join(",", ((IVocabularyIndex)rebuilt).Vocabulary.OrderBy(t => t, StringComparer.Ordinal))}] " +
            $"all-terms=[{string.Join(",", ((IVocabularyIndex)store).Vocabulary.Union(((IVocabularyIndex)rebuilt).Vocabulary).OrderBy(t => t, StringComparer.Ordinal).Select(t => $"{t}:df {store.DocumentFrequency(t)}/{rebuilt.DocumentFrequency(t)},cf {store.CorpusFrequency(t)}/{rebuilt.CorpusFrequency(t)}"))}] " +
            $"live=[{string.Join(" | ", live.Values.OrderBy(d => d.Id, StringComparer.Ordinal).Select(d => $"{d.Id}:{d.Text}/{(d.TextFields is null ? "" : string.Join(",", d.TextFields.Select(kv => kv.Key + "=" + kv.Value)))}"))}] " +
            $"trace=[{string.Join("; ", trace ?? [])}]");
        Assert.True(
            store.CorpusTokenCount == rebuilt.CorpusTokenCount,
            $"seed={seed} step={step} {phase}: CorpusTokenCount {store.CorpusTokenCount} != {rebuilt.CorpusTokenCount}; " +
            $"storeCount={store.Count} rebuiltCount={rebuilt.Count}; " +
            $"live=[{string.Join(" | ", live.Values.OrderBy(d => d.Id, StringComparer.Ordinal).Select(d => $"{d.Id}:{d.Text}"))}] " +
            $"trace=[{string.Join("; ", trace ?? [])}]");
        Assert.True(
            store.AverageDocumentLength == rebuilt.AverageDocumentLength,
            $"seed={seed} step={step} {phase}: AverageDocumentLength {store.AverageDocumentLength:R} != {rebuilt.AverageDocumentLength:R}");

        string query = string.Join(' ', Enumerable.Range(0, rng.Next(1, 4)).Select(_ => Vocabulary[rng.Next(Vocabulary.Length)]));
        var options = new SearchOptions(
            Limit: rng.Next(1, 12),
            Offset: rng.Next(0, 3),
            Filters: rng.NextDouble() < 0.5
                ? [new MetadataFilter("category", MetadataFilterOperator.Equal, rng.Next(2).ToString())]
                : null);

        foreach (int scorerKind in new[] { 0, 3, 4, 5 })
        {
            var storeEngine = new RankedTextSearchEngine(store, BuildScorer(scorerKind));
            var rebuiltEngine = new RankedTextSearchEngine(rebuilt, BuildScorer(scorerKind));
            AssertSamePage(
                rebuiltEngine.Search(query, options),
                storeEngine.Search(query, options),
                $"seed={seed} step={step} {phase}: scorer={scorerKind} query='{query}' limit={options.Limit} offset={options.Offset}");
        }
    }

    [Fact]
    public void JournalReplay_AfterCommits_MatchesTheLiveStoreSnapshot()
    {
        for (int seed = 0; seed < 25; seed++)
        {
            var rng = new Random(seed * 32452843 + 11);
            using var temp = TempDirectory.Create();
            string directory = Path.Combine(temp.Path, $"commit-journal-{seed}");
            Directory.CreateDirectory(directory);

            var live = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);
            var knownIds = Enumerable.Range(0, 10).Select(i => $"doc-{i}").ToArray();
            SegmentedTextIndex? current = new(directory);

            try
            {
                for (int step = 0; step < 35; step++)
                {
                    double roll = rng.NextDouble();

                    if (roll < 0.05)
                    {
                        current.Clear();
                        live.Clear();
                    }
                    else if (roll < 0.11)
                    {
                        SegmentedTextIndex next = current.Commit();
                        current.Dispose();
                        current = next;
                    }
                    else if (roll < 0.16)
                    {
                        var batch = new List<SearchDocument>();
                        foreach (string id in knownIds.Take(rng.Next(0, 5)).OrderBy(_ => rng.Next()))
                        {
                            var tokens = new List<string>();
                            int length = rng.Next(0, 7);
                            for (int t = 0; t < length; t++)
                                tokens.Add(TextTokens[rng.Next(TextTokens.Length)]);

                            batch.Add(new SearchDocument(id, string.Join(' ', tokens)));
                        }

                        current.Index(batch);
                        live.Clear();
                        foreach (var document in batch)
                            live[document.Id] = document;
                    }
                    else if (roll < 0.62)
                    {
                        string id = knownIds[rng.Next(knownIds.Length)];
                        if (live.ContainsKey(id) && rng.NextDouble() < 0.5)
                            id = $"extra-{step}";

                        var tokens = new List<string>();
                        int length = rng.Next(0, 8);
                        for (int t = 0; t < length; t++)
                            tokens.Add(TextTokens[rng.Next(TextTokens.Length)]);

                        var document = new SearchDocument(
                            id,
                            string.Join(' ', tokens),
                            new Dictionary<string, string> { ["category"] = rng.Next(2).ToString() },
                            TextFields: rng.NextDouble() < 0.5
                                ? new Dictionary<string, string> { ["title"] = TextTokens[rng.Next(TextTokens.Length)] }
                                : null);
                        current.Add(document);
                        live[id] = document;
                    }
                    else if (live.Count > 0)
                    {
                        string[] ids = live.Keys.ToArray();
                        string id = ids[rng.Next(ids.Length)];
                        if (!current.Remove(id))
                            throw new InvalidOperationException($"seed={seed} step={step}: Remove('{id}') returned false");
                        live.Remove(id);
                    }
                }

                string before = CaptureSegmentSnapshot(current);
                current.Dispose();
                current = null;

                using var reopened = new SegmentedTextIndex(directory);
                string after = CaptureSegmentSnapshot(reopened);

                Assert.True(
                    before == after,
                    $"seed={seed}: live snapshot differs after journal replay\nbefore={before}\nafter={after}");
            }
            finally
            {
                current?.Dispose();
            }
        }
    }

    private static string CaptureSegmentSnapshot(SegmentedTextIndex store)
    {
        var lines = new List<string>
        {
            $"count={store.Count}",
            $"statN={store.StatisticDocumentCount}",
            $"vocab={store.VocabularySize}",
            $"tokens={store.CorpusTokenCount}",
            $"avgdl={store.AverageDocumentLength:R}",
            $"docs=[{string.Join("|", store.Documents.Select(document => document.Id).OrderBy(id => id, StringComparer.Ordinal))}]",
        };

        foreach (string query in new[] { "common", "common alpha", "title:common", "alpha*", "comon~1" })
        {
            foreach (int scorerKind in new[] { 0, 3, 4, 5 })
            {
                var engine = new RankedTextSearchEngine(store, BuildScorer(scorerKind));
                foreach (var options in new[]
                         {
                             new SearchOptions(Limit: 10),
                             new SearchOptions(Limit: 5, Offset: 2),
                             new SearchOptions(Limit: 10, Filters: [new MetadataFilter("category", MetadataFilterOperator.Equal, "0")]),
                         })
                {
                    string page = string.Join(",", engine.Search(query, options).Select(result =>
                        $"{result.DocumentId}:{BitConverter.DoubleToInt64Bits(result.Score)}"));
                    lines.Add($"{scorerKind}/{query}/{options.Limit}+{options.Offset}/{options.Filters?.Count}:{page}");
                }
            }
        }

        return string.Join("\n", lines);
    }

    [Fact]
    public void MultiSegmentChain_FlushMatchesLiveCorpusAfterRandomOperations()
    {
        for (int seed = 0; seed < 25; seed++)
        {
            var rng = new Random(seed * 48271 + 5);
            var live = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);
            var initial = new List<SearchDocument>();

            for (int i = 0; i < 12; i++)
            {
                var tokens = new List<string>();
                int length = rng.Next(0, 8);
                for (int t = 0; t < length; t++)
                    tokens.Add(TextTokens[rng.Next(TextTokens.Length)]);

                var document = new SearchDocument(
                    $"doc-{i}",
                    string.Join(' ', tokens),
                    new Dictionary<string, string> { ["category"] = rng.Next(2).ToString() },
                    TextFields: rng.NextDouble() < 0.5
                        ? new Dictionary<string, string> { ["title"] = TextTokens[rng.Next(TextTokens.Length)] }
                        : null);
                initial.Add(document);
                live[document.Id] = document;
            }

            int segmentCount = rng.Next(2, 4);
            var segments = new List<SegmentTextIndex>();

            for (int s = 0; s < segmentCount; s++)
            {
                var chunk = new InMemoryTextIndex();
                foreach (var document in initial.Skip(s * initial.Count / segmentCount).Take(
                             (s + 1) * initial.Count / segmentCount - s * initial.Count / segmentCount))
                {
                    chunk.Add(document);
                }

                segments.Add(new SegmentTextIndex(SegmentWriter.Write(chunk)));
            }

            SegmentChain chain = new(segments);

            for (int step = 0; step < 18; step++)
            {
                double roll = rng.NextDouble();

                if (roll < 0.55)
                {
                    string id = $"doc-{rng.Next(16)}";
                    if (live.ContainsKey(id) && rng.NextDouble() < 0.5)
                        id = $"extra-{step}";

                    var tokens = new List<string>();
                    int length = rng.Next(0, 8);
                    for (int t = 0; t < length; t++)
                        tokens.Add(TextTokens[rng.Next(TextTokens.Length)]);

                    var document = new SearchDocument(
                        id,
                        string.Join(' ', tokens),
                        new Dictionary<string, string> { ["category"] = rng.Next(2).ToString() },
                        TextFields: rng.NextDouble() < 0.5
                            ? new Dictionary<string, string> { ["title"] = TextTokens[rng.Next(TextTokens.Length)] }
                            : null);
                    chain.Add(document);
                    live[id] = document;
                }
                else if (live.Count > 0)
                {
                    string[] ids = live.Keys.ToArray();
                    string id = ids[rng.Next(ids.Length)];
                    Assert.True(chain.Remove(id), $"seed={seed} step={step}: Remove('{id}') returned false");
                    live.Remove(id);
                }

                if (step == 8)
                    chain = chain.Merge();
            }

            SegmentTextIndex flushed = chain.Flush();
            var rebuilt = new InMemoryTextIndex();
            rebuilt.Index(live.Values.OrderBy(document => document.Id, StringComparer.Ordinal));

            Assert.True(flushed.Count == rebuilt.Count, $"seed={seed}: Count {flushed.Count} != {rebuilt.Count}");
            Assert.True(
                flushed.VocabularySize == rebuilt.VocabularySize,
                $"seed={seed}: VocabularySize {flushed.VocabularySize} != {rebuilt.VocabularySize}");
            Assert.True(
                flushed.CorpusTokenCount == rebuilt.CorpusTokenCount,
                $"seed={seed}: CorpusTokenCount {flushed.CorpusTokenCount} != {rebuilt.CorpusTokenCount}");
            Assert.True(
                flushed.AverageDocumentLength == rebuilt.AverageDocumentLength,
                $"seed={seed}: AverageDocumentLength {flushed.AverageDocumentLength:R} != {rebuilt.AverageDocumentLength:R}");

            foreach (string query in new[] { "common", "common alpha", "alpha*", "\"common alpha\"" })
            {
                foreach (int scorerKind in new[] { 0, 3, 4, 5 })
                {
                    var flushedEngine = new RankedTextSearchEngine(flushed, BuildScorer(scorerKind));
                    var rebuiltEngine = new RankedTextSearchEngine(rebuilt, BuildScorer(scorerKind));
                    AssertSamePage(
                        rebuiltEngine.Search(query, new SearchOptions(Limit: 20)),
                        flushedEngine.Search(query, new SearchOptions(Limit: 20)),
                        $"seed={seed}: multi-segment flush scorer={scorerKind} query='{query}'");
                }
            }
        }
    }

    [Fact]
    public void TieAwareNdcg_MatchesBruteForceOverAdmissibleOrderings()
    {
        var rng = new Random(20261227);

        for (int caseIndex = 0; caseIndex < 500; caseIndex++)
        {
            int count = rng.Next(1, 6);
            var ranked = new List<SearchResult>(count);
            var qrels = new Dictionary<string, double>(StringComparer.Ordinal);

            for (int i = 0; i < count; i++)
            {
                string id = $"d{i}";
                double score = rng.Next(1, 4);
                ranked.Add(new SearchResult(id, score, new SearchDocument(id, id)));
                qrels[id] = rng.Next(0, 4);
            }

            ranked = ranked.OrderByDescending(result => result.Score).ToList();
            double[] distinctScores = ranked.Select(result => result.Score).Distinct().OrderByDescending(score => score).ToArray();
            int k = rng.Next(1, count + 2);
            NdcgGain gain = rng.Next(2) == 0 ? NdcgGain.Exponential : NdcgGain.Linear;

            var orderings = new List<string[]>();

            void Build(int classIndex, List<string> prefix)
            {
                if (classIndex == distinctScores.Length)
                {
                    orderings.Add(prefix.ToArray());
                    return;
                }

                string[] ids = ranked
                    .Where(result => result.Score == distinctScores[classIndex])
                    .Select(result => result.DocumentId)
                    .ToArray();

                foreach (string[] permutation in Permutations(ids))
                {
                    prefix.AddRange(permutation);
                    Build(classIndex + 1, prefix);
                    prefix.RemoveRange(prefix.Count - permutation.Length, permutation.Length);
                }
            }

            Build(0, []);
            double[] values = orderings
                .Select(ids => RetrievalMetrics.NdcgAtK(ids, qrels, k, gain))
                .ToArray();
            TieAwareMetric metric = RetrievalMetrics.TieAwareNdcgAtK(ranked, qrels, k, gain);

            Assert.True(
                Math.Abs(values.Average() - metric.Expected) <= 1e-12,
                $"case={caseIndex} expected {values.Average():R} from brute force vs {metric.Expected:R}");
            Assert.True(
                Math.Abs(values.Min() - metric.Minimum) <= 1e-12,
                $"case={caseIndex} minimum {values.Min():R} from brute force vs {metric.Minimum:R}");
            Assert.True(
                Math.Abs(values.Max() - metric.Maximum) <= 1e-12,
                $"case={caseIndex} maximum {values.Max():R} from brute force vs {metric.Maximum:R}");
        }
    }

    private static IEnumerable<string[]> Permutations(string[] items)
    {
        if (items.Length <= 1)
        {
            yield return items.ToArray();
            yield break;
        }

        for (int i = 0; i < items.Length; i++)
        {
            string[] rest = items.Where((_, index) => index != i).ToArray();

            foreach (string[] tail in Permutations(rest))
            {
                yield return [items[i], .. tail];
            }
        }
    }

    private static void AssertSameIndexState(
        InMemoryTextIndex live,
        InMemoryTextIndex rebuilt,
        int seed,
        int step)
    {
        Assert.True(live.Count == rebuilt.Count, $"seed={seed} step={step}: Count {live.Count} != {rebuilt.Count}");
        Assert.True(
            live.VocabularySize == rebuilt.VocabularySize,
            $"seed={seed} step={step}: VocabularySize {live.VocabularySize} != {rebuilt.VocabularySize}");
        Assert.True(
            live.CorpusTokenCount == rebuilt.CorpusTokenCount,
            $"seed={seed} step={step}: CorpusTokenCount {live.CorpusTokenCount} != {rebuilt.CorpusTokenCount}");
        Assert.True(
            live.AverageDocumentLength == rebuilt.AverageDocumentLength,
            $"seed={seed} step={step}: AverageDocumentLength {live.AverageDocumentLength:R} != {rebuilt.AverageDocumentLength:R}");

        foreach (string term in Vocabulary.Append("not-in-vocabulary"))
        {
            Assert.True(
                live.DocumentFrequency(term) == rebuilt.DocumentFrequency(term),
                $"seed={seed} step={step}: df('{term}') {live.DocumentFrequency(term)} != {rebuilt.DocumentFrequency(term)}");
            Assert.True(
                live.CorpusFrequency(term) == rebuilt.CorpusFrequency(term),
                $"seed={seed} step={step}: cf('{term}') {live.CorpusFrequency(term)} != {rebuilt.CorpusFrequency(term)}");
        }

        foreach (string field in new[] { "title" })
        {
            Assert.True(
                live.AverageFieldLength(field) == rebuilt.AverageFieldLength(field),
                $"seed={seed} step={step}: AverageFieldLength('{field}') {live.AverageFieldLength(field):R} != {rebuilt.AverageFieldLength(field):R}");

            foreach (string term in Vocabulary)
            {
                Assert.True(
                    live.FieldDocumentFrequency(field, term) == rebuilt.FieldDocumentFrequency(field, term),
                    $"seed={seed} step={step}: FieldDocumentFrequency('{field}','{term}') {live.FieldDocumentFrequency(field, term)} != {rebuilt.FieldDocumentFrequency(field, term)}");
            }
        }

        foreach (string id in rebuilt.Documents.Select(document => document.Id))
        {
            Assert.True(
                live.DocumentLength(id) == rebuilt.DocumentLength(id),
                $"seed={seed} step={step}: DocumentLength('{id}') {live.DocumentLength(id)} != {rebuilt.DocumentLength(id)}");

            foreach (string field in new[] { "title" })
            {
                Assert.True(
                    live.FieldLength(id, field) == rebuilt.FieldLength(id, field),
                    $"seed={seed} step={step}: FieldLength('{id}','{field}') {live.FieldLength(id, field)} != {rebuilt.FieldLength(id, field)}");
            }

            foreach (string term in rebuilt.GetTerms(id).Distinct(StringComparer.Ordinal))
            {
                Assert.True(
                    live.GetTermPositions(id, term).SequenceEqual(rebuilt.GetTermPositions(id, term)),
                    $"seed={seed} step={step}: positions('{id}','{term}') [{string.Join(",", live.GetTermPositions(id, term))}] != [{string.Join(",", rebuilt.GetTermPositions(id, term))}]");
            }

            foreach (string term in Vocabulary)
            {
                int liveTf = live.TermFrequency(id, term);
                int rebuiltTf = rebuilt.TermFrequency(id, term);
                Assert.True(
                    liveTf == rebuiltTf,
                    $"seed={seed} step={step}: tf('{id}','{term}') {liveTf} != {rebuiltTf}");

                int liveFieldTf = live.FieldTermFrequency(id, "title", term);
                int rebuiltFieldTf = rebuilt.FieldTermFrequency(id, "title", term);
                Assert.True(
                    liveFieldTf == rebuiltFieldTf,
                    $"seed={seed} step={step}: field tf('{id}','title','{term}') {liveFieldTf} != {rebuiltFieldTf}");
            }
        }
    }

    private static void AssertSameSearchResults(
        InMemoryTextIndex live,
        InMemoryTextIndex rebuilt,
        Random rng,
        int seed,
        int step)
    {
        string[] queries =
        {
            "common",
            "common alpha",
            "\"common alpha\"",
            "\"alpha common\"",
            "\"common don\"",
            string.Join(' ', Enumerable.Range(0, rng.Next(1, 5)).Select(_ => Vocabulary[rng.Next(Vocabulary.Length)])),
        };

        foreach (string query in queries)
        {
            var options = new SearchOptions(Limit: rng.Next(1, 12), Offset: rng.Next(0, 4));
            foreach (int scorerKind in new[] { 0, 3, 4, 5 })
            {
                var liveEngine = new RankedTextSearchEngine(live, BuildScorer(scorerKind));
                var rebuiltEngine = new RankedTextSearchEngine(rebuilt, BuildScorer(scorerKind));

                AssertSamePage(
                    rebuiltEngine.Search(query, options),
                    liveEngine.Search(query, options),
                    $"seed={seed} step={step} incremental vs rebuild scorer={scorerKind} query='{query}' limit={options.Limit} offset={options.Offset}");
            }
        }

        foreach (string scopedQuery in new[] { "title:common", "title:common alpha", "common" })
        {
            var liveBm25f = new RankedTextSearchEngine(live, new Bm25FScorer());
            var rebuiltBm25f = new RankedTextSearchEngine(rebuilt, new Bm25FScorer());
            AssertSamePage(
                rebuiltBm25f.Search(scopedQuery, new SearchOptions(Limit: 25)),
                liveBm25f.Search(scopedQuery, new SearchOptions(Limit: 25)),
                $"seed={seed} step={step} incremental vs rebuild bm25f query='{scopedQuery}'");
        }
    }

    private static void AssertSamePage(
        IReadOnlyList<SearchResult> expected,
        IReadOnlyList<SearchResult> actual,
        string context)
    {
        Assert.True(
            expected.Count == actual.Count,
            $"{context}: count {expected.Count} != {actual.Count}");

        for (int i = 0; i < expected.Count; i++)
        {
            Assert.True(
                string.Equals(expected[i].DocumentId, actual[i].DocumentId, StringComparison.Ordinal),
                $"{context}: at {i} expected '{expected[i].DocumentId}' got '{actual[i].DocumentId}'");
            Assert.True(
                BitConverter.DoubleToInt64Bits(expected[i].Score) == BitConverter.DoubleToInt64Bits(actual[i].Score),
                $"{context}: at {i} '{expected[i].DocumentId}' score {expected[i].Score:R} != {actual[i].Score:R}");
        }
    }
}
