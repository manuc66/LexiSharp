using LexiSharp.Linguistics;

namespace LexiSharp.Core;

/// <summary>
/// One vocabulary term offered as an autocomplete suggestion, with the number of documents that
/// contain it.
/// </summary>
/// <param name="Term">The normalized indexed term.</param>
/// <param name="DocumentFrequency">Number of documents in the corpus that contain the term.</param>
public readonly record struct TermSuggestion(string Term, int DocumentFrequency);

/// <summary>
/// Suggests vocabulary terms starting with a typed prefix, ranked by document frequency and then
/// ordinal order.
/// </summary>
/// <remarks>
/// The prefix is normalized with the index's tokenizer and its last token is used, so
/// <c>"machine le"</c> completes the word currently being typed. When the index exposes
/// <see cref="IVocabularyPrefixIndex"/> the candidate terms are read as an ordered range; otherwise
/// the full <see cref="IVocabularyIndex.Vocabulary"/> is scanned.
/// </remarks>
public sealed class TermSuggester
{
    private readonly IVocabularyIndex _vocabulary;
    private readonly IVocabularyPrefixIndex? _prefixIndex;
    private readonly ITokenizer _tokenizer;
    private readonly int _maxTermsVisited;

    /// <summary>Creates a suggester over an index that can enumerate its vocabulary.</summary>
    /// <param name="index">The index whose vocabulary is suggested.</param>
    /// <param name="tokenizer">Tokenizer used to normalize the typed prefix; defaults to <see cref="Tokenizer.Default"/>.</param>
    /// <param name="maxTermsVisited">
    /// Maximum number of candidate terms examined in one call. Default <c>20 000</c>.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="index"/> does not implement <see cref="IVocabularyIndex"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxTermsVisited"/> is not positive.</exception>
    public TermSuggester(ITextIndex index, ITokenizer? tokenizer = null, int maxTermsVisited = 20_000)
    {
        ArgumentNullException.ThrowIfNull(index);

        if (index is not IVocabularyIndex vocabulary)
        {
            throw new ArgumentException(
                $"{nameof(TermSuggester)} needs an index that implements {nameof(IVocabularyIndex)}, " +
                $"but {index.GetType().Name} does not.",
                nameof(index));
        }

        if (maxTermsVisited <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxTermsVisited), maxTermsVisited, "The limit must be positive.");

        _vocabulary = vocabulary;
        _prefixIndex = vocabulary as IVocabularyPrefixIndex;
        _tokenizer = tokenizer ?? Tokenizer.Default;
        _maxTermsVisited = maxTermsVisited;
    }

    /// <summary>
    /// Returns terms starting with <paramref name="prefix"/>, highest document frequency first and
    /// then ordinal order.
    /// </summary>
    /// <param name="prefix">Typed text; only the normalized prefix of its last token is matched.</param>
    /// <param name="max">Maximum number of suggestions. Default <c>10</c>.</param>
    /// <param name="minPrefixLength">Shortest normalized prefix accepted. Default <c>1</c>.</param>
    /// <returns>Up to <paramref name="max"/> suggestions; empty when the prefix is too short or matches nothing.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="prefix"/> is null.</exception>
    public IReadOnlyList<TermSuggestion> Suggest(string prefix, int max = 10, int minPrefixLength = 1)
    {
        ArgumentNullException.ThrowIfNull(prefix);

        if (max <= 0)
            return Array.Empty<TermSuggestion>();

        int minimum = Math.Max(1, minPrefixLength);
        IReadOnlyList<string> tokens = _tokenizer.Tokenize(prefix);

        if (tokens.Count == 0)
            return Array.Empty<TermSuggestion>();

        string normalized = tokens[^1];

        if (normalized.Length < minimum)
            return Array.Empty<TermSuggestion>();

        var candidates = new List<(string Term, int Frequency)>();
        int visited = 0;

        IEnumerable<string> terms = _prefixIndex is not null
            ? _prefixIndex.TermsWithPrefix(normalized)
            : _vocabulary.Vocabulary;

        foreach (string term in terms)
        {
            if (visited++ >= _maxTermsVisited)
                break;

            candidates.Add((term, _vocabulary.DocumentFrequency(term)));
        }

        candidates.Sort(static (left, right) =>
        {
            int byFrequency = right.Frequency.CompareTo(left.Frequency);
            return byFrequency != 0 ? byFrequency : string.CompareOrdinal(left.Term, right.Term);
        });

        int count = Math.Min(candidates.Count, max);
        var result = new TermSuggestion[count];

        for (int i = 0; i < count; i++)
            result[i] = new TermSuggestion(candidates[i].Term, candidates[i].Frequency);

        return result;
    }
}
