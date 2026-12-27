using LexiSharp.Adaptive;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class DecayingRankingMetricsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan HalfLife = TimeSpan.FromDays(10);

    private static RecencyPolicy Policy(
        TimeSpan? halfLife = null,
        TimeSpan? maxAge = null) =>
        new(halfLife ?? HalfLife, maxAge ?? Timeout.InfiniteTimeSpan);

    [Fact]
    public void DecayingNdcg_WeightsNewerQueriesMoreThanOlderOnes()
    {
        var metric = new DecayingNdcgAtK(k: 10, Policy());

        Assert.True(metric.Observe(["a"], ["a"], T0));                 // 1.0
        Assert.Equal(1.0, metric.Value, 12);

        Assert.True(metric.Observe(["x"], ["a"], T0 + HalfLife));      // 0.0
        Assert.Equal(1.0 / 3.0, metric.Value, 12);                     // 0.5 / 1.5

        // With no new observation, all active weights scale equally: the weighted mean is unchanged.
        Assert.Equal(1.0 / 3.0, metric.ValueAt(T0 + (HalfLife * 2)), 12);

        // A fresh perfect query at the new checkpoint outweighs both older ones.
        Assert.True(metric.Observe(["a"], ["a"], T0 + (HalfLife * 2)));
        Assert.Equal(1.25 / 1.75, metric.Value, 12);
        Assert.Equal(3, metric.Count);
    }

    [Fact]
    public void DecayingNdcg_ExpiresObservationsBeyondMaxAgeAtTheInclusiveBoundary()
    {
        var policy = Policy(maxAge: TimeSpan.FromDays(15));
        var metric = new DecayingNdcgAtK(k: 10, policy);

        metric.Observe(["a"], ["a"], T0);
        metric.Observe(["x"], ["a"], T0 + TimeSpan.FromDays(10));

        // At exactly 15 days the first observation is still in the window.
        Assert.Equal(1.0 / 3.0, metric.ValueAt(T0 + TimeSpan.FromDays(15)), 12);
        Assert.Equal(2, metric.Count);

        // One tick later it is expired and dropped; only the score-0 query remains.
        Assert.Equal(0.0, metric.ValueAt(T0 + TimeSpan.FromDays(15) + TimeSpan.FromTicks(1)), 12);
        Assert.Equal(1, metric.Count);
    }

    [Fact]
    public void DecayingNdcg_MatchesNaiveWeightedMeanOverARandomStream()
    {
        var random = new Random(4242);

        for (int trial = 0; trial < 5; trial++)
        {
            var policy = new RecencyPolicy(TimeSpan.FromHours(5), TimeSpan.FromHours(12));
            var metric = new DecayingNdcgAtK(k: 3, policy);
            var observed = new List<(double Score, DateTimeOffset At)>();
            var now = T0;

            for (int i = 0; i < 120; i++)
            {
                now = now.AddMinutes(random.Next(0, 180));

                if (i % 17 == 0 || i % 17 == 5)
                {
                    double actual = metric.ValueAt(now);
                    Assert.Equal(NaiveMean(observed, policy, now), actual, 10);
                    continue;
                }

                bool relevant = i % 2 == 0;
                string[] retrieved = relevant ? ["a", "b"] : ["x", "y"];
                string[] relevantIds = ["a"];

                Assert.True(metric.Observe(retrieved, relevantIds, now));
                observed.Add((RetrievalMetrics.NdcgAtK(retrieved, relevantIds, 3), now));

                Assert.Equal(NaiveMean(observed, policy, now), metric.Value, 10);
            }
        }
    }

    [Fact]
    public void DecayingNdcg_NoDecayPolicy_IsACumulativeMean()
    {
        var metric = new DecayingNdcgAtK(k: 10, RecencyPolicy.None);

        metric.Observe(["a"], ["a"], T0);
        metric.Observe(["x"], ["a"], T0.AddYears(1));

        Assert.Equal(0.5, metric.Value, 12);
        Assert.Equal(0.5, metric.ValueAt(T0.AddYears(50)), 12);
        Assert.Equal(2, metric.Count);
    }

    [Fact]
    public void DecayingNdcg_HugeGapWithoutMaxAge_KeepsTheWeightedMean()
    {
        var policy = new RecencyPolicy(TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
        var metric = new DecayingNdcgAtK(k: 10, policy);

        metric.Observe(["a"], ["a"], T0);
        metric.Observe(["x"], ["a"], T0.AddHours(1));
        Assert.Equal(1.0 / 3.0, metric.Value, 12);

        // A hundred years later both weights underflow a double, but their ratio must not: the
        // weighted mean is still 1/3, not 0 from 0/0 underflow.
        Assert.Equal(1.0 / 3.0, metric.ValueAt(T0.AddYears(100)), 12);
        Assert.Equal(2, metric.Count);
    }

    [Fact]
    public void DecayingNdcg_EmptyRelevantAndGradedAndZeroScoreRules()
    {
        var metric = new DecayingNdcgAtK(k: 10, Policy());

        Assert.False(metric.Observe(["a"], [], T0));
        Assert.Equal(0, metric.Count);
        Assert.Equal(0.0, metric.Value, 12);

        Assert.True(metric.Observe(["x"], ["a"], T0.AddMinutes(1)));
        Assert.Equal(1, metric.Count);
        Assert.Equal(0.0, metric.Value, 12);

        var graded = new Dictionary<string, double> { ["a"] = 2.0, ["b"] = 1.0 };
        string[] retrieved = ["b", "a"];
        Assert.True(metric.Observe(retrieved, graded, T0.AddMinutes(2), NdcgGain.Linear));

        double weight = Policy().Weight(T0.AddMinutes(2), T0.AddMinutes(2));
        double expected = (0.0 * Policy().Weight(T0.AddMinutes(2), T0.AddMinutes(1))
            + RetrievalMetrics.NdcgAtK(retrieved, graded, 10, NdcgGain.Linear) * weight)
            / (Policy().Weight(T0.AddMinutes(2), T0.AddMinutes(1)) + weight);
        Assert.Equal(expected, metric.Value, 12);

        Assert.False(metric.Observe(["a"], new Dictionary<string, double>(), T0.AddMinutes(3)));
        Assert.False(metric.Observe(["a"], new Dictionary<string, double> { ["a"] = 0 }, T0.AddMinutes(4)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            metric.Observe(["a"], new Dictionary<string, double> { ["a"] = -1 }, T0.AddMinutes(5)));
    }

    [Fact]
    public void DecayingNdcg_ResetAndMonotoneInstantsAndInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DecayingNdcgAtK(0, Policy()));
        Assert.Throws<ArgumentNullException>(() =>
            new DecayingNdcgAtK(10, null!));

        var policy = Policy();
        var metric = new DecayingNdcgAtK(k: 10, policy);
        Assert.Same(policy, metric.DecayPolicy);

        Assert.Throws<ArgumentNullException>(() => metric.Observe(null!, ["a"], T0));
        Assert.Throws<ArgumentNullException>(() => metric.Observe(["a"], null!, T0));
        Assert.Throws<ArgumentNullException>(() =>
            metric.Observe(["a"], (IReadOnlyDictionary<string, double>)null!, T0));

        metric.Observe(["a"], ["a"], T0);
        Assert.Throws<ArgumentOutOfRangeException>(() => metric.Observe(["a"], ["a"], T0.AddTicks(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => metric.ValueAt(T0.AddTicks(-1)));

        metric.Reset();
        Assert.Equal(0, metric.Count);
        Assert.Equal(0.0, metric.Value, 12);

        // Reset also clears the clock: an earlier instant starts a fresh stream.
        Assert.True(metric.Observe(["x"], ["a"], T0.AddHours(-1)));
        Assert.Equal(0.0, metric.Value, 12);
    }

    [Fact]
    public void DecayingMrr_WeightsNewerQueriesAndExpiresOldOnes()
    {
        var policy = Policy(maxAge: TimeSpan.FromDays(15));
        var metric = new DecayingMrrAtK(k: 3, policy);

        Assert.False(metric.Observe(["a"], [], T0));
        Assert.Equal(0, metric.Count);

        Assert.True(metric.Observe(["x", "a"], ["a"], T0));           // 1/2
        Assert.Equal(0.5, metric.Value, 12);

        Assert.True(metric.Observe(["a"], ["a"], T0 + HalfLife));     // 1
        Assert.Equal((0.5 * 0.5 + 1.0) / 1.5, metric.Value, 12);

        // Just beyond 15 days the first observation is expired, the second (age 5 days) remains.
        Assert.Equal(1.0, metric.ValueAt(T0 + TimeSpan.FromDays(15) + TimeSpan.FromTicks(1)), 12);
        Assert.Equal(1, metric.Count);

        // Just beyond 25 days the second observation is expired too: the window is empty.
        Assert.Equal(0.0, metric.ValueAt(T0 + TimeSpan.FromDays(25) + TimeSpan.FromTicks(1)), 12);
        Assert.Equal(0, metric.Count);

        Assert.True(metric.Observe(["x"], ["a"], T0 + TimeSpan.FromDays(25) + TimeSpan.FromTicks(2)));
        Assert.Equal(0.0, metric.Value, 12);
        Assert.Equal(1, metric.Count);

        metric.Reset();
        Assert.Equal(0, metric.Count);
        Assert.Equal(0.0, metric.Value, 12);
    }

    [Fact]
    public void DecayingMrr_InvalidArgumentsAndProperties()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DecayingMrrAtK(0, Policy()));
        Assert.Throws<ArgumentNullException>(() =>
            new DecayingMrrAtK(3, null!));

        var policy = Policy();
        var metric = new DecayingMrrAtK(k: 3, policy);
        Assert.Equal(3, metric.K);
        Assert.Same(policy, metric.DecayPolicy);

        Assert.Throws<ArgumentNullException>(() => metric.Observe(null!, ["a"], T0));
        Assert.Throws<ArgumentNullException>(() => metric.Observe(["a"], null!, T0));

        metric.Observe(["a"], ["a"], T0);
        Assert.Throws<ArgumentOutOfRangeException>(() => metric.Observe(["a"], ["a"], T0.AddTicks(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => metric.ValueAt(T0.AddTicks(-1)));
    }

    [Fact]
    public async Task DecayingNdcg_ConcurrentObservationsAndReads_AreThreadSafe()
    {
        var metric = new DecayingNdcgAtK(k: 10, Policy());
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

        Assert.Equal(writers * iterations, metric.Count);
        Assert.Equal(1.0, metric.Value, 12);
    }

    private static double NaiveMean(
        List<(double Score, DateTimeOffset At)> observations,
        RecencyPolicy policy,
        DateTimeOffset now)
    {
        double sumScore = 0;
        double sumWeight = 0;

        foreach (var (score, at) in observations)
        {
            if (policy.IsExpired(now, at))
                continue;

            double weight = policy.Weight(now, at);
            sumScore += score * weight;
            sumWeight += weight;
        }

        return sumWeight <= 0 ? 0 : sumScore / sumWeight;
    }
}
