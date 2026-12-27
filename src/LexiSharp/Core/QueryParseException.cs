using System.Globalization;

namespace LexiSharp.Core;

/// <summary>
/// A syntax error reported by <see cref="QueryParser.ParseStrict(string, Linguistics.ITokenizer, IReadOnlySet{string}?)"/>,
/// with the position that failed.
/// </summary>
/// <remarks>
/// <see cref="Position"/> is the zero-based UTF-16 offset into the query;
/// <see cref="Line"/> and <see cref="Column"/> are one-based for display. The parser is
/// deliberately opt-in: <see cref="QueryParser.Parse(string, Linguistics.ITokenizer, IReadOnlySet{string}?)"/>
/// keeps its permissive user-text behavior.
/// </remarks>
public sealed class QueryParseException : FormatException
{
    /// <summary>Creates an exception for a query syntax error.</summary>
    /// <param name="message">Human-readable message.</param>
    /// <param name="position">Zero-based UTF-16 offset into the query.</param>
    /// <param name="line">One-based line number.</param>
    /// <param name="column">One-based column number.</param>
    public QueryParseException(string message, int position, int line, int column)
        : base(message)
    {
        Position = position;
        Line = line;
        Column = column;
    }

    /// <summary>Zero-based UTF-16 offset into the query that failed to parse.</summary>
    public int Position { get; }

    /// <summary>One-based line number of <see cref="Position"/>.</summary>
    public int Line { get; }

    /// <summary>One-based column number of <see cref="Position"/>.</summary>
    public int Column { get; }

    internal static QueryParseException At(ReadOnlySpan<char> query, int position, string detail)
    {
        if (position < 0)
            position = 0;
        else if (position > query.Length)
            position = query.Length;

        int line = 1;
        int column = 1;

        for (int i = 0; i < position; i++)
        {
            if (query[i] == '\n')
            {
                line++;
                column = 1;
            }
            else
            {
                column++;
            }
        }

        string message = string.Create(
            CultureInfo.InvariantCulture,
            $"Invalid query at line {line}, column {column} (position {position}): {detail}.");

        return new QueryParseException(message, position, line, column);
    }
}
