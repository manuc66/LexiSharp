using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public sealed class CharNGramTokenizerTests
{
    private static CharNGramTokenizer Unpadded(int min = 3, int max = 3, bool includeOriginal = true) =>
        new(Tokenizer.Default, new CharNGramTokenizerOptions
        {
            NGramMin = min,
            NGramMax = max,
            PadWords = false,
            IncludeOriginalTerm = includeOriginal,
        });

    [Fact]
    public void Tokenize_EmitsTheTermThenItsGramsInSizeOrder()
    {
        IReadOnlyList<string> tokens = Unpadded(3, 4).Tokenize("hello");

        Assert.Equal(
            new[] { "hello", "hel", "ell", "llo", "hell", "ello" },
            tokens);
    }

    [Fact]
    public void Tokenize_WithoutTheOriginalTerm_EmitsOnlyGrams()
    {
        IReadOnlyList<string> tokens = Unpadded(3, 3, includeOriginal: false).Tokenize("hello");

        Assert.Equal(new[] { "hel", "ell", "llo" }, tokens);
    }

    [Fact]
    public void Tokenize_WithPadding_DistinguishesWordEdges()
    {
        var tokenizer = new CharNGramTokenizer(Tokenizer.Default, new CharNGramTokenizerOptions
        {
            NGramMin = 3,
            NGramMax = 3,
            PadWords = true,
        });

        IReadOnlyList<string> tokens = tokenizer.Tokenize("in");

        Assert.Equal(new[] { "in", " in", "in " }, tokens);
    }

    [Fact]
    public void Tokenize_OfATermShorterThanTheSmallestGram_EmitsNoGrams()
    {
        IReadOnlyList<string> tokens = Unpadded(4, 5).Tokenize("cat");

        Assert.Equal(new[] { "cat" }, tokens);
    }

    [Fact]
    public void Tokenize_ExpandsEveryTermOfTheWrappedTokenizer()
    {
        IReadOnlyList<string> tokens = Unpadded(3, 3, includeOriginal: false).Tokenize("abacus bulb");

        Assert.Equal(new[] { "aba", "bac", "acu", "cus", "bul", "ulb" }, tokens);
    }

    [Fact]
    public void Tokenize_SpanOverload_MatchesTheStringOne()
    {
        var tokenizer = Unpadded(3, 4);

        Assert.Equal(tokenizer.Tokenize("hello world"), tokenizer.Tokenize("hello world".AsSpan()));
    }

    [Fact]
    public void TokenizeInto_AppendsAfterWhatTheCallerAlreadyHas()
    {
        var tokenizer = Unpadded(3, 3, includeOriginal: false);
        var destination = new List<string> { "seed" };

        tokenizer.TokenizeInto("hello".AsSpan(), destination);

        Assert.Equal(new[] { "seed", "hel", "ell", "llo" }, destination);
    }

    [Fact]
    public void Tokenize_IsSafeForConcurrentUse()
    {
        var tokenizer = Unpadded(3, 5);

        Parallel.For(0, 64, _ => Assert.Equal(14, tokenizer.Tokenize("hello world").Count));
    }

    [Fact]
    public void Constructor_WithANullInner_UsesTheDefaultTokenizer()
    {
        var tokenizer = new CharNGramTokenizer();

        Assert.Same(Tokenizer.Default, tokenizer.Inner);
        Assert.Contains("hello", tokenizer.Tokenize("hello"));
    }

    [Fact]
    public void Constructor_WithAGramFloorBelowOne_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CharNGramTokenizer(options: new CharNGramTokenizerOptions { NGramMin = 0 }));
    }

    [Fact]
    public void Constructor_WithAMaximumBelowTheMinimum_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CharNGramTokenizer(options: new CharNGramTokenizerOptions { NGramMin = 4, NGramMax = 3 }));
    }

    [Fact]
    public void NaiveBayes_WrappedThisWay_StillReadsATyposDistinctiveTerm()
    {
        // The distinctive word is the only signal; everything else is shared filler, and the test
        // text misspells the distinctive word. The whole term is out of vocabulary, the grams are not.
        SearchDocument[] train =
        {
            new("b1", "invoice the the the form form", Category: "Billing"),
            new("b2", "invoice a a a form form", Category: "Billing"),
            new("s1", "delivery the the the form form", Category: "Shipping"),
            new("s2", "delivery a a a form form", Category: "Shipping"),
        };

        var model = new NaiveBayesClassifier(Unpadded(3, 5));
        model.Train(train);

        Assert.Equal("Billing", model.PredictBest("invoise the form"));
        Assert.Equal("Shipping", model.PredictBest("deliveri the form"));
    }
}
