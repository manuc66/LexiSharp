using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public class LanguageDetectionTests
{
    [Fact]
    public void DetectsFrenchSentence()
    {
        Assert.Equal("fr", LanguageAwareTokenizer.DetectFrenchEnglish(
            "Le développement de la bibliothèque est dans le dépôt avec les autres projets"));
    }

    [Fact]
    public void DetectsEnglishSentence()
    {
        Assert.Equal("en", LanguageAwareTokenizer.DetectFrenchEnglish(
            "The development of the library is in the repository with the other projects"));
    }

    [Fact]
    public void ShortText_FallsBackToMarkers()
    {
        // Too short for n-gram profiles; accent marker decides.
        Assert.Equal("fr", LanguageAwareTokenizer.DetectFrenchEnglish("déploiement"));
    }

    [Fact]
    public void EmptyText_DefaultsToEnglish()
    {
        Assert.Equal("en", LanguageAwareTokenizer.DetectFrenchEnglish(""));
    }

    [Fact]
    public void Tokenizer_ShortMarkerQuerySelectsAlternateTokenizer()
    {
        var tokenizer = LanguageAwareTokenizer.FrenchEnglish(Tokenizer.Default, new MarkerTokenizer());

        Assert.Contains("MarkerTokenizer", tokenizer.Tokenize("le chat"));
        Assert.DoesNotContain("MarkerTokenizer", tokenizer.Tokenize("the cat"));
    }

    [Theory]
    [InlineData("le", "fr")]
    [InlineData("les", "fr")]
    [InlineData("de", "fr")]
    [InlineData("le chat", "fr")]
    [InlineData("Les chats dorment", "fr")]
    [InlineData("de la", "fr")]
    [InlineData("the", "en")]
    [InlineData("the cat", "en")]
    [InlineData("desk", "en")]
    public void ShortTextMatchesMarkersAsWholeWords(string text, string expected)
    {
        Assert.Equal(expected, LanguageAwareTokenizer.DetectFrenchEnglish(text));
    }

    [Fact]
    public void AmbiguousShortWord_FallsBackToTheDefaultLanguage()
    {
        // "table" is a word in both languages; with no marker and no accent the detector has
        // nothing to choose on and returns the default. This is a tie, not an English detection.
        Assert.Equal("en", LanguageAwareTokenizer.DetectFrenchEnglish("table"));
    }

    [Theory]
    [InlineData("", "en")]
    [InlineData(" \t ", "en")]
    [InlineData("ÉÈÀÇ", "fr")]
    [InlineData("éèàçùôîë le la les", "fr")]
    [InlineData("aé", "fr")]
    [InlineData("a!", "en")]
    [InlineData("the and of to in is are for with on at by this that", "en")]
    public void MarkerAndGuardPaths(string text, string expected)
    {
        Assert.Equal(expected, LanguageAwareTokenizer.DetectFrenchEnglish(text));
    }

    [Fact]
    public void ProfileSimilarities_RanksFrenchAndEnglish()
    {
        // The real sentence exercises the profile path: a French sentence must score higher on the
        // French profile than the English one, and the reverse for the English sentence.
        string french = "Le développement de la bibliothèque est dans le dépôt avec les autres projets";
        string english = "The development of the library is in the repository with the other projects";

        Assert.Equal("fr", LanguageAwareTokenizer.DetectFrenchEnglish(french));
        Assert.Equal("en", LanguageAwareTokenizer.DetectFrenchEnglish(english));
    }

    [Fact]
    public void AnalysisLimit_DoesNotChangeTheDecision()
    {
        // Over 2 000 letters: both the counting pass and the emitting pass must stop at the cap.
        string longText = new string('a', 2_100)
            + " Le développement de la bibliothèque est dans le dépôt avec les autres projets";

        Assert.Equal("fr", LanguageAwareTokenizer.DetectFrenchEnglish(longText));
    }

    [Fact]
    public void Tokenizer_SpanOverload_SelectsTheAlternateTokenizer()
    {
        var tokenizer = LanguageAwareTokenizer.FrenchEnglish(Tokenizer.Default, new MarkerTokenizer());
        var english = "The development of the library is in the repository with the other projects";

        Assert.Equal(Tokenizer.Default.Tokenize(english), tokenizer.Tokenize(english.AsSpan()));

        // The accent path routes the same call to the alternate tokenizer, which tags its output.
        var french = tokenizer.Tokenize("déploiement".AsSpan());
        Assert.Contains("MarkerTokenizer", french);
    }

    [Fact]
    public void TokenizerFor_ReturnsTheConfiguredBranchAndKeepsDetection()
    {
        var french = new Tokenizer(new TokenizerOptions
        {
            FoldDiacritics = true,
            Stemmer = new FrenchStemmer(),
        });
        var language = LanguageAwareTokenizer.FrenchEnglish(Tokenizer.Default, french);

        Assert.Same(french, language.TokenizerFor("fr"));
        Assert.Same(french, language.TokenizerFor("FR"));
        Assert.Same(Tokenizer.Default, language.TokenizerFor("en"));
        Assert.Same(Tokenizer.Default, language.TokenizerFor("de"));
        Assert.Throws<ArgumentNullException>(() => language.TokenizerFor(null!));
        Assert.Throws<ArgumentException>(() => language.TokenizerFor(" "));
        Assert.Equal("en", LanguageAwareTokenizer.DetectFrenchEnglish("deploiement"));
        Assert.Equal(french.Tokenize("déploiement"), language.TokenizerFor("fr").Tokenize("deploiement"));
    }

    private sealed class MarkerTokenizer : ITokenizer
    {
        public IReadOnlyList<string> Tokenize(string text) => ["MarkerTokenizer"];

        public IReadOnlyList<string> Tokenize(ReadOnlySpan<char> text) => ["MarkerTokenizer"];

        public void TokenizeInto(ReadOnlySpan<char> text, List<string> destination) =>
            destination.Add("MarkerTokenizer");
    }
}
