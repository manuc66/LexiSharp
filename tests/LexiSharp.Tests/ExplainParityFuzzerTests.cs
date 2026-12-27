using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Differential fuzz of every built-in explanation: for random mutable corpora and queries,
/// <see cref="IScoreExplainer.Explain"/> must agree with <see cref="ITextScorer.Score"/> and its
/// term contributions must add up to the reported total (where the scorer documents that they do).
/// </summary>
public sealed class ExplainParityFuzzerTests
{
    private static readonly string[] Vocabulary =
        { "alpha", "beta", "gamma", "delta", "epsilon", "zeta" };

    [Fact]
    public void Explain_AgreesWithScore_OnRandomMutableCorpora()
    {
        var rng = new Random(97531);
        var scorers = BuildScorers();

        for (int seed = 0; seed < 40; seed++)
        {
            var index = new InMemoryTextIndex();
            var liveIds = new List<string>();
            int nextId = 0;

            for (int step = 0; step < 20; step++)
            {
                double roll = rng.NextDouble();

                if (liveIds.Count > 0 && roll < 0.3)
                {
                    string removed = liveIds[rng.Next(liveIds.Count)];
                    Assert.True(index.Remove(removed));
                    liveIds.Remove(removed);
                }
                else
                {
                    string id = $"d{nextId++}";
                    int words = rng.Next(0, 7);
                    var tokens = new List<string>(words);
                    for (int i = 0; i < words; i++)
                        tokens.Add(Vocabulary[rng.Next(Vocabulary.Length)]);

                    int titleWords = rng.Next(0, 4);
                    var title = new List<string>(titleWords);
                    for (int i = 0; i < titleWords; i++)
                        title.Add(Vocabulary[rng.Next(Vocabulary.Length)]);

                    var fields = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["title"] = string.Join(' ', title),
                    };

                    if (liveIds.Count > 0 && rng.NextDouble() < 0.15)
                    {
                        // Replacement of an existing document exercises update bookkeeping.
                        id = liveIds[rng.Next(liveIds.Count)];
                    }
                    else
                    {
                        liveIds.Add(id);
                    }

                    index.Add(new SearchDocument(
                        id,
                        string.Join(' ', tokens),
                        TextFields: fields));
                }

                string[] documentIds = liveIds.Append("missing-doc").ToArray();

                for (int q = 0; q < 5; q++)
                {
                    int termCount = rng.Next(0, 4);
                    var query = new List<string>(termCount);
                    for (int i = 0; i < termCount; i++)
                    {
                        int pick = rng.Next(Vocabulary.Length + 2);
                        query.Add(pick < Vocabulary.Length ? Vocabulary[pick] : $"unknown{pick}");
                    }

                    foreach (var scorer in scorers)
                    {
                        string documentId = documentIds[rng.Next(documentIds.Length)];
                        double score = scorer.Score(documentId, query, index);
                        ScoreExplanation explanation = scorer.Explain(documentId, query, index);

                        Assert.True(
                            !double.IsNaN(score) && !double.IsInfinity(score),
                            $"seed={seed} step={step} scorer={scorer.Name} doc='{documentId}' query=[{string.Join(",", query)}]: non-finite score {score}");

                        Assert.True(
                            Math.Abs(score - explanation.TotalScore) <= 1e-9 * Math.Max(1, Math.Abs(score)),
                            $"seed={seed} step={step} scorer={scorer.Name} doc='{documentId}' query=[{string.Join(",", query)}]: " +
                            $"Score={score:R} Explain.TotalScore={explanation.TotalScore:R}");

                        if (scorer is not QueryLikelihoodScorer)
                        {
                            double sum = explanation.Terms.Sum(term => term.Score);
                            Assert.True(
                                Math.Abs(sum - explanation.TotalScore) <= 1e-9 * Math.Max(1, Math.Abs(sum)),
                                $"seed={seed} step={step} scorer={scorer.Name} doc='{documentId}' query=[{string.Join(",", query)}]: " +
                                $"terms sum {sum:R} != TotalScore {explanation.TotalScore:R}");
                        }
                    }
                }
            }
        }
    }

    private static List<IScoreExplainer> BuildScorers()
    {
        var titleWeights = new Dictionary<string, double> { ["title"] = 2.0 };
        var scorers = new List<IScoreExplainer>
        {
            new Bm25Scorer(),
            new Bm25Scorer(k1: 0, b: 0),
            new Bm25Scorer(k1: 2.0, b: 1.0),
            new Bm25LScorer(),
            new Bm25LScorer(1.2, 0.0, 0.0),
            new Bm25PlusScorer(),
            new Bm25PlusScorer(1.2, 1.0, 0.5),
            new Bm25VaScorer(),
            new Bm25VaScorer(1.2, 0.0),
            new SpreadBm25Scorer(),
            new SpreadBm25Scorer(1.2, 0.75, windowSize: 1, alpha: 0.0),
            new TfIdfScorer(),
            new QueryLikelihoodScorer(),
            new QueryLikelihoodScorer(1.0),
            new BooleanScorer(BooleanMatch.AnyTerm),
            new BooleanScorer(BooleanMatch.AllTerms),
            new Bm25FScorer(),
            new Bm25FScorer(1.2, 0.75, titleWeights),
            new CalibratedBm25Scorer(new Bm25Scorer(), 1.0, -0.5),
        };
        return scorers;
    }
}
