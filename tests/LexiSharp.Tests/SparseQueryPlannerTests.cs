using LexiSharp.Indexing;
using Xunit;

namespace LexiSharp.Tests;

public class SparseQueryPlannerTests
{
    [Theory]
    [InlineData(8, 25, 12_207, 4_160, false)]
    [InlineData(8, 135, 88_495, 33_550, true)]
    [InlineData(32, 135, 88_495, 13_504, true)]
    [InlineData(128, 135, 88_495, 4_543, true)]
    [InlineData(8, 3, 10, 5, false)]
    [InlineData(7, 135, 88_495, 33_550, false)]
    public void PrefersPostingFoldMatchesTheCalibratedCostModel(
        int blockSize,
        int queryTerms,
        long postingEntries,
        long blockEntries,
        bool expectedPosting)
    {
        Assert.Equal(
            expectedPosting,
            SparseQueryPlanner.PrefersPostingFold(blockSize, queryTerms, postingEntries, blockEntries));
    }

    [Fact]
    public void EmptyOrPostinglessQueriesStayOnTheBlockPlan()
    {
        Assert.False(SparseQueryPlanner.PrefersPostingFold(8, 0, 1_000, 100));
        Assert.False(SparseQueryPlanner.PrefersPostingFold(8, 10, 0, 0));
    }

    [Fact]
    public void DecisionIsDeterministicAndMonotonicInTheTermBlockSetup()
    {
        bool lowBlocks = SparseQueryPlanner.PrefersPostingFold(8, 135, 88_495, 4_000);
        bool highBlocks = SparseQueryPlanner.PrefersPostingFold(8, 135, 88_495, 60_000);

        Assert.False(lowBlocks);
        Assert.True(highBlocks);
        Assert.Equal(lowBlocks, SparseQueryPlanner.PrefersPostingFold(8, 135, 88_495, 4_000));
    }
}
