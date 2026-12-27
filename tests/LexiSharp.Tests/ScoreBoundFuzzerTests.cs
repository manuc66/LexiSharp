using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Differential fuzz of <see cref="IScoreBoundScorer"/> over random mutable corpora: every
/// advertised upper bound must stay at or above the score of every document in the corpus,
/// including after replacements and removals, and its terms must add up to the reported total.
/// </summary>
public sealed class ScoreBoundFuzzerTests
{
    private static readonly string[] Vocabulary =
        { "alpha", "beta", "gamma", "delta", "epsilon", "zeta" };

    [Fact]
    public void EveryAdvertisedBound_CoversEveryDocumentScore_AfterMutations()
    {
        var rng = new Random(20261227);
        var scorers = BuildScorers();

        for (int seed = 0; seed < 30; seed++)
        {
            var index = new InMemoryTextIndex();
            var liveIds = new List<string>();
            int nextId = 0;

            for (int step = 0; step < 15; step++)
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
                    if (liveIds.Count > 0 && rng.NextDouble() < 0.15)
                        id = liveIds[rng.Next(liveIds.Count)];
                    else
                        liveIds.Add(id);

                    int wordCount = rng.Next(0, 8);
                    var words = new List<string>(wordCount);
                    for (int i = 0; i < wordCount; i++)
                        words.Add(Vocabulary[rng.Next(Vocabulary.Length)]);

                    index.Add(new SearchDocument(id, string.Join(' ', words)));
                }

                string[] documents = liveIds.ToArray();

                for (int q = 0; q < 5; q++)
                {
                    int termCount = rng.Next(0, 5);
                    var query = new List<string>(termCount);
                    for (int i = 0; i < termCount; i++)
                    {
                        int pick = rng.Next(Vocabulary.Length + 2);
                        query.Add(pick < Vocabulary.Length ? Vocabulary[pick] : $"unknown{pick}");
                    }

                    foreach (var scorer in scorers)
                    {
                        if (scorer is not IScoreBoundScorer bounded)
                            continue;

                        if (!bounded.TryGetQueryBound(query, index, out QueryScoreBound bound))
                            continue;

                        double termTotal = 0;
                        foreach (TermScoreBound term in bound.Terms)
                            termTotal += term.MaxContribution;

                        Assert.True(
                            Math.Abs(termTotal - bound.UpperBound) <= 1e-9 * Math.Max(1, bound.UpperBound),
                            $"seed={seed} step={step} scorer={scorer.Name} query=[{string.Join(",", query)}]: " +
                            $"terms sum {termTotal:R} != bound {bound.UpperBound:R}");

                        Assert.True(double.IsFinite(bound.UpperBound),
                            $"seed={seed} step={step} scorer={scorer.Name} query=[{string.Join(",", query)}]: non-finite bound");

                        foreach (string documentId in documents)
                        {
                            double score = scorer.Score(documentId, query, index);

                            Assert.True(
                                double.IsFinite(score),
                                $"seed={seed} step={step} scorer={scorer.Name} doc='{documentId}' query=[{string.Join(",", query)}]: non-finite score {score}");

                            Assert.True(
                                score <= bound.UpperBound + (1e-9 * Math.Max(1, Math.Abs(bound.UpperBound))),
                                $"seed={seed} step={step} scorer={scorer.Name} doc='{documentId}' query=[{string.Join(",", query)}]: " +
                                $"score {score:R} exceeds bound {bound.UpperBound:R}");
                        }
                    }
                }
            }
        }
    }

    private static List<ITextScorer> BuildScorers()
    {
        var weightedPrototype = new Bm25Scorer();
        var weighted = (ITextScorer)((IWeightedQueryScorer)weightedPrototype).WithTermWeights(
            new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["alpha"] = 2.0,
                ["beta"] = 0.0,
                ["gamma"] = 0.5,
            });

        return
        [
            new Bm25Scorer(),
            new Bm25Scorer(0.9, 0.4),
            new Bm25Scorer(13.0, 0.9),
            new Bm25Scorer(1.5, 0.75, QueryTermWeighting.QueryFrequency),
            new Bm25Scorer(1.5, 0.75, arithmetic: Bm25Arithmetic.SinglePrecision),
            new Bm25Scorer(1.5, 0.75, saturationConstant: false),
            new Bm25Scorer(0.0, 0.75),
            new Bm25Scorer(1.5, 0.0),
            new Bm25Scorer(1.5, 1.0),
            weighted,
            new Bm25PlusScorer(),
            new Bm25PlusScorer(1.2, 0.6, delta: 0.5),
            new Bm25PlusScorer(1.2, 0.6, queryTermWeighting: QueryTermWeighting.QueryFrequency),
            new Bm25LScorer(),
            new Bm25LScorer(1.2, 0.6, delta: 0.25),
            new Bm25LScorer(1.2, 0.6, queryTermWeighting: QueryTermWeighting.QueryFrequency),
            new TfIdfScorer(),
        ];
    }
}
