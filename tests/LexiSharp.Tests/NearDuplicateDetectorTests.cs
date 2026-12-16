using LexiSharp.Core;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public sealed class NearDuplicateDetectorTests
{
    private static SearchDocument Doc(string id, string text) => new(id, text);

    private static string Words(string prefix, int start, int count) =>
        string.Join(" ", Enumerable.Range(start, count).Select(i => $"{prefix}{i}"));

    [Fact]
    public void ComputeSignature_IsDeterministicForASeed()
    {
        var detector = new NearDuplicateDetector(new MinHashOptions { Seed = 42 });

        MinHashSignature first = detector.ComputeSignature("the quick brown fox jumps over");
        MinHashSignature second = detector.ComputeSignature("the quick brown fox jumps over");

        Assert.Equal(first.Hashes, second.Hashes);
        Assert.Equal(1.0, first.EstimateJaccard(second));
    }

    [Fact]
    public void ComputeSignature_WithADifferentSeed_Differs()
    {
        var one = new NearDuplicateDetector(new MinHashOptions { Seed = 1 });
        var two = new NearDuplicateDetector(new MinHashOptions { Seed = 2 });

        Assert.NotEqual(
            one.ComputeSignature("the quick brown fox jumps over").Hashes,
            two.ComputeSignature("the quick brown fox jumps over").Hashes);
    }

    [Fact]
    public void EstimateJaccard_TracksTheExactSimilarityOfTheShingleSets()
    {
        // ShingleSize 1 makes the exact Jaccard computable by hand: 90 shared of 110 distinct.
        var detector = new NearDuplicateDetector(new MinHashOptions { ShingleSize = 1, HashCount = 256, BandCount = 32, RowsPerBand = 8 });

        MinHashSignature left = detector.ComputeSignature(Words("w", 0, 100));
        MinHashSignature right = detector.ComputeSignature(Words("w", 10, 100));

        double exact = 90.0 / 110.0;
        Assert.InRange(left.EstimateJaccard(right), exact - 0.12, exact + 0.12);
    }

    [Fact]
    public void EstimateJaccard_OfDisjointTexts_IsNearZero()
    {
        var detector = new NearDuplicateDetector();

        MinHashSignature left = detector.ComputeSignature(Words("alpha", 0, 40));
        MinHashSignature right = detector.ComputeSignature(Words("beta", 0, 40));

        Assert.True(left.EstimateJaccard(right) < 0.15);
    }

    [Fact]
    public void EstimateJaccard_BetweenDifferentLengths_Throws()
    {
        var shortSignature = new MinHashSignature(new ulong[] { 1, 2 });
        var longSignature = new MinHashSignature(new ulong[] { 1, 2, 3 });

        Assert.Throws<ArgumentException>(() => shortSignature.EstimateJaccard(longSignature));
    }

    [Fact]
    public void FindGroups_GroupsExactAndNearDuplicatesAndLeavesTheRestAlone()
    {
        var detector = new NearDuplicateDetector();
        string original = Words("term", 0, 60);
        string edited = Words("term", 0, 59) + " changed";

        IReadOnlyList<NearDuplicateGroup> groups = detector.FindGroups(new[]
        {
            Doc("a", original),
            Doc("b", edited),
            Doc("c", original),
            Doc("d", Words("other", 0, 60)),
        });

        NearDuplicateGroup group = Assert.Single(groups);
        Assert.Equal(new[] { "a", "b", "c" }, group.DocumentIds);
    }

    [Fact]
    public void FindGroups_AtThresholdOne_GroupsOnlyIdenticalShingleSets()
    {
        var detector = new NearDuplicateDetector();

        IReadOnlyList<NearDuplicateGroup> groups = detector.FindGroups(
            new[]
            {
                Doc("a", Words("term", 0, 60)),
                Doc("b", Words("term", 0, 59) + " changed"),
                Doc("c", Words("term", 0, 60)),
            },
            threshold: 1.0);

        Assert.Equal(new[] { "a", "c" }, Assert.Single(groups).DocumentIds);
    }

    [Fact]
    public void FindGroups_DoesNotGroupTokenlessDocuments()
    {
        var detector = new NearDuplicateDetector();

        IReadOnlyList<NearDuplicateGroup> groups = detector.FindGroups(new[]
        {
            Doc("a", ""),
            Doc("b", "   "),
            Doc("c", Words("term", 0, 20)),
        });

        Assert.Empty(groups);
    }

    [Fact]
    public void FindGroups_HandlesDocumentsShorterThanOneShingle()
    {
        var detector = new NearDuplicateDetector();

        IReadOnlyList<NearDuplicateGroup> groups = detector.FindGroups(new[]
        {
            Doc("a", "short one"),
            Doc("b", "short one"),
            Doc("c", "short two"),
        });

        Assert.Equal(new[] { "a", "b" }, Assert.Single(groups).DocumentIds);
    }

    [Fact]
    public void FindGroups_OrdersGroupsByFirstAppearance()
    {
        var detector = new NearDuplicateDetector();

        IReadOnlyList<NearDuplicateGroup> groups = detector.FindGroups(new[]
        {
            Doc("x1", Words("ex", 0, 40)),
            Doc("y1", Words("why", 0, 40)),
            Doc("x2", Words("ex", 0, 40)),
            Doc("y2", Words("why", 0, 40)),
        });

        Assert.Equal(2, groups.Count);
        Assert.Equal(new[] { "x1", "x2" }, groups[0].DocumentIds);
        Assert.Equal(new[] { "y1", "y2" }, groups[1].DocumentIds);
    }

    [Fact]
    public void FindGroups_WithDuplicateIds_Throws()
    {
        var detector = new NearDuplicateDetector();

        Assert.Throws<ArgumentException>(() => detector.FindGroups(new[]
        {
            Doc("a", Words("term", 0, 10)),
            Doc("a", Words("term", 0, 10)),
        }));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.5)]
    [InlineData(1.5)]
    [InlineData(double.NaN)]
    public void FindGroups_WithAThresholdOutsideTheRange_Throws(double threshold)
    {
        var detector = new NearDuplicateDetector();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            detector.FindGroups(new[] { Doc("a", "some text here") }, threshold));
    }

    [Fact]
    public void Constructor_WithBandsThatDoNotPartitionTheSignature_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            new NearDuplicateDetector(new MinHashOptions { HashCount = 100, BandCount = 32, RowsPerBand = 4 }));
    }

    [Fact]
    public void Constructor_WithZeroHashes_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new NearDuplicateDetector(new MinHashOptions { HashCount = 0, BandCount = 1, RowsPerBand = 1 }));
    }

    [Fact]
    public void ComputeSignature_UsesTheConfiguredTokenizer()
    {
        var detector = new NearDuplicateDetector(new MinHashOptions
        {
            Tokenizer = new Tokenizer(new TokenizerOptions { NGramMin = 2, NGramMax = 2 }),
            ShingleSize = 1,
        });

        MinHashSignature signature = detector.ComputeSignature("alpha beta");

        Assert.Equal(128, signature.Hashes.Count);
        Assert.Equal(1.0, signature.EstimateJaccard(detector.ComputeSignature("alpha beta")));
    }
}
