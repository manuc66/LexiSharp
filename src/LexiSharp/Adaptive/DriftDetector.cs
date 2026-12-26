namespace LexiSharp.Adaptive;

/// <summary>Which accuracy-change detector an adaptive ranker uses when half-life tuning is on.</summary>
public enum DriftDetectorKind
{
    /// <summary>The default Page–Hinkley detector with an expected accuracy.</summary>
    PageHinkley,

    /// <summary>An adaptive-window ADWIN detector that needs no expected accuracy.</summary>
    Adwin,
}

/// <summary>Common contract of the accuracy-change detectors used by the adaptive layer.</summary>
public interface IDriftDetector
{
    /// <summary>Whether a drift has been detected since the last <see cref="Reset"/>.</summary>
    bool Drifted { get; }

    /// <summary>How many observations have been consumed since the last <see cref="Reset"/>.</summary>
    int Observations { get; }

    /// <summary>Records one correctness outcome.</summary>
    /// <param name="correct">Whether the last prediction was right.</param>
    /// <param name="at">The instant of the outcome; it must not run backwards.</param>
    void Observe(bool correct, DateTimeOffset at);

    /// <summary>Suggests the next half-life from the detected drift or stability.</summary>
    /// <param name="current">The current half-life. Must be positive.</param>
    /// <returns>The suggestion; idempotent until <see cref="Reset"/>.</returns>
    TimeSpan SuggestedHalfLife(TimeSpan current);

    /// <summary>Clears the detector and any pending suggestion.</summary>
    void Reset();
}
