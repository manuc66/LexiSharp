using System.Diagnostics;
using LexiSharp.Benchmarks;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>Small-corpus benchmark arithmetic and temporary tool directories are exercised cheaply.</summary>
[Collection("segment-cli")]
public sealed class BenchmarkToolRegressionTests
{
    [Fact]
    public void QuantizationRecallUsesTheActualDepthOfASmallCorpus()
    {
        string[][] exact = [["a", "b", "c", "d", "e"], ["a", "b", "c", "d", "e"]];
        string[][] quantized = [["a", "b", "c", "d", "e"], ["a", "b", "c", "d", "x"]];

        Assert.Equal(0.9, QuantizationLane.ComputeRecall(exact, quantized, corpusSize: 5), 12);
    }

    [Fact]
    public void ProfileHostRemovesEachUniqueTemporaryDirectory()
    {
        string directory = ProfileHost.RunIteration(0, [new SearchDocument("doc", "body text")]);

        Assert.False(Directory.Exists(directory));
    }

    [SkippableFact]
    public void SpladeEncoderRejectsNegativeTopKBeforeLoadingTheModel()
    {
        string? python = RegressionTestSupport.FindPython();
        Skip.IfNot(python is not null, "python3/python is not installed");

        string root = RegressionTestSupport.RepositoryRoot();
        string script = Path.Combine(root, "bench", "LexiSharp.Eval", "sparse", "encode_splade.py");
        string output = Path.Combine(Path.GetTempPath(), "lexisharp-splade-negative-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo(python!)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(script);
        start.ArgumentList.Add("--model-dir");
        start.ArgumentList.Add("/nonexistent");
        start.ArgumentList.Add("--corpus");
        start.ArgumentList.Add("/nonexistent/corpus.jsonl");
        start.ArgumentList.Add("--queries");
        start.ArgumentList.Add("/nonexistent/queries.jsonl");
        start.ArgumentList.Add("--out");
        start.ArgumentList.Add(output);
        start.ArgumentList.Add("--name");
        start.ArgumentList.Add("test");
        start.ArgumentList.Add("--top-k");
        start.ArgumentList.Add("-1");

        try
        {
            using var process = Process.Start(start)!;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(30_000), "encode_splade.py did not reject its arguments promptly");
            Task.WaitAll(stdout, stderr);
            string error = stderr.Result;

            Assert.Equal(2, process.ExitCode);
            Assert.Contains("--top-k", error, StringComparison.Ordinal);
            Assert.Contains("non-negative", error, StringComparison.Ordinal);
            Assert.DoesNotContain("Traceback", error, StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            if (Directory.Exists(output))
                Directory.Delete(output, recursive: true);
        }
    }
}
