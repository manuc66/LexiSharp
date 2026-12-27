using LexiSharp.Adaptive;

namespace LexiSharp.Ranking;

/// <summary>
/// A thread-safe exponentially weighted mean of per-query scores, projecting stored sums from a
/// checkpoint instant and expiring observations beyond the policy's maximum age.
/// </summary>
internal sealed class DecayingScoreWindow
{
    private readonly object _gate = new();
    private readonly Queue<Observation> _observations = new();
    private readonly RecencyPolicy _decay;
    private readonly bool _expires;

    private double _sumScore;
    private double _sumWeight;
    private int _count;
    private DateTimeOffset? _clock;
    private DateTimeOffset? _materializedAt;

    /// <summary>Creates a window governed by <paramref name="decay"/>.</summary>
    public DecayingScoreWindow(RecencyPolicy decay)
    {
        ArgumentNullException.ThrowIfNull(decay);

        _decay = decay;
        _expires = decay.MaxAge != Timeout.InfiniteTimeSpan;
    }

    /// <summary>The policy used for the weights and expiry.</summary>
    public RecencyPolicy DecayPolicy => _decay;

    /// <summary>Number of observations currently retained.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>Weighted mean of the retained scores at the last checkpoint; zero when empty.</summary>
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

    /// <summary>Adds one score at <paramref name="at"/> and materializes the running weights there.</summary>
    public void Add(double score, DateTimeOffset at)
    {
        lock (_gate)
        {
            EnsureNonDecreasing(at, nameof(at));

            if (_expires)
                EvictExpired(at);

            if (_count > 0 && _materializedAt is { } materializedAt && at > materializedAt)
            {
                double factor = _decay.Weight(at, materializedAt);
                _sumScore *= factor;
                _sumWeight *= factor;
            }

            _materializedAt = at;
            _clock = at;
            _sumScore += score;
            _sumWeight += 1.0;
            _count++;

            if (_expires)
                _observations.Enqueue(new Observation(score, at));
        }
    }

    /// <summary>
    /// Returns the weighted mean at <paramref name="now"/>, evicting observations older than the
    /// policy's maximum age and advancing the clock without re-materializing the summed weights.
    /// </summary>
    public double ValueAt(DateTimeOffset now)
    {
        lock (_gate)
        {
            EnsureNonDecreasing(now, nameof(now));

            _clock = now;

            if (_expires)
                EvictExpired(now);

            return Mean();
        }
    }

    /// <summary>Drops every retained observation and forgets the checkpoint instant.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _observations.Clear();
            _sumScore = 0;
            _sumWeight = 0;
            _count = 0;
            _clock = null;
            _materializedAt = null;
        }
    }

    private void EnsureNonDecreasing(DateTimeOffset at, string parameterName)
    {
        if (_clock is { } clock && at < clock)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                at,
                "Observation instants must be non-decreasing.");
        }
    }

    private void EvictExpired(DateTimeOffset at)
    {
        if (_materializedAt is not { } checkpoint)
            return;

        while (_count > 0 && _decay.IsExpired(at, _observations.Peek().At))
        {
            Observation observation = _observations.Dequeue();
            double weightAtCheckpoint = _decay.Weight(checkpoint, observation.At);

            _sumScore -= observation.Score * weightAtCheckpoint;
            _sumWeight -= weightAtCheckpoint;
            _count--;
        }

        if (_count == 0)
        {
            _sumScore = 0;
            _sumWeight = 0;
        }
    }

    private double Mean() => _count == 0 || _sumWeight <= 0 ? 0 : _sumScore / _sumWeight;

    private readonly record struct Observation(double Score, DateTimeOffset At);
}

/// <summary>
/// An exponentially weighted nDCG@k over a stream of queries, with weights from a
/// <see cref="RecencyPolicy"/>.
/// </summary>
/// <remarks>
/// <para>
/// Each observation contributes its nDCG@k with weight <c>2^(-(now - at) / halfLife)</c> (the
/// policy's <see cref="RecencyPolicy.Weight"/>); <see cref="Value"/>
/// is the ratio of the weighted score sum to the weighted observation sum at the last checkpoint.
/// This is an exponentially weighted <b>mean</b>, not a count or a rate: with no other
/// observations, one old query still reads its own score, while a newer query progressively
/// outweighs it as the old weight decays. With <see cref="RecencyPolicy.MaxAge"/> finite, an
/// observation older than the maximum age is dropped and stops contributing.
/// </para>
/// <para>
/// <see cref="Observe(IReadOnlyCollection{string}, IReadOnlyCollection{string}, DateTimeOffset)"/>
/// computes the score with
/// <see cref="RetrievalMetrics.NdcgAtK(IReadOnlyCollection{string}, IReadOnlyCollection{string}, int)"/>.
/// A query with an empty relevant set (or a graded map with no positive relevance) is ignored and
/// returns <c>false</c>; a bad ranking over relevant documents is recorded as zero and returns
/// <c>true</c>. The optional graded overload takes a <see cref="NdcgGain"/> convention.
/// </para>
/// <para>
/// Instants are supplied by the caller and must be non-decreasing. <see cref="Value"/> is evaluated
/// at the last observation or evaluation checkpoint; <see cref="ValueAt"/> advances the checkpoint
/// and expires old observations. The running state is O(1) when the policy has no maximum age and
/// stores only the observations still inside <see cref="RecencyPolicy.MaxAge"/> otherwise. The
/// instance is thread-safe under one private lock.
/// </para>
/// </remarks>
public sealed class DecayingNdcgAtK
{
    private readonly DecayingScoreWindow _window;

    /// <summary>Creates a decaying nDCG@k metric for <paramref name="decay"/>.</summary>
    /// <param name="k">Cutoff of nDCG; must be positive.</param>
    /// <param name="decay">The decay policy; must not be null.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="k"/> is not positive.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="decay"/> is null.</exception>
    public DecayingNdcgAtK(int k, RecencyPolicy decay)
    {
        if (k <= 0)
            throw new ArgumentOutOfRangeException(nameof(k), k, "k must be positive.");

        ArgumentNullException.ThrowIfNull(decay);

        K = k;
        DecayPolicy = decay;
        _window = new DecayingScoreWindow(decay);
    }

    /// <summary>Cutoff of nDCG.</summary>
    public int K { get; }

    /// <summary>The policy that determines decay and expiry.</summary>
    public RecencyPolicy DecayPolicy { get; }

    /// <summary>Number of observations currently retained.</summary>
    public int Count => _window.Count;

    /// <summary>Exponentially weighted mean nDCG@k at the last checkpoint; zero when empty.</summary>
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

        double score = RetrievalMetrics.NdcgAtK(retrievedIds, gradedRelevance, K, gain);

        if (!HasPositiveRelevance(gradedRelevance))
            return false;

        _window.Add(score, at);
        return true;
    }

    /// <summary>Returns the weighted mean at <paramref name="now"/>, expiring old observations.</summary>
    /// <param name="now">The evaluation instant; must not precede the last observation or evaluation.</param>
    /// <returns>The weighted mean nDCG@k; zero when no observation remains.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="now"/> runs backwards.</exception>
    public double ValueAt(DateTimeOffset now) => _window.ValueAt(now);

    /// <summary>Clears the observations and the checkpoint instant.</summary>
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
/// An exponentially weighted mean reciprocal rank over a stream of queries, with weights from a
/// <see cref="RecencyPolicy"/>.
/// </summary>
/// <remarks>
/// <para>
/// Each observation contributes its reciprocal rank with the policy's time-decay weight;
/// <see cref="Value"/> is the weighted mean at the last checkpoint. As for
/// <see cref="DecayingNdcgAtK"/>, this is a weighted mean, not a decayed event rate: an old single
/// observation keeps its own score until newer observations outweigh it or
/// <see cref="RecencyPolicy.MaxAge"/> drops it.
/// </para>
/// <para>
/// A query with an empty relevant set is ignored and <c>Observe</c> returns <c>false</c>; a query
/// with relevant documents and no relevant result is recorded with score 0. Instants are supplied
/// by the caller and must be non-decreasing; <see cref="ValueAt"/> advances the checkpoint and
/// expires old observations. The instance is thread-safe under one private lock.
/// </para>
/// </remarks>
public sealed class DecayingMrrAtK
{
    private readonly DecayingScoreWindow _window;

    /// <summary>Creates a decaying MRR@k metric for <paramref name="decay"/>.</summary>
    /// <param name="k">Cutoff of reciprocal rank; must be positive.</param>
    /// <param name="decay">The decay policy; must not be null.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="k"/> is not positive.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="decay"/> is null.</exception>
    public DecayingMrrAtK(int k, RecencyPolicy decay)
    {
        if (k <= 0)
            throw new ArgumentOutOfRangeException(nameof(k), k, "k must be positive.");

        ArgumentNullException.ThrowIfNull(decay);

        K = k;
        DecayPolicy = decay;
        _window = new DecayingScoreWindow(decay);
    }

    /// <summary>Cutoff of reciprocal rank.</summary>
    public int K { get; }

    /// <summary>The policy that determines decay and expiry.</summary>
    public RecencyPolicy DecayPolicy { get; }

    /// <summary>Number of observations currently retained.</summary>
    public int Count => _window.Count;

    /// <summary>Exponentially weighted mean reciprocal rank at the last checkpoint; zero when empty.</summary>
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

    /// <summary>Returns the weighted mean at <paramref name="now"/>, expiring old observations.</summary>
    /// <param name="now">The evaluation instant; must not precede the last observation or evaluation.</param>
    /// <returns>The weighted mean reciprocal rank; zero when no observation remains.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="now"/> runs backwards.</exception>
    public double ValueAt(DateTimeOffset now) => _window.ValueAt(now);

    /// <summary>Clears the observations and the checkpoint instant.</summary>
    public void Reset() => _window.Reset();
}
