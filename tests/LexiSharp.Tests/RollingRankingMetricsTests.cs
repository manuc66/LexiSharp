using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class RollingRankingMetricsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private static double[] ExpectedNdcgTail(
        List<(List<string> Retrieved, List<string> Relevant)> queries,
        int k,
        int window)
    {
        int start = Math.Max(0, queries.Count - window);
        var values = new List<double>();

        for (int i = start; i < queries.Count; i++)
            values.Add(RetrievalMetrics.NdcgAtK(queries[i].Retrieved, queries[i].Relevant, k));

        return values.ToArray();
    }

    [Fact]
    public void RollingNdcg_CountWindow_MatchesNaiveTail()
    {
        var metric = new RollingNdcgAtK(k: 3, windowSize: 3);
        var queries = new List<(List<string> Retrieved, List<string> Relevant)>
        {
            (["a", "b", "c"], ["a"]),
            (["b", "a"], ["a"]),
            (["x", "y"], ["a"]),
            (["a"], ["a", "b"]),
            (["b", "a"], ["a", "b"]),
        };

        for (int i = 0; i < queries.Count; i++)
        {
            var (retrieved, relevant) = queries[i];
            Assert.True(metric.Observe(retrieved, relevant, T0.AddMinutes(i)));

            double[] expected = ExpectedNdcgTail(queries.GetRange(0, i + 1), 3, 3);
            Assert.Equal(Math.Min(i + 1, 3), metric.Count);
            Assert.Equal(expected.Average(), metric.Value, 12);
        }

        Assert.Equal(3, metric.K);
        Assert.Equal(3, metric.WindowSize);
        Assert.Null(metric.WindowDuration);
    }

    [Fact]
    public void RollingNdcg_TimeWindow_EvictsAtTheInclusiveBoundary()
    {
        var window = TimeSpan.FromHours(24);
        var metric = new RollingNdcgAtK(k: 10, window);

        Assert.True(metric.Observe(["a"], ["a"], T0));
        Assert.True(metric.Observe(["x"], ["a"], T0.AddHours(12)));

        // The first observation is exactly 24h old: still inside the window.
        Assert.Equal(0.5, metric.ValueAt(T0.AddHours(24)), 12);
        Assert.Equal(2, metric.Count);

        // One tick later it has aged out.
        Assert.Equal(0.0, metric.ValueAt(T0.AddHours(24) + TimeSpan.FromTicks(1)), 12);
        Assert.Equal(1, metric.Count);
        Assert.Equal(10, metric.K);
        Assert.Null(metric.WindowSize);
        Assert.Equal(window, metric.WindowDuration);
    }

    [Fact]
    public void RollingNdcg_Observe_EvictsByItsOwnInstant()
    {
        var metric = new RollingNdcgAtK(k: 10, TimeSpan.FromHours(1));

        metric.Observe(["a"], ["a"], T0);
        metric.Observe(["x"], ["a"], T0.AddHours(2));

        Assert.Equal(1, metric.Count);
        Assert.Equal(0.0, metric.Value, 12);
    }

    [Fact]
    public void RollingNdcg_EmptyRelevant_IsIgnored_ButZeroScoreQueryIsRecorded()
    {
        var metric = new RollingNdcgAtK(k: 10, windowSize: 5);

        Assert.False(metric.Observe(["a"], [], T0));
        Assert.Equal(0, metric.Count);
        Assert.Equal(0.0, metric.Value, 12);

        // A valid query whose ranking contains no relevant document is recorded with score 0.
        Assert.True(metric.Observe(["a"], ["z"], T0.AddMinutes(1)));
        Assert.Equal(1, metric.Count);
        Assert.Equal(0.0, metric.Value, 12);

        Assert.True(metric.Observe(["a"], ["a"], T0.AddMinutes(2)));
        Assert.False(metric.Observe(["a"], [], T0.AddMinutes(3)));

        Assert.Equal(2, metric.Count);
        Assert.Equal(0.5, metric.Value, 12);
    }

    [Fact]
    public void RollingNdcg_Graded_VariantsMatchTheStaticMetrics()
    {
        var graded = new Dictionary<string, double> { ["a"] = 2.0, ["b"] = 1.0 };
        string[] retrieved = ["b", "a"];

        var exponential = new RollingNdcgAtK(k: 10, windowSize: 5);
        var linear = new RollingNdcgAtK(k: 10, windowSize: 5);

        Assert.True(exponential.Observe(retrieved, graded, T0));
        Assert.True(linear.Observe(retrieved, graded, T0, NdcgGain.Linear));

        Assert.Equal(
            RetrievalMetrics.NdcgAtK(retrieved, graded, 10, NdcgGain.Exponential),
            exponential.Value,
            12);
        Assert.Equal(
            RetrievalMetrics.NdcgAtK(retrieved, graded, 10, NdcgGain.Linear),
            linear.Value,
            12);
    }

    [Fact]
    public void RollingNdcg_Graded_EmptyOrZeroRelevanceIsIgnored_AndInvalidRelevanceThrows()
    {
        var metric = new RollingNdcgAtK(k: 10, windowSize: 5);

        Assert.False(metric.Observe(["a"], new Dictionary<string, double>(), T0));
        Assert.False(metric.Observe(["a"], new Dictionary<string, double> { ["a"] = 0 }, T0.AddMinutes(1)));
        Assert.Equal(0, metric.Count);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            metric.Observe(["a"], new Dictionary<string, double> { ["a"] = -1 }, T0.AddMinutes(2)));
        Assert.Equal(0, metric.Count);
    }

    [Fact]
    public void RollingNdcg_Reset_ClearsBothWindowAndClock()
    {
        var metric = new RollingNdcgAtK(k: 10, TimeSpan.FromHours(1));

        metric.Observe(["a"], ["a"], T0);
        Assert.Equal(1.0, metric.Value, 12);

        metric.Reset();

        Assert.Equal(0, metric.Count);
        Assert.Equal(0.0, metric.Value, 12);

        // The clock was reset too: an earlier instant is accepted again on a fresh stream.
        Assert.True(metric.Observe(["a"], ["a"], T0.AddHours(-1)));
        Assert.Equal(1.0, metric.Value, 12);
    }

    [Fact]
    public void RollingNdcg_InvalidArguments_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RollingNdcgAtK(0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RollingNdcgAtK(-1, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RollingNdcgAtK(10, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RollingNdcgAtK(10, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RollingNdcgAtK(10, TimeSpan.FromSeconds(-1)));

        var metric = new RollingNdcgAtK(10, 10);

        Assert.Throws<ArgumentNullException>(() => metric.Observe(null!, ["a"], T0));
        Assert.Throws<ArgumentNullException>(() => metric.Observe(["a"], null!, T0));
        Assert.Throws<ArgumentNullException>(() => metric.Observe(["a"], (IReadOnlyDictionary<string, double>)null!, T0));

        metric.Observe(["a"], ["a"], T0);
        Assert.Throws<ArgumentOutOfRangeException>(() => metric.Observe(["a"], ["a"], T0.AddTicks(-1)));

        // ValueAt only reads the clock of a time-bounded window; a count window ignores it.
        Assert.Equal(1.0, metric.ValueAt(T0.AddTicks(-1)), 12);

        var timed = new RollingNdcgAtK(10, TimeSpan.FromHours(1));
        timed.Observe(["a"], ["a"], T0);
        Assert.Throws<ArgumentOutOfRangeException>(() => timed.ValueAt(T0.AddTicks(-1)));
    }

    [Fact]
    public void RollingNdcg_CountWindow_MatchesNaiveOverRandomStream()
    {
        var random = new Random(12345);

        foreach (int window in new[] { 1, 5, 17 })
        {
            var metric = new RollingNdcgAtK(k: 5, windowSize: window);
            var history = new List<(string[] Retrieved, string[] Relevant)>();

            for (int i = 0; i < 200; i++)
            {
                string[] universe = Enumerable.Range(0, 12).Select(n => $"d{n}").ToArray();
                string[] retrieved = universe.OrderBy(_ => random.Next()).Take(random.Next(0, 8)).ToArray();
                string[] relevant = universe.OrderBy(_ => random.Next()).Take(random.Next(1, 5)).ToArray();

                history.Add((retrieved, relevant));
                Assert.True(metric.Observe(retrieved, relevant, T0.AddSeconds(i)));

                var tail = history.Skip(Math.Max(0, history.Count - window))
                    .Select(q => RetrievalMetrics.NdcgAtK(q.Retrieved, q.Relevant, 5))
                    .ToArray();

                Assert.Equal(Math.Min(history.Count, window), metric.Count);
                Assert.Equal(tail.Average(), metric.Value, 12);
            }
        }
    }

    [Fact]
    public void RollingMrr_MatchesStaticMetricAndEvictsByWindow()
    {
        var metric = new RollingMrrAtK(k: 3, windowSize: 2);
        var queries = new List<(List<string> Retrieved, List<string> Relevant)>
        {
            (["x", "a"], ["a"]), // 1/2
            (["a"], ["a"]),      // 1
            (["x"], ["a"]),      // 0
        };

        for (int i = 0; i < queries.Count; i++)
        {
            var (retrieved, relevant) = queries[i];
            Assert.True(metric.Observe(retrieved, relevant, T0.AddMinutes(i)));

            var tail = queries.Take(i + 1).Skip(Math.Max(0, i + 1 - 2))
                .Select(q => RetrievalMetrics.ReciprocalRankAtK(q.Retrieved, q.Relevant, 3))
                .ToArray();

            Assert.True(
                Math.Abs(tail.Average() - metric.Value) < 1e-12,
                $"i={i} tail=[{string.Join(",", tail)}] expected={tail.Average()} actual={metric.Value} count={metric.Count}");
        }

        Assert.Equal(3, metric.K);
        Assert.Equal(2, metric.WindowSize);
        Assert.Null(metric.WindowDuration);
        Assert.Equal(2, metric.Count);
    }

    [Fact]
    public void RollingMrr_TimeWindow_AndEmptyRelevantAndReset()
    {
        var metric = new RollingMrrAtK(k: 3, TimeSpan.FromHours(1));

        Assert.False(metric.Observe(["a"], [], T0));
        Assert.Equal(0, metric.Count);

        Assert.True(metric.Observe(["a"], ["a"], T0));
        Assert.Equal(1.0, metric.Value, 12);
        Assert.Equal(1.0, metric.ValueAt(T0.AddHours(1)), 12);
        Assert.Equal(0.0, metric.ValueAt(T0.AddHours(1) + TimeSpan.FromTicks(1)), 12);
        Assert.Equal(0, metric.Count);

        metric.Observe(["x"], ["a"], T0.AddHours(2));
        Assert.Equal(0.0, metric.Value, 12);
        metric.Reset();
        Assert.Equal(0, metric.Count);
        Assert.Equal(0.0, metric.Value, 12);
    }

    [Fact]
    public void RollingMrr_InvalidArguments_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RollingMrrAtK(0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RollingMrrAtK(10, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RollingMrrAtK(10, TimeSpan.Zero));

        var metric = new RollingMrrAtK(10, 10);
        Assert.Throws<ArgumentNullException>(() => metric.Observe(null!, ["a"], T0));
        Assert.Throws<ArgumentNullException>(() => metric.Observe(["a"], null!, T0));

        metric.Observe(["a"], ["a"], T0);
        Assert.Throws<ArgumentOutOfRangeException>(() => metric.Observe(["a"], ["a"], T0.AddTicks(-1)));
        Assert.Equal(1.0, metric.ValueAt(T0.AddTicks(-1)), 12);

        var timed = new RollingMrrAtK(10, TimeSpan.FromHours(1));
        timed.Observe(["a"], ["a"], T0);
        Assert.Throws<ArgumentOutOfRangeException>(() => timed.ValueAt(T0.AddTicks(-1)));
    }

    [Fact]
    public async Task RollingNdcg_ConcurrentObservationsAndReads_AreThreadSafe()
    {
        var metric = new RollingNdcgAtK(k: 10, windowSize: 50);
        const int writers = 4;
        const int iterations = 200;

        var tasks = Enumerable.Range(0, writers)
            .Select(w => Task.Run(() =>
            {
                for (int i = 0; i < iterations; i++)
                {
                    metric.Observe(["a"], ["a"], T0);
                    _ = metric.Count;
                    _ = metric.Value;
                    _ = metric.ValueAt(T0);
                }
            }))
            .ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(50, metric.Count);
        Assert.Equal(1.0, metric.Value, 12);
    }
}
