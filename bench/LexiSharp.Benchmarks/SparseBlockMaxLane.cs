using System.Diagnostics;
using System.Globalization;

namespace LexiSharp.Benchmarks;

/// <summary>
/// What the shipped <see cref="LexiSharp.Indexing.SparseBlockMaxSearchEngine"/> costs on a real
/// learned-sparse vector set, against the exhaustive <see cref="LexiSharp.Indexing.SparseTextSearchEngine"/>
/// over the same entries and query vectors.
/// </summary>
/// <remarks>
/// The <c>sparse-bmp</c> lane measures a prototype and its ceiling; this lane builds the public
/// immutable engine through its real constructor and reports its build time, blocks and query
/// latency. Float32 pages are compared with the dictionary engine's ordered top-k; Uint8 rows
/// report the ordered mismatch count and mean top-k overlap because quantization is a different
/// scoring scale by design.
/// </remarks>
internal static partial class SparseBlockLane
{
    public static void RunPublic(string[] args)
    {
        string? vectorsDirectory = null;
        string? corpus = null;
        string dataDirectory = DefaultDataDirectory;
        string sizeList = DefaultBmpSizes;
        string orderList = DefaultBmpOrders;
        string precisionList = DefaultBmpPrecisions;
        string planName = "blockmax";
        int limit = 10;
        int queryLimit = int.MaxValue;
        bool allQueries = false;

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
                case "--orders" when i + 1 < args.Length:
                    orderList = args[++i];
                    break;
                case "--precision" when i + 1 < args.Length:
                    precisionList = args[++i];
                    break;
                case "--plan" when i + 1 < args.Length:
                    planName = args[++i];
                    break;
                case "--limit" when i + 1 < args.Length:
                    limit = ParsePositive(args[++i], "limit");
                    break;
                case "--queries" when i + 1 < args.Length:
                    queryLimit = ParsePositive(args[++i], "queries");
                    break;
                case "--all":
                    allQueries = true;
                    break;
                default:
                    throw new ArgumentException(
                        $"Unrecognised sparse-block-max argument '{args[i]}'. Usage: sparse-block-max " +
                        "--vectors <dir> --corpus <name> [--data <dir>] [--sizes 8,32,128] " +
                        "[--orders insertion,cluster] [--precision float,uint8] [--plan auto|blockmax|posting] [--queries <n>] [--all]");
            }
        }

        if (vectorsDirectory is null || corpus is null)
        {
            throw new ArgumentException(
                "sparse-block-max needs --vectors <dir> and --corpus <name>. Usage: sparse-block-max " +
                "--vectors <dir> --corpus <name> [--data <dir>] [--sizes 8,32,128] " +
                "[--orders insertion,cluster] [--precision float,uint8] [--queries <n>] [--all]");
        }

        int[] sizes = ParseSpans(sizeList);
        string[] orders = orderList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] precisions = precisionList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        LexiSharp.Indexing.SparseBlockQueryPlan plan = planName switch
        {
            "auto" => LexiSharp.Indexing.SparseBlockQueryPlan.Auto,
            "blockmax" => LexiSharp.Indexing.SparseBlockQueryPlan.BlockMax,
            "posting" => LexiSharp.Indexing.SparseBlockQueryPlan.PostingFold,
            _ => throw new ArgumentException($"sparse-block-max does not know plan '{planName}'; use auto, blockmax or posting."),
        };

        if (orders.Length == 0 || precisions.Length == 0)
            throw new ArgumentException("sparse-block-max needs at least one order and one precision.");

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
            throw new InvalidOperationException("sparse-block-max has no queries to run.");

        var entries = new List<LexiSharp.Indexing.SparseIndexEntry>(documents.Count);
        var provider = new PublicQueryProvider();

        foreach ((string id, Dictionary<string, float> vector) in documents)
        {
            entries.Add(new LexiSharp.Indexing.SparseIndexEntry(
                new LexiSharp.Core.SearchDocument(id, id),
                vector));
        }

        foreach ((string id, Dictionary<string, float> vector) in queries)
            provider.Add(id, vector);

        var options = new LexiSharp.Core.SearchOptions(Limit: limit, ParseQuerySyntax: false);
        var reference = new LexiSharp.Indexing.SparseTextSearchEngine(provider);
        var referenceBuild = Stopwatch.StartNew();
        reference.Import(entries);
        referenceBuild.Stop();

        for (int round = 0; round < 2; round++)
        {
            foreach ((string id, _) in queries)
                _ = reference.Search(id, options);
        }

        var referenceLatency = new List<double>(queries.Count);
        var referencePages = new List<(string[] Ids, double[] Scores)>(queries.Count);

        foreach ((string id, _) in queries)
        {
            long started = Stopwatch.GetTimestamp();
            var page = reference.Search(id, options);
            referenceLatency.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            referencePages.Add(([.. page.Select(result => result.DocumentId)], [.. page.Select(result => result.Score)]));
        }

        referenceLatency.Sort();
        Console.WriteLine(
            $"sparse-block-max {corpus}: {Number(entries.Count)} documents, {Number(queries.Count)} queries, " +
            $"k={limit}, plan={planName}, vectors={vectorsDirectory}");
        Console.WriteLine(
            $"  reference  sparse-engine exhaustive: build {referenceBuild.Elapsed.TotalMilliseconds:0} ms, " +
            $"p50 {referenceLatency[referenceLatency.Count / 2]:0.000} ms, " +
            $"p95 {referenceLatency[(int)(referenceLatency.Count * 0.95)]:0.000} ms");

        foreach (string orderName in orders)
        {
            LexiSharp.Indexing.SparseBlockOrder order = orderName switch
            {
                "insertion" => LexiSharp.Indexing.SparseBlockOrder.Insertion,
                "cluster" => LexiSharp.Indexing.SparseBlockOrder.Cluster,
                _ => throw new ArgumentException($"sparse-block-max does not know order '{orderName}'."),
            };

            foreach (string precisionName in precisions)
            {
                LexiSharp.Indexing.SparseBlockPrecision precision = precisionName switch
                {
                    "float" => LexiSharp.Indexing.SparseBlockPrecision.Float32,
                    "uint8" => LexiSharp.Indexing.SparseBlockPrecision.Uint8,
                    _ => throw new ArgumentException($"sparse-block-max does not know precision '{precisionName}'; use float or uint8."),
                };

                foreach (int size in sizes)
                {
                    var blockOptions = new LexiSharp.Indexing.SparseBlockMaxOptions
                    {
                        BlockSize = size,
                        Order = order,
                        Precision = precision,
                        Plan = plan,
                    };
                    var build = Stopwatch.StartNew();
                    var engine = new LexiSharp.Indexing.SparseBlockMaxSearchEngine(entries, provider, blockOptions);
                    build.Stop();

                    for (int round = 0; round < 2; round++)
                    {
                        foreach ((string id, _) in queries)
                            _ = engine.Search(id, options);
                    }

                    var latency = new List<double>(queries.Count);
                    int mismatches = 0;
                    double overlap = 0;
                    double maxScoreDifference = 0;

                    for (int q = 0; q < queries.Count; q++)
                    {
                        string id = queries[q].Id;
                        long started = Stopwatch.GetTimestamp();
                        var page = engine.Search(id, options);
                        latency.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);

                        var expected = referencePages[q];
                        string[] actualIds = [.. page.Select(result => result.DocumentId)];

                        if (!actualIds.SequenceEqual(expected.Ids))
                            mismatches++;

                        if (precision == LexiSharp.Indexing.SparseBlockPrecision.Float32 && actualIds.SequenceEqual(expected.Ids))
                        {
                            for (int k = 0; k < page.Count; k++)
                                maxScoreDifference = Math.Max(maxScoreDifference, Math.Abs(page[k].Score - expected.Scores[k]));
                        }

                        var expectedSet = expected.Ids.ToHashSet(StringComparer.Ordinal);
                        var actualSet = actualIds.ToHashSet(StringComparer.Ordinal);
                        int shared = actualSet.Count(expectedSet.Contains);
                        int union = actualSet.Count + expectedSet.Count - shared;
                        overlap += union == 0 ? 1 : (double)shared / union;
                    }

                    latency.Sort();
                    Console.WriteLine(
                        $"  {orderName,-9} b={size,-3} {precisionName,-5} build {build.Elapsed.TotalMilliseconds,5:0} ms, " +
                        $"blocks {engine.BlockCount,4}, p50 {latency[latency.Count / 2]:0.000} ms, " +
                        $"p95 {latency[(int)(latency.Count * 0.95)]:0.000} ms, " +
                        $"mismatches {mismatches}, overlap {Percent(overlap / queries.Count, 1)}" +
                        (precision == LexiSharp.Indexing.SparseBlockPrecision.Float32
                            ? $", maxΔscore {maxScoreDifference.ToString("0.####", CultureInfo.InvariantCulture)}"
                            : string.Empty));
                }
            }
        }
    }

    private sealed class PublicQueryProvider : LexiSharp.Core.ISparseEmbeddingProvider
    {
        private readonly Dictionary<string, IReadOnlyDictionary<string, float>> _vectors = new(StringComparer.Ordinal);

        public void Add(string text, IReadOnlyDictionary<string, float> vector) => _vectors[text] = vector;

        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(
            string text,
            LexiSharp.Core.EmbeddingUse use,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(
                _vectors.TryGetValue(text, out IReadOnlyDictionary<string, float>? vector)
                    ? vector
                    : new Dictionary<string, float>());
    }
}
