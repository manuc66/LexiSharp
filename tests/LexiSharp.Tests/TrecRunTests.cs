using LexiSharp.Benchmarking;
using Xunit;

namespace LexiSharp.Tests;

public sealed class TrecRunTests
{
    [Fact]
    public void ParseAndFormat_RoundTripTheSixColumnFormat()
    {
        const string text =
            "q1 Q0 doc-a 1 12.5 LexiSharp\n"
            + "q1 Q0 doc-b 2 3.25 OtherSystem\n"
            + "q2 Q0 doc-c 1 0.5\n";

        TrecRun run = TrecRun.Parse(text);

        Assert.Equal(3, run.Entries.Count);
        Assert.Equal(new[] { "q1", "q2" }, run.QueryIds.ToArray());

        Assert.Equal(new TrecRunEntry("q1", "doc-a", 1, 12.5, "LexiSharp"), run.Entries[0]);
        Assert.Equal(new TrecRunEntry("q1", "doc-b", 2, 3.25, "OtherSystem"), run.Entries[1]);
        Assert.Equal(new TrecRunEntry("q2", "doc-c", 1, 0.5, string.Empty), run.Entries[2]);

        Assert.Equal(text, run.Format());
        Assert.Equal(text, TrecRun.Parse(run.Format()).Format());
    }

    [Fact]
    public void Parse_AcceptsWhitespaceCommentsAndTabs()
    {
        const string text =
            "# a comment\n"
            + "\n"
            + "  q1\tQ0\tdoc-a   1\t  2.5  Experiment  \n"
            + "q2 Q0 doc-b 10 -1e-3\n";

        TrecRun run = TrecRun.Parse(text);

        Assert.Equal(2, run.Entries.Count);
        Assert.Equal(new TrecRunEntry("q1", "doc-a", 1, 2.5, "Experiment"), run.Entries[0]);
        Assert.Equal(new TrecRunEntry("q2", "doc-b", 10, -0.001, string.Empty), run.Entries[1]);
    }

    [Theory]
    [InlineData("q1 Q0 doc 1")]
    [InlineData("q1 Q0 doc 1 2.0 tag extra")]
    [InlineData("q1 Q0 doc one 2.0")]
    [InlineData("q1 Q0 doc 1 2,5")]
    [InlineData("q1 Q0 doc 1 NaN")]
    [InlineData("q1 Q0 doc 1 Infinity")]
    public void Parse_RejectsMalformedLines(string line)
    {
        FormatException exception = Assert.Throws<FormatException>(() => TrecRun.Parse(line));
        Assert.Contains("Line 1", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadAndWrite_UseTheFileAsText()
    {
        using var temp = TempDirectory.Create();
        string path = Path.Combine(temp.Path, "run.trec");
        var original = new TrecRun(
        [
            new TrecRunEntry("q1", "a", 1, 4.0, "tag"),
            new TrecRunEntry("q1", "b", 2, 1.5, "tag"),
        ]);

        original.Write(path);
        TrecRun loaded = TrecRun.Read(path);

        Assert.Equal(original.Format(), loaded.Format());
        Assert.Equal(original.Entries, loaded.Entries);
    }

    [Fact]
    public void RankingFor_IgnoresTheRankColumnAndBreaksTiesLikeTrecEval()
    {
        // The rank column says a before b, but both score 2.0: trec_eval sorts by score then by
        // document id descending, so the reader's ranking is b, a, c.
        var run = new TrecRun(
        [
            new TrecRunEntry("q", "a", 1, 2.0),
            new TrecRunEntry("q", "c", 2, 1.0),
            new TrecRunEntry("q", "b", 3, 2.0),
        ]);

        Assert.Equal(new[] { "b", "a", "c" }, run.RankingFor("q").Select(entry => entry.DocumentId).ToArray());
        Assert.Empty(run.RankingFor("missing"));
    }

    [Fact]
    public void RankingFor_KeepsHighestScoreWhenADocumentIsRepeated()
    {
        var run = new TrecRun(
        [
            new TrecRunEntry("q", "a", 1, 1.0),
            new TrecRunEntry("q", "b", 2, 3.0),
            new TrecRunEntry("q", "a", 3, 5.0),
        ]);

        IReadOnlyList<TrecRunEntry> ranking = run.RankingFor("q");

        Assert.Equal(new[] { "a", "b" }, ranking.Select(entry => entry.DocumentId).ToArray());
        Assert.Equal(5.0, ranking[0].Score);
    }
}
