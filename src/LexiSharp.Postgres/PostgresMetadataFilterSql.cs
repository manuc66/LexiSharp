using LexiSharp.Core;
using Npgsql;

namespace LexiSharp.Postgres;

/// <summary>
/// Translates <see cref="SearchOptions.Filters"/> and <see cref="SearchOptions.Filter"/> into a
/// parameterized SQL predicate over the shared <c>fields jsonb</c> column, so the SQL backends honor
/// the same filtering contract as the in-memory engines instead of silently ignoring it.
/// </summary>
/// <remarks>
/// The fragment is pure SQL with parameter placeholders only — names and values are parameters,
/// never interpolated. Semantics mirror <see cref="MetadataFilter.Matches"/> and
/// <see cref="FilterExpression.Matches"/>: comparisons are numeric when both sides are valid
/// <c>numeric</c> input and ordinal otherwise; an absent field fails positive comparisons and passes
/// <c>!=</c> / <c>NOT</c>; <c>AND</c>, <c>OR</c> and <c>NOT</c> are grouped as in the C# tree.
/// </remarks>
internal static class PostgresMetadataFilterSql
{
    /// <summary>A SQL fragment (leading <c>" AND ..."</c>, or empty) plus the parameters it needs.</summary>
    internal readonly record struct FilterSql(string Fragment, IReadOnlyList<KeyValuePair<string, string>> Parameters)
    {
        /// <summary>No filters: an empty fragment and no parameters.</summary>
        public static readonly FilterSql None = new(string.Empty, Array.Empty<KeyValuePair<string, string>>());

        /// <summary>Binds the fragment's parameters to a command. Call once per command that embeds <see cref="Fragment"/>.</summary>
        public void Apply(NpgsqlCommand command)
        {
            for (int i = 0; i < Parameters.Count; i++)
                command.Parameters.AddWithValue(Parameters[i].Key, Parameters[i].Value);
        }
    }

    /// <summary>Builds the predicate for a full <see cref="SearchOptions"/> filter set.</summary>
    public static FilterSql Build(SearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        FilterExpression? expression = null;

        if (options.Filters is { Count: > 0 } filters)
        {
            var leaves = new FilterExpression[filters.Count];

            for (int i = 0; i < filters.Count; i++)
                leaves[i] = FilterExpression.Compare(filters[i]);

            expression = FilterExpression.And(leaves);
        }

        if (options.Filter is not null)
        {
            expression = expression is null
                ? options.Filter
                : FilterExpression.And(expression, options.Filter);
        }

        return Build(expression);
    }

    /// <summary>Builds the <c>" AND ..."</c> predicate for the given filters, or <see cref="FilterSql.None"/>.</summary>
    public static FilterSql Build(IReadOnlyList<MetadataFilter>? filters)
    {
        if (filters is null || filters.Count == 0)
            return FilterSql.None;

        var leaves = new FilterExpression[filters.Count];

        for (int i = 0; i < filters.Count; i++)
            leaves[i] = FilterExpression.Compare(filters[i]);

        return Build(FilterExpression.And(leaves));
    }

    /// <summary>Builds the <c>" AND ..."</c> predicate for an expression tree, or <see cref="FilterSql.None"/>.</summary>
    public static FilterSql Build(FilterExpression? expression)
    {
        if (expression is null)
            return FilterSql.None;

        var builder = new SqlBuilder();
        string condition = builder.Build(expression.Root);
        return new FilterSql(" AND " + condition, builder.Parameters);
    }

    private sealed class SqlBuilder
    {
        private readonly List<KeyValuePair<string, string>> _parameters = [];
        private int _next;

        public IReadOnlyList<KeyValuePair<string, string>> Parameters => _parameters;

        public string Build(FilterNode node) => node switch
        {
            AllFilterNode => "TRUE",
            NoneFilterNode => "FALSE",
            ComparisonFilterNode comparison => BuildComparison(comparison.Filter),
            RangeFilterNode range => BuildRange(range.Range),
            AndFilterNode and => "(" + Join(and.Operands, " AND ") + ")",
            OrFilterNode or => "(" + Join(or.Operands, " OR ") + ")",
            NotFilterNode not => "(NOT " + Build(not.Operand) + ")",
            _ => throw new InvalidOperationException($"Unknown filter node {node.GetType().Name}."),
        };

        private string Join(IReadOnlyList<FilterNode> operands, string separator)
        {
            var parts = new string[operands.Count];

            for (int i = 0; i < operands.Count; i++)
                parts[i] = Build(operands[i]);

            return string.Join(separator, parts);
        }

        private string BuildComparison(MetadataFilter filter)
        {
            int index = _next++;
            string keyParameter = $"mf{index}_k";
            string valueParameter = $"mf{index}_v";

            _parameters.Add(new KeyValuePair<string, string>(keyParameter, filter.Field));
            _parameters.Add(new KeyValuePair<string, string>(valueParameter, filter.Value));

            return $"COALESCE(({Condition(filter.Operator, keyParameter, valueParameter)}), FALSE)";
        }

        private string BuildRange(FieldRange range)
        {
            int index = _next++;
            string keyParameter = $"mf{index}_k";
            _parameters.Add(new KeyValuePair<string, string>(keyParameter, range.Field));

            if (range.Lower is null && range.Upper is null)
                return $"((fields ->> @{keyParameter}) IS NOT NULL)";

            var bounds = new List<string>(2);

            if (range.Lower is not null)
            {
                string valueParameter = $"mf{index}_l";
                _parameters.Add(new KeyValuePair<string, string>(valueParameter, range.Lower));
                bounds.Add($"COALESCE(({Comparison(range.IncludeLower ? ">=" : ">", keyParameter, valueParameter)}), FALSE)");
            }

            if (range.Upper is not null)
            {
                string valueParameter = $"mf{index}_u";
                _parameters.Add(new KeyValuePair<string, string>(valueParameter, range.Upper));
                bounds.Add($"COALESCE(({Comparison(range.IncludeUpper ? "<=" : "<", keyParameter, valueParameter)}), FALSE)");
            }

            return bounds.Count == 1 ? bounds[0] : "(" + string.Join(" AND ", bounds) + ")";
        }
    }

    private static string Condition(MetadataFilterOperator @operator, string keyParameter, string valueParameter) =>
        @operator switch
        {
            MetadataFilterOperator.Equal =>
                $"((fields ->> @{keyParameter}) COLLATE \"C\" = @{valueParameter} COLLATE \"C\")",
            // IS DISTINCT FROM treats an absent field (NULL) as "distinct from" any value, which is
            // exactly MetadataFilterOperator.NotEqual's absent-passes rule.
            MetadataFilterOperator.NotEqual =>
                $"((fields ->> @{keyParameter}) COLLATE \"C\" IS DISTINCT FROM @{valueParameter} COLLATE \"C\")",
            MetadataFilterOperator.Contains =>
                $"(strpos((fields ->> @{keyParameter}), @{valueParameter}) > 0)",
            MetadataFilterOperator.GreaterThan => Comparison(">", keyParameter, valueParameter),
            MetadataFilterOperator.LessThan => Comparison("<", keyParameter, valueParameter),
            MetadataFilterOperator.GreaterThanOrEqual => Comparison(">=", keyParameter, valueParameter),
            MetadataFilterOperator.LessThanOrEqual => Comparison("<=", keyParameter, valueParameter),
            _ => throw new InvalidOperationException($"Unknown filter operator {@operator}."),
        };

    private static string Comparison(string comparison, string keyParameter, string valueParameter) =>
        "CASE WHEN (fields ->> @" + keyParameter + ") IS NOT NULL" +
        $" AND pg_input_is_valid((fields ->> @{keyParameter}), 'numeric')" +
        $" AND pg_input_is_valid(@{valueParameter}, 'numeric')" +
        $" THEN (fields ->> @{keyParameter})::numeric {comparison} (@{valueParameter})::numeric" +
        $" ELSE (fields ->> @{keyParameter}) COLLATE \"C\" {comparison} @{valueParameter} COLLATE \"C\" END";
}
