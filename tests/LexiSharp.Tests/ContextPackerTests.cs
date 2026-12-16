using LexiSharp.Compression;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using LexiSharp.Sources;
using Xunit;

namespace LexiSharp.Tests;

public class ContextPackerTests
{
    private static SearchResult Hit(string id, double score, string text, IReadOnlyDictionary<string, string>? fields = null) =>
        new(id, score, new SearchDocument(id, text, fields));

    [Fact]
    public void Pack_KeepsRankOrderUntilTheCharacterBudgetIsFull()
    {
        var packer = new ContextPacker();
        var hits = new[]
        {
            Hit("a", 3, "alpha beta"),     // 10 chars
            Hit("b", 2, "gamma"),          // 5 chars
            Hit("c", 1, "delta epsilon"),  // 13 chars: over the remaining budget
        };

        PackedContext pack = packer.Pack(hits, new ContextPackOptions(Budget: 15));

        Assert.Equal("alpha beta\n\ngamma", pack.Text);
        Assert.Equal(["a", "b"], pack.Items.Select(item => item.DocumentId).ToArray());
        Assert.Equal(15, pack.TotalCost);
        Assert.Equal(15, pack.Budget);
        Assert.Equal(3, pack.Items[0].Score);
        Assert.Equal("alpha beta", pack.Items[0].Text);
    }

    [Fact]
    public void AnOversizeHit_IsSkippedAndASmallerLaterHit_StillFits()
    {
        // The packer never emits a partial chunk: a hit that does not fit whole is skipped,
        // and the scan continues — a smaller later hit can still use the remaining budget.
        var packer = new ContextPacker();
        var hits = new[]
        {
            Hit("big", 3, new string('x', 20)),
            Hit("small", 2, "gamma"),
        };

        PackedContext pack = packer.Pack(hits, new ContextPackOptions(Budget: 10));

        Assert.Equal("gamma", pack.Text);
        Assert.Single(pack.Items);
        Assert.Equal("small", pack.Items[0].DocumentId);
    }

    [Fact]
    public void DuplicateIdsAndDuplicateTexts_KeepOnlyTheFirstOccurrence()
    {
        var packer = new ContextPacker();
        var hits = new[]
        {
            Hit("a", 3, "same words here"),
            Hit("a", 2, "same words here"),
            Hit("b", 1, "same words here"),
        };

        PackedContext pack = packer.Pack(hits, new ContextPackOptions(Budget: 1000));

        var item = Assert.Single(pack.Items);
        Assert.Equal("a", item.DocumentId);
        Assert.Equal(3, item.Score);
    }

    [Fact]
    public void ZeroNonFiniteScoresAndBlankTexts_AreNotContext()
    {
        var packer = new ContextPacker();
        var hits = new[]
        {
            Hit("zero", 0, "alpha beta"),
            Hit("nan", double.NaN, "gamma delta"),
            Hit("inf", double.PositiveInfinity, "epsilon zeta"),
            Hit("blank", 1, "   "),
            Hit("good", 1, "turbines spin"),
        };

        PackedContext pack = packer.Pack(hits, new ContextPackOptions(Budget: 1000));

        Assert.Equal("turbines spin", pack.Text);
        Assert.Single(pack.Items);
    }

    [Fact]
    public void ACallerMeasure_CountsInTheCallersUnit()
    {
        // LexiSharp owns no model tokenizer: a caller with a token budget passes its own
        // counter and the budget is read in that unit (here, words).
        var packer = new ContextPacker();
        var hits = new[]
        {
            Hit("a", 3, "one two three four"),
            Hit("b", 2, "five six"),
            Hit("c", 1, "seven eight nine"),
        };
        var options = new ContextPackOptions(
            Budget: 6,
            Measure: text => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);

        PackedContext pack = packer.Pack(hits, options);

        Assert.Equal(["a", "b"], pack.Items.Select(item => item.DocumentId).ToArray());
        Assert.Equal(6, pack.TotalCost);
    }

    [Fact]
    public void ASeparator_IsTheCallersJoin()
    {
        var packer = new ContextPacker();
        var hits = new[] { Hit("a", 2, "first"), Hit("b", 1, "second") };

        PackedContext pack = packer.Pack(hits, new ContextPackOptions(Budget: 100, Separator: "\n---\n"));

        Assert.Equal("first\n---\nsecond", pack.Text);
    }

    [Fact]
    public void Provenance_IsReadFromTheChunkFieldsTheChunkerStamps()
    {
        var packer = new ContextPacker();
        var fields = new Dictionary<string, string>
        {
            [TextChunk.SourceField] = "parent.md",
            [TextChunk.ChunkStartField] = "21",
            [TextChunk.ChunkLengthField] = "9",
        };
        var hits = new[]
        {
            Hit("parent.md#2", 2, "some text", fields),
            Hit("plain", 1, "other text"),
        };

        PackedContext pack = packer.Pack(hits, new ContextPackOptions(Budget: 1000));

        Assert.Equal("parent.md", pack.Items[0].SourceDocumentId);
        Assert.Equal(21, pack.Items[0].Start);
        Assert.Equal(9, pack.Items[0].Length);
        Assert.Equal("plain", pack.Items[1].SourceDocumentId);
        Assert.Null(pack.Items[1].Start);
        Assert.Null(pack.Items[1].Length);
    }

    [Fact]
    public void MalformedProvenanceFields_YieldNoSpanRatherThanThrowing()
    {
        var packer = new ContextPacker();
        var fields = new Dictionary<string, string>
        {
            [TextChunk.SourceField] = "parent.md",
            [TextChunk.ChunkStartField] = "soon",
            [TextChunk.ChunkLengthField] = "9",
        };

        PackedContext pack = packer.Pack(
            [Hit("parent.md#0", 1, "some text", fields)],
            new ContextPackOptions(Budget: 1000));

        Assert.Equal("parent.md", pack.Items[0].SourceDocumentId);
        Assert.Null(pack.Items[0].Start);
        Assert.Null(pack.Items[0].Length);
    }

    [Fact]
    public void EmptyInputAndZeroBudget_PackToNothing()
    {
        var packer = new ContextPacker();

        PackedContext empty = packer.Pack([], new ContextPackOptions(Budget: 100));
        PackedContext zero = packer.Pack([Hit("a", 1, "alpha")], new ContextPackOptions(Budget: 0));

        Assert.Equal("", empty.Text);
        Assert.Empty(empty.Items);
        Assert.Equal(0, empty.TotalCost);
        Assert.Equal("", zero.Text);
        Assert.Empty(zero.Items);
    }

    [Fact]
    public void Pack_ValidatesItsInputs()
    {
        var packer = new ContextPacker();

        Assert.Equal("context-packer", packer.Name);
        Assert.Throws<ArgumentNullException>(() => packer.Pack(null!, new ContextPackOptions(Budget: 1)));
        Assert.Throws<ArgumentNullException>(() => packer.Pack([], null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => packer.Pack([], new ContextPackOptions(Budget: -1)));
        Assert.Throws<ArgumentNullException>(() => packer.Pack([], new ContextPackOptions(Budget: 1, Separator: null!)));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            packer.Pack([Hit("a", 1, "alpha")], new ContextPackOptions(Budget: 10, Measure: _ => -1)));
        Assert.Contains("negative", exception.Message);
    }

    [Fact]
    public void Pack_DoesNotMutateOrReorderItsInput()
    {
        var packer = new ContextPacker();
        var hits = new List<SearchResult> { Hit("b", 1, "second ranked"), Hit("a", 9, "first ranked") };

        PackedContext pack = packer.Pack(hits, new ContextPackOptions(Budget: 1000));

        // Rank order is the caller's: the packer never re-ranks, so the input order stands.
        Assert.Equal(["b", "a"], hits.Select(hit => hit.DocumentId).ToArray());
        Assert.Equal(["b", "a"], pack.Items.Select(item => item.DocumentId).ToArray());
    }

    [Fact]
    public void EndToEnd_LoadChunkSearchPack_PreservesTheSourceSpan()
    {
        const string body = "Alpha pumps spin fast. The turbines fail when valves stick. Repairs took a week.";
        var document = new LoadedDocument("manual.md", body);
        var chunks = DocumentChunking.ToSearchDocuments(document, new SentenceTextChunker(maxCharacters: 40));

        var engine = new RankedTextSearchEngine(new InMemoryTextIndex(), new Bm25Scorer());
        engine.Index(chunks);

        var hits = engine.Search("turbines valves");
        PackedContext pack = new ContextPacker().Pack(hits, new ContextPackOptions(Budget: 1000));
        var item = Assert.Single(pack.Items);

        Assert.Equal("manual.md", item.SourceDocumentId);
        Assert.NotNull(item.Start);
        Assert.NotNull(item.Length);
        Assert.Equal(body.Substring(item.Start!.Value, item.Length!.Value), item.Text);
        Assert.Contains("turbines", item.Text);
    }
}
