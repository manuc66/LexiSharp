using LexiSharp.Core;
using LexiSharp.Sources;
using Xunit;

namespace LexiSharp.Tests;

public sealed class CodeTextChunkerTests
{
    private const string CSharpSample =
        "using System;\n"
        + "namespace Demo;\n"
        + "public sealed class Calculator\n"
        + "{\n"
        + "    public int Add(int a, int b)\n"
        + "    {\n"
        + "        return a + b;\n"
        + "    }\n"
        + "\n"
        + "    public int Subtract(int a, int b)\n"
        + "    {\n"
        + "        return a - b;\n"
        + "    }\n"
        + "}\n";

    [Fact]
    public void SplitsAtDeclarationsAndKeepsVerbatimSpans()
    {
        IReadOnlyList<TextChunk> chunks = new CodeTextChunker(budget: 1200).Chunk("Calculator.cs", CSharpSample);

        Assert.True(chunks.Count >= 3);
        Assert.Contains("using System;", chunks[0].Text, StringComparison.Ordinal);
        Assert.Contains(chunks, chunk => chunk.Text.TrimStart().StartsWith("public sealed class Calculator", StringComparison.Ordinal));
        Assert.Contains(chunks, chunk => chunk.Text.TrimStart().StartsWith("public int Add", StringComparison.Ordinal));
        Assert.Contains(chunks, chunk => chunk.Text.TrimStart().StartsWith("public int Subtract", StringComparison.Ordinal));

        Assert.All(chunks, chunk =>
        {
            Assert.Equal("Calculator.cs", chunk.DocumentId);
            Assert.Equal(CSharpSample.Substring(chunk.Start, chunk.Length), chunk.Text);
            Assert.True(chunk.Text.Length <= 1200);
        });
    }

    [Fact]
    public void SplitsAnOverlongDeclarationAtLineBoundaries()
    {
        string body = string.Join("\n", Enumerable.Repeat("        total += value;", 40));
        string text = "public class Big\n{\n    public int Run()\n    {\n" + body + "\n        return total;\n    }\n}\n";

        IReadOnlyList<TextChunk> chunks = new CodeTextChunker(budget: 180).Chunk("Big.cs", text);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk =>
        {
            Assert.True(chunk.Text.Length <= 180, $"chunk was {chunk.Text.Length} chars");
            Assert.Equal(text.Substring(chunk.Start, chunk.Length), chunk.Text);
        });
        Assert.Equal(text, string.Concat(chunks.OrderBy(c => c.Start).Select(c => c.Text)));
    }

    [Fact]
    public void FallsBackToLineGroupingWhenNoDeclarationIsDetected()
    {
        const string text = "alpha\nbeta\ngamma\n";

        IReadOnlyList<TextChunk> chunks = new CodeTextChunker(budget: 11).Chunk("data.txt", text);

        Assert.Equal(2, chunks.Count);
        Assert.Equal("alpha\nbeta\n", chunks[0].Text);
        Assert.Equal("gamma\n", chunks[1].Text);
    }

    [Fact]
    public void RejectsNonPositiveBudget()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CodeTextChunker(budget: 0));
    }
}
