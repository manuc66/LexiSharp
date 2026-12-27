namespace LexiSharp.Indexing;

/// <summary>
/// Query-cost heuristic for choosing between the inverted posting fold and the block-max
/// traversal from features the snapshot already holds (O(query terms), no document access).
/// </summary>
/// <remarks>
/// The coefficients are least-squares fits of query latency (milliseconds) in the
/// <c>sparse-planner</c> lane on SPLADE-v3 NFCorpus and SciFact vectors: features are the
/// in-vocabulary query term count, the total postings of those terms and the total term-block
/// entries of the configured block size. They only steer between two exact plans (pages and
/// scores are unchanged); a block size outside the calibrated 8/32/128 keeps the block-max plan.
/// Recalibrate when the traversal costs change; keep the per-query decision deterministic and free
/// of embedding or document materialization.
/// </remarks>
internal static class SparseQueryPlanner
{
    internal static bool PrefersPostingFold(
        int blockSize,
        int queryTermCount,
        long postingEntries,
        long blockEntries)
    {
        if (queryTermCount <= 0 || postingEntries <= 0)
            return false;

        return blockSize switch
        {
            8 => Prefer(
                0.03421036674890521, 2.606715656611872e-05, 2.190646268340951e-06, 1.6227634151291216e-06,
                -0.10852187315120451, -0.0017824113307311823, 4.5710099485513685e-06, 2.848861111460526e-05,
                queryTermCount, postingEntries, blockEntries),
            32 => Prefer(
                0.034944268475244004, -6.86614290037226e-05, 2.326886334934188e-06, 3.996181084391769e-06,
                -0.039983410300811775, -2.463612391637735e-05, 2.515521879335948e-06, 4.008129394855787e-05,
                queryTermCount, postingEntries, blockEntries),
            128 => Prefer(
                0.03629194206901964, -0.00026114535787405505, 2.3958787491952433e-06, 1.5740362566503172e-05,
                0.008205575033731382, 0.00030266454502857773, 2.1226521206714993e-06, 2.9459122889026514e-05,
                queryTermCount, postingEntries, blockEntries),
            _ => false,
        };
    }

    private static bool Prefer(
        double postingIntercept,
        double postingTerms,
        double postingWeight,
        double postingBlocks,
        double blockIntercept,
        double blockTerms,
        double blockWeight,
        double blockBlocks,
        int queryTermCount,
        long postingEntries,
        long blockEntries)
    {
        double postingCost = postingIntercept
            + (postingTerms * queryTermCount)
            + (postingWeight * postingEntries)
            + (postingBlocks * blockEntries);
        double blockCost = blockIntercept
            + (blockTerms * queryTermCount)
            + (blockWeight * postingEntries)
            + (blockBlocks * blockEntries);
        return postingCost <= blockCost;
    }
}
