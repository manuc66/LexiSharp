using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public class FuzzyPatternTsetlinClassifierTests
{
    private static readonly SearchDocument[] Corpus =
    {
        new("1", "alpha one", Category: "A"),
        new("2", "alpha two", Category: "A"),
        new("3", "alpha three", Category: "A"),
        new("4", "beta one", Category: "B"),
        new("5", "beta two", Category: "B"),
        new("6", "beta three", Category: "B"),
        new("7", "gamma one", Category: "C"),
        new("8", "gamma two", Category: "C"),
        new("9", "gamma three", Category: "C"),
    };

    private static FuzzyPatternTsetlinOptions FastOptions(int seed = 7) => new()
    {
        ClausesPerClass = 8,
        Epochs = 20,
        VoteMargin = 6,
        Specificity = 64,
        MaxClauseLiterals = 16,
        MaxFuzzyFailures = 8,
        MaxFeatures = 128,
        Seed = seed,
    };

    private static FuzzyPatternTsetlinClassifier Trained(FuzzyPatternTsetlinOptions? options = null)
    {
        var classifier = new FuzzyPatternTsetlinClassifier(options: options ?? FastOptions());
        classifier.Train(Corpus);
        return classifier;
    }

    [Fact]
    public void Predict_ClassifiesTheThreeTopics()
    {
        FuzzyPatternTsetlinClassifier classifier = Trained();

        Assert.Equal("A", classifier.PredictBest("alpha three"));
        Assert.Equal("B", classifier.PredictBest("beta one"));
        Assert.Equal("C", classifier.PredictBest("gamma two"));
        Assert.Equal("A", classifier.PredictBest("alpha"));
        Assert.Equal("B", classifier.PredictBest("beta"));
        Assert.Equal("C", classifier.PredictBest("gamma"));
    }

    [Fact]
    public void DefaultOptions_ClassifyTheToyCorpus()
    {
        var classifier = new FuzzyPatternTsetlinClassifier();
        classifier.Train(Corpus);

        Assert.Equal("A", classifier.PredictBest("alpha three"));
        Assert.Equal("B", classifier.PredictBest("beta one"));
        Assert.Equal("C", classifier.PredictBest("gamma two"));
    }

    [Fact]
    public void Predict_ReturnsProbabilitiesThatSumToOne()
    {
        FuzzyPatternTsetlinClassifier classifier = Trained();

        IReadOnlyList<ClassificationResult> results = classifier.Predict("alpha three", limit: 3);

        Assert.Equal(3, results.Count);
        Assert.Equal(1.0, results.Sum(result => result.Probability), precision: 10);
        Assert.Equal("A", results[0].Category);
        Assert.True(results[0].Probability >= results[1].Probability);
        Assert.True(results[1].Probability >= results[2].Probability);
    }

    [Fact]
    public void Predict_Untrained_ReturnsNothing()
    {
        var classifier = new FuzzyPatternTsetlinClassifier();

        Assert.Empty(classifier.Predict("alpha"));
        Assert.Null(classifier.PredictBest("alpha"));
        Assert.Null(classifier.Explain("alpha"));
        Assert.Empty(classifier.Clauses);
        Assert.Equal("(untrained)", classifier.Describe());
    }

    [Fact]
    public void Predict_WithANonPositiveLimit_ReturnsNothing()
    {
        FuzzyPatternTsetlinClassifier classifier = Trained();

        Assert.Empty(classifier.Predict("alpha", limit: 0));
        Assert.Empty(classifier.Predict("alpha", limit: -1));
    }

    [Fact]
    public void Train_IgnoresDocumentsWithoutCategory()
    {
        var classifier = new FuzzyPatternTsetlinClassifier(options: FastOptions());
        classifier.Train(new[]
        {
            new SearchDocument("1", "alpha one", Category: "A"),
            new SearchDocument("2", "ignored text"),
            new SearchDocument("3", "alpha two", Category: "A"),
            new SearchDocument("4", "beta one", Category: "B"),
            new SearchDocument("5", "beta two", Category: "B"),
        });

        Assert.Equal(new[] { "A", "B" }, classifier.Categories);
        Assert.Equal("A", classifier.PredictBest("alpha one"));
        Assert.Equal("B", classifier.PredictBest("beta one"));
    }

    [Fact]
    public void Train_ReplacesPreviousModel()
    {
        var classifier = new FuzzyPatternTsetlinClassifier(options: FastOptions());
        classifier.Train(Corpus);
        Assert.Equal("A", classifier.PredictBest("alpha"));

        classifier.Train(new[]
        {
            new SearchDocument("1", "delta one", Category: "D"),
            new SearchDocument("2", "delta two", Category: "D"),
        });

        Assert.Equal(new[] { "D" }, classifier.Categories);
        Assert.Equal("D", classifier.PredictBest("delta one"));
        Assert.DoesNotContain(classifier.Predict("alpha"), result => result.Category == "A");
    }

    [Fact]
    public void Categories_AreSortedOrdinal()
    {
        var classifier = new FuzzyPatternTsetlinClassifier(options: FastOptions());
        classifier.Train(new[]
        {
            new SearchDocument("1", "alpha", Category: "z"),
            new SearchDocument("2", "beta", Category: "a"),
            new SearchDocument("3", "gamma", Category: "m"),
        });

        Assert.Equal(new[] { "a", "m", "z" }, classifier.Categories);
    }

    [Fact]
    public void Predict_ExcludingTheBestCategory_RenormalizesTheRest()
    {
        FuzzyPatternTsetlinClassifier classifier = Trained();

        IReadOnlyList<ClassificationResult> results = classifier.Predict(
            "alpha three",
            limit: 3,
            excludedCategories: new HashSet<string>(StringComparer.Ordinal) { "A" });

        Assert.DoesNotContain(results, result => result.Category == "A");
        Assert.Equal(1.0, results.Sum(result => result.Probability), precision: 10);
        Assert.NotEmpty(results);
    }

    [Fact]
    public void Predict_IsDeterministicForTheSameSeed()
    {
        FuzzyPatternTsetlinClassifier first = Trained(FastOptions(seed: 11));
        FuzzyPatternTsetlinClassifier second = Trained(FastOptions(seed: 11));

        IReadOnlyList<ClassificationResult> left = first.Predict("alpha three", limit: 3);
        IReadOnlyList<ClassificationResult> right = second.Predict("alpha three", limit: 3);

        Assert.Equal(left.Count, right.Count);

        for (int i = 0; i < left.Count; i++)
        {
            Assert.Equal(left[i].Category, right[i].Category);
            Assert.Equal(left[i].Probability, right[i].Probability, precision: 12);
        }

        Assert.Equal(first.Describe(), second.Describe());
    }

    [Fact]
    public void Clauses_AreBoundedAndExplainable()
    {
        FuzzyPatternTsetlinClassifier classifier = Trained();

        Assert.Equal(3 * 8, classifier.Clauses.Count);
        Assert.All(classifier.Clauses, clause =>
        {
            Assert.Contains(clause.Category, classifier.Categories);
            Assert.InRange(clause.Literals.Count, 0, 16);
        });

        string description = classifier.Describe();
        Assert.Contains("Category: A", description);
        Assert.Contains("clause 0:", description);

        ClassificationExplanation? explanation = classifier.Explain("alpha three");
        Assert.NotNull(explanation);
        Assert.Equal("A", explanation.Results[0].Category);
        Assert.Equal("FuzzyPatternTsetlin", Assert.Single(explanation.Lanes).Lane);
        Assert.Contains(explanation.Terms, term => term.Term == "alpha");
    }

    [Fact]
    public void Explain_IgnoredFeaturesAreNotTerms()
    {
        FuzzyPatternTsetlinClassifier classifier = Trained();

        ClassificationExplanation? explanation = classifier.Explain("alpha unknownword");

        Assert.NotNull(explanation);
        Assert.Contains(explanation.Terms, term => term.Term == "alpha");
        Assert.DoesNotContain(explanation.Terms, term => term.Term == "unknownword");
    }

    [Fact]
    public void Train_WithEmptyCorpus_LeavesModelUntrained()
    {
        var classifier = new FuzzyPatternTsetlinClassifier(options: FastOptions());
        classifier.Train(Array.Empty<SearchDocument>());

        Assert.Empty(classifier.Categories);
        Assert.Empty(classifier.Predict("anything"));
        Assert.Null(classifier.PredictBest("anything"));
    }

    [Fact]
    public void Train_WithDocumentsWithoutFeatures_StillPredictsUniformly()
    {
        var classifier = new FuzzyPatternTsetlinClassifier(options: FastOptions());
        classifier.Train(new[]
        {
            new SearchDocument("1", string.Empty, Category: "A"),
            new SearchDocument("2", string.Empty, Category: "B"),
        });

        IReadOnlyList<ClassificationResult> results = classifier.Predict("anything", limit: 2);

        Assert.Equal(2, results.Count);
        Assert.Equal(0.5, results[0].Probability, precision: 10);
        Assert.Equal(0.5, results[1].Probability, precision: 10);
        Assert.Equal("A", results[0].Category);
    }

    [Fact]
    public void Train_RespectsMaxFeatures()
    {
        var classifier = new FuzzyPatternTsetlinClassifier(options: new FuzzyPatternTsetlinOptions
        {
            ClausesPerClass = 2,
            Epochs = 1,
            MaxFeatures = 1,
            Seed = 7,
            Specificity = 8,
        });
        classifier.Train(new[]
        {
            new SearchDocument("1", "common alpha", Category: "A"),
            new SearchDocument("2", "common beta", Category: "B"),
        });

        ClassificationExplanation? explanation = classifier.Explain("common alpha");

        Assert.NotNull(explanation);
        Assert.Contains(explanation.Terms, term => term.Term == "alpha");
        Assert.DoesNotContain(explanation.Terms, term => term.Term == "common");
    }

    [Fact]
    public void Train_SupportsACustomFeatureSource()
    {
        var features = new PrefixFeatureSource();
        var classifier = new FuzzyPatternTsetlinClassifier(features, new FuzzyPatternTsetlinOptions
        {
            ClausesPerClass = 4,
            Epochs = 20,
            VoteMargin = 4,
            Specificity = 16,
            MaxClauseLiterals = 8,
            MaxFuzzyFailures = 4,
            Seed = 7,
        });
        classifier.Train(new[]
        {
            new SearchDocument("1", "red apple", Category: "Fruit"),
            new SearchDocument("2", "red cherry", Category: "Fruit"),
            new SearchDocument("3", "blue car", Category: "Vehicle"),
            new SearchDocument("4", "blue truck", Category: "Vehicle"),
        });

        Assert.Equal("Fruit", classifier.PredictBest("red apple"));
        Assert.Equal("Vehicle", classifier.PredictBest("blue car"));
    }

    [Fact]
    public void SparseFeedback_ClassifiesTheToyCorpusAndPersists()
    {
        FuzzyPatternTsetlinOptions options = FastOptions(seed: 11) with { FeedbackCandidateLimit = 32 };
        var classifier = new FuzzyPatternTsetlinClassifier(options: options);
        classifier.Train(Corpus);

        Assert.Equal("A", classifier.PredictBest("alpha three"));
        Assert.Equal("B", classifier.PredictBest("beta one"));
        Assert.Equal("C", classifier.PredictBest("gamma two"));

        using var stream = new MemoryStream();
        ClassificationModelSerializer.Save(classifier, stream);
        stream.Position = 0;
        var loaded = (FuzzyPatternTsetlinClassifier)ClassificationModelSerializer.Load(stream);

        Assert.Equal(classifier.Predict("alpha three", 3), loaded.Predict("alpha three", 3));
        Assert.Equal(classifier.Describe(), loaded.Describe());
    }

    [Fact]
    public void InvalidOptions_Throw()
    {
        Assert.Throws<ArgumentException>(() => new FuzzyPatternTsetlinClassifier(
            options: new FuzzyPatternTsetlinOptions { ClausesPerClass = 0 }));
        Assert.Throws<ArgumentException>(() => new FuzzyPatternTsetlinClassifier(
            options: new FuzzyPatternTsetlinOptions { Epochs = 0 }));
        Assert.Throws<ArgumentException>(() => new FuzzyPatternTsetlinClassifier(
            options: new FuzzyPatternTsetlinOptions { Temperature = 0 }));
        Assert.Throws<ArgumentException>(() => new FuzzyPatternTsetlinClassifier(
            options: new FuzzyPatternTsetlinOptions { FeedbackCandidateLimit = -1 }));
    }

    [Fact]
    public void SaveAndLoad_RoundTripsPredictionsAndClauses()
    {
        FuzzyPatternTsetlinClassifier classifier = Trained();
        using var stream = new MemoryStream();

        ClassificationModelSerializer.Save(classifier, stream);
        stream.Position = 0;

        var loaded = (FuzzyPatternTsetlinClassifier)ClassificationModelSerializer.Load(stream);

        Assert.Equal(classifier.Categories, loaded.Categories);
        Assert.Equal(classifier.Describe(), loaded.Describe());
        Assert.Equal(classifier.Clauses.Select(c => c.Literals.Count), loaded.Clauses.Select(c => c.Literals.Count));

        IReadOnlyList<ClassificationResult> expected = classifier.Predict("alpha three", limit: 3);
        IReadOnlyList<ClassificationResult> actual = loaded.Predict("alpha three", limit: 3);

        Assert.Equal(expected.Count, actual.Count);

        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Category, actual[i].Category);
            Assert.Equal(expected[i].Probability, actual[i].Probability, precision: 12);
        }

        stream.Position = 0;
        FuzzyPatternTsetlinClassifier typed = ClassificationModelSerializer.LoadFuzzyPatternTsetlin(stream);
        Assert.Equal(classifier.PredictBest("beta one"), typed.PredictBest("beta one"));
    }

    [Fact]
    public void LoadFuzzyPatternTsetlin_TruncatedStream_Throws()
    {
        FuzzyPatternTsetlinClassifier classifier = Trained();
        using var buffer = new MemoryStream();
        ClassificationModelSerializer.Save(classifier, buffer);
        byte[] bytes = buffer.ToArray();

        using var truncated = new MemoryStream(bytes[..^8]);
        Assert.ThrowsAny<Exception>(() => ClassificationModelSerializer.LoadFuzzyPatternTsetlin(truncated));
    }

    private sealed class PrefixFeatureSource : IFeatureSource<SearchDocument>
    {
        public IFeatureSet FeaturesOf(SearchDocument item)
        {
            var names = new List<string>();

            foreach (string token in Tokenizer.Default.Tokenize(item.Text))
                names.Add("tok:" + token);

            return new FeatureSet(names);
        }
    }
}
