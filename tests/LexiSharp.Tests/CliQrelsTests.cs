using System.Reflection;
using System.Text.Json;
using LexiSharp.Benchmarking;
using Xunit;
using CliProgram = LexiSharp.Cli.Program;

namespace LexiSharp.Tests;

public sealed class CliQrelsTests
{
    [Fact]
    public void ExplicitZeroGradeDoesNotBecomeRelevant()
    {
        using var temp = TempDirectory.Create();
        string queriesPath = Path.Combine(temp.Path, "queries.json");
        string qrelsPath = Path.Combine(temp.Path, "qrels.tsv");
        File.WriteAllText(queriesPath, """{"q1":"alpha"}""");
        File.WriteAllText(qrelsPath, "q1\ta.txt\t0\n");

        IReadOnlyList<BenchmarkQuery> queries = LoadQueries(queriesPath, qrelsPath);

        Assert.Empty(queries[0].RelevantDocumentIds);
        Assert.Empty(queries[0].GradedRelevance);
    }

    [Fact]
    public void StandardTrecQrels_AcceptIterationAndNegativeGrades()
    {
        using var temp = TempDirectory.Create();
        string queriesPath = Path.Combine(temp.Path, "queries.json");
        string qrelsPath = Path.Combine(temp.Path, "qrels.txt");
        File.WriteAllText(queriesPath, """{"q1":"alpha","q2":"beta","q3":"gamma"}""");
        File.WriteAllText(
            qrelsPath,
            "q1 4.5   d1 2\n"
            + "q1 5 d2 0\n"
            + "q1 1 d3 -1\n"
            + "q2\t0\td4\t1\n"
            + "q3\td5\t2\n");

        IReadOnlyList<BenchmarkQuery> queries = LoadQueries(queriesPath, qrelsPath);

        // The iteration column is ignored, a negative judgment is non-relevant (not an error), and
        // the CLI's own TSV form still works beside the four-column TREC form.
        Assert.Equal(new[] { "d1" }, queries[0].RelevantDocumentIds.ToArray());
        Assert.Equal(2, queries[0].GradedRelevance["d1"]);
        Assert.Equal(new[] { "d4" }, queries[1].RelevantDocumentIds.ToArray());
        Assert.Equal(1, queries[1].GradedRelevance["d4"]);
        Assert.Equal(new[] { "d5" }, queries[2].RelevantDocumentIds.ToArray());
        Assert.Equal(2, queries[2].GradedRelevance["d5"]);
    }

    [Fact]
    public void ScoreRun_AcceptsStandardTrecQrels_AndNegativeGradeIsNotRelevant()
    {
        using var temp = TempDirectory.Create();
        string queriesPath = Path.Combine(temp.Path, "queries.tsv");
        string qrelsPath = Path.Combine(temp.Path, "qrels.txt");
        string runPath = Path.Combine(temp.Path, "run.trec");
        string jsonPath = Path.Combine(temp.Path, "result.json");

        File.WriteAllText(queriesPath, "q1\talpha\n");
        File.WriteAllText(qrelsPath, "q1 4.5   d1 2\nq1 5 d2 -1\n");
        File.WriteAllText(runPath, "q1 Q0 d2 1 2.0 test\nq1 Q0 d1 2 1.0 test\n");

        (int exit, string output) = RegressionTestSupport.Capture(() => CliProgram.Main(
        [
            "score-run", runPath, "--queries", queriesPath, "--qrels", qrelsPath,
            "--top-k", "2", "--ndcg-gain", "linear", "--json", jsonPath,
        ]));

        Assert.Equal(0, exit);
        Assert.Contains("nDCG@2", output, StringComparison.Ordinal);

        using JsonDocument result = JsonDocument.Parse(File.ReadAllText(jsonPath));
        // d2 is ranked first but its -1 judgment is non-relevant; d1 (grade 2) at rank 2 gives
        // nDCG@2 = 1/log2(3), not 1.
        Assert.Equal(1 / Math.Log2(3), result.RootElement.GetProperty("ndcgAtK").GetDouble(), 12);
        Assert.Equal(1, result.RootElement.GetProperty("judgedQueries").GetInt32());
    }

    [Fact]
    public void ScoreRun_RejectsMalformedTrecGrade()
    {
        using var temp = TempDirectory.Create();
        string queriesPath = Path.Combine(temp.Path, "queries.tsv");
        string qrelsPath = Path.Combine(temp.Path, "qrels.txt");
        string runPath = Path.Combine(temp.Path, "run.trec");

        File.WriteAllText(queriesPath, "q1\talpha\n");
        File.WriteAllText(qrelsPath, "q1 0 d1 not-a-grade\n");
        File.WriteAllText(runPath, "q1 Q0 d1 1 1.0 test\n");

        (int exit, string output) = RegressionTestSupport.Capture(() => CliProgram.Main(
            ["score-run", runPath, "--queries", queriesPath, "--qrels", qrelsPath]));

        Assert.Equal(2, exit);
        Assert.Contains("Qrel grade", output, StringComparison.Ordinal);
    }

    private static IReadOnlyList<BenchmarkQuery> LoadQueries(string queriesPath, string qrelsPath)
    {
        MethodInfo load = typeof(CliProgram).GetMethod("LoadQueries", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IReadOnlyList<BenchmarkQuery>)load.Invoke(null, [queriesPath, qrelsPath, null])!;
    }
}
