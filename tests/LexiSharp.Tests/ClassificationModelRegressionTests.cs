using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Expansion;
using LexiSharp.Hybrid;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public sealed class ClassificationModelRegressionTests
{
    private static SearchDocument Doc(string id, string text, string category) => new(id, text, Category: category);

    [Fact]
    public void KnnPostingsRemainAddressableAfterUnlearn()
    {
        var classifier = new NearestNeighborClassifier();
        classifier.Train(Enumerable.Range(0, 20).Select(i => Doc(
            i.ToString(),
            i % 2 == 0 ? "alpha" : "beta",
            i % 2 == 0 ? "A" : "B")));

        foreach (string id in new[] { "1", "3", "5", "7" })
            classifier.Unlearn(Doc(id, "beta", "B"));

        IReadOnlyList<ClassificationResult> results = classifier.Predict("alpha");

        Assert.Equal(16, classifier.Count);
        ClassificationResult result = Assert.Single(results);
        Assert.Equal("A", result.Category);
        Assert.Equal(1, result.Probability, 12);
    }

    [Fact]
    public void OnlineRetrainReceivesIncrementallyLearnedDocuments()
    {
        var model = new RecordingIncrementalClassifier();
        var report = OnlineClassificationEvaluator.Evaluate(
            () => model,
            [Doc("warm", "warm", "A")],
            [
                new OnlineEvaluationExample(Doc("d1", "one", "C"), 0),
                new OnlineEvaluationExample(Doc("d2", "two", "B"), 1),
                new OnlineEvaluationExample(Doc("d3", "three", "C"), 2),
            ],
            new OnlineEvaluationOptions
            {
                RetrainWhen = consumed => consumed % 2 == 0,
                BootstrapResamples = 20,
            });

        Assert.Equal(new[] { "warm", "d1", "d2" }, model.TrainSnapshots[^1]);
        Assert.Equal(new[] { "d1", "d3" }, model.LearnedIds);
        Assert.Equal(2, report.LearnCalls);
        Assert.Equal(1, report.RetrainCalls);
        Assert.Equal(1, report.CategoryBuckets.Single(bucket => bucket.Bucket == "category:seen").Documents);
        Assert.Equal(2, report.CategoryBuckets.Single(bucket => bucket.Bucket == "category:never-seen").Documents);
    }

    [Fact]
    public void ConformalOutOfRangeQuantileIsPositiveInfinityAndRoundTrips()
    {
        var inner = new DistributionClassifier(new Dictionary<string, IReadOnlyList<ClassificationResult>>
        {
            ["cal"] = [new("A", 0.6), new("B", 0.4)],
            ["test"] = [new("A", 0.5), new("B", 0.5)],
        });
        var conformal = new ConformalClassifier<DistributionClassifier>(
            inner,
            [Doc("cal", "cal", "A")],
            alpha: 0.1,
            minCalibrationSize: 0);

        Assert.True(conformal.IsCalibrated);
        Assert.True(double.IsPositiveInfinity(conformal.Quantile));
        Assert.Equal(2, conformal.PredictSet("test").Count);

        using var stream = new MemoryStream();
        conformal.SaveCalibration(stream);
        stream.Position = 0;
        var restored = new ConformalClassifier<DistributionClassifier>(inner);
        restored.LoadCalibration(stream);

        Assert.True(double.IsPositiveInfinity(restored.Quantile));
        Assert.Equal(2, restored.PredictSet("test").Count);
    }

    [Fact]
    public void DecisionTreeAlphaSurvivesPersistenceWithReinforcement()
    {
        var tree = new DecisionTreeClassifier(options: new DecisionTreeOptions { MaxDepth = 0, Alpha = 10 });
        tree.Train([Doc("a", "alpha", "A"), Doc("b", "beta", "B")]);
        tree.Reinforce("alpha", "B", 0.2);
        IReadOnlyList<ClassificationResult> before = tree.Predict("alpha");

        using var stream = new MemoryStream();
        ClassificationModelSerializer.Save(tree, stream);
        stream.Position = 0;
        DecisionTreeClassifier loaded = ClassificationModelSerializer.LoadDecisionTree(stream);

        Assert.Equal(
            before.Select(result => (result.Category, result.Probability)),
            loaded.Predict("alpha").Select(result => (result.Category, result.Probability)));
    }

    [Fact]
    public void VocabularyGateRenormalizesSurvivingCategories()
    {
        var gate = new VocabularyOverlapGate(
            new DistributionClassifier(new Dictionary<string, IReadOnlyList<ClassificationResult>>
            {
                ["alpha"] = [new("A", 0.7), new("B", 0.2), new("C", 0.1)],
            }),
            Tokenizer.Default,
            new Dictionary<string, HashSet<string>>
            {
                ["A"] = new(StringComparer.Ordinal) { "other" },
                ["B"] = new(StringComparer.Ordinal) { "alpha" },
                ["C"] = new(StringComparer.Ordinal) { "other" },
            });

        ClassificationResult result = Assert.Single(gate.Predict("alpha", limit: 1));

        Assert.Equal("B", result.Category);
        Assert.Equal(1, result.Probability, 12);
    }

    [Fact]
    public void BlockBootstrapMacroF1CountsAbstentionAsFalseNegative()
    {
        EvaluationIntervals intervals = OnlineEvaluationStatistics.BootstrapBlocks(
            [0, 0, 0],
            ["A", "A", "B"],
            ["A", null, "B"],
            resamples: 1,
            seed: 7);

        Assert.Equal(2.0 / 3.0, intervals.Accuracy.Lower, 12);
        Assert.Equal(5.0 / 6.0, intervals.MacroF1.Lower, 12);
        Assert.Equal(5.0 / 6.0, intervals.MacroF1.Upper, 12);
    }

    [Fact]
    public void MissingNumericFeatureMatchesExplicitZeroAfterStandardization()
    {
        var classifier = new LinearClassifier<NumericSample>(new NumericSource(), item => item.Category,
            options: new LinearClassifierOptions
            {
                Epochs = 100,
                LearningRate = 0.5,
                L2 = 0,
                MinDocumentFrequency = 1,
                Seed = 7,
                StandardizeNumericFeatures = true,
            });
        classifier.Train(
        [
            new NumericSample("a1", "A", 0),
            new NumericSample("a2", "A", 0),
            new NumericSample("b1", "B", 10),
            new NumericSample("b2", "B", 10),
        ]);

        var missing = classifier.Predict(new NumericSample("missing", "", null));
        var zero = classifier.Predict(new NumericSample("zero", "", 0));

        Assert.Equal(
            zero.Select(result => (result.Category, result.Probability)),
            missing.Select(result => (result.Category, result.Probability)));
    }

    [Fact]
    public void LinearStandardizationKeepsVeryLargeFiniteFeaturesInformative()
    {
        var classifier = new LinearClassifier<NumericSample>(new NumericSource(), item => item.Category,
            options: new LinearClassifierOptions
            {
                Epochs = 20,
                LearningRate = 0.5,
                L2 = 0,
                MinDocumentFrequency = 1,
                Seed = 7,
                StandardizeNumericFeatures = true,
            });
        classifier.Train(
        [
            new NumericSample("a1", "A", 1e200),
            new NumericSample("a2", "A", 1e200),
            new NumericSample("b1", "B", 2e200),
            new NumericSample("b2", "B", 2e200),
        ]);

        IReadOnlyList<ClassificationResult> a = classifier.Predict(new NumericSample("a", "", 1e200));
        IReadOnlyList<ClassificationResult> b = classifier.Predict(new NumericSample("b", "", 2e200));

        Assert.Equal("A", a[0].Category);
        Assert.Equal("B", b[0].Category);
        Assert.All(a.Concat(b), result => Assert.True(double.IsFinite(result.Probability)));
    }

    [Fact]
    public void CosineSimilarityStaysFiniteWhenFloatProductsOverflowOrUnderflow()
    {
        Assert.Equal(1f, VectorSimilarity.CosineSimilarity([1e20f], [1e20f]), 6);
        Assert.Equal(1f, VectorSimilarity.CosineSimilarity([1e-30f], [1e-30f]), 6);
        Assert.Equal(0f, VectorSimilarity.CosineSimilarity([1e20f], [0f]), 6);
        Assert.Equal(-1f, VectorSimilarity.CosineSimilarity([1e20f, 1e20f], [-1e20f, -1e20f]), 6);
    }

    [Fact]
    public void CentroidProbabilitiesStayFiniteForLargeFiniteVectors()
    {
        var classifier = new CentroidClassifier<VectorSample>(item => item.Vector, item => item.Category);
        classifier.Train([new VectorSample("A", [1e20f]), new VectorSample("B", [0f])]);

        IReadOnlyList<ClassificationResult> results = classifier.Predict(new float[] { 1e20f }.AsMemory());

        Assert.All(results, result => Assert.True(double.IsFinite(result.Probability)));
        Assert.Equal(1, results.Sum(result => result.Probability), 12);
        Assert.Equal("A", results[0].Category);
    }

    [Fact]
    public void ClassSpecificNaiveBayesUsesFractionalTokenWeights()
    {
        var classifier = new NaiveBayesClassifier(options: new NaiveBayesOptions { ClassSpecific = true });
        classifier.Train([Doc("a", "alpha", "A"), Doc("b", "beta", "B")]);

        var weighted = classifier.Predict([new WeightedToken("alpha", 0.01), new WeightedToken("beta", 1.0)]);
        var unweighted = classifier.Predict([WeightedToken.Full("alpha"), WeightedToken.Full("beta")]);

        Assert.NotEqual(
            unweighted.Select(result => result.Probability),
            weighted.Select(result => result.Probability));
        Assert.True(weighted.Single(result => result.Category == "B").Probability > 0.6);
        Assert.All(weighted, result => Assert.True(double.IsFinite(result.Probability)));
    }

    [Fact]
    public void PmiExpansionRespectsGlobalAndPerInputCaps()
    {
        SearchDocument[] corpus = Enumerable.Repeat(Doc("p", "alpha beta gamma delta", "A"), 4).ToArray();
        var capped = PmiTermExpander.LearnFrom(corpus, options: new PmiTermExpanderOptions
        {
            ContextWindowSize = 4,
            MinimumCoOccurrence = 1,
            MinimumNeighborWindowFrequency = 1,
            MaxWindowDensity = 1,
            MinimumPmi = -1,
            MaxTermsPerInputTerm = 3,
            MaxTotalTerms = 1,
        });
        var zero = PmiTermExpander.LearnFrom(corpus, options: new PmiTermExpanderOptions
        {
            ContextWindowSize = 4,
            MinimumCoOccurrence = 1,
            MinimumNeighborWindowFrequency = 1,
            MaxWindowDensity = 1,
            MinimumPmi = -1,
            MaxTermsPerInputTerm = 0,
            MaxTotalTerms = 8,
        });

        Assert.Single(capped.Expand(["alpha"]));
        Assert.Empty(zero.Expand(["alpha"]));
    }

    [Fact]
    public void ExtremePositiveNaiveBayesTemperatureProducesAFiniteDistribution()
    {
        var classifier = new NaiveBayesClassifier(options: new NaiveBayesOptions { Temperature = double.Epsilon });
        classifier.Train([Doc("a", "alpha beta gamma", "A"), Doc("b", "delta epsilon zeta", "B")]);

        IReadOnlyList<ClassificationResult> results = classifier.Predict("alpha beta gamma");

        Assert.All(results, result => Assert.True(double.IsFinite(result.Probability)));
        Assert.Equal(1, results.Sum(result => result.Probability), 12);
        Assert.Equal("A", results[0].Category);
        Assert.Equal(1, results[0].Probability, 12);
    }

    private sealed record NumericSample(string Id, string Category, double? Value);

    private sealed class NumericSource : IFeatureSource<NumericSample>
    {
        public IFeatureSet FeaturesOf(NumericSample item) => item.Value is { } value
            ? new FeatureSet(Array.Empty<string>(), new Dictionary<string, double> { ["x"] = value })
            : FeatureSet.Empty;
    }

    private sealed record VectorSample(string Category, float[] Vector);

    private sealed class DistributionClassifier(IReadOnlyDictionary<string, IReadOnlyList<ClassificationResult>> distributions)
        : ITextClassifier
    {
        public void Train(IEnumerable<SearchDocument> documents) { }

        public IReadOnlyList<ClassificationResult> Predict(
            string text,
            int limit = 3,
            IReadOnlySet<string>? excludedCategories = null) => distributions[text];

        public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null) =>
            distributions[text][0].Category;
    }

    private sealed class RecordingIncrementalClassifier : ITextClassifier, IIncrementalTextClassifier
    {
        public List<string[]> TrainSnapshots { get; } = [];
        public List<string> LearnedIds { get; } = [];

        public void Train(IEnumerable<SearchDocument> documents) =>
            TrainSnapshots.Add(documents.Select(document => document.Id).ToArray());

        public void Learn(SearchDocument document) => LearnedIds.Add(document.Id);

        public void Unlearn(SearchDocument document) { }

        public IReadOnlyList<ClassificationResult> Predict(
            string text,
            int limit = 3,
            IReadOnlySet<string>? excludedCategories = null) => [new("A", 1)];

        public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null) => "A";
    }
}
