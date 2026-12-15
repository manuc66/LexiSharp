using LexiSharp.Classification;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

public sealed class PermutationImportanceTests
{
    private static readonly SearchDocument[] Corpus =
    {
        new("1", "please invoice billing", Category: "Billing"),
        new("2", "please invoice payment", Category: "Billing"),
        new("3", "please invoice refund", Category: "Billing"),
        new("4", "please invoice statement", Category: "Billing"),
        new("5", "please delivery shipping", Category: "Shipping"),
        new("6", "please delivery parcel", Category: "Shipping"),
        new("7", "please delivery tracking", Category: "Shipping"),
        new("8", "please delivery courier", Category: "Shipping"),
    };

    [Fact]
    public void Compute_RanksATermTheModelUsesAboveOneItIgnores()
    {
        var report = PermutationImportance.Compute(
            new InvoiceOrShipping(),
            Corpus,
            new PermutationImportanceOptions
            {
                Terms = new[] { "invoice", "delivery" },
                Repeats = 5,
            });

        Assert.Equal(1.0, report.Baseline);
        Assert.Equal("invoice", report.Terms[0].Term);
        Assert.True(report.Terms[0].Importance > 0.25);

        TermImportance delivery = Assert.Single(report.Terms, term => term.Term == "delivery");
        Assert.Equal(0.0, delivery.Importance);
    }

    [Fact]
    public void Compute_WithTheAutomaticSelection_SkipsTermsItCannotPermute()
    {
        var report = PermutationImportance.Compute(
            new InvoiceOrShipping(),
            Corpus,
            new PermutationImportanceOptions { MaxTerms = 10, Repeats = 2 });

        Assert.Contains(report.Terms, term => term.Term == "invoice");
        Assert.DoesNotContain(report.Terms, term => term.Term == "please");
    }

    [Fact]
    public void Compute_OfATermInEveryDocument_ReportsZeroAndSaysWhy()
    {
        var report = PermutationImportance.Compute(
            new InvoiceOrShipping(),
            Corpus,
            new PermutationImportanceOptions { Terms = new[] { "please" }, Repeats = 3 });

        TermImportance please = Assert.Single(report.Terms);
        Assert.Equal(8, please.DocumentFrequency);
        Assert.Equal(0.0, please.Importance);
        Assert.Equal(report.Baseline, please.PermutedScore);
    }

    [Fact]
    public void Compute_IsDeterministicForASeed()
    {
        var options = new PermutationImportanceOptions { MaxTerms = 5, Repeats = 3, Seed = 11 };

        PermutationImportanceReport first = PermutationImportance.Compute(new InvoiceOrShipping(), Corpus, options);
        PermutationImportanceReport second = PermutationImportance.Compute(new InvoiceOrShipping(), Corpus, options);

        Assert.Equal(first.Terms, second.Terms);
    }

    [Fact]
    public void Compute_WithMacroF1_MeasuresTheSameDirection()
    {
        var report = PermutationImportance.Compute(
            new InvoiceOrShipping(),
            Corpus,
            new PermutationImportanceOptions
            {
                Terms = new[] { "invoice" },
                Repeats = 3,
                Metric = PermutationMetric.MacroF1,
            });

        Assert.Equal(PermutationMetric.MacroF1, report.Metric);
        Assert.Equal(1.0, report.Baseline);
        Assert.True(Assert.Single(report.Terms).Importance > 0);
    }

    [Fact]
    public void Compute_OfAnEmptyCorpus_Throws()
    {
        Assert.Throws<ArgumentException>(() => PermutationImportance.Compute(
            new InvoiceOrShipping(), Array.Empty<SearchDocument>()));
    }

    [Fact]
    public void Compute_OfAnUnlabelledDocument_Throws()
    {
        Assert.Throws<ArgumentException>(() => PermutationImportance.Compute(
            new InvoiceOrShipping(),
            new[] { new SearchDocument("1", "invoice") }));
    }

    [Fact]
    public void Compute_WithNoRepeat_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PermutationImportance.Compute(
            new InvoiceOrShipping(),
            Corpus,
            new PermutationImportanceOptions { Repeats = 0 }));
    }

    [Fact]
    public void Compute_WithAnEmptyTerm_Throws()
    {
        Assert.Throws<ArgumentException>(() => PermutationImportance.Compute(
            new InvoiceOrShipping(),
            Corpus,
            new PermutationImportanceOptions { Terms = new[] { "invoice", "" } }));
    }

    /// <summary>A stand-in model with no term weights at all: Billing iff the text says "invoice".</summary>
    private sealed class InvoiceOrShipping : ITextClassifier
    {
        public void Train(IEnumerable<SearchDocument> documents)
        {
        }

        public IReadOnlyList<ClassificationResult> Predict(
            string text,
            int limit = 3,
            IReadOnlySet<string>? excludedCategories = null) =>
            new[] { new ClassificationResult(PredictBest(text)!, 1.0) };

        public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null) =>
            text.Contains("invoice", StringComparison.Ordinal) ? "Billing" : "Shipping";
    }
}
