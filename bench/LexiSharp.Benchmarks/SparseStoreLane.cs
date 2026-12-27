using System.Diagnostics;
using System.Globalization;

using LexiSharp.Core;
using LexiSharp.Indexing;

namespace LexiSharp.Benchmarks;

/// <summary>
/// LXSP v1 durable block-max layout: write/read bytes and compare latency/parity with the fresh
/// in-memory engine on the real sparse vector sets. Uses the internal serializer via friend-
/// assembly access; no public API is added before these figures are reviewed.
/// </summary>
internal static partial class SparseBlockLane
{
    public static void RunStore(string[] args)
    {
        string? vectorsDirectory = null;
        string? corpus = null;
        string dataDirectory = DefaultDataDirectory;
        string sizeList = "8,32";
        string precisionList = "float,uint8";
        int limit = 10;
        int queryLimit = int.MaxValue;
        bool allQueries = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--vectors" when i + 1 < args.Length: vectorsDirectory = args[++i]; break;
                case "--corpus" when i + 1 < args.Length: corpus = args[++i]; break;
                case "--data" when i + 1 < args.Length: dataDirectory = args[++i]; break;
                case "--sizes" when i + 1 < args.Length: sizeList = args[++i]; break;
                case "--precision" when i + 1 < args.Length: precisionList = args[++i]; break;
                case "--limit" when i + 1 < args.Length: limit = ParsePositive(args[++i], "limit"); break;
                case "--queries" when i + 1 < args.Length: queryLimit = ParsePositive(args[++i], "queries"); break;
                case "--all": allQueries = true; break;
                default: throw new ArgumentException(
                    "usage: sparse-store --vectors <dir> --corpus <name> [--data <dir>] [--sizes 8,32] " +
                    "[--precision float,uint8] [--limit 10] [--queries <n>] [--all]");
            }
        }

        if (vectorsDirectory is null || corpus is null)
            throw new ArgumentException("sparse-store needs --vectors <dir> and --corpus <name>.");

        int[] sizes = ParseSpans(sizeList);
        string[] precisions = precisionList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (precisions.Length == 0) throw new ArgumentException("sparse-store needs at least one precision.");

        var vectors = LoadVectors(Path.Combine(vectorsDirectory, $"{corpus}.docs.tsv"));
        var queryVectors = LoadVectors(Path.Combine(vectorsDirectory, $"{corpus}.queries.tsv"));
        var documents = LoadDocuments(Path.Combine(dataDirectory, corpus, "corpus.jsonl"), vectors);
        var rawQueries = LoadQueries(Path.Combine(dataDirectory, corpus, "queries.jsonl"), queryVectors, queryLimit);
        var qrels = LoadQrels(Path.Combine(dataDirectory, corpus, "qrels", "test.tsv"));
        var queries = !allQueries && qrels.Count > 0 ? rawQueries.Where(q => qrels.ContainsKey(q.Id)).ToList() : rawQueries;
        if (queries.Count == 0) throw new InvalidOperationException("sparse-store has no queries.");

        var entries = new List<SparseIndexEntry>(documents.Count);
        var provider = new StoreProvider(queries);
        foreach ((string id, Dictionary<string, float> vector) in documents)
            entries.Add(new SparseIndexEntry(new SearchDocument(id, id), vector));

        var searchOptions = new SearchOptions(Limit: limit, ParseQuerySyntax: false);
        Console.WriteLine($"sparse-store {corpus}: {Number(entries.Count)} documents, {Number(queries.Count)} queries");

        foreach (int size in sizes)
        {
            foreach (string precisionName in precisions)
            {
                SparseBlockPrecision precision = precisionName switch
                {
                    "float" => SparseBlockPrecision.Float32,
                    "uint8" => SparseBlockPrecision.Uint8,
                    _ => throw new ArgumentException($"unknown precision '{precisionName}'"),
                };
                var options = new SparseBlockMaxOptions { BlockSize = size, Order = SparseBlockOrder.Cluster, Precision = precision };
                var build = Stopwatch.StartNew();
                var fresh = new SparseBlockMaxSearchEngine(entries, provider, options);
                build.Stop();

                var save = Stopwatch.StartNew();
                byte[] bytes = SparseIndexStorage.SaveBlockMax(fresh);
                save.Stop();

                var load = Stopwatch.StartNew();
                var restored = SparseIndexStorage.LoadBlockMax(bytes, provider);
                load.Stop();

                for (int round = 0; round < 2; round++)
                    foreach (var (id, _) in queries)
                    {
                        _ = fresh.Search(id, searchOptions);
                        _ = restored.Search(id, searchOptions);
                    }

                var freshMs = new List<double>(queries.Count);
                var restoredMs = new List<double>(queries.Count);
                int mismatches = 0;

                foreach (var (id, _) in queries)
                {
                    long t = Stopwatch.GetTimestamp();
                    var expected = fresh.Search(id, searchOptions);
                    freshMs.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);

                    t = Stopwatch.GetTimestamp();
                    var actual = restored.Search(id, searchOptions);
                    restoredMs.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);

                    if (!actual.Select(r => r.DocumentId).SequenceEqual(expected.Select(r => r.DocumentId)))
                        mismatches++;
                    else
                        for (int k = 0; k < expected.Count; k++)
                            if (Math.Abs(expected[k].Score - actual[k].Score) > 1e-9) { mismatches++; break; }
                }

                freshMs.Sort();
                restoredMs.Sort();
                Console.WriteLine(
                    $"  b={size,-3} {precisionName,-5} bytes {Number(bytes.Length),10} build {build.Elapsed.TotalMilliseconds,5:0} ms " +
                    $"save {save.Elapsed.TotalMilliseconds,4:0} ms load {load.Elapsed.TotalMilliseconds,4:0} ms " +
                    $"query fresh {freshMs[freshMs.Count / 2]:0.000} / restored {restoredMs[restoredMs.Count / 2]:0.000} ms mismatches {mismatches}");
            }
        }
    }

    private sealed class StoreProvider : ISparseEmbeddingProvider
    {
        private readonly Dictionary<string, IReadOnlyDictionary<string, float>> _vectors = new(StringComparer.Ordinal);

        public StoreProvider(IEnumerable<(string Id, Dictionary<string, float> Vector)> queries)
        {
            foreach ((string id, Dictionary<string, float> vector) in queries)
                _vectors[id] = vector;
        }

        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(
            string text, EmbeddingUse use, CancellationToken cancellationToken = default) =>
            Task.FromResult(_queries(text));

        private IReadOnlyDictionary<string, float> _queries(string text) =>
            _vectors.TryGetValue(text, out var vector) ? vector : new Dictionary<string, float>();
    }
}
