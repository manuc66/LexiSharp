using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class QueryAnalyzerSelectionTests
{
    private static (RankedTextSearchEngine Engine, LanguageAwareTokenizer Language) Fixture()
    {
        var french = new Tokenizer(new TokenizerOptions
        {
            FoldDiacritics = true,
            Stemmer = new FrenchStemmer(),
        });
        var language = LanguageAwareTokenizer.FrenchEnglish(Tokenizer.Default, french);
        var index = new InMemoryTextIndex(language);
        var engine = new RankedTextSearchEngine(index, new Bm25Scorer(), language);

        engine.Index(
        [
            new SearchDocument("fr1", "Le déploiement des chevaux dans la bibliothèque française"),
            new SearchDocument("en1", "The deployment of horses in the library"),
        ]);

        return (engine, language);
    }

    private static SearchOptions French(LanguageAwareTokenizer language, int limit = 10) =>
        new(Limit: limit) { QueryTokenizer = language.TokenizerFor("fr") };

    [Fact]
    public void ExplicitFrenchBranchMatchesUnaccentedFrenchQueries()
    {
        var (engine, language) = Fixture();

        // The heuristic falls back to English for an unaccented content word on its own.
        Assert.DoesNotContain(engine.Search("deploiement"), result => result.DocumentId == "fr1");

        var results = engine.Search("deploiement", French(language));

        Assert.Contains(results, result => result.DocumentId == "fr1");
        Assert.DoesNotContain(results, result => result.DocumentId == "en1");
    }

    [Fact]
    public void NullQueryTokenizerKeepsTheDefaultPagesAndScores()
    {
        var (engine, language) = Fixture();
        var baseline = engine.Search("chevaux", new SearchOptions(Limit: 10));
        var explicitNull = engine.Search("chevaux", new SearchOptions(Limit: 10) { QueryTokenizer = null });
        var english = engine.Search("chevaux", new SearchOptions(Limit: 10) { QueryTokenizer = language.TokenizerFor("en") });

        Assert.Equal(baseline.Select(result => result.DocumentId), explicitNull.Select(result => result.DocumentId));
        Assert.Equal(baseline.Select(result => result.Score), explicitNull.Select(result => result.Score));
        Assert.Equal(baseline.Select(result => result.DocumentId), english.Select(result => result.DocumentId));
    }

    [Fact]
    public void QueryTokenizerAppliesToLiteralStringSpanSearchIntoAndBoundPaths()
    {
        var (engine, language) = Fixture();
        var options = French(language, limit: 5);
        var expected = engine.Search("chevaux", options);

        Assert.Contains(expected, result => result.DocumentId == "fr1");

        var literal = options with { ParseQuerySyntax = false };
        var literalString = engine.Search("chevaux", literal);
        var literalSpan = ((ITextSearchEngine)engine).Search("chevaux".AsSpan(), literal);
        Assert.Equal(
            literalString.Select(result => result.DocumentId),
            literalSpan.Select(result => result.DocumentId));

        var buffer = new SearchResult[5];
        int count = engine.SearchInto("chevaux".AsSpan(), buffer, options);
        Assert.Equal(expected.Select(result => result.DocumentId), buffer.Take(count).Select(result => result.DocumentId));
        Assert.True(engine.EstimateCandidateCount("chevaux".AsSpan(), options) > 0);
        Assert.True(engine.TryGetQueryBound("chevaux", options, out _));
    }

    [Fact]
    public void NonSpanQueryTokenizerFallsBackToStringPlanWithSamePage()
    {
        var (engine, language) = Fixture();
        var wrapped = new NonSpanTokenizer(language.TokenizerFor("fr"));
        var options = new SearchOptions(Limit: 5) { QueryTokenizer = wrapped };

        var stringPage = engine.Search("chevaux", options);
        var spanPage = ((ITextSearchEngine)engine).Search("chevaux".AsSpan(), options);

        Assert.Contains(stringPage, result => result.DocumentId == "fr1");
        Assert.Equal(stringPage.Select(result => result.DocumentId), spanPage.Select(result => result.DocumentId));
    }

    private sealed class NonSpanTokenizer(ITokenizer inner) : ITokenizer
    {
        public IReadOnlyList<string> Tokenize(string text) => inner.Tokenize(text);

        public IReadOnlyList<string> Tokenize(ReadOnlySpan<char> text) => inner.Tokenize(text);

        public void TokenizeInto(ReadOnlySpan<char> text, List<string> destination) =>
            inner.TokenizeInto(text, destination);
    }
}
