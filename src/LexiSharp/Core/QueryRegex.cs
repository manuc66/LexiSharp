using System.Text;
using System.Text.RegularExpressions;

namespace LexiSharp.Core;

/// <summary>
/// Parsing and compilation of the <c>/pattern/</c> regex query atom. Patterns match a whole
/// normalized vocabulary term, use non-backtracking evaluation, and are rejected (as plain text)
/// when the expression is invalid or uses a construct the non-backtracking engine does not support.
/// </summary>
internal static class QueryRegex
{
    /// <summary>Reads a complete <c>/pattern/</c> token and validates it.</summary>
    public static bool TryReadPattern(ReadOnlySpan<char> token, out string pattern)
    {
        pattern = string.Empty;

        if (token.Length < 3 || token[0] != '/' || token[^1] != '/')
            return false;

        ReadOnlySpan<char> interior = token[1..^1];

        if (interior.IsEmpty)
            return false;

        var builder = new StringBuilder(interior.Length);

        for (int i = 0; i < interior.Length; i++)
        {
            char c = interior[i];

            if (c == '\\' && i + 1 < interior.Length && interior[i + 1] == '/')
            {
                builder.Append('/');
                i++;
                continue;
            }

            builder.Append(c);
        }

        pattern = builder.ToString();

        return TryCompile(pattern, out _);
    }

    /// <summary>Compiles a pattern anchored to a whole term with the non-backtracking engine.</summary>
    public static bool TryCompile(string pattern, out Regex? regex)
    {
        try
        {
            regex = new Regex(
                "\\A(?:" + pattern + ")\\z",
                RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            regex = null;
            return false;
        }
    }
}
