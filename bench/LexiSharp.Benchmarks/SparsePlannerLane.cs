using System.Diagnostics;
using System.Globalization;
using System.Reflection;

using LexiSharp.Core;
using LexiSharp.Indexing;

namespace LexiSharp.Benchmarks;

/// <summary>
/// Prototype sparse query planner measurement: runs the inverted posting fold and the public
/// block-max engine at several block sizes over the same real query vector and records per-query
/// cost features, latencies, the per-query oracle and the feature/latency CSV for offline fitting.
/// </summary>
/// <remarks>
/// Jalon A W1: this lane lives entirely in the benchmark project; it does not change any engine
/// API or default. It reads private layout arrays by reflection only to expose the O(Q) features a
/// future cost model would compute from the engine itself (term-block entries, postings, query
/// term count). The CSV is the calibration data for the planner and the oracle bound for regret.
/// </remarks>
internal static partial class SparseBlockLane
{
    private static readonly FieldInfo TermIdsField = RequireField("_termIds");
    private static readonly FieldInfo PostingOffsetsField = RequireField("_postingOffsets");
    private static readonly FieldInfo BlockOffsetsField = RequireField("_blockOffsets");

    public static void RunPlanner(string[] args)
    {
        string? vectorsDirectory = null;
        string? corpus = null;
        string dataDirectory = DefaultDataDirectory;
        string sizeList = DefaultBmpSizes;
        string orderName = "cluster";
        string precisionName = "float";
        int limit = 10;
        int queryLimit = int.MaxValue;
        int runs = 3;
        bool allQueries = false;
        string? output = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--vectors" when i + 1 < args.Length:
                    vectorsDirectory = args[++i];
                    break;
                case "--corpus" when i + 1 < args.Length:
                    corpus = args[++i];
                    break;
                case "--data" when i + 1 < args.Length:
                    dataDirectory = args[++i];
                    break;
                case "--sizes" when i + 1 < args.Length:
                    sizeList = args[++i];
                    break;
                case "--order" when i + 1 < args.Length:
                    orderName = args[++i];
                    break;
                case "--precision" when i + 1 < args.Length:
                    precisionName = args[++i];
                    break;
                case "--limit" when i + 1 < args.Length:
                    limit = ParsePositive(args[++i], "limit");
                    break;
                case "--queries" when i + 1 < args.Length:
                    queryLimit = ParsePositive(args[++i], "queries");
                    break;
                case "--runs" when i + 1 < args.Length:
                    runs = ParsePositive(args[++i], "runs");
                    break;
                case "--all":
                    allQueries = true;
                    break;
                case "--out" when i + 1 < args.Length:
                    output = args[++i];
                    break;
                default:
                    throw new ArgumentException(
                        $"Unrecognised sparse-planner argument '{args[i]}'. Usage: sparse-planner " +
                        "--vectors <dir> --corpus <name> [--data <dir>] [--sizes 8,32,128] " +
                        "[--order cluster|insertion] [--precision float|uint8] [--limit 10] " +
                        "[--queries <n>] [--runs 3] [--all] [--out <csv>]");
            }
        }

        if (vectorsDirectory is null || corpus is null)
        {
            throw new ArgumentException(
                "sparse-planner needs --vectors <dir> and --corpus <name>. Usage: sparse-planner " +
                "--vectors <dir> --corpus <name> [--data <dir>] [--sizes 8,32,128] " +
                "[--order cluster|insertion] [--precision float|uint8] [--limit 10] " +
                "[--queries <n>] [--runs 3] [--all] [--out <csv>]");
        }

        int[] sizes = ParseSpans(sizeList);
        SparseBlockOrder order = orderName switch
        {
            "insertion" => SparseBlockOrder.Insertion,
            "cluster" => SparseBlockOrder.Cluster,
            _ => throw new ArgumentException($"sparse-planner does not know order '{orderName}'."),
        };
        SparseBlockPrecision precision = precisionName switch
        {
            "float" => SparseBlockPrecision.Float32,
            "uint8" => SparseBlockPrecision.Uint8,
            _ => throw new ArgumentException($"sparse-planner does not know precision '{precisionName}'."),
        };

        var vectors = LoadVectors(Path.Combine(vectorsDirectory, $"{corpus}.docs.tsv"));
        var queryVectors = LoadVectors(Path.Combine(vectorsDirectory, $"{corpus}.queries.tsv"));
        var documents = LoadDocuments(Path.Combine(dataDirectory, corpus, "corpus.jsonl"), vectors);
        var rawQueries = LoadQueries(Path.Combine(dataDirectory, corpus, "queries.jsonl"), queryVectors, queryLimit);
        var qrels = LoadQrels(Path.Combine(dataDirectory, corpus, "qrels", "test.tsv"));
        List<(string Id, Dictionary<string, float> Vector)> queries =
            !allQueries && qrels.Count > 0
                ? [.. rawQueries.Where(query => qrels.ContainsKey(query.Id))]
                : rawQueries;

        if (queries.Count == 0)
            throw new InvalidOperationException("sparse-planner has no queries to run.");

        var entries = new List<SparseIndexEntry>(documents.Count);

        foreach ((string id, Dictionary<string, float> vector) in documents)
            entries.Add(new SparseIndexEntry(new SearchDocument(id, id), vector));

        var provider = new PlannerQueryProvider(queries);
        var options = new SearchOptions(Limit: limit, ParseQuerySyntax: false);

        var posting = new SparseTextSearchEngine(provider);
        posting.Import(entries);

        var blockEngines = new SparseBlockMaxSearchEngine[sizes.Length];

        for (int s = 0; s < sizes.Length; s++)
        {
            blockEngines[s] = new SparseBlockMaxSearchEngine(
                entries,
                provider,
                new SparseBlockMaxOptions
                {
                    BlockSize = sizes[s],
                    Order = order,
                    Precision = precision,
                    Plan = SparseBlockQueryPlan.BlockMax,
                });
        }

        var strategies = new List<(string Name, Func<string, SearchOptions, IReadOnlyList<SearchResult>> Search)>
        {
            ("posting", (query, searchOptions) => posting.Search(query, searchOptions)),
        };

        for (int s = 0; s < sizes.Length; s++)
        {
            SparseBlockMaxSearchEngine engine = blockEngines[s];
            strategies.Add(($"bm{sizes[s]}", (query, searchOptions) => engine.Search(query, searchOptions)));
        }

        // Two full passes warm every query cache and tiered JIT before measuring.
        for (int round = 0; round < 2; round++)
        {
            foreach ((string id, _) in queries)
            {
                _ = posting.Search(id, options);

                foreach (SparseBlockMaxSearchEngine engine in blockEngines)
                    _ = engine.Search(id, options);
            }
        }

        var referencePages = new (string[] Ids, double[] Scores)[queries.Count];

        for (int q = 0; q < queries.Count; q++)
        {
            var page = posting.Search(queries[q].Id, options);
            referencePages[q] = ([.. page.Select(result => result.DocumentId)], [.. page.Select(result => result.Score)]);
        }

        var latencies = new double[queries.Count, strategies.Count];
        long[,,] features = new long[blockEngines.Length, queries.Count, 3]; // Q, E_postings, E_blocks
        int mismatches = 0;
        double maxScoreDifference = 0;

        for (int q = 0; q < queries.Count; q++)
        {
            string id = queries[q].Id;
            Dictionary<string, float> queryVector = queries[q].Vector;

            for (int e = 0; e < blockEngines.Length; e++)
            {
                (long terms, long postings, long blocks) = MeasureFeatures(blockEngines[e], queryVector);
                features[e, q, 0] = terms;
                features[e, q, 1] = postings;
                features[e, q, 2] = blocks;
            }

            for (int s = 0; s < strategies.Count; s++)
            {
                var samples = new double[runs];

                for (int run = 0; run < runs; run++)
                {
                    long started = Stopwatch.GetTimestamp();
                    var page = strategies[s].Search(id, options);
                    samples[run] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

                    if (run == 0 && s > 0)
                    {
                        string[] actual = [.. page.Select(result => result.DocumentId)];
                        var expected = referencePages[q];

                        if (!actual.SequenceEqual(expected.Ids))
                            mismatches++;
                        else if (precision == SparseBlockPrecision.Float32)
                        {
                            for (int k = 0; k < page.Count; k++)
                                maxScoreDifference = Math.Max(maxScoreDifference, Math.Abs(page[k].Score - expected.Scores[k]));
                        }
                    }
                }

                Array.Sort(samples);
                latencies[q, s] = samples[samples.Length / 2];
            }
        }

        Console.WriteLine(
            $"sparse-planner {corpus}: {Number(entries.Count)} documents, {Number(queries.Count)} queries, " +
            $"k={limit}, order={orderName}, precision={precisionName}, runs={runs}");
        Console.WriteLine(
            "  strategy     p50 ms   p95 ms  avg E_blocks  avg E_postings  oracle wins");

        int[] oracleWins = new int[strategies.Count];
        var oracleLatency = new List<double>(queries.Count);

        for (int q = 0; q < queries.Count; q++)
        {
            int best = 0;

            for (int s = 1; s < strategies.Count; s++)
            {
                if (latencies[q, s] < latencies[q, best])
                    best = s;
            }

            oracleWins[best]++;
            oracleLatency.Add(latencies[q, best]);
        }

        for (int s = 0; s < strategies.Count; s++)
        {
            var values = new List<double>(queries.Count);

            for (int q = 0; q < queries.Count; q++)
                values.Add(latencies[q, s]);

            values.Sort();
            double avgBlocks = 0;
            double avgPostings = 0;

            if (s > 0)
            {
                int e = s - 1;

                for (int q = 0; q < queries.Count; q++)
                {
                    avgBlocks += features[e, q, 2];
                    avgPostings += features[e, q, 1];
                }

                avgBlocks /= queries.Count;
                avgPostings /= queries.Count;
            }

            Console.WriteLine(
                $"  {strategies[s].Name,-9} {values[values.Count / 2],7:0.000} {values[(int)(values.Count * 0.95)],8:0.000} " +
                $"{avgBlocks,14:0} {avgPostings,15:0} {oracleWins[s],12}");
        }

        oracleLatency.Sort();
        Console.WriteLine(
            $"  oracle    {oracleLatency[oracleLatency.Count / 2],7:0.000} {oracleLatency[(int)(oracleLatency.Count * 0.95)],8:0.000} " +
            $"  mismatches={mismatches}, maxΔscore={maxScoreDifference.ToString("0.####", CultureInfo.InvariantCulture)}");

        if (output is not null)
        {
            WritePlannerCsv(output, corpus, queries, sizes, features, latencies, strategies.Count);
            Console.WriteLine($"  wrote {output}");
        }
    }

    private static (long Terms, long Postings, long Blocks) MeasureFeatures(
        SparseBlockMaxSearchEngine engine,
        Dictionary<string, float> queryVector)
    {
        var termIds = (Dictionary<string, int>)TermIdsField.GetValue(engine)!;
        var postingOffsets = (int[])PostingOffsetsField.GetValue(engine)!;
        var blockOffsets = (int[])BlockOffsetsField.GetValue(engine)!;
        long terms = 0;
        long postings = 0;
        long blocks = 0;

        foreach ((string term, float weight) in queryVector)
        {
            if (!float.IsFinite(weight) || weight <= 0 || !termIds.TryGetValue(term, out int termId))
                continue;

            terms++;
            postings += postingOffsets[termId + 1] - postingOffsets[termId];
            blocks += blockOffsets[termId + 1] - blockOffsets[termId];
        }

        return (terms, postings, blocks);
    }

    private static void WritePlannerCsv(
        string path,
        string corpus,
        List<(string Id, Dictionary<string, float> Vector)> queries,
        int[] sizes,
        long[,,] features,
        double[,] latencies,
        int strategyCount)
    {
        using var writer = new StreamWriter(path);
        var header = new List<string> { "corpus", "query", "Q", "E_postings" };

        foreach (int size in sizes)
            header.Add($"E_blocks_{size}");

        header.Add("latency_posting");

        foreach (int size in sizes)
            header.Add($"latency_bm{size}");

        header.Add("oracle_ms");
        writer.WriteLine(string.Join(',', header));

        for (int q = 0; q < queries.Count; q++)
        {
            var row = new List<string>
            {
                corpus,
                queries[q].Id,
                features[0, q, 0].ToString(CultureInfo.InvariantCulture),
                features[0, q, 1].ToString(CultureInfo.InvariantCulture),
            };

            for (int e = 0; e < sizes.Length; e++)
                row.Add(features[e, q, 2].ToString(CultureInfo.InvariantCulture));

            double oracle = double.PositiveInfinity;

            for (int s = 0; s < strategyCount; s++)
            {
                row.Add(latencies[q, s].ToString("R", CultureInfo.InvariantCulture));
                oracle = Math.Min(oracle, latencies[q, s]);
            }

            row.Add(oracle.ToString("R", CultureInfo.InvariantCulture));
            writer.WriteLine(string.Join(',', row));
        }
    }

    private static FieldInfo RequireField(string name) =>
        typeof(SparseBlockMaxSearchEngine).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"SparseBlockMaxSearchEngine no longer has a field '{name}'.");

    private sealed class PlannerQueryProvider : ISparseEmbeddingProvider
    {
        private readonly Dictionary<string, IReadOnlyDictionary<string, float>> _vectors = new(StringComparer.Ordinal);

        public PlannerQueryProvider(List<(string Id, Dictionary<string, float> Vector)> queries)
        {
            foreach ((string id, Dictionary<string, float> vector) in queries)
                _vectors[id] = vector;
        }

        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(
            string text,
            EmbeddingUse use,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(
                _vectors.TryGetValue(text, out IReadOnlyDictionary<string, float>? vector)
                    ? vector
                    : new Dictionary<string, float>());
    }
}
