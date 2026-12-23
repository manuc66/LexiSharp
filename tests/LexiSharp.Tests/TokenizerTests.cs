using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public class TokenizerTests
{
    private static readonly string[] LowercaseTokens = { "hello", "world", "this", "is", "net" };
    private static readonly string[] DiacriticFreeTokens = { "cafe", "deja", "vu", "facade", "nono" };
    private static readonly string[] SingleWordToken = { "word" };
    private static readonly string[] SingleCharKeptTokens = { "a", "b", "c", "word" };
    private static readonly string[] StopWordFreeTokens = { "quick", "brown", "fox", "lazy", "dog" };
    private static readonly string[] CustomStopWordTokens = { "baz", "qux" };
    private static readonly string[] BigramTokens = { "machine", "learning", "rocks", "machine learning", "learning rocks" };
    private static readonly string[] StemmedTokens = { "jump", "jump", "cat", "dog" };

    [Fact]
    public void Tokenize_LowercasesAndSplitsOnPunctuation()
    {
        var tokens = Tokenizer.Default.Tokenize("Hello, World! This is .NET C#.");

        // "C#" -> "c", discarded because single-character terms are dropped by default.
        Assert.Equal(LowercaseTokens, tokens);
    }

    [Fact]
    public void Tokenize_RemovesDiacritics()
    {
        var tokens = Tokenizer.Default.Tokenize("Café déjà vu façade ñoño");

        Assert.Equal(DiacriticFreeTokens, tokens);
    }

    [Fact]
    public void Tokenize_DropsSingleCharacterTokensByDefault()
    {
        var tokens = Tokenizer.Default.Tokenize("a b c word");

        Assert.Equal(SingleWordToken, tokens);
    }

    [Fact]
    public void Tokenize_KeepsSingleCharacterTokensWhenConfigured()
    {
        var tokenizer = new Tokenizer(new TokenizerOptions { KeepSingleCharTerms = true });

        var tokens = tokenizer.Tokenize("a b c word");

        Assert.Equal(SingleCharKeptTokens, tokens);
    }

    [Fact]
    public void Tokenize_EmptyAndNullInputProduceNoTokens()
    {
        Assert.Empty(Tokenizer.Default.Tokenize(""));
        Assert.Empty(Tokenizer.Default.Tokenize(null!));
        Assert.Empty(Tokenizer.Default.Tokenize("   ,,, , !!! "));
    }

    [Fact]
    public void Tokenize_RemovesStopWordsWhenEnabled()
    {
        var tokenizer = new Tokenizer(new TokenizerOptions { RemoveStopWords = true });

        var tokens = tokenizer.Tokenize("the quick brown fox and the lazy dog");

        Assert.Equal(StopWordFreeTokens, tokens);
    }

    [Fact]
    public void Tokenize_UsesCustomStopWords()
    {
        var tokenizer = new Tokenizer(new TokenizerOptions
        {
            RemoveStopWords = true,
            StopWords = StopWords.Create("foo", "bar"),
        });

        var tokens = tokenizer.Tokenize("foo baz bar qux");

        Assert.Equal(CustomStopWordTokens, tokens);
    }

    [Fact]
    public void Tokenize_GeneratesBigramsWhenConfigured()
    {
        var tokenizer = new Tokenizer(new TokenizerOptions { NGramMax = 2 });

        var tokens = tokenizer.Tokenize("machine learning rocks");

        Assert.Equal(
            BigramTokens,
            tokens);
    }

    [Fact]
    public void Tokenize_AppliesConsumerStemmerWhenConfigured()
    {
        var tokenizer = new Tokenizer(new TokenizerOptions { Stemmer = new SuffixStrippingStemmer() });

        var tokens = tokenizer.Tokenize("jumping jumped cats dogs");

        Assert.Equal(StemmedTokens, tokens);
    }

    [Fact]
    public void Normalize_HandlesMixedCaseWithAccents()
    {
        Assert.Equal("resume", Tokenizer.Normalize("Résumé"));
        Assert.Equal("e", Tokenizer.Normalize("É"));
        Assert.Equal("ae", Tokenizer.Normalize("Æ")); // ligature folded to its ASCII spelling
    }

    [Fact]
    public void BrowserUnicodeFallbackMatchesDesktopNormalization()
    {
        string[] samples =
        [
            "Résumé", "É", "Æ", "Œ", "œ", "Straße", "İstanbul", "Größere Äpfel",
            "naïve café", "Tiếng Việt", "Привет", "Αθήνα", "ǅ", "ﬁle", "①㍿",
            "e\u0301", "A\u030A", "Café naïve résumé", "Zertifikatsrotation",
            "renovación de tokens", "ricerca ibrida", "Índice invertido", "日本語", "🚀",
            "ΟΣ", "\u1100\u1161", "꟎", "꟱",
        ];

        foreach (string sample in samples)
            Assert.Equal(Tokenizer.Normalize(sample), Tokenizer.NormalizeSlowFallback(sample));
    }

    [Fact]
    public void IdentifiersAnalysis_KeepsSerialNumberAsSingleToken()
    {
        var options = new TokenizerOptions
        {
            WordJoiners = "-_.:/",
            RemoveStopWords = false,
            KeepSingleCharTerms = true,
            FoldDiacritics = false,
        };
        var tokenizer = new Tokenizer(options);

        var tokens = tokenizer.Tokenize("Serial number SN-12345-AB and ref A.B/C:9");

        Assert.Contains("sn-12345-ab", tokens);
        Assert.Contains("a.b/c:9", tokens);
    }
}