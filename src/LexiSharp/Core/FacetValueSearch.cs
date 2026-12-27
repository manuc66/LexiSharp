using LexiSharp.Linguistics;
using LexiSharp.Similarity;

namespace LexiSharp.Core;

/// <summary>Ordering of matched facet values.</summary>
public enum FacetSort
{
    /// <summary>Ordinal by value (the default).</summary>
    Alpha,

    /// <summary>Most documents first, ties by value ordinal.</summary>
    Count,
}

/// <summary>Result of a facet value search, including counts before the limit.</summary>
/// <param name="Values">Matching values, limited and in the requested order.</param>
/// <param name="TotalMatched">Number of values matching the text before <c>limit</c> was applied.</param>
/// <param name="TotalValues">Number of distinct values in the facet before text filtering.</param>
public sealed record FacetValueSearchResult(
    IReadOnlyList<FacetValue> Values,
    int TotalMatched,
    int TotalValues)
{
    /// <summary>Whether more matching values exist beyond <see cref="Values"/>.</summary>
    public bool HasMore => Values.Count < TotalMatched;
}

/// <summary>
/// Searches the values of a facet: keeps the counted values matching what the user typed, matching
/// after normalization (case, accents, ligatures), by whole-value prefix or by words, with a small
/// typo budget by input-word length.
/// </summary>
public static class FacetValueSearch
{
    /// <summary>The default number of matched values returned.</summary>
    public const int DefaultLimit = 100;

    /// <summary>
    /// Filters <paramref name="values"/> by <paramref name="text"/> and returns up to
    /// <paramref name="limit"/> in the requested order.
    /// </summary>
    /// <param name="values">Counted facet values.</param>
    /// <param name="text">What the user typed; null or empty keeps every value.</param>
    /// <param name="limit">Maximum values returned; at least 1. Default <see cref="DefaultLimit"/>.</param>
    /// <param name="sortBy">Value order or count order. Default <see cref="FacetSort.Alpha"/>.</param>
    /// <returns>The matching values in the requested order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1.</exception>
    public static IReadOnlyList<FacetValue> Match(
        IReadOnlyList<FacetValue> values,
        string? text = null,
        int limit = DefaultLimit,
        FacetSort sortBy = FacetSort.Alpha) =>
        Search(values, text, limit, sortBy).Values;

    /// <summary>
    /// Filters <paramref name="values"/> by <paramref name="text"/> and returns the limited page
    /// plus the counts before limitation.
    /// </summary>
    /// <param name="values">Counted facet values.</param>
    /// <param name="text">What the user typed; null or empty keeps every value.</param>
    /// <param name="limit">Maximum values returned; at least 1. Default <see cref="DefaultLimit"/>.</param>
    /// <param name="sortBy">Value order or count order. Default <see cref="FacetSort.Alpha"/>.</param>
    /// <returns>The limited values and the pre-limit counts.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1.</exception>
    public static FacetValueSearchResult Search(
        IReadOnlyList<FacetValue> values,
        string? text = null,
        int limit = DefaultLimit,
        FacetSort sortBy = FacetSort.Alpha)
    {
        ArgumentNullException.ThrowIfNull(values);

        if (limit < 1)
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "The limit must be at least 1.");

        if (values.Count == 0)
            return new FacetValueSearchResult(Array.Empty<FacetValue>(), 0, 0);

        string normalized = Normalize(text ?? string.Empty);
        IReadOnlyList<string> inputWords = Words(normalized);
        var hits = new List<FacetValue>(values.Count);

        for (int i = 0; i < values.Count; i++)
        {
            FacetValue value = values[i];

            if (inputWords.Count == 0 || Matches(value.Value, normalized, inputWords))
                hits.Add(value);
        }

        int totalMatched = hits.Count;

        if (sortBy == FacetSort.Count)
        {
            hits.Sort(static (left, right) =>
            {
                int byCount = right.Count.CompareTo(left.Count);
                return byCount != 0 ? byCount : string.CompareOrdinal(left.Value, right.Value);
            });
        }
        else
        {
            hits.Sort(static (left, right) => string.CompareOrdinal(left.Value, right.Value));
        }

        if (hits.Count > limit)
            hits.RemoveRange(limit, hits.Count - limit);

        return new FacetValueSearchResult(hits, totalMatched, values.Count);
    }

    /// <summary>Normalizes text for facet matching: lower case, accents and ligatures folded.</summary>
    /// <param name="text">Text to normalize.</param>
    /// <returns>The normalized text.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    public static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Tokenizer.Normalize(text);
    }

    private static bool Matches(string value, string normalizedInput, IReadOnlyList<string> inputWords)
    {
        string normalizedValue = Normalize(value);

        if (normalizedValue.StartsWith(normalizedInput, StringComparison.Ordinal))
            return true;

        IReadOnlyList<string> valueWords = Words(normalizedValue);

        if (valueWords.Count == 0)
            return false;

        for (int i = 0; i < inputWords.Count; i++)
        {
            string query = inputWords[i];
            bool matched = false;

            for (int j = 0; j < valueWords.Count; j++)
            {
                if (WordMatches(query, valueWords[j]))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
                return false;
        }

        return true;
    }

    private static bool WordMatches(string query, string word)
    {
        if (word.StartsWith(query, StringComparison.Ordinal))
            return true;

        int budget = query.Length >= 9 ? 2 : query.Length >= 5 ? 1 : 0;

        if (budget == 0 || word.Length == 0)
            return false;

        int minLength = Math.Max(1, query.Length - budget);
        int maxLength = Math.Min(word.Length, query.Length + budget);

        for (int length = minLength; length <= maxLength; length++)
        {
            if (LevenshteinDistance.Distance(query, word[..length]) <= budget)
                return true;
        }

        return false;
    }

    private static List<string> Words(string normalized)
    {
        var words = new List<string>();
        int start = -1;

        for (int i = 0; i < normalized.Length; i++)
        {
            if (char.IsLetterOrDigit(normalized[i]))
            {
                if (start < 0)
                    start = i;
            }
            else if (start >= 0)
            {
                words.Add(normalized[start..i]);
                start = -1;
            }
        }

        if (start >= 0)
            words.Add(normalized[start..]);

        return words;
    }
}
