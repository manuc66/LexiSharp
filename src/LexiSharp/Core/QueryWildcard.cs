using System.Text;
using System.Text.RegularExpressions;
using LexiSharp.Linguistics;

namespace LexiSharp.Core;

/// <summary>
/// Parsing and compilation of the <c>?</c> (one character) and <c>*</c> (zero or more characters)
/// wildcard query atom. A single trailing <c>*</c> keeps the existing prefix expansion and a
/// trailing question mark in ordinary prose stays punctuation.
/// </summary>
internal static class QueryWildcard
{
    /// <summary>Reads a wildcard token and builds the normalized pattern.</summary>
    public static bool TryReadPattern(ReadOnlySpan<char> token, out string pattern)
    {
        pattern = string.Empty;

        int questions = 0;
        int stars = 0;
        int literals = 0;

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];

            if (c == '?')
                questions++;
            else if (c == '*')
                stars++;
            else if (char.IsLetterOrDigit(c))
                literals++;
        }

        if ((questions == 0 && stars == 0) || literals == 0)
            return false;

        // A single trailing * is the prefix operator every existing query already uses.
        if (questions == 0 && stars == 1 && token[^1] == '*')
            return false;

        // A question mark at the end of a word is ordinary prose punctuation.
        if (stars == 0 && questions == 1 && token[^1] == '?')
            return false;

        pattern = Tokenizer.Normalize(token);
        return true;
    }

    /// <summary>Compiles a normalized wildcard pattern to a whole-term non-backtracking regex.</summary>
    public static bool TryCompile(string pattern, out Regex? regex)
    {
        var builder = new StringBuilder(pattern.Length + 8);
        builder.Append("\\A(?:");

        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];

            if (c == '*')
                builder.Append(".*");
            else if (c == '?')
                builder.Append('.');
            else
                builder.Append(Regex.Escape(c.ToString()));
        }

        builder.Append(")\\z");

        try
        {
            regex = new Regex(
                builder.ToString(),
                RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.Singleline);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            regex = null;
            return false;
        }
    }
}
