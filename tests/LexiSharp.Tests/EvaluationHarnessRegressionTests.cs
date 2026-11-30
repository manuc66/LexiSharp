using LexiSharp.Core;
using LexiSharp.Eval;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using Xunit;
using EvalProgram = LexiSharp.Eval.Program;
using EvalReranker = LexiSharp.Eval.IReranker;

namespace LexiSharp.Tests;

/// <summary>Evaluation argument errors and rerank-cache arithmetic fail visibly, not silently.</summary>
[Collection("segment-cli")]
public sealed class EvaluationHarnessRegressionTests
{
    [Fact]
    public async Task InvalidEvalArgumentsAndShallowMetricDepthReturnUsageErrors()
    {
        (int exit, string output) = await RegressionTestSupport.CaptureAsync(() => EvalProgram.Main(["--top-k", "nope"]));
        Assert.Equal(2, exit);
        Assert.Contains("--top-k", output, StringComparison.Ordinal);

        (exit, output) = await RegressionTestSupport.CaptureAsync(() => EvalProgram.Main(["--top-k", "1"]));
        Assert.Equal(2, exit);
        Assert.Contains("at least 10", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", output, StringComparison.Ordinal);

        var corpus = new BeirCorpus
        {
            Name = "test",
            Documents = [new BeirDocument("doc", "", "body text")],
            Queries = [new BeirQuery("q", "body text")],
            TestRelevance = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal)
            {
                ["q"] = new Dictionary<string, double>(StringComparer.Ordinal) { ["doc"] = 1 },
            },
        };
        var index = new InMemoryTextIndex();
        index.Index(Evaluation.BuildDocuments(corpus));

        Assert.Throws<ArgumentOutOfRangeException>(() => Evaluation.Run(
            corpus, index, topK: 1, limit: null, Tokenizer.Default, tuned: false));
    }

    [Fact]
    public void CachedRerankerSkipsNonFiniteScoresAndRefusesToWriteThem()
    {
        string path = Path.Combine(Path.GetTempPath(), "lexisharp-rerank-finite-" + Guid.NewGuid().ToString("N") + ".tsv");
        IReadOnlyList<SearchDocument> candidates =
        [
            new SearchDocument("a", "first"),
            new SearchDocument("b", "second"),
            new SearchDocument("c", "third"),
        ];

        try
        {
            using (var first = new CachedReranker(new ConstantReranker(0.5f), path))
                first.Rerank("query", candidates);

            string[] lines = File.ReadAllLines(path);
            string[] invalid = ["NaN", "Infinity", "-Infinity"];

            for (int i = 0; i < lines.Length; i++)
            {
                string[] parts = lines[i].Split('\t');
                parts[2] = invalid[i];
                lines[i] = string.Join('\t', parts);
            }

            File.WriteAllLines(path, lines);
            var inner = new ConstantReranker(0.5f);
            using var reloaded = new CachedReranker(inner, path);
            IReadOnlyList<(string DocumentId, float Score)> results = reloaded.Rerank("query", candidates);

            Assert.Equal(3, reloaded.Unreadable);
            Assert.Equal(0, reloaded.Loaded);
            Assert.Equal(3, reloaded.Computed);
            Assert.All(results, result => Assert.True(float.IsFinite(result.Score)));

            using var rejecting = new CachedReranker(new NonFiniteReranker(), path + ".new");
            Assert.Throws<InvalidOperationException>(() => rejecting.Rerank("query", candidates));
            Assert.Empty(File.ReadAllLines(path + ".new"));
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".new");
        }
    }

    private sealed class ConstantReranker(float score) : EvalReranker
    {
        public IReadOnlyList<(string DocumentId, float Score)> Rerank(
            string query, IReadOnlyList<SearchDocument> candidates) =>
            candidates.Select(candidate => (candidate.Id, score)).ToArray();
    }

    private sealed class NonFiniteReranker : EvalReranker
    {
        public IReadOnlyList<(string DocumentId, float Score)> Rerank(
            string query, IReadOnlyList<SearchDocument> candidates) =>
            candidates.Select(candidate => (candidate.Id, Score: float.NaN)).ToArray();
    }
}
