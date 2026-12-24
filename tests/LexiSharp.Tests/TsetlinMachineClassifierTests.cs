using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public class TsetlinMachineClassifierTests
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

    private static TsetlinMachineOptions FastOptions(int seed = 7) => new()
    {
        ClausesPerClass = 64,
        Epochs = 20,
        VoteMargin = 12,
        Specificity = 32,
        MaxClauseLiterals = 16,
        MaxFeatures = 128,
        Seed = seed,
    };

    private static TsetlinMachineClassifier Trained(TsetlinMachineOptions? options = null)
    {
        var classifier = new TsetlinMachineClassifier(options: options ?? FastOptions());
        classifier.Train(Corpus);
        return classifier;
    }

    [Fact]
    public void Predict_ClassifiesTheThreeTopics()
    {
        TsetlinMachineClassifier classifier = Trained();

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
        var classifier = new TsetlinMachineClassifier();
        classifier.Train(Corpus);

        Assert.Equal("A", classifier.PredictBest("alpha three"));
        Assert.Equal("B", classifier.PredictBest("beta one"));
        Assert.Equal("C", classifier.PredictBest("gamma two"));
    }

    [Fact]
    public void Predict_ReturnsProbabilitiesThatSumToOne()
    {
        TsetlinMachineClassifier classifier = Trained();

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
        var classifier = new TsetlinMachineClassifier();

        Assert.Empty(classifier.Predict("alpha"));
        Assert.Null(classifier.PredictBest("alpha"));
        Assert.Null(classifier.Explain("alpha"));
        Assert.Empty(classifier.Clauses);
        Assert.Equal("(untrained)", classifier.Describe());
    }

    [Fact]
    public void Predict_WithANonPositiveLimit_ReturnsNothing()
    {
        TsetlinMachineClassifier classifier = Trained();

        Assert.Empty(classifier.Predict("alpha", limit: 0));
        Assert.Empty(classifier.Predict("alpha", limit: -1));
    }

    [Fact]
    public void Train_IgnoresDocumentsWithoutCategory()
    {
        var classifier = new TsetlinMachineClassifier(options: FastOptions());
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
        var classifier = new TsetlinMachineClassifier(options: FastOptions());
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
        var classifier = new TsetlinMachineClassifier(options: FastOptions());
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
        TsetlinMachineClassifier classifier = Trained();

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
        TsetlinMachineClassifier first = Trained(FastOptions(seed: 11));
        TsetlinMachineClassifier second = Trained(FastOptions(seed: 11));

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
        TsetlinMachineClassifier classifier = Trained();

        Assert.Equal(3 * 64, classifier.Clauses.Count);
        Assert.All(classifier.Clauses, clause =>
        {
            Assert.Contains(clause.Category, classifier.Categories);
            Assert.InRange(clause.Literals.Count, 0, 16);
            Assert.Equal(clause.Index % 2 != 0, clause.Negative);
        });

        string description = classifier.Describe();
        Assert.Contains("Category: A", description);
        Assert.Contains("clause 0:", description);
        Assert.Contains("clause 1 (-):", description);

        ClassificationExplanation? explanation = classifier.Explain("alpha three");
        Assert.NotNull(explanation);
        Assert.Equal("A", explanation.Results[0].Category);
        Assert.Equal("TsetlinMachine", Assert.Single(explanation.Lanes).Lane);
        Assert.Contains(explanation.Terms, term => term.Term == "alpha");
    }

    [Fact]
    public void Explain_IgnoredFeaturesAreNotTerms()
    {
        TsetlinMachineClassifier classifier = Trained();

        ClassificationExplanation? explanation = classifier.Explain("alpha unknownword");

        Assert.NotNull(explanation);
        Assert.Contains(explanation.Terms, term => term.Term == "alpha");
        Assert.DoesNotContain(explanation.Terms, term => term.Term == "unknownword");
    }

    [Fact]
    public void Train_WithEmptyCorpus_LeavesModelUntrained()
    {
        var classifier = new TsetlinMachineClassifier(options: FastOptions());
        classifier.Train(Array.Empty<SearchDocument>());

        Assert.Empty(classifier.Categories);
        Assert.Empty(classifier.Predict("anything"));
        Assert.Null(classifier.PredictBest("anything"));
    }

    [Fact]
    public void Train_WithDocumentsWithoutFeatures_StillPredictsUniformly()
    {
        var classifier = new TsetlinMachineClassifier(options: FastOptions());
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
        var classifier = new TsetlinMachineClassifier(options: new TsetlinMachineOptions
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
        var classifier = new TsetlinMachineClassifier(features, new TsetlinMachineOptions
        {
            ClausesPerClass = 8,
            Epochs = 20,
            VoteMargin = 4,
            Specificity = 16,
            MaxClauseLiterals = 8,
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
    public void DisallowingNegatedLiterals_RemovesThemFromEveryClause()
    {
        TsetlinMachineClassifier classifier = Trained(
            FastOptions() with { AllowNegatedLiterals = false });

        Assert.NotEmpty(classifier.Clauses);
        Assert.All(classifier.Clauses, clause =>
            Assert.DoesNotContain(clause.Literals, literal => literal.Negated));
    }

    [Fact]
    public void MaxNegatedLiteralsPerClause_CapsEveryClause()
    {
        TsetlinMachineClassifier classifier = Trained(
            FastOptions() with { MaxNegatedLiteralsPerClause = 1 });

        Assert.NotEmpty(classifier.Clauses);
        Assert.All(classifier.Clauses, clause =>
            Assert.InRange(clause.Literals.Count(literal => literal.Negated), 0, 1));
    }

    [Fact]
    public void InvalidOptions_Throw()
    {
        Assert.Throws<ArgumentException>(() => new TsetlinMachineClassifier(
            options: new TsetlinMachineOptions { ClausesPerClass = 0 }));
        Assert.Throws<ArgumentException>(() => new TsetlinMachineClassifier(
            options: new TsetlinMachineOptions { ClausesPerClass = 3 }));
        Assert.Throws<ArgumentException>(() => new TsetlinMachineClassifier(
            options: new TsetlinMachineOptions { Epochs = 0 }));
        Assert.Throws<ArgumentException>(() => new TsetlinMachineClassifier(
            options: new TsetlinMachineOptions { Temperature = 0 }));
        Assert.Throws<ArgumentException>(() => new TsetlinMachineClassifier(
            options: new TsetlinMachineOptions { MaxNegatedLiteralsPerClause = -1 }));
    }

    [Fact]
    public void SaveAndLoad_RoundTripsPredictionsAndClauses()
    {
        TsetlinMachineClassifier classifier = Trained();
        using var stream = new MemoryStream();

        ClassificationModelSerializer.Save(classifier, stream);
        stream.Position = 0;

        var loaded = (TsetlinMachineClassifier)ClassificationModelSerializer.Load(stream);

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
        TsetlinMachineClassifier typed = ClassificationModelSerializer.LoadTsetlinMachine(stream);
        Assert.Equal(classifier.PredictBest("beta one"), typed.PredictBest("beta one"));
    }

    [Fact]
    public void Untrained_RoundTripsUntrained()
    {
        var classifier = new TsetlinMachineClassifier(options: FastOptions());
        using var stream = new MemoryStream();

        ClassificationModelSerializer.Save(classifier, stream);
        stream.Position = 0;
        var loaded = ClassificationModelSerializer.LoadTsetlinMachine(stream);

        Assert.Empty(loaded.Categories);
        Assert.Empty(loaded.Predict("alpha"));
    }

    [Fact]
    public void LoadTsetlinMachine_TruncatedStream_Throws()
    {
        TsetlinMachineClassifier classifier = Trained();
        using var buffer = new MemoryStream();
        ClassificationModelSerializer.Save(classifier, buffer);
        byte[] bytes = buffer.ToArray();

        using var truncated = new MemoryStream(bytes[..^8]);
        Assert.ThrowsAny<Exception>(() => ClassificationModelSerializer.LoadTsetlinMachine(truncated));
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
