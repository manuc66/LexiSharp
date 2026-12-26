using LexiSharp.Benchmarking;
using Xunit;

namespace LexiSharp.Tests;

public class RankingOverlapTests
{
    [Fact]
    public void JaccardAtKUsesOnlyTheFirstKEntries()
    {
        string[] left = ["a", "b", "c", "d"];
        string[] right = ["b", "c", "e", "a"];

        // First 3: {a,b,c} and {b,c,e}: 2 shared, 4 union.
        Assert.Equal(0.5, RankingOverlap.JaccardAtK(left, right, 3), 12);
        Assert.Equal(0.5, RankingOverlap.JaccardAtK(right, left, 3), 12);

        // First 1: {a} and {b}.
        Assert.Equal(0.0, RankingOverlap.JaccardAtK(left, right, 1), 12);
    }

    [Fact]
    public void JaccardDistanceIsOneMinusSimilarity()
    {
        string[] left = ["a", "b"];
        string[] right = ["b", "c"];

        Assert.Equal(1.0 - RankingOverlap.JaccardAtK(left, right, 2), RankingOverlap.JaccardDistanceAtK(left, right, 2), 12);
        Assert.Equal(0.0, RankingOverlap.JaccardDistanceAtK(left, left, 2), 12);
    }

    [Fact]
    public void JaccardTreatsEmptyPagesAsIdenticalOnlyWhenBothAreEmpty()
    {
        string[] empty = [];

        Assert.Equal(1.0, RankingOverlap.JaccardAtK(empty, empty, 10), 12);
        Assert.Equal(0.0, RankingOverlap.JaccardDistanceAtK(empty, empty, 10), 12);
        Assert.Equal(0.0, RankingOverlap.JaccardAtK(empty, ["a"], 10), 12);
        Assert.Equal(0.0, RankingOverlap.JaccardAtK(["a"], empty, 10), 12);
    }

    [Fact]
    public void JaccardCountsADuplicatedIdOnceInTheSet()
    {
        string[] left = ["a", "a", "b"];
        string[] right = ["a", "b"];

        Assert.Equal(1.0, RankingOverlap.JaccardAtK(left, right, 3), 12);

        // The duplicate consumes the second slot, so at k=2 the left set is {a} and the right
        // set is {a,b}: 1/2.
        Assert.Equal(0.5, RankingOverlap.JaccardAtK(left, right, 2), 12);
    }

    [Fact]
    public void JaccardValidatesArguments()
    {
        string[] ids = ["a"];

        Assert.Throws<ArgumentNullException>(() => RankingOverlap.JaccardAtK(null!, ids, 10));
        Assert.Throws<ArgumentNullException>(() => RankingOverlap.JaccardAtK(ids, null!, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => RankingOverlap.JaccardAtK(ids, ids, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => RankingOverlap.JaccardDistanceAtK(ids, ids, -1));
    }

    [Fact]
    public void RankBiasedOverlapIdenticalRankingsIsOne()
    {
        string[] ids = ["a", "b", "c", "d"];

        Assert.Equal(1.0, RankingOverlap.RankBiasedOverlap(ids, ids, 10), 12);
        Assert.Equal(1.0, RankingOverlap.RankBiasedOverlap(ids, ids, 2, persistence: 0.5), 12);
        Assert.Equal(1.0, RankingOverlap.RankBiasedOverlap(ids, ids, 10, persistence: 1.0), 12);
    }

    [Fact]
    public void RankBiasedOverlapRewardsSharedEarlyPositions()
    {
        string[] left = ["a", "b", "c", "d"];
        string[] swapped = ["b", "a", "c", "d"];
        string[] reversed = ["d", "c", "b", "a"];

        double swap = RankingOverlap.RankBiasedOverlap(left, swapped, 4, persistence: 1.0);
        double reverse = RankingOverlap.RankBiasedOverlap(left, reversed, 4, persistence: 1.0);

        // Uniform p=1 over 4 ranks: swap agrees at rank 2, 3 and 4 -> 3/4; the reversal shares
        // {b,c} at rank 3 (2/3) and the full set at rank 4 (4/4), so (0 + 0 + 2/3 + 1) / 4 = 5/12.
        Assert.Equal(0.75, swap, 12);
        Assert.Equal(5.0 / 12.0, reverse, 12);
        Assert.True(swap > reverse);
    }

    [Fact]
    public void RankBiasedOverlapWeightsLaterRanksByPersistence()
    {
        string[] left = ["a", "b"];
        string[] right = ["b", "a"];

        // Rank 1 agreement 0; rank 2 agreement 2/2 = 1. With persistence .5:
        // (1*0 + .5*1) / (1 + .5) = 1/3.
        Assert.Equal(1.0 / 3.0, RankingOverlap.RankBiasedOverlap(left, right, 2, persistence: 0.5), 12);

        // Persistence 0 reads only rank 1.
        Assert.Equal(0.0, RankingOverlap.RankBiasedOverlap(left, right, 10, persistence: 0.0), 12);
    }

    [Fact]
    public void RankBiasedOverlapHandlesEmptyAndUnequalLengths()
    {
        string[] empty = [];

        Assert.Equal(1.0, RankingOverlap.RankBiasedOverlap(empty, empty, 10), 12);
        Assert.Equal(0.0, RankingOverlap.RankBiasedOverlap(empty, ["a"], 10), 12);
        Assert.Equal(0.0, RankingOverlap.RankBiasedOverlap(["a"], empty, 10), 12);

        // The right list freezes after rank 1: agreement is 1 at rank 1 and 1/2 at rank 2, so
        // the uniform mean is 0.75.
        Assert.Equal(0.75, RankingOverlap.RankBiasedOverlap(["a", "b"], ["a"], 2, persistence: 1.0), 12);
    }

    [Fact]
    public void RankBiasedOverlapValidatesArguments()
    {
        string[] ids = ["a"];

        Assert.Throws<ArgumentNullException>(() => RankingOverlap.RankBiasedOverlap(null!, ids, 10));
        Assert.Throws<ArgumentNullException>(() => RankingOverlap.RankBiasedOverlap(ids, null!, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => RankingOverlap.RankBiasedOverlap(ids, ids, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => RankingOverlap.RankBiasedOverlap(ids, ids, 10, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => RankingOverlap.RankBiasedOverlap(ids, ids, 10, -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => RankingOverlap.RankBiasedOverlap(ids, ids, 10, 1.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => RankingOverlap.RankBiasedOverlap(ids, ids, 10, double.PositiveInfinity));
    }
}
