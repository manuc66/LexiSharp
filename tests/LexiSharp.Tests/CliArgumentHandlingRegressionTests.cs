using Xunit;
using CliProgram = LexiSharp.Cli.Program;

namespace LexiSharp.Tests;

/// <summary>Invalid CLI arguments produce a usage diagnostic and exit code 2, including dispatch paths.</summary>
[Collection("segment-cli")]
public sealed class CliArgumentHandlingRegressionTests
{
    [Fact]
    public void InvalidCliArgumentsReturnUsageErrorsInsteadOfThrowing()
    {
        (int exit, string output) = RegressionTestSupport.Capture(() => CliProgram.Main(
            ["benchmark", "corpus", "--queries", "queries", "--qrels", "qrels", "--top-k", "nope"]));
        Assert.Equal(2, exit);
        Assert.Contains("--top-k", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() => CliProgram.Main(["search", "--query", "x", "--top-k", "nope"]));
        Assert.Equal(2, exit);
        Assert.Contains("--top-k", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() => CliProgram.Main(["search", "../escape", "--query", "x"]));
        Assert.Equal(2, exit);
        Assert.Contains("Path must not contain", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() => CliProgram.Main(
            ["segment", "search", "store", "--query", "x", "--top-k", "-1"]));
        Assert.Equal(2, exit);
        Assert.Contains("positive integer", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", output, StringComparison.Ordinal);
    }
}
