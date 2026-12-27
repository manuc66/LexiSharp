using System.Buffers;

namespace LexiSharp.Linguistics;

/// <summary>
/// <see cref="ITokenizer"/> decorator that picks a tokenizer per document based on a crude
/// language guess, so mixed-language corpora can use a French stemmer on French text and an
/// English one on English text.
/// </summary>
/// <remarks>
/// The built-in <see cref="DetectFrenchEnglish(string)"/> detection is allocation-free: it counts
/// character n-grams in a pooled open-addressing table instead of building a dictionary of
/// substrings, and compares against profiles whose norms are computed once.
/// </remarks>
public sealed class LanguageAwareTokenizer : ITokenizer
{
    private static readonly string[] FrenchMarkers =
    [
        "le", "la", "les", "de", "des", "et", "est", "dans", "pour",
        "avec", "sur", "une", "un", "du", "au", "aux", "que", "qui",
        "sont", "mais", "ou", "où", "très", "être", "avoir",
    ];

    private static readonly string[] EnglishMarkers =
    [
        "the", "and", "of", "to", "in", "is", "are", "for", "with",
        "on", "at", "by", "this", "that", "these", "those", "be", "have",
    ];

    /// <summary>
    /// The accented French letters in both cases, as a vectorized search set. The marker path used
    /// to lowercase the whole text and test each accent with <c>Contains</c>.
    /// </summary>
    private static readonly SearchValues<char> FrenchAccentChars =
        SearchValues.Create("éèàçùôîëÉÈÀÇÙÔÎË");

    private static readonly Dictionary<ulong, double> FrenchProfile = BuildProfile(
        "le la les de des du et est dans pour avec sur une un que qui sont mais ou très être avoir " +
        "ce cette ces il elle nous vous ils elles pas plus comme aussi tout faire dire voir savoir " +
        "pouvoir vouloir devoir prendre donner aller venir partir rester trouver penser demander " +
        "réponse question travail journée semaine année aujourd'hui demain hier matin soir");

    private static readonly Dictionary<ulong, double> EnglishProfile = BuildProfile(
        "the and of to in is are for with on at by this that these those be have has had do does did " +
        "will would can could should may might must shall not no yes all any some more most other " +
        "such only own same so than too very just because as until while about against between " +
        "through during before after above below from up down out off over under again further " +
        "then once here there when where why how");

    private static readonly double FrenchProfileNorm = ProfileNorm(FrenchProfile);
    private static readonly double EnglishProfileNorm = ProfileNorm(EnglishProfile);

    private const int MaxAnalysedLetters = 2000;

    private readonly ITokenizer _defaultTokenizer;
    private readonly ITokenizer _alternateTokenizer;
    private readonly Func<string, string> _detectLanguage;
    private readonly string _alternateLanguage;
    private readonly bool _builtInDetection;

    /// <summary>
    /// Creates a tokenizer that uses <paramref name="alternateTokenizer"/> when
    /// <paramref name="detectLanguage"/> returns <paramref name="alternateLanguage"/>, and
    /// <paramref name="defaultTokenizer"/> otherwise.
    /// </summary>
    public LanguageAwareTokenizer(
        ITokenizer defaultTokenizer,
        ITokenizer alternateTokenizer,
        Func<string, string> detectLanguage,
        string alternateLanguage = "fr")
        : this(defaultTokenizer, alternateTokenizer, detectLanguage, alternateLanguage, builtInDetection: false)
    {
    }

    private LanguageAwareTokenizer(
        ITokenizer defaultTokenizer,
        ITokenizer alternateTokenizer,
        Func<string, string> detectLanguage,
        string alternateLanguage,
        bool builtInDetection)
    {
        ArgumentNullException.ThrowIfNull(defaultTokenizer);
        ArgumentNullException.ThrowIfNull(alternateTokenizer);
        ArgumentNullException.ThrowIfNull(detectLanguage);

        _defaultTokenizer = defaultTokenizer;
        _alternateTokenizer = alternateTokenizer;
        _detectLanguage = detectLanguage;
        _alternateLanguage = alternateLanguage;
        _builtInDetection = builtInDetection;
    }

    /// <summary>Uses a built-in heuristic (French vs English) to pick between two tokenizers.</summary>
    public static LanguageAwareTokenizer FrenchEnglish(ITokenizer english, ITokenizer french) =>
        new(english, french, DetectFrenchEnglish, "fr", builtInDetection: true);

    /// <summary>
    /// Detects French vs English using character n-gram profiles (n = 2 and 3), falling back to
    /// a function-word/accents heuristic for very short texts.
    /// </summary>
    public static string DetectFrenchEnglish(string text) => DetectFrenchEnglish(text.AsSpan());

    internal static string DetectFrenchEnglish(ReadOnlySpan<char> text)
    {
        int firstNonWhitespace = 0;
        while (firstNonWhitespace < text.Length && char.IsWhiteSpace(text[firstNonWhitespace]))
            firstNonWhitespace++;

        if (firstNonWhitespace == text.Length)
            return "en";

        // Short titles ("IP-1883 fix") are too sparse for n-gram profiles: use markers.
        if (text.Length < 20)
            return DetectByMarkers(text);

        double frenchSimilarity;
        double englishSimilarity;

        (frenchSimilarity, englishSimilarity) = ProfileSimilarities(text);

        if (Math.Abs(frenchSimilarity - englishSimilarity) < 0.02)
            return DetectByMarkers(text);

        return frenchSimilarity > englishSimilarity ? "fr" : "en";
    }

    private static string DetectByMarkers(ReadOnlySpan<char> text)
    {
        if (text.IndexOfAny(FrenchAccentChars) >= 0)
            return "fr";

        int frenchScore = 0;
        foreach (string marker in FrenchMarkers)
        {
            if (ContainsWholeWord(text, marker))
                frenchScore++;
        }

        int englishScore = 0;
        foreach (string marker in EnglishMarkers)
        {
            if (ContainsWholeWord(text, marker))
                englishScore++;
        }

        return frenchScore > englishScore ? "fr" : "en";
    }

    /// <summary>
    /// Matches <paramref name="marker"/> as a whole word: not surrounded by a letter on either
    /// side, so short queries and sentence-initial markers (« le », « Les chats ») count without
    /// turning « table » into « le ».
    /// </summary>
    private static bool ContainsWholeWord(ReadOnlySpan<char> text, string marker)
    {
        if (marker.Length == 0 || marker.Length > text.Length)
            return false;

        int lastStart = text.Length - marker.Length;

        for (int start = 0; start <= lastStart; start++)
        {
            int offset = 0;
            while (offset < marker.Length
                && char.ToLowerInvariant(text[start + offset]) == marker[offset])
            {
                offset++;
            }

            if (offset < marker.Length)
                continue;

            bool leftBoundary = start == 0 || !char.IsLetter(text[start - 1]);
            int after = start + marker.Length;
            bool rightBoundary = after == text.Length || !char.IsLetter(text[after]);

            if (leftBoundary && rightBoundary)
                return true;
        }

        return false;
    }

    private static (double French, double English) ProfileSimilarities(ReadOnlySpan<char> text)
    {
        int letterCount = 0;
        foreach (char c in text)
        {
            if (char.IsLetter(c) && ++letterCount >= MaxAnalysedLetters)
                break;
        }

        if (letterCount < 2)
            return (0, 0);

        int capacity = NextPowerOfTwo(Math.Max(16, (letterCount * 3) + 1));
        ulong[] rentedKeys = ArrayPool<ulong>.Shared.Rent(capacity);
        int[] rentedCounts = ArrayPool<int>.Shared.Rent(capacity);

        try
        {
            Span<ulong> keys = rentedKeys.AsSpan(0, capacity);
            Span<int> counts = rentedCounts.AsSpan(0, capacity);
            keys.Clear();

            int seen = 0;
            char previous = '\0';
            char beforePrevious = '\0';

            foreach (char raw in text)
            {
                if (!char.IsLetter(raw))
                    continue;

                char current = char.ToLowerInvariant(raw);

                if (seen >= 1)
                    AddCount(keys, counts, PackBigram(previous, current));

                if (seen >= 2)
                    AddCount(keys, counts, PackTrigram(beforePrevious, previous, current));

                beforePrevious = previous;
                previous = current;

                if (++seen >= MaxAnalysedLetters)
                    break;
            }

            double frenchDot = 0;
            double englishDot = 0;
            double inputNorm = 0;

            for (int slot = 0; slot < capacity; slot++)
            {
                ulong key = keys[slot];
                if (key == 0)
                    continue;

                int count = counts[slot];
                inputNorm += (double)count * count;

                if (FrenchProfile.TryGetValue(key, out double frenchReference))
                    frenchDot += count * frenchReference;

                if (EnglishProfile.TryGetValue(key, out double englishReference))
                    englishDot += count * englishReference;
            }

            if (inputNorm <= 0)
                return (0, 0);

            double inputNormRoot = Math.Sqrt(inputNorm);

            return (
                frenchDot / (inputNormRoot * Math.Sqrt(FrenchProfileNorm)),
                englishDot / (inputNormRoot * Math.Sqrt(EnglishProfileNorm)));
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(rentedKeys);
            ArrayPool<int>.Shared.Return(rentedCounts);
        }
    }

    private static void AddCount(Span<ulong> keys, Span<int> counts, ulong key)
    {
        int mask = keys.Length - 1;
        int slot = (int)(Mix(key) & (uint)mask);

        while (true)
        {
            ulong existing = keys[slot];

            if (existing == key)
            {
                counts[slot]++;
                return;
            }

            if (existing == 0)
            {
                keys[slot] = key;
                counts[slot] = 1;
                return;
            }

            slot = (slot + 1) & mask;
        }
    }

    private static int NextPowerOfTwo(int value)
    {
        int result = 16;
        while (result < value)
            result <<= 1;
        return result;
    }

    private static ulong Mix(ulong value)
    {
        value ^= value >> 33;
        value *= 0xff51afd7ed558ccdUL;
        value ^= value >> 33;
        return value;
    }

    private static ulong PackBigram(char first, char second) =>
        0x8000_0000_0000_0000UL | ((ulong)(ushort)first << 16) | (ushort)second;

    private static ulong PackTrigram(char first, char second, char third) =>
        ((ulong)(ushort)first << 32) | ((ulong)(ushort)second << 16) | (ushort)third;

    private static Dictionary<ulong, double> BuildProfile(string text)
    {
        var profile = new Dictionary<ulong, double>();

        int seen = 0;
        char previous = '\0';
        char beforePrevious = '\0';

        foreach (char raw in text)
        {
            if (!char.IsLetter(raw))
                continue;

            char current = char.ToLowerInvariant(raw);

            if (seen >= 1)
            {
                ulong bigram = PackBigram(previous, current);
                profile[bigram] = profile.TryGetValue(bigram, out double bigramCount) ? bigramCount + 1 : 1;
            }

            if (seen >= 2)
            {
                ulong trigram = PackTrigram(beforePrevious, previous, current);
                profile[trigram] = profile.TryGetValue(trigram, out double trigramCount) ? trigramCount + 1 : 1;
            }

            beforePrevious = previous;
            previous = current;
            seen++;
        }

        return profile;
    }

    private static double ProfileNorm(Dictionary<ulong, double> profile)
    {
        double norm = 0;
        foreach (double value in profile.Values)
            norm += value * value;
        return norm;
    }

    /// <summary>
    /// Returns the configured tokenizer branch for an explicit language code, bypassing automatic
    /// detection. Unknown languages fall back to the default tokenizer, mirroring the detector.
    /// </summary>
    /// <param name="language">Language code such as <c>"fr"</c> or <c>"en"</c>.</param>
    public ITokenizer TokenizerFor(string language)
    {
        ArgumentNullException.ThrowIfNull(language);

        if (string.IsNullOrWhiteSpace(language))
            throw new ArgumentException("Language must not be blank.", nameof(language));

        return string.Equals(language, _alternateLanguage, StringComparison.OrdinalIgnoreCase)
            ? _alternateTokenizer
            : _defaultTokenizer;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> Tokenize(string text)
    {
        if (text is null)
        {
            // Preserve the old null behaviour for a custom detector: it was handed the null, and the
            // chosen tokenizer decided what to do with it. The built-in detector reads null as empty.
            ITokenizer fallback = _detectLanguage(text!) == _alternateLanguage
                ? _alternateTokenizer
                : _defaultTokenizer;
            return fallback.Tokenize(text!);
        }

        ITokenizer tokenizer = Select(text.AsSpan());
        return tokenizer.Tokenize(text);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> Tokenize(ReadOnlySpan<char> text)
    {
        ITokenizer tokenizer = Select(text);
        return tokenizer.Tokenize(text);
    }

    /// <inheritdoc />
    public void TokenizeInto(ReadOnlySpan<char> text, List<string> destination)
    {
        ITokenizer tokenizer = Select(text);
        tokenizer.TokenizeInto(text, destination);
    }

    private ITokenizer Select(ReadOnlySpan<char> text)
    {
        string language = _builtInDetection
            ? DetectFrenchEnglish(text)
            : _detectLanguage(text.ToString());

        return language == _alternateLanguage ? _alternateTokenizer : _defaultTokenizer;
    }
}
