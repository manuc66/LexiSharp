using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;

namespace LexiSharp.Benchmarks;

/// <summary>
/// Throughput of one shared <see cref="RankedTextSearchEngine"/> under 1, 4 and 8 callers, for a
/// plain query and a quoted phrase query, on the 10,000-document synthetic corpus.
/// </summary>
/// <remarks>
/// The allocation figures above the throughput table are deterministic and single-threaded; the
/// throughput is a stopwatch over dedicated threads with a barrier between warm-up and measurement,
/// reported as median and per-run range. Compare two builds by running this lane on each with the
/// same host state: the throughput columns are not a BenchmarkDotNet report and carry the usual
/// host-drift caveat.
/// </remarks>
internal static class SearchThroughputLane
{
    private const int DocumentCount = 10_000;
    private const int WordsPerDocument = 50;
    private const int DefaultRuns = 2;
    private const int WarmUpMs = 700;
    private const int MeasureMs = 1_500;

    private static readonly int[] CallerCounts = [1, 4, 8];
    private static readonly (string Name, string Query)[] Queries =
    [
        ("plain", "search engine"),
        ("phrase", "\"search engine\""),
    ];

    private static long _sink;

    public static void Run(string[] args)
    {
        int runs = Parse(args);

        var index = new InMemoryTextIndex();
        index.Index(CorpusFactory.CreateDocuments(DocumentCount, WordsPerDocument));
        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());
        var options = new SearchOptions(Limit: 10);

        // Warm the posting flats and every pooled buffer before any measurement.
        for (int i = 0; i < 500; i++)
        {
            foreach (var (_, query) in Queries)
                _sink += engine.Search(query, options).Count;
        }

        Console.WriteLine("LexiSharp search throughput lane — one shared engine, plain and phrase queries");
        Console.WriteLine($"host      {RuntimeInformation.OSDescription} / {RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine($"cpu       {CpuModel()}, {Environment.ProcessorCount} logical processors");
        Console.WriteLine($"runtime   {RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"corpus    {Number(DocumentCount)} documents × {WordsPerDocument} words, BM25, Limit 10");
        Console.WriteLine($"shape     warm-up {WarmUpMs} ms, measurement {MeasureMs} ms, {runs} run(s) per row");

        foreach (var (name, query) in Queries)
        {
            long allocated = MeasureAllocation(engine, query, options);
            Console.WriteLine($"allocation {name,-6} {Number(allocated)} B/search");
        }

        var results = new List<Result>(runs * CallerCounts.Length * Queries.Length);

        foreach (int callers in CallerCounts)
        {
            foreach (var (name, query) in Queries)
            {
                for (int run = 1; run <= runs; run++)
                    results.Add(Measure(engine, query, name, callers, run, options));
            }
        }

        Console.WriteLine();
        Console.WriteLine($"--- summary (median of {runs} run(s), min–max in parentheses) ---");
        Console.WriteLine("callers query  throughput");

        foreach (int callers in CallerCounts)
        {
            foreach (var (name, _) in Queries)
            {
                double[] values = results
                    .Where(r => r.Callers == callers && r.Name == name)
                    .Select(r => r.SearchesPerSecond)
                    .OrderBy(v => v)
                    .ToArray();

                string median = Number(Median(values)) + "/s";
                string range = Number(values[0]) + "–" + Number(values[^1]) + "/s";

                Console.WriteLine($"{callers,7} {name,-6} {median} ({range})");
            }
        }
    }

    private static Result Measure(
        RankedTextSearchEngine engine,
        string query,
        string name,
        int callers,
        int run,
        SearchOptions options)
    {
        var counts = new long[callers];
        var elapsed = new double[callers];
        var sinks = new long[callers];
        using var ready = new CountdownEvent(callers);
        using var gate = new ManualResetEventSlim(false);
        using var barrier = new Barrier(callers);

        var threads = new Thread[callers];

        for (int i = 0; i < callers; i++)
        {
            int slot = i;

            threads[i] = new Thread(() =>
            {
                ready.Signal();
                gate.Wait();

                var stopwatch = Stopwatch.StartNew();
                long sink = 0;

                while (stopwatch.ElapsedMilliseconds < WarmUpMs)
                    sink += engine.Search(query, options).Count;

                barrier.SignalAndWait();
                stopwatch.Restart();

                long measured = 0;

                while (stopwatch.ElapsedMilliseconds < MeasureMs)
                {
                    sink += engine.Search(query, options).Count;
                    measured++;
                }

                elapsed[slot] = stopwatch.Elapsed.TotalSeconds;
                counts[slot] = measured;
                sinks[slot] = sink;
            })
            {
                IsBackground = true,
                Name = "lexisharp-throughput-" + slot.ToString(CultureInfo.InvariantCulture),
            };

            threads[i].Start();
        }

        ready.Wait();
        gate.Set();

        foreach (var thread in threads)
            thread.Join();

        long total = 0;
        foreach (long count in counts)
            total += count;

        long sinkTotal = 0;
        foreach (long sink in sinks)
            sinkTotal += sink;

        Interlocked.Add(ref _sink, sinkTotal);

        double seconds = 0;
        foreach (double workerSeconds in elapsed)
            seconds = Math.Max(seconds, workerSeconds);

        return new Result(callers, name, run, seconds <= 0 ? 0 : total / seconds);
    }

    private static long MeasureAllocation(RankedTextSearchEngine engine, string query, SearchOptions options)
    {
        for (int i = 0; i < 100; i++)
            _sink += engine.Search(query, options).Count;

        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < 100; i++)
            _sink += engine.Search(query, options).Count;

        return (GC.GetAllocatedBytesForCurrentThread() - before) / 100;
    }

    private static int Parse(string[] args)
    {
        int runs = DefaultRuns;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--runs" && i + 1 < args.Length &&
                int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
                parsed > 0)
            {
                runs = parsed;
                i++;
                continue;
            }

            throw new ArgumentException($"Unrecognised throughput argument '{args[i]}'. Usage: throughput [--runs N].");
        }

        return runs;
    }

    private static string CpuModel()
    {
        try
        {
            foreach (string line in File.ReadLines("/proc/cpuinfo"))
            {
                if (line.StartsWith("model name", StringComparison.Ordinal))
                    return line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return "unknown CPU";
    }

    private static string Number(double value) =>
        value.ToString("N0", CultureInfo.InvariantCulture);

    private static double Median(double[] sorted) => sorted.Length % 2 == 1
        ? sorted[sorted.Length / 2]
        : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2.0;

    private readonly record struct Result(int Callers, string Name, int Run, double SearchesPerSecond);
}
