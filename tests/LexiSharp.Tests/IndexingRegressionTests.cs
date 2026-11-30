using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public sealed class IndexingRegressionTests
{
    [Fact]
    public void P1_05_LazyPositionsSurviveAFlatPostingBuild()
    {
        var index = new InMemoryTextIndex(storePositions: false);
        index.Index(Enumerable.Range(0, 10).Select(i => new SearchDocument("d" + i, "alpha beta")));
        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());

        Assert.Equal(10, engine.Search("alpha beta").Count);
        Assert.True(index.TryGetTermFrequencyBound("alpha", out _));
        Assert.Equal(10, engine.Search("\"alpha beta\"").Count);
        Assert.Equal([0], index.GetTermPositions("d0", "alpha"));
        Assert.Equal([1], index.GetTermPositions("d0", "beta"));
    }

    [Fact]
    public void P1_05_ClearAndExpansionInvalidateLazyPositions()
    {
        var index = new InMemoryTextIndex(storePositions: false);
        index.Add(new SearchDocument("d", "alpha beta"));
        Assert.Equal([0], index.GetTermPositions("d", "alpha"));

        index.Clear();
        index.Add(new SearchDocument("d", "gamma alpha"));
        Assert.Equal([1], index.GetTermPositions("d", "alpha"));

        Assert.Empty(index.GetTermPositions("d", "delta"));
        index.AddExpansionTerms("d", ["delta"]);
        Assert.Equal([1], index.GetTermPositions("d", "alpha"));
        Assert.Equal([2], index.GetTermPositions("d", "delta"));
    }

    [Fact]
    public void P1_06_GetTermsDoesNotExposeMutableIndexStorage()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("d", "alpha"));

        IReadOnlyList<string> terms = index.GetTerms("d");
        if (terms is List<string> mutable)
            mutable.Clear();

        Assert.True(index.Remove("d"));
        Assert.Equal(0, index.DocumentFrequency("alpha"));
        Assert.Equal(0, index.VocabularySize);
    }

    [Fact]
    public void CORE_011_EmptyNamedTextFieldIsRejectedBeforeMutatingTheIndex()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("d", "body"));
        var invalid = new SearchDocument(
            "d",
            "replacement",
            TextFields: new Dictionary<string, string> { [""] = "title" });

        Assert.Throws<ArgumentException>(() => index.Add(invalid));
        Assert.Equal(1, index.Count);
        Assert.Equal(["body"], index.GetTerms("d"));
        Assert.Equal(1, index.DocumentFrequency("body"));
        Assert.Equal(0, index.DocumentFrequency("replacement"));
    }
}
