using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class QueryRegexRangeTests
{
    private static readonly HashSet<string> Fields = new(["title", "year"], StringComparer.Ordinal);

    private static InMemoryTextIndex Index()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("1", "machine learning", Fields: new Dictionary<string, string> { ["year"] = "2020" }, TextFields: new Dictionary<string, string> { ["title"] = "Machine Guide" }));
        index.Add(new SearchDocument("2", "machine translation", Fields: new Dictionary<string, string> { ["year"] = "2023" }, TextFields: new Dictionary<string, string> { ["title"] = "Machine Notes" }));
        index.Add(new SearchDocument("3", "deep learning", Fields: new Dictionary<string, string> { ["year"] = "2024" }, TextFields: new Dictionary<string, string> { ["title"] = "Deep Guide" }));
        return index;
    }

    private static RankedTextSearchEngine Engine(InMemoryTextIndex index) =>
        new(index, new Bm25FScorer(), Tokenizer.Default);

    [Fact]
    public void Parse_Regex_RecordsARegexExpansion()
    {
        var parsed = QueryParser.Parse("hello /mach.*/", Tokenizer.Default);

        Assert.Equal(["hello"], parsed.FreeTerms);
        var expansion = Assert.Single(parsed.Expansions);
        Assert.Equal("mach.*", expansion.BaseTerm);
        Assert.Equal(QueryExpansionKind.Regex, expansion.Kind);
        Assert.True(parsed.HasExpansions);
    }

    [Fact]
    public void Parse_ScopedAndQualifiedRegex_RecordsFieldAndOperator()
    {
        var parsed = QueryParser.Parse("+title:/^mach/ -/^deep/", Tokenizer.Default, Fields);

        Assert.Equal(2, parsed.Expansions.Count);
        Assert.Equal("^mach", parsed.Expansions[0].BaseTerm);
        Assert.Equal("title", parsed.Expansions[0].Field);
        Assert.Equal(QueryTermOperator.Required, parsed.Expansions[0].Operator);
        Assert.Equal("^deep", parsed.Expansions[1].BaseTerm);
        Assert.Equal(QueryTermOperator.Prohibited, parsed.Expansions[1].Operator);
    }

    [Fact]
    public void Parse_InvalidRegex_StaysPlainText()
    {
        var parsed = QueryParser.Parse("/foo(/", Tokenizer.Default);

        Assert.Empty(parsed.Expansions);
        Assert.Equal(Tokenizer.Default.Tokenize("/foo(/"), parsed.FreeTerms);
    }

    [Fact]
    public void IsPlain_DoesNotTreatUrlsOrPathsAsRegex()
    {
        Assert.True(QueryParser.IsPlain("https://example.com/a/b", Fields));
        Assert.True(QueryParser.IsPlain("see /tmp/file", Fields));
        Assert.False(QueryParser.IsPlain("/mach.*/", Fields));
    }

    [Fact]
    public void Detect_ClassifiesRegexAndRangeFeatures()
    {
        Assert.Equal(QueryFeatures.RegexQueries, QuerySyntax.Detect("/mach.*/"));
        Assert.Equal(
            QueryFeatures.RangeQueries,
            QuerySyntax.Detect("year:[2020 TO 2024]", Fields));
        Assert.Equal(
            QueryFeatures.RangeQueries | QueryFeatures.RegexQueries,
            QuerySyntax.Detect("year:>=2020 /mach.*/", Fields));
    }

    [Fact]
    public void EnsureSupported_RefusesRegexAndRangeOnUnsupportedEngines()
    {
        var regex = Assert.Throws<NotSupportedException>(() =>
            QuerySyntax.EnsureSupported("/mach.*/", QueryFeatures.None, "FakeEngine"));
        Assert.Contains("regular-expression", regex.Message);

        var range = Assert.Throws<NotSupportedException>(() =>
            QuerySyntax.EnsureSupported("year:[2020 TO 2024]", QueryFeatures.None, "FakeEngine", Fields));
        Assert.Contains("field range", range.Message);
    }

    [Fact]
    public void Search_RegexMatchesWholeVocabularyTerms()
    {
        Assert.Empty(Engine(Index()).Search("/learn/"));

        var matched = Engine(Index()).Search("/learn.*/");

        Assert.Equal(["1", "3"], matched.Select(result => result.DocumentId));
    }

    [Fact]
    public void Search_RegexCanBeScopedAndNegated()
    {
        var engine = Engine(Index());

        var scoped = engine.Search("title:/^machine/", new SearchOptions(10, KnownFields: Fields));
        Assert.Equal(2, scoped.Count);

        var negated = engine.Search("-/^machine/", new SearchOptions(10, KnownFields: Fields));
        Assert.Contains(negated, result => result.DocumentId == "3");
        Assert.DoesNotContain(negated, result => result.DocumentId is "1" or "2");
    }

    [Fact]
    public void Parse_Range_RecordsBoundsAndInclusion()
    {
        var parsed = QueryParser.Parse("year:[2020 TO 2024]", Tokenizer.Default, Fields);

        var range = Assert.Single(parsed.Ranges);
        Assert.Equal("year", range.Field);
        Assert.Equal("2020", range.Lower);
        Assert.Equal("2024", range.Upper);
        Assert.True(range.IncludeLower);
        Assert.True(range.IncludeUpper);
        Assert.True(parsed.HasRanges);

        var exclusive = QueryParser.Parse("year:{2020 TO *}", Tokenizer.Default, Fields);
        var exclusiveRange = Assert.Single(exclusive.Ranges);
        Assert.False(exclusiveRange.IncludeLower);
        Assert.Null(exclusiveRange.Upper);
    }

    [Fact]
    public void Parse_RangeComparisons_ProduceOneSidedRanges()
    {
        var greater = Assert.Single(QueryParser.Parse("year:>=2023", Tokenizer.Default, Fields).Ranges);
        Assert.Equal("2023", greater.Lower);
        Assert.Null(greater.Upper);
        Assert.True(greater.IncludeLower);

        var less = Assert.Single(QueryParser.Parse("year:<2023", Tokenizer.Default, Fields).Ranges);
        Assert.Null(less.Lower);
        Assert.Equal("2023", less.Upper);
        Assert.False(less.IncludeUpper);
    }

    [Fact]
    public void Search_Range_GatesDocumentsAndCombinesWithTerms()
    {
        var engine = Engine(Index());
        var options = new SearchOptions(10, KnownFields: Fields);

        var inclusive = engine.Search("year:[2020 TO 2023]", options);
        Assert.Equal(["1", "2"], inclusive.Select(result => result.DocumentId));

        var exclusive = engine.Search("year:{2020 TO 2024}", options);
        Assert.Equal(["2"], exclusive.Select(result => result.DocumentId));

        var comparison = engine.Search("year:>=2023", options);
        Assert.Equal(["2", "3"], comparison.Select(result => result.DocumentId));

        var combined = engine.Search("machine year:[2023 TO 2024]", options);
        Assert.Equal(["2"], combined.Select(result => result.DocumentId));
    }

    [Fact]
    public void Search_Range_ComparesNumericallyWhenBothSidesAreNumbers()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("a", "one", Fields: new Dictionary<string, string> { ["year"] = "9" }));
        index.Add(new SearchDocument("b", "two", Fields: new Dictionary<string, string> { ["year"] = "10" }));

        var results = Engine(index).Search(
            "year:[2 TO 10]",
            new SearchOptions(10, KnownFields: Fields));

        Assert.Equal(["a", "b"], results.Select(result => result.DocumentId));
    }

    [Fact]
    public void Search_ProhibitedRange_ExcludesMatches()
    {
        var results = Engine(Index()).Search(
            "-year:[2020 TO 2023]",
            new SearchOptions(10, KnownFields: Fields));

        Assert.Equal(["3"], results.Select(result => result.DocumentId));
    }
}
