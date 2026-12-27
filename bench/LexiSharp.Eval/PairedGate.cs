using System.Text.Json;

namespace LexiSharp.Eval;

/// <summary>Decision of the paired non-regression gate for one configuration.</summary>
internal enum GateDecision
{
    Accept,
    Reject,
    Inconclusive,
}

/// <summary>
/// Gate on top of <see cref="RetrievalBootstrap"/> after Holm/BH correction: a mean gain is only
/// accepted when the corrected paired test is significant, the interval's lower bound is above
/// zero and the delta reaches a caller-set floor; a significant negative upper bound is rejected.
/// </summary>
internal static class PairedGate
{
    public static GateDecision Decide(
        BootstrapRow row,
        double alpha = 0.05,
        double minDelta = 0.0)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (alpha <= 0 || alpha >= 1)
            throw new ArgumentOutOfRangeException(nameof(alpha), alpha, "alpha must be in (0, 1).");

        if (row.AdjustedPValue <= alpha && row.DeltaUpper < 0)
            return GateDecision.Reject;

        if (row.AdjustedPValue > alpha || row.Delta <= 0 || row.DeltaLower <= 0)
            return GateDecision.Inconclusive;

        return row.Delta >= minDelta ? GateDecision.Accept : GateDecision.Inconclusive;
    }

    public static IReadOnlyDictionary<string, GateDecision> Evaluate(
        IReadOnlyList<BootstrapRow> rows,
        double alpha = 0.05,
        double minDelta = 0.0)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var decisions = new Dictionary<string, GateDecision>(StringComparer.Ordinal);

        foreach (BootstrapRow row in rows)
            decisions[row.Name] = Decide(row, alpha, minDelta);

        return decisions;
    }

    /// <summary>
    /// Combined quality + latency gate: a statistically accepted quality gain is rejected when the
    /// candidate's mean latency exceeds the baseline by more than <paramref name="maxLatencyRatio"/>.
    /// An inconclusive quality decision stays inconclusive regardless of latency.
    /// </summary>
    public static GateDecision DecideWithLatency(
        BootstrapRow row,
        double candidateMeanLatencyMilliseconds,
        double baselineMeanLatencyMilliseconds,
        double alpha = 0.05,
        double minDelta = 0.0,
        double maxLatencyRatio = 1.10) =>
        Decide(row, alpha, minDelta) == GateDecision.Accept
        && ExceedsLatencyBudget(candidateMeanLatencyMilliseconds, baselineMeanLatencyMilliseconds, maxLatencyRatio)
            ? GateDecision.Reject
            : Decide(row, alpha, minDelta);

    /// <summary>
    /// Ratio of candidate to baseline mean latency, or <c>NaN</c> when either side is missing or
    /// non-positive. Kept as a plain ratio (not a hypothesis test) because latency on a shared
    /// host is not a stable distribution.
    /// </summary>
    public static double LatencyRatio(double candidateMeanMilliseconds, double baselineMeanMilliseconds) =>
        candidateMeanMilliseconds > 0 && baselineMeanMilliseconds > 0
            ? candidateMeanMilliseconds / baselineMeanMilliseconds
            : double.NaN;

    /// <summary>Whether a candidate exceeds the allowed latency ratio (missing latency passes).</summary>
    public static bool ExceedsLatencyBudget(
        double candidateMeanMilliseconds,
        double baselineMeanMilliseconds,
        double maxLatencyRatio = 1.10)
    {
        if (maxLatencyRatio <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxLatencyRatio), maxLatencyRatio, "Ratio must be positive.");

        double ratio = LatencyRatio(candidateMeanMilliseconds, baselineMeanMilliseconds);
        return !double.IsNaN(ratio) && ratio > maxLatencyRatio;
    }

    public static string ToJson(
        IReadOnlyList<BootstrapRow> rows,
        double alpha = 0.05,
        double minDelta = 0.0,
        double baselineLatencyMilliseconds = 0,
        IReadOnlyDictionary<string, double>? candidateLatencies = null,
        double maxLatencyRatio = 1.10)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var payload = new
        {
            v = 1,
            alpha,
            minDelta,
            rows = rows.Select(row => new
            {
                name = row.Name,
                delta = row.Delta,
                deltaLower = row.DeltaLower,
                deltaUpper = row.DeltaUpper,
                adjustedP = row.AdjustedPValue,
                decision = (candidateLatencies is not null
                    && candidateLatencies.TryGetValue(row.Name, out double latency)
                    ? DecideWithLatency(row, latency, baselineLatencyMilliseconds, alpha, minDelta, maxLatencyRatio)
                    : Decide(row, alpha, minDelta)).ToString(),
            }).ToArray(),
        };

        return JsonSerializer.Serialize(payload);
    }
}
