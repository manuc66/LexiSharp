using LexiSharp.Core;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public class QueryStrictParserTests
{
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal) { "title", "year", "kind" };

    [Fact]
    public void ParseStrict_ValidQuery_MatchesPermissiveParse()
    {
        const string query = "neural \"machine learning\" +required -excluded title:scope title:\"a phrase\" year:[2020 TO 2024] year:>=2023";

        var strict = QueryParser.ParseStrict(query, Tokenizer.Default, Fields);
        var permissive = QueryParser.Parse(query, Tokenizer.Default, Fields);

        Assert.Equal(permissive.FreeTerms, strict.FreeTerms);
        Assert.Equal(permissive.RequiredTerms, strict.RequiredTerms);
        Assert.Equal(permissive.ProhibitedTerms, strict.ProhibitedTerms);
        Assert.Equal(permissive.Phrases.Select(p => p.ToArray()), strict.Phrases.Select(p => p.ToArray()));
        Assert.Equal(permissive.ScopedTerms, strict.ScopedTerms);
        Assert.Equal(permissive.ScopedPhrases.Select(p => p.Terms.ToArray()), strict.ScopedPhrases.Select(p => p.Terms.ToArray()));
        Assert.Equal(permissive.Ranges, strict.Ranges);
    }

    [Theory]
    [InlineData("plain query")]
    [InlineData("+required -excluded")]
    [InlineData("+\"a phrase\" -\"another phrase\"")]
    [InlineData("pref* fuzzy~ fuzzy~0 fuzzy~2")]
    [InlineData("/mach.*/ title:/^mach/")]
    [InlineData("mach?ne pre*)")]
    [InlineData("")]
    public void ParseStrict_AcceptsValidSyntax(string query)
    {
        var parsed = QueryParser.ParseStrict(query, Tokenizer.Default, Fields);

        Assert.NotNull(parsed);
    }

    [Theory]
    [InlineData("find \"unterminated", 5, "closing")]
    [InlineData("\"\"", 0, "quoted phrase")]
    [InlineData("\"!!!\"", 0, "quoted phrase")]
    [InlineData("neural +", 7, "immediately after")]
    [InlineData("+ neural", 0, "immediately after")]
    [InlineData("++neural", 1, "another operator")]
    [InlineData("year:", 4, "after 'year:'")]
    [InlineData("unknown:x", 7, "unknown field")]
    [InlineData(":x", 0, "field name before ':'")]
    [InlineData("year:>", 5, "expected a value")]
    [InlineData("year:>=", 5, "expected a value")]
    [InlineData("year:> 2020", 5, "expected a value")]
    [InlineData("year:[2020 TO 2024", 5, "closing")]
    [InlineData("year:[2020 2024]", 6, "'TO'")]
    [InlineData("year:[TO 2024]", 6, "lower range bound")]
    [InlineData("year:[2020 TO]", 13, "upper range bound")]
    [InlineData("year:[2020 TO 2024]tail", 19, "whitespace after range")]
    [InlineData("year:[2020 TO 2021 TO 2022]", 19, "only one 'TO'")]
    [InlineData("catt~9", 4, "between 0 and 2")]
    [InlineData("catt~x", 5, "expected digits")]
    [InlineData("catt~2x", 6, "expected digits")]
    [InlineData("~bar", 0, "term before '~'")]
    [InlineData("a*", 0, "prefix expansion")]
    [InlineData("**", 0, "wildcard")]
    [InlineData("/foo", 0, "closing '/'")]
    [InlineData("/foo(/", 0, "invalid regular-expression")]
    [InlineData("title:-term", 6, "after 'title:'")]
    public void ParseStrict_ReportsPositionedError(string query, int position, string expectedText)
    {
        var exception = Assert.Throws<QueryParseException>(
            () => QueryParser.ParseStrict(query, Tokenizer.Default, Fields));

        Assert.Equal(position, exception.Position);
        Assert.Contains(expectedText, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"position {position}", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseStrict_ReportsOneBasedLineAndColumn()
    {
        const string query = "alpha\nbeta +";

        var exception = Assert.Throws<QueryParseException>(
            () => QueryParser.ParseStrict(query, Tokenizer.Default));

        Assert.Equal(11, exception.Position);
        Assert.Equal(2, exception.Line);
        Assert.Equal(6, exception.Column);
        Assert.Contains("line 2, column 6", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseStrict_WithoutFieldVocabulary_LeavesColonsAsText()
    {
        var parsed = QueryParser.ParseStrict("http://example.com", Tokenizer.Default);

        Assert.Equal(["http", "example", "com"], parsed.AllTerms);
    }

    [Fact]
    public void ParseStrict_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => QueryParser.ParseStrict(null!, Tokenizer.Default));
        Assert.Throws<ArgumentNullException>(() => QueryParser.ParseStrict("q", null!));
    }

    [Fact]
    public void ParseStrict_EmptyQuotedPhraseAfterOperator_IsRejected()
    {
        var exception = Assert.Throws<QueryParseException>(
            () => QueryParser.ParseStrict("-\"\"", Tokenizer.Default));

        Assert.Equal(1, exception.Position);
    }
}
