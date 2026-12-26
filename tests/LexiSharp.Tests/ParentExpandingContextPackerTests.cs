using LexiSharp.Compression;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

public class ParentExpandingContextPackerTests
{
    private sealed class RecordingPacker : IContextPacker
    {
        public string Name => "recording";

        public IReadOnlyList<SearchResult>? Received { get; private set; }

        public PackedContext Pack(IReadOnlyList<SearchResult> rankedHits, ContextPackOptions options)
        {
            Received = rankedHits;
            return new PackedContext("sentinel", [], 0, options.Budget);
        }
    }

    private static SearchResult ChunkHit(string chunkId, double score, string text, string sourceId, int start, int length) =>
        new(chunkId, score, new SearchDocument(chunkId, text, new Dictionary<string, string>
        {
            [TextChunk.SourceField] = sourceId,
            [TextChunk.ChunkIndexField] = "0",
            [TextChunk.ChunkStartField] = start.ToString(),
            [TextChunk.ChunkLengthField] = length.ToString(),
        }));

    [Fact]
    public void ExpandsAChunkHitToItsParentText()
    {
        const string parent = "Alpha pumps spin fast. The turbines fail when valves stick. Repairs took a week.";
        var packer = new ParentExpandingContextPacker(
            new ContextPacker(),
            sourceId => sourceId == "manual.md" ? parent : null);

        PackedContext pack = packer.Pack(
            [ChunkHit("manual.md#1", 2, "The turbines fail when valves stick.", "manual.md", 23, 37)],
            new ContextPackOptions(Budget: 1000));

        var item = Assert.Single(pack.Items);
        Assert.Equal(parent, item.Text);
        Assert.Equal("manual.md", item.DocumentId);
        Assert.Equal("manual.md", item.SourceDocumentId);
        Assert.Equal(2, item.Score);
        // The expanded passage is the parent, so the chunk's span no longer describes it.
        Assert.Null(item.Start);
        Assert.Null(item.Length);
    }

    [Fact]
    public void TwoChunksOfOneParent_ExpandToOnePassageAtTheBestRank()
    {
        var packer = new ParentExpandingContextPacker(
            new ContextPacker(),
            _ => "the whole parent text");

        PackedContext pack = packer.Pack(
            [
                ChunkHit("a.md#0", 3, "first chunk", "a.md", 0, 11),
                ChunkHit("a.md#1", 2, "second chunk", "a.md", 12, 12),
            ],
            new ContextPackOptions(Budget: 1000));

        var item = Assert.Single(pack.Items);
        Assert.Equal("the whole parent text", item.Text);
        Assert.Equal(3, item.Score);
    }

    [Fact]
    public void AZeroScoreChunkDoesNotSuppressALaterLiveChunkOfTheSameParent()
    {
        // The inner packer skips a hit scoring exactly 0 or non-finite as "not a match". Expanding
        // such a hit must not claim its parent first, or the later valid chunk of the same parent is
        // swallowed and the whole parent disappears from the packed context.
        var packer = new ParentExpandingContextPacker(
            new ContextPacker(),
            _ => "the whole parent text");

        PackedContext pack = packer.Pack(
            [
                ChunkHit("a.md#0", 0, "zero chunk", "a.md", 0, 10),
                ChunkHit("a.md#1", double.NaN, "nan chunk", "a.md", 11, 9),
                ChunkHit("a.md#2", 2, "live chunk", "a.md", 21, 10),
            ],
            new ContextPackOptions(Budget: 1000));

        var item = Assert.Single(pack.Items);
        Assert.Equal("a.md", item.DocumentId);
        Assert.Equal("the whole parent text", item.Text);
        Assert.Equal(2, item.Score);
    }

    [Fact]
    public void AResolverMiss_KeepsTheChunkAndItsSpan()
    {
        var packer = new ParentExpandingContextPacker(new ContextPacker(), _ => null);

        PackedContext pack = packer.Pack(
            [ChunkHit("a.md#1", 2, "second chunk", "a.md", 12, 12)],
            new ContextPackOptions(Budget: 1000));

        var item = Assert.Single(pack.Items);
        Assert.Equal("a.md#1", item.DocumentId);
        Assert.Equal("second chunk", item.Text);
        Assert.Equal("a.md", item.SourceDocumentId);
        Assert.Equal(12, item.Start);
        Assert.Equal(12, item.Length);
    }

    [Fact]
    public void ABlankParentText_FallsBackToTheChunk()
    {
        var packer = new ParentExpandingContextPacker(new ContextPacker(), _ => "   ");

        PackedContext pack = packer.Pack(
            [ChunkHit("a.md#0", 1, "first chunk", "a.md", 0, 11)],
            new ContextPackOptions(Budget: 1000));

        Assert.Equal("first chunk", pack.Text);
    }

    [Fact]
    public void RankOrderAcrossParents_IsPreserved()
    {
        var packer = new ParentExpandingContextPacker(
            new ContextPacker(),
            sourceId => sourceId == "a.md" ? "parent a" : "parent b");

        PackedContext pack = packer.Pack(
            [
                ChunkHit("b.md#0", 3, "b zero", "b.md", 0, 6),
                ChunkHit("a.md#0", 2, "a zero", "a.md", 0, 6),
                ChunkHit("b.md#1", 1, "b one", "b.md", 7, 5),
            ],
            new ContextPackOptions(Budget: 1000));

        Assert.Equal(["b.md", "a.md"], pack.Items.Select(item => item.DocumentId).ToArray());
        Assert.Equal("parent b\n\nparent a", pack.Text);
    }

    [Fact]
    public void TheBudgetAppliesToTheExpandedText()
    {
        var packer = new ParentExpandingContextPacker(
            new ContextPacker(),
            sourceId => sourceId == "big.md" ? new string('x', 50) : "small parent");

        PackedContext pack = packer.Pack(
            [
                ChunkHit("big.md#0", 3, "tiny chunk", "big.md", 0, 10),
                ChunkHit("small.md#0", 2, "tiny chunk too", "small.md", 0, 10),
            ],
            new ContextPackOptions(Budget: 20));

        Assert.Equal("small parent", pack.Text);
    }

    [Fact]
    public void TheResolver_IsCalledOncePerSource()
    {
        int calls = 0;
        var packer = new ParentExpandingContextPacker(new ContextPacker(), _ =>
        {
            calls++;
            return null;
        });

        packer.Pack(
            [
                ChunkHit("a.md#0", 3, "one", "a.md", 0, 3),
                ChunkHit("a.md#1", 2, "two", "a.md", 4, 3),
                ChunkHit("b.md#0", 1, "three", "b.md", 0, 5),
            ],
            new ContextPackOptions(Budget: 1000));

        Assert.Equal(2, calls);
    }

    [Fact]
    public void ATwoChunkParentWithAMiss_KeepsBothChunks()
    {
        var packer = new ParentExpandingContextPacker(new ContextPacker(), _ => null);

        PackedContext pack = packer.Pack(
            [
                ChunkHit("a.md#0", 3, "one", "a.md", 0, 3),
                ChunkHit("a.md#1", 2, "two", "a.md", 4, 3),
            ],
            new ContextPackOptions(Budget: 1000));

        Assert.Equal(2, pack.Items.Count);
    }

    [Fact]
    public void ACustomInnerPacker_ReceivesTheExpandedHits()
    {
        var inner = new RecordingPacker();
        var packer = new ParentExpandingContextPacker(inner, _ => "the parent");

        PackedContext pack = packer.Pack(
            [ChunkHit("a.md#0", 1, "chunk", "a.md", 0, 5)],
            new ContextPackOptions(Budget: 10));

        Assert.Equal("sentinel", pack.Text);
        var received = Assert.Single(inner.Received!);
        Assert.Equal("a.md", received.DocumentId);
        Assert.Equal("the parent", received.Document.Text);
    }

    [Fact]
    public void Name_ReportsTheInnerPacker()
    {
        var packer = new ParentExpandingContextPacker(new ContextPacker(), _ => null);

        Assert.Equal("expanding(context-packer)", packer.Name);
    }

    [Fact]
    public void PackAndConstructor_RejectNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new ParentExpandingContextPacker(null!, _ => null));
        Assert.Throws<ArgumentNullException>(() => new ParentExpandingContextPacker(new ContextPacker(), null!));

        var packer = new ParentExpandingContextPacker(new ContextPacker(), _ => null);
        Assert.Throws<ArgumentNullException>(() => packer.Pack(null!, new ContextPackOptions(Budget: 1)));
        Assert.Throws<ArgumentNullException>(() => packer.Pack([], null!));
    }

    [Fact]
    public void AThrowingResolver_Propagates()
    {
        var packer = new ParentExpandingContextPacker(
            new ContextPacker(),
            _ => throw new InvalidOperationException("ledger down"));

        Assert.Throws<InvalidOperationException>(() => packer.Pack(
            [ChunkHit("a.md#0", 1, "chunk", "a.md", 0, 5)],
            new ContextPackOptions(Budget: 10)));
    }
}
