using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public class VocabularyOverlapGateTests
{
    private static readonly SearchDocument[] Docs =
    {
        new("1", "alpha", Category: "A"),
        new("2", "beta", Category: "B"),
    };

    [Fact]
    public void FiltersCategoriesWithoutOverlap()
    {
        var inner = new NaiveBayesClassifier();
        inner.Train(Docs);
        var vocab = new Dictionary<string, HashSet<string>>
        {
            ["A"] = new HashSet<string> { "alpha" },
            ["B"] = new HashSet<string> { "beta" },
        };
        var gate = new VocabularyOverlapGate(inner, Tokenizer.Default, vocab);

        var results = gate.Predict("alpha", limit: 5);
        Assert.All(results, r => Assert.Equal("A", r.Category));
    }

    [Fact]
    public void EmptyText_ReturnsEmpty()
    {
        var inner = new NaiveBayesClassifier();
        inner.Train(Docs);
        var vocab = new Dictionary<string, HashSet<string>>
        {
            ["A"] = new HashSet<string> { "alpha" },
        };
        var gate = new VocabularyOverlapGate(inner, Tokenizer.Default, vocab);

        Assert.Empty(gate.Predict("", limit: 5));
    }

    [Fact]
    public void LimitNonPositive_ReturnsEmpty()
    {
        var inner = new NaiveBayesClassifier();
        inner.Train(Docs);
        var vocab = new Dictionary<string, HashSet<string>>
        {
            ["A"] = new HashSet<string> { "alpha" },
        };
        var gate = new VocabularyOverlapGate(inner, Tokenizer.Default, vocab);

        Assert.Empty(gate.Predict("alpha", limit: 0));
    }

    [Fact]
    public void NoOverlap_FiltersEveryCategory()
    {
        var inner = new NaiveBayesClassifier();
        inner.Train(Docs);
        var vocab = new Dictionary<string, HashSet<string>>
        {
            ["A"] = new HashSet<string> { "zzz" },
            ["B"] = new HashSet<string> { "yyy" },
        };
        var gate = new VocabularyOverlapGate(inner, Tokenizer.Default, vocab);

        Assert.Empty(gate.Predict("alpha", limit: 5));
    }

    [Fact]
    public void Predict_TruncatesToRequestedLimit()
    {
        var inner = new NaiveBayesClassifier();
        inner.Train(new[]
        {
            new SearchDocument("1", "alpha", Category: "A"),
            new SearchDocument("2", "alpha", Category: "C"),
        });
        var vocab = new Dictionary<string, HashSet<string>>
        {
            ["A"] = new HashSet<string> { "alpha" },
            ["C"] = new HashSet<string> { "alpha" },
        };
        var gate = new VocabularyOverlapGate(inner, Tokenizer.Default, vocab);

        var results = gate.Predict("alpha", limit: 1);

        Assert.Single(results);
        Assert.Equal(0.5, results[0].Probability, 5);
    }

    [Fact]
    public void PredictBest_WithNoOverlap_ReturnsNull()
    {
        var inner = new NaiveBayesClassifier();
        inner.Train(Docs);
        var vocab = new Dictionary<string, HashSet<string>>
        {
            ["A"] = new HashSet<string> { "zzz" },
        };
        var gate = new VocabularyOverlapGate(inner, Tokenizer.Default, vocab);

        Assert.Null(gate.PredictBest("alpha"));
    }

    [Fact]
    public void ConstructorOverloads_AcceptEveryVocabularyShape()
    {
        var inner = new NaiveBayesClassifier();
        inner.Train(Docs);
        var hashSetVocab = new Dictionary<string, HashSet<string>>
        {
            ["A"] = new HashSet<string> { "alpha" },
        };

        _ = new VocabularyOverlapGate(inner, Tokenizer.Default, (IReadOnlyDictionary<string, HashSet<string>>)hashSetVocab);
        _ = new VocabularyOverlapGate(inner, Tokenizer.Default, (IDictionary<string, HashSet<string>>)hashSetVocab);
        _ = new VocabularyOverlapGate(inner, Tokenizer.Default, new Dictionary<string, IReadOnlySet<string>>
        {
            ["A"] = new HashSet<string> { "alpha" },
        });
        _ = new VocabularyOverlapGate(inner, Tokenizer.Default, new Dictionary<string, IEnumerable<string>>
        {
            ["A"] = new[] { "alpha" },
        });
        _ = new VocabularyOverlapGate(inner, Tokenizer.Default, new Dictionary<string, HashSet<string>>(hashSetVocab));
    }

    [Fact]
    public void ToDictionary_NullValue_BecomesEmptyVocabulary()
    {
        var inner = new NaiveBayesClassifier();
        inner.Train(Docs);
        var vocab = new Dictionary<string, IEnumerable<string>>
        {
            ["A"] = null!,
        };
        var gate = new VocabularyOverlapGate(inner, Tokenizer.Default, vocab);

        Assert.Empty(gate.Predict("alpha", limit: 5));
    }
}

public class RecordingClassifierTests
{
    [Fact]
    public void RecordsLastPrediction()
    {
        var inner = new NaiveBayesClassifier();
        inner.Train(new[] { new SearchDocument("1", "alpha", Category: "A") });
        var recorder = new RecordingClassifier(inner);

        _ = recorder.Predict("alpha", limit: 3);
        Assert.NotEmpty(recorder.Last);
    }
}
