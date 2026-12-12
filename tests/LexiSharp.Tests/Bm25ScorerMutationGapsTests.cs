using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// The behaviours the first mutation run found untested. Each test here corresponds to a mutant
/// that survived in <c>Bm25Scorer.cs</c>: the IDF term, the duplicate-term branch, the weight map
/// the explanation reports, the argument guards, and the reciprocal table's cache key.
/// </summary>
/// <remarks>
/// They are not a second copy of the scorer's formula for its own sake: the exact-score test is the
/// only way to notice a changed constant in <c>Math.Log</c>, because every other test asserts a
/// relation (more term frequency ranks higher) that a wrong constant still satisfies.
/// </remarks>
public class Bm25ScorerMutationGapsTests
{
    private static InMemoryTextIndex Index(params SearchDocument[] documents)
    {
        var index = new InMemoryTextIndex();
        index.Index(documents);
        return index;
    }

    [Fact]
    public void Score_IsTheBm25Expression()
    {
        var index = Index(
            new SearchDocument("1", "alpha beta alpha"),
            new SearchDocument("2", "alpha gamma"),
            new SearchDocument("3", "delta epsilon zeta"));

        // N = 3, df(alpha) = 2, average length = 8/3, document 1 has length 3 and tf(alpha) = 2.
        const double k1 = 1.2;
        const double b = 0.75;
        double idf = Math.Log(1.0 + ((3 - 2 + 0.5) / (2 + 0.5)));
        double normalization = 1.0 - b + (b * 3 / index.AverageDocumentLength);
        double expected = idf * 2 * (k1 + 1.0) / (2 + (k1 * normalization));

        var scorer = new Bm25Scorer(k1, b);

        Assert.Equal(expected, scorer.Score("1", ["alpha"], index), 12);
    }

    [Fact]
    public void DistinctMode_ScoresARepeatedQueryTermOnce()
    {
        var index = Index(new SearchDocument("1", "alpha beta alpha"));
        var scorer = new Bm25Scorer();

        Assert.Equal(
            scorer.Score("1", ["alpha"], index),
            scorer.Score("1", ["alpha", "alpha"], index));
    }

    [Fact]
    public void QueryFrequencyMode_ScoresARepeatedQueryTermPerOccurrence()
    {
        var index = Index(new SearchDocument("1", "alpha beta alpha"));
        var scorer = new Bm25Scorer(1.2, 0.75, QueryTermWeighting.QueryFrequency);

        // Doubling is exact in binary, so the two occurrences must sum to exactly twice the one.
        Assert.Equal(
            2 * scorer.Score("1", ["alpha"], index),
            scorer.Score("1", ["alpha", "alpha"], index));
    }

    [Fact]
    public void Explain_ReportsTheWeightOfEachTerm()
    {
        var index = Index(new SearchDocument("1", "alpha beta"));
        var weighted = (Bm25Scorer)new Bm25Scorer()
            .WithTermWeights(new Dictionary<string, double> { ["alpha"] = 2.0 });

        var explanation = weighted.Explain("1", ["alpha"], index);

        // The idf in the breakdown is already weighted, so the weight itself is the other factor a
        // reader needs to reproduce the total.
        Assert.Equal(2.0, explanation.Parameters["weight:alpha"]);
    }

    [Fact]
    public void WeightedTerm_ScalesTheScoreByItsWeight()
    {
        var index = Index(new SearchDocument("1", "alpha beta alpha"));
        var plain = new Bm25Scorer();
        var weighted = (Bm25Scorer)plain.WithTermWeights(
            new Dictionary<string, double> { ["alpha"] = 2.0 });

        // Multiplied, not divided: the unweighted case cannot tell the two apart because the weight
        // is 1, which is why this needs a weighted scorer to pin it.
        Assert.Equal(2 * plain.Score("1", ["alpha"], index), weighted.Score("1", ["alpha"], index), 10);
    }

    [Fact]
    public void WithTermWeights_RejectsNegativeAndNonFiniteWeights()
    {
        var scorer = new Bm25Scorer();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            scorer.WithTermWeights(new Dictionary<string, double> { ["alpha"] = -1.0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            scorer.WithTermWeights(new Dictionary<string, double> { ["alpha"] = double.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            scorer.WithTermWeights(new Dictionary<string, double> { ["alpha"] = double.PositiveInfinity }));
    }

    [Fact]
    public void WithTermWeights_RejectsNull()
    {
        Assert.Throws<ArgumentNullException>(() => new Bm25Scorer().WithTermWeights(null!));
    }

    [Fact]
    public void WithTermWeights_AcceptsAZeroWeight()
    {
        var index = Index(new SearchDocument("1", "alpha beta"));
        var zeroed = (Bm25Scorer)new Bm25Scorer()
            .WithTermWeights(new Dictionary<string, double> { ["alpha"] = 0.0 });

        // Zero is a valid weight - the term is ignored, not rejected - and it zeroes the idf rather
        // than throwing on the boundary.
        Assert.Equal(0.0, zeroed.Score("1", ["alpha"], index));
    }

    [Fact]
    public void Explain_ScalesTheInverseDocumentFrequencyByTheWeight()
    {
        var index = Index(new SearchDocument("1", "alpha beta"));
        var plain = new Bm25Scorer();
        var weighted = (Bm25Scorer)plain.WithTermWeights(
            new Dictionary<string, double> { ["alpha"] = 2.0 });

        double unweighted = plain.Explain("1", ["alpha"], index).Terms[0].InverseDocumentFrequency;
        double scaled = weighted.Explain("1", ["alpha"], index).Terms[0].InverseDocumentFrequency;

        Assert.Equal(2 * unweighted, scaled, 12);
    }

    [Fact]
    public void Score_RejectsNullArguments()
    {
        var index = Index(new SearchDocument("1", "alpha"));
        var scorer = new Bm25Scorer();

        Assert.Throws<ArgumentNullException>(() => scorer.Score("1", null!, index));
        Assert.Throws<ArgumentNullException>(() => scorer.Score("1", ["alpha"], null!));
    }

    [Fact]
    public void SinglePrecision_RebuildsTheReciprocalTableWhenTheAverageLengthMoves()
    {
        var shortDocuments = Index(
            new SearchDocument("a", "alpha beta"),
            new SearchDocument("b", "gamma"));

        var longDocuments = Index(
            new SearchDocument("a", "alpha beta gamma delta epsilon"),
            new SearchDocument("b", "zeta"));

        Assert.NotEqual(shortDocuments.AverageDocumentLength, longDocuments.AverageDocumentLength);

        var scorer = new Bm25Scorer(1.2, 0.75, arithmetic: Bm25Arithmetic.SinglePrecision);

        // The first call builds the table for the short corpus's average; the second must notice the
        // average moved and rebuild rather than serve the old entries to lengths they were not built for.
        _ = scorer.Score("a", ["alpha"], shortDocuments);
        double reused = scorer.Score("a", ["alpha"], longDocuments);

        double fresh = new Bm25Scorer(1.2, 0.75, arithmetic: Bm25Arithmetic.SinglePrecision)
            .Score("a", ["alpha"], longDocuments);

        Assert.Equal(fresh, reused);
    }
}
