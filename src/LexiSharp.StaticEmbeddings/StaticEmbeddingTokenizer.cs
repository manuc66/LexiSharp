using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LexiSharp.StaticEmbeddings;

/// <summary>
/// A pure-BCL WordPiece tokenizer matching the Hugging Face <c>BertTokenizer</c> pipeline used by
/// Model2Vec checkpoints: added special tokens matched literally, BERT normalization (control
/// removal, CJK spacing, lowercasing, optional diacritic stripping), whitespace and punctuation
/// pre-tokenization, then greedy longest-match WordPiece with unknown tokens omitted from the
/// result.
/// </summary>
/// <remarks>
/// <para>
/// The tokenizer loads a <c>tokenizer.json</c> written by Hugging Face <c>tokenizers</c>, or falls
/// back to a BERT uncased <c>vocab.txt</c>. It deliberately applies <b>no post-processing</b>:
/// Model2Vec encodes token embeddings, not a sequence for a transformer, so no <c>[CLS]</c> or
/// <c>[SEP]</c> is inserted.
/// </para>
/// <para>
/// Tokenization follows the Model2Vec truncation rule: before tokenizing, the input is cut to
/// <c>maxLength × MedianTokenLength</c> Unicode scalar values; after tokenizing, the id list
/// (unknown ids included) is cut to <c>maxLength</c>, and unknown ids are then removed. A small
/// maximum length therefore has the same effect as Model2Vec's fast tokenizer and the generated
/// embeddings match its reference implementation.
/// </para>
/// <para>
/// Instances are immutable after construction and safe for concurrent use.
/// </para>
/// </remarks>
public sealed class StaticEmbeddingTokenizer
{
    private readonly Dictionary<string, int> _vocabulary;
    private readonly List<AddedToken> _addedTokens;
    private readonly int _unknownId;
    private readonly string _continuingPrefix;
    private readonly int _maxInputCharsPerWord;
    private readonly bool _cleanText;
    private readonly bool _handleChineseCharacters;
    private readonly bool _lowercase;
    private readonly bool _stripAccents;

    private StaticEmbeddingTokenizer(
        Dictionary<string, int> vocabulary,
        List<AddedToken> addedTokens,
        int vocabularySize,
        int unknownId,
        string continuingPrefix,
        int maxInputCharsPerWord,
        bool cleanText,
        bool handleChineseCharacters,
        bool lowercase,
        bool stripAccents)
    {
        _vocabulary = vocabulary;
        _addedTokens = addedTokens;
        _unknownId = unknownId;
        _continuingPrefix = continuingPrefix;
        _maxInputCharsPerWord = maxInputCharsPerWord;
        _cleanText = cleanText;
        _handleChineseCharacters = handleChineseCharacters;
        _lowercase = lowercase;
        _stripAccents = stripAccents;

        VocabularySize = vocabularySize;
        MedianTokenLength = ComputeMedianTokenLength(vocabulary, addedTokens);
        Fingerprint = ComputeFingerprint();
    }

    /// <summary>Number of token ids the vocabulary spans (maximum id + 1).</summary>
    public int VocabularySize { get; }

    /// <summary>Id of the unknown token; unknown pieces are removed from <see cref="Tokenize(string, int?)"/>'s result.</summary>
    public int UnknownId => _unknownId;

    /// <summary>
    /// Median character length of the vocabulary entries, the factor Model2Vec multiplies
    /// <c>max_length</c> by to bound how many characters are tokenized.
    /// </summary>
    public int MedianTokenLength { get; }

    /// <summary>Stable SHA-256 fingerprint of the vocabulary and normalization settings.</summary>
    internal string Fingerprint { get; }

    /// <summary>Loads a tokenizer from a <c>tokenizer.json</c> file.</summary>
    /// <param name="tokenizerJsonPath">Path to the checkpoint's <c>tokenizer.json</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="tokenizerJsonPath"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file is malformed or unsupported.</exception>
    /// <exception cref="NotSupportedException">The tokenizer uses a normalizer, pre-tokenizer or model this package does not implement.</exception>
    public StaticEmbeddingTokenizer(string tokenizerJsonPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenizerJsonPath);

        if (!File.Exists(tokenizerJsonPath))
            throw new FileNotFoundException($"Tokenizer file not found: {tokenizerJsonPath}", tokenizerJsonPath);

        var tokenizer = FromJson(File.ReadAllText(tokenizerJsonPath, Encoding.UTF8));

        _vocabulary = tokenizer._vocabulary;
        _addedTokens = tokenizer._addedTokens;
        _unknownId = tokenizer._unknownId;
        _continuingPrefix = tokenizer._continuingPrefix;
        _maxInputCharsPerWord = tokenizer._maxInputCharsPerWord;
        _cleanText = tokenizer._cleanText;
        _handleChineseCharacters = tokenizer._handleChineseCharacters;
        _lowercase = tokenizer._lowercase;
        _stripAccents = tokenizer._stripAccents;
        VocabularySize = tokenizer.VocabularySize;
        MedianTokenLength = tokenizer.MedianTokenLength;
        Fingerprint = tokenizer.Fingerprint;
    }

    /// <summary>Loads a tokenizer from a Model2Vec directory: <c>tokenizer.json</c> if present, else <c>vocab.txt</c>.</summary>
    /// <param name="directory">Directory containing the tokenizer files.</param>
    /// <exception cref="ArgumentException"><paramref name="directory"/> is empty.</exception>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    /// <exception cref="FileNotFoundException">Neither <c>tokenizer.json</c> nor <c>vocab.txt</c> exists.</exception>
    public static StaticEmbeddingTokenizer FromDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Tokenizer directory not found: {Path.GetFullPath(directory)}");

        string jsonPath = Path.Combine(directory, "tokenizer.json");

        if (File.Exists(jsonPath))
            return FromJson(File.ReadAllText(jsonPath, Encoding.UTF8));

        string vocabularyPath = Path.Combine(directory, "vocab.txt");

        if (File.Exists(vocabularyPath))
            return FromVocabulary(File.ReadAllLines(vocabularyPath, Encoding.UTF8));

        throw new FileNotFoundException(
            $"No tokenizer.json or vocab.txt found in '{Path.GetFullPath(directory)}'.",
            directory);
    }

    /// <summary>Parses a Hugging Face <c>tokenizer.json</c> document.</summary>
    /// <param name="json">The JSON contents of a <c>tokenizer.json</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="json"/> is empty.</exception>
    /// <exception cref="InvalidDataException">The document is malformed or missing required parts.</exception>
    /// <exception cref="NotSupportedException">The tokenizer uses a normalizer, pre-tokenizer or model this package does not implement.</exception>
    public static StaticEmbeddingTokenizer FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        using JsonDocument document = JsonFile.Parse(Encoding.UTF8.GetBytes(json), "tokenizer.json");
        JsonElement root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("tokenizer.json must be a JSON object.");

        bool cleanText = false;
        bool handleChineseCharacters = false;
        bool lowercase = false;
        bool stripAccents = false;

        if (root.TryGetProperty("normalizer", out JsonElement normalizer) && normalizer.ValueKind != JsonValueKind.Null)
        {
            string? type = ReadOptionalString(normalizer, "type", "normalizer");

            if (!string.Equals(type, "BertNormalizer", StringComparison.Ordinal))
            {
                throw new NotSupportedException(
                    $"Unsupported tokenizer normalizer '{type ?? "(missing)"}'; only BertNormalizer is supported.");
            }

            cleanText = ReadOptionalBool(normalizer, "clean_text", false, "normalizer");
            handleChineseCharacters = ReadOptionalBool(normalizer, "handle_chinese_chars", false, "normalizer");
            lowercase = ReadOptionalBool(normalizer, "lowercase", false, "normalizer");
            bool? configuredStripAccents = ReadNullableBool(normalizer, "strip_accents", "normalizer");
            stripAccents = configuredStripAccents ?? lowercase;
        }

        if (root.TryGetProperty("pre_tokenizer", out JsonElement preTokenizer) && preTokenizer.ValueKind != JsonValueKind.Null)
        {
            string? type = ReadOptionalString(preTokenizer, "type", "pre_tokenizer");

            if (!string.Equals(type, "BertPreTokenizer", StringComparison.Ordinal))
            {
                throw new NotSupportedException(
                    $"Unsupported tokenizer pre_tokenizer '{type ?? "(missing)"}'; only BertPreTokenizer is supported.");
            }
        }

        if (!root.TryGetProperty("model", out JsonElement model) || model.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("tokenizer.json is missing its 'model' object.");

        string? modelType = ReadOptionalString(model, "type", "model");

        if (!string.Equals(modelType, "WordPiece", StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"Unsupported tokenizer model '{modelType ?? "(missing)"}'; only WordPiece is supported.");
        }

        string? unknownToken = ReadRequiredString(model, "unk_token", "model");
        string continuingPrefix = ReadOptionalString(model, "continuing_subword_prefix", "model") ?? "##";
        int maxInputCharsPerWord = ReadOptionalInt(model, "max_input_chars_per_word", 100, "model");

        if (maxInputCharsPerWord <= 0)
            throw new InvalidDataException("'model.max_input_chars_per_word' must be positive.");

        if (!model.TryGetProperty("vocab", out JsonElement vocabElement) || vocabElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("tokenizer.json is missing its 'model.vocab' object.");

        var vocabulary = new Dictionary<string, int>(StringComparer.Ordinal);
        int maxId = -1;

        foreach (JsonProperty entry in vocabElement.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt32(out int id) || id < 0)
                throw new InvalidDataException($"Token '{entry.Name}' has an invalid id in tokenizer.json.");

            vocabulary.TryAdd(entry.Name, id);
            maxId = Math.Max(maxId, id);
        }

        if (vocabulary.Count == 0)
            throw new InvalidDataException("tokenizer.json has an empty vocabulary.");

        if (!vocabulary.TryGetValue(unknownToken!, out int unknownId))
            throw new InvalidDataException($"Unknown token '{unknownToken}' is missing from the vocabulary.");

        var addedTokens = new List<AddedToken>();

        if (root.TryGetProperty("added_tokens", out JsonElement added) && added.ValueKind != JsonValueKind.Null)
        {
            if (added.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("'added_tokens' must be an array.");

            foreach (JsonElement item in added.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Each entry of 'added_tokens' must be an object.");

                int id = ReadRequiredInt(item, "id", "added_tokens");
                string content = ReadRequiredString(item, "content", "added_tokens");
                bool singleWord = ReadOptionalBool(item, "single_word", false, "added_tokens");
                bool lstrip = ReadOptionalBool(item, "lstrip", false, "added_tokens");
                bool rstrip = ReadOptionalBool(item, "rstrip", false, "added_tokens");
                bool normalized = ReadOptionalBool(item, "normalized", false, "added_tokens");

                if (id < 0 || content.Length == 0)
                    throw new InvalidDataException("Added token has a negative id or empty content.");

                if (lstrip || rstrip || normalized)
                {
                    throw new NotSupportedException(
                        $"Added token '{content}' sets lstrip, rstrip or normalized; literal added tokens with those flags off are the supported form.");
                }

                addedTokens.Add(new AddedToken(content, id, singleWord));
                maxId = Math.Max(maxId, id);
            }
        }

        // Longest first so a longer added token wins at the same position, matching the
        // leftmost-longest behavior of the reference tokenizer's added vocabulary.
        addedTokens.Sort(static (left, right) =>
        {
            int byLength = right.Content.Length.CompareTo(left.Content.Length);
            return byLength != 0 ? byLength : StringComparer.Ordinal.Compare(left.Content, right.Content);
        });

        return new StaticEmbeddingTokenizer(
            vocabulary,
            addedTokens,
            maxId + 1,
            unknownId,
            continuingPrefix,
            maxInputCharsPerWord,
            cleanText,
            handleChineseCharacters,
            lowercase,
            stripAccents);
    }

    /// <summary>
    /// Builds a BERT uncased tokenizer from a <c>vocab.txt</c>-shaped vocabulary in id order. The
    /// standard special tokens present in the vocabulary are matched literally, as the reference
    /// BERT tokenizer does; no post-processing tokens are inserted.
    /// </summary>
    /// <param name="vocabulary">Tokens in id order; the item at index <c>n</c> has id <c>n</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="vocabulary"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The vocabulary is empty or lacks <c>[UNK]</c>.</exception>
    public static StaticEmbeddingTokenizer FromVocabulary(IEnumerable<string> vocabulary)
    {
        ArgumentNullException.ThrowIfNull(vocabulary);

        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        int maxId = -1;
        int id = 0;

        foreach (string raw in vocabulary)
        {
            string token = raw.TrimEnd('\r');

            if (token.Length > 0)
                map.TryAdd(token, id);

            maxId = Math.Max(maxId, id);
            id++;
        }

        if (map.Count == 0)
            throw new InvalidDataException("The vocabulary is empty.");

        if (!map.TryGetValue("[UNK]", out int unknownId))
            throw new InvalidDataException("The vocabulary has no [UNK] token.");

        var addedTokens = new List<AddedToken>();

        foreach (string special in new[] { "[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]" })
        {
            if (map.TryGetValue(special, out int specialId))
                addedTokens.Add(new AddedToken(special, specialId, SingleWord: false));
        }

        addedTokens.Sort(static (left, right) =>
        {
            int byLength = right.Content.Length.CompareTo(left.Content.Length);
            return byLength != 0 ? byLength : StringComparer.Ordinal.Compare(left.Content, right.Content);
        });

        return new StaticEmbeddingTokenizer(
            map,
            addedTokens,
            maxId + 1,
            unknownId,
            "##",
            100,
            cleanText: true,
            handleChineseCharacters: true,
            lowercase: true,
            stripAccents: true);
    }

    /// <summary>
    /// Tokenizes a text exactly as Model2Vec's tokenizer does: no special tokens, whitespace and
    /// punctuation splitting, WordPiece, optional truncation, unknown tokens omitted.
    /// </summary>
    /// <param name="text">Text to tokenize.</param>
    /// <param name="maxLength">
    /// Maximum number of tokens to keep, or <see langword="null"/> for no truncation. The input is
    /// first truncated to <c>maxLength × MedianTokenLength</c> Unicode scalar values, matching the
    /// reference fast tokenizer.
    /// </param>
    /// <returns>Token ids in order; <see cref="UnknownId"/> never appears.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxLength"/> is negative.</exception>
    public IReadOnlyList<int> Tokenize(string text, int? maxLength = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (maxLength is < 0)
            throw new ArgumentOutOfRangeException(nameof(maxLength), maxLength, "maxLength cannot be negative.");

        string source = text;

        if (maxLength is int limit)
        {
            long maxCharacters = (long)limit * MedianTokenLength;
            int keepCharacters = maxCharacters >= int.MaxValue ? int.MaxValue : (int)maxCharacters;
            source = TruncateCodePoints(source, keepCharacters);
        }

        var raw = new List<int>(Math.Min(source.Length, 256));
        TokenizeInto(source, raw);

        int count = maxLength is int cut ? Math.Min(raw.Count, cut) : raw.Count;
        var ids = new List<int>(count);

        for (int i = 0; i < count; i++)
        {
            if (raw[i] != _unknownId)
                ids.Add(raw[i]);
        }

        return ids;
    }

    private void TokenizeInto(string source, List<int> ids)
    {
        var segment = new StringBuilder();
        int index = 0;

        while (index < source.Length)
        {
            if (TryMatchAddedToken(source, index, out AddedToken? added))
            {
                if (segment.Length > 0)
                {
                    ProcessSegment(segment.ToString(), ids);
                    segment.Clear();
                }

                ids.Add(added!.Id);
                index += added.Content.Length;
                continue;
            }

            if (Rune.DecodeFromUtf16(source.AsSpan(index), out _, out int consumed) != OperationStatus.Done)
                consumed = 1;

            segment.Append(source, index, consumed);
            index += consumed;
        }

        if (segment.Length > 0)
            ProcessSegment(segment.ToString(), ids);
    }

    private bool TryMatchAddedToken(string source, int index, out AddedToken? match)
    {
        ReadOnlySpan<char> remaining = source.AsSpan(index);

        foreach (AddedToken token in _addedTokens)
        {
            if (!remaining.StartsWith(token.Content, StringComparison.Ordinal))
                continue;

            if (token.SingleWord && IsInsideWord(source, index, token.Content.Length))
                continue;

            match = token;
            return true;
        }

        match = null;
        return false;
    }

    private static bool IsInsideWord(string source, int index, int length)
    {
        if (index > 0 && char.IsLetterOrDigit(source[index - 1]))
            return true;

        int after = index + length;
        return after < source.Length && char.IsLetterOrDigit(source[after]);
    }

    private void ProcessSegment(string segment, List<int> ids)
    {
        string normalized = Normalize(segment);
        var word = new StringBuilder();

        foreach (Rune rune in normalized.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                FlushWord(word, ids);
            }
            else if (IsPunctuation(rune))
            {
                FlushWord(word, ids);
                AppendWordPiece(rune.ToString(), ids);
            }
            else
            {
                word.Append(rune.ToString());
            }
        }

        FlushWord(word, ids);
    }

    private void FlushWord(StringBuilder word, List<int> ids)
    {
        if (word.Length == 0)
            return;

        AppendWordPiece(word.ToString(), ids);
        word.Clear();
    }

    private string Normalize(string text)
    {
        string current = text;

        if (_cleanText)
            current = CleanText(current);

        if (_handleChineseCharacters)
            current = HandleChineseCharacters(current);

        if (_lowercase)
            current = ToLowercase(current);

        if (_stripAccents)
            current = StripAccents(current);

        return current;
    }

    private static string ToLowercase(string text)
    {
        // .NET's invariant casing leaves U+0130 unchanged while the reference Rust/Unicode
        // lowercasing expands it to "i" followed by a combining dot above (which the accent
        // stripping step then removes); it is the only code point where the two mappings differ.
        if (!text.Contains('\u0130'))
            return text.ToLowerInvariant();

        string[] parts = text.Split('\u0130');
        var builder = new StringBuilder(text.Length + parts.Length);

        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                builder.Append('i');
                builder.Append('\u0307');
            }

            builder.Append(parts[i].ToLowerInvariant());
        }

        return builder.ToString();
    }

    private static string CleanText(string text)
    {
        var builder = new StringBuilder(text.Length);

        foreach (Rune rune in text.EnumerateRunes())
        {
            if (rune.Value == 0 || rune.Value == 0xFFFD || IsControl(rune))
                continue;

            if (Rune.IsWhiteSpace(rune))
                builder.Append(' ');
            else
                builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    private static bool IsControl(Rune rune)
    {
        if (rune.Value is '\t' or '\n' or '\r')
            return false;

        UnicodeCategory category = Rune.GetUnicodeCategory(rune);
        return category is UnicodeCategory.Control or UnicodeCategory.Format;
    }

    private static string HandleChineseCharacters(string text)
    {
        var builder = new StringBuilder(text.Length + 8);

        foreach (Rune rune in text.EnumerateRunes())
        {
            if (IsChineseCharacter(rune.Value))
            {
                builder.Append(' ');
                builder.Append(rune.ToString());
                builder.Append(' ');
            }
            else
            {
                builder.Append(rune.ToString());
            }
        }

        return builder.ToString();
    }

    private static bool IsChineseCharacter(int codePoint) =>
        codePoint is >= 0x4E00 and <= 0x9FFF
            or >= 0x3400 and <= 0x4DBF
            or >= 0x20000 and <= 0x2A6DF
            or >= 0x2A700 and <= 0x2B73F
            or >= 0x2B740 and <= 0x2B81F
            or >= 0x2B820 and <= 0x2CEAF
            or >= 0xF900 and <= 0xFAFF
            or >= 0x2F800 and <= 0x2FA1F;

    private static bool IsPunctuation(Rune rune)
    {
        int value = rune.Value;

        if ((value >= '!' && value <= '/')
            || (value >= ':' && value <= '@')
            || (value >= '[' && value <= '`')
            || (value >= '{' && value <= '~'))
        {
            return true;
        }

        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.ConnectorPunctuation
                or UnicodeCategory.DashPunctuation
                or UnicodeCategory.OpenPunctuation
                or UnicodeCategory.ClosePunctuation
                or UnicodeCategory.InitialQuotePunctuation
                or UnicodeCategory.FinalQuotePunctuation
                or UnicodeCategory.OtherPunctuation => true,
            _ => false,
        };
    }

    private static string StripAccents(string text)
    {
        string decomposed = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);

        foreach (Rune rune in decomposed.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.NonSpacingMark)
                builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    private void AppendWordPiece(string word, List<int> ids)
    {
        var boundaries = new List<int> { 0 };
        int position = 0;

        while (position < word.Length)
        {
            if (Rune.DecodeFromUtf16(word.AsSpan(position), out _, out int consumed) != OperationStatus.Done)
                consumed = 1;

            position += consumed;
            boundaries.Add(position);
        }

        int runeCount = boundaries.Count - 1;

        if (runeCount > _maxInputCharsPerWord)
        {
            ids.Add(_unknownId);
            return;
        }

        var pieces = new List<int>();
        int start = 0;

        while (start < runeCount)
        {
            int end = runeCount;
            int found = -1;

            while (start < end)
            {
                int startChar = boundaries[start];
                int endChar = boundaries[end];
                string slice = word.Substring(startChar, endChar - startChar);
                string candidate = start == 0 ? slice : _continuingPrefix + slice;

                if (_vocabulary.TryGetValue(candidate, out int id))
                {
                    found = id;
                    break;
                }

                end--;
            }

            if (found < 0)
            {
                // The reference WordPiece emits a single unknown token for the whole word, so
                // pieces matched before the failure are discarded.
                ids.Add(_unknownId);
                return;
            }

            pieces.Add(found);
            start = end;
        }

        ids.AddRange(pieces);
    }

    private static string TruncateCodePoints(string text, int maxCharacters)
    {
        if (maxCharacters <= 0)
            return string.Empty;

        if (text.Length <= maxCharacters)
            return text;

        int count = 0;
        int index = 0;

        while (index < text.Length && count < maxCharacters)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(index), out _, out int consumed) != OperationStatus.Done)
                consumed = 1;

            index += consumed;
            count++;
        }

        return index >= text.Length ? text : text[..index];
    }

    private static int ComputeMedianTokenLength(Dictionary<string, int> vocabulary, List<AddedToken> addedTokens)
    {
        var lengths = new List<int>(vocabulary.Count + addedTokens.Count);
        var seen = new HashSet<string>(vocabulary.Keys, StringComparer.Ordinal);

        foreach (string token in vocabulary.Keys)
            lengths.Add(CountRunes(token));

        foreach (AddedToken token in addedTokens)
        {
            if (seen.Add(token.Content))
                lengths.Add(CountRunes(token.Content));
        }

        if (lengths.Count == 0)
            return 1;

        lengths.Sort();
        return Math.Max(1, lengths[lengths.Count / 2]);
    }

    private static int CountRunes(string token)
    {
        int count = 0;
        int index = 0;

        while (index < token.Length)
        {
            if (Rune.DecodeFromUtf16(token.AsSpan(index), out _, out int consumed) != OperationStatus.Done)
                consumed = 1;

            index += consumed;
            count++;
        }

        return count;
    }

    private string ComputeFingerprint()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendField(hash, "lexisharp-static-tokenizer-v1");
        AppendField(hash, _cleanText ? "1" : "0");
        AppendField(hash, _handleChineseCharacters ? "1" : "0");
        AppendField(hash, _lowercase ? "1" : "0");
        AppendField(hash, _stripAccents ? "1" : "0");
        AppendField(hash, _continuingPrefix);
        AppendField(hash, _maxInputCharsPerWord.ToString(CultureInfo.InvariantCulture));
        AppendField(hash, _unknownId.ToString(CultureInfo.InvariantCulture));

        foreach (var entry in _vocabulary.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            AppendField(hash, $"{entry.Key}:{entry.Value.ToString(CultureInfo.InvariantCulture)}");

        foreach (AddedToken token in _addedTokens.OrderBy(token => token.Content, StringComparer.Ordinal))
        {
            AppendField(hash, token.Content);
            AppendField(hash, token.Id.ToString(CultureInfo.InvariantCulture));
            AppendField(hash, token.SingleWord ? "1" : "0");
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void AppendField(IncrementalHash hash, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        hash.AppendData(Encoding.ASCII.GetBytes(bytes.Length.ToString("x8", CultureInfo.InvariantCulture)));
        hash.AppendData(bytes);
    }

    private static string ReadRequiredString(JsonElement element, string property, string context)
    {
        if (!element.TryGetProperty(property, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"'{context}.{property}' is missing or not a string.");

        return value.GetString()!;
    }

    private static string? ReadOptionalString(JsonElement element, string property, string context)
    {
        if (!element.TryGetProperty(property, out JsonElement value))
            return null;

        if (value.ValueKind == JsonValueKind.Null)
            return null;

        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"'{context}.{property}' must be a string.");

        return value.GetString();
    }

    private static int ReadRequiredInt(JsonElement element, string property, string context)
    {
        if (!element.TryGetProperty(property, out JsonElement value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out int result))
        {
            throw new InvalidDataException($"'{context}.{property}' is missing or not an integer.");
        }

        return result;
    }

    private static int ReadOptionalInt(JsonElement element, string property, int fallback, string context)
    {
        if (!element.TryGetProperty(property, out JsonElement value))
            return fallback;

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result))
            throw new InvalidDataException($"'{context}.{property}' must be an integer.");

        return result;
    }

    private static bool ReadOptionalBool(JsonElement element, string property, bool fallback, string context)
    {
        if (!element.TryGetProperty(property, out JsonElement value))
            return fallback;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidDataException($"'{context}.{property}' must be a boolean."),
        };
    }

    private static bool? ReadNullableBool(JsonElement element, string property, string context)
    {
        if (!element.TryGetProperty(property, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidDataException($"'{context}.{property}' must be a boolean or null."),
        };
    }

    private sealed record AddedToken(string Content, int Id, bool SingleWord);
}
