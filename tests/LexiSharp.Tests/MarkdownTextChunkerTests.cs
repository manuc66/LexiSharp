using LexiSharp.Core;
using LexiSharp.Sources;
using Xunit;

namespace LexiSharp.Tests;

public class MarkdownTextChunkerTests
{
    [Fact]
    public void HeadingsAreHardBoundaries_EvenWhenEverythingWouldFitOneChunk()
    {
        const string text = "# Title\nAlpha one. Alpha two.\n\n## Next section\nBeta one. Beta two.";
        var chunker = new MarkdownTextChunker(new SentenceTextChunker(budget: 1000));

        var chunks = chunker.Chunk("doc", text);

        Assert.Equal(2, chunks.Count);
        Assert.StartsWith("# Title", chunks[0].Text);
        Assert.StartsWith("## Next section", chunks[1].Text);
        Assert.Equal([0, 1], chunks.Select(c => c.Index).ToArray());
    }

    [Fact]
    public void SpansStayVerbatimSlicesOfTheWholeDocument()
    {
        const string text = "# Title\nAlpha one here. Alpha two follows.\n\n## Next\nBeta one here. Beta two follows.";
        var chunker = new MarkdownTextChunker(new SentenceTextChunker(budget: 25));

        foreach (var chunk in chunker.Chunk("doc", text))
            Assert.Equal(text.Substring(chunk.Start, chunk.Length), chunk.Text);
    }

    [Fact]
    public void AHeadingLineInsideAFence_IsNotASection()
    {
        const string text = "# Title\nAlpha one here.\n\n```\n# not a heading\n```\n\nBeta two here.";
        var chunker = new MarkdownTextChunker(new SentenceTextChunker(budget: 1000));

        var chunks = chunker.Chunk("doc", text);

        // One section (paragraphs still chunk separately inside it): the fenced line is
        // content, not a boundary, so no chunk is the fenced heading alone.
        Assert.Equal(3, chunks.Count);
        Assert.Contains(chunks, chunk => chunk.Text.Contains("# not a heading"));
        Assert.DoesNotContain(chunks, chunk => chunk.Text.StartsWith("# not a heading", StringComparison.Ordinal));
    }

    [Fact]
    public void PreambleBeforeTheFirstHeading_IsItsOwnSection()
    {
        const string text = "Intro sentence here.\n\n# Title\nAlpha one here.";
        var chunker = new MarkdownTextChunker(new SentenceTextChunker(budget: 1000));

        var chunks = chunker.Chunk("doc", text);

        Assert.Equal(2, chunks.Count);
        Assert.Equal("Intro sentence here.", chunks[0].Text);
        Assert.StartsWith("# Title", chunks[1].Text);
    }

    [Fact]
    public void BlankTextProducesNoChunks_AndNameDelegatesToTheInnerChunker()
    {
        var chunker = new MarkdownTextChunker(new SentenceTextChunker(budget: 42));

        Assert.Empty(chunker.Chunk("doc", ""));
        Assert.Empty(chunker.Chunk("doc", "  \n\n "));
        Assert.Equal("markdown(sentence-chunks(42))", chunker.Name);
        Assert.Equal("markdown(sentence-chunks(1200))", new MarkdownTextChunker().Name);
        Assert.Throws<ArgumentNullException>(() => chunker.Chunk(null!, "x"));
        Assert.Throws<ArgumentNullException>(() => chunker.Chunk("doc", null!));
    }

    [Fact]
    public void DeepHeadingsCount_AndHashRunsNeedASpace()
    {
        const string text = "# Top\nAlpha one here.\n\n###### Deep\nBeta one here.\n\n####### seven hashes\nGamma one here.";
        var chunker = new MarkdownTextChunker(new SentenceTextChunker(budget: 1000));

        var chunks = chunker.Chunk("doc", text);

        // # and ###### open sections; seven hashes is an ordinary line (its own paragraph
        // inside the deep section, hence a third chunk there).
        Assert.Equal(3, chunks.Count);
        Assert.StartsWith("###### Deep", chunks[1].Text);
        Assert.Contains("####### seven hashes", chunks[2].Text);
    }

    [Fact]
    public void ChunkingALoadedMarkdownDocument_SectionsBecomeSeparateChunks()
    {
        var document = MarkdownLoader.Parse(
            "---\ntitle: Guide\n---\n# Install\nRun the setup wizard first. Then restart the service.\n\n## Upgrade\nRead the changelog before upgrading. Back up the configuration first.");

        var chunks = DocumentChunking.ToSearchDocuments(document, new MarkdownTextChunker());

        Assert.True(chunks.Count >= 2);
        Assert.All(chunks, chunk => Assert.Equal("document", chunk.Fields!["source"]));
        Assert.Contains(chunks, chunk => chunk.Text.Contains("setup wizard"));
        Assert.Contains(chunks, chunk => chunk.Text.Contains("changelog before upgrading"));
    }
}
