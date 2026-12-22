namespace LexiSharp.StaticEmbeddings;

/// <summary>
/// Explicit overrides for the settings a Model2Vec checkpoint declares in its <c>config.json</c>.
/// </summary>
/// <remarks>
/// Both properties are optional: when left <see langword="null"/>, the value from the checkpoint's
/// configuration is used. They exist for the cases where a caller wants a different truncation
/// length (for example to bound memory on a small device) or wants to disable output normalization
/// to inspect raw pooled vectors.
/// </remarks>
public sealed class StaticEmbeddingModelOptions
{
    /// <summary>
    /// Whether to L2-normalize the pooled text embedding. <see langword="null"/> keeps the
    /// checkpoint's <c>normalize</c> setting (default: <see langword="false"/> when absent).
    /// </summary>
    public bool? Normalize { get; set; }

    /// <summary>
    /// Maximum number of tokens kept per input. <see langword="null"/> keeps the checkpoint's
    /// <c>max_length</c> setting (default: 512 when absent; a checkpoint that explicitly sets it
    /// to <see langword="null"/> disables truncation).
    /// </summary>
    public int? MaxLength { get; set; }
}
