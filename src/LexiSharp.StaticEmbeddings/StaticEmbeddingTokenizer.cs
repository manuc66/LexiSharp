using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LexiSharp.StaticEmbeddings;

/// <summary>
/// A pure-BCL tokenizer matching the Hugging Face <c>tokenizers</c> pipelines used by Model2Vec
/// checkpoints: added tokens matched literally or after normalization, the BERT, sequence,
/// replace, strip, unicodedata and SentencePiece precompiled normalizers, whitespace,
/// punctuation, metaspace and fixed-length pre-tokenization, then WordPiece, WordLevel or
/// Unigram tokenization with unknown tokens omitted from the result.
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
    private readonly StaticTokenizerNormalizer? _normalizer;
    private readonly StaticTokenizerPreTokenizer? _preTokenizer;
    private readonly StaticTokenizerModel _model;
    private readonly AddedTokenSet _nonNormalizedAdded;
    private readonly AddedTokenSet _normalizedAdded;
    private readonly int _unknownId;

    private StaticEmbeddingTokenizer(
        StaticTokenizerNormalizer? normalizer,
        StaticTokenizerPreTokenizer? preTokenizer,
        StaticTokenizerModel model,
        List<AddedToken> addedTokens,
        AddedTokenSet nonNormalizedAdded,
        AddedTokenSet normalizedAdded,
        int vocabularySize,
        string fingerprint)
    {
        _normalizer = normalizer;
        _preTokenizer = preTokenizer;
        _model = model;
        _nonNormalizedAdded = nonNormalizedAdded;
        _normalizedAdded = normalizedAdded;
        _unknownId = model.UnknownId;

        VocabularySize = vocabularySize;
        MedianTokenLength = ComputeMedianTokenLength(model, addedTokens);
        Fingerprint = fingerprint;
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

    /// <summary>Stable SHA-256 fingerprint of the vocabulary and tokenizer settings.</summary>
    internal string Fingerprint { get; }

    /// <summary>Loads a tokenizer from a <c>tokenizer.json</c> file.</summary>
    /// <param name="tokenizerJsonPath">Path to the checkpoint's <c>tokenizer.json</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="tokenizerJsonPath"/> is empty.</exception>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file is malformed or unsupported.</exception>
    /// <exception cref="NotSupportedException">The tokenizer uses a normalizer, pre-tokenizer or model this package does not implement.</exception>
    public StaticEmbeddingTokenizer(string tokenizerJsonPath) : this(LoadTokenizerFile(tokenizerJsonPath))
    {
    }

    private StaticEmbeddingTokenizer(StaticEmbeddingTokenizer source)
    {
        _normalizer = source._normalizer;
        _preTokenizer = source._preTokenizer;
        _model = source._model;
        _nonNormalizedAdded = source._nonNormalizedAdded;
        _normalizedAdded = source._normalizedAdded;
        _unknownId = source._unknownId;
        VocabularySize = source.VocabularySize;
        MedianTokenLength = source.MedianTokenLength;
        Fingerprint = source.Fingerprint;
    }

    private static StaticEmbeddingTokenizer LoadTokenizerFile(string tokenizerJsonPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenizerJsonPath);

        if (!File.Exists(tokenizerJsonPath))
            throw new FileNotFoundException($"Tokenizer file not found: {tokenizerJsonPath}", tokenizerJsonPath);

        return new StaticEmbeddingTokenizer(FromUtf8Json(File.ReadAllBytes(tokenizerJsonPath)));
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
            return FromUtf8Json(File.ReadAllBytes(jsonPath));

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
        return FromUtf8Json(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>Parses a tokenizer from its UTF-8 bytes without a UTF-16 round-trip.</summary>
    internal static StaticEmbeddingTokenizer FromUtf8Json(byte[] jsonBytes)
    {
        if (jsonBytes.Length == 0)
            throw new ArgumentException("The tokenizer JSON cannot be empty.", nameof(jsonBytes));

        ParsedTokenizerJson? parsed = TryParseTokenizerJsonStreaming(jsonBytes);

        if (parsed is null)
        {
            using JsonDocument document = JsonFile.Parse(jsonBytes, "tokenizer.json");
            JsonElement root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("tokenizer.json must be a JSON object.");

            parsed = ParseTokenizerJsonDocument(root);
        }

        return BuildTokenizer(parsed, jsonBytes);
    }

    private sealed record ParsedTokenizerJson(
        StaticTokenizerNormalizer? Normalizer,
        StaticTokenizerPreTokenizer? PreTokenizer,
        StaticTokenizerModel Model,
        List<AddedToken> AddedTokens);

    private static ParsedTokenizerJson ParseTokenizerJsonDocument(JsonElement root)
    {
        StaticTokenizerNormalizer? normalizer = null;

        if (root.TryGetProperty("normalizer", out JsonElement normalizerElement) && normalizerElement.ValueKind != JsonValueKind.Null)
            normalizer = ParseNormalizer(normalizerElement);

        StaticTokenizerPreTokenizer? preTokenizer = null;

        if (root.TryGetProperty("pre_tokenizer", out JsonElement preTokenizerElement) && preTokenizerElement.ValueKind != JsonValueKind.Null)
            preTokenizer = ParsePreTokenizer(preTokenizerElement);

        if (!root.TryGetProperty("model", out JsonElement modelElement) || modelElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("tokenizer.json is missing its 'model' object.");

        StaticTokenizerModel model = ParseModel(modelElement);
        List<AddedToken> addedTokens = ParseAddedTokens(root);
        return new ParsedTokenizerJson(normalizer, preTokenizer, model, addedTokens);
    }

    private static StaticEmbeddingTokenizer BuildTokenizer(ParsedTokenizerJson parsed, byte[] jsonBytes)
    {
        StaticTokenizerNormalizer? normalizer = parsed.Normalizer;
        StaticTokenizerPreTokenizer? preTokenizer = parsed.PreTokenizer;
        StaticTokenizerModel model = parsed.Model;
        List<AddedToken> addedTokens = parsed.AddedTokens;

        int maxId = model.MaxVocabularyId;

        foreach (AddedToken token in addedTokens)
            maxId = Math.Max(maxId, token.Id);

        string? legacyFingerprint = null;

        if (model is WordPieceTokenizerModel wordPiece
            && preTokenizer is BertPreTokenizer
            && (normalizer is null or BertNormalizer)
            && addedTokens.TrueForAll(static token => !token.Lstrip && !token.Rstrip && !token.Normalized))
        {
            bool cleanText = false;
            bool handleChineseCharacters = false;
            bool lowercase = false;
            bool stripAccents = false;

            if (normalizer is BertNormalizer bert)
            {
                cleanText = bert.CleanText;
                handleChineseCharacters = bert.HandleChineseCharacters;
                lowercase = bert.Lowercase;
                stripAccents = bert.StripAccents;
            }

            legacyFingerprint = ComputeLegacyFingerprint(
                cleanText,
                handleChineseCharacters,
                lowercase,
                stripAccents,
                wordPiece.ContinuingPrefix,
                wordPiece.MaxInputCharsPerWord,
                model.UnknownId,
                wordPiece.Vocabulary,
                addedTokens);
        }

        string fingerprint = legacyFingerprint ?? ComputeFingerprintV2(jsonBytes);
        return Create(normalizer, preTokenizer, model, addedTokens, maxId + 1, fingerprint);
    }

    private static StaticEmbeddingTokenizer Create(
        StaticTokenizerNormalizer? normalizer,
        StaticTokenizerPreTokenizer? preTokenizer,
        StaticTokenizerModel model,
        List<AddedToken> addedTokens,
        int vocabularySize,
        string fingerprint)
    {
        var nonNormalizedList = new List<AddedToken>();
        var normalizedList = new List<AddedToken>();

        foreach (AddedToken token in addedTokens)
        {
            if (token.Normalized)
                normalizedList.Add(token);
            else
                nonNormalizedList.Add(token);
        }

        var nonNormalizedSet = new AddedTokenSet(nonNormalizedList, static token => token.Content);
        var normalizedSet = new AddedTokenSet(normalizedList, token =>
        {
            string pattern = normalizer is null ? token.Content : normalizer.Normalize(token.Content);

            if (pattern.Length == 0)
            {
                throw new InvalidDataException(
                    $"Added token '{token.Content}' normalizes to an empty string.");
            }

            return pattern;
        });

        return new StaticEmbeddingTokenizer(
            normalizer,
            preTokenizer,
            model,
            addedTokens,
            nonNormalizedSet,
            normalizedSet,
            vocabularySize,
            fingerprint);
    }

    internal static StaticEmbeddingTokenizer FromBinaryParts(
        StaticTokenizerNormalizer? normalizer,
        StaticTokenizerPreTokenizer? preTokenizer,
        StaticTokenizerModel model,
        List<AddedToken> addedTokens,
        int vocabularySize,
        string fingerprint) =>
        Create(normalizer, preTokenizer, model, addedTokens, vocabularySize, fingerprint);

    internal StaticTokenizerNormalizer? Normalizer => _normalizer;

    internal StaticTokenizerPreTokenizer? PreTokenizer => _preTokenizer;

    internal StaticTokenizerModel Model => _model;

    internal AddedToken[] NonNormalizedAddedTokens => _nonNormalizedAdded.Tokens;

    internal AddedToken[] NormalizedAddedTokens => _normalizedAdded.Tokens;

    internal byte[] SerializeBinary() => StaticTokenizerBinary.Serialize(this);

    internal static StaticEmbeddingTokenizer DeserializeBinary(byte[] bytes) =>
        StaticTokenizerBinary.Deserialize(bytes);

    /// <summary>
    /// Reads the standard <c>tokenizer.json</c> structure with <see cref="Utf8JsonReader"/>: the
    /// large vocabulary and added-token collections are parsed straight from UTF-8 without building
    /// a DOM for every token. Anything unexpected returns null so the JsonDocument path can report
    /// the same detailed errors as before.
    /// </summary>
    private static ParsedTokenizerJson? TryParseTokenizerJsonStreaming(byte[] jsonBytes)
    {
        ReadOnlySpan<byte> payload = jsonBytes;

        if (payload.Length >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF)
            payload = payload[3..];

        try
        {
            var reader = new Utf8JsonReader(payload, new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return null;

            StaticTokenizerNormalizer? normalizer = null;
            StaticTokenizerPreTokenizer? preTokenizer = null;
            StaticTokenizerModel? model = null;
            List<AddedToken>? addedTokens = null;
            bool sawModel = false;
            bool closed = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    closed = true;
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                    return null;

                string? name = reader.GetString();

                if (!reader.Read())
                    return null;

                switch (name)
                {
                    case "normalizer":
                        if (reader.TokenType == JsonTokenType.Null)
                        {
                            normalizer = null;
                        }
                        else
                        {
                            using JsonDocument value = JsonDocument.ParseValue(ref reader);
                            normalizer = ParseNormalizer(value.RootElement.Clone());
                        }
                        break;

                    case "pre_tokenizer":
                        if (reader.TokenType == JsonTokenType.Null)
                        {
                            preTokenizer = null;
                        }
                        else
                        {
                            using JsonDocument value = JsonDocument.ParseValue(ref reader);
                            preTokenizer = ParsePreTokenizer(value.RootElement.Clone());
                        }
                        break;

                    case "added_tokens":
                        if (reader.TokenType == JsonTokenType.Null)
                        {
                            addedTokens = new List<AddedToken>();
                        }
                        else if (reader.TokenType == JsonTokenType.StartArray)
                        {
                            addedTokens = TryParseAddedTokensStreaming(ref reader);
                            if (addedTokens is null)
                                return null;
                        }
                        else
                        {
                            return null;
                        }
                        break;

                    case "model":
                        if (reader.TokenType != JsonTokenType.StartObject)
                            return null;

                        model = TryParseModelStreaming(ref reader);
                        if (model is null)
                            return null;

                        sawModel = true;
                        break;

                    default:
                        reader.Skip();
                        break;
                }
            }

            if (!closed || !sawModel || model is null || reader.Read())
                return null;

            return new ParsedTokenizerJson(normalizer, preTokenizer, model, addedTokens ?? new List<AddedToken>());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<AddedToken>? TryParseAddedTokensStreaming(ref Utf8JsonReader reader)
    {
        var tokens = new List<AddedToken>();

        while (true)
        {
            if (!reader.Read())
                return null;

            if (reader.TokenType == JsonTokenType.EndArray)
                return tokens;

            if (reader.TokenType != JsonTokenType.StartObject)
                return null;

            int id = -1;
            string? content = null;
            bool singleWord = false;
            bool lstrip = false;
            bool rstrip = false;
            bool normalized = false;
            bool special = false;
            bool hasId = false;
            bool hasContent = false;

            while (true)
            {
                if (!reader.Read())
                    return null;

                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                if (reader.TokenType != JsonTokenType.PropertyName)
                    return null;

                string? name = reader.GetString();

                if (!reader.Read())
                    return null;

                switch (name)
                {
                    case "id":
                        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out id))
                            return null;

                        hasId = true;
                        break;

                    case "content":
                        if (reader.TokenType != JsonTokenType.String)
                            return null;

                        content = reader.GetString();
                        hasContent = true;
                        break;

                    case "single_word":
                        if (!TryReadOptionalBoolToken(ref reader, ref singleWord))
                            return null;
                        break;

                    case "lstrip":
                        if (!TryReadOptionalBoolToken(ref reader, ref lstrip))
                            return null;
                        break;

                    case "rstrip":
                        if (!TryReadOptionalBoolToken(ref reader, ref rstrip))
                            return null;
                        break;

                    case "normalized":
                        if (!TryReadOptionalBoolToken(ref reader, ref normalized))
                            return null;
                        break;

                    case "special":
                        if (!TryReadOptionalBoolToken(ref reader, ref special))
                            return null;
                        break;

                    default:
                        reader.Skip();
                        break;
                }
            }

            if (!hasId || !hasContent || content is null || id < 0 || content.Length == 0)
                return null;

            tokens.Add(new AddedToken(content, id, singleWord, lstrip, rstrip, normalized, special));
        }
    }

    private static bool TryReadOptionalBoolToken(ref Utf8JsonReader reader, ref bool value)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.True:
                value = true;
                return true;

            case JsonTokenType.False:
                value = false;
                return true;

            case JsonTokenType.Null:
                value = false;
                return true;

            default:
                return false;
        }
    }

    private static StaticTokenizerModel? TryParseModelStreaming(ref Utf8JsonReader reader)
    {
        string? modelType = null;
        string? unknownToken = null;
        string? continuingPrefix = null;
        int maxInputCharsPerWord = 100;
        int? unknownId = null;
        bool byteFallback = false;
        Dictionary<string, int>? vocabulary = null;
        int maxVocabularyId = -1;
        List<string>? unigramTokens = null;
        List<double>? unigramScores = null;

        while (true)
        {
            if (!reader.Read())
                return null;

            if (reader.TokenType == JsonTokenType.EndObject)
                break;

            if (reader.TokenType != JsonTokenType.PropertyName)
                return null;

            string? name = reader.GetString();

            if (!reader.Read())
                return null;

            switch (name)
            {
                case "type":
                    if (reader.TokenType != JsonTokenType.String)
                        return null;

                    modelType = reader.GetString();
                    break;

                case "unk_token":
                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        unknownToken = null;
                    }
                    else if (reader.TokenType == JsonTokenType.String)
                    {
                        unknownToken = reader.GetString();
                    }
                    else
                    {
                        return null;
                    }
                    break;

                case "continuing_subword_prefix":
                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        continuingPrefix = null;
                    }
                    else if (reader.TokenType == JsonTokenType.String)
                    {
                        continuingPrefix = reader.GetString();
                    }
                    else
                    {
                        return null;
                    }
                    break;

                case "max_input_chars_per_word":
                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        maxInputCharsPerWord = 100;
                    }
                    else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int configured))
                    {
                        maxInputCharsPerWord = configured;
                    }
                    else
                    {
                        return null;
                    }
                    break;

                case "unk_id":
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int parsedUnknownId))
                        return null;

                    unknownId = parsedUnknownId;
                    break;

                case "byte_fallback":
                    if (!TryReadOptionalBoolToken(ref reader, ref byteFallback))
                        return null;
                    break;

                case "vocab":
                    if (modelType is "WordPiece" or "WordLevel")
                    {
                        if (reader.TokenType != JsonTokenType.StartObject)
                            return null;

                        var dict = new Dictionary<string, int>(StringComparer.Ordinal);
                        int maximumId = -1;

                        while (true)
                        {
                            if (!reader.Read())
                                return null;

                            if (reader.TokenType == JsonTokenType.EndObject)
                                break;

                            if (reader.TokenType != JsonTokenType.PropertyName)
                                return null;

                            string? token = reader.GetString();

                            if (token is null
                                || !reader.Read()
                                || reader.TokenType != JsonTokenType.Number
                                || !reader.TryGetInt32(out int id)
                                || id < 0)
                            {
                                return null;
                            }

                            dict[token] = id;
                            if (id > maximumId)
                                maximumId = id;
                        }

                        vocabulary = dict;
                        maxVocabularyId = maximumId;
                    }
                    else if (modelType == "Unigram")
                    {
                        if (reader.TokenType != JsonTokenType.StartArray)
                            return null;

                        var tokens = new List<string>();
                        var scores = new List<double>();

                        while (true)
                        {
                            if (!reader.Read())
                                return null;

                            if (reader.TokenType == JsonTokenType.EndArray)
                                break;

                            if (reader.TokenType != JsonTokenType.StartArray
                                || !reader.Read()
                                || reader.TokenType != JsonTokenType.String)
                            {
                                return null;
                            }

                            string? token = reader.GetString();

                            if (token is null
                                || !reader.Read()
                                || reader.TokenType != JsonTokenType.Number
                                || !reader.TryGetDouble(out double score)
                                || !reader.Read()
                                || reader.TokenType != JsonTokenType.EndArray)
                            {
                                return null;
                            }

                            tokens.Add(token);
                            scores.Add(score);
                        }

                        if (tokens.Count == 0)
                            return null;

                        unigramTokens = tokens;
                        unigramScores = scores;
                    }
                    else
                    {
                        return null;
                    }
                    break;

                default:
                    reader.Skip();
                    break;
            }
        }

        switch (modelType)
        {
            case "WordPiece":
            {
                if (unknownToken is null || vocabulary is null || vocabulary.Count == 0 || maxInputCharsPerWord <= 0)
                    return null;

                string prefix = continuingPrefix ?? "##";

                if (!vocabulary.TryGetValue(unknownToken, out int parsedUnknownId))
                    return null;

                return new WordPieceTokenizerModel(vocabulary, parsedUnknownId, prefix, maxInputCharsPerWord, maxVocabularyId);
            }

            case "WordLevel":
            {
                if (unknownToken is null || vocabulary is null || vocabulary.Count == 0)
                    return null;

                if (!vocabulary.TryGetValue(unknownToken, out int parsedUnknownId))
                    return null;

                return new WordLevelTokenizerModel(vocabulary, parsedUnknownId, maxVocabularyId);
            }

            case "Unigram":
            {
                if (unigramTokens is null
                    || unigramScores is null
                    || unknownId is null
                    || unknownId < 0
                    || unknownId >= unigramTokens.Count)
                {
                    return null;
                }

                return new UnigramTokenizerModel(
                    unigramTokens.ToArray(),
                    unigramScores.ToArray(),
                    unknownId.Value,
                    byteFallback);
            }

            default:
                return null;
        }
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
                addedTokens.Add(new AddedToken(special, specialId, singleWord: false, lstrip: false, rstrip: false, normalized: false, special: true));
        }

        var model = new WordPieceTokenizerModel(map, unknownId, "##", 100, maxId);
        var normalizer = new BertNormalizer(cleanText: true, handleChineseCharacters: true, lowercase: true, stripAccents: true);
        var preTokenizer = new BertPreTokenizer();
        string fingerprint = ComputeLegacyFingerprint(
            cleanText: true,
            handleChineseCharacters: true,
            lowercase: true,
            stripAccents: true,
            "##",
            100,
            unknownId,
            map,
            addedTokens);

        return new StaticEmbeddingTokenizer(
            normalizer,
            preTokenizer,
            model,
            addedTokens,
            new AddedTokenSet(addedTokens, static token => token.Content),
            new AddedTokenSet(new List<AddedToken>(), static token => token.Content),
            maxId + 1,
            fingerprint);
    }

    /// <summary>
    /// Tokenizes a text exactly as Model2Vec's tokenizer does: no special tokens, the checkpoint's
    /// normalization and pre-tokenization pipeline, its tokenization model, optional truncation,
    /// unknown tokens omitted.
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
        foreach (AddedSegment segment in _nonNormalizedAdded.Split(source))
        {
            if (segment.TokenIndex >= 0)
            {
                ids.Add(_nonNormalizedAdded.Tokens[segment.TokenIndex].Id);
                continue;
            }

            string normalized = _normalizer is null ? segment.Text : _normalizer.Normalize(segment.Text);

            if (normalized.Length == 0)
                continue;

            bool atStart = segment.StartsAtOriginalStart;
            bool consumed = false;

            foreach (AddedSegment inner in _normalizedAdded.Split(normalized))
            {
                if (inner.TokenIndex >= 0)
                {
                    ids.Add(_normalizedAdded.Tokens[inner.TokenIndex].Id);
                    consumed = true;
                    continue;
                }

                if (inner.Text.Length == 0)
                    continue;

                ProcessSegment(inner.Text, atStart && !consumed, ids);
                consumed = true;
            }
        }
    }

    private void ProcessSegment(string segment, bool atStart, List<int> ids)
    {
        if (_preTokenizer is null)
        {
            _model.Tokenize(segment, ids);
            return;
        }

        foreach (PrePiece piece in _preTokenizer.Split(segment, atStart))
        {
            if (piece.Text.Length > 0)
                _model.Tokenize(piece.Text, ids);
        }
    }

    private static StaticTokenizerNormalizer ParseNormalizer(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("'normalizer' must be an object or null.");

        string? type = ReadOptionalString(element, "type", "normalizer");

        switch (type)
        {
            case "BertNormalizer":
            {
                bool cleanText = ReadOptionalBool(element, "clean_text", false, "normalizer");
                bool handleChineseCharacters = ReadOptionalBool(element, "handle_chinese_chars", false, "normalizer");
                bool lowercase = ReadOptionalBool(element, "lowercase", false, "normalizer");
                bool? configuredStripAccents = ReadNullableBool(element, "strip_accents", "normalizer");
                bool stripAccents = configuredStripAccents ?? lowercase;
                return new BertNormalizer(cleanText, handleChineseCharacters, lowercase, stripAccents);
            }

            case "Sequence":
            {
                if (!element.TryGetProperty("normalizers", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("'normalizer.normalizers' is missing or not an array.");

                var normalizers = new List<StaticTokenizerNormalizer>();

                foreach (JsonElement item in list.EnumerateArray())
                    normalizers.Add(ParseNormalizer(item));

                return new SequenceNormalizer(normalizers.ToArray());
            }

            case "Precompiled":
            {
                string charsMap = ReadRequiredString(element, "precompiled_charsmap", "normalizer");
                return PrecompiledNormalizer.FromBase64(charsMap);
            }

            case "Replace":
            {
                if (!element.TryGetProperty("pattern", out JsonElement pattern) || pattern.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("'normalizer.pattern' is missing or not an object.");

                string content = ReadRequiredString(element, "content", "normalizer");

                if (pattern.TryGetProperty("String", out JsonElement literal))
                {
                    if (literal.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("'normalizer.pattern.String' must be a string.");

                    return ReplaceNormalizer.FromString(literal.GetString()!, content);
                }

                if (pattern.TryGetProperty("Regex", out JsonElement regex))
                {
                    if (regex.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("'normalizer.pattern.Regex' must be a string.");

                    return ReplaceNormalizer.FromRegex(regex.GetString()!, content);
                }

                throw new InvalidDataException("'normalizer.pattern' must contain 'String' or 'Regex'.");
            }

            case "Strip":
            {
                bool stripLeft = ReadOptionalBool(element, "strip_left", false, "normalizer");
                bool stripRight = ReadOptionalBool(element, "strip_right", false, "normalizer");
                return new StripNormalizer(stripLeft, stripRight);
            }

            case "Lowercase":
                return new LowercaseNormalizer();

            case "NFC":
                return new UnicodeNormalizer(NormalizationForm.FormC);

            case "NFD":
                return new UnicodeNormalizer(NormalizationForm.FormD);

            case "NFKC":
                return new UnicodeNormalizer(NormalizationForm.FormKC);

            case "NFKD":
                return new UnicodeNormalizer(NormalizationForm.FormKD);

            default:
                throw new NotSupportedException(
                    $"Unsupported tokenizer normalizer '{type ?? "(missing)"}'; supported normalizers are "
                    + "BertNormalizer, Sequence, Precompiled, Replace, Strip, Lowercase, NFC, NFD, NFKC and NFKD.");
        }
    }

    private static StaticTokenizerPreTokenizer ParsePreTokenizer(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("'pre_tokenizer' must be an object or null.");

        string? type = ReadOptionalString(element, "type", "pre_tokenizer");

        switch (type)
        {
            case "BertPreTokenizer":
                return new BertPreTokenizer();

            case "Whitespace":
                return new WhitespacePreTokenizer();

            case "WhitespaceSplit":
                return new WhitespaceSplitPreTokenizer();

            case "FixedLength":
            {
                int length = ReadOptionalInt(element, "length", 5, "pre_tokenizer");

                if (length <= 0)
                    throw new InvalidDataException("'pre_tokenizer.length' must be positive.");

                return new FixedLengthPreTokenizer(length);
            }

            case "Metaspace":
            {
                string replacement = ReadRequiredString(element, "replacement", "pre_tokenizer");
                int runeCount = TokenizerText.CountRunes(replacement);

                if (runeCount != 1)
                    throw new InvalidDataException("'pre_tokenizer.replacement' must be a single character.");

                string scheme = ReadOptionalString(element, "prepend_scheme", "pre_tokenizer") ?? "always";

                MetaspacePrependScheme prependScheme = scheme switch
                {
                    "always" => MetaspacePrependScheme.Always,
                    "first" => MetaspacePrependScheme.First,
                    "never" => MetaspacePrependScheme.Never,
                    _ => throw new InvalidDataException($"'pre_tokenizer.prepend_scheme' value '{scheme}' is invalid."),
                };

                bool? addPrefixSpace = ReadNullableBool(element, "add_prefix_space", "pre_tokenizer");

                if (addPrefixSpace is false)
                {
                    if (prependScheme != MetaspacePrependScheme.Never)
                    {
                        throw new InvalidDataException(
                            "Metaspace add_prefix_space=false does not match its declared prepend_scheme.");
                    }

                    prependScheme = MetaspacePrependScheme.Never;
                }

                bool split = ReadNullableBool(element, "split", "pre_tokenizer") ?? true;
                return new MetaspacePreTokenizer(replacement, prependScheme, split);
            }

            case "Sequence":
            {
                if (!element.TryGetProperty("pretokenizers", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("'pre_tokenizer.pretokenizers' is missing or not an array.");

                var pretokenizers = new List<StaticTokenizerPreTokenizer>();

                foreach (JsonElement item in list.EnumerateArray())
                    pretokenizers.Add(ParsePreTokenizer(item));

                return new SequencePreTokenizer(pretokenizers.ToArray());
            }

            default:
                throw new NotSupportedException(
                    $"Unsupported tokenizer pre_tokenizer '{type ?? "(missing)"}'; supported pre-tokenizers are "
                    + "BertPreTokenizer, Whitespace, WhitespaceSplit, Metaspace, FixedLength and Sequence.");
        }
    }

    private static StaticTokenizerModel ParseModel(JsonElement element)
    {
        string? modelType = ReadOptionalString(element, "type", "model");

        switch (modelType)
        {
            case "WordPiece":
            {
                string unknownToken = ReadRequiredString(element, "unk_token", "model");
                string continuingPrefix = ReadOptionalString(element, "continuing_subword_prefix", "model") ?? "##";
                int maxInputCharsPerWord = ReadOptionalInt(element, "max_input_chars_per_word", 100, "model");

                if (maxInputCharsPerWord <= 0)
                    throw new InvalidDataException("'model.max_input_chars_per_word' must be positive.");

                (Dictionary<string, int> vocabulary, int maxId) = ParseVocabularyObject(element);

                if (!vocabulary.TryGetValue(unknownToken, out int unknownId))
                    throw new InvalidDataException($"Unknown token '{unknownToken}' is missing from the vocabulary.");

                return new WordPieceTokenizerModel(vocabulary, unknownId, continuingPrefix, maxInputCharsPerWord, maxId);
            }

            case "WordLevel":
            {
                string unknownToken = ReadRequiredString(element, "unk_token", "model");
                (Dictionary<string, int> vocabulary, int maxId) = ParseVocabularyObject(element);

                if (!vocabulary.TryGetValue(unknownToken, out int unknownId))
                    throw new InvalidDataException($"Unknown token '{unknownToken}' is missing from the vocabulary.");

                return new WordLevelTokenizerModel(vocabulary, unknownId, maxId);
            }

            case "Unigram":
            {
                if (!element.TryGetProperty("vocab", out JsonElement vocab) || vocab.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("tokenizer.json is missing its 'model.vocab' array.");

                int count = vocab.GetArrayLength();

                if (count == 0)
                    throw new InvalidDataException("tokenizer.json has an empty vocabulary.");

                var scores = new double[count];
                var tokens = new string[count];
                int index = 0;

                foreach (JsonElement entry in vocab.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Array
                        || entry.GetArrayLength() != 2
                        || entry[0].ValueKind != JsonValueKind.String
                        || entry[1].ValueKind != JsonValueKind.Number
                        || !entry[1].TryGetDouble(out double score))
                    {
                        throw new InvalidDataException(
                            $"Unigram vocabulary entry {index} must be a [token, score] pair.");
                    }

                    scores[index] = score;
                    tokens[index] = entry[0].GetString()!;
                    index++;
                }

                if (!element.TryGetProperty("unk_id", out JsonElement unknownElement)
                    || unknownElement.ValueKind != JsonValueKind.Number
                    || !unknownElement.TryGetInt32(out int unknownId)
                    || unknownId < 0
                    || unknownId >= count)
                {
                    throw new InvalidDataException("'model.unk_id' is missing, not an integer, or outside the vocabulary.");
                }

                bool byteFallback = ReadOptionalBool(element, "byte_fallback", false, "model");
                return new UnigramTokenizerModel(tokens, scores, unknownId, byteFallback);
            }

            default:
                throw new NotSupportedException(
                    $"Unsupported tokenizer model '{modelType ?? "(missing)"}'; supported models are WordPiece, WordLevel and Unigram.");
        }
    }

    private static (Dictionary<string, int> Vocabulary, int MaxId) ParseVocabularyObject(JsonElement model)
    {
        if (!model.TryGetProperty("vocab", out JsonElement vocabElement) || vocabElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("tokenizer.json is missing its 'model.vocab' object.");

        var vocabulary = new Dictionary<string, int>(StringComparer.Ordinal);
        int maxId = -1;

        foreach (JsonProperty entry in vocabElement.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt32(out int id) || id < 0)
                throw new InvalidDataException($"Token '{entry.Name}' has an invalid id in tokenizer.json.");

            vocabulary[entry.Name] = id;
            maxId = Math.Max(maxId, id);
        }

        if (vocabulary.Count == 0)
            throw new InvalidDataException("tokenizer.json has an empty vocabulary.");

        return (vocabulary, maxId);
    }

    private static List<AddedToken> ParseAddedTokens(JsonElement root)
    {
        var addedTokens = new List<AddedToken>();

        if (!root.TryGetProperty("added_tokens", out JsonElement added) || added.ValueKind == JsonValueKind.Null)
            return addedTokens;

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
            bool special = ReadOptionalBool(item, "special", false, "added_tokens");

            if (id < 0 || content.Length == 0)
                throw new InvalidDataException("Added token has a negative id or empty content.");

            addedTokens.Add(new AddedToken(content, id, singleWord, lstrip, rstrip, normalized, special));
        }

        return addedTokens;
    }

    private static int ComputeMedianTokenLength(StaticTokenizerModel model, List<AddedToken> addedTokens)
    {
        int[] modelLengths = model.VocabularyTokenLengths();
        var lengths = new List<int>(modelLengths.Length + addedTokens.Count);
        lengths.AddRange(modelLengths);

        foreach (AddedToken token in addedTokens)
        {
            if (!model.ContainsToken(token.Content))
                lengths.Add(TokenizerText.CountRunes(token.Content));
        }

        if (lengths.Count == 0)
            return 1;

        lengths.Sort();
        int middle = lengths.Count / 2;
        int median = lengths.Count % 2 == 1
            ? lengths[middle]
            : (lengths[middle - 1] + lengths[middle]) / 2;

        return Math.Max(1, median);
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

    private static string ComputeLegacyFingerprint(
        bool cleanText,
        bool handleChineseCharacters,
        bool lowercase,
        bool stripAccents,
        string continuingPrefix,
        int maxInputCharsPerWord,
        int unknownId,
        Dictionary<string, int> vocabulary,
        List<AddedToken> addedTokens)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendField(hash, "lexisharp-static-tokenizer-v1");
        AppendField(hash, cleanText ? "1" : "0");
        AppendField(hash, handleChineseCharacters ? "1" : "0");
        AppendField(hash, lowercase ? "1" : "0");
        AppendField(hash, stripAccents ? "1" : "0");
        AppendField(hash, continuingPrefix);
        AppendField(hash, maxInputCharsPerWord.ToString(CultureInfo.InvariantCulture));
        AppendField(hash, unknownId.ToString(CultureInfo.InvariantCulture));

        foreach (var entry in vocabulary.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            AppendField(hash, $"{entry.Key}:{entry.Value.ToString(CultureInfo.InvariantCulture)}");

        foreach (AddedToken token in addedTokens.OrderBy(token => token.Content, StringComparer.Ordinal))
        {
            AppendField(hash, token.Content);
            AppendField(hash, token.Id.ToString(CultureInfo.InvariantCulture));
            AppendField(hash, token.SingleWord ? "1" : "0");
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string ComputeFingerprintV2(byte[] jsonBytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes("lexisharp-static-tokenizer-v2\n"));
        hash.AppendData(jsonBytes);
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

        if (value.ValueKind == JsonValueKind.Null)
            return fallback;

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result))
            throw new InvalidDataException($"'{context}.{property}' must be an integer.");

        return result;
    }

    private static bool ReadOptionalBool(JsonElement element, string property, bool fallback, string context)
    {
        if (!element.TryGetProperty(property, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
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
}
