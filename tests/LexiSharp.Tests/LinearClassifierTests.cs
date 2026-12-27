using System.Collections.Concurrent;
using LexiSharp.Classification;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

public class LinearClassifierTests
{
    private static readonly SearchDocument[] Corpus =
    {
        new("1", "alpha one", Category: "A"),
        new("2", "alpha two", Category: "A"),
        new("3", "beta one", Category: "B"),
        new("4", "beta two", Category: "B"),
        new("5", "gamma one", Category: "C"),
        new("6", "gamma two", Category: "C"),
    };

    private static LinearClassifier Trained(LinearClassifierOptions? options = null)
    {
        var classifier = new LinearClassifier(options: options ?? new LinearClassifierOptions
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

    [Fact]
    public void Predict_ClassifiesTheThreeClasses()
    {
        var classifier = Trained();

        Assert.Equal("A", classifier.PredictBest("alpha one"));
        Assert.Equal("B", classifier.PredictBest("beta two"));
        Assert.Equal("C", classifier.PredictBest("gamma one"));
    }

    [Fact]
    public void Predict_ReturnsProbabilitiesThatSumToOne()
    {
        var classifier = Trained();

        var results = classifier.Predict("alpha one", limit: 3);

        Assert.Equal(3, results.Count);
        Assert.Equal(1.0, results.Sum(result => result.Probability), precision: 10);
        Assert.Equal("A", results[0].Category);
    }

    [Fact]
    public void Predict_ExcludingTheBestCategory_RenormalizesTheRest()
    {
        var classifier = Trained();

        var results = classifier.Predict(
            "alpha one",
            limit: 3,
            excludedCategories: new HashSet<string>(StringComparer.Ordinal) { "A" });

        Assert.DoesNotContain(results, result => result.Category == "A");
        Assert.Equal(1.0, results.Sum(result => result.Probability), precision: 10);
    }

    [Fact]
    public void Train_IsDeterministicWithTheSameSeed()
    {
        var first = Trained();
        var second = Trained();

        var left = first.Predict("alpha one", limit: 3);
        var right = second.Predict("alpha one", limit: 3);

        Assert.Equal(left.Count, right.Count);

        for (int i = 0; i < left.Count; i++)
        {
            Assert.Equal(left[i].Category, right[i].Category);
            Assert.Equal(left[i].Probability, right[i].Probability, precision: 12);
        }
    }

    [Fact]
    public void Predict_Untrained_ReturnsNothing()
    {
        var classifier = new LinearClassifier();

        Assert.Empty(classifier.Predict("alpha"));
        Assert.Null(classifier.PredictBest("alpha"));
    }

    [Fact]
    public void MinProbability_AbstainsOnAnAmbiguousInput()
    {
        var abstaining = new LinearClassifier(options: new LinearClassifierOptions
        {
            Epochs = 10,
            MinDocumentFrequency = 1,
            MinProbability = 0.9,
        });
        abstaining.Train(new[]
        {
            new SearchDocument("a", string.Empty, Category: "A"),
            new SearchDocument("b", string.Empty, Category: "B"),
        });

        Assert.Null(abstaining.PredictBest("anything"));

        var answering = new LinearClassifier(options: new LinearClassifierOptions
        {
            Epochs = 10,
            MinDocumentFrequency = 1,
            MinProbability = 0.4,
        });
        answering.Train(new[]
        {
            new SearchDocument("a", string.Empty, Category: "A"),
            new SearchDocument("b", string.Empty, Category: "B"),
        });

        Assert.NotNull(answering.PredictBest("anything"));
    }

    [Fact]
    public void IdfWeighting_StillClassifiesTheCorpus()
    {
        var classifier = Trained(new LinearClassifierOptions
        {
            Epochs = 50,
            LearningRate = 0.5,
            L2 = 0,
            MinDocumentFrequency = 1,
            Seed = 7,
            IdfWeighting = true,
        });

        Assert.Equal("A", classifier.PredictBest("alpha one"));
        Assert.Equal("B", classifier.PredictBest("beta two"));
        Assert.Equal("C", classifier.PredictBest("gamma one"));
    }

    [Fact]
    public void StandardizeNumericFeatures_ClassifiesAHugeScaleCorpus()
    {
        var classifier = new LinearClassifier<NumericSample>(
            new HourFeatures(),
            sample => sample.Category,
            options: new LinearClassifierOptions
            {
                Epochs = 100,
                LearningRate = 0.5,
                L2 = 0,
                MinDocumentFrequency = 1,
                Seed = 7,
                StandardizeNumericFeatures = true,
            });
        classifier.Train(new[]
        {
            new NumericSample("a1", "A", 1000),
            new NumericSample("a2", "A", 1100),
            new NumericSample("b1", "B", 2000),
            new NumericSample("b2", "B", 2100),
        });

        Assert.Equal("A", classifier.PredictBest(new NumericSample("q1", "", 1050)));
        Assert.Equal("B", classifier.PredictBest(new NumericSample("q2", "", 2050)));

        var results = classifier.Predict(new NumericSample("q1", "", 1050), limit: 2);
        Assert.All(results, result => Assert.True(double.IsFinite(result.Probability)));
    }

    private sealed record NumericSample(string Id, string Category, double Hour);

    private sealed class HourFeatures : IFeatureSource<NumericSample>
    {
        public IFeatureSet FeaturesOf(NumericSample item) =>
            new FeatureSet(
                Array.Empty<string>(),
                new Dictionary<string, double>(StringComparer.Ordinal) { ["hour"] = item.Hour });
    }

    [Fact]
    public void Train_WithNoLabelledDocumentLeavesAnUntrainedModel()
    {
        var classifier = new LinearClassifier();
        classifier.Train(new[]
        {
            new SearchDocument("1", "alpha", Category: null),
        });

        Assert.Empty(classifier.Predict("alpha"));
        Assert.Empty(classifier.TopFeatures("A"));
    }

    [Fact]
    public void ClassWeightsMustBeFiniteAndNonNegative()
    {
        Assert.Throws<ArgumentException>(() => new LinearClassifier(options: new LinearClassifierOptions
        {
            ClassWeights = new Dictionary<string, double> { ["A"] = -1 },
        }).Train(Corpus));

        Assert.Throws<ArgumentException>(() => new LinearClassifier(options: new LinearClassifierOptions
        {
            ClassWeights = new Dictionary<string, double> { ["A"] = double.NaN },
        }).Train(Corpus));
    }

    [Fact]
    public void SampleWeightsMustBeFiniteAndNonNegative()
    {
        var classifier = new LinearClassifier<SearchDocument>(
            new TextFeatureSource(),
            document => document.Category,
            _ => -1);

        Assert.Throws<ArgumentException>(() => classifier.Train(Corpus));
    }

    [Fact]
    public void ExcludingEveryCategoryReturnsNothing()
    {
        var classifier = Trained();

        Assert.Empty(classifier.Predict(
            "alpha",
            excludedCategories: new HashSet<string>(new[] { "A", "B", "C" })));
    }

    [Fact]
    public void Learn_RequiresACategory()
    {
        var classifier = Trained();

        Assert.Throws<ArgumentException>(() => classifier.Learn("alpha", null!));
    }

    [Fact]
    public void Learn_RejectsAZeroEffectiveWeight()
    {
        double weight = 1;
        var classifier = new LinearClassifier<SearchDocument>(
            new TextFeatureSource(),
            document => document.Category,
            _ => weight);
        classifier.Train(Corpus);
        weight = 0;

        Assert.Throws<ArgumentException>(() => classifier.Learn(Corpus[0]));
    }

    [Fact]
    public void TopFeatures_OnAnUntrainedModelIsEmptyAndNegativeCountIsClamped()
    {
        Assert.Empty(new LinearClassifier().TopFeatures("A"));

        var classifier = Trained();
        Assert.Empty(classifier.TopFeatures("A", count: -1));
    }

    [Fact]
    public void Learn_CanIntroduceACategoryTheModelNeverTrainedOn()
    {
        var classifier = Trained(new LinearClassifierOptions
        {
            Epochs = 50,
            LearningRate = 0.5,
            L2 = 0,
            MinDocumentFrequency = 1,
            Seed = 7,
            CorrectionWeight = 20,
        });

        long token = classifier.Learn("alpha alpha", "D");

        var results = classifier.Predict("alpha", limit: 10);

        Assert.Contains(results, result => result.Category == "D");
        Assert.Equal("D", classifier.PredictBest("alpha"));

        Assert.True(classifier.Unlearn(token));
        Assert.DoesNotContain(classifier.Predict("alpha", limit: 10), result => result.Category == "D");
    }

    [Fact]
    public void TheCorrectionWeightScalesTheLearnedMass()
    {
        double Probability(double correctionWeight)
        {
            var classifier = Trained(new LinearClassifierOptions
            {
                Epochs = 50,
                LearningRate = 0.5,
                L2 = 0,
                MinDocumentFrequency = 1,
                Seed = 7,
                CorrectionWeight = correctionWeight,
            });
            classifier.Learn("alpha", "D");

            return classifier.Predict("alpha", limit: 10)
                .Single(result => result.Category == "D").Probability;
        }

        Assert.True(Probability(2) > Probability(1));
    }

    [Fact]
    public void AnUnseenCategoryBiasCanCarryACategoryWithNoKnownFeature()
    {
        var classifier = Trained(new LinearClassifierOptions
        {
            Epochs = 50,
            LearningRate = 0.5,
            L2 = 0,
            MinDocumentFrequency = 1,
            Seed = 7,
            UnseenCategoryBias = 8,
        });

        long token = classifier.Learn("an-unknown-word", "D");

        Assert.Equal("D", classifier.PredictBest("an-unknown-word"));

        classifier.Unlearn(token);
        Assert.DoesNotContain(classifier.Predict("an-unknown-word", limit: 10), result => result.Category == "D");
    }

    [Fact]
    public void Train_ClearsTheCategoriesIntroducedByLearn()
    {
        var classifier = Trained();
        classifier.Learn("alpha", "D");

        classifier.Train(Corpus);

        Assert.DoesNotContain(classifier.Predict("alpha", limit: 10), result => result.Category == "D");
    }

    [Fact]
    public void TopFeatures_OnAVirtualCategoryIsEmptyRatherThanAnError()
    {
        var classifier = Trained();
        classifier.Learn("alpha", "D");

        Assert.Empty(classifier.TopFeatures("D"));
        Assert.Throws<ArgumentException>(() => classifier.TopFeatures("missing"));
    }

    [Fact]
    public void ForgetReinforcement_ClearsTheLearnLedgerAndVirtualCategories()
    {
        var classifier = Trained(new LinearClassifierOptions
        {
            Epochs = 50,
            LearningRate = 0.5,
            L2 = 0,
            MinDocumentFrequency = 1,
            Seed = 7,
            CorrectionWeight = 20,
        });

        long token = classifier.Learn("alpha", "D");
        Assert.Equal("D", classifier.PredictBest("alpha"));

        classifier.ForgetReinforcement();

        Assert.DoesNotContain(classifier.Predict("alpha", limit: 10), result => result.Category == "D");
        Assert.False(classifier.Unlearn(token));
        Assert.DoesNotContain(classifier.Predict("alpha", limit: 10), result => result.Category == "D");
        Assert.Equal("A", classifier.PredictBest("alpha one"));
    }

    [Fact]
    public void ForgetReinforcement_ForgetsTokensLearnedOnATrainedCategory()
    {
        var classifier = Trained(new LinearClassifierOptions
        {
            Epochs = 50,
            LearningRate = 0.5,
            L2 = 0,
            MinDocumentFrequency = 1,
            Seed = 7,
            CorrectionWeight = 20,
        });

        long token = classifier.Learn("gamma", "A");
        Assert.Equal("A", classifier.PredictBest("gamma one"));

        classifier.ForgetReinforcement();

        Assert.False(classifier.Unlearn(token));
        Assert.Equal("C", classifier.PredictBest("gamma one"));
    }

    [Fact]
    public void TheCorrectionWeightMustBePositiveAndFinite()
    {
        Assert.Throws<ArgumentException>(() => new LinearClassifier(options: new LinearClassifierOptions
        {
            CorrectionWeight = 0,
        }));
        Assert.Throws<ArgumentException>(() => new LinearClassifier(options: new LinearClassifierOptions
        {
            CorrectionWeight = -1,
        }));
        Assert.Throws<ArgumentException>(() => new LinearClassifier(options: new LinearClassifierOptions
        {
            CorrectionWeight = double.NaN,
        }));
    }

    [Fact]
    public void TopFeatures_ContainsTheClassTerm()
    {
        var classifier = Trained();

        var features = classifier.TopFeatures("A", count: 3);

        Assert.Contains(features, feature => feature.Feature == "alpha");
    }

    // A Learn that introduces a virtual category invalidates the effective category array. The
    // first readers after that mutation rebuild it concurrently, and the array and its index must
    // be published as one object rather than as two independent fields.
    [Fact]
    public void Predict_IsConsistentWhenReadersRebuildTheEffectiveCategories()
    {
        var classifier = Trained();
        var errors = new ConcurrentQueue<Exception>();
        long reads = 0;

        for (int round = 0; round < 200; round++)
        {
            classifier.Learn(
                "delta",
                "Virtual-" + round.ToString(System.Globalization.CultureInfo.InvariantCulture));

            Parallel.For(0, 8, _ =>
            {
                try
                {
                    Interlocked.Increment(ref reads);

                    if (classifier.PredictBest("alpha one") != "A")
                        throw new InvalidOperationException("A reader observed a torn category table.");
                }
                catch (Exception failure)
                {
                    errors.Enqueue(failure);
                }
            });
        }

        Assert.Empty(errors);
        Assert.Equal(200 * 8, reads);
    }

    [Fact]
    public void TermWeight_NullArguments_Throw()
    {
        var classifier = Trained();

        Assert.Throws<ArgumentNullException>(() => classifier.TermWeight(null!, "alpha"));
        Assert.Throws<ArgumentNullException>(() => classifier.TermWeight("A", null!));
    }

    [Fact]
    public void TermWeight_UnknownCategoryOrTerm_ReturnsZero()
    {
        var classifier = Trained();

        Assert.Equal(0, classifier.TermWeight("missing", "alpha"));
        Assert.Equal(0, classifier.TermWeight("A", "missing"));
    }

    [Fact]
    public void TopFeatures_NegativeCount_ClampsToZero()
    {
        var classifier = Trained();

        Assert.Empty(classifier.TopFeatures("A", count: -1));
    }

    [Fact]
    public void TopFeatures_Untrained_ReturnsEmpty()
    {
        Assert.Empty(new LinearClassifier().TopFeatures("A"));
    }

    [Fact]
    public void TopFeatures_UnknownTrainedCategory_Throws()
    {
        var classifier = Trained();

        Assert.Throws<ArgumentException>(() => classifier.TopFeatures("missing"));
    }

    [Fact]
    public void Train_NonFiniteClassWeight_Throws()
    {
        var classifier = new LinearClassifier(options: new LinearClassifierOptions
        {
            ClassWeights = new Dictionary<string, double> { ["A"] = double.NaN },
        });

        Assert.Throws<ArgumentException>(() => classifier.Train(Corpus));
    }

    [Fact]
    public void Train_NegativeClassWeight_Throws()
    {
        var classifier = new LinearClassifier(options: new LinearClassifierOptions
        {
            ClassWeights = new Dictionary<string, double> { ["A"] = -1 },
        });

        Assert.Throws<ArgumentException>(() => classifier.Train(Corpus));
    }
}
