using LexiSharp.Eval;
using Xunit;

namespace LexiSharp.Tests;

public class PairedGateTests
{
    private static BootstrapRow Row(double delta, double lower, double upper, double p) =>
        new("cfg", 100, 0.5, 0.4, 0.6, delta, lower, upper, 0.001, p);

    [Fact]
    public void SignificantGainWithPositiveIntervalAndDeltaFloorIsAccepted()
    {
        Assert.Equal(GateDecision.Accept, PairedGate.Decide(Row(0.05, 0.01, 0.09, 0.01), minDelta: 0.02));
    }

    [Fact]
    public void MeanGainWithoutSignificanceOrAboveAlphaIsInconclusive()
    {
        Assert.Equal(GateDecision.Inconclusive, PairedGate.Decide(Row(0.05, 0.01, 0.09, 0.2)));
        Assert.Equal(GateDecision.Inconclusive, PairedGate.Decide(Row(0.05, 0.01, 0.09, 0.01), minDelta: 0.1));
    }

    [Fact]
    public void PositiveMeanWithNegativeLowerBoundIsInconclusiveNotAccepted()
    {
        Assert.Equal(GateDecision.Inconclusive, PairedGate.Decide(Row(0.05, -0.02, 0.12, 0.01)));
    }

    [Fact]
    public void SignificantNegativeIntervalIsRejected()
    {
        Assert.Equal(GateDecision.Reject, PairedGate.Decide(Row(-0.05, -0.09, -0.01, 0.01)));
        Assert.Equal(GateDecision.Inconclusive, PairedGate.Decide(Row(-0.05, -0.09, -0.01, 0.2)));
    }

    [Fact]
    public void JsonReportIsVersionedAndCarriesDecisions()
    {
        string json = PairedGate.ToJson([Row(0.05, 0.01, 0.09, 0.01)]);

        Assert.Contains("\"v\":1", json);
        Assert.Contains("\"decision\":\"Accept\"", json);
        Assert.Contains("\"adjustedP\":0.01", json);
    }

    [Fact]
    public void LatencyAwareJsonRejectsSlowQualityGain()
    {
        var row = Row(0.05, 0.01, 0.09, 0.01);
        var latencies = new Dictionary<string, double> { ["cfg"] = 12 };
        string json = PairedGate.ToJson([row], baselineLatencyMilliseconds: 10, candidateLatencies: latencies);

        Assert.Contains("\"decision\":\"Reject\"", json);
        Assert.Contains("\"v\":1", json);
    }

    [Fact]
    public void LatencyRatioAndBudgetArePlainRatios()
    {
        Assert.Equal(1.2, PairedGate.LatencyRatio(12, 10), 9);
        Assert.True(double.IsNaN(PairedGate.LatencyRatio(0, 10)));
        Assert.True(PairedGate.ExceedsLatencyBudget(12, 10, 1.10));
        Assert.False(PairedGate.ExceedsLatencyBudget(10.5, 10, 1.10));
        Assert.False(PairedGate.ExceedsLatencyBudget(0, 10, 1.10));
        Assert.Throws<ArgumentOutOfRangeException>(() => PairedGate.ExceedsLatencyBudget(12, 10, 0));
    }

    [Fact]
    public void QualityGainIsRejectedWhenLatencyBudgetIsExceeded()
    {
        var row = Row(0.05, 0.01, 0.09, 0.01);

        Assert.Equal(GateDecision.Accept, PairedGate.DecideWithLatency(row, 10.5, 10));
        Assert.Equal(GateDecision.Reject, PairedGate.DecideWithLatency(row, 12, 10));
        Assert.Equal(
            GateDecision.Inconclusive,
            PairedGate.DecideWithLatency(Row(0.05, 0.01, 0.09, 0.2), 12, 10));
    }

    [Fact]
    public void InvalidAlphaIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PairedGate.Decide(Row(0.05, 0.01, 0.09, 0.01), alpha: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PairedGate.Decide(Row(0.05, 0.01, 0.09, 0.01), alpha: 1));
    }
}
