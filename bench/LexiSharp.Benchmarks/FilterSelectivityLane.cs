using System.Diagnostics;
using System.Globalization;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;

namespace LexiSharp.Benchmarks;

/// <summary>
/// Lexical metadata-filter selectivity sweep: 5,000 synthetic documents, 100 queries, selector
/// 100/10/1/0.1 % plus no-filter control, p50/p95 of five runs per query.
/// </summary>
internal static class FilterSelectivityLane
{
    public static void Run(string[] args)
    {
        int documents = args.Length > 0 && int.TryParse(args[0], CultureInfo.InvariantCulture, out int n) ? n : 5000;
        int queries = args.Length > 1 && int.TryParse(args[1], CultureInfo.InvariantCulture, out int q) ? q : 100;
        bool segment = args.Length > 2 && string.Equals(args[2], "segment", StringComparison.OrdinalIgnoreCase);
        var random = new Random(20261227);
        var docs = new List<SearchDocument>(documents);

        for (int d = 0; d < documents; d++)
        {
            string text = string.Join(' ', Enumerable.Range(0, 25).Select(_ => $"t{random.Next(1000)}"));
            docs.Add(new SearchDocument($"d{d}", text, Fields: new Dictionary<string, string>
            {
                ["bucket"] = (d % 1000).ToString(CultureInfo.InvariantCulture),
            }));
        }

        var memory = new InMemoryTextIndex();
        memory.Index(docs);
        IReadOnlyTextIndex index = segment ? new SegmentTextIndex(SegmentWriter.Write(memory)) : memory;
        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());
        var queryTexts = Enumerable.Range(0, queries)
            .Select(_ => string.Join(' ', Enumerable.Range(0, 8).Select(__ => $"t{random.Next(1000)}")))
            .ToList();

        foreach ((string label, MetadataFilter? filter) in new (string, MetadataFilter?)[]
                 {
                     ("no filter", null),
                     ("100 %", new MetadataFilter("bucket", MetadataFilterOperator.GreaterThan, "-1")),
                     ("10 %", new MetadataFilter("bucket", MetadataFilterOperator.GreaterThan, "899")),
                     ("1 %", new MetadataFilter("bucket", MetadataFilterOperator.GreaterThan, "989")),
                     ("0.1 %", new MetadataFilter("bucket", MetadataFilterOperator.GreaterThan, "998")),
                 })
        {
            var options = filter is null
                ? new SearchOptions(Limit: 10)
                : new SearchOptions(Limit: 10, Filters: [filter]);

            foreach (string query in queryTexts.Take(5))
                _ = engine.Search(query, options);

            var microseconds = new List<double>(queries * 5);

            foreach (string query in queryTexts)
            {
                for (int run = 0; run < 5; run++)
                {
                    long started = Stopwatch.GetTimestamp();
                    _ = engine.Search(query, options);
                    microseconds.Add(Stopwatch.GetElapsedTime(started).TotalMicroseconds);
                }
            }

            microseconds.Sort();
            Console.WriteLine(
                $"filter-selectivity {(segment ? "segment" : "memory"),-7} {label,-10} p50 {microseconds[microseconds.Count / 2],8:0.0} µs " +
                $"p95 {microseconds[(int)(microseconds.Count * 0.95)],8:0.0} µs");
        }
    }
}
