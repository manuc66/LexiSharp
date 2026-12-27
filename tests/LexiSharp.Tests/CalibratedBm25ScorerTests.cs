using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class CalibratedBm25ScorerTests
{
    [Fact]
    public void Score_ReturnsProbabilityInZeroOne()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("d1", "the quick brown fox"));
        index.Add(new SearchDocument("d2", "a lazy dog"));

        var inner = new Bm25Scorer();
        var calibrated = new CalibratedBm25Scorer(inner, a: -0.5, b: 0.0);

        double score = calibrated.Score("d1", new[] { "quick", "fox" }, index);

        Assert.InRange(score, 0, 1);
    }

    [Fact]
    public void Fit_ProducesACalibratedScorer()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("d1", "the quick brown fox"));
        index.Add(new SearchDocument("d2", "a lazy dog"));

        var inner = new Bm25Scorer();
        var validation = new[]
        {
            ("quick fox", "d1", 1),
            ("lazy dog", "d2", 1),
            ("quick fox", "d2", 0),
        };

        var calibrated = CalibratedBm25Scorer.Fit(inner, validation, index, iterations: 50);

        double score = calibrated.Score("d1", new[] { "quick", "fox" }, index);
        Assert.InRange(score, 0, 1);
    }

    [Fact]
    public void NonMatchingDocuments_ScoreZeroAndAreNotReturnedByTheEngine()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("d1", "the quick brown fox"));
        index.Add(new SearchDocument("d2", "a lazy dog"));

        var calibrated = new CalibratedBm25Scorer(new Bm25Scorer(), a: -0.5, b: 1.0);

        Assert.Equal(0, calibrated.Score("d2", new[] { "quick" }, index));
        Assert.Equal(0, calibrated.Score("missing", new[] { "quick" }, index));

        var engine = new RankedTextSearchEngine(index, calibrated);
        SearchResult result = Assert.Single(engine.Search("quick"));
        Assert.Equal("d1", result.DocumentId);
    }

    [Fact]
    public void Explain_ReportsTheCalibratedScoreAsItsTotal()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("d1", "the quick brown fox"));
        index.Add(new SearchDocument("d2", "a lazy dog"));

        var calibrated = new CalibratedBm25Scorer(new Bm25Scorer(), a: -0.5, b: 0.2);
        string[] query = { "quick", "fox" };

        ScoreExplanation explanation = calibrated.Explain("d1", query, index);

        Assert.Equal(calibrated.Name, explanation.Algorithm);
        Assert.Equal(calibrated.Score("d1", query, index), explanation.TotalScore);
        Assert.Equal(explanation.TotalScore, explanation.Terms.Sum(term => term.Score), precision: 12);

        ScoreExplanation nonMatch = calibrated.Explain("d2", query, index);
        Assert.Equal(0, nonMatch.TotalScore);
        Assert.Empty(nonMatch.Terms);
    }

    [Fact]
    public void Name_IncludesCalibrated()
    {
        var inner = new Bm25Scorer();
        var calibrated = new CalibratedBm25Scorer(inner, a: 0, b: 0);
        Assert.Contains("Calibrated", calibrated.Name);
    }
}