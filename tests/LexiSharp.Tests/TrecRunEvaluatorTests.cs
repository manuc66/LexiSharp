using LexiSharp.Benchmarking;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public sealed class TrecRunEvaluatorTests
{
    [Fact]
    public void HandChecked_RunMetrics_AreCorrect()
    {
        var run = new TrecRun(
        [
            new TrecRunEntry("q1", "x", 1, 3.0),
            new TrecRunEntry("q1", "a", 2, 2.0),
            new TrecRunEntry("q1", "d", 3, 1.0),
            new TrecRunEntry("q1", "s", 4, 0.5),
        ]);

        BenchmarkConfigResult result = TrecRunEvaluator.Evaluate(
            run,
            [
                new BenchmarkQuery("q1", "alpha", ["a", "d"]),
                new BenchmarkQuery("q2", "beta", ["a"]),
                new BenchmarkQuery("q3", "gamma", []),
            ],
            topK: 3,
            name: "external");

        Assert.Equal("external", result.Name);
        Assert.Equal(2, result.JudgedQueries);
        Assert.Equal(0, result.TotalMilliseconds);
        Assert.Equal(0, result.MillisecondsPerQuery);
        Assert.Equal(2, result.PerQuery.Count);

        // q1: page x, a, d at depth 3. a is at rank 2, d at rank 3.
        double expectedNdcg = (1 / Math.Log2(3) + 1 / Math.Log2(4)) / (1 + 1 / Math.Log2(3));
        Assert.Equal(expectedNdcg, result.PerQuery[0].Metrics.NdcgAtK, 12);
        Assert.Equal(0.5, result.PerQuery[0].Metrics.MrrAtK, 12);
        Assert.Equal(7.0 / 12.0, result.PerQuery[0].Metrics.MapAtK, 12);
        Assert.Equal(1.0, result.PerQuery[0].Metrics.RecallAtK, 12);
        Assert.Equal(2.0 / 3.0, result.PerQuery[0].Metrics.PrecisionAtK, 12);
        Assert.Equal(0.8, result.PerQuery[0].Metrics.F1AtK, 12);
        Assert.Equal(2, result.PerQuery[0].FirstRelevantRank);
        Assert.Equal(new[] { "x", "a", "d" }, result.PerQuery[0].RetrievedIds.ToArray());
        Assert.Equal(new[] { 3.0, 2.0, 1.0 }, result.PerQuery[0].RetrievedScores!.ToArray());

        // q2 has judgments but no line in the run: loaded and scored as an empty ranking.
        Assert.Equal(0, result.PerQuery[1].Metrics.NdcgAtK);
        Assert.Null(result.PerQuery[1].FirstRelevantRank);
        Assert.Equal(DiscriminationVerdict.NoResults, result.PerQuery[1].Discrimination!.Verdict);

        // q3 carries no judgment and is excluded from the averages and the per-query rows.
        Assert.Equal(expectedNdcg / 2, result.Metrics.NdcgAtK, 12);
        Assert.Equal(0.25, result.Metrics.MrrAtK, 12);
    }

    [Fact]
    public void TieBreak_IsTheTrecEvalReaderRule_AndTieAwareNdcgSeesTheTie()
    {
        // Both tied documents are written with a first, but the reader orders b before a.
        var run = new TrecRun(
        [
            new TrecRunEntry("q", "a", 1, 2.0),
            new TrecRunEntry("q", "b", 2, 2.0),
            new TrecRunEntry("q", "c", 3, 1.0),
        ]);

        var result = TrecRunEvaluator.Evaluate(
            run,
            [new BenchmarkQuery("q", "query", new Dictionary<string, double> { ["b"] = 1 })],
            topK: 2);

        BenchmarkQueryResult query = Assert.Single(result.PerQuery);
        Assert.Equal(new[] { "b", "a" }, query.RetrievedIds.ToArray());
        Assert.Equal(1.0, query.Metrics.NdcgAtK, 12);
        Assert.Equal(1, query.FirstRelevantRank);
        Assert.NotNull(query.Discrimination);
        Assert.Equal(DiscriminationVerdict.TiedWithinPage, query.Discrimination!.Verdict);
        Assert.NotNull(query.TieAwareNdcg);

        double expected = 0.5 * (1 + 1 / Math.Log2(3));
        Assert.Equal(expected, query.TieAwareNdcg!.Value.Expected, 12);
        Assert.Equal(1 / Math.Log2(3), query.TieAwareNdcg.Value.Minimum, 12);
        Assert.Equal(1.0, query.TieAwareNdcg.Value.Maximum, 12);

        Assert.NotNull(result.TieAware);
        Assert.Equal(1, result.TieAware!.TiedWithinPage);
        Assert.Equal(1, result.TieAware.Measured);
    }

    [Fact]
    public void GradedGainConvention_IsPlumbedThrough()
    {
        var run = new TrecRun(
        [
            new TrecRunEntry("q", "b", 1, 2.0),
            new TrecRunEntry("q", "a", 2, 1.0),
        ]);
        var query = new BenchmarkQuery(
            "q", "query", new Dictionary<string, double> { ["a"] = 3, ["b"] = 1 });
        string[] ranked = ["b", "a"];

        BenchmarkConfigResult exponential = TrecRunEvaluator.Evaluate(run, [query], topK: 2);
        BenchmarkConfigResult linear = TrecRunEvaluator.Evaluate(
            run, [query], topK: 2, ndcgGain: NdcgGain.Linear);

        Assert.Equal(
            RetrievalMetrics.NdcgAtK(ranked, query.GradedRelevance, 2, NdcgGain.Exponential),
            exponential.Metrics.NdcgAtK, 12);
        Assert.Equal(
            RetrievalMetrics.NdcgAtK(ranked, query.GradedRelevance, 2, NdcgGain.Linear),
            linear.Metrics.NdcgAtK, 12);
        Assert.NotEqual(exponential.Metrics.NdcgAtK, linear.Metrics.NdcgAtK);
    }

    [Fact]
    public void ScoringAnEngineRun_AgreesWithEvaluatingTheEngineItself()
    {
        var engine = new RankedTextSearchEngine(new InMemoryTextIndex(), new Bm25Scorer());
        engine.Index(
        [
            new SearchDocument("a", "alpha beta gamma"),
            new SearchDocument("b", "alpha delta"),
            new SearchDocument("c", "beta epsilon zeta"),
            new SearchDocument("d", "unrelated text entirely"),
        ]);

        var panel = new[]
        {
            new BenchmarkQuery("q1", "alpha", new Dictionary<string, double> { ["a"] = 2, ["b"] = 1 }),
            new BenchmarkQuery("q2", "beta epsilon", ["c"]),
        };
        const int topK = 2;

        var entries = new List<TrecRunEntry>();

        foreach (BenchmarkQuery query in panel)
        {
            var hits = engine.Search(query.Text, new SearchOptions(10));
            for (int rank = 0; rank < hits.Count; rank++)
                entries.Add(new TrecRunEntry(query.Id, hits[rank].DocumentId, rank + 1, hits[rank].Score, "engine"));
        }

        PanelEvaluationResult fromEngine = new RetrievalEvaluator(panel, topK: topK).Evaluate(engine);
        BenchmarkConfigResult fromRun = TrecRunEvaluator.Evaluate(new TrecRun(entries), panel, topK);

        Assert.Equal(fromEngine.JudgedQueries, fromRun.JudgedQueries);
        Assert.Equal(fromEngine.Metrics, fromRun.Metrics);
        Assert.Equal(fromEngine.ByQuery.Count, fromRun.PerQuery.Count);

        for (int i = 0; i < fromEngine.ByQuery.Count; i++)
        {
            Assert.Equal(fromEngine.ByQuery[i].RetrievedIds, fromRun.PerQuery[i].RetrievedIds);
            Assert.Equal(fromEngine.ByQuery[i].Metrics, fromRun.PerQuery[i].Metrics);
            Assert.Equal(fromEngine.ByQuery[i].FirstRelevantRank, fromRun.PerQuery[i].FirstRelevantRank);
        }
    }

    [Fact]
    public void NoJudgedQueries_ReportsZeroesRatherThanThrowing()
    {
        BenchmarkConfigResult result = TrecRunEvaluator.Evaluate(
            new TrecRun([]),
            [new BenchmarkQuery("q", "text", [])]);

        Assert.Equal(0, result.JudgedQueries);
        Assert.Empty(result.PerQuery);
        Assert.Equal(0, result.Metrics.NdcgAtK);
        Assert.NotNull(result.TieAware);
        Assert.Equal(0, result.TieAware!.Queries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveTopK_IsRefused(int topK)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TrecRunEvaluator.Evaluate(new TrecRun([]), [], topK));
    }
}
