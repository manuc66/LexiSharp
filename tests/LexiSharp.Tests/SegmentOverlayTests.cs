using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public class SegmentOverlayTests
{
    private static SegmentOverlay Overlay() => new(Tokenizer.Default);

    [Fact]
    public void ReplacingDocumentKeepsPostingsForTermsSharedWithEarlierDocuments()
    {
        var overlay = Overlay();
        overlay.Add(new SearchDocument("a", "alpha"));
        for (int i = 0; i < 8; i++)
            overlay.Add(new SearchDocument("beta" + i, "beta"));
        int ordinal = overlay.Add(new SearchDocument("b", "alpha beta"));

        overlay.Add(new SearchDocument("b", "alpha beta"));

        Assert.Equal(2, overlay.DocumentFrequency("alpha"));
        Assert.Equal(9, overlay.DocumentFrequency("beta"));
        Assert.Contains(overlay.TryGetPostings("alpha", out var postings) ? postings! : [], posting => posting.Ordinal == ordinal);

        Assert.True(overlay.Remove("b"));
        int reused = overlay.Add(new SearchDocument("c", "alpha beta"));
        Assert.Equal(ordinal, reused);
        Assert.Equal(2, overlay.DocumentFrequency("alpha"));
        Assert.Equal(9, overlay.DocumentFrequency("beta"));
        Assert.Contains(overlay.TryGetPostings("alpha", out postings) ? postings! : [], posting => posting.Ordinal == reused);
    }

    [Fact]
    public void TryGetPostings_HandsBackNullForATermTheOverlayDoesNotHold()
    {
        var overlay = Overlay();
        overlay.Add(new SearchDocument("1", "alpha beta"));

        Assert.True(overlay.TryGetPostings("alpha", out var held));
        Assert.NotNull(held);
        Assert.Single(held);

        // The out is null, not a defaulted or stale list: the overlay never resolves a term it
        // does not hold, and the signature says so to a caller who checks the return.
        Assert.False(overlay.TryGetPostings("gamma", out var missing));
        Assert.Null(missing);
    }
}
