namespace LexiSharp.Adaptive;

/// <summary>The complete persisted state of an adaptive ranker: options, memory and calibration.</summary>
/// <param name="SchemaVersion">The format version; <see cref="MinimumReadVersion"/> through <see cref="CurrentVersion"/> are read.</param>
/// <param name="ModelSignature">The caller's signature of the wrapped text model.</param>
/// <param name="Options">The adaptive ranker options.</param>
/// <param name="Memory">The feedback memory snapshot.</param>
/// <param name="Calibration">The conformal calibrator snapshot, or null.</param>
/// <param name="Signature">SHA-256 of the serialized body, lowercase hexadecimal.</param>
public sealed record AdaptiveSnapshot(
    int SchemaVersion,
    string ModelSignature,
    AdaptiveOptions Options,
    FeedbackSnapshot Memory,
    WeightedConformalSnapshot? Calibration,
    string Signature)
{
    /// <summary>The adaptive-snapshot version this build writes.</summary>
    public const int CurrentVersion = 2;

    /// <summary>The oldest adaptive-snapshot version this build still reads.</summary>
    public const int MinimumReadVersion = 1;
}
