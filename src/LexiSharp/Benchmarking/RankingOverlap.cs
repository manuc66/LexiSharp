namespace LexiSharp.Benchmarking;

/// <summary>
/// Page-level overlap between two ranked lists of document ids: set overlap at a cut-off
/// (<see cref="JaccardAtK"/>) and order-weighted prefix overlap (<see cref="RankBiasedOverlap"/>).
/// </summary>
/// <remarks>
/// <para>
/// These measure how much a ranking <b>moved</b>, not how relevant it is. A relevance metric can
/// stay flat while the page changes completely — the top-10 documents of two pipelines can agree
/// in nDCG@10 and disagree in every id — so a configuration diff or a regression review needs both
/// a relevance number and a page-agreement number. Neither method reads judgments.
/// </para>
/// <para>
/// Both methods compare document ids ordinally and are deterministic. Rankings are read in rank
/// order, at most <c>k</c> (or <c>depth</c>) entries; duplicate ids in a ranking are not expected
/// from a search engine, and if a caller supplies them they count as positions but a set records
/// each id once. A pair of empty rankings is treated as identical (1.0): two configurations that
/// returned no documents made the same page decision, and scoring one empty page as no agreement
/// would make an all-zero query look like a change. If only one side is empty the overlap is 0.
/// </para>
/// </remarks>
public static class RankingOverlap
{
    /// <summary>
    /// Jaccard similarity of the two rankings' top-<paramref name="k"/> document-id sets:
    /// <c>|A ∩ B| / |A ∪ B|</c>, in <c>[0, 1]</c>. Order inside the first <c>k</c> positions is
    /// ignored; both empty rankings return <c>1</c> and exactly one empty returns <c>0</c>.
    /// </summary>
    /// <param name="left">The first ranking's document ids, in rank order.</param>
    /// <param name="right">The second ranking's document ids, in rank order.</param>
    /// <param name="k">Cut-off depth: only the first <c>k</c> entries of each ranking are read. Must be positive.</param>
    /// <returns>The Jaccard similarity of the two top-<c>k</c> sets.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="left"/> or <paramref name="right"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="k"/> is not positive.</exception>
    public static double JaccardAtK(IReadOnlyList<string> left, IReadOnlyList<string> right, int k)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (k <= 0)
            throw new ArgumentOutOfRangeException(nameof(k), k, "k must be positive.");

        HashSet<string> leftSet = TopK(left, k);
        HashSet<string> rightSet = TopK(right, k);

        if (leftSet.Count == 0 && rightSet.Count == 0)
            return 1.0;

        int shared = 0;

        foreach (string id in leftSet)
        {
            if (rightSet.Contains(id))
                shared++;
        }

        int union = leftSet.Count + rightSet.Count - shared;
        return union == 0 ? 1.0 : shared / (double)union;
    }

    /// <summary>
    /// <c>1 − <see cref="JaccardAtK"/></c>: the share of the two top-<paramref name="k"/> sets
    /// that is not shared, in <c>[0, 1]</c>. Both empty rankings return <c>0</c> (distance).
    /// </summary>
    /// <param name="left">The first ranking's document ids, in rank order.</param>
    /// <param name="right">The second ranking's document ids, in rank order.</param>
    /// <param name="k">Cut-off depth: only the first <c>k</c> entries of each ranking are read. Must be positive.</param>
    /// <returns>One minus the Jaccard similarity at <paramref name="k"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="left"/> or <paramref name="right"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="k"/> is not positive.</exception>
    public static double JaccardDistanceAtK(IReadOnlyList<string> left, IReadOnlyList<string> right, int k) =>
        1.0 - JaccardAtK(left, right, k);

    /// <summary>
    /// Rank-Biased Overlap (RBO) of two rankings up to <paramref name="depth"/>: a
    /// persistence-weighted mean of the prefix set-agreement at every rank,
    /// <c>Σ_{d=1..D} p^(d−1) · |A_d ∩ B_d| / d / Σ_{d=1..D} p^(d−1)</c>, where
    /// <c>D = min(depth, max(left.Count, right.Count))</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unlike <see cref="JaccardAtK"/> this reads <b>where</b> a shared document sits: swapping
    /// ranks 1 and 2 lowers RBO even though the top-<c>depth</c> sets are unchanged. The finite
    /// depth is normalised by its own weight sum, so the result stays in <c>[0, 1]</c> for any
    /// <paramref name="depth"/> and any persistence in <c>[0, 1]</c>; a pair of empty rankings is
    /// <c>1</c>, one empty is <c>0</c>. A ranking shorter than the compared depth keeps its seen
    /// set frozen for the remaining ranks (no new documents); ranks beyond both lists are not
    /// part of the comparison, so two identical shorter rankings still score 1 at a larger
    /// <paramref name="depth"/>.
    /// </para>
    /// <para>
    /// <paramref name="persistence"/> defaults to the conventional 0.9: each further rank counts
    /// 90 % as much as the one before it. <c>0</c> reads only rank 1; <c>1</c> weights every rank
    /// equally up to the effective depth.
    /// </para>
    /// </remarks>
    /// <param name="left">The first ranking's document ids, in rank order.</param>
    /// <param name="right">The second ranking's document ids, in rank order.</param>
    /// <param name="depth">Number of ranks to read. Must be positive.</param>
    /// <param name="persistence">Weight ratio between successive ranks, in <c>[0, 1]</c>. Default <c>0.9</c>.</param>
    /// <returns>The normalised rank-biased overlap at <paramref name="depth"/>, in <c>[0, 1]</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="left"/> or <paramref name="right"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="depth"/> is not positive, or <paramref name="persistence"/> is NaN, infinite, or outside [0, 1].
    /// </exception>
    public static double RankBiasedOverlap(
        IReadOnlyList<string> left,
        IReadOnlyList<string> right,
        int depth,
        double persistence = 0.9)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (depth <= 0)
            throw new ArgumentOutOfRangeException(nameof(depth), depth, "depth must be positive.");

        if (double.IsNaN(persistence) || double.IsInfinity(persistence) || persistence < 0 || persistence > 1)
            throw new ArgumentOutOfRangeException(nameof(persistence), persistence, "persistence must be in [0, 1].");

        if (left.Count == 0 && right.Count == 0)
            return 1.0;

        var leftSeen = new HashSet<string>(StringComparer.Ordinal);
        var rightSeen = new HashSet<string>(StringComparer.Ordinal);
        int shared = 0;
        double weightedAgreement = 0;
        double totalWeight = 0;
        double weight = 1;
        int effectiveDepth = Math.Min(depth, Math.Max(left.Count, right.Count));

        for (int rank = 1; rank <= effectiveDepth; rank++)
        {
            if (rank <= left.Count)
            {
                string id = left[rank - 1];

                if (leftSeen.Add(id) && rightSeen.Contains(id))
                    shared++;
            }

            if (rank <= right.Count)
            {
                string id = right[rank - 1];

                if (rightSeen.Add(id) && leftSeen.Contains(id))
                    shared++;
            }

            weightedAgreement += weight * (shared / (double)rank);
            totalWeight += weight;
            weight *= persistence;
        }

        return weightedAgreement / totalWeight;
    }

    private static HashSet<string> TopK(IReadOnlyList<string> ranking, int k)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        int count = Math.Min(k, ranking.Count);

        for (int i = 0; i < count; i++)
            set.Add(ranking[i]);

        return set;
    }
}
