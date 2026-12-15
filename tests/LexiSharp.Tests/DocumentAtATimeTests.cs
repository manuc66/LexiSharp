using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// What the document-at-a-time traversal offers a sink: exactly the documents its postings hold, in
/// ascending ordinal order, each once, with every term summed in query order.
/// </summary>
/// <remarks>
/// The engine-level parity tests compare a page against the accumulator's; these cases pin the
/// traversal itself, with the postings chosen to sit in blocks far apart — the first block, a block
/// boundary (63 / 64), a middle block and the corpus's partial last block — so a traversal that
/// skipped past a block, or revisited one, would fail here rather than only under a dense corpus
/// where every block is touched anyway.
/// </remarks>
public class DocumentAtATimeTests
{
    [Fact]
    public void ItOffersOnlyTheDocumentsItsPostingsHoldInAscendingOrder()
    {
        var lengths = Enumerable.Repeat(10, 1_000).ToArray();
        lengths[64] = 50;

        var postings = new[]
        {
            new PostingArrays([3, 63, 64, 127, 400, 999], [1, 1, 2, 3, 1, 1]),
            new PostingArrays([64, 128, 999], [1, 2, 1]),

            // A collapsed repeated query term: a slot with nothing to walk and nothing to add.
            PostingArrays.Empty,
        };

        var weights = new[] { new ScaledWeight(100), new ScaledWeight(1_000), new ScaledWeight(1) };
        var sink = new RecordingSink();

        DocumentAtATime.Score(weights, postings, lengths, sink);

        Assert.Equal([3, 63, 64, 127, 128, 400, 999], sink.Ordinals);

        // `factor * tf + length`, in query order: the first term that holds a document writes its
        // contribution and every later one adds, so 127 reads 310, 64 reads 250 + 1,050 and 999
        // reads 110 + 1,010.
        Assert.Equal([110.0, 110.0, 1_300.0, 310.0, 2_010.0, 110.0, 1_120.0], sink.Scores);
    }

    [Fact]
    public void AQueryNoPostingHoldsOffersNothing()
    {
        var sink = new RecordingSink();

        DocumentAtATime.Score(
            [new ScaledWeight(100)],
            [PostingArrays.Empty],
            new int[1_000],
            sink);

        Assert.Empty(sink.Ordinals);
    }

    /// <summary>A contribution that is easy to read back: <c>factor · tf + length</c>.</summary>
    private readonly struct ScaledWeight(double factor) : IWeightFunction
    {
        public double Weight(int termFrequency, int documentLength) =>
            factor * termFrequency + documentLength;
    }

    private sealed class RecordingSink : IDocumentScoreSink
    {
        public List<int> Ordinals { get; } = [];

        public List<double> Scores { get; } = [];

        public void Score(int ordinal, double score)
        {
            Ordinals.Add(ordinal);
            Scores.Add(score);
        }
    }
}
