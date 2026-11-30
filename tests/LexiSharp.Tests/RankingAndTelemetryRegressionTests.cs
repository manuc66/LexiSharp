using LexiSharp.Core;
using LexiSharp.Hybrid;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public sealed class RankingAndTelemetryRegressionTests
{
    [Fact]
    public void CORE_007_QueryLikelihoodDeduplicatesConsistentlyInScorePlanAndExplain()
    {
        var index = new InMemoryTextIndex();
        index.Index([
            new SearchDocument("d1", "alpha"),
            new SearchDocument("d2", "alpha beta"),
        ]);
        var scorer = new QueryLikelihoodScorer();
        var engine = new RankedTextSearchEngine(index, scorer);
        string[] single = ["alpha"];
        string[] repeated = ["alpha", "alpha"];

        double direct = scorer.Score("d1", repeated, index);
        double searched = engine.Search("alpha alpha").Single(hit => hit.DocumentId == "d1").Score;
        ScoreExplanation? explanation = scorer.Explain("d1", repeated, index);

        Assert.Equal(scorer.Score("d1", single, index), direct);
        Assert.Equal(direct, searched);
        Assert.NotNull(explanation);
        Assert.Equal(direct, explanation.TotalScore);
        Assert.Single(explanation.Terms);
    }

    [Fact]
    public void CORE_012_CandidateEstimateHonorsLiteralQueryMode()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("d", "alpha"));
        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());

        Assert.Equal(1, engine.EstimateCandidateCount("-alpha", new SearchOptions(ParseQuerySyntax: false)));
        Assert.Equal(0, engine.EstimateCandidateCount("-alpha", new SearchOptions(ParseQuerySyntax: true)));
    }

    [Fact]
    public void CORE_013_TelemetryCountsScoredDocumentsRatherThanMatches()
    {
        var index = new InMemoryTextIndex();
        index.Index([
            new SearchDocument("d1", "alpha beta"),
            new SearchDocument("d2", "alpha"),
            new SearchDocument("d3", "beta"),
        ]);
        var metrics = new InMemoryRetrievalMetrics();
        var engine = new RankedTextSearchEngine(
            index,
            new BooleanScorer(BooleanMatch.AllTerms),
            telemetry: new RetrievalTelemetry(metrics: metrics));

        IReadOnlyList<SearchResult> hits = engine.Search("alpha beta");
        StageRetrievalMetrics candidates = metrics.Snapshot().Stages.Single(stage => stage.Stage == "candidates");

        Assert.Equal("d1", Assert.Single(hits).DocumentId);
        Assert.Equal(3, candidates.LastItemCount);
    }

    [Fact]
    public void CORE_014_EceBootstrapIntervalMeasuresEceRatherThanMae()
    {
        double[] predictions = Enumerable.Repeat(0.5, 1000).ToArray();
        double[] outcomes = Enumerable.Repeat(1.0, 500).Concat(Enumerable.Repeat(0.0, 500)).ToArray();

        CalibrationReport report = CalibrationMetrics.Evaluate(predictions, outcomes, bins: 10, resamples: 200);

        Assert.Equal(0, report.ExpectedCalibrationError, 12);
        Assert.InRange(report.EceLower, 0, report.EceUpper);
        Assert.True(report.EceLower < 0.15, $"ECE lower bound was {report.EceLower:R}");
        Assert.True(report.EceUpper < 0.15, $"ECE upper bound was {report.EceUpper:R}");
    }

    [Fact]
    public void CORE_015_NonFiniteScoresNeverLookConfident()
    {
        Assert.Equal(0, ScoreConfidence.Compute([double.PositiveInfinity])[0]);
        Assert.Equal(0, ScoreConfidence.Compute([double.NaN])[0]);
        Assert.Equal(0, ScoreConfidence.Compute([double.PositiveInfinity, 1], ScoreConfidenceMethod.ZScore)[0]);
        Assert.Equal(0, ScoreConfidence.Compute([double.NegativeInfinity, double.NaN], ScoreConfidenceMethod.ZScore)[0]);
    }

    [Fact]
    public void CORE_016_SumNormalizerStaysFiniteForFiniteScoresWhoseSumOverflows()
    {
        SearchResult[] results = [
            new("a", double.MaxValue, new SearchDocument("a", "a")),
            new("b", double.MaxValue, new SearchDocument("b", "b")),
        ];

        ScoreNormalization normalization = new SumScoreNormalizer().Measure(results);

        Assert.True(double.IsFinite(normalization.Scale));
        Assert.True(normalization.Apply(double.MaxValue) > 0);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(double.MaxValue)]
    public void CORE_017_NdcgRemainsFiniteForLargeFiniteRelevance(double relevance)
    {
        var graded = new Dictionary<string, double> { ["d"] = relevance };

        double ndcg = RetrievalMetrics.NdcgAtK(["d"], graded, 1);
        TieAwareMetric tieAware = RetrievalMetrics.TieAwareNdcgAtK(
            [new SearchResult("d", 1, new SearchDocument("d", "d"))],
            graded,
            1);

        Assert.Equal(1, ndcg, 12);
        Assert.Equal(1, tieAware.Expected, 12);
        Assert.Equal(1, tieAware.Minimum, 12);
        Assert.Equal(1, tieAware.Maximum, 12);
    }
}
