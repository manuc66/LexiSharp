using LexiSharp.Core;
using LexiSharp.Demo;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.BugRepro;

public sealed class DemoAndCliCorrectnessReproductionTests
{
    [Fact]
    public void P1_15_DemoExplanationMustUseClickedLaneScore()
    {
        DemoCorpusSet corpus = new("demo", "Demo",
        [
            new SearchDocument("d1", "alpha beta", Category: "A"),
            new SearchDocument("d2", "alpha gamma", Category: "A"),
            new SearchDocument("d3", "delta epsilon", Category: "B"),
        ], ["alpha"]);
        var service = new DemoSearchService(corpus, WordSegmentation.Flat);

        HitResult hit = service.Compare("alpha", 10).Lanes.Single(lane => lane.Key == "segment").Hits[0];
        ExplanationDto explanation = service.Explain("alpha", "segment", hit.Id)!;

        Assert.Equal(hit.Score, explanation.Total, 12);
    }

    [Fact]
    public void P1_17_DemoOnlineEvaluationMustExcludeWarmupFromStream()
    {
        DemoCorpusSet corpus = new("demo", "Demo",
            Enumerable.Range(0, 6).Select(i => new SearchDocument("d" + i, "token" + i, Category: i % 2 == 0 ? "A" : "B")).ToArray(),
            ["token0"]);
        var service = new DemoClassificationService(corpus, WordSegmentation.Flat);

        OnlineEvalDto report = service.OnlineEvaluate();

        Assert.Equal(corpus.Documents.Count - 5, report.Documents);
    }

    [Fact]
    public void P1_19_InvalidCliArgumentMustReturnNormally()
    {
        TextWriter original = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            int code = LexiSharp.Cli.Program.Main([
                "benchmark", ".", "--queries", "queries.json", "--qrels", "qrels.tsv", "--top-k", "nope"
            ]);
            Assert.True(code is 1 or 2, $"expected a normal usage error, got {code}: {output}");
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    [Fact]
    public async Task P1_19b_InvalidEvalArgumentMustReturnNormally()
    {
        TextWriter original = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            int code = await LexiSharp.Eval.Program.Main(["--top-k", "nope"]);
            Assert.True(code is 1 or 2, $"expected a normal usage error, got {code}: {output}");
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    [Fact]
    public void P1_19c_UnsafeSearchPathMustReturnNormally()
    {
        TextWriter original = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            int code = LexiSharp.Cli.Program.Main(["search", "../outside", "--query", "alpha"]);
            Assert.True(code is 1 or 2, $"expected a normal usage error, got {code}: {output}");
        }
        finally
        {
            Console.SetOut(original);
        }
    }
}
