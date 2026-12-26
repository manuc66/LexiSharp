namespace LexiSharp.Ranking;

/// <summary>
/// A thread-safe sliding window of already-computed per-query scores, with an exact running sum so
/// an observation and an eviction are both O(1).
/// </summary>
internal sealed class RollingScoreWindow
{
    private readonly object _gate = new();
    private readonly Queue<Observation> _observations = new();
    private readonly int _capacity;
    private readonly TimeSpan _duration;
    private readonly bool _timeBased;

    private double _sum;
    private DateTimeOffset? _lastAt;

    /// <summary>Creates a window bounded by the number of retained observations.</summary>
    public RollingScoreWindow(int capacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(capacity), capacity, "The window size must be positive.");
        }

        _capacity = capacity;
    }

    /// <summary>Creates a window bounded by the age of retained observations.</summary>
    public RollingScoreWindow(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(duration), duration, "The window duration must be positive.");
        }

        _duration = duration;
        _timeBased = true;
    }

    /// <summary>Number of observations currently retained.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _observations.Count;
            }
        }
    }

    /// <summary>Mean of the retained scores; zero when the window is empty.</summary>
    public double Value
    {
        get
        {
            lock (_gate)
            {
                return Mean();
            }
        }
    }

    /// <summary>Adds one score and evicts expired observations.</summary>
    public void Add(double score, DateTimeOffset at)
    {
        lock (_gate)
        {
            EnsureNonDecreasing(at, nameof(at));

            _lastAt = at;
            _observations.Enqueue(new Observation(score, at));
            _sum += score;
            Evict(at);
        }
    }

    /// <summary>
    /// Returns the mean at <paramref name="now"/>, evicting observations older than a time window.
    /// A count-bounded window ignores the instant.
    /// </summary>
    public double ValueAt(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_timeBased)
                return Mean();

            EnsureNonDecreasing(now, nameof(now));

            _lastAt = now;
            Evict(now);
            return Mean();
        }
    }

    /// <summary>Drops every retained observation and forgets the last instant.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _observations.Clear();
            _sum = 0;
            _lastAt = null;
        }
    }

    private void EnsureNonDecreasing(DateTimeOffset at, string parameterName)
    {
        if (_lastAt is { } last && at < last)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                at,
                "Observation instants must be non-decreasing.");
        }
    }

    private void Evict(DateTimeOffset now)
    {
        if (_timeBased)
        {
            // The boundary is inclusive: an observation exactly one duration old is still in.
            while (_observations.Count > 0 && now - _observations.Peek().At > _duration)
                _sum -= _observations.Dequeue().Score;
        }
        else
        {
            while (_observations.Count > _capacity)
                _sum -= _observations.Dequeue().Score;
        }

        if (_observations.Count == 0)
            _sum = 0;
    }

    private double Mean() => _observations.Count == 0 ? 0 : _sum / _observations.Count;

    private readonly record struct Observation(double Score, DateTimeOffset At);
}

/// <summary>
/// An incremental nDCG@k over a sliding window of queries, bounded either by observation count or
/// by elapsed time.
/// </summary>
/// <remarks>
/// <para>
/// Each <see cref="Observe(IReadOnlyCollection{string}, IReadOnlyCollection{string}, DateTimeOffset)"/>
/// computes one query's score with <see cref="RetrievalMetrics.NdcgAtK(IReadOnlyCollection{string}, IReadOnlyCollection{string}, int)"/>
/// and keeps it in the window; <see cref="Value"/> is the mean of the retained scores. Update,
/// eviction and value are O(1); the window itself stores only the retained scores and their
/// instants, never the ranked lists or relevance maps.
/// </para>
/// <para>
/// A query with an empty relevant set (or a graded map with no positive relevance) carries no
/// signal and is ignored: <c>Observe</c> returns <c>false</c> and the window is unchanged. A query
/// with relevant documents but a bad ranking is recorded with score 0 and returns <c>true</c>.
/// </para>
/// <para>
/// <b>Time is supplied by the caller.</b> Observation instants must be non-decreasing; a backwards
/// instant throws <see cref="ArgumentOutOfRangeException"/>. For a time window the boundary is
/// inclusive — an observation exactly one duration old is still counted. <see cref="Value"/> is
/// evaluated at the last observation instant; <see cref="ValueAt"/> advances the instant and
/// evicts observations that have aged out without adding one. For a count window,
/// <see cref="ValueAt"/> ignores the instant.
/// </para>
/// <para>
/// The window is thread-safe: observations, evictions and reads take one private lock. Use one
/// instance per independent stream.
/// </para>
/// </remarks>
public sealed class RollingNdcgAtK
{
    private readonly RollingScoreWindow _window;

    /// <summary>Creates an nDCG@k metric over the last <paramref name="windowSize"/> observations.</summary>
    /// <param name="k">Cutoff of nDCG; must be positive.</param>
    /// <param name="windowSize">Maximum number of observations retained; must be positive.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="k"/> or <paramref name="windowSize"/> is not positive.</exception>
    public RollingNdcgAtK(int k, int windowSize)
    {
        if (k <= 0)
            throw new ArgumentOutOfRangeException(nameof(k), k, "k must be positive.");

        if (windowSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(windowSize), windowSize, "The window size must be positive.");

        K = k;
        WindowSize = windowSize;
        _window = new RollingScoreWindow(windowSize);
    }

    /// <summary>Creates an nDCG@k metric over observations no older than <paramref name="window"/>.</summary>
    /// <param name="k">Cutoff of nDCG; must be positive.</param>
    /// <param name="window">Maximum age of a retained observation; must be positive.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="k"/> is not positive or <paramref name="window"/> is not positive.</exception>
    public RollingNdcgAtK(int k, TimeSpan window)
    {
        if (k <= 0)
            throw new ArgumentOutOfRangeException(nameof(k), k, "k must be positive.");

        if (window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(window), window, "The window duration must be positive.");

        K = k;
        WindowDuration = window;
        _window = new RollingScoreWindow(window);
    }

    /// <summary>Cutoff of nDCG.</summary>
    public int K { get; }

    /// <summary>Maximum number of retained observations, or null when the window is time-bounded.</summary>
    public int? WindowSize { get; }

    /// <summary>Maximum age of a retained observation, or null when the window is count-bounded.</summary>
    public TimeSpan? WindowDuration { get; }

    /// <summary>Number of observations currently retained.</summary>
    public int Count => _window.Count;

    /// <summary>Mean nDCG@k of the retained observations; zero when the window is empty.</summary>
    public double Value => _window.Value;

    /// <summary>Records one binary-relevance query's nDCG@k.</summary>
    /// <param name="retrievedIds">The ranked document ids, best first.</param>
    /// <param name="relevantIds">The relevant document ids.</param>
    /// <param name="at">The query instant; must not precede a previous observation or evaluation.</param>
    /// <returns><c>true</c> when the query was recorded; <c>false</c> when it had no relevant document and was ignored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="retrievedIds"/> or <paramref name="relevantIds"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="at"/> runs backwards.</exception>
    public bool Observe(
        IReadOnlyCollection<string> retrievedIds,
        IReadOnlyCollection<string> relevantIds,
        DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(retrievedIds);
        ArgumentNullException.ThrowIfNull(relevantIds);

        if (relevantIds.Count == 0)
            return false;

        double score = RetrievalMetrics.NdcgAtK(retrievedIds, relevantIds, K);
        _window.Add(score, at);
        return true;
    }

    /// <summary>Records one graded-relevance query's nDCG@k.</summary>
    /// <param name="retrievedIds">The ranked document ids, best first.</param>
    /// <param name="gradedRelevance">The relevance level of each judged document.</param>
    /// <param name="at">The query instant; must not precede a previous observation or evaluation.</param>
    /// <param name="gain">The gain convention; defaults to <see cref="NdcgGain.Exponential"/>.</param>
    /// <returns><c>true</c> when the query was recorded; <c>false</c> when no document had positive relevance and it was ignored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="retrievedIds"/> or <paramref name="gradedRelevance"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A relevance level is negative or non-finite, or <paramref name="at"/> runs backwards.</exception>
    public bool Observe(
        IReadOnlyCollection<string> retrievedIds,
        IReadOnlyDictionary<string, double> gradedRelevance,
        DateTimeOffset at,
        NdcgGain gain = NdcgGain.Exponential)
    {
        ArgumentNullException.ThrowIfNull(retrievedIds);
        ArgumentNullException.ThrowIfNull(gradedRelevance);

        // Compute first so an invalid relevance map still throws even when it has no positive level.
        double score = RetrievalMetrics.NdcgAtK(retrievedIds, gradedRelevance, K, gain);

        if (!HasPositiveRelevance(gradedRelevance))
            return false;

        _window.Add(score, at);
        return true;
    }

    /// <summary>
    /// Returns the window's value at <paramref name="now"/>, evicting observations that have aged
    /// out of a time window. A count-bounded window ignores <paramref name="now"/>.
    /// </summary>
    /// <param name="now">The evaluation instant; must not precede the last observation or evaluation.</param>
    /// <returns>The mean nDCG@k; zero when the window is empty.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="now"/> runs backwards.</exception>
    public double ValueAt(DateTimeOffset now) => _window.ValueAt(now);

    /// <summary>Clears the window and its observation clock.</summary>
    public void Reset() => _window.Reset();

    private static bool HasPositiveRelevance(IReadOnlyDictionary<string, double> gradedRelevance)
    {
        foreach (double level in gradedRelevance.Values)
        {
            if (level > 0)
                return true;
        }

        return false;
    }
}

/// <summary>
/// An incremental MRR contribution — the mean reciprocal rank over a sliding window of queries,
/// bounded either by observation count or elapsed time.
/// </summary>
/// <remarks>
/// <para>
/// Each <see cref="Observe"/> computes one query's reciprocal rank with
/// <see cref="RetrievalMetrics.ReciprocalRankAtK"/> and keeps it in the window; <see cref="Value"/>
/// is the mean of the retained reciprocal ranks (MRR). Update, eviction and value are O(1); the
/// window stores only the retained scores and instants.
/// </para>
/// <para>
/// A query with an empty relevant set is ignored and <c>Observe</c> returns <c>false</c>; a query
/// with relevant documents but no relevant result returns <c>true</c> and records score 0.
/// Instants are caller-supplied and must be non-decreasing; the time-window boundary is inclusive,
/// and <see cref="ValueAt"/> advances the instant without adding an observation.
/// </para>
/// <para>The window is thread-safe under one private lock.</para>
/// </remarks>
public sealed class RollingMrrAtK
{
    private readonly RollingScoreWindow _window;

    /// <summary>Creates an MRR@k metric over the last <paramref name="windowSize"/> observations.</summary>
    /// <param name="k">Cutoff of reciprocal rank; must be positive.</param>
    /// <param name="windowSize">Maximum number of observations retained; must be positive.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="k"/> or <paramref name="windowSize"/> is not positive.</exception>
    public RollingMrrAtK(int k, int windowSize)
    {
        if (k <= 0)
            throw new ArgumentOutOfRangeException(nameof(k), k, "k must be positive.");

        if (windowSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(windowSize), windowSize, "The window size must be positive.");

        K = k;
        WindowSize = windowSize;
        _window = new RollingScoreWindow(windowSize);
    }

    /// <summary>Creates an MRR@k metric over observations no older than <paramref name="window"/>.</summary>
    /// <param name="k">Cutoff of reciprocal rank; must be positive.</param>
    /// <param name="window">Maximum age of a retained observation; must be positive.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="k"/> is not positive or <paramref name="window"/> is not positive.</exception>
    public RollingMrrAtK(int k, TimeSpan window)
    {
        if (k <= 0)
            throw new ArgumentOutOfRangeException(nameof(k), k, "k must be positive.");

        if (window <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(window), window, "The window duration must be positive.");

        K = k;
        WindowDuration = window;
        _window = new RollingScoreWindow(window);
    }

    /// <summary>Cutoff of reciprocal rank.</summary>
    public int K { get; }

    /// <summary>Maximum number of retained observations, or null when the window is time-bounded.</summary>
    public int? WindowSize { get; }

    /// <summary>Maximum age of a retained observation, or null when the window is count-bounded.</summary>
    public TimeSpan? WindowDuration { get; }

    /// <summary>Number of observations currently retained.</summary>
    public int Count => _window.Count;

    /// <summary>Mean reciprocal rank of the retained observations; zero when the window is empty.</summary>
    public double Value => _window.Value;

    /// <summary>Records one query's reciprocal rank.</summary>
    /// <param name="retrievedIds">The ranked document ids, best first.</param>
    /// <param name="relevantIds">The relevant document ids.</param>
    /// <param name="at">The query instant; must not precede a previous observation or evaluation.</param>
    /// <returns><c>true</c> when the query was recorded; <c>false</c> when it had no relevant document and was ignored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="retrievedIds"/> or <paramref name="relevantIds"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="at"/> runs backwards.</exception>
    public bool Observe(
        IReadOnlyCollection<string> retrievedIds,
        IReadOnlyCollection<string> relevantIds,
        DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(retrievedIds);
        ArgumentNullException.ThrowIfNull(relevantIds);

        if (relevantIds.Count == 0)
            return false;

        double score = RetrievalMetrics.ReciprocalRankAtK(retrievedIds, relevantIds, K);
        _window.Add(score, at);
        return true;
    }

    /// <summary>
    /// Returns the window's value at <paramref name="now"/>, evicting observations that have aged
    /// out of a time window. A count-bounded window ignores <paramref name="now"/>.
    /// </summary>
    /// <param name="now">The evaluation instant; must not precede the last observation or evaluation.</param>
    /// <returns>The mean reciprocal rank; zero when the window is empty.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="now"/> runs backwards.</exception>
    public double ValueAt(DateTimeOffset now) => _window.ValueAt(now);

    /// <summary>Clears the window and its observation clock.</summary>
    public void Reset() => _window.Reset();
}
