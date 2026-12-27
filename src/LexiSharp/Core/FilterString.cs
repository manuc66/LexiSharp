using System.Globalization;
using System.Text;

namespace LexiSharp.Core;

/// <summary>
/// Parses and prints filter expressions over <see cref="SearchDocument.Fields"/>:
/// <c>kind = "article" AND (year &gt;= 2023 OR draft != true)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Conditions are joined with case-insensitive <c>AND</c>, <c>OR</c> and <c>NOT</c>, with
/// parentheses and the usual precedence (<c>NOT</c> binds tighter than <c>AND</c>, which binds
/// tighter than <c>OR</c>). Operators are <c>=</c>, <c>!=</c>, <c>&gt;</c>, <c>&gt;=</c>,
/// <c>&lt;</c>, <c>&lt;=</c> and the keyword <c>CONTAINS</c>; <c>field EXISTS</c> tests for a
/// present field. Field names are unquoted words (or quoted strings); values are unquoted words or
/// single/double quoted strings with backslash escapes.
/// </para>
/// <para>
/// <see cref="Parse"/> returns a <see cref="FilterExpression"/> and rejects invalid syntax with a
/// <see cref="FormatException"/> that names the character position.
/// <see cref="Print(FilterExpression)"/> writes a deterministic canonical form that parses back to
/// the same tree.
/// </para>
/// </remarks>
public static class FilterString
{
    private const int MaxDepth = 64;
    private const int MaxConditions = 512;

    /// <summary>Parses a filter expression.</summary>
    /// <param name="filter">The filter text; empty input represents <see cref="FilterExpression.MatchAll"/>.</param>
    /// <returns>The parsed expression.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filter"/> is null.</exception>
    /// <exception cref="FormatException">The filter text is not valid.</exception>
    public static FilterExpression Parse(string filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var parser = new Parser(filter);
        FilterExpression expression = parser.ParseExpression();
        parser.EnsureEnd();
        return expression;
    }

    /// <summary>Writes a filter expression in its canonical filter-string form.</summary>
    /// <param name="expression">The expression to write.</param>
    /// <returns>The canonical text; <c>TRUE</c> for a match-all expression.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="expression"/> is null.</exception>
    public static string Print(FilterExpression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var builder = new StringBuilder();
        WriteNode(builder, expression.Root, parentPrecedence: 0);
        return builder.ToString();
    }

    /// <summary>Writes a list of filters in the canonical filter-string form.</summary>
    /// <param name="filters">The filters to write.</param>
    /// <returns>The canonical text; empty for an empty list.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filters"/> is null.</exception>
    public static string Print(IReadOnlyList<MetadataFilter> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);

        if (filters.Count == 0)
            return string.Empty;

        var expressions = new FilterExpression[filters.Count];

        for (int i = 0; i < filters.Count; i++)
            expressions[i] = FilterExpression.Compare(filters[i]);

        return Print(FilterExpression.And(expressions));
    }

    private static void WriteNode(StringBuilder builder, FilterNode node, int parentPrecedence)
    {
        int precedence = Precedence(node);
        bool wrap = precedence < parentPrecedence;

        if (wrap)
            builder.Append('(');

        switch (node)
        {
            case AllFilterNode:
                builder.Append("TRUE");
                break;

            case NoneFilterNode:
                builder.Append("FALSE");
                break;

            case ComparisonFilterNode comparison:
                WriteComparison(builder, comparison.Filter);
                break;

            case RangeFilterNode range:
                WriteRange(builder, range.Range);
                break;

            case NotFilterNode not:
                builder.Append("NOT ");
                WriteNode(builder, not.Operand, parentPrecedence: 3);
                break;

            case AndFilterNode and:
                WriteOperands(builder, and.Operands, " AND ", parentPrecedence: 2);
                break;

            case OrFilterNode or:
                WriteOperands(builder, or.Operands, " OR ", parentPrecedence: 1);
                break;

            default:
                throw new InvalidOperationException($"Unknown filter node {node.GetType().Name}.");
        }

        if (wrap)
            builder.Append(')');
    }

    private static void WriteOperands(StringBuilder builder, IReadOnlyList<FilterNode> operands, string separator, int parentPrecedence)
    {
        for (int i = 0; i < operands.Count; i++)
        {
            if (i > 0)
                builder.Append(separator);

            WriteNode(builder, operands[i], parentPrecedence);
        }
    }

    private static int Precedence(FilterNode node) => node switch
    {
        OrFilterNode => 1,
        AndFilterNode => 2,
        RangeFilterNode { Range: { Lower: not null, Upper: not null } } => 2,
        NotFilterNode => 3,
        _ => 4,
    };

    private static void WriteComparison(StringBuilder builder, MetadataFilter filter)
    {
        WriteField(builder, filter.Field);
        builder.Append(' ');
        builder.Append(OperatorText(filter.Operator));
        builder.Append(' ');
        AppendQuoted(builder, filter.Value);
    }

    private static void WriteRange(StringBuilder builder, FieldRange range)
    {
        if (range.Lower is null && range.Upper is null)
        {
            WriteField(builder, range.Field);
            builder.Append(" EXISTS");
            return;
        }

        if (range.Lower is not null && range.Upper is not null)
        {
            WriteBound(builder, range.Field, range.IncludeLower ? ">=" : ">", range.Lower);
            builder.Append(" AND ");
            WriteBound(builder, range.Field, range.IncludeUpper ? "<=" : "<", range.Upper);
            return;
        }

        if (range.Lower is not null)
            WriteBound(builder, range.Field, range.IncludeLower ? ">=" : ">", range.Lower);
        else
            WriteBound(builder, range.Field, range.IncludeUpper ? "<=" : "<", range.Upper!);
    }

    private static void WriteBound(StringBuilder builder, string field, string op, string value)
    {
        WriteField(builder, field);
        builder.Append(' ');
        builder.Append(op);
        builder.Append(' ');
        AppendQuoted(builder, value);
    }

    private static void WriteField(StringBuilder builder, string field)
    {
        if (field.Length > 0 && IsBareWord(field))
        {
            builder.Append(field);
            return;
        }

        AppendQuoted(builder, field);
    }

    private static bool IsBareWord(string text)
    {
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || c is '=' or '!' or '<' or '>' or '(' or ')' or '"' or '\'')
                return false;
        }

        return true;
    }

    private static string OperatorText(MetadataFilterOperator @operator) => @operator switch
    {
        MetadataFilterOperator.Equal => "=",
        MetadataFilterOperator.NotEqual => "!=",
        MetadataFilterOperator.Contains => "CONTAINS",
        MetadataFilterOperator.GreaterThan => ">",
        MetadataFilterOperator.LessThan => "<",
        MetadataFilterOperator.GreaterThanOrEqual => ">=",
        MetadataFilterOperator.LessThanOrEqual => "<=",
        _ => throw new ArgumentOutOfRangeException(nameof(@operator), @operator, "Unknown filter operator."),
    };

    private static void AppendQuoted(StringBuilder builder, string value)
    {
        builder.Append('"');

        foreach (char c in value)
        {
            switch (c)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        builder.Append('"');
    }

    private sealed class Parser
    {
        private readonly string _text;
        private int _index;
        private int _conditions;

        public Parser(string text) => _text = text;

        public FilterExpression ParseExpression()
        {
            SkipWhitespace();

            if (_index >= _text.Length)
                return FilterExpression.MatchAll;

            return ParseOr(0);
        }

        public void EnsureEnd()
        {
            SkipWhitespace();

            if (_index < _text.Length)
                throw Error("unexpected trailing text");
        }

        private FilterExpression ParseOr(int depth)
        {
            CheckDepth(depth);
            FilterExpression left = ParseAnd(depth + 1);

            while (MatchKeyword("OR"))
                left = FilterExpression.Or(left, ParseAnd(depth + 1));

            return left;
        }

        private FilterExpression ParseAnd(int depth)
        {
            FilterExpression left = ParseUnary(depth + 1);

            while (MatchKeyword("AND"))
                left = FilterExpression.And(left, ParseUnary(depth + 1));

            return left;
        }

        private FilterExpression ParseUnary(int depth)
        {
            CheckDepth(depth);
            SkipWhitespace();

            if (MatchKeyword("NOT"))
                return FilterExpression.Not(ParseUnary(depth + 1));

            if (_index < _text.Length && _text[_index] == '(')
            {
                _index++;
                FilterExpression inner = ParseOr(depth + 1);
                SkipWhitespace();

                if (_index >= _text.Length || _text[_index] != ')')
                    throw Error("expected ')'");

                _index++;
                return inner;
            }

            if (MatchKeyword("TRUE"))
                return FilterExpression.MatchAll;

            if (MatchKeyword("FALSE"))
                return FilterExpression.MatchNone;

            return ParseComparison();
        }

        private FilterExpression ParseComparison()
        {
            SkipWhitespace();
            string field = ReadField();
            SkipWhitespace();

            if (MatchKeyword("EXISTS"))
                return FilterExpression.Range(new FieldRange(field, null, null));

            MetadataFilterOperator @operator = ReadOperator();
            SkipWhitespace();
            string value = ReadValue();

            if (++_conditions > MaxConditions)
                throw Error("too many conditions in one filter");

            return FilterExpression.Compare(field, @operator, value);
        }

        private string ReadField()
        {
            if (_index >= _text.Length)
                throw Error("expected a field name");

            string field;

            if (_text[_index] is '"' or '\'')
            {
                field = ReadQuoted();
            }
            else
            {
                int start = _index;

                while (_index < _text.Length &&
                       !char.IsWhiteSpace(_text[_index]) &&
                       _text[_index] is not ('=' or '!' or '<' or '>' or '(' or ')'))
                {
                    _index++;
                }

                if (_index == start)
                    throw Error("expected a field name");

                field = _text[start.._index];
            }

            if (string.IsNullOrWhiteSpace(field))
                throw Error("expected a field name");

            return field;
        }

        private MetadataFilterOperator ReadOperator()
        {
            if (_index >= _text.Length)
                throw Error("expected an operator");

            char c = _text[_index];

            if (c == '>' && _index + 1 < _text.Length && _text[_index + 1] == '=')
            {
                _index += 2;
                return MetadataFilterOperator.GreaterThanOrEqual;
            }

            if (c == '<' && _index + 1 < _text.Length && _text[_index + 1] == '=')
            {
                _index += 2;
                return MetadataFilterOperator.LessThanOrEqual;
            }

            if (c == '!' && _index + 1 < _text.Length && _text[_index + 1] == '=')
            {
                _index += 2;
                return MetadataFilterOperator.NotEqual;
            }

            if (c == '=')
            {
                _index++;
                return MetadataFilterOperator.Equal;
            }

            if (c == '>')
            {
                _index++;
                return MetadataFilterOperator.GreaterThan;
            }

            if (c == '<')
            {
                _index++;
                return MetadataFilterOperator.LessThan;
            }

            if (MatchKeyword("CONTAINS"))
                return MetadataFilterOperator.Contains;

            throw Error("expected =, !=, >, >=, <, <=, CONTAINS or EXISTS");
        }

        private string ReadValue()
        {
            if (_index >= _text.Length)
                throw Error("expected a value");

            if (_text[_index] is '"' or '\'')
                return ReadQuoted();

            int start = _index;

            while (_index < _text.Length && !char.IsWhiteSpace(_text[_index]) && _text[_index] != ')')
                _index++;

            if (_index == start)
                throw Error("expected a value");

            return _text[start.._index];
        }

        private string ReadQuoted()
        {
            char quote = _text[_index++];
            var builder = new StringBuilder();

            while (_index < _text.Length)
            {
                char c = _text[_index++];

                if (c == quote)
                    return builder.ToString();

                if (c != '\\')
                {
                    builder.Append(c);
                    continue;
                }

                if (_index >= _text.Length)
                    throw Error("unterminated escape sequence");

                char escaped = _text[_index++];
                builder.Append(escaped switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    '\\' => '\\',
                    '"' => '"',
                    '\'' => '\'',
                    _ => escaped,
                });
            }

            throw Error("unterminated quoted string");
        }

        private bool MatchKeyword(string keyword)
        {
            int start = _index;

            while (start < _text.Length && char.IsWhiteSpace(_text[start]))
                start++;

            if (start + keyword.Length > _text.Length ||
                !_text.AsSpan(start, keyword.Length).Equals(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            int after = start + keyword.Length;

            if (after < _text.Length && (char.IsLetterOrDigit(_text[after]) || _text[after] == '_'))
                return false;

            _index = after;
            return true;
        }

        private void SkipWhitespace()
        {
            while (_index < _text.Length && char.IsWhiteSpace(_text[_index]))
                _index++;
        }

        private void CheckDepth(int depth)
        {
            if (depth > MaxDepth)
                throw Error("filter expression is nested too deeply");
        }

        private FormatException Error(string detail) =>
            new($"Invalid filter at position {_index.ToString(CultureInfo.InvariantCulture)}: {detail}.");
    }
}
