using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

public class FilterStringTests
{
    [Fact]
    public void Parse_ReadsComparisonsAndConjunctions()
    {
        var filters = FilterString.Parse(
            "kind = \"article\" AND year >= 2023 AND title CONTAINS \"machine learning\" AND draft != true");

        Assert.Equal(4, filters.Count);
        Assert.Equal(new MetadataFilter("kind", MetadataFilterOperator.Equal, "article"), filters[0]);
        Assert.Equal(new MetadataFilter("year", MetadataFilterOperator.GreaterThanOrEqual, "2023"), filters[1]);
        Assert.Equal(new MetadataFilter("title", MetadataFilterOperator.Contains, "machine learning"), filters[2]);
        Assert.Equal(new MetadataFilter("draft", MetadataFilterOperator.NotEqual, "true"), filters[3]);
    }

    [Fact]
    public void Parse_UnquotedValuesAndCaseInsensitiveKeywords()
    {
        var filters = FilterString.Parse("year>2020 and kind=article and score<=9.5");

        Assert.Equal(3, filters.Count);
        Assert.Equal(MetadataFilterOperator.GreaterThan, filters[0].Operator);
        Assert.Equal(MetadataFilterOperator.Equal, filters[1].Operator);
        Assert.Equal(MetadataFilterOperator.LessThanOrEqual, filters[2].Operator);
    }

    [Fact]
    public void Parse_QuotedEscapes()
    {
        var filters = FilterString.Parse("note = \"a \\\"quoted\\\" value\\nnext\"");

        var filter = Assert.Single(filters);
        Assert.Equal("a \"quoted\" value\nnext", filter.Value);
    }

    [Fact]
    public void Parse_EmptyInput_ReturnsEmpty()
    {
        Assert.Empty(FilterString.Parse(""));
        Assert.Empty(FilterString.Parse("   \t"));
    }

    [Fact]
    public void Parse_InvalidSyntax_ThrowsPositionedFormatException()
    {
        var exception = Assert.Throws<FormatException>(() => FilterString.Parse("kind = article year > 2020"));

        Assert.Contains("position", exception.Message, StringComparison.Ordinal);
        Assert.Throws<FormatException>(() => FilterString.Parse("kind ="));
        Assert.Throws<FormatException>(() => FilterString.Parse("kind \"article\""));
        Assert.Throws<FormatException>(() => FilterString.Parse("kind = \"unterminated"));
    }

    [Fact]
    public void Print_RoundTripsThroughParse()
    {
        const string text = "kind = \"article\" AND year >= 2023 AND note CONTAINS \"a \\\"quote\\\"\"";

        var filters = FilterString.Parse(text);
        string canonical = FilterString.Print(filters);
        var reparsed = FilterString.Parse(canonical);

        Assert.Equal(filters, reparsed);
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
