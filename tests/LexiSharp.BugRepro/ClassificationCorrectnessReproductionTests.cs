using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Expansion;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.BugRepro;

public sealed class ClassificationCorrectnessReproductionTests
{
    [Fact]
    public void ML_005_DecisionTreeAlphaMustSurvivePersistence()
    {
        var tree = new DecisionTreeClassifier(options: new DecisionTreeOptions { MaxDepth = 0, Alpha = 10 });
        tree.Train([new SearchDocument("a", "alpha", Category: "A"), new SearchDocument("b", "beta", Category: "B")]);
        tree.Reinforce("alpha", "B", 0.2);
        IReadOnlyList<ClassificationResult> before = tree.Predict("alpha");

        using var stream = new MemoryStream();
        ClassificationModelSerializer.Save(tree, stream);
        stream.Position = 0;
        var loaded = ClassificationModelSerializer.LoadDecisionTree(stream);
        IReadOnlyList<ClassificationResult> after = loaded.Predict("alpha");

        Assert.Equal(before.Select(result => (result.Category, result.Probability)), after.Select(result => (result.Category, result.Probability)));
    }

    [Fact]
    public void ML_006_VocabularyGateMustRenormalizeSurvivors()
    {
        var gate = new VocabularyOverlapGate(
            new DistributionClassifier(new Dictionary<string, IReadOnlyList<ClassificationResult>>
            {
                ["alpha"] = [new("A", 0.7), new("B", 0.3)],
            }),
            Tokenizer.Default,
            new Dictionary<string, HashSet<string>>
            {
                ["A"] = new(StringComparer.Ordinal) { "other" },
                ["B"] = new(StringComparer.Ordinal) { "alpha" },
            });

        ClassificationResult result = Assert.Single(gate.Predict("alpha"));

        Assert.Equal("B", result.Category);
        Assert.Equal(1, result.Probability, 12);
    }

    [Fact]
    public void ML_007_BootstrapMacroF1MustCountAbstentions()
    {
        EvaluationIntervals intervals = OnlineEvaluationStatistics.BootstrapBlocks(
            [0, 0, 0],
            ["A", "A", "B"],
            ["A", null, "B"],
            resamples: 1,
            seed: 7);

        Assert.Equal(5.0 / 6.0, intervals.MacroF1.Lower, 12);
    }

    [Fact]
    public void ML_008_MissingNumericFeatureMustMatchExplicitZero()
    {
        var classifier = new LinearClassifier<NumericSample>(new NumericSource(), item => item.Category, options: new LinearClassifierOptions
        {
            Epochs = 100, LearningRate = 0.5, L2 = 0, MinDocumentFrequency = 1, Seed = 7,
            StandardizeNumericFeatures = true,
        });
        classifier.Train([
            new NumericSample("a1", "A", 0), new NumericSample("a2", "A", 0),
            new NumericSample("b1", "B", 10), new NumericSample("b2", "B", 10),
        ]);

        var missing = classifier.Predict(new NumericSample("m", "", null));
        var zero = classifier.Predict(new NumericSample("z", "", 0));

        Assert.Equal(zero.Select(result => (result.Category, result.Probability)), missing.Select(result => (result.Category, result.Probability)));
    }

    [Fact]
    public void ML_009_CosineMustStayFiniteForLargeFiniteVectors()
    {
        var classifier = new CentroidClassifier<VecItem>(item => item.Vector, item => item.Category);
        classifier.Train([new VecItem("A", [1e20f]), new VecItem("B", [0f])]);

        IReadOnlyList<ClassificationResult> results = classifier.Predict(new float[] { 1e20f }.AsMemory());

        Assert.All(results, result => Assert.True(double.IsFinite(result.Probability)));
        Assert.Equal(1, results.Sum(result => result.Probability), 6);
    }

    [Fact]
    public void ML_010_LinearStandardizationMustNotDropLargeFiniteFeature()
    {
        var classifier = new LinearClassifier<NumericSample>(new NumericSource(), item => item.Category, options: new LinearClassifierOptions
        {
            Epochs = 20, LearningRate = 0.5, L2 = 0, MinDocumentFrequency = 1, Seed = 7,
            StandardizeNumericFeatures = true,
        });
        classifier.Train([
            new NumericSample("a1", "A", 1e200), new NumericSample("a2", "A", 1e200),
            new NumericSample("b1", "B", 2e200), new NumericSample("b2", "B", 2e200),
        ]);

        string bestA = classifier.Predict(new NumericSample("a", "", 1e200))[0].Category;
        string bestB = classifier.Predict(new NumericSample("b", "", 2e200))[0].Category;

        Assert.NotEqual(bestA, bestB);
    }

    [Fact]
    public void ML_011_ClassSpecificNaiveBayesMustUseTokenWeights()
    {
        var classifier = new NaiveBayesClassifier(options: new NaiveBayesOptions { ClassSpecific = true });
        classifier.Train([new SearchDocument("a", "alpha", Category: "A"), new SearchDocument("b", "beta", Category: "B")]);

        var weighted = classifier.Predict([new WeightedToken("alpha", 0.01), new WeightedToken("beta", 1.0)]);
        var unweighted = classifier.Predict([WeightedToken.Full("alpha"), WeightedToken.Full("beta")]);

        Assert.NotEqual(weighted.Select(result => result.Probability), unweighted.Select(result => result.Probability));
    }

    [Fact]
    public void ML_012_PmiExpansionMustRespectBothCaps()
    {
        SearchDocument[] corpus = Enumerable.Repeat(new SearchDocument("p", "alpha beta gamma delta"), 4).ToArray();
        var capped = PmiTermExpander.LearnFrom(corpus, options: new PmiTermExpanderOptions
        {
            ContextWindowSize = 4, MinimumCoOccurrence = 1, MinimumNeighborWindowFrequency = 1,
            MaxWindowDensity = 1, MinimumPmi = -1, MaxTermsPerInputTerm = 3, MaxTotalTerms = 1,
        });
        var zero = PmiTermExpander.LearnFrom(corpus, options: new PmiTermExpanderOptions
        {
            ContextWindowSize = 4, MinimumCoOccurrence = 1, MinimumNeighborWindowFrequency = 1,
            MaxWindowDensity = 1, MinimumPmi = -1, MaxTermsPerInputTerm = 0, MaxTotalTerms = 8,
        });

        Assert.Single(capped.Expand(["alpha"]));
        Assert.Empty(zero.Expand(["alpha"]));
    }

    [Fact]
    public void ML_013_NaiveBayesTemperatureMustKeepProbabilitiesFinite()
    {
        var classifier = new NaiveBayesClassifier(options: new NaiveBayesOptions { Temperature = double.Epsilon });
        classifier.Train([
            new SearchDocument("a", "alpha beta gamma", Category: "A"),
            new SearchDocument("b", "delta epsilon zeta", Category: "B"),
        ]);

        IReadOnlyList<ClassificationResult> results = classifier.Predict("alpha beta gamma");

        Assert.All(results, result => Assert.True(double.IsFinite(result.Probability)));
        Assert.Equal(1, results.Sum(result => result.Probability), 12);
    }

    private sealed record NumericSample(string Id, string Category, double? Value);

    private sealed class NumericSource : IFeatureSource<NumericSample>
    {
        public IFeatureSet FeaturesOf(NumericSample item) => item.Value is { } value
            ? new FeatureSet(Array.Empty<string>(), new Dictionary<string, double> { ["x"] = value })
            : FeatureSet.Empty;
    }

    private sealed record VecItem(string Category, float[] Vector);

    private sealed class DistributionClassifier(IReadOnlyDictionary<string, IReadOnlyList<ClassificationResult>> distributions) : ITextClassifier
    {
        public void Train(IEnumerable<SearchDocument> documents) { }
        public IReadOnlyList<ClassificationResult> Predict(string text, int limit = 3, IReadOnlySet<string>? excludedCategories = null) => distributions[text];
        public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null) => distributions[text][0].Category;
    }
}
