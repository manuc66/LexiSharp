using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LexiSharp.Core;

namespace LexiSharp.StaticEmbeddings;

/// <summary>
/// A Model2Vec static embedding model loaded from a checkpoint directory and run in pure managed
/// code: the mean of its token vectors for the text's tokens, optionally weighted and
/// L2-normalized.
/// </summary>
/// <remarks>
/// <para>
/// The package ships <b>no model</b>. A Model2Vec checkpoint is a directory containing
/// <c>model.safetensors</c>, <c>config.json</c> and <c>tokenizer.json</c> (or <c>vocab.txt</c>).
/// The reader supports float32, float16 and int8 embedding matrices, plus the optional
/// <c>weights</c> (<c>F32</c>, <c>F16</c> or <c>F64</c>) and <c>mapping</c> (<c>I64</c> or
/// <c>I32</c>) tensors of vocabulary-quantized models. Float16 and int8 matrices stay in their
/// stored width in memory and are widened per token when pooled.
/// </para>
/// <para>
/// Embedding follows the reference Model2Vec algorithm: tokenize with the checkpoint's Hugging
/// Face <c>tokenizers</c> pipeline (WordPiece, WordLevel or Unigram), remap token ids through
/// <c>mapping</c> when present, multiply each token vector by its optional <c>weights</c> entry,
/// sum, divide by the number of tokens (even when weights are present), then L2-normalize when
/// configured. Unknown tokens are omitted by the tokenizer. The <see cref="EmbeddingUse"/> role is
/// ignored because static token embeddings are symmetric.
/// </para>
/// <para>
/// The model is immutable after construction and safe for concurrent use. It owns no native
/// handle, uses no reflection-based serialization and compiles for Native AOT and WebAssembly.
/// </para>
/// </remarks>
public sealed class StaticEmbeddingModel : IBatchEmbeddingProvider, ITokenEmbeddingProvider, IEmbeddingSignatureProvider
{
    private readonly EmbeddingTable _embeddings;
    private readonly float[]? _weights;
    private readonly int[]? _mapping;
    private readonly int _rows;

    /// <summary>Loads a Model2Vec checkpoint directory.</summary>
    /// <param name="modelDirectory">
    /// Directory containing <c>model.safetensors</c>, <c>config.json</c> and
    /// <c>tokenizer.json</c> (or <c>vocab.txt</c>).
    /// </param>
    /// <param name="options">Optional overrides for normalization or truncation.</param>
    /// <exception cref="ArgumentException"><paramref name="modelDirectory"/> is empty.</exception>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    /// <exception cref="FileNotFoundException">A required checkpoint file is missing.</exception>
    /// <exception cref="InvalidDataException">A checkpoint file is malformed or inconsistent.</exception>
    /// <exception cref="NotSupportedException">The checkpoint uses a dtype, tokenizer or tensor layout this package does not support.</exception>
    public StaticEmbeddingModel(string modelDirectory, StaticEmbeddingModelOptions? options = null)
        : this(ReadDirectory(modelDirectory), options)
    {
    }

    /// <summary>
    /// Loads a Model2Vec checkpoint already in memory: the same files as the directory
    /// constructor, for hosts without a file system such as a WebAssembly tab fetching the
    /// checkpoint over HTTP or reading files picked by the user.
    /// </summary>
    /// <param name="safetensors">
/// Contents of <c>model.safetensors</c>. The model reads the embedding matrix directly from this
/// memory without copying it, so the buffer must not be mutated while the model is alive.
/// </param>
    /// <param name="configJson">Contents of <c>config.json</c>.</param>
    /// <param name="tokenizer">Tokenizer built from <c>tokenizer.json</c> (<see cref="StaticEmbeddingTokenizer.FromJson"/>) or <c>vocab.txt</c> (<see cref="StaticEmbeddingTokenizer.FromVocabulary"/>).</param>
    /// <param name="options">Optional overrides for normalization or truncation.</param>
    /// <returns>A model with the same properties, embeddings and signature as a directory load of the same bytes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tokenizer"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">A checkpoint payload is malformed or inconsistent.</exception>
    /// <exception cref="NotSupportedException">The checkpoint uses a dtype, tokenizer or tensor layout this package does not support.</exception>
    public static StaticEmbeddingModel FromBytes(
        ReadOnlyMemory<byte> safetensors,
        ReadOnlyMemory<byte> configJson,
        StaticEmbeddingTokenizer tokenizer,
        StaticEmbeddingModelOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(tokenizer);

        return new StaticEmbeddingModel(
            new CheckpointSource(safetensors, "model.safetensors", configJson, "config.json", tokenizer),
            options);
    }

    private StaticEmbeddingModel(CheckpointSource source, StaticEmbeddingModelOptions? options, string? precomputedSignature = null)
    {
        SafeTensorsFile tensors = SafeTensorsFile.Parse(source.Safetensors, source.SafetensorsPath);

        (bool configNormalize, int? configMaxLength) = ReadConfig(source.ConfigJson, source.ConfigPath);

        Normalize = options?.Normalize ?? configNormalize;
        MaxLength = options?.MaxLength ?? configMaxLength;

        if (MaxLength is <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), MaxLength, "MaxLength must be positive or null.");

        Tokenizer = source.Tokenizer;

        if (!tensors.TryGetTensor("embeddings", out SafeTensorsFile.TensorView embeddingTensor))
            throw new InvalidDataException($"'{source.SafetensorsPath}' has no 'embeddings' tensor.");

        _embeddings = tensors.ReadEmbeddingTable(embeddingTensor);
        _rows = _embeddings.Rows;
        Dimension = _embeddings.Columns;

        _weights = tensors.ReadOptionalVectorFloats("weights");
        _mapping = tensors.ReadOptionalMapping("mapping", _rows);

        if (_weights is not null && _weights.Length < Tokenizer.VocabularySize)
        {
            throw new InvalidDataException(
                $"The 'weights' tensor has {_weights.Length} entries but the tokenizer vocabulary needs {Tokenizer.VocabularySize}.");
        }

        if (_mapping is not null && _mapping.Length < Tokenizer.VocabularySize)
        {
            throw new InvalidDataException(
                $"The 'mapping' tensor has {_mapping.Length} entries but the tokenizer vocabulary needs {Tokenizer.VocabularySize}.");
        }

        if (_mapping is null && _rows != Tokenizer.VocabularySize)
        {
            throw new InvalidDataException(
                $"The embedding matrix has {_rows} rows but the tokenizer vocabulary has {Tokenizer.VocabularySize} tokens; "
                + "a vocabulary-quantized model needs a 'mapping' tensor.");
        }

        EmbeddingSignature = precomputedSignature
            ?? ComputeSignature(source.Safetensors, Tokenizer.Fingerprint, Normalize, MaxLength);
    }

    /// <summary>Loads a checkpoint when the browser computed the embedding signature in WebCrypto.</summary>
    internal static StaticEmbeddingModel FromBytes(
        ReadOnlyMemory<byte> safetensors,
        ReadOnlyMemory<byte> configJson,
        StaticEmbeddingTokenizer tokenizer,
        StaticEmbeddingModelOptions? options,
        string embeddingSignature)
    {
        ArgumentNullException.ThrowIfNull(tokenizer);
        ArgumentNullException.ThrowIfNull(embeddingSignature);

        if (embeddingSignature.Length != 64)
            throw new ArgumentException("The embedding signature must be 64 hexadecimal characters.", nameof(embeddingSignature));

        return new StaticEmbeddingModel(
            new CheckpointSource(safetensors, "model.safetensors", configJson, "config.json", tokenizer),
            options,
            embeddingSignature);
    }

    /// <summary>
    /// Builds the exact byte chunks the signature hashes around the safetensors payload, so a host
    /// with a native SHA-256 (the browser's WebCrypto) can compute the same signature without the
    /// managed hash over the whole weight buffer.
    /// </summary>
    internal static (byte[] Prefix, byte[] Suffix) BuildSignatureInputs(
        ReadOnlyMemory<byte> configJson,
        StaticEmbeddingTokenizer tokenizer,
        StaticEmbeddingModelOptions? options,
        int safetensorsByteLength)
    {
        ArgumentNullException.ThrowIfNull(tokenizer);

        (bool configNormalize, int? configMaxLength) = ReadConfig(configJson, "config.json");
        bool normalize = options?.Normalize ?? configNormalize;
        int? maxLength = options?.MaxLength ?? configMaxLength;

        if (maxLength is <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), maxLength, "MaxLength must be positive or null.");

        return (
            BuildSignaturePrefix(safetensorsByteLength),
            BuildSignatureSuffix(tokenizer.Fingerprint, normalize, maxLength));
    }

    private static CheckpointSource ReadDirectory(string modelDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);

        if (!Directory.Exists(modelDirectory))
            throw new DirectoryNotFoundException($"Model directory not found: {Path.GetFullPath(modelDirectory)}");

        string safetensorsPath = Path.Combine(modelDirectory, "model.safetensors");
        string configPath = Path.Combine(modelDirectory, "config.json");

        if (!File.Exists(safetensorsPath))
            throw new FileNotFoundException($"Model weights not found: {safetensorsPath}", safetensorsPath);

        if (!File.Exists(configPath))
            throw new FileNotFoundException($"Model configuration not found: {configPath}", configPath);

        return new CheckpointSource(
            File.ReadAllBytes(safetensorsPath),
            safetensorsPath,
            File.ReadAllBytes(configPath),
            configPath,
            StaticEmbeddingTokenizer.FromDirectory(modelDirectory));
    }

    /// <inheritdoc />
    public int Dimension { get; }

    /// <summary>Number of token ids the model's tokenizer can emit.</summary>
    public int VocabularySize => Tokenizer.VocabularySize;

    /// <summary>Number of vectors stored in the embedding matrix (fewer than the vocabulary after vocabulary quantization).</summary>
    public int EmbeddedTokenCount => _rows;

    /// <summary>Whether pooled embeddings are L2-normalized.</summary>
    public bool Normalize { get; }

    /// <summary>Maximum number of tokens kept per text, or <see langword="null"/> when truncation is disabled.</summary>
    public int? MaxLength { get; }

    /// <summary>Tokenizer loaded alongside the model.</summary>
    public StaticEmbeddingTokenizer Tokenizer { get; }

    /// <summary>Human-readable model name, e.g. <c>Model2Vec(256)</c>.</summary>
    public string Name => $"Model2Vec({Dimension})";

    /// <inheritdoc />
    public string EmbeddingSignature { get; }

    /// <summary>
    /// Embeds one text synchronously. The role is ignored because static token embeddings are
    /// symmetric; the result is a zero vector when tokenization yields no known token.
    /// </summary>
    /// <param name="text">Text to embed.</param>
    /// <param name="use">Ignored; present for interface symmetry.</param>
    /// <returns>One vector of length <see cref="Dimension"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is <see langword="null"/>.</exception>
    public ReadOnlyMemory<float> GetEmbedding(string text, EmbeddingUse use = EmbeddingUse.Passage)
    {
        ArgumentNullException.ThrowIfNull(text);
        _ = use;

        IReadOnlyList<int> ids = Tokenizer.Tokenize(text, MaxLength);
        var vector = new float[Dimension];

        if (ids.Count == 0)
            return vector;

        for (int i = 0; i < ids.Count; i++)
        {
            int tokenId = ids[i];
            int row = ResolveRow(tokenId);
            float weight = _weights is null ? 1f : GetWeight(tokenId);
            _embeddings.Accumulate(row, weight, vector);
        }

        float inverseCount = 1f / ids.Count;

        for (int j = 0; j < vector.Length; j++)
            vector[j] *= inverseCount;

        if (Normalize)
            NormalizeInPlace(vector);

        return vector;
    }

    /// <summary>Embeds several texts synchronously, in input order.</summary>
    /// <param name="texts">Texts to embed; the list is not mutated.</param>
    /// <param name="use">Ignored; present for interface symmetry.</param>
    /// <param name="cancellationToken">Checked between texts.</param>
    /// <returns>One vector per input, in the same order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="texts"/> is <see langword="null"/> or contains <see langword="null"/>.</exception>
    public IReadOnlyList<ReadOnlyMemory<float>> GetEmbeddings(
        IReadOnlyList<string> texts,
        EmbeddingUse use = EmbeddingUse.Passage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);

        var results = new ReadOnlyMemory<float>[texts.Count];

        for (int i = 0; i < texts.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results[i] = GetEmbedding(texts[i], use);
        }

        return results;
    }

    /// <inheritdoc />
    public Task<ReadOnlyMemory<float>> GetTextEmbeddingAsync(
        string text,
        EmbeddingUse use,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(GetEmbedding(text, use));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ReadOnlyMemory<float>>> GetTextEmbeddingsAsync(
        IReadOnlyList<string> texts,
        EmbeddingUse use,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(GetEmbeddings(texts, use, cancellationToken));

    /// <summary>
    /// Returns the raw transformed vector of each token in the text — remapped through
    /// <c>mapping</c> and multiplied by <c>weights</c> when present, without pooling or
    /// normalization. This is the shape <c>MaxSimReranker</c> consumes.
    /// </summary>
    /// <param name="text">Text to tokenize.</param>
    /// <param name="use">Ignored; present for interface symmetry.</param>
    /// <returns>One vector per known token, in token order; empty when no token is known.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is <see langword="null"/>.</exception>
    public IReadOnlyList<ReadOnlyMemory<float>> GetTokenEmbeddings(string text, EmbeddingUse use)
    {
        ArgumentNullException.ThrowIfNull(text);
        _ = use;

        IReadOnlyList<int> ids = Tokenizer.Tokenize(text, MaxLength);

        if (ids.Count == 0)
            return Array.Empty<ReadOnlyMemory<float>>();

        var vectors = new ReadOnlyMemory<float>[ids.Count];

        for (int i = 0; i < ids.Count; i++)
        {
            int tokenId = ids[i];
            int row = ResolveRow(tokenId);

            float weight = _weights is null ? 1f : GetWeight(tokenId);
            var scaled = new float[Dimension];
            _embeddings.Accumulate(row, weight, scaled);
            vectors[i] = scaled;
        }

        return vectors;
    }

    private int ResolveRow(int tokenId)
    {
        if (tokenId < 0 || tokenId >= Tokenizer.VocabularySize)
        {
            throw new InvalidOperationException(
                $"Tokenizer emitted token id {tokenId}, outside the vocabulary of {Tokenizer.VocabularySize}.");
        }

        return _mapping is null ? tokenId : _mapping[tokenId];
    }

    private float GetWeight(int tokenId)
    {
        if (tokenId < 0 || tokenId >= _weights!.Length)
            throw new InvalidOperationException($"Tokenizer emitted token id {tokenId}, outside the weights tensor.");

        return _weights[tokenId];
    }

    private static void NormalizeInPlace(float[] vector)
    {
        float sum = 0;

        for (int i = 0; i < vector.Length; i++)
            sum += vector[i] * vector[i];

        float norm = MathF.Sqrt(sum);

        if (norm == 0 || !float.IsFinite(norm))
            return;

        float scale = 1f / norm;

        for (int i = 0; i < vector.Length; i++)
            vector[i] *= scale;
    }

    private static (bool Normalize, int? MaxLength) ReadConfig(ReadOnlyMemory<byte> bytes, string path)
    {
        using JsonDocument document = JsonFile.Parse(bytes, path);
        JsonElement root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"'{path}' must be a JSON object.");

        bool normalize = false;

        if (root.TryGetProperty("normalize", out JsonElement normalizeElement))
        {
            normalize = normalizeElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new InvalidDataException($"'{path}' has a non-boolean 'normalize' setting."),
            };
        }

        int? maxLength = 512;

        if (root.TryGetProperty("max_length", out JsonElement maxLengthElement))
        {
            if (maxLengthElement.ValueKind == JsonValueKind.Null)
            {
                maxLength = null;
            }
            else if (maxLengthElement.ValueKind == JsonValueKind.Number
                     && maxLengthElement.TryGetInt32(out int configured))
            {
                if (configured <= 0)
                    throw new InvalidDataException($"'{path}' has a non-positive 'max_length' setting.");

                maxLength = configured;
            }
            else
            {
                throw new InvalidDataException($"'{path}' has an invalid 'max_length' setting.");
            }
        }

        return (normalize, maxLength);
    }

    private static string ComputeSignature(ReadOnlyMemory<byte> safetensorsBytes, string tokenizerFingerprint, bool normalize, int? maxLength)
    {
        byte[] prefix = BuildSignaturePrefix(safetensorsBytes.Length);
        byte[] suffix = BuildSignatureSuffix(tokenizerFingerprint, normalize, maxLength);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(prefix);
        hash.AppendData(safetensorsBytes.Span);
        hash.AppendData(suffix);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static byte[] BuildSignaturePrefix(int safetensorsByteLength)
    {
        byte[] marker = Encoding.UTF8.GetBytes("lexisharp-static-embeddings-v1\n");
        byte[] length = Encoding.ASCII.GetBytes(safetensorsByteLength.ToString("x8", CultureInfo.InvariantCulture));
        var prefix = new byte[marker.Length + length.Length];
        Buffer.BlockCopy(marker, 0, prefix, 0, marker.Length);
        Buffer.BlockCopy(length, 0, prefix, marker.Length, length.Length);
        return prefix;
    }

    private static byte[] BuildSignatureSuffix(string tokenizerFingerprint, bool normalize, int? maxLength)
    {
        using var stream = new MemoryStream(128);
        AppendField(stream, tokenizerFingerprint);
        AppendField(stream, normalize ? "1" : "0");
        AppendField(stream, maxLength?.ToString(CultureInfo.InvariantCulture) ?? "null");
        return stream.ToArray();
    }

    private static void AppendField(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        byte[] length = Encoding.ASCII.GetBytes(bytes.Length.ToString("x8", CultureInfo.InvariantCulture));
        stream.Write(length);
        stream.Write(bytes);
    }

    private readonly record struct CheckpointSource(
        ReadOnlyMemory<byte> Safetensors,
        string SafetensorsPath,
        ReadOnlyMemory<byte> ConfigJson,
        string ConfigPath,
        StaticEmbeddingTokenizer Tokenizer);
}
