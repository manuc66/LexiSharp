using LexiSharp.Adaptive;
using Xunit;

namespace LexiSharp.Tests;

public class AdwinDriftMonitorTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

    private static AdwinDriftMonitor Monitor(AdwinOptions? options = null) =>
        new(options ?? new AdwinOptions { MinObservations = 20 });

    [Fact]
    public void StationaryCorrectStream_DoesNotDrift()
    {
        AdwinDriftMonitor monitor = Monitor();

        for (int i = 0; i < 500; i++)
        {
            monitor.Observe(correct: true, Now.AddMinutes(i));
        }

        Assert.False(monitor.Drifted);
        Assert.Equal(500, monitor.WindowLength);
        Assert.Equal(1.0, monitor.Estimate, precision: 12);
    }

    [Fact]
    public void StationaryAlternatingStream_DoesNotDrift()
    {
        AdwinDriftMonitor monitor = Monitor();

        for (int i = 0; i < 500; i++)
        {
            monitor.Observe(correct: i % 2 == 0, Now.AddMinutes(i));
        }

        Assert.False(monitor.Drifted);
    }

    [Fact]
    public void StepToIncorrect_IsDetected()
    {
        AdwinDriftMonitor monitor = Monitor();

        for (int i = 0; i < 100; i++)
        {
            monitor.Observe(correct: true, Now.AddMinutes(i));
        }

        for (int i = 100; i < 200 && !monitor.Drifted; i++)
        {
            monitor.Observe(correct: false, Now.AddMinutes(i));
        }

        Assert.True(monitor.Drifted);
    }

    [Fact]
    public void Reset_ClearsTheDetectionAndWindow()
    {
        AdwinDriftMonitor monitor = Monitor();

        for (int i = 0; i < 100; i++)
        {
            monitor.Observe(correct: true, Now.AddMinutes(i));
        }

        for (int i = 100; i < 200; i++)
        {
            monitor.Observe(correct: false, Now.AddMinutes(i));
        }

        Assert.True(monitor.Drifted);

        monitor.Reset();

        Assert.False(monitor.Drifted);
        Assert.Equal(0, monitor.Observations);
        Assert.Equal(0, monitor.WindowLength);
        Assert.Equal(0, monitor.Estimate);
        Assert.Equal(0, monitor.BucketCount);
    }

    [Fact]
    public void SuggestedHalfLife_HalvesOnDriftAndIsIdempotent()
    {
        AdwinDriftMonitor monitor = Monitor();

        for (int i = 0; i < 100; i++)
        {
            monitor.Observe(correct: true, Now.AddMinutes(i));
        }

        for (int i = 100; i < 200; i++)
        {
            monitor.Observe(correct: false, Now.AddMinutes(i));
        }

        Assert.True(monitor.Drifted);
        var current = TimeSpan.FromDays(20);

        Assert.Equal(TimeSpan.FromDays(10), monitor.SuggestedHalfLife(current));
        Assert.Equal(TimeSpan.FromDays(10), monitor.SuggestedHalfLife(current));
    }

    [Fact]
    public void SuggestedHalfLife_GrowsAfterStability()
    {
        AdwinDriftMonitor monitor = Monitor(new AdwinOptions
        {
            MinObservations = 20,
            StableObservations = 50,
        });

        for (int i = 0; i < 50; i++)
        {
            monitor.Observe(correct: true, Now.AddMinutes(i));
        }

        Assert.Equal(
            TimeSpan.FromDays(10) * 1.05,
            monitor.SuggestedHalfLife(TimeSpan.FromDays(10)));
    }

    [Fact]
    public void SuggestedHalfLife_IsClamped()
    {
        AdwinDriftMonitor monitor = Monitor(new AdwinOptions
        {
            MinObservations = 1,
            MinHalfLife = TimeSpan.FromDays(5),
            MaxHalfLife = TimeSpan.FromDays(10),
        });

        for (int i = 0; i < 100; i++)
        {
            monitor.Observe(correct: true, Now.AddMinutes(i));
        }

        for (int i = 100; i < 200; i++)
        {
            monitor.Observe(correct: false, Now.AddMinutes(i));
        }

        Assert.True(monitor.Drifted);
        Assert.Equal(TimeSpan.FromDays(5), monitor.SuggestedHalfLife(TimeSpan.FromDays(6)));
    }

    [Fact]
    public void SuggestedHalfLife_RejectsNonPositiveCurrent()
    {
        AdwinDriftMonitor monitor = Monitor();

        Assert.Throws<ArgumentOutOfRangeException>(() => monitor.SuggestedHalfLife(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => monitor.SuggestedHalfLife(TimeSpan.FromDays(-1)));
    }

    [Fact]
    public void OutOfOrderObservation_IsRejected()
    {
        AdwinDriftMonitor monitor = Monitor();
        monitor.Observe(correct: true, Now);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => monitor.Observe(correct: true, Now.AddSeconds(-1)));
    }

    [Fact]
    public void Buckets_StayBoundedOverALongStream()
    {
        AdwinDriftMonitor monitor = Monitor(new AdwinOptions
        {
            MinObservations = int.MaxValue,
            MaxBucketsPerLevel = 5,
        });

        for (int i = 0; i < 10_000; i++)
        {
            monitor.Observe(correct: true, Now.AddMinutes(i));
        }

        Assert.Equal(10_000, monitor.WindowLength);
        Assert.True(monitor.BucketCount < 200, $"Bucket count grew to {monitor.BucketCount}.");
    }

    [Fact]
    public void InvalidOptions_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdwinDriftMonitor(new AdwinOptions { Delta = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdwinDriftMonitor(new AdwinOptions { Delta = 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdwinDriftMonitor(new AdwinOptions { Delta = double.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdwinDriftMonitor(new AdwinOptions { MaxBucketsPerLevel = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdwinDriftMonitor(new AdwinOptions { MinWindowLength = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdwinDriftMonitor(new AdwinOptions { MinObservations = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdwinDriftMonitor(new AdwinOptions { StableObservations = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdwinDriftMonitor(new AdwinOptions { MinHalfLife = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdwinDriftMonitor(new AdwinOptions
        {
            MinHalfLife = TimeSpan.FromDays(10),
            MaxHalfLife = TimeSpan.FromDays(5),
        }));
    }

    [Fact]
    public void BothMonitors_ImplementTheCommonDetectorContract()
    {
        Assert.IsAssignableFrom<IDriftDetector>(new DriftMonitor());
        Assert.IsAssignableFrom<IDriftDetector>(new AdwinDriftMonitor());
    }
}
