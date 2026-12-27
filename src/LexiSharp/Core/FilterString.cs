using System.Globalization;
using System.Text;

namespace LexiSharp.Core;

/// <summary>
/// Parses a compact filter string into AND-ed <see cref="MetadataFilter"/> predicates:
/// <c>kind = "article" AND year &gt;= 2023 AND tag CONTAINS "nlp"</c>.
/// </summary>
/// <remarks>
/// <para>
/// Operators are <c>=</c>, <c>!=</c>, <c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c> and the
/// case-insensitive keyword <c>CONTAINS</c>. Conditions are joined by the case-insensitive keyword
/// <c>AND</c>; there is no OR or NOT grouping, because <see cref="SearchOptions.Filters"/> is an
/// AND-composed list. Field names are unquoted words; values are either unquoted words (no spaces)
/// or single/double quoted strings with backslash escapes.
/// </para>
/// <para>
/// The returned list preserves condition order and can be assigned to
/// <see cref="SearchOptions.Filters"/>. Invalid syntax throws <see cref="FormatException"/> with the
/// character position in the message.
/// </para>
/// </remarks>
public static class FilterString
{
    /// <summary>Parses a filter string. An empty or whitespace input returns an empty list.</summary>
    /// <param name="filter">The filter expression.</param>
    /// <returns>The parsed filters, in reading order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filter"/> is null.</exception>
    /// <exception cref="FormatException">The filter text is not valid.</exception>
    public static IReadOnlyList<MetadataFilter> Parse(string filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var filters = new List<MetadataFilter>();
        int i = SkipWhitespace(filter, 0);

        if (i >= filter.Length)
            return Array.Empty<MetadataFilter>();

        while (true)
        {
            string field = ReadField(filter, ref i);

            i = SkipWhitespace(filter, i);
            MetadataFilterOperator @operator = ReadOperator(filter, ref i);

            i = SkipWhitespace(filter, i);
            string value = ReadValue(filter, ref i);
            filters.Add(new MetadataFilter(field, @operator, value));

            i = SkipWhitespace(filter, i);

            if (i >= filter.Length)
                break;

            if (!ReadKeyword(filter, ref i, "AND"))
                throw Error(filter, i, "expected AND between conditions");

            i = SkipWhitespace(filter, i);

            if (i >= filter.Length)
                throw Error(filter, i, "expected a condition after AND");
        }

        return filters;
    }

    /// <summary>Writes filters in the canonical filter-string form.</summary>
    /// <param name="filters">The filters to write.</param>
    /// <returns>The canonical filter string; empty when there are no filters.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="filters"/> is null.</exception>
    public static string Print(IReadOnlyList<MetadataFilter> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);

        if (filters.Count == 0)
            return string.Empty;

        var builder = new StringBuilder();

        for (int i = 0; i < filters.Count; i++)
        {
            if (i > 0)
                builder.Append(" AND ");

            MetadataFilter filter = filters[i];
            builder.Append(filter.Field);
            builder.Append(' ');
            builder.Append(OperatorText(filter.Operator));
            builder.Append(' ');
            AppendQuoted(builder, filter.Value);
        }

        return builder.ToString();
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

    private static string ReadField(string text, ref int index)
    {
        if (index < text.Length && text[index] is '"' or '\'')
            return ReadQuoted(text, ref index);

        int start = index;

        while (index < text.Length && !char.IsWhiteSpace(text[index]) && text[index] is not ('=' or '!' or '<' or '>' or '(' or ')'))
            index++;

        if (index == start)
            throw Error(text, index, "expected a field name");

        return text[start..index];
    }

    private static MetadataFilterOperator ReadOperator(string text, ref int index)
    {
        if (index >= text.Length)
            throw Error(text, index, "expected an operator");

        char c = text[index];

        if (c == '>' && index + 1 < text.Length && text[index + 1] == '=')
        {
            index += 2;
            return MetadataFilterOperator.GreaterThanOrEqual;
        }

        if (c == '<' && index + 1 < text.Length && text[index + 1] == '=')
        {
            index += 2;
            return MetadataFilterOperator.LessThanOrEqual;
        }

        if (c == '!' && index + 1 < text.Length && text[index + 1] == '=')
        {
            index += 2;
            return MetadataFilterOperator.NotEqual;
        }

        if (c == '=')
        {
            index++;
            return MetadataFilterOperator.Equal;
        }

        if (c == '>')
        {
            index++;
            return MetadataFilterOperator.GreaterThan;
        }

        if (c == '<')
        {
            index++;
            return MetadataFilterOperator.LessThan;
        }

        int start = index;

        if (ReadKeyword(text, ref index, "CONTAINS"))
            return MetadataFilterOperator.Contains;

        index = start;
        throw Error(text, index, "expected =, !=, >, >=, <, <= or CONTAINS");
    }

    private static string ReadValue(string text, ref int index)
    {
        if (index >= text.Length)
            throw Error(text, index, "expected a value");

        if (text[index] is '"' or '\'')
            return ReadQuoted(text, ref index);

        int start = index;

        while (index < text.Length && !char.IsWhiteSpace(text[index]) && text[index] != ')')
            index++;

        if (index == start)
            throw Error(text, index, "expected a value");

        return text[start..index];
    }

    private static string ReadQuoted(string text, ref int index)
    {
        char quote = text[index++];
        var builder = new StringBuilder();

        while (index < text.Length)
        {
            char c = text[index++];

            if (c == quote)
                return builder.ToString();

            if (c != '\\')
            {
                builder.Append(c);
                continue;
            }

            if (index >= text.Length)
                throw Error(text, index, "unterminated escape sequence");

            char escaped = text[index++];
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

        throw Error(text, index, "unterminated quoted string");
    }

    private static bool ReadKeyword(string text, ref int index, string keyword)
    {
        if (index + keyword.Length > text.Length ||
            !text.AsSpan(index, keyword.Length).Equals(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int after = index + keyword.Length;

        if (after < text.Length && (char.IsLetterOrDigit(text[after]) || text[after] == '_'))
            return false;

        index = after;
        return true;
    }

    private static int SkipWhitespace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
            index++;

        return index;
    }

    private static FormatException Error(string text, int position, string detail) =>
        new($"Invalid filter at position {position.ToString(CultureInfo.InvariantCulture)}: {detail}.");
}
