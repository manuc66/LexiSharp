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

    public static string ToJson(
        IReadOnlyList<BootstrapRow> rows,
        double alpha = 0.05,
        double minDelta = 0.0)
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
                decision = Decide(row, alpha, minDelta).ToString(),
            }).ToArray(),
        };

        return JsonSerializer.Serialize(payload);
    }
}
