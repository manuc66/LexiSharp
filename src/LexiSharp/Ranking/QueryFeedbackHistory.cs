using LexiSharp.Adaptive;
using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Ranking;

/// <summary>
/// A learned relevance feedback channel: it records which document a user chose
/// for past queries, and uses those associations to boost matching documents
/// in future searches.
/// </summary>
/// <remarks>
/// The signal is learned from what was chosen rather than hand-written per
/// domain: the query → document associations a caller already holds — what
/// users opened, what they corrected, what the previous answer was — become
/// the ranking evidence, without the caller writing a rule per case.
/// <para>
/// The channel is a <b>secondary signal</b>: it never overrides the primary
/// ranking, it only boosts documents that the history associates with the
/// current query. The boost is proportional to the similarity between the
/// current query and the historical queries that led to each document.
/// </para>
/// <para>
/// A history constructed with a <see cref="RecencyPolicy"/> ages each
/// (query, document) pair on its own timeline: the recorded reward mass is
/// decayed from the pair's previous instant to the new one, and a read exposes
/// a saturating strength <c>sign(x)(1 - 2^-|x|)</c> of the decayed mass. That
/// mode is opt-in and needs explicit instants on writes and reads; the default
/// constructor keeps the historical additive, per-query-max-normalized mode.
/// </para>
/// <para>
/// <b>Threading.</b> Reads take a shared lock and may run concurrently;
/// <see cref="Record(string, string, double)"/>, <see cref="Seed(IEnumerable{ValueTuple{string, string}})"/>,
/// <see cref="Forget"/>, <see cref="Restore(IEnumerable{ValueTuple{string, IReadOnlyDictionary{string, double}}})"/>
/// and their overloads take the exclusive writer lock. A snapshot returned by
/// <see cref="Snapshot"/> or <see cref="SnapshotTimed"/> is a copy, so iterating it
/// after the lock is released is safe. <see cref="Dispose"/> releases the lock.
/// </para>
/// </remarks>
public sealed class QueryFeedbackHistory : IDisposable
{
    private readonly Dictionary<string, QueryAssociation> _associations = new(StringComparer.Ordinal);

    // Distinct document ids seen in any association. Maintained on Record — a caller action, not a
    // per-search one — so the lookup can size its result dictionary exactly instead of growing into
    // it. A dictionary discovering its size as it fills reallocates at 1, 2, 4, 8, 16, 32, 64,
    // which measures ~4400 B per search against ~1100 B when told the answer up front. Not part of
    // any removal path: Forget drops an association, not a document, and a document appearing in
    // two of them is still one distinct document — over-counting only over-allocates, never
    // returns the wrong answer.
    private readonly HashSet<string> _distinctDocuments = new(StringComparer.Ordinal);

    private readonly ITokenizer _tokenizer;
    private readonly RecencyPolicy? _decay;
    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.NoRecursion);
    private bool _disposed;

    /// <param name="tokenizer">Tokenizer used to normalize queries for similarity computation.</param>
    public QueryFeedbackHistory(ITokenizer? tokenizer = null)
    {
        _tokenizer = tokenizer ?? Tokenizer.Default;
    }

    /// <summary>Creates a history whose recorded choices decay with <paramref name="decay"/>.</summary>
    /// <param name="tokenizer">Tokenizer used to normalize queries for similarity computation; null uses the default.</param>
    /// <param name="decay">The decay policy applied to every (query, document) pair.</param>
    /// <exception cref="ArgumentNullException"><paramref name="decay"/> is null.</exception>
    public QueryFeedbackHistory(ITokenizer? tokenizer, RecencyPolicy decay)
    {
        ArgumentNullException.ThrowIfNull(decay);

        _tokenizer = tokenizer ?? Tokenizer.Default;
        _decay = decay;
    }

    /// <summary>The decay policy applied to recorded masses, or null for the non-decaying mode.</summary>
    public RecencyPolicy? DecayPolicy => _decay;

    /// <summary>
    /// Records that the user chose <paramref name="documentId"/> for
    /// <paramref name="query"/>, with a reward of <paramref name="reward"/>
    /// (default 1.0). If the same query-document pair is recorded multiple
    /// times, the rewards accumulate, so a proxy reward (a reranker score, a
    /// query-passage similarity, a ROUGE on the generated answer) can stand in
    /// for a click and a click still counts as one.
    /// </summary>
    /// <remarks>
    /// A reward of 0 (or negative) is accepted and stored as-is: it is the
    /// caller's way of saying "this document was shown and rejected". The
    /// strength normalization divides by the largest accumulated weight under
    /// the query, so a single rejection among strong positives still moves the
    /// ranking. Callers that only have a binary signal keep calling the
    /// two-argument form, which adds 1.0.
    /// <para>
    /// This overload is only valid on a non-decaying history. A decaying
    /// history needs the event instant: use
    /// <see cref="Record(string, string, double, DateTimeOffset)"/> or
    /// <see cref="Record(string, string, DateTimeOffset)"/>.
    /// </para>
    /// </remarks>
    public void Record(string query, string documentId, double reward = 1.0)
    {
        ValidateRecord(query, documentId, reward);

        _lock.EnterWriteLock();
        try
        {
            ThrowIfDisposed();
            RecordCore(query, documentId, reward, at: null);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>Records a unit-reward choice for <paramref name="query"/> at <paramref name="at"/>.</summary>
    /// <param name="query">The query that was answered.</param>
    /// <param name="documentId">The document the user chose.</param>
    /// <param name="at">The instant the choice happened.</param>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> or <paramref name="documentId"/> is null.</exception>
    public void Record(string query, string documentId, DateTimeOffset at) =>
        Record(query, documentId, 1.0, at);

    /// <summary>
    /// Records a choice for <paramref name="query"/> at <paramref name="at"/>. On a decaying
    /// history the pair's mass is decayed from its previous instant to <paramref name="at"/>
    /// before <paramref name="reward"/> is added.
    /// </summary>
    /// <param name="query">The query that was answered.</param>
    /// <param name="documentId">The document the user chose.</param>
    /// <param name="reward">The finite reward to add; it may be negative to record a rejection.</param>
    /// <param name="at">The instant the choice happened; it cannot precede this pair's previous instant.</param>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> or <paramref name="documentId"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reward"/> is not finite, or <paramref name="at"/> runs backwards for this query-document pair.</exception>
    public void Record(string query, string documentId, double reward, DateTimeOffset at)
    {
        ValidateRecord(query, documentId, reward);

        _lock.EnterWriteLock();
        try
        {
            ThrowIfDisposed();
            RecordCore(query, documentId, reward, at);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void RecordCore(string query, string documentId, double reward, DateTimeOffset? at)
    {
        if (_decay is null)
        {
            RecordWithoutDecay(query, documentId, reward);
            return;
        }

        if (at is not { } instant)
        {
            throw new InvalidOperationException(
                "A decaying QueryFeedbackHistory needs the event instant: use Record(query, documentId, reward, at).");
        }

        string key = NormalizeQuery(query);

        if (!_associations.TryGetValue(key, out var association))
        {
            association = new QueryAssociation(
                key,
                new Dictionary<string, double>(StringComparer.Ordinal),
                _tokenizer,
                new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal));
            _associations[key] = association;
        }

        var weights = association.DocumentWeights;
        var instants = association.DocumentInstants!;

        if (instants.TryGetValue(documentId, out DateTimeOffset lastAt))
        {
            if (instant < lastAt)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(at),
                    instant,
                    "Record instants must be non-decreasing for a query-document pair.");
            }

            weights.TryGetValue(documentId, out double mass);
            double decayed = mass * _decay.Weight(instant, lastAt);
            weights[documentId] = decayed + reward;
            instants[documentId] = instant;
        }
        else
        {
            weights[documentId] = reward;
            instants[documentId] = instant;
        }

        // Maintained here, where the id is already in hand, so the lookup need not discover how
        // many there are at the cost of a growing dictionary every search.
        _distinctDocuments.Add(documentId);
    }

    private void RecordWithoutDecay(string query, string documentId, double reward)
    {
        string key = NormalizeQuery(query);

        if (!_associations.TryGetValue(key, out var association))
        {
            association = new QueryAssociation(key, new Dictionary<string, double>(StringComparer.Ordinal), _tokenizer);
            _associations[key] = association;
        }

        association.DocumentWeights.TryGetValue(documentId, out double weight);
        association.DocumentWeights[documentId] = weight + reward;

        // Maintained here, where the id is already in hand, so the lookup need not discover how
        // many there are at the cost of a growing dictionary every search.
        _distinctDocuments.Add(documentId);
    }

    private static void ValidateRecord(string query, string documentId, double reward)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(documentId);

        if (!double.IsFinite(reward))
            throw new ArgumentOutOfRangeException(nameof(reward), reward, "Reward must be finite.");
    }

    private static void ValidateSimilarity(double minSimilarity)
    {
        if (double.IsNaN(minSimilarity) || minSimilarity <= 0 || minSimilarity > 1)
            throw new ArgumentOutOfRangeException(nameof(minSimilarity), minSimilarity,
                "Similarity must be in (0, 1].");
    }

    /// <summary>
    /// Bulk, additive warm start from recorded interactions (click logs, labelled
    /// pairs, a previous deployment's history). Each entry is treated as a
    /// <c>Record</c> call, so repeated pairs accumulate and an existing
    /// history is extended rather than replaced — use <c>Restore</c> when
    /// a full replacement is wanted.
    /// </summary>
    /// <remarks>
    /// This is the answer to the cold-start problem with rare signals: a history
    /// seeded from whatever evidence already exists (logs, a supervised baseline,
    /// a reranker's verdicts) starts contributing on the first search instead of
    /// waiting for the first user click.
    /// </remarks>
    public void Seed(IEnumerable<(string Query, string DocumentId)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        _lock.EnterWriteLock();
        try
        {
            ThrowIfDisposed();

            foreach (var (query, documentId) in entries)
            {
                ValidateRecord(query, documentId, 1.0);
                RecordCore(query, documentId, 1.0, at: null);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Bulk, additive warm start with an explicit per-pair reward, for callers
    /// that carry a proxy signal (reranker score, similarity, ROUGE) rather
    /// than a binary click.
    /// </summary>
    public void Seed(IEnumerable<(string Query, string DocumentId, double Reward)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        _lock.EnterWriteLock();
        try
        {
            ThrowIfDisposed();

            foreach (var (query, documentId, reward) in entries)
            {
                ValidateRecord(query, documentId, reward);
                RecordCore(query, documentId, reward, at: null);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Bulk, additive warm start with the instant of each recorded choice, for a decaying history
    /// or for a non-decaying history that ignores the instants.
    /// </summary>
    /// <param name="entries">The query, document and instant of each interaction, with a unit reward.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> is null.</exception>
    public void Seed(IEnumerable<(string Query, string DocumentId, DateTimeOffset At)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        _lock.EnterWriteLock();
        try
        {
            ThrowIfDisposed();

            foreach (var (query, documentId, at) in entries)
            {
                ValidateRecord(query, documentId, 1.0);
                RecordCore(query, documentId, 1.0, at);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>Bulk, additive warm start with an explicit reward and instant per interaction.</summary>
    /// <param name="entries">The query, document, reward and instant of each interaction.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> is null.</exception>
    public void Seed(IEnumerable<(string Query, string DocumentId, double Reward, DateTimeOffset At)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        _lock.EnterWriteLock();
        try
        {
            ThrowIfDisposed();

            foreach (var (query, documentId, reward, at) in entries)
            {
                ValidateRecord(query, documentId, reward);
                RecordCore(query, documentId, reward, at);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Removes all recorded associations for <paramref name="query"/>.
    /// </summary>
    public void Forget(string query)
    {
        ArgumentNullException.ThrowIfNull(query);

        _lock.EnterWriteLock();
        try
        {
            ThrowIfDisposed();
            _associations.Remove(NormalizeQuery(query));
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Returns the documents associated with <paramref name="query"/>, ordered by
    /// descending association strength. Returns an empty list if no association exists.
    /// </summary>
    /// <remarks>
    /// On a non-decaying history the strength is the pair weight divided by the largest
    /// positive weight under the query (or the raw weight when none is positive), as before.
    /// On a decaying history this overload throws: use
    /// <see cref="GetAssociations(string, DateTimeOffset)"/> so the age is defined.
    /// </remarks>
    public IReadOnlyList<(string DocumentId, double Strength)> GetAssociations(string query)
    {
        ArgumentNullException.ThrowIfNull(query);

        _lock.EnterReadLock();
        try
        {
            ThrowIfDisposed();
            RequireNonDecaying(nameof(GetAssociations));
            return GetAssociationsCore(query);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    private IReadOnlyList<(string DocumentId, double Strength)> GetAssociationsCore(string query)
    {
        string key = NormalizeQuery(query);

        if (!_associations.TryGetValue(key, out var association))
            return Array.Empty<(string, double)>();

        double maxWeight = MaxWeightOf(association.DocumentWeights);

        return association.DocumentWeights
            .Select(kvp => (kvp.Key, kvp.Value / maxWeight))
            .OrderByDescending(x => x.Item2)
            .ToList();
    }

    /// <summary>
    /// Returns the documents associated with <paramref name="query"/> at <paramref name="now"/>,
    /// ordered by descending association strength.
    /// </summary>
    /// <remarks>
    /// On a decaying history, each pair's stored mass is projected to <paramref name="now"/> and
    /// exposed as <c>sign(x)(1 - 2^-|x|)</c>, an absolute strength in <c>[-1, 1]</c> that no
    /// longer divides by the largest weight under the query; an expired pair is omitted. On a
    /// non-decaying history <paramref name="now"/> is ignored and this is
    /// <see cref="GetAssociations(string)"/>.
    /// </remarks>
    /// <param name="query">The query to look up.</param>
    /// <param name="now">The instant the strengths are evaluated at.</param>
    /// <returns>The associations, strongest first; empty when none exists or all have expired.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is null.</exception>
    public IReadOnlyList<(string DocumentId, double Strength)> GetAssociations(string query, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(query);

        _lock.EnterReadLock();
        try
        {
            ThrowIfDisposed();
            return _decay is null ? GetAssociationsCore(query) : GetAssociationsAtCore(query, now);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    private IReadOnlyList<(string DocumentId, double Strength)> GetAssociationsAtCore(
        string query,
        DateTimeOffset now)
    {
        string key = NormalizeQuery(query);

        if (!_associations.TryGetValue(key, out var association))
            return Array.Empty<(string, double)>();

        var instants = association.DocumentInstants!;
        var strengths = new List<(string DocumentId, double Strength)>(association.DocumentWeights.Count);

        foreach (var kvp in association.DocumentWeights)
        {
            double factor = DecayFactor(now, instants[kvp.Key]);

            if (factor <= 0)
                continue;

            strengths.Add((kvp.Key, Saturate(kvp.Value * factor)));
        }

        return strengths
            .OrderByDescending(x => x.Strength)
            .ToList();
    }

    /// <summary>
    /// Returns documents associated with queries similar to <paramref name="query"/>,
    /// using token-overlap similarity. This is the fuzzy matching path: it finds
    /// historical queries that share tokens with the current query and returns
    /// their associated documents, weighted by similarity.
    /// </summary>
    /// <remarks>
    /// Positive evidence for a document is the strongest association any similar query carries;
    /// negative evidence accumulates. See <see cref="GetFuzzyAssociationScores(string, double, IReadOnlySet{string})"/> for why the
    /// positives are not summed.
    /// <para>
    /// On a decaying history this overload throws: use
    /// <see cref="GetFuzzyAssociations(string, DateTimeOffset, double)"/> so the age is defined.
    /// </para>
    /// </remarks>
    /// <param name="query">The current query.</param>
    /// <param name="minSimilarity">Minimum token-overlap similarity (0 to 1) for a historical query to contribute.</param>
    public IReadOnlyList<(string DocumentId, double Strength)> GetFuzzyAssociations(
        string query,
        double minSimilarity = 0.3)
    {
        var scores = GetFuzzyAssociationScores(query, minSimilarity);

        return scores.Count == 0
            ? Array.Empty<(string, double)>()
            : scores
                .Select(kvp => (kvp.Key, kvp.Value))
                .OrderByDescending(x => x.Item2)
                .ToList();
    }

    /// <summary>
    /// The decaying-history form of <see cref="GetFuzzyAssociations(string, double)"/>: projects
    /// every pair to <paramref name="now"/> before scoring.
    /// </summary>
    /// <param name="query">The current query.</param>
    /// <param name="now">The instant the strengths are evaluated at.</param>
    /// <param name="minSimilarity">Minimum token-overlap similarity (0 to 1) for a historical query to contribute.</param>
    /// <returns>The associations, strongest signed strength first; empty when none matches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="minSimilarity"/> is outside <c>(0, 1]</c>.</exception>
    public IReadOnlyList<(string DocumentId, double Strength)> GetFuzzyAssociations(
        string query,
        DateTimeOffset now,
        double minSimilarity = 0.3)
    {
        var scores = GetFuzzyAssociationScores(query, now, minSimilarity);

        return scores.Count == 0
            ? Array.Empty<(string, double)>()
            : scores
                .Select(kvp => (kvp.Key, kvp.Value))
                .OrderByDescending(x => x.Item2)
                .ToList();
    }

    /// <summary>
    /// The same associations <see cref="GetFuzzyAssociations(string, double)"/> reports, keyed by document id so
    /// a caller applying them to a page can look each candidate up without building a second map.
    /// </summary>
    /// <remarks>
    /// A document keeps the strongest positive association found among the similar queries and
    /// adds every negative one. Summing the positives would let a document that shares one token
    /// with many recorded queries outrank the document chosen for the query itself: four
    /// half-similar queries would score 2.0 against the exact association's 1.0. Keeping the two
    /// sides apart also makes the result independent of the order the associations are visited in.
    /// <para>
    /// This is the form the engines use: <see cref="GetFuzzyAssociations(string, double)"/> sorts, and a decorator
    /// that then needs a lookup would pay for the projection and the map on every search.
    /// </para>
    /// </remarks>
    /// <param name="query">The current query.</param>
    /// <param name="minSimilarity">Minimum token-overlap similarity (0 to 1) for a historical query to contribute.</param>
    /// <param name="onlyDocumentIds">
    /// Optional restriction to these document ids — what a caller will actually look up. When
    /// given, ids outside the set are never inserted, and the result is sized to the set.
    /// <para>
    /// The point is not to skip storing: it is that an association's documents are only ever
    /// consulted through this dictionary, so inserting four hundred of them to read three of them
    /// is work and memory thrown away on every search. A decorator handing over its page of ten
    /// asks for ten, and the dictionary then fits its first allocation — which is where the
    /// growth cost went: measured on a history holding forty distinct documents, growing into it
    /// was ~4400 B per search against ~1100 B when the size was known.
    /// </para>
    /// </param>
    public IReadOnlyDictionary<string, double> GetFuzzyAssociationScores(
        string query,
        double minSimilarity = 0.3,
        IReadOnlySet<string>? onlyDocumentIds = null)
    {
        ArgumentNullException.ThrowIfNull(query);

        _lock.EnterReadLock();
        try
        {
            ThrowIfDisposed();
            RequireNonDecaying(nameof(GetFuzzyAssociationScores));
            ValidateSimilarity(minSimilarity);
            return GetFuzzyAssociationScoresCore(query, minSimilarity, onlyDocumentIds);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    private IReadOnlyDictionary<string, double> GetFuzzyAssociationScoresCore(
        string query,
        double minSimilarity,
        IReadOnlySet<string>? onlyDocumentIds)
    {
        var queryTokens = new HashSet<string>(_tokenizer.Tokenize(NormalizeQuery(query)), StringComparer.Ordinal);

        if (queryTokens.Count == 0)
            return EmptyScores;

        int capacity = onlyDocumentIds?.Count > 0
            ? onlyDocumentIds!.Count
            : _distinctDocuments.Count;

        var documentScores = new Dictionary<string, double>(capacity, StringComparer.Ordinal);

        // Positive evidence keeps the strongest association; penalties accumulate. The two sides
        // are kept apart until the end so the result does not depend on the order the associations
        // happen to be visited in.
        Dictionary<string, double>? penalties = null;

        foreach (var association in _associations.Values)
        {
            var historyTokens = association.Tokens;

            if (historyTokens.Count == 0)
                continue;

            int intersection = 0;
            foreach (var token in queryTokens)
            {
                if (historyTokens.Contains(token))
                    intersection++;
            }

            double similarity = (double)intersection / Math.Max(queryTokens.Count, historyTokens.Count);

            if (similarity < minSimilarity)
                continue;

            double maxWeight = MaxWeightOf(association.DocumentWeights);

            foreach (var kvp in association.DocumentWeights)
            {
                if (onlyDocumentIds is not null && !onlyDocumentIds.Contains(kvp.Key))
                    continue;

                double strength = similarity * (kvp.Value / maxWeight);

                if (strength >= 0)
                {
                    documentScores.TryGetValue(kvp.Key, out double existing);
                    documentScores[kvp.Key] = Math.Max(existing, strength);
                }
                else
                {
                    penalties ??= new Dictionary<string, double>(capacity, StringComparer.Ordinal);
                    penalties.TryGetValue(kvp.Key, out double existingPenalty);
                    penalties[kvp.Key] = existingPenalty + strength;
                }
            }
        }

        if (penalties is not null)
        {
            foreach (var kvp in penalties)
            {
                documentScores.TryGetValue(kvp.Key, out double positive);
                documentScores[kvp.Key] = positive + kvp.Value;
            }
        }

        return documentScores;
    }

    /// <summary>
    /// The decaying-history form of
    /// <see cref="GetFuzzyAssociationScores(string, double, IReadOnlySet{string})"/>: projects
    /// every pair to <paramref name="now"/> and uses the same strongest-positive / summed-negative
    /// combination over the saturated absolute strengths.
    /// </summary>
    /// <param name="query">The current query.</param>
    /// <param name="now">The instant the strengths are evaluated at.</param>
    /// <param name="minSimilarity">Minimum token-overlap similarity (0 to 1) for a historical query to contribute.</param>
    /// <param name="onlyDocumentIds">Optional restriction to these document ids; see the non-decaying overload.</param>
    /// <returns>A document id to signed strength map; empty when no association is similar enough.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="minSimilarity"/> is outside <c>(0, 1]</c>.</exception>
    public IReadOnlyDictionary<string, double> GetFuzzyAssociationScores(
        string query,
        DateTimeOffset now,
        double minSimilarity = 0.3,
        IReadOnlySet<string>? onlyDocumentIds = null)
    {
        ArgumentNullException.ThrowIfNull(query);

        _lock.EnterReadLock();
        try
        {
            ThrowIfDisposed();
            ValidateSimilarity(minSimilarity);

            return _decay is null
                ? GetFuzzyAssociationScoresCore(query, minSimilarity, onlyDocumentIds)
                : GetFuzzyAssociationScoresAtCore(query, now, minSimilarity, onlyDocumentIds);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    private IReadOnlyDictionary<string, double> GetFuzzyAssociationScoresAtCore(
        string query,
        DateTimeOffset now,
        double minSimilarity,
        IReadOnlySet<string>? onlyDocumentIds)
    {
        var queryTokens = new HashSet<string>(_tokenizer.Tokenize(NormalizeQuery(query)), StringComparer.Ordinal);

        if (queryTokens.Count == 0)
            return EmptyScores;

        int capacity = onlyDocumentIds?.Count > 0
            ? onlyDocumentIds!.Count
            : _distinctDocuments.Count;

        var documentScores = new Dictionary<string, double>(capacity, StringComparer.Ordinal);

        // Same separation as the non-decaying path: positives take the strongest contribution,
        // negatives accumulate, so the result does not depend on association visit order.
        Dictionary<string, double>? penalties = null;

        foreach (var association in _associations.Values)
        {
            var historyTokens = association.Tokens;

            if (historyTokens.Count == 0)
                continue;

            int intersection = 0;
            foreach (var token in queryTokens)
            {
                if (historyTokens.Contains(token))
                    intersection++;
            }

            double similarity = (double)intersection / Math.Max(queryTokens.Count, historyTokens.Count);

            if (similarity < minSimilarity)
                continue;

            var instants = association.DocumentInstants!;

            foreach (var kvp in association.DocumentWeights)
            {
                if (onlyDocumentIds is not null && !onlyDocumentIds.Contains(kvp.Key))
                    continue;

                double factor = DecayFactor(now, instants[kvp.Key]);

                if (factor <= 0)
                    continue;

                double strength = similarity * Saturate(kvp.Value * factor);

                if (strength >= 0)
                {
                    documentScores.TryGetValue(kvp.Key, out double existing);
                    documentScores[kvp.Key] = Math.Max(existing, strength);
                }
                else
                {
                    penalties ??= new Dictionary<string, double>(capacity, StringComparer.Ordinal);
                    penalties.TryGetValue(kvp.Key, out double existingPenalty);
                    penalties[kvp.Key] = existingPenalty + strength;
                }
            }
        }

        if (penalties is not null)
        {
            foreach (var kvp in penalties)
            {
                documentScores.TryGetValue(kvp.Key, out double positive);
                documentScores[kvp.Key] = positive + kvp.Value;
            }
        }

        return documentScores;
    }

    /// <summary>
    /// Shared empty result, so the no-match path allocates nothing. Not a mutable collection
    /// anything can write to.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, double> EmptyScores =
        new Dictionary<string, double>(0, StringComparer.Ordinal);

    /// <summary>
    /// Every recorded query with the document associations it carries, for bulk persistence.
    /// Entries come in insertion order, and each counter is the number of times that pair was
    /// recorded — so a snapshot taken here and passed back to <see cref="Restore(IEnumerable{ValueTuple{string, IReadOnlyDictionary{string, double}}})"/> is the same
    /// history, multiplicity included, rather than one weakened to a single mention each.
    /// </summary>
    /// <remarks>
    /// This untimed form cannot carry the instants a decaying history needs; it throws there.
    /// Use <see cref="SnapshotTimed"/> for a decaying history.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The history is decaying; use <see cref="SnapshotTimed"/>.</exception>
    public IReadOnlyList<(string Query, IReadOnlyDictionary<string, double> DocumentWeights)> Snapshot()
    {
        _lock.EnterReadLock();
        try
        {
            ThrowIfDisposed();
            RequireNonDecaying(nameof(Snapshot));

            // Detached copies: the caller may keep or serialise the snapshot after the read lock
            // is released while writers continue to mutate the live dictionaries.
            var snapshot = new List<(string Query, IReadOnlyDictionary<string, double> DocumentWeights)>(_associations.Count);

            foreach (var association in _associations.Values)
            {
                snapshot.Add((
                    association.Query,
                    new Dictionary<string, double>(association.DocumentWeights, StringComparer.Ordinal)));
            }

            return snapshot;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Every recorded (query, document) pair with its stored mass and the instant that mass is
    /// materialized at, for bulk persistence of a decaying history.
    /// </summary>
    /// <returns>The pairs in insertion order; restoring this exact list with <see cref="RestoreTimed"/> reproduces the same ages.</returns>
    /// <exception cref="InvalidOperationException">The history is not decaying.</exception>
    public IReadOnlyList<(string Query, string DocumentId, double Weight, DateTimeOffset At)> SnapshotTimed()
    {
        _lock.EnterReadLock();
        try
        {
            ThrowIfDisposed();

            if (_decay is null)
            {
                throw new InvalidOperationException(
                    "SnapshotTimed is only available on a decaying QueryFeedbackHistory; use Snapshot() instead.");
            }

            var pairs = new List<(string Query, string DocumentId, double Weight, DateTimeOffset At)>();

            foreach (var association in _associations.Values)
            {
                var instants = association.DocumentInstants!;

                foreach (var kvp in association.DocumentWeights)
                    pairs.Add((association.Query, kvp.Key, kvp.Value, instants[kvp.Key]));
            }

            return pairs;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Replaces the entire history with <paramref name="entries"/>.
    /// </summary>
    /// <remarks>
    /// Weights are adopted rather than replayed through <see cref="Record(string, string, double)"/>, which is what keeps
    /// a restore faithful: replaying would collapse a reward of 2.5 back to one mention and
    /// quietly weaken a query a user had answered with a strong proxy signal.
    /// <para>
    /// This untimed form throws on a decaying history, which cannot recover the age of an
    /// adopted weight from the entry alone: use <see cref="Restore(IEnumerable{ValueTuple{string, IReadOnlyDictionary{string, double}}}, DateTimeOffset)"/>
    /// to assign one instant to every pair, or <see cref="RestoreTimed"/> to preserve them.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The history is decaying.</exception>
    public void Restore(IEnumerable<(string Query, IReadOnlyDictionary<string, double> DocumentWeights)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        _lock.EnterWriteLock();
        try
        {
            ThrowIfDisposed();
            RequireNonDecaying(nameof(Restore));
            RestoreCore(entries);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void RestoreCore(IEnumerable<(string Query, IReadOnlyDictionary<string, double> DocumentWeights)> entries)
    {
        // Validate and copy every entry before replacing the live history: a malformed entry in
        // the middle must leave the previous associations intact rather than half-restored.
        var prepared = new List<(string Key, Dictionary<string, double> Weights)>();

        foreach (var (query, documentWeights) in entries)
        {
            ArgumentNullException.ThrowIfNull(query);
            prepared.Add((NormalizeQuery(query), CopyValidatedWeights(documentWeights)));
        }

        _associations.Clear();

        foreach (var (key, weights) in prepared)
        {
            _associations[key] = new QueryAssociation(key, weights, _tokenizer);

            foreach (string documentId in weights.Keys)
                _distinctDocuments.Add(documentId);
        }
    }

    private static Dictionary<string, double> CopyValidatedWeights(
        IReadOnlyDictionary<string, double> documentWeights)
    {
        ArgumentNullException.ThrowIfNull(documentWeights);

        var copy = new Dictionary<string, double>(documentWeights.Count, StringComparer.Ordinal);

        foreach (var (documentId, weight) in documentWeights)
        {
            ArgumentNullException.ThrowIfNull(documentId);

            if (!double.IsFinite(weight))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(documentWeights), weight, "Restored weights must be finite.");
            }

            copy[documentId] = weight;
        }

        return copy;
    }

    /// <summary>
    /// Replaces the entire history from untimed entries, materializing every adopted weight at
    /// <paramref name="at"/> on a decaying history. On a non-decaying history this ignores
    /// <paramref name="at"/> and behaves as <see cref="Restore(IEnumerable{ValueTuple{string, IReadOnlyDictionary{string, double}}})"/>.
    /// </summary>
    /// <param name="entries">The query associations to adopt, without ages.</param>
    /// <param name="at">The instant assigned to every adopted pair in a decaying history.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> or an entry's dictionary is null.</exception>
    public void Restore(
        IEnumerable<(string Query, IReadOnlyDictionary<string, double> DocumentWeights)> entries,
        DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(entries);

        _lock.EnterWriteLock();
        try
        {
            ThrowIfDisposed();

            if (_decay is null)
                RestoreCore(entries);
            else
                RestoreAtCore(entries, at);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void RestoreAtCore(
        IEnumerable<(string Query, IReadOnlyDictionary<string, double> DocumentWeights)> entries,
        DateTimeOffset at)
    {
        var prepared = new List<(string Key, Dictionary<string, double> Weights)>();

        foreach (var (query, documentWeights) in entries)
        {
            ArgumentNullException.ThrowIfNull(query);
            prepared.Add((NormalizeQuery(query), CopyValidatedWeights(documentWeights)));
        }

        _associations.Clear();

        foreach (var (key, weights) in prepared)
        {
            var instants = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

            foreach (string documentId in weights.Keys)
            {
                instants[documentId] = at;
                _distinctDocuments.Add(documentId);
            }

            _associations[key] = new QueryAssociation(key, weights, _tokenizer, instants);
        }
    }

    /// <summary>
    /// Replaces the entire decaying history with timestamped pairs.
    /// </summary>
    /// <param name="entries">The query, document, stored mass and instant to restore.</param>
    /// <exception cref="ArgumentNullException"><paramref name="entries"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The history is not decaying.</exception>
    public void RestoreTimed(IEnumerable<(string Query, string DocumentId, double Weight, DateTimeOffset At)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        _lock.EnterWriteLock();
        try
        {
            ThrowIfDisposed();

            if (_decay is null)
            {
                throw new InvalidOperationException(
                    "RestoreTimed is only available on a decaying QueryFeedbackHistory; use Restore(entries) instead.");
            }

            RestoreTimedCore(entries);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void RestoreTimedCore(
        IEnumerable<(string Query, string DocumentId, double Weight, DateTimeOffset At)> entries)
    {
        var prepared = new List<(string Key, string DocumentId, double Weight, DateTimeOffset At)>();

        foreach (var (query, documentId, weight, at) in entries)
        {
            ArgumentNullException.ThrowIfNull(query);
            ArgumentNullException.ThrowIfNull(documentId);

            if (!double.IsFinite(weight))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(entries), weight, "Restored weights must be finite.");
            }

            prepared.Add((NormalizeQuery(query), documentId, weight, at));
        }

        _associations.Clear();

        foreach (var (key, documentId, weight, at) in prepared)
        {
            if (!_associations.TryGetValue(key, out var association))
            {
                association = new QueryAssociation(
                    key,
                    new Dictionary<string, double>(StringComparer.Ordinal),
                    _tokenizer,
                    new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal));
                _associations[key] = association;
            }

            association.DocumentWeights[documentId] = weight;
            association.DocumentInstants![documentId] = at;
            _distinctDocuments.Add(documentId);
        }
    }

    /// <summary>
    /// Returns the number of distinct queries in the history.
    /// </summary>
    public int Count
    {
        get
        {
            _lock.EnterReadLock();
            try
            {
                ThrowIfDisposed();
                return _associations.Count;
            }
            finally
            {
                _lock.ExitReadLock();
            }
        }
    }

    /// <summary>Disposes the history's lock. Safe to call more than once.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _lock.Dispose();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

    /// <summary>
    /// Projects a decaying history: a read at or before the pair's last observation sees the
    /// stored mass unchanged; an expired pair returns 0. Non-decaying histories always return 1.
    /// </summary>
    private double DecayFactor(DateTimeOffset now, DateTimeOffset at)
    {
        if (_decay is null || now <= at)
            return 1.0;

        return _decay.Weight(now, at);
    }

    /// <summary>
    /// Bounded signed saturation of a decayed reward mass: <c>sign(x)(1 - 2^-|x|)</c>, in
    /// <c>[-1, 1]</c>. Monotone, odd, zero at zero, and it keeps the relative order of masses
    /// without a per-query max dividing the decay out.
    /// </summary>
    private static double Saturate(double mass)
    {
        if (mass == 0)
            return 0;

        double magnitude = 1.0 - Math.Pow(2.0, -Math.Abs(mass));
        return mass < 0 ? -magnitude : magnitude;
    }

    private void RequireNonDecaying(string member)
    {
        if (_decay is null)
            return;

        throw new InvalidOperationException(
            $"A decaying QueryFeedbackHistory needs the evaluation instant: call {member} with a DateTimeOffset now.");
    }

    /// <summary>
    /// How often the most-chosen document was chosen under one query — the denominator that
    /// turns a raw count into a strength in <c>[0, 1]</c>. Zero counts as one.
    /// </summary>
    /// <remarks>
    /// Written as a loop rather than <c>DocumentWeights.Values.Max()</c>, which is what this
    /// replaced. <c>Values</c> hands back a <c>Dictionary&lt;int&gt;.ValueCollection</c> whose
    /// enumerator is a struct; reaching it through <c>IEnumerable&lt;int&gt;</c> to satisfy the
    /// LINQ overload boxes that struct — about 40-54 B of allocation, once per recorded query,
    /// per search. On a history of 200 recorded queries that is ~10 KB of a ~13 KB lookup, and
    /// the pattern sits inside the loop <c>GetFuzzyAssociationScores</c> walks. Measured:
    /// 752 B/call at one association, 8712 at two hundred — the growth is per association, not
    /// per document, which is how it identified this line and not the dictionary.
    /// </remarks>
    private static double MaxWeightOf(Dictionary<string, double> documentWeights)
    {
        double max = 0;

        // The Dictionary's own enumerator is a struct: no boxing, nothing to collect.
        foreach (var pair in documentWeights)
        {
            if (pair.Value > max)
                max = pair.Value;
        }

        return max > 0 ? max : 1;
    }

    private static string NormalizeQuery(string query) => query.Trim().ToLowerInvariant();

    private sealed class QueryAssociation
    {
        /// <param name="query">The recorded query, already normalized.</param>
        /// <param name="documentWeights">Document id to accumulated reward under this query.</param>
        /// <param name="tokenizer">
        /// The history's own tokenizer, held so the terms are computed once here rather than on
        /// every search: <c>GetFuzzyAssociations</c> walks every recorded query, so
        /// tokenizing inside that loop would make each search cost one tokenization per query ever
        /// recorded.
        /// </param>
        /// <param name="documentInstants">
        /// Last-update instant of each document pair in a decaying history; null in the
        /// non-decaying mode.
        /// </param>
        public QueryAssociation(
            string query,
            Dictionary<string, double> documentWeights,
            ITokenizer tokenizer,
            Dictionary<string, DateTimeOffset>? documentInstants = null)
        {
            Query = query;
            DocumentWeights = documentWeights;
            DocumentInstants = documentInstants;
            Tokens = new HashSet<string>(tokenizer.Tokenize(query), StringComparer.Ordinal);
        }

        public string Query { get; }

        public Dictionary<string, double> DocumentWeights { get; }

        /// <summary>Last-update instant per document id in the decaying mode; null otherwise.</summary>
        public Dictionary<string, DateTimeOffset>? DocumentInstants { get; }

        /// <summary>
        /// The query's terms, computed once at construction. The tokenizer belongs to the history
        /// and cannot change, so these cannot go stale.
        /// </summary>
        public HashSet<string> Tokens { get; }
    }
}
