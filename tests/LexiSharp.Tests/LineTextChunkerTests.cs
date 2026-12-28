using LexiSharp.Sources;
using Xunit;

namespace LexiSharp.Tests;

public sealed class LineTextChunkerTests
{
    [Fact]
    public void GroupsWholeLinesUpToBudgetAndPreservesVerbatimSpans()
    {
        const string text = "aa\nbb\ncc\n";
        var chunker = new LineTextChunker(budget: 6);

        IReadOnlyList<LexiSharp.Core.TextChunk> chunks = chunker.Chunk("code.cs", text);

        Assert.Equal(2, chunks.Count);
        Assert.Equal("aa\nbb\n", chunks[0].Text);
        Assert.Equal(0, chunks[0].Start);
        Assert.Equal(6, chunks[0].Length);
        Assert.Equal("cc\n", chunks[1].Text);
        Assert.Equal(6, chunks[1].Start);
        Assert.Equal(3, chunks[1].Length);
        Assert.All(chunks, chunk =>
        {
            Assert.Equal("code.cs", chunk.DocumentId);
            Assert.Equal(text.Substring(chunk.Start, chunk.Length), chunk.Text);
        });
    }

    [Fact]
    public void KeepsLinesTogetherWhenTheyFitTheBudget()
    {
        const string text = "line one\nline two\nline three\n";

        IReadOnlyList<LexiSharp.Core.TextChunk> chunks = new LineTextChunker(budget: 1200).Chunk("notes.txt", text);

        Assert.Single(chunks);
        Assert.Equal(text, chunks[0].Text);
        Assert.Equal(text.Length, chunks[0].Length);
    }

    [Fact]
    public void SplitsAnOverlongLineWithoutSplittingSurrogatePairs()
    {
        string text = "abc" + "\U0001F600" + "def"; // 3 + 2 UTF-16 code units + 3, pair straddles a 4-char cut

        IReadOnlyList<LexiSharp.Core.TextChunk> chunks = new LineTextChunker(budget: 4).Chunk("code.cs", text);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk =>
        {
            Assert.True(chunk.Text.Length <= 4, $"chunk length {chunk.Text.Length}");
            Assert.False(char.IsLowSurrogate(chunk.Text[0]));
            Assert.Equal(text.Substring(chunk.Start, chunk.Length), chunk.Text);
        });
        Assert.Equal(text, string.Concat(chunks.Select(chunk => chunk.Text)));
        Assert.Equal(text.Length, chunks.Sum(chunk => chunk.Length));
    }

    [Fact]
    public void EmptyTextProducesNoChunks()
    {
        Assert.Empty(new LineTextChunker().Chunk("empty.cs", string.Empty));
    }

    [Fact]
    public void RejectsNonPositiveBudget()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LineTextChunker(budget: 0));
    }
}
