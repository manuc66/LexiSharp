namespace LexiSharp.Ranking;

/// <summary>
/// Resolved synonym rules over tokenized terms. A source is one or more terms (a phrase), and each
/// target is one or more terms in the order they are appended to the query. Multi-term sources are
/// matched longest first, in registration order, over the free terms of the query.
/// </summary>
internal sealed class SynonymTable
{
    private readonly Dictionary<string, List<Rule>> _byFirst = new(StringComparer.Ordinal);
    private int _order;

    /// <summary>Whether no rule was added.</summary>
    public bool IsEmpty => _byFirst.Count == 0;

    /// <summary>Adds one source phrase and every target phrase it expands to.</summary>
    public void Add(string[] source, IEnumerable<string[]> targets)
    {
        if (!_byFirst.TryGetValue(source[0], out List<Rule>? rules))
        {
            rules = [];
            _byFirst[source[0]] = rules;
        }

        var copy = new string[targets.Count()][];
        int at = 0;

        foreach (string[] target in targets)
            copy[at++] = target;

        rules.Add(new Rule(source, copy, _order++));
        rules.Sort(static (left, right) =>
        {
            int byLength = right.Source.Length.CompareTo(left.Source.Length);
            return byLength != 0 ? byLength : left.Order.CompareTo(right.Order);
        });
    }

    /// <summary>
    /// Appends the target terms of every source phrase found in <paramref name="queryTerms"/> to
    /// <paramref name="terms"/>. Matching reads the original query terms only, so expansion stays
    /// one level deep and non-transitive.
    /// </summary>
    public void Expand(List<string> terms, IReadOnlyList<string> queryTerms)
    {
        int index = 0;

        while (index < queryTerms.Count)
        {
            if (!_byFirst.TryGetValue(queryTerms[index], out List<Rule>? rules))
            {
                index++;
                continue;
            }

            bool matched = false;

            for (int r = 0; r < rules.Count; r++)
            {
                Rule rule = rules[r];

                if (!Matches(rule.Source, queryTerms, index))
                    continue;

                for (int t = 0; t < rule.Targets.Length; t++)
                {
                    for (int k = 0; k < rule.Targets[t].Length; k++)
                        terms.Add(rule.Targets[t][k]);
                }

                index += rule.Source.Length;
                matched = true;
                break;
            }

            if (!matched)
                index++;
        }
    }

    private static bool Matches(string[] source, IReadOnlyList<string> queryTerms, int index)
    {
        if (index + source.Length > queryTerms.Count)
            return false;

        for (int i = 0; i < source.Length; i++)
        {
            if (!string.Equals(source[i], queryTerms[index + i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private sealed record Rule(string[] Source, string[][] Targets, int Order);
}
