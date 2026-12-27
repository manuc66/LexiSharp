using System.Globalization;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Property tests for the expressive filter tree, the filter-string language and query JSON:
/// parsing and printing must preserve semantics for every generated tree and document, and the
/// canonical encoders must be stable and total.
/// </summary>
public class ExpressiveFilterPropertiesTests
{
    private static readonly string[] Fields = ["kind", "year", "tag", "missing"];

    private static readonly string[] Values =
        ["article", "talk", "2020", "2023", "2024", "true", "false", "nlp", ""];

    private static readonly string[] QueryStrings =
        ["", "machine", "\"machine learning\"", "year:[2020 TO 2024]", "machine -draft", "line\nbreak", "quote\"here"];

    private static Gen<T> Pick<T>(IReadOnlyList<T> values) =>
        Gen.Choose(0, values.Count - 1).Select(index => values[index]);

    private static Gen<string?> OptionalValue() =>
        Gen.Choose(0, Values.Length).Select(index => index == Values.Length ? null : Values[index]);

    private static Gen<bool> Boolean() =>
        Gen.Choose(0, 1).Select(value => value == 1);

    private static Gen<FilterExpression> CompareLeaf() =>
        from field in Pick(Fields)
        from op in Gen.Choose(0, 6)
        from value in Pick(Values)
        select FilterExpression.Compare(field, (MetadataFilterOperator)op, value);

    private static Gen<FilterExpression> RangeLeaf() =>
        from field in Pick(Fields)
        from lower in OptionalValue()
        from upper in OptionalValue()
        from includeLower in Boolean()
        from includeUpper in Boolean()
        select FilterExpression.Range(field, lower, upper, includeLower, includeUpper);

    private static Gen<FilterExpression> Leaf() =>
        from kind in Gen.Choose(0, 1)
        from expression in kind == 0 ? CompareLeaf() : RangeLeaf()
        select expression;

    private static Gen<FilterExpression> FilterAtDepth(int depth) =>
        depth <= 0
            ? Leaf()
            : Gen.Choose(0, 4).SelectMany(kind => BuildAtDepth(kind, depth));

    private static Gen<FilterExpression> BuildAtDepth(int kind, int depth) => kind switch
    {
        0 => Leaf(),
        1 => FilterAtDepth(depth - 1).Select(FilterExpression.Not),
        2 => from left in FilterAtDepth(depth - 1)
             from right in FilterAtDepth(depth - 1)
             select FilterExpression.And(left, right),
        3 => from left in FilterAtDepth(depth - 1)
             from right in FilterAtDepth(depth - 1)
             select FilterExpression.Or(left, right),
        _ => from inner in FilterAtDepth(depth - 1)
             from outer in FilterAtDepth(depth - 1)
             select FilterExpression.And(inner, FilterExpression.Not(outer)),
    };

    private static Gen<SearchDocument> Document() =>
        from kind in OptionalValue()
        from year in OptionalValue()
        from tag in OptionalValue()
        from missing in OptionalValue()
        select new SearchDocument("doc", "text", BuildFields(kind, year, tag, missing));

    private static Dictionary<string, string> BuildFields(string? kind, string? year, string? tag, string? missing)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);

        if (kind is not null)
            fields["kind"] = kind;
        if (year is not null)
            fields["year"] = year;
        if (tag is not null)
            fields["tag"] = tag;
        if (missing is not null)
            fields["missing"] = missing;

        return fields;
    }

    private static Gen<string?> OptionalFilter() =>
        Gen.Choose(0, 4).SelectMany(index => index == 0
            ? Gen.Choose(0, 0).Select(_ => (string?)null)
            : FilterAtDepth(2).Select(expression => (string?)FilterString.Print(expression)));

    private static readonly Arbitrary<SearchDocument> Documents = Arb.From(Document());

    private static readonly Arbitrary<FilterExpression> Filters = Arb.From(FilterAtDepth(3));

    private static readonly Arbitrary<FilterExpression> ShallowFilters = Arb.From(FilterAtDepth(2));

    private static readonly Arbitrary<MetadataFilter> LeafFilters = Arb.From(
        from field in Pick(Fields)
        from op in Gen.Choose(0, 6)
        from value in Pick(Values)
        select new MetadataFilter(field, (MetadataFilterOperator)op, value));

    private static readonly Arbitrary<QueryRequest> Requests = Arb.From(
        from query in Pick(QueryStrings)
        from filter in OptionalFilter()
        from limit in Gen.Choose(0, 50)
        from offset in Gen.Choose(0, 50)
        from syntax in Boolean()
        select new QueryRequest
        {
            Query = query,
            Filter = filter,
            Limit = limit,
            Offset = offset,
            ParseQuerySyntax = syntax,
        });

    [Property(MaxTest = 300)]
    public Property FilterString_PrintParseRoundTrip_PreservesMatches() =>
        Prop.ForAll(Filters, Documents, (expression, document) =>
        {
            string printed = FilterString.Print(expression);
            FilterExpression parsed = FilterString.Parse(printed);
            bool originalMatches = expression.Matches(document);
            bool parsedMatches = parsed.Matches(document);

            if (parsedMatches != originalMatches || FilterString.Print(parsed) != printed)
            {
                string fields = document.Fields is null
                    ? "null"
                    : string.Join(";", document.Fields.Select(pair => $"{pair.Key}={pair.Value}"));
                throw new Exception(
                    $"printed={printed}; parsed={FilterString.Print(parsed)}; fields=[{fields}]; original={originalMatches}; parsedMatches={parsedMatches}");
            }

            return true;
        });

    [Property(MaxTest = 200)]
    public Property FilterExpression_DeMorgan() =>
        Prop.ForAll(ShallowFilters, ShallowFilters, Documents, (left, right, document) =>
            FilterExpression.Not(FilterExpression.And(left, right)).Matches(document)
                == FilterExpression.Or(FilterExpression.Not(left), FilterExpression.Not(right)).Matches(document));

    [Property(MaxTest = 200)]
    public Property FilterExpression_AndOrAgreeWithTruthTable() =>
        Prop.ForAll(ShallowFilters, ShallowFilters, Documents, (left, right, document) =>
        {
            bool l = left.Matches(document);
            bool r = right.Matches(document);

            return FilterExpression.And(left, right).Matches(document) == (l && r)
                && FilterExpression.Or(left, right).Matches(document) == (l || r)
                && FilterExpression.Not(left).Matches(document) == !l;
        });

    [Property(MaxTest = 300)]
    public Property QueryJson_CanonicalRoundTrip() =>
        Prop.ForAll(Requests, request =>
        {
            string json = QueryJson.Write(request);
            QueryRequest read = QueryJson.Read(json);

            return (read.Query ?? "") == (request.Query ?? "")
                && read.Limit == request.Limit
                && read.Offset == request.Offset
                && read.ParseQuerySyntax == request.ParseQuerySyntax
                && (read.Filter is null) == (request.Filter is null)
                && (request.Filter is null || FilterString.Print(FilterString.Parse(read.Filter!)) == FilterString.Print(FilterString.Parse(request.Filter)))
                && QueryJson.Write(read) == json;
        });

    [Property(MaxTest = 300)]
    public void FilterString_ArbitraryText_OnlyThrowsFormatException(NonNull<string> text)
    {
        try
        {
            FilterExpression expression = FilterString.Parse(text.Get);
            _ = FilterString.Print(expression);
        }
        catch (FormatException)
        {
            // Invalid filter syntax is the one permitted failure mode.
        }
    }

    [Property(MaxTest = 200)]
    public Property FilterExpression_CompareMatchesMetadataFilter() =>
        Prop.ForAll(LeafFilters, Documents, (filter, document) =>
            FilterExpression.Compare(filter).Matches(document) == filter.Matches(document));

    [Fact]
    public void QueryJson_InvariantCultureNumbersAreCanonical()
    {
        var request = new QueryRequest { Limit = 1234, Offset = 5 };
        string json = QueryJson.Write(request);

        Assert.Contains("\"limit\":1234", json, StringComparison.Ordinal);
        Assert.Equal(json, QueryJson.Write(QueryJson.Read(json)));
    }
}
