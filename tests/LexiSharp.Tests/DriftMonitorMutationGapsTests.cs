using LexiSharp.Adaptive;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// The behaviours the first mutation run on <see cref="DriftMonitor"/> found untested: the option
/// contract, the inclusive boundaries of the Page–Hinkley statistic, the observations ignored after
/// a drift, and the non-positive half-life guard.
/// </summary>
/// <remarks>
/// The statistic is <c>m_t = Σ (ExpectedAccuracy - x_t - Delta)</c> compared with its running
/// minimum. Every test below is written so that a flipped sign, a flipped comparison or a missing
/// validation changes the answer - which is what the existing tests did not do, because they only
/// asserted that a long stream of errors eventually drifts.
/// </remarks>
public class DriftMonitorMutationGapsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Options_RejectOutOfContractValues()
    {
        // The guard is a single call in the constructor; removing it makes every case below pass
        // silently, which is why the whole contract is asserted rather than one representative.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DriftMonitor(new DriftOptions { ExpectedAccuracy = double.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DriftMonitor(new DriftOptions { ExpectedAccuracy = -0.1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DriftMonitor(new DriftOptions { ExpectedAccuracy = 1.1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DriftMonitor(new DriftOptions { Delta = double.PositiveInfinity }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DriftMonitor(new DriftOptions { Delta = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DriftMonitor(new DriftOptions { Threshold = double.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DriftMonitor(new DriftOptions { Threshold = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DriftMonitor(new DriftOptions { MinObservations = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DriftMonitor(new DriftOptions { StableObservations = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DriftMonitor(new DriftOptions { MinHalfLife = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DriftMonitor(new DriftOptions
            {
                MinHalfLife = TimeSpan.FromDays(2),
                MaxHalfLife = TimeSpan.FromDays(1),
            }));
    }

    [Fact]
    public void Options_AcceptTheirInclusiveBoundaries()
    {
        // 0 and 1 are valid accuracies, 0 is a valid delta, 1 is a valid count and equal half-life
        // bounds are ordered: each one sits on a comparison the mutation run could flip.
        _ = new DriftMonitor(new DriftOptions
        {
            ExpectedAccuracy = 0,
            Delta = 0,
            Threshold = double.Epsilon,
            MinObservations = 1,
            StableObservations = 1,
            MinHalfLife = TimeSpan.FromDays(1),
            MaxHalfLife = TimeSpan.FromDays(1),
        });
    }

    [Fact]
    public void Observe_AcceptsEqualTimestamps()
    {
        var monitor = new DriftMonitor();

        monitor.Observe(correct: true, Now);
        monitor.Observe(correct: true, Now);

        Assert.Equal(2, monitor.Observations);
    }

    [Fact]
    public void AfterDrift_FurtherObservationsAreIgnored()
    {
        var monitor = new DriftMonitor(new DriftOptions { MinObservations = 1, Threshold = 0.1 });

        monitor.Observe(correct: false, Now);
        Assert.True(monitor.Drifted);

        int frozen = monitor.Observations;
        monitor.Observe(correct: true, Now.AddMinutes(1));

        Assert.Equal(frozen, monitor.Observations);
    }

    [Fact]
    public void Drift_IsMeasuredAgainstTheRunningMinimum()
    {
        // One correct outcome makes the statistic negative (-Delta) and the minimum follows it.
        // A drift on the next error is only visible if the minimum is subtracted; adding it would
        // put the statistic at 0.25, below the 0.5 threshold.
        var monitor = new DriftMonitor(new DriftOptions
        {
            ExpectedAccuracy = 1,
            Delta = 0.25,
            Threshold = 0.5,
            MinObservations = 1,
        });

        monitor.Observe(correct: true, Now);
        Assert.False(monitor.Drifted);

        monitor.Observe(correct: false, Now.AddMinutes(1));
        Assert.True(monitor.Drifted);
    }

    [Fact]
    public void Drift_FiresOnlyAboveTheThreshold()
    {
        // 1 - 0 - 0.5 = 0.5 exactly: the contract is "greater than", so the first error must not
        // fire and the second must.
        var monitor = new DriftMonitor(new DriftOptions
        {
            ExpectedAccuracy = 1,
            Delta = 0.5,
            Threshold = 0.5,
            MinObservations = 1,
        });

        monitor.Observe(correct: false, Now);
        Assert.False(monitor.Drifted);

        monitor.Observe(correct: false, Now.AddMinutes(1));
        Assert.True(monitor.Drifted);
    }

    [Fact]
    public void Drift_AccumulatesExpectedAccuracyMinusDeltaPerError()
    {
        // Each error adds 1 - 0 - 0.25 = 0.75. With a threshold of 1, the first error is not enough
        // and the second is; adding Delta instead of subtracting would fire on the first.
        var monitor = new DriftMonitor(new DriftOptions
        {
            ExpectedAccuracy = 1,
            Delta = 0.25,
            Threshold = 1,
            MinObservations = 1,
        });

        monitor.Observe(correct: false, Now);
        Assert.False(monitor.Drifted);

        monitor.Observe(correct: false, Now.AddMinutes(1));
        Assert.True(monitor.Drifted);
    }

    [Fact]
    public void SuggestedHalfLife_RejectsNonPositiveCurrent()
    {
        var monitor = new DriftMonitor();

        Assert.Throws<ArgumentOutOfRangeException>(() => monitor.SuggestedHalfLife(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => monitor.SuggestedHalfLife(TimeSpan.FromDays(-1)));
    }
}
