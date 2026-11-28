using LexiSharp.Core;

namespace LexiSharp.Classification;

/// <summary>
/// A temporal prior built from past assignments: how often each category was accepted at a given
/// weekday and block of the day, with Dirichlet smoothing for rare buckets.
/// </summary>
public class TemporalPrior : ITemporalPriorSource, ITextPriorSource
{
    private readonly Dictionary<(DayOfWeek Weekday, int Block), Dictionary<string, int>> _counts;
    private readonly Dictionary<(DayOfWeek Weekday, int Block), int> _totals;
    private readonly Dictionary<(DayOfWeek Weekday, int Block), IReadOnlyList<TextEvidence>> _evidence;
    private readonly HashSet<string> _categories;
    private readonly int _blockHours;
    private readonly int _minSupport;
    private readonly double _alpha;
    private readonly Func<DateTimeOffset>? _now;

    /// <summary>A prior that never proposes anything.</summary>
    public static TemporalPrior Empty { get; } = new(Array.Empty<ObservedAssignment>());

    private TemporalPrior(
        (Dictionary<(DayOfWeek, int), Dictionary<string, int>> Counts,
         Dictionary<(DayOfWeek, int), int> Totals,
         HashSet<string> Categories) state,
        int blockHours,
        int minSupport,
        double alpha,
        Func<DateTimeOffset>? now)
    {
        if (!double.IsFinite(alpha))
        {
            throw new ArgumentOutOfRangeException(nameof(alpha), alpha, "alpha must be finite.");
        }

        _counts = state.Counts;
        _totals = state.Totals;
        _categories = state.Categories;
        _blockHours = blockHours <= 0 ? 3 : blockHours;
        _minSupport = minSupport < 0 ? 0 : minSupport;
        _alpha = alpha <= 0 ? 0.5 : alpha;
        _now = now;
        _evidence = BuildEvidence(_counts, _totals, _categories, _blockHours, _minSupport, _alpha);
    }

    /// <summary>Builds a prior from past assignments.</summary>
    public TemporalPrior(IEnumerable<ObservedAssignment> history)
        : this(BuildState(history, 3), 3, 3, 0.5, null)
    {
    }

    /// <summary>Builds a prior from past assignments.</summary>
    public TemporalPrior(IEnumerable<ObservedAssignment> history, int blockHours, int minSupport = 3, double alpha = 0.5)
        : this(BuildState(history, blockHours), blockHours, minSupport, alpha, null)
    {
    }

    /// <summary>Builds a prior from past assignments, using the supplied clock when asked for <see cref="ITextPriorSource"/>.</summary>
    public TemporalPrior(IEnumerable<ObservedAssignment> history, Func<DateTimeOffset> now, int blockHours = 3, int minSupport = 3, double alpha = 0.5)
        : this(BuildState(history, blockHours), blockHours, minSupport, alpha, now)
    {
    }

    /// <summary>Builds a prior anchored to a fixed instant when asked for <see cref="ITextPriorSource"/>.</summary>
    public TemporalPrior(IEnumerable<ObservedAssignment> history, DateTimeOffset now, int blockHours = 3, int minSupport = 3, double alpha = 0.5)
        : this(BuildState(history, blockHours), blockHours, minSupport, alpha, () => now)
    {
    }

    /// <summary>Counts the assignments per weekday and block.</summary>
    public static TemporalPrior Build(IEnumerable<ObservedAssignment> history) =>
        new(history);

    /// <summary>Counts the assignments per weekday and block.</summary>
    public static TemporalPrior Build(IEnumerable<ObservedAssignment> history, int blockHours, int minSupport = 3, double alpha = 0.5) =>
        new(history, blockHours, minSupport, alpha);

    /// <summary>Counts the assignments per weekday and block, anchored to a fixed instant.</summary>
    public static TemporalPrior Build(IEnumerable<ObservedAssignment> history, DateTimeOffset now, int blockHours = 3, int minSupport = 3, double alpha = 0.5) =>
        new(history, now, blockHours, minSupport, alpha);

    /// <summary>Counts the assignments per weekday and block, using the supplied clock.</summary>
    public static TemporalPrior Build(IEnumerable<ObservedAssignment> history, Func<DateTimeOffset> now, int blockHours = 3, int minSupport = 3, double alpha = 0.5) =>
        new(history, now, blockHours, minSupport, alpha);

    /// <summary>Hours per block.</summary>
    public int BlockHours => _blockHours;
    /// <summary>Minimum support.</summary>
    public int MinSupport => _minSupport;
    /// <summary>Dirichlet alpha.</summary>
    public double Alpha => _alpha;

    /// <summary>Share of each category in the block.</summary>
    public IReadOnlyDictionary<string, double> Probabilities(DayOfWeek weekday, int hour)
    {
        if (hour is < 0 or > 23)
        {
            throw new ArgumentOutOfRangeException(nameof(hour));
        }

        int block = hour / _blockHours;
        if (!_totals.TryGetValue((weekday, block), out int total) || total < _minSupport)
        {
            return new Dictionary<string, double>(StringComparer.Ordinal);
        }

        int k = _categories.Count == 0 ? 1 : _categories.Count;
        var probabilities = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (string category in _categories)
        {
            _counts.TryGetValue((weekday, block), out Dictionary<string, int>? bucket);
            int count = bucket is not null && bucket.TryGetValue(category, out int c) ? c : 0;
            probabilities[category] = (count + _alpha) / (total + k * _alpha);
        }

        return probabilities;
    }

    /// <summary>
    /// Returns the prior for the clock supplied at construction, or nothing when no clock was given.
    /// </summary>
    /// <remarks>
    /// A temporal prior must not silently apply the current time to a past session. Construct the
    /// prior with a clock to use this overload, or call <see cref="Prior(DateTimeOffset)"/> with the
    /// instant that belongs to the document. Returning an empty prior (rather than the current
    /// time) keeps a misconfigured blend neutral.
    /// </remarks>
    public IReadOnlyList<TextEvidence> Prior(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return _now is null ? Array.Empty<TextEvidence>() : Prior(_now());
    }

    /// <inheritdoc />
    public IReadOnlyList<TextEvidence> Prior(DateTimeOffset when)
    {
        if (_evidence.Count == 0)
        {
            return Array.Empty<TextEvidence>();
        }

        return _evidence.TryGetValue((when.DayOfWeek, when.Hour / _blockHours), out IReadOnlyList<TextEvidence>? evidence)
            ? evidence
            : Array.Empty<TextEvidence>();
    }

    /// <summary>
    /// Precomputes the log-probability evidence of every bucket that clears the support floor, so a
    /// prediction over a date pays no allocation and no LINQ pass.
    /// </summary>
    private static Dictionary<(DayOfWeek Weekday, int Block), IReadOnlyList<TextEvidence>> BuildEvidence(
        Dictionary<(DayOfWeek, int), Dictionary<string, int>> counts,
        Dictionary<(DayOfWeek, int), int> totals,
        HashSet<string> categories,
        int blockHours,
        int minSupport,
        double alpha)
    {
        var evidence = new Dictionary<(DayOfWeek, int), IReadOnlyList<TextEvidence>>();

        if (categories.Count == 0)
        {
            return evidence;
        }

        foreach (var (bucket, total) in totals)
        {
            if (total < minSupport)
            {
                continue;
            }

            counts.TryGetValue(bucket, out Dictionary<string, int>? categoryCounts);
            var values = new TextEvidence[categories.Count];
            int index = 0;

            foreach (string category in categories)
            {
                int count = categoryCounts is not null && categoryCounts.TryGetValue(category, out int c)
                    ? c
                    : 0;
                double probability = (count + alpha) / (total + (categories.Count * alpha));
                values[index++] = new TextEvidence(category, Math.Log(probability <= 0 ? 1e-12 : probability));
            }

            evidence[bucket] = Array.AsReadOnly(values);
        }

        return evidence;
    }

    /// <summary>
    /// Builds the per-bucket counts, totals and category set in one pass. The three builders this
    /// replaces each enumerated <paramref name="history"/>; a one-shot sequence therefore fed the
    /// counts and left the totals and categories empty.
    /// </summary>
    private static (
        Dictionary<(DayOfWeek, int), Dictionary<string, int>> Counts,
        Dictionary<(DayOfWeek, int), int> Totals,
        HashSet<string> Categories) BuildState(
        IEnumerable<ObservedAssignment> history,
        int blockHours)
    {
        int blockSize = blockHours <= 0 ? 3 : blockHours;
        var counts = new Dictionary<(DayOfWeek, int), Dictionary<string, int>>();
        var totals = new Dictionary<(DayOfWeek, int), int>();
        var categories = new HashSet<string>(StringComparer.Ordinal);

        foreach (ObservedAssignment assignment in history ?? [])
        {
            if (string.IsNullOrWhiteSpace(assignment.Category))
            {
                continue;
            }

            int block = assignment.Hour / blockSize;
            var key = (assignment.Weekday, block);

            if (!counts.TryGetValue(key, out Dictionary<string, int>? bucket))
            {
                bucket = new Dictionary<string, int>(StringComparer.Ordinal);
                counts.Add(key, bucket);
            }

            bucket[assignment.Category] = bucket.TryGetValue(assignment.Category, out int count)
                ? count + 1
                : 1;

            totals[key] = totals.TryGetValue(key, out int total) ? total + 1 : 1;
            categories.Add(assignment.Category);
        }

        return (counts, totals, categories);
    }
}

/// <summary>Alias for <see cref="TemporalPrior"/>.</summary>
public class TimeOfDayPrior : TemporalPrior
{
    /// <summary>Builds a prior from past assignments.</summary>
    public TimeOfDayPrior(IEnumerable<ObservedAssignment> history)
        : base(history)
    {
    }

    /// <summary>Builds a prior from past assignments.</summary>
    public TimeOfDayPrior(IEnumerable<ObservedAssignment> history, int blockHours, int minSupport = 3, double alpha = 0.5)
        : base(history, blockHours, minSupport, alpha)
    {
    }

    /// <summary>Builds a prior from past assignments, using the supplied clock.</summary>
    public TimeOfDayPrior(IEnumerable<ObservedAssignment> history, Func<DateTimeOffset> now, int blockHours = 3, int minSupport = 3, double alpha = 0.5)
        : base(history, now, blockHours, minSupport, alpha)
    {
    }

    /// <summary>Builds a prior anchored to a fixed instant.</summary>
    public TimeOfDayPrior(IEnumerable<ObservedAssignment> history, DateTimeOffset now, int blockHours = 3, int minSupport = 3, double alpha = 0.5)
        : base(history, now, blockHours, minSupport, alpha)
    {
    }

    /// <summary>A prior that never proposes anything.</summary>
    public new static TimeOfDayPrior Empty { get; } = new(Array.Empty<ObservedAssignment>());

    /// <summary>Counts the assignments per weekday and block.</summary>
    public new static TimeOfDayPrior Build(IEnumerable<ObservedAssignment> history) =>
        new(history);

    /// <summary>Counts the assignments per weekday and block.</summary>
    public new static TimeOfDayPrior Build(IEnumerable<ObservedAssignment> history, int blockHours, int minSupport = 3, double alpha = 0.5) =>
        new(history, blockHours, minSupport, alpha);

    /// <summary>Counts the assignments per weekday and block, anchored to a fixed instant.</summary>
    public new static TimeOfDayPrior Build(IEnumerable<ObservedAssignment> history, DateTimeOffset now, int blockHours = 3, int minSupport = 3, double alpha = 0.5) =>
        new(history, now, blockHours, minSupport, alpha);

    /// <summary>Counts the assignments per weekday and block, using the supplied clock.</summary>
    public new static TimeOfDayPrior Build(IEnumerable<ObservedAssignment> history, Func<DateTimeOffset> now, int blockHours = 3, int minSupport = 3, double alpha = 0.5) =>
        new(history, now, blockHours, minSupport, alpha);
}

/// <summary>
/// One past assignment, with the local time it happened at.
/// </summary>
public readonly record struct ObservedAssignment(DayOfWeek Weekday, int Hour, string Category)
{
    /// <summary>Alias for <see cref="Category"/>.</summary>
    public string SubjectKey => Category;
}
