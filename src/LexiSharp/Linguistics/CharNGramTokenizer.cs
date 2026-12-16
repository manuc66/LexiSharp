namespace LexiSharp.Linguistics;

/// <summary>
/// Configuration for a <see cref="CharNGramTokenizer"/>.
/// </summary>
public sealed record CharNGramTokenizerOptions
{
    /// <summary>Smallest character n-gram size produced. Default: <c>3</c>.</summary>
    public int NGramMin { get; init; } = 3;

    /// <summary>Largest character n-gram size produced. Default: <c>5</c>.</summary>
    public int NGramMax { get; init; } = 5;

    /// <summary>
    /// Emit the wrapped term itself alongside its character n-grams. Default: <c>true</c>, so the
    /// token stream is the words plus their sub-word pieces.
    /// </summary>
    public bool IncludeOriginalTerm { get; init; } = true;

    /// <summary>
    /// Pad each term with one space on each side before slicing (the character-within-word-boundary
    /// scheme), so a gram at a word edge is distinguishable from the same letters in mid-word.
    /// Default: <c>true</c>.
    /// </summary>
    public bool PadWords { get; init; } = true;
}

/// <summary>
/// <see cref="ITokenizer"/> decorator that expands every term produced by the wrapped tokenizer
/// into the term itself (when so configured) plus its character n-grams, in the sizes configured
/// by <see cref="CharNGramTokenizerOptions"/>.
/// </summary>
/// <remarks>
/// <para>
/// Character n-grams are a feature space for counting models, not a segmentation: a misspelled or
/// morphologically varied word still shares most of its grams with the form in the training
/// vocabulary, where the whole term would be out of vocabulary. This decorator therefore
/// implements <see cref="ITokenizer"/> only and deliberately not <see cref="ISpanTokenizer"/> —
/// a gram is not a slice of the source at a word position, and handing overlapping grams to the
/// span machinery that highlighting and phrase matching rely on would corrupt both. Index and
/// search with the wrapped tokenizer as usual; wrap only what a classifier counts.
/// </para>
/// <para>
/// Measured on a 5,000-training / 2,000-test split of 20 Newsgroups (subject and body, the
/// default tokenizer wrapped, n-grams 3–5 padded): wrapping <see cref="Classification.NaiveBayesClassifier"/>
/// moved accuracy from 0.680 to 0.707 on the clean test (124 documents fixed against 69 broken,
/// McNemar χ² = 15.7) and held it at 0.711 / 0.714 under synthetic typos injected into 10% / 20%
/// of test words, where the unwrapped model scored 0.689 / 0.687. The same wrapping moved
/// <see cref="Classification.LinearClassifier"/> the other way, 0.748 to 0.720 clean. Character
/// n-grams are therefore a recommendation for count-based models, not a default: the token count
/// multiplies several-fold, training and prediction cost follows it, and a discriminative linear
/// model over the same grams measured worse. Measure on your corpus before adopting either way.
/// </para>
/// </remarks>
public sealed class CharNGramTokenizer : ITokenizer
{
    private readonly ITokenizer _inner;
    private readonly CharNGramTokenizerOptions _options;

    /// <summary>Wraps <paramref name="inner"/> and expands its terms into character n-grams.</summary>
    /// <param name="inner">The tokenizer whose terms are expanded; null uses <see cref="Tokenizer.Default"/>.</param>
    /// <param name="options">Gram sizes and padding; null uses the defaults (3–5, padded, original term kept).</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="CharNGramTokenizerOptions.NGramMin"/> is below 1, or
    /// <see cref="CharNGramTokenizerOptions.NGramMax"/> is below <see cref="CharNGramTokenizerOptions.NGramMin"/>.
    /// </exception>
    public CharNGramTokenizer(ITokenizer? inner = null, CharNGramTokenizerOptions? options = null)
    {
        _options = options ?? new CharNGramTokenizerOptions();

        if (_options.NGramMin < 1)
            throw new ArgumentOutOfRangeException(nameof(options), _options.NGramMin, "NGramMin must be at least 1.");
        if (_options.NGramMax < _options.NGramMin)
            throw new ArgumentOutOfRangeException(nameof(options), _options.NGramMax, "NGramMax must not be below NGramMin.");

        _inner = inner ?? Tokenizer.Default;
    }

    /// <summary>The wrapped tokenizer whose terms are expanded.</summary>
    public ITokenizer Inner => _inner;

    /// <summary>The gram configuration in effect.</summary>
    public CharNGramTokenizerOptions Options => _options;

    /// <inheritdoc />
    public IReadOnlyList<string> Tokenize(string text)
    {
        IReadOnlyList<string> terms = _inner.Tokenize(text);
        var result = new List<string>(terms.Count);

        foreach (string term in terms)
            AppendExpanded(term, result);

        return result;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> Tokenize(ReadOnlySpan<char> text)
    {
        IReadOnlyList<string> terms = _inner.Tokenize(text);
        var result = new List<string>(terms.Count);

        foreach (string term in terms)
            AppendExpanded(term, result);

        return result;
    }

    /// <inheritdoc />
    public void TokenizeInto(ReadOnlySpan<char> text, List<string> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        foreach (string term in _inner.Tokenize(text))
            AppendExpanded(term, destination);
    }

    private void AppendExpanded(string term, List<string> destination)
    {
        if (term.Length == 0)
            return;

        if (_options.IncludeOriginalTerm)
            destination.Add(term);

        ReadOnlySpan<char> source = _options.PadWords ? " " + term + " " : term.AsSpan();

        for (int n = _options.NGramMin; n <= _options.NGramMax; n++)
        {
            for (int i = 0; i + n <= source.Length; i++)
                destination.Add(source.Slice(i, n).ToString());
        }
    }
}
