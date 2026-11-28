using LexiSharp.Classification;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

public class AdaptiveClassifierTests
{
    private static NaiveBayesClassifier Trained(params (string Text, string Category)[] rows)
    {
        var model = new NaiveBayesClassifier();
        model.Train(rows.Select((row, i) => new SearchDocument(i.ToString(), row.Text, Category: row.Category)));
        return model;
    }

    [Fact]
    public void Predict_DelegatesToCurrentModel()
    {
        var adaptive = new AdaptiveClassifier(Trained(("alpha", "A")));
        Assert.Equal("A", adaptive.PredictBest("alpha"));
    }

    [Fact]
    public void Learn_ForwardsToIncrementalModel()
    {
        var adaptive = new AdaptiveClassifier(Trained(("alpha", "A")));
        Assert.True(adaptive.Learn(new SearchDocument("2", "beta", Category: "B")));
        Assert.Equal("B", adaptive.PredictBest("beta"));
    }

    [Fact]
    public void Unlearn_ForwardsToIncrementalModel()
    {
        var adaptive = new AdaptiveClassifier(Trained(("alpha", "A")));
        adaptive.Learn(new SearchDocument("2", "beta", Category: "B"));
        Assert.True(adaptive.Unlearn(new SearchDocument("2", "beta", Category: "B")));
        Assert.NotEqual("B", adaptive.PredictBest("zzz"));
    }

    [Fact]
    public void TrySwap_AcceptsBetterCandidate()
    {
        var current = Trained(("alpha", "A"));
        var better = Trained(("alpha", "A"), ("beta", "B"));
        var validation = new[]
        {
            new SearchDocument("v1", "alpha", Category: "A"),
            new SearchDocument("v2", "beta", Category: "B"),
        };

        var adaptive = new AdaptiveClassifier(current);
        Assert.True(adaptive.TrySwap(better, validation));
        Assert.Same(better, adaptive.Current);
    }

    [Fact]
    public void TrySwapSignificant_Tie_DoesNotSwap()
    {
        var current = Trained(("alpha", "A"), ("beta", "B"));
        var candidate = Trained(("alpha", "A"), ("beta", "B"));
        var validation = new[]
        {
            new SearchDocument("v1", "alpha", Category: "A"),
            new SearchDocument("v2", "beta", Category: "B"),
        };

        var adaptive = new AdaptiveClassifier(current);
        Assert.False(adaptive.TrySwapSignificant(candidate, validation));
        Assert.Same(current, adaptive.Current);
    }

    [Fact]
    public void TrySwapSignificant_ClearImprovement_Swaps()
    {
        var current = Trained(("alpha", "A"));
        var candidate = Trained(("alpha", "A"), ("beta", "B"));
        var validation = Enumerable.Range(0, 40)
            .Select(i => new SearchDocument("v" + i, i % 2 == 0 ? "alpha" : "beta", Category: i % 2 == 0 ? "A" : "B"))
            .ToArray();

        var adaptive = new AdaptiveClassifier(current);
        Assert.True(adaptive.TrySwapSignificant(candidate, validation, alpha: 0.05));
        Assert.Same(candidate, adaptive.Current);
    }

    [Fact]
    public void TrySwap_RejectsWorseCandidate()
    {
        var current = Trained(("alpha", "A"), ("beta", "B"));
        var worse = Trained(("alpha", "A"));
        var validation = new[]
        {
            new SearchDocument("v1", "alpha", Category: "A"),
            new SearchDocument("v2", "beta", Category: "B"),
        };

        var adaptive = new AdaptiveClassifier(current);
        Assert.False(adaptive.TrySwap(worse, validation));
        Assert.Same(current, adaptive.Current);
    }

    [Fact]
    public void TrySwapSignificant_LargeBalancedDisagreement_DoesNotSwap()
    {
        // 1 000 documents where only the candidate is right, 990 where only the current model is,
        // and 10 where both are. The candidate is more accurate, but McNemar is not significant
        // (p ≈ 0.82). With 1 990 discordant pairs the old exact test divided a finite sum by
        // 2^1990 = infinity and reported p = 0, so a noise-level swap passed.
        var current = new PatternClassifier(role: "current");
        var candidate = new PatternClassifier(role: "candidate");

        var validation = new List<SearchDocument>(2_000);
        for (int i = 0; i < 1_000; i++)
            validation.Add(new SearchDocument("good-" + i, "good", Category: "A"));
        for (int i = 0; i < 990; i++)
            validation.Add(new SearchDocument("bad-" + i, "bad", Category: "B"));
        for (int i = 0; i < 10; i++)
            validation.Add(new SearchDocument("both-" + i, "both", Category: "A"));

        var adaptive = new AdaptiveClassifier(current);

        Assert.False(adaptive.TrySwapSignificant(candidate, validation, alpha: 0.05));
        Assert.Same(current, adaptive.Current);
    }

    private sealed class PatternClassifier(string role) : ITextClassifier
    {
        public void Train(IEnumerable<SearchDocument> documents)
        {
        }

        public IReadOnlyList<ClassificationResult> Predict(
            string text,
            int limit = 3,
            IReadOnlySet<string>? excludedCategories = null) =>
            Array.Empty<ClassificationResult>();

        public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null) =>
            text switch
            {
                "good" => role == "candidate" ? "A" : "B",
                "bad" => role == "current" ? "B" : "A",
                _ => "A",
            };
    }
}
