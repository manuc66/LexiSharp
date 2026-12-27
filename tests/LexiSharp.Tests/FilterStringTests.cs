using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

public class FilterStringTests
{
    private static SearchDocument Article() => new(
        "a1",
        "machine learning",
        new Dictionary<string, string>
        {
            ["kind"] = "article",
            ["year"] = "2023",
            ["title"] = "machine learning",
            ["draft"] = "false",
        });

    [Fact]
    public void Parse_EvaluatesComparisonsAndConjunctions()
    {
        var expression = FilterString.Parse(
            "kind = \"article\" AND year >= 2023 AND title CONTAINS \"machine learning\" AND draft != true");

        Assert.True(expression.Matches(Article()));
        Assert.False(FilterString.Parse("kind = \"talk\"").Matches(Article()));
    }

    [Fact]
    public void Parse_SupportsOrNotAndParentheses()
    {
        var expression = FilterString.Parse(
            "(kind = article OR kind = talk) AND NOT year < 2023");

        Assert.True(expression.Matches(Article()));
        Assert.False(FilterString.Parse("NOT kind = article").Matches(Article()));
        Assert.True(FilterString.Parse("NOT missing = value").Matches(Article()));
        Assert.True(FilterString.Parse("kind = talk OR year = 2023").Matches(Article()));
        Assert.False(FilterString.Parse("kind = talk AND year = 2023").Matches(Article()));
    }

    [Fact]
    public void Parse_UnquotedValuesAndCaseInsensitiveKeywords()
    {
        Assert.True(FilterString.Parse("year>2020 and kind=article").Matches(Article()));
        Assert.True(FilterString.Parse("title contains machine").Matches(Article()));
        Assert.True(FilterString.Parse("kind != talk").Matches(Article()));
        Assert.True(FilterString.Parse("year EXISTS").Matches(Article()));
        Assert.False(FilterString.Parse("missing EXISTS").Matches(Article()));
    }

    [Fact]
    public void Parse_QuotedEscapes()
    {
        var expression = FilterString.Parse("note = \"a \\\"quoted\\\" value\\nnext\"");
        var document = new SearchDocument("1", "x", new Dictionary<string, string> { ["note"] = "a \"quoted\" value\nnext" });

        Assert.True(expression.Matches(document));
    }

    [Fact]
    public void Parse_EmptyInput_MatchesEverything()
    {
        Assert.True(FilterString.Parse("").Matches(Article()));
        Assert.True(FilterString.Parse("   \t").Matches(Article()));
    }

    [Fact]
    public void Parse_InvalidSyntax_ThrowsPositionedFormatException()
    {
        var exception = Assert.Throws<FormatException>(() => FilterString.Parse("kind = article year > 2020"));

        Assert.Contains("position", exception.Message, StringComparison.Ordinal);
        Assert.Throws<FormatException>(() => FilterString.Parse("kind ="));
        Assert.Throws<FormatException>(() => FilterString.Parse("kind \"article\""));
        Assert.Throws<FormatException>(() => FilterString.Parse("kind = \"unterminated"));
        Assert.Throws<FormatException>(() => FilterString.Parse("(kind = article"));
        Assert.Throws<FormatException>(() => FilterString.Parse("kind = article)"));
    }

    [Fact]
    public void Print_IsCanonicalAndRoundTrips()
    {
        string canonical = FilterString.Print(FilterString.Parse(
            "kind=article and (year>=2023 or draft != true)"));

        Assert.Equal("kind = \"article\" AND (year >= \"2023\" OR draft != \"true\")", canonical);
        Assert.Equal(canonical, FilterString.Print(FilterString.Parse(canonical)));

        string negated = FilterString.Print(FilterString.Parse("NOT (kind = article AND year >= 2023)"));
        Assert.Equal("NOT (kind = \"article\" AND year >= \"2023\")", negated);
        Assert.Equal(negated, FilterString.Print(FilterString.Parse(negated)));
    }

    [Fact]
    public void Print_RangeAndExistsRoundTrip()
    {
        var range = FilterExpression.Range("year", "2020", "2024");
        string text = FilterString.Print(range);

        Assert.Equal("year >= \"2020\" AND year <= \"2024\"", text);
        Assert.True(FilterString.Parse(text).Matches(new SearchDocument("d", "x", new Dictionary<string, string> { ["year"] = "2022" })));

        var exists = FilterExpression.Range("tag", null, null);
        Assert.Equal("tag EXISTS", FilterString.Print(exists));
        Assert.True(FilterString.Parse("tag EXISTS").Matches(new SearchDocument("d", "x", new Dictionary<string, string> { ["tag"] = "a" })));
    }

    [Fact]
    public void Print_FilterListRemainsAvailable()
    {
        var filters = new[]
        {
            new MetadataFilter("kind", MetadataFilterOperator.Equal, "article"),
            new MetadataFilter("year", MetadataFilterOperator.GreaterThanOrEqual, "2023"),
        };

        Assert.Equal("kind = \"article\" AND year >= \"2023\"", FilterString.Print(filters));
        Assert.Equal(string.Empty, FilterString.Print(Array.Empty<MetadataFilter>()));
    }

    [Fact]
    public void Print_QuotesNonBareFieldNamesAndEscapesValues()
    {
        var expression = FilterExpression.Compare("field with space", MetadataFilterOperator.Equal, "quote\"slash\\line\n");
        string printed = FilterString.Print(expression);

        Assert.StartsWith("\"field with space\" = ", printed, StringComparison.Ordinal);
        var doc = new SearchDocument("d", "x", new Dictionary<string, string>
        {
            ["field with space"] = "quote\"slash\\line\n",
        });

        Assert.True(FilterString.Parse(printed).Matches(doc));
    }

    [Fact]
    public void Parse_KeywordsAndBoundariesAndBooleanLiterals()
    {
        Assert.True(FilterString.Parse("TRUE").Matches(new SearchDocument("d", "x")));
        Assert.False(FilterString.Parse("FALSE").Matches(new SearchDocument("d", "x")));
        Assert.Throws<FormatException>(() => FilterString.Parse("x = 1 ANDY"));
        Assert.Throws<FormatException>(() => FilterString.Parse("x = 1 AND"));
        Assert.Throws<FormatException>(() => FilterString.Parse("x = 1 OR"));
        Assert.Throws<FormatException>(() => FilterString.Parse("NOT"));
        Assert.Throws<FormatException>(() => FilterString.Parse("\"\" = 1"));
    }

    [Fact]
    public void Parse_RejectsExcessiveDepthAndConditions()
    {
        string nested = new string('(', 70) + "x = 1" + new string(')', 70);
        Assert.Throws<FormatException>(() => FilterString.Parse(nested));

        string negated = string.Concat(Enumerable.Repeat("NOT ", 70)) + "x = 1";
        Assert.Throws<FormatException>(() => FilterString.Parse(negated));

        string many = string.Join(" AND ", Enumerable.Repeat("x = 1", 513));
        Assert.Throws<FormatException>(() => FilterString.Parse(many));
    }

    [Fact]
    public void NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => FilterString.Parse(null!));
        Assert.Throws<ArgumentNullException>(() => FilterString.Print((FilterExpression)null!));
        Assert.Throws<ArgumentNullException>(() => FilterString.Print((IReadOnlyList<MetadataFilter>)null!));
    }

    [Fact]
    public void MetadataFilter_GreaterThanOrEqualAndLessThanOrEqual_Match()
    {
        var greater = new MetadataFilter("year", MetadataFilterOperator.GreaterThanOrEqual, "2023");
        var less = new MetadataFilter("year", MetadataFilterOperator.LessThanOrEqual, "2023");

        Assert.True(greater.Matches(new SearchDocument("1", "x", Fields: new Dictionary<string, string> { ["year"] = "2023" })));
        Assert.False(greater.Matches(new SearchDocument("2", "x", Fields: new Dictionary<string, string> { ["year"] = "2022" })));
        Assert.True(less.Matches(new SearchDocument("1", "x", Fields: new Dictionary<string, string> { ["year"] = "2023" })));
        Assert.False(less.Matches(new SearchDocument("3", "x", Fields: new Dictionary<string, string> { ["year"] = "2024" })));
    }

    [Fact]
    public void MetadataFilter_ArrayOperators_MatchAnyElement()
    {
        var filter = new MetadataFilter(
            "tags", MetadataFilterOperator.GreaterThanOrEqual, "b", FieldType.StringArray);

        var document = new SearchDocument("1", "x", Fields: new Dictionary<string, string> { ["tags"] = "a|b|c" });

        Assert.True(filter.Matches(document));
    }
}
