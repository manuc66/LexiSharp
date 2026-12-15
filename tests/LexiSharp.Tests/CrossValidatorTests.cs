using LexiSharp.Classification;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

public sealed class CrossValidatorTests
{
    private static SearchDocument[] Corpus(int perCategory)
    {
        var documents = new List<SearchDocument>();

        for (int i = 0; i < perCategory; i++)
        {
            documents.Add(new SearchDocument($"b{i}", $"invoice billing payment number {i}", Category: "Billing"));
            documents.Add(new SearchDocument($"s{i}", $"delivery shipping parcel number {i}", Category: "Shipping"));
        }

        return documents.ToArray();
    }

    [Fact]
    public void Split_StratifiesEveryFold()
    {
        IReadOnlyList<CrossValidationFold> folds = CrossValidator.Split(Corpus(10), folds: 4);

        Assert.Equal(4, folds.Count);

        foreach (CrossValidationFold fold in folds)
        {
            Assert.Equal(5, fold.Test.Count);
            Assert.Equal(15, fold.Train.Count);
            Assert.Equal(2, fold.Test.Select(document => document.Category).Distinct().Count());
            Assert.Empty(fold.Test.Select(document => document.Id).Intersect(fold.Train.Select(document => document.Id)));
        }
    }

    [Fact]
    public void Split_AssignsEveryDocumentToExactlyOneTestSet()
    {
        IReadOnlyList<CrossValidationFold> folds = CrossValidator.Split(Corpus(10), folds: 4);

        string[] testIds = folds.SelectMany(fold => fold.Test).Select(document => document.Id).ToArray();

        Assert.Equal(20, testIds.Length);
        Assert.Equal(20, testIds.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Split_IsDeterministicForASeed()
    {
        IReadOnlyList<CrossValidationFold> first = CrossValidator.Split(Corpus(10), folds: 4, seed: 3);
        IReadOnlyList<CrossValidationFold> second = CrossValidator.Split(Corpus(10), folds: 4, seed: 3);

        Assert.Equal(Describe(first), Describe(second));
    }

    [Fact]
    public void Split_WithoutStratification_DealsTheShuffledCorpus()
    {
        IReadOnlyList<CrossValidationFold> folds = CrossValidator.Split(Corpus(10), folds: 4, stratified: false);

        Assert.Equal(4, folds.Count);
        Assert.All(folds, fold => Assert.Equal(5, fold.Test.Count));
        Assert.Equal(20, folds.SelectMany(fold => fold.Test).Select(document => document.Id).Distinct().Count());
    }

    [Fact]
    public void Split_PutsARareCategoryInOneFold_AndOutOfTheOthersTrainingSets()
    {
        var documents = Corpus(5).ToList();
        documents.Add(new SearchDocument("rare", "once only", Category: "Rare"));

        IReadOnlyList<CrossValidationFold> folds = CrossValidator.Split(documents, folds: 5);

        CrossValidationFold withRare = Assert.Single(folds, fold => fold.Test.Any(document => document.Category == "Rare"));

        foreach (CrossValidationFold other in folds.Where(fold => fold.Index != withRare.Index))
            Assert.Contains(other.Train, document => document.Category == "Rare");
    }

    [Fact]
    public void Split_WithOneFold_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CrossValidator.Split(Corpus(5), folds: 1));
    }

    [Fact]
    public void Split_WithMoreFoldsThanDocuments_Throws()
    {
        Assert.Throws<ArgumentException>(() => CrossValidator.Split(Corpus(2), folds: 10));
    }

    [Fact]
    public void Split_OfAnUnlabelledCorpus_Throws()
    {
        Assert.Throws<ArgumentException>(() => CrossValidator.Split(
            new[] { new SearchDocument("1", "no category") }));
    }

    [Fact]
    public void Evaluate_TrainsAndScoresOneModelPerFold()
    {
        var report = CrossValidator.Evaluate(
            () => new NaiveBayesClassifier(),
            Corpus(10),
            new CrossValidationOptions { Folds = 4 });

        Assert.Equal("NaiveBayesClassifier", report.Method);
        Assert.Equal(4, report.Folds);
        Assert.True(report.Stratified);
        Assert.Equal(4, report.PerFold.Count);
        Assert.Equal(20, report.PerFold.Sum(fold => fold.TestCount));
        Assert.Equal(1.0, report.MeanAccuracy);
        Assert.Equal(0.0, report.AccuracyStandardDeviation);
        Assert.Equal(1.0, report.MeanMacroF1);
    }

    [Fact]
    public void Evaluate_CallsTheFactoryOncePerFold()
    {
        int created = 0;

        CrossValidator.Evaluate(
            () =>
            {
                created++;
                return new NaiveBayesClassifier();
            },
            Corpus(5),
            new CrossValidationOptions { Folds = 3 });

        Assert.Equal(3, created);
    }

    [Fact]
    public void Evaluate_CountsAnAbstentionAsAWrongAnswer()
    {
        var report = CrossValidator.Evaluate(
            () => new SilentClassifier(),
            Corpus(5),
            new CrossValidationOptions { Folds = 2 });

        Assert.Equal(0.0, report.MeanAccuracy);
        Assert.Equal(0.0, report.MeanMacroF1);
    }

    [Fact]
    public void Options_DefaultToFiveStratifiedFolds()
    {
        var options = new CrossValidationOptions();

        Assert.Equal(5, options.Folds);
        Assert.True(options.Stratified);
        Assert.Equal(7, options.Seed);
    }

    private static string Describe(IReadOnlyList<CrossValidationFold> folds) =>
        string.Join(
            "|",
            folds.Select(fold => string.Join(",", fold.Test.Select(document => document.Id))));

    /// <summary>A model that never answers, to pin what an abstention does to a held-out score.</summary>
    private sealed class SilentClassifier : ITextClassifier
    {
        public void Train(IEnumerable<SearchDocument> documents)
        {
        }

        public IReadOnlyList<ClassificationResult> Predict(
            string text,
            int limit = 3,
            IReadOnlySet<string>? excludedCategories = null) =>
            Array.Empty<ClassificationResult>();

        public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null) => null;
    }
}
