using System.Reflection;
using LexiSharp.Benchmarking;
using Xunit;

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

        MethodInfo load = typeof(LexiSharp.Cli.Program).GetMethod("LoadQueries", BindingFlags.NonPublic | BindingFlags.Static)!;
        var queries = (IReadOnlyList<BenchmarkQuery>)load.Invoke(null, [queriesPath, qrelsPath, null])!;

        Assert.Empty(queries[0].RelevantDocumentIds);
        Assert.Empty(queries[0].GradedRelevance);
    }
}
