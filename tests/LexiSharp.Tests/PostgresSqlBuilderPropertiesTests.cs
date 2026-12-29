using System.Text;
using System.Text.RegularExpressions;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Core;
using LexiSharp.Postgres;
using Npgsql;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Properties for the pure PostgreSQL SQL builders: identifier quoting and validation, and the
/// metadata-filter predicate whose fragment carries bound parameters only.
/// </summary>
public class PostgresSqlBuilderPropertiesTests
{
    private static readonly string[] Fields = ["kind", "year", "tag", "Title", "field_1"];

    private static readonly string[] Values =
        ["article", "2023", "nlp", "it's", "DROP TABLE t", "x y", "zzz", ""];

    private static readonly char[] IdentifierAlphabet =
        ['a', 'Z', '7', '_', ' ', '"', '\'', ';', '-', '.', '/', '\n', '\r', '\t', '\\', 'é'];

    private static Gen<string> Identifier() =>
        from length in Gen.Choose(0, 8)
        from chars in Gen.Elements(IdentifierAlphabet).ArrayOf(length)
        select new string(chars);

    private static Gen<bool> Bool() =>
        from value in Gen.Choose(0, 1)
        select value == 1;

    private static bool ExpectedValid(string name) =>
        name.Length > 0 && name.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_');

    private static Gen<MetadataFilter> LeafFilter() =>
        from field in Gen.Elements(Fields)
        from op in Gen.Choose(0, 6)
        from value in Gen.Elements(Values)
        select new MetadataFilter(field, (MetadataFilterOperator)op, value);

    private static Gen<FieldRange> RangeFilter() =>
        from field in Gen.Elements(Fields)
        from lower in NullableValue()
        from upper in NullableValue()
        from includeLower in Bool()
        from includeUpper in Bool()
        select new FieldRange(field, lower, upper, includeLower, includeUpper);

    private static Gen<string?> NullableValue() =>
        Gen.Choose(0, Values.Length).Select(index => index == Values.Length ? null : Values[index]);

    private static Gen<FilterExpression> LeafExpression() =>
        from kind in Gen.Choose(0, 1)
        from expression in kind == 0
            ? LeafFilter().Select(FilterExpression.Compare)
            : RangeFilter().Select(FilterExpression.Range)
        select expression;

    private static Gen<FilterExpression> ExpressionAtDepth(int depth) =>
        depth <= 0
            ? LeafExpression()
            : Gen.Choose(0, 3).SelectMany(kind => kind switch
            {
                0 => LeafExpression(),
                1 => ExpressionAtDepth(depth - 1).Select(FilterExpression.Not),
                2 => from left in ExpressionAtDepth(depth - 1)
                     from right in ExpressionAtDepth(depth - 1)
                     select FilterExpression.And(left, right),
                _ => from left in ExpressionAtDepth(depth - 1)
                     from right in ExpressionAtDepth(depth - 1)
                     select FilterExpression.Or(left, right),
            });

    private static string ReferenceComparison(string comparison, string key, string value) =>
        "CASE WHEN (fields ->> @" + key + ") IS NOT NULL"
        + $" AND pg_input_is_valid((fields ->> @{key}), 'numeric')"
        + $" AND pg_input_is_valid(@{value}, 'numeric')"
        + $" THEN (fields ->> @{key})::numeric {comparison} (@{value})::numeric"
        + $" ELSE (fields ->> @{key}) COLLATE \"C\" {comparison} @{value} COLLATE \"C\" END";

    private static string ReferenceCondition(MetadataFilterOperator op, string key, string value) =>
        op switch
        {
            MetadataFilterOperator.Equal =>
                $"((fields ->> @{key}) COLLATE \"C\" = @{value} COLLATE \"C\")",
            MetadataFilterOperator.NotEqual =>
                $"((fields ->> @{key}) COLLATE \"C\" IS DISTINCT FROM @{value} COLLATE \"C\")",
            MetadataFilterOperator.Contains =>
                $"(strpos((fields ->> @{key}), @{value}) > 0)",
            MetadataFilterOperator.GreaterThan => ReferenceComparison(">", key, value),
            MetadataFilterOperator.LessThan => ReferenceComparison("<", key, value),
            MetadataFilterOperator.GreaterThanOrEqual => ReferenceComparison(">=", key, value),
            MetadataFilterOperator.LessThanOrEqual => ReferenceComparison("<=", key, value),
            _ => throw new InvalidOperationException(),
        };

    private static bool SameSql(PostgresMetadataFilterSql.FilterSql actual, PostgresMetadataFilterSql.FilterSql expected) =>
        actual.Fragment == expected.Fragment
        && actual.Parameters.SequenceEqual(expected.Parameters);

    private static void AssertSameSql(PostgresMetadataFilterSql.FilterSql actual, PostgresMetadataFilterSql.FilterSql expected)
    {
        Assert.Equal(expected.Fragment, actual.Fragment);
        Assert.Equal(expected.Parameters, actual.Parameters);
    }

    // ---- SafeIdentifier ----------------------------------------------------------------------

    private static string UnquoteIdentifier(string quoted)
    {
        var builder = new StringBuilder(quoted.Length);

        for (int i = 1; i < quoted.Length - 1; i++)
        {
            if (quoted[i] == '"')
            {
                if (i + 1 >= quoted.Length - 1 || quoted[i + 1] != '"')
                    throw new FormatException("A quote inside an identifier was not doubled.");

                builder.Append('"');
                i++;
            }
            else
            {
                builder.Append(quoted[i]);
            }
        }

        return builder.ToString();
    }

    [Property(MaxTest = 500)]
    public Property QuoteIdentifier_EscapesEmbeddedQuotesAndRoundTrips() =>
        Prop.ForAll(Arb.From(Identifier()), name =>
        {
            string quoted = SafeIdentifier.QuoteIdentifier(name);

            if (quoted.Length < 2 || quoted[0] != '"' || quoted[^1] != '"')
                return false;

            try
            {
                return UnquoteIdentifier(quoted) == name;
            }
            catch (FormatException)
            {
                return false;
            }
        });

    [Property(MaxTest = 500)]
    public Property QuoteValidated_AcceptsExactlyTheGuardAndQualifiesSchemaAndTable() =>
        Prop.ForAll(
            Arb.From(from first in Identifier() from second in Identifier() select (First: first, Second: second)),
            sample =>
            {
                bool firstValid = ExpectedValid(sample.First);
                bool secondValid = ExpectedValid(sample.Second);

                if (firstValid)
                {
                    if (SafeIdentifier.QuoteValidated(sample.First) != "\"" + sample.First + "\"")
                        return false;
                }
                else
                {
                    try
                    {
                        _ = SafeIdentifier.QuoteValidated(sample.First);
                        return false;
                    }
                    catch (ArgumentException)
                    {
                    }
                }

                if (firstValid && secondValid)
                    return SafeIdentifier.QualifiedTableName(sample.First, sample.Second)
                        == "\"" + sample.First + "\".\"" + sample.Second + "\"";

                try
                {
                    _ = SafeIdentifier.QualifiedTableName(sample.First, sample.Second);
                    return false;
                }
                catch (ArgumentException)
                {
                    return true;
                }
            });

    [Fact]
    public void SafeIdentifier_RejectsNullAndTrailingNewline()
    {
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => SafeIdentifier.IsValid(null!));
        Assert.Equal("name", exception.ParamName);
        Assert.False(SafeIdentifier.IsValid("lexisharp\n"));
        Assert.Equal("\"a\"\"b\"", SafeIdentifier.QuoteIdentifier("a\"b"));
    }

    [Fact]
    public void SafeIdentifier_UsesCultureInvariantLinearTimeRegexOptions()
    {
        Assert.Equal(
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
            SafeIdentifier.SafeNameRegexOptions);
    }

    // ---- PostgresMetadataFilterSql -----------------------------------------------------------

    [Fact]
    public void Build_EmptyInputsReturnNone()
    {
        Assert.Equal(string.Empty, PostgresMetadataFilterSql.Build((FilterExpression?)null).Fragment);
        Assert.Empty(PostgresMetadataFilterSql.Build((FilterExpression?)null).Parameters);
        Assert.Equal(string.Empty, PostgresMetadataFilterSql.Build((IReadOnlyList<MetadataFilter>?)null).Fragment);
        Assert.Empty(PostgresMetadataFilterSql.Build((IReadOnlyList<MetadataFilter>?)null).Parameters);
        Assert.Equal(string.Empty, PostgresMetadataFilterSql.Build(Array.Empty<MetadataFilter>()).Fragment);
        Assert.Empty(PostgresMetadataFilterSql.Build(Array.Empty<MetadataFilter>()).Parameters);
        Assert.Equal(string.Empty, PostgresMetadataFilterSql.Build(new SearchOptions()).Fragment);
        Assert.Empty(PostgresMetadataFilterSql.Build(new SearchOptions()).Parameters);
        Assert.Throws<ArgumentNullException>(() => PostgresMetadataFilterSql.Build((SearchOptions)null!));
    }

    [Property(MaxTest = 200)]
    public Property Build_FilterListEqualsExpressionAnd() =>
        Prop.ForAll(
            Arb.From(from count in Gen.Choose(1, 4) from filters in Gen.ArrayOf(LeafFilter(), count) select filters),
            filters =>
            {
                FilterExpression expression = FilterExpression.And(
                    filters.Select(FilterExpression.Compare).ToArray());

                return SameSql(
                    PostgresMetadataFilterSql.Build(filters),
                    PostgresMetadataFilterSql.Build(expression));
            });

    [Property(MaxTest = 200)]
    public Property Build_SearchOptionsCombinesLegacyFiltersAndExpression() =>
        Prop.ForAll(
            Arb.From(
                from filterCount in Gen.Choose(0, 3)
                from filters in Gen.ArrayOf(LeafFilter(), filterCount)
                from hasExpression in Bool()
                from expression in ExpressionAtDepth(2)
                select (Filters: filters, Expression: hasExpression ? expression : null)),
            sample =>
            {
                var options = new SearchOptions
                {
                    Filters = sample.Filters.Length == 0 ? null : sample.Filters,
                    Filter = sample.Expression,
                };
                FilterExpression? expected = null;

                if (sample.Filters.Length > 0)
                {
                    expected = FilterExpression.And(
                        sample.Filters.Select(FilterExpression.Compare).ToArray());
                }

                if (sample.Expression is not null)
                    expected = expected is null ? sample.Expression : FilterExpression.And(expected, sample.Expression);

                return SameSql(
                    PostgresMetadataFilterSql.Build(options),
                    PostgresMetadataFilterSql.Build(expected));
            });

    [Property(MaxTest = 200)]
    public Property Build_ComparisonLeafPinsItsOperatorAndParameters() =>
        Prop.ForAll(
            Arb.From(from filter in LeafFilter() select filter),
            filter =>
            {
                PostgresMetadataFilterSql.FilterSql sql = PostgresMetadataFilterSql.Build(
                    FilterExpression.Compare(filter));
                string expectedFragment = " AND COALESCE(("
                    + ReferenceCondition(filter.Operator, "mf0_k", "mf0_v")
                    + "), FALSE)";
                KeyValuePair<string, string>[] expectedParameters =
                [
                    new("mf0_k", filter.Field),
                    new("mf0_v", filter.Value),
                ];

                return sql.Fragment == expectedFragment
                    && sql.Parameters.SequenceEqual(expectedParameters);
            });

    [Property(MaxTest = 200)]
    public Property Build_RangeLeafPinsItsBoundsAndInclusivity() =>
        Prop.ForAll(
            Arb.From(from range in RangeFilter() select range),
            range =>
            {
                PostgresMetadataFilterSql.FilterSql sql = PostgresMetadataFilterSql.Build(
                    FilterExpression.Range(range));
                var parameters = new List<KeyValuePair<string, string>>
                {
                    new("mf0_k", range.Field),
                };
                string condition;

                if (range.Lower is null && range.Upper is null)
                {
                    condition = "((fields ->> @mf0_k) IS NOT NULL)";
                }
                else
                {
                    var bounds = new List<string>();

                    if (range.Lower is not null)
                    {
                        parameters.Add(new("mf0_l", range.Lower));
                        bounds.Add(
                            $"COALESCE(({ReferenceComparison(range.IncludeLower ? ">=" : ">", "mf0_k", "mf0_l")}), FALSE)");
                    }

                    if (range.Upper is not null)
                    {
                        parameters.Add(new("mf0_u", range.Upper));
                        bounds.Add(
                            $"COALESCE(({ReferenceComparison(range.IncludeUpper ? "<=" : "<", "mf0_k", "mf0_u")}), FALSE)");
                    }

                    condition = bounds.Count == 1 ? bounds[0] : "(" + string.Join(" AND ", bounds) + ")";
                }

                return sql.Fragment == " AND " + condition
                    && sql.Parameters.SequenceEqual(parameters);
            });

    [Property(MaxTest = 200)]
    public Property Build_BooleanNodesPinParenthesesAndJoins() =>
        Prop.ForAll(
            Arb.From(
                from kind in Gen.Choose(0, 2)
                from left in LeafFilter()
                from right in LeafFilter()
                select (Kind: kind, Left: left, Right: right)),
            sample =>
            {
                string leftCondition = "COALESCE(("
                    + ReferenceCondition(sample.Left.Operator, "mf0_k", "mf0_v")
                    + "), FALSE)";
                string rightCondition = "COALESCE(("
                    + ReferenceCondition(sample.Right.Operator, "mf1_k", "mf1_v")
                    + "), FALSE)";
                FilterExpression left = FilterExpression.Compare(sample.Left);
                FilterExpression right = FilterExpression.Compare(sample.Right);
                FilterExpression expression;
                string condition;
                KeyValuePair<string, string>[] expected =
                [
                    new("mf0_k", sample.Left.Field),
                    new("mf0_v", sample.Left.Value),
                    new("mf1_k", sample.Right.Field),
                    new("mf1_v", sample.Right.Value),
                ];

                if (sample.Kind == 0)
                {
                    expression = FilterExpression.And(left, right);
                    condition = "(" + leftCondition + " AND " + rightCondition + ")";
                }
                else if (sample.Kind == 1)
                {
                    expression = FilterExpression.Or(left, right);
                    condition = "(" + leftCondition + " OR " + rightCondition + ")";
                }
                else
                {
                    expression = FilterExpression.Not(left);
                    condition = "(NOT " + leftCondition + ")";
                    expected = expected[..2];
                }

                PostgresMetadataFilterSql.FilterSql sql = PostgresMetadataFilterSql.Build(expression);

                return sql.Fragment == " AND " + condition
                    && sql.Parameters.SequenceEqual(expected);
            });

    [Fact]
    public void Build_AllAndNoneRenderConstants()
    {
        PostgresMetadataFilterSql.FilterSql all = PostgresMetadataFilterSql.Build(FilterExpression.MatchAll);
        PostgresMetadataFilterSql.FilterSql none = PostgresMetadataFilterSql.Build(FilterExpression.MatchNone);

        Assert.Equal(" AND TRUE", all.Fragment);
        Assert.Empty(all.Parameters);
        Assert.Equal(" AND FALSE", none.Fragment);
        Assert.Empty(none.Parameters);
    }

    [Property(MaxTest = 250)]
    public Property Build_IsDeterministicAndKeepsCallerStringsOutOfTheFragment() =>
        Prop.ForAll(Arb.From(ExpressionAtDepth(3)), expression =>
        {
            PostgresMetadataFilterSql.FilterSql first = PostgresMetadataFilterSql.Build(expression);
            PostgresMetadataFilterSql.FilterSql second = PostgresMetadataFilterSql.Build(expression);

            if (!SameSql(first, second))
                return false;

            if (!first.Fragment.StartsWith(" AND ", StringComparison.Ordinal))
                return false;

            var keys = first.Parameters.Select(pair => pair.Key).ToList();

            if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Count)
                return false;

            var placeholders = Regex.Matches(first.Fragment, "@[A-Za-z0-9_]+")
                .Select(match => match.Value[1..])
                .ToHashSet(StringComparer.Ordinal);

            if (!placeholders.SetEquals(keys))
                return false;

            foreach (string field in Fields)
                if (first.Fragment.Contains(field, StringComparison.Ordinal))
                    return false;

            foreach (string value in Values)
                if (value.Length > 0 && first.Fragment.Contains(value, StringComparison.Ordinal))
                    return false;

            return true;
        });

    [Property(MaxTest = 200)]
    public Property Build_ApplyBindsEveryParameterInOrder() =>
        Prop.ForAll(Arb.From(ExpressionAtDepth(3)), expression =>
        {
            PostgresMetadataFilterSql.FilterSql sql = PostgresMetadataFilterSql.Build(expression);

            using var command = new NpgsqlCommand();
            sql.Apply(command);

            if (command.Parameters.Count != sql.Parameters.Count)
                return false;

            for (int i = 0; i < sql.Parameters.Count; i++)
            {
                if (command.Parameters[i].ParameterName != sql.Parameters[i].Key
                    || !Equals(command.Parameters[i].Value, sql.Parameters[i].Value))
                    return false;
            }

            return true;
        });
}
