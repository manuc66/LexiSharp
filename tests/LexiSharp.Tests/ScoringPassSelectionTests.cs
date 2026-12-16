using LexiSharp.Core;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Which scoring pass <see cref="RankedTextSearchEngine.PassFor"/> selects, at the reaches the
/// production rule is fitted to. Re-measured 2026-12-16 (see the divisor's own documentation):
/// the accumulator is ahead at every reach at or above the accumulation floor except the tested
/// corpus's smallest, so the cursor cap is the floor itself.
/// </summary>
public class ScoringPassSelectionTests
{
    // The expected pass is named rather than typed: the enum is internal, so a public test
    // method cannot declare it as a parameter type.
    [Theory]
    [InlineData(10_000, 10, nameof(RankedTextSearchEngine.ScoringPass.Accumulator))]
    [InlineData(100_000, 10, nameof(RankedTextSearchEngine.ScoringPass.Accumulator))]
    [InlineData(100_000, 250, nameof(RankedTextSearchEngine.ScoringPass.Accumulator))]
    [InlineData(500_000, 32, nameof(RankedTextSearchEngine.ScoringPass.Accumulator))]
    [InlineData(500_000, 1_000, nameof(RankedTextSearchEngine.ScoringPass.Accumulator))]

    // At the accumulation floor itself the cursor pass is still taken where the index lends its
    // posting arrays and the floor is the corpus-scaled term, max(8, N / 20,000) with the second
    // term winning: it is no worse than the accumulator there, and it keeps the traversal on the
    // production path. Below 160,000 documents the cap (N / 20,000) sits under the floor of 8, so
    // the cursor pass is never taken and the sparsest accumulating queries take the accumulator.
    [InlineData(10_000, 8, nameof(RankedTextSearchEngine.ScoringPass.Accumulator))]
    [InlineData(500_000, 25, nameof(RankedTextSearchEngine.ScoringPass.Cursor))]

    // Below the floor neither accumulating pass is in play.
    [InlineData(100_000, 7, nameof(RankedTextSearchEngine.ScoringPass.PerDocument))]
    [InlineData(500_000, 24, nameof(RankedTextSearchEngine.ScoringPass.PerDocument))]
    public void PassForFollowsTheRefittedRule(int ordinalSpace, int reachable, string expected)
    {
        var index = new StubIndex(ordinalSpace, lendArrays: true);

        Assert.Equal(
            Enum.Parse<RankedTextSearchEngine.ScoringPass>(expected),
            RankedTextSearchEngine.PassFor(index, reachable));
    }

    [Fact]
    public void AnIndexThatCannotLendItsArraysTakesTheAccumulatorEvenAtTheFloor()
    {
        var index = new StubIndex(500_000, lendArrays: false);

        Assert.Equal(
            RankedTextSearchEngine.ScoringPass.Accumulator,
            RankedTextSearchEngine.PassFor(index, 25));
    }

    /// <summary>
    /// Only <see cref="IAccumulatingIndex.OrdinalSpace"/> and the posting-array loan decide
    /// <c>PassFor</c>, so the stub answers those and declines everything else.
    /// </summary>
    private sealed class StubIndex(int ordinalSpace, bool lendArrays) : IAccumulatingIndex, IPostingArrayIndex
    {
        public int OrdinalSpace => ordinalSpace;

        public int[]? LengthsByOrdinal => lendArrays ? new int[ordinalSpace] : null;

        public SearchDocument? DocumentAt(int ordinal) => null;

        public int OrdinalOf(string documentId) => -1;

        public void Accumulate<TWeight>(TWeight weight, ScoreAccumulator accumulator)
            where TWeight : struct, IPostingWeight
        {
        }

        public bool TryResolvePostingArrays(string term, out PostingArrays postings)
        {
            postings = PostingArrays.Empty;
            return false;
        }
    }
}
