using System.Text;
using System.Text.RegularExpressions;

namespace LexiSharp.Sources;

/// <summary>
/// A small gitignore-style matcher for workspace scanning: comments, blank lines, negation,
/// directory-only trailing slashes, root/relative-path anchoring, and the <c>*</c>, <c>?</c>,
/// <c>**</c> and character-class glob operators. Rules are evaluated in order and the last match
/// wins, so a later <c>!pattern</c> can re-include a path ignored by an earlier rule.
/// </summary>
internal sealed class IgnoreRules
{
    private sealed record Rule(Regex Regex, bool Negated, bool DirectoryOnly);

    private readonly List<Rule> _rules;

    private IgnoreRules(List<Rule> rules) => _rules = rules;

    /// <summary>The regex options every rule is compiled with.</summary>
    internal static RegexOptions RuleRegexOptions =>
        RegexOptions.CultureInvariant | RegexOptions.Compiled;

    public static IgnoreRules? Create(IEnumerable<string>? patterns)
    {
        if (patterns is null)
            return null;

        var rules = new List<Rule>();

        foreach (string rawLine in patterns)
        {
            string line = rawLine.TrimEnd('\r', '\n').TrimEnd();

            if (line.Length == 0 || line[0] == '#')
                continue;

            bool negated = false;

            if (line[0] == '!')
            {
                negated = true;
                line = line[1..];
            }

            bool directoryOnly = line.EndsWith('/');
            if (directoryOnly)
                line = line[..^1];

            if (line.Length == 0)
                continue;

            bool anchored = line[0] == '/' || line.Contains('/');
            if (line[0] == '/')
                line = line[1..];

            if (line.Length == 0)
                continue;

            string regexText = (anchored ? "^" : "(?:^|/)") + GlobToRegex(line) + "$";
            rules.Add(new Rule(
                new Regex(regexText, RuleRegexOptions),
                negated,
                directoryOnly));
        }

        return rules.Count == 0 ? null : new IgnoreRules(rules);
    }

    public bool IsIgnored(string relativePath, bool isDirectory)
    {
        if (relativePath.Length == 0)
            return false;

        relativePath = relativePath.Replace('\\', '/').Trim('/');
        bool ignored = false;

        foreach (Rule rule in _rules)
        {
            if (rule.DirectoryOnly && !isDirectory)
                continue;

            if (rule.Regex.IsMatch(relativePath))
                ignored = !rule.Negated;
        }

        return ignored;
    }

    private static string GlobToRegex(string pattern)
    {
        var builder = new StringBuilder(pattern.Length * 2);

        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];

            switch (c)
            {
                case '*':
                    if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                    {
                        i++;

                        if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                        {
                            i++;
                            builder.Append("(?:.*/)?");
                        }
                        else
                        {
                            builder.Append(".*");
                        }
                    }
                    else
                    {
                        builder.Append("[^/]*");
                    }

                    break;

                case '?':
                    builder.Append("[^/]");
                    break;

                case '[':
                    int close = pattern.IndexOf(']', i + 1);
                    if (close > i + 1)
                    {
                        string content = pattern[(i + 1)..close];
                        if (content.StartsWith('!'))
                            content = "^" + content[1..];

                        builder.Append('[').Append(content).Append(']');
                        i = close;
                    }
                    else
                    {
                        builder.Append("\\[");
                    }

                    break;

                default:
                    builder.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }

        return builder.ToString();
    }
}
