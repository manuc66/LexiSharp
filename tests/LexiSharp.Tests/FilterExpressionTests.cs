using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Postgres;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class FilterExpressionTests
{
    private static readonly SearchDocument Article2023 = new(
        "a1",
        "vector search",
        new Dictionary<string, string>
        {
            ["kind"] = "article",
            ["year"] = "2023",
            ["title"] = "Machine Learning",
            ["active"] = "true",
        });

    private static readonly SearchDocument Talk2024 = new(
        "t1",
        "hybrid retrieval",
        new Dictionary<string, string>
        {
            ["kind"] = "talk",
            ["year"] = "2024",
            ["title"] = "Retrieval Talk",
            ["active"] = "false",
        });

    [Fact]
    public void AndOrNot_EvaluateLikeBooleanLogic()
    {
        var article = FilterExpression.Compare("kind", MetadataFilterOperator.Equal, "article");
        var recent = FilterExpression.Compare("year", MetadataFilterOperator.GreaterThanOrEqual, "2023");

        Assert.True((article & recent).Matches(Article2023));
        Assert.False((article & recent).Matches(Talk2024));
        Assert.True((article | recent).Matches(Talk2024));
        Assert.False((!article).Matches(Article2023));
        Assert.True(FilterExpression.Not(article).Matches(Talk2024));
    }

    [Fact]
    public void Not_OnAbsentField_PassesLikeNegatedFalse()
    {
        var missing = FilterExpression.Compare("absent", MetadataFilterOperator.Equal, "x");

        Assert.True(FilterExpression.Not(missing).Matches(Article2023));
        Assert.False(missing.Matches(Article2023));
    }

    [Fact]
    public void Range_SupportsInclusiveExclusiveAndOpenBounds()
    {
        var inclusive = FilterExpression.Range("year", "2023", "2024");
        var exclusive = FilterExpression.Range("year", "2023", "2024", includeLower: false, includeUpper: false);
        var open = FilterExpression.Range("year", "2024", null);

        Assert.True(inclusive.Matches(Article2023));
        Assert.False(exclusive.Matches(Article2023));
        Assert.False(open.Matches(Article2023));
        Assert.True(open.Matches(Talk2024));
        Assert.False(FilterExpression.Range("year", null, null).Matches(new SearchDocument("b", "x")));
    }

    [Fact]
    public void ProhibitedRange_IsNegatedAndAbsencePasses()
    {
        var prohibited = FilterExpression.Range(
            new FieldRange("year", "2023", "2023") { Operator = QueryTermOperator.Prohibited });

        Assert.False(prohibited.Matches(Article2023));
        Assert.True(prohibited.Matches(Talk2024));
        Assert.True(prohibited.Matches(new SearchDocument("b", "x")));
    }

    [Fact]
    public void For_TranslatesComparisonsAndBooleanOperators()
    {
        var fields = new Dictionary<string, string>
        {
            ["Kind"] = "kind",
            ["Year"] = "year",
            ["Title"] = "title",
        };
        var expression = FilterExpression.For<Document>(
            d => (d.Kind == "article" || d.Kind == "talk") && d.Year >= 2023 && !(d.Title == "Retrieval Talk"),
            fields);

        Assert.True(expression.Matches(Article2023));
        Assert.False(expression.Matches(Talk2024));
    }

    [Fact]
    public void For_UsesExplicitFieldMappingAndCapturedValues()
    {
        var fields = new Dictionary<string, string>
        {
            ["Kind"] = "kind",
            ["Year"] = "year",
            ["Title"] = "title",
        };
        int minimum = 2023;

        var expression = FilterExpression.For<Document>(
            d => d.Kind == "article" && d.Year >= minimum && d.Title.Contains("Machine"),
            fields);

        Assert.True(expression.Matches(Article2023));
        Assert.False(expression.Matches(Talk2024));
    }

    [Fact]
    public void For_SupportsReversedComparisonAndBoolComparison()
    {
        var fields = new Dictionary<string, string> { ["Year"] = "year", ["Active"] = "active" };

        var expression = FilterExpression.For<Document>(
            d => 2023 <= d.Year && d.Active == true,
            fields);

        Assert.True(expression.Matches(Article2023));
        Assert.False(expression.Matches(Talk2024));
    }

    [Fact]
    public void For_RejectsUnsupportedExpressionsAndMissingMappings()
    {
        Assert.Throws<NotSupportedException>(() => FilterExpression.For<Document>(d => d.Year + 1 > 2));
        Assert.Throws<NotSupportedException>(() => FilterExpression.For<Document>(d => d.Title.StartsWith("x")));
        Assert.Throws<NotSupportedException>(() => FilterExpression.For<Document>(
            d => d.Kind == "x",
            new Dictionary<string, string>()));
        Assert.Throws<NotSupportedException>(() => FilterExpression.For<Document>(d => d.Title == d.Kind));
        Assert.Throws<NotSupportedException>(() => FilterExpression.For<Document>(d => d.Year.ToString().StartsWith("2")));
    }

    [Fact]
    public void For_NullComparisons_TranslateToFieldExistence()
    {
        var fields = new Dictionary<string, string>
        {
            ["Title"] = "title",
            ["Note"] = "note",
        };
        string? captured = null;
        var present = new SearchDocument("p", "x", new Dictionary<string, string> { ["title"] = "" });
        var absent = new SearchDocument("a", "x");

        var titleNotNull = FilterExpression.For<Document>(d => d.Title != null, fields);
        var noteIsNull = FilterExpression.For<Document>(d => d.Note == null, fields);
        var capturedIsNull = FilterExpression.For<Document>(d => d.Note == captured, fields);
        var reversed = FilterExpression.For<Document>(d => null != d.Title, fields);

        Assert.True(titleNotNull.Matches(present));
        Assert.False(titleNotNull.Matches(absent));
        Assert.True(noteIsNull.Matches(present));
        Assert.False(noteIsNull.Matches(new SearchDocument("n", "x", new Dictionary<string, string> { ["note"] = "" })));
        Assert.True(capturedIsNull.Matches(present));
        Assert.True(reversed.Matches(present));
    }

    [Fact]
    public void For_CollectionContainsAndAny_MapToStringArrayFields()
    {
        var fields = new Dictionary<string, string>
        {
            ["Tags"] = "tags",
        };
        var document = new SearchDocument("d", "x", new Dictionary<string, string>
        {
            ["tags"] = "ml|deep-learning|nlp",
        });
        var absent = new SearchDocument("e", "x");

        var contains = FilterExpression.For<Document>(d => d.Tags.Contains("ml"), fields);
        var anyOr = FilterExpression.For<Document>(d => d.Tags.Any(tag => tag == "search" || tag == "nlp"), fields);
        var anyContains = FilterExpression.For<Document>(d => d.Tags.Any(tag => tag.Contains("learn")), fields);
        var none = FilterExpression.For<Document>(d => !d.Tags.Any(tag => tag == "vision"), fields);

        Assert.True(contains.Matches(document));
        Assert.False(contains.Matches(absent));
        Assert.True(anyOr.Matches(document));
        Assert.True(anyContains.Matches(document));
        Assert.True(none.Matches(document));
        Assert.False(FilterExpression.For<Document>(d => d.Tags.Contains("vision"), fields).Matches(document));
    }

    [Fact]
    public void For_CollectionContains_UsesCustomDelimiterAndCapturedCollectionValue()
    {
        var fields = new Dictionary<string, string> { ["Tags"] = "tags" };
        var delimiters = new Dictionary<string, char> { ["tags"] = ',' };
        string wanted = "nlp";
        var document = new SearchDocument("d", "x", new Dictionary<string, string> { ["tags"] = "ml,nlp" });

        var expression = FilterExpression.For<Document>(
            d => d.Tags.Contains(wanted),
            fields,
            delimiters);

        Assert.True(expression.Matches(document));
        Assert.False(expression.Matches(new SearchDocument("e", "x", new Dictionary<string, string> { ["tags"] = "ml|nlp" })));
    }

    [Fact]
    public void For_RejectsUnsupportedAnyPredicates()
    {
        var fields = new Dictionary<string, string> { ["Tags"] = "tags" };

        Assert.Throws<NotSupportedException>(() => FilterExpression.For<Document>(
            d => d.Tags.Any(tag => tag == "a" && tag == "b"), fields));
        Assert.Throws<NotSupportedException>(() => FilterExpression.For<Document>(
            d => d.Tags.Any(tag => tag.StartsWith("a")), fields));
        Assert.Throws<NotSupportedException>(() => FilterExpression.For<Document>(
            d => d.Tags.Any(tag => tag == null), fields));
    }

    [Fact]
    public void SearchOptions_Filter_IsAppliedBeforeScoring()
    {
        var index = new InMemoryTextIndex();
        index.Add(Article2023);
        index.Add(Talk2024);
        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());

        var expression = FilterExpression.Compare("kind", MetadataFilterOperator.Equal, "article");

        var results = engine.Search("vector hybrid", new SearchOptions { Filter = expression });

        Assert.Single(results);
        Assert.Equal("a1", results[0].DocumentId);

        var combined = engine.Search("vector hybrid", new SearchOptions
        {
            Filter = FilterExpression.Or(expression, FilterExpression.Compare("year", MetadataFilterOperator.GreaterThanOrEqual, "2023")),
        });
        Assert.Equal(2, combined.Count);
        Assert.True(new SearchOptions { Filter = expression }.HasFilters);
    }

    [Fact]
    public void SqlTranslation_RendersBooleanExpressionWithBoundParameters()
    {
        var expression = FilterString.Parse("kind = \"article\" OR NOT year >= 2023");
        var sql = PostgresMetadataFilterSql.Build(new SearchOptions { Filter = expression });

        Assert.StartsWith(" AND ", sql.Fragment, StringComparison.Ordinal);
        Assert.Contains(" OR ", sql.Fragment, StringComparison.Ordinal);
        Assert.Contains("NOT", sql.Fragment, StringComparison.Ordinal);
        Assert.Contains("COALESCE", sql.Fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("article", sql.Fragment, StringComparison.Ordinal);
        Assert.Contains(sql.Parameters, pair => pair.Key.EndsWith("_k", StringComparison.Ordinal) && pair.Value == "kind");
        Assert.Contains(sql.Parameters, pair => pair.Value == "article");
    }

    [Fact]
    public void PublicFactories_RejectNullArguments()
    {
        var expression = FilterExpression.MatchAll;

        Assert.Throws<ArgumentNullException>(() => expression.Matches(null!));
        Assert.Throws<ArgumentNullException>(() => FilterExpression.Compare((MetadataFilter)null!));
        Assert.Throws<ArgumentNullException>(() => FilterExpression.Range((FieldRange)null!));
        Assert.Throws<ArgumentNullException>(() => FilterExpression.Not(null!));
        Assert.Throws<ArgumentNullException>(() => _ = expression & null!);
        Assert.Throws<ArgumentNullException>(() => _ = null! & expression);
        Assert.Throws<ArgumentNullException>(() => _ = expression | null!);
        Assert.Throws<ArgumentNullException>(() => _ = null! | expression);
        Assert.Throws<ArgumentNullException>(() => FilterExpression.And((FilterExpression[])null!));
        Assert.Throws<ArgumentNullException>(() => FilterExpression.And(expression, null!));
        Assert.Throws<ArgumentNullException>(() => FilterExpression.Or((FilterExpression[])null!));
        Assert.Throws<ArgumentNullException>(() => FilterExpression.Or(expression, null!));
        Assert.Throws<ArgumentNullException>(() => FilterExpression.For<Document>((System.Linq.Expressions.Expression<Func<Document, bool>>)null!));
    }

    [Fact]
    public void MatchAllAndMatchNone_SimplifyAndEvaluate()
    {
        Assert.True(FilterExpression.MatchAll.Matches(Article2023));
        Assert.False(FilterExpression.MatchNone.Matches(Article2023));
        Assert.True(FilterExpression.And().Matches(Article2023));
        Assert.False(FilterExpression.Or().Matches(Article2023));
        Assert.Same(FilterExpression.MatchNone, FilterExpression.Not(FilterExpression.MatchAll));
        Assert.Same(FilterExpression.MatchAll, FilterExpression.Not(FilterExpression.MatchNone));
        Assert.True(FilterExpression.And(FilterExpression.MatchAll, FilterExpression.MatchAll).Matches(Article2023));
        Assert.False(FilterExpression.Or(FilterExpression.MatchNone, FilterExpression.MatchNone).Matches(Article2023));
        Assert.False(FilterExpression.And(FilterExpression.MatchNone, FilterExpression.MatchAll).Matches(Article2023));
        Assert.True(FilterExpression.Or(FilterExpression.MatchNone, FilterExpression.MatchAll).Matches(Article2023));
        Assert.Equal("TRUE", FilterExpression.MatchAll.ToString());
        Assert.Equal("FALSE", FilterExpression.MatchNone.ToString());
    }

    [Fact]
    public void For_MatchesNestedAndStaticValuesAndRejectsDeepTrees()
    {
        var fields = new Dictionary<string, string> { ["Title"] = "title", ["Kind"] = "kind" };

        var contains = FilterExpression.For<Document>(d => d.Title.Contains("Mach"), fields);
        Assert.True(contains.Matches(Article2023));

        var constant = FilterExpression.For<Document>(d => true);
        Assert.True(constant.Matches(Article2023));

        System.Linq.Expressions.Expression body = System.Linq.Expressions.Expression.Constant(true);
        var parameter = System.Linq.Expressions.Expression.Parameter(typeof(Document), "d");

        for (int i = 0; i < 70; i++)
            body = System.Linq.Expressions.Expression.Not(body);

        var deep = System.Linq.Expressions.Expression.Lambda<Func<Document, bool>>(body, parameter);
        Assert.Throws<NotSupportedException>(() => FilterExpression.For<Document>(deep));
    }

    private sealed class Document
    {
        public string Kind { get; set; } = string.Empty;

        public int Year { get; set; }

        public string Title { get; set; } = string.Empty;

        public bool Active { get; set; }

        public string? Note { get; set; }

        public string[] Tags { get; set; } = [];
    }
}
