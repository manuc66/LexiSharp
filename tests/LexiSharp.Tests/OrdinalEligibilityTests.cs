using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

public class OrdinalEligibilityTests
{
    private sealed class FakeIndex : IAccumulatingIndex, IOrdinalIdIndex
    {
        private readonly SearchDocument?[] _documents;
        private readonly int[]? _ids;

        public FakeIndex(SearchDocument?[] documents, bool withIds = false)
        {
            _documents = documents;
            _ids = withIds ? [.. documents.Select((doc, i) => doc is null ? (int?)null : i).Select((x, _) => x ?? -1)] : null;
        }

        public int DocumentAtCalls { get; private set; }
        public int IdAtCalls { get; private set; }
        public int OrdinalSpace => _documents.Length;

        public SearchDocument? DocumentAt(int ordinal)
        {
            DocumentAtCalls++;
            return _documents[ordinal];
        }

        public string? IdAt(int ordinal)
        {
            IdAtCalls++;
            return _documents[ordinal]?.Id;
        }

        public int OrdinalOf(string documentId) =>
            Array.FindIndex(_documents, doc => doc?.Id == documentId);

        public void Accumulate<TWeight>(TWeight weight, ScoreAccumulator accumulator)
            where TWeight : struct, IPostingWeight => throw new NotSupportedException();
    }

    private static readonly SearchDocument[] Docs =
    [
        new("d0", "a", Fields: new Dictionary<string, string> { ["topic"] = "a" }),
        new("d1", "b", Fields: new Dictionary<string, string> { ["topic"] = "b" }),
        new("d2", "c", Fields: new Dictionary<string, string> { ["topic"] = "a" }),
    ];

    private static MetadataFilter TopicA => new("topic", MetadataFilterOperator.Equal, "a");

    [Fact]
    public void NoFiltersOrExclusionsRentsNoCache()
    {
        var index = new FakeIndex(Docs);
        Assert.Null(OrdinalEligibility.Rent(new SearchOptions(), index));
        Assert.Null(OrdinalEligibility.Rent(new SearchOptions(ExcludedDocumentIds: new HashSet<string>()), index));
    }

    [Fact]
    public void FilterIsEvaluatedOncePerOrdinalAndCached()
    {
        var index = new FakeIndex(Docs);
        using var eligibility = OrdinalEligibility.Rent(new SearchOptions(Filters: [TopicA]), index)!;

        Assert.True(eligibility!.IsEligible(0));
        Assert.False(eligibility.IsEligible(1));
        Assert.True(eligibility.IsEligible(2));
        Assert.True(eligibility.IsEligible(0));
        Assert.False(eligibility.IsEligible(1));
        Assert.Equal(3, index.DocumentAtCalls);
    }

    [Fact]
    public void ExclusionOnlyUsesIdAtWithoutDecodingDocuments()
    {
        var index = new FakeIndex(Docs, withIds: true);
        using var eligibility = OrdinalEligibility.Rent(
            new SearchOptions(ExcludedDocumentIds: new HashSet<string> { "d1" }), index)!;

        Assert.True(eligibility!.IsEligible(0));
        Assert.False(eligibility.IsEligible(1));
        Assert.True(eligibility.IsEligible(2));
        Assert.Equal(0, index.DocumentAtCalls);
        Assert.Equal(3, index.IdAtCalls);
    }

    [Fact]
    public void ExclusionFastPathSkipsDecodeBeforeFilterRuns()
    {
        var index = new FakeIndex(Docs, withIds: true);
        using var eligibility = OrdinalEligibility.Rent(new SearchOptions(
            Filters: [TopicA],
            ExcludedDocumentIds: new HashSet<string> { "d0" }), index)!;

        Assert.False(eligibility!.IsEligible(0));
        Assert.Equal(0, index.DocumentAtCalls);
        Assert.True(eligibility.IsEligible(2));
        Assert.Equal(1, index.DocumentAtCalls);
    }

    [Fact]
    public void MissingDocumentThrowsInvalidOperation()
    {
        var index = new FakeIndex([null]);
        using var eligibility = OrdinalEligibility.Rent(new SearchOptions(Filters: [TopicA]), index)!;

        Assert.Throws<InvalidOperationException>(() => eligibility!.IsEligible(0));
    }
}
