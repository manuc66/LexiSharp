using System.Text.Json;
using LexiSharp.Benchmarking;
using Xunit;
using CliProgram = LexiSharp.Cli.Program;
using EvalProgram = LexiSharp.Eval.Program;

namespace LexiSharp.Tests;

[Collection("segment-cli")]
public sealed class TrecRunCliEvalTests
{
    [Fact]
    public void CliBenchmark_RunExport_RoundTripsThroughScoreRun()
    {
        using var temp = TempDirectory.Create();
        string corpus = Path.Combine(temp.Path, "corpus");
        Directory.CreateDirectory(corpus);
        File.WriteAllText(Path.Combine(corpus, "a.md"), "alpha beta gamma");
        // Deliberately shorter than a.md so the beta query ranks b.md above the tied alternative:
        // the engine and the TREC reader break an exact score tie in opposite directions.
        File.WriteAllText(Path.Combine(corpus, "b.md"), "beta delta");
        File.WriteAllText(Path.Combine(corpus, "c.md"), "unrelated text entirely");

        string queries = Path.Combine(temp.Path, "queries.json");
        string qrels = Path.Combine(temp.Path, "qrels.tsv");
        string runPath = Path.Combine(temp.Path, "run.trec");
        string jsonPath = Path.Combine(temp.Path, "benchmark.json");
        string scoreJsonPath = Path.Combine(temp.Path, "score.json");

        File.WriteAllText(queries, """{"q1":"alpha","q2":"beta"}""");
        File.WriteAllText(qrels, "q1\ta.md\t1\nq2\tb.md\t1\nq2\tc.md\t1\n");

        (int exit, string output) = RegressionTestSupport.Capture(() => CliProgram.Main(
        [
            "benchmark", corpus, "--queries", queries, "--qrels", qrels,
            "--configs", "bm25", "--top-k", "5", "--run", runPath, "--json", jsonPath,
        ]));

        Assert.Equal(0, exit);
        Assert.Contains("Run file written", output, StringComparison.Ordinal);
        Assert.True(File.Exists(runPath));

        TrecRun run = TrecRun.Read(runPath);
        Assert.NotEmpty(run.Entries);
        Assert.Equal(new[] { "q1", "q2" }, run.QueryIds.OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.All(run.Entries, entry => Assert.DoesNotContain(' ', entry.Tag));

        (exit, _) = RegressionTestSupport.Capture(() => CliProgram.Main(
        [
            "score-run", runPath, "--queries", queries, "--qrels", qrels,
            "--top-k", "5", "--json", scoreJsonPath,
        ]));

        Assert.Equal(0, exit);

        using JsonDocument benchmarkJson = JsonDocument.Parse(File.ReadAllText(jsonPath));
        using JsonDocument scoreJson = JsonDocument.Parse(File.ReadAllText(scoreJsonPath));
        double benchmarkNdcg = benchmarkJson.RootElement
            .GetProperty("configs")[0].GetProperty("ndcgAtK").GetDouble();
        double scoreNdcg = scoreJson.RootElement.GetProperty("ndcgAtK").GetDouble();
        Assert.Equal(benchmarkNdcg, scoreNdcg, 10);
    }

    [Fact]
    public void CliBenchmark_RunExport_RefusesMultipleConfigurations()
    {
        using var temp = TempDirectory.Create();
        string corpus = Path.Combine(temp.Path, "corpus");
        Directory.CreateDirectory(corpus);
        File.WriteAllText(Path.Combine(corpus, "a.md"), "alpha beta");
        string queries = Path.Combine(temp.Path, "queries.json");
        string qrels = Path.Combine(temp.Path, "qrels.tsv");
        File.WriteAllText(queries, """{"q1":"alpha"}""");
        File.WriteAllText(qrels, "q1\ta.md\t1\n");

        (int exit, string output) = RegressionTestSupport.Capture(() => CliProgram.Main(
        [
            "benchmark", corpus, "--queries", queries, "--qrels", qrels,
            "--configs", "bm25,tfidf", "--run", Path.Combine(temp.Path, "run.trec"),
        ]));

        Assert.Equal(2, exit);
        Assert.Contains("exactly one", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EvalScoreRun_ScoresAgainstTheDatasetWithoutAnIndex()
    {
        using var temp = TempDirectory.Create();
        string root = Path.Combine(temp.Path, "nfcorpus");
        Directory.CreateDirectory(Path.Combine(root, "qrels"));
        File.WriteAllText(
            Path.Combine(root, "corpus.jsonl"),
            """{"_id":"d1","title":"","text":"alpha beta"}""" + "\n"
            + """{"_id":"d2","title":"","text":"beta gamma"}""" + "\n");
        File.WriteAllText(
            Path.Combine(root, "queries.jsonl"),
            """{"_id":"q1","text":"alpha"}""" + "\n"
            + """{"_id":"q2","text":"beta"}""" + "\n");
        File.WriteAllText(
            Path.Combine(root, "qrels", "test.tsv"),
            "query-id\tcorpus-id\tscore\nq1\td1\t1\nq2\td2\t1\n");

        string runPath = Path.Combine(temp.Path, "external.trec");
        File.WriteAllText(
            runPath,
            "q1 Q0 d1 2 5.0 external\n"
            + "q1 Q0 d2 1 1.0 external\n"
            + "q2 Q0 d1 2 2.0 external\n"
            + "q2 Q0 d2 1 3.0 external\n");

        (int exit, string output) = await RegressionTestSupport.CaptureAsync(() => EvalProgram.Main(
            ["--data", temp.Path, "--dataset", "nfcorpus", "--score-run", runPath, "--ndcg-gain", "linear"]));

        Assert.Equal(0, exit);
        Assert.Contains("External run:", output, StringComparison.Ordinal);
        Assert.Contains("external.trec", output, StringComparison.Ordinal);
        Assert.Contains("Tie-aware nDCG@10:", output, StringComparison.Ordinal);
        // q1's relevant document is at rank 1, q2's at rank 1: every mean is 1.
        Assert.Matches(@"1\.000\s+\|\s+1\.000\s+\|\s+1\.000\s+\|\s+1\.000", output);
    }

    [Fact]
    public async Task EvalScoreRun_AppliesExcludeQueryDocumentBeforeMeasuring()
    {
        using var temp = TempDirectory.Create();
        string root = Path.Combine(temp.Path, "nfcorpus");
        Directory.CreateDirectory(Path.Combine(root, "qrels"));
        File.WriteAllText(
            Path.Combine(root, "corpus.jsonl"),
            """{"_id":"q1","title":"","text":"alpha"}""" + "\n"
            + """{"_id":"d2","title":"","text":"beta"}""" + "\n");
        File.WriteAllText(
            Path.Combine(root, "queries.jsonl"),
            """{"_id":"q1","text":"alpha"}""" + "\n");
        File.WriteAllText(
            Path.Combine(root, "qrels", "test.tsv"),
            "query-id\tcorpus-id\tscore\nq1\td2\t1\n");

        string runPath = Path.Combine(temp.Path, "run.trec");
        // Without exclusion q1's own document is the (non-relevant) rank 1 and d2 sits at rank 2;
        // with exclusion q1 is removed and the relevant d2 becomes rank 1, so every mean is 1.
        File.WriteAllText(
            runPath,
            "q1 Q0 q1 1 9.0 external\n"
            + "q1 Q0 d2 2 1.0 external\n");

        (int exit, string output) = await RegressionTestSupport.CaptureAsync(() => EvalProgram.Main(
            [
                "--data", temp.Path, "--dataset", "nfcorpus", "--score-run", runPath,
                "--exclude-query-doc", "--ndcg-gain", "linear",
            ]));

        Assert.Equal(0, exit);
        Assert.Matches(@"1\.000\s+\|\s+1\.000\s+\|\s+1\.000\s+\|\s+1\.000", output);
    }

    [Fact]
    public async Task EvalScoreRun_RefusesNoMatchingQueriesAndInertLanes()
    {
        using var temp = TempDirectory.Create();
        string root = Path.Combine(temp.Path, "nfcorpus");
        Directory.CreateDirectory(Path.Combine(root, "qrels"));
        File.WriteAllText(
            Path.Combine(root, "corpus.jsonl"),
            """{"_id":"d1","title":"","text":"alpha"}""" + "\n");
        File.WriteAllText(
            Path.Combine(root, "queries.jsonl"),
            """{"_id":"q1","text":"alpha"}""" + "\n");
        File.WriteAllText(
            Path.Combine(root, "qrels", "test.tsv"),
            "query-id\tcorpus-id\tscore\nq1\td1\t1\n");
        string runPath = Path.Combine(temp.Path, "run.trec");
        File.WriteAllText(runPath, "other-query Q0 d1 1 1.0 external\n");

        (int exit, string output) = await RegressionTestSupport.CaptureAsync(() => EvalProgram.Main(
            ["--data", temp.Path, "--dataset", "nfcorpus", "--score-run", runPath]));
        Assert.Equal(2, exit);
        Assert.Contains("no query id in common", output, StringComparison.Ordinal);

        (exit, output) = await RegressionTestSupport.CaptureAsync(() => EvalProgram.Main(
            ["--data", temp.Path, "--dataset", "nfcorpus", "--score-run", runPath, "--dense"]));
        Assert.Equal(2, exit);
        Assert.Contains("--dense", output, StringComparison.Ordinal);

        (exit, output) = await RegressionTestSupport.CaptureAsync(() => EvalProgram.Main(
            ["--data", temp.Path, "--dataset", "all", "--score-run", runPath]));
        Assert.Equal(2, exit);
        Assert.Contains("one corpus at a time", output, StringComparison.Ordinal);
    }
}
