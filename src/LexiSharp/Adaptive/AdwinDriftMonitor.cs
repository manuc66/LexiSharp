namespace LexiSharp.Adaptive;

/// <summary>Parameters of the ADWIN accuracy-change detector.</summary>
public sealed record AdwinOptions
{
    /// <summary>The default options: delta 0.002, five buckets per level, minimum subwindow 5, 50 observations, 3–365 day half-life.</summary>
    public static readonly AdwinOptions Default = new();

    /// <summary>Significance parameter for the cut test, in <c>(0, 1)</c>. Smaller values reduce false alarms. Default: <c>0.002</c>.</summary>
    public double Delta { get; init; } = 0.002;

    /// <summary>Maximum compressed buckets retained per size before the oldest pair is merged. Default: <c>5</c>.</summary>
    public int MaxBucketsPerLevel { get; init; } = 5;

    /// <summary>Minimum number of observations on either side of a candidate cut. Default: <c>5</c>.</summary>
    public int MinWindowLength { get; init; } = 5;

    /// <summary>Observations ignored before a drift signal can fire. Default: <c>50</c>.</summary>
    public int MinObservations { get; init; } = 50;

    /// <summary>Lower bound of the suggested half-life. Default: 3 days.</summary>
    public TimeSpan MinHalfLife { get; init; } = TimeSpan.FromDays(3);

    /// <summary>Upper bound of the suggested half-life. Default: 365 days.</summary>
    public TimeSpan MaxHalfLife { get; init; } = TimeSpan.FromDays(365);

    /// <summary>Observations without a drift before the half-life may grow. Default: <c>200</c>.</summary>
    public int StableObservations { get; init; } = 200;

    internal bool IsValid =>
        double.IsFinite(Delta)
        && Delta > 0
        && Delta < 1
        && MaxBucketsPerLevel >= 1
        && MinWindowLength >= 1
        && MinObservations >= 1
        && StableObservations >= 1
        && MinHalfLife > TimeSpan.Zero
        && MaxHalfLife >= MinHalfLife;
}

/// <summary>
/// ADWIN2 change detector over a stream of correctness outcomes: it keeps a variable-length
/// window of recent bits compressed into exponential buckets and raises an alarm when a cut into
/// two subwindows shows a statistically significant mean difference.
/// </summary>
/// <remarks>
/// <para>
/// Unlike <see cref="DriftMonitor"/>, this detector does not need an expected accuracy: the null
/// hypothesis is that the mean correctness is the same on both sides of the cut. Each observation
/// is appended as a one-bit bucket; when a level holds more than
/// <see cref="AdwinOptions.MaxBucketsPerLevel"/> buckets, its two oldest buckets are merged into
/// one bucket of twice the size. Bucket storage is therefore logarithmic in the observation count.
/// </para>
/// <para>
/// A cut after a bucket boundary is tested when both sides hold at least
/// <see cref="AdwinOptions.MinWindowLength"/> observations, using the ADWIN cut bound
/// <c>sqrt((1 / (2m)) * ln(4 / (delta / ln n)))</c> with <c>1/m = 1/n0 + 1/n1</c>. The first
/// significant cut raises <see cref="Drifted"/>. <see cref="SuggestedHalfLife"/> has the same
/// idempotent contract as the Page–Hinkley monitor: halve after a drift, grow by 5 % after
/// <see cref="AdwinOptions.StableObservations"/> stable observations, and clamp to the configured
/// bounds.
/// </para>
/// </remarks>
public sealed class AdwinDriftMonitor : IDriftDetector
{
    private readonly AdwinOptions _options;
    private readonly List<Bucket> _buckets = [];
    private DateTimeOffset? _lastAt;
    private long _windowLength;
    private long _windowSum;
    private int _observations;
    private bool _drifted;
    private TimeSpan? _suggested;

    /// <summary>Creates an ADWIN monitor.</summary>
    /// <param name="options">The detector parameters; null uses <see cref="AdwinOptions.Default"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">A parameter is outside its contract.</exception>
    public AdwinDriftMonitor(AdwinOptions? options = null)
    {
        options ??= AdwinOptions.Default;
        ValidateOptions(options);
        _options = options;
    }

    /// <inheritdoc />
    public bool Drifted => _drifted;

    /// <inheritdoc />
    public int Observations => _observations;

    /// <summary>The number of observations currently represented by the compressed window.</summary>
    public long WindowLength => _windowLength;

    /// <summary>The mean correctness in the compressed window, or 0 when it is empty.</summary>
    public double Estimate => _windowLength == 0 ? 0 : (double)_windowSum / _windowLength;

    internal int BucketCount => _buckets.Count;

    /// <inheritdoc />
    public void Observe(bool correct, DateTimeOffset at)
    {
        if (_lastAt is { } last && at < last)
        {
            throw new ArgumentOutOfRangeException(
                nameof(at),
                at,
                "Drift observations must be non-decreasing.");
        }

        _lastAt = at;

        if (_drifted)
        {
            return;
        }

        _observations++;
        int value = correct ? 1 : 0;
        _buckets.Add(new Bucket(1, value));
        _windowLength++;
        _windowSum += value;
        Compress();

        if (_observations < _options.MinObservations
            || _windowLength < 2L * _options.MinWindowLength)
        {
            return;
        }

        if (Detect())
        {
            _drifted = true;
            _suggested = null;
        }
    }

    /// <inheritdoc />
    public TimeSpan SuggestedHalfLife(TimeSpan current)
    {
        if (current <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(current), current, "Must be positive.");
        }

        if (_suggested is { } suggestion)
        {
            return suggestion;
        }

        if (_drifted)
        {
            long ticks = Math.Max(_options.MinHalfLife.Ticks, current.Ticks / 2);
            var halved = TimeSpan.FromTicks(ticks);
            _suggested = halved;
            return halved;
        }

        if (_observations >= _options.StableObservations)
        {
            long ticks = Math.Min(
                _options.MaxHalfLife.Ticks,
                (long)Math.Round(current.Ticks * 1.05));
            var grown = TimeSpan.FromTicks(ticks);
            _suggested = grown;
            return grown;
        }

        return current;
    }

    /// <inheritdoc />
    public void Reset()
    {
        _buckets.Clear();
        _lastAt = null;
        _windowLength = 0;
        _windowSum = 0;
        _observations = 0;
        _drifted = false;
        _suggested = null;
    }

    private void Compress()
    {
        while (true)
        {
            bool merged = false;

            for (int i = 0; i < _buckets.Count;)
            {
                long size = _buckets[i].Size;
                int end = i + 1;

                while (end < _buckets.Count && _buckets[end].Size == size)
                {
                    end++;
                }

                if (end - i > _options.MaxBucketsPerLevel)
                {
                    long sum = _buckets[i].Sum + _buckets[i + 1].Sum;
                    _buckets[i] = new Bucket(size * 2, sum);
                    _buckets.RemoveAt(i + 1);
                    merged = true;
                    break;
                }

                i = end;
            }

            if (!merged)
            {
                return;
            }
        }
    }

    private bool Detect()
    {
        long leftCount = 0;
        long leftSum = 0;
        double deltaPrime = _options.Delta / Math.Log(Math.Max(Math.E, _windowLength));

        for (int i = 0; i < _buckets.Count - 1; i++)
        {
            leftCount += _buckets[i].Size;
            leftSum += _buckets[i].Sum;
            long rightCount = _windowLength - leftCount;

            if (leftCount < _options.MinWindowLength || rightCount < _options.MinWindowLength)
            {
                continue;
            }

            double meanLeft = (double)leftSum / leftCount;
            double meanRight = (double)(_windowSum - leftSum) / rightCount;
            double m = 1.0 / ((1.0 / leftCount) + (1.0 / rightCount));
            double epsilon = Math.Sqrt((1.0 / (2.0 * m)) * Math.Log(4.0 / deltaPrime));

            if (Math.Abs(meanLeft - meanRight) >= epsilon)
            {
                return true;
            }
        }

        return false;
    }

    private static void ValidateOptions(AdwinOptions options)
    {
        if (!double.IsFinite(options.Delta) || options.Delta <= 0 || options.Delta >= 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.Delta,
                "AdwinOptions.Delta must be finite and in (0, 1).");
        }

        if (options.MaxBucketsPerLevel < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxBucketsPerLevel,
                "AdwinOptions.MaxBucketsPerLevel must be at least 1.");
        }

        if (options.MinWindowLength < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MinWindowLength,
                "AdwinOptions.MinWindowLength must be at least 1.");
        }

        if (options.MinObservations < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MinObservations,
                "AdwinOptions.MinObservations must be at least 1.");
        }

        if (options.StableObservations < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.StableObservations,
                "AdwinOptions.StableObservations must be at least 1.");
        }

        if (options.MinHalfLife <= TimeSpan.Zero
            || options.MaxHalfLife < options.MinHalfLife)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MinHalfLife,
                "The half-life bounds must be positive and ordered.");
        }
    }

    private readonly record struct Bucket(long Size, long Sum);
}
