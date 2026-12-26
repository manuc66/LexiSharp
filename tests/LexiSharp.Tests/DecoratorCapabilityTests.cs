using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public class DecoratorCapabilityTests
{
    private static readonly SearchDocument[] Corpus =
    {
        new("1", "alpha one", Category: "A"),
        new("2", "alpha two", Category: "A"),
        new("3", "beta one", Category: "B"),
        new("4", "beta two", Category: "B"),
    };

    private static LinearClassifier TrainedLinear()
    {
        var classifier = new LinearClassifier(options: new LinearClassifierOptions
        {
            Epochs = 50,
            LearningRate = 0.5,
            L2 = 0,
            MinDocumentFrequency = 1,
            Seed = 7,
        });
        classifier.Train(Corpus);
        return classifier;
    }

    private static DecisionTreeClassifier TrainedTree()
    {
        var classifier = new DecisionTreeClassifier(options: new DecisionTreeOptions
        {
            MaxDepth = 0,
            MinDocumentsPerLeaf = 1,
        });
        classifier.Train(Corpus);
        return classifier;
    }

    [Fact]
    public void Linear_And_Tree_ExposeReinforcementThroughTheInterface()
    {
        LinearClassifier linear = TrainedLinear();
        DecisionTreeClassifier tree = TrainedTree();

        Assert.IsAssignableFrom<IReinforceableTextClassifier>(linear);
        Assert.IsAssignableFrom<IReinforceableTextClassifier>(tree);
    }

    [Fact]
    public void SynchronizedWrapper_ForwardsReinforcementOnLinear_WithoutClaimingIncremental()
    {
        using var classifier = new SynchronizedTextClassifier(TrainedLinear());

        Assert.True(classifier.SupportsReinforceable);
        Assert.True(classifier.SupportsTermWeighted);
        Assert.False(classifier.SupportsIncremental);

        classifier.Reinforce("alpha one", "B", 10);
        Assert.Equal("B", classifier.PredictBest("alpha one"));

        classifier.Unreinforce("alpha one", "B", 10);
        Assert.Equal("A", classifier.PredictBest("alpha one"));

        Assert.Throws<NotSupportedException>(
            () => classifier.Learn(new SearchDocument("9", "alpha", Category: "A")));
    }

    [Fact]
    public void SynchronizedWrapper_ForwardsReinforcementOnTree_WithoutClaimingIncremental()
    {
        using var classifier = new SynchronizedTextClassifier(TrainedTree());

        Assert.True(classifier.SupportsReinforceable);
        Assert.False(classifier.SupportsIncremental);

        classifier.Reinforce("alpha", "B", 10);
        Assert.Equal("B", classifier.PredictBest("alpha"));
    }

    [Fact]
    public void CalibratedClassifier_ForwardsReinforcementAndTermWeights()
    {
        LinearClassifier linear = TrainedLinear();
        var calibrated = new CalibratedClassifier(linear, new TemperatureCalibrator(1.0));

        Assert.IsAssignableFrom<IReinforceableTextClassifier>(calibrated);
        Assert.IsAssignableFrom<ITermWeightedClassifier>(calibrated);
        Assert.False(ClassifierCapabilities.IsIncremental(calibrated));
        Assert.True(ClassifierCapabilities.IsReinforceable(calibrated));
        Assert.True(ClassifierCapabilities.IsTermWeighted(calibrated));

        calibrated.Reinforce("alpha one", "B", 10);
        Assert.Equal("B", calibrated.PredictBest("alpha one"));
        Assert.Equal(
            linear.TermWeight("B", "alpha"),
            ((ITermWeightedClassifier)calibrated).TermWeight("B", "alpha"));
        Assert.False(calibrated.Predict("alpha one").Count == 0);
    }

    [Fact]
    public void CalibratedClassifier_ForwardsIncrementalLearningOnNaiveBayes()
    {
        var nb = new NaiveBayesClassifier();
        nb.Train(Corpus);
        var calibrated = new CalibratedClassifier(nb, new TemperatureCalibrator(1.0));

        Assert.True(ClassifierCapabilities.IsIncremental(calibrated));
        calibrated.Learn(new SearchDocument("5", "gamma", Category: "C"));
        Assert.Equal("C", calibrated.PredictBest("gamma"));
        calibrated.Unlearn(new SearchDocument("5", "gamma", Category: "C"));
    }

    [Fact]
    public void ConformalClassifier_ForwardsReinforcementAndIncrementalCapabilities()
    {
        LinearClassifier linear = TrainedLinear();
        var conformal = new ConformalClassifier<LinearClassifier>(linear);

        Assert.IsAssignableFrom<IReinforceableTextClassifier>(conformal);
        Assert.False(ClassifierCapabilities.IsIncremental(conformal));
        Assert.True(ClassifierCapabilities.IsReinforceable(conformal));

        conformal.Reinforce("alpha one", "B", 10);
        Assert.Equal("B", conformal.PredictBest("alpha one"));

        var nb = new NaiveBayesClassifier();
        nb.Train(Corpus);
        var incremental = new ConformalClassifier<NaiveBayesClassifier>(nb);
        Assert.True(ClassifierCapabilities.IsIncremental(incremental));
        incremental.Learn(new SearchDocument("5", "gamma", Category: "C"));
        Assert.Equal("C", incremental.PredictBest("gamma"));
    }

    [Fact]
    public void CalibratedClassifier_ForwardsContextualPrediction()
    {
        var nb = new NaiveBayesClassifier();
        nb.Train(Corpus);
        var blend = new BlendTextClassifier(new[]
        {
            new TextClassifierLane(nb, 1.0),
        });
        var calibrated = new CalibratedClassifier(blend, new TemperatureCalibrator(1.0));

        Assert.True(ClassifierCapabilities.IsContextual(calibrated));
        IReadOnlyList<ClassificationResult> results =
            calibrated.Predict("alpha one", BlendContext.Empty, limit: 2, excludedCategories: null);
        Assert.NotEmpty(results);
        Assert.Equal(2, results.Count);
    }

    [Fact]
    public void SynonymAndCorrectingDecorators_ForwardCapabilities()
    {
        var nb = new NaiveBayesClassifier();
        nb.Train(Corpus);
        var synonymous = new SynonymTextClassifier(nb, Tokenizer.Default, new SynonymMap().Add("alpha", "alpha"));
        var correcting = new CorrectingTextClassifier(
            nb,
            new DamerauLevenshteinTermCorrector(new[] { "alpha" }),
            new[] { "alpha" });

        Assert.IsAssignableFrom<IIncrementalTextClassifier>(synonymous);
        Assert.IsAssignableFrom<IReinforceableTextClassifier>(synonymous);
        Assert.IsAssignableFrom<IIncrementalTextClassifier>(correcting);
        Assert.IsAssignableFrom<IReinforceableTextClassifier>(correcting);

        Assert.True(ClassifierCapabilities.IsIncremental(synonymous));
        Assert.True(ClassifierCapabilities.IsReinforceable(correcting));
        synonymous.Learn(new SearchDocument("5", "gamma", Category: "C"));
        Assert.Equal("C", synonymous.PredictBest("gamma"));
    }
}
