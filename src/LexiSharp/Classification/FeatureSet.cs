using System.Buffers;
using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Classification;

/// <summary>
/// What a feature set knows about one feature: it is present, it is known to be absent, or the
/// source could not determine it. A binary question answers no for both absent and unknown; the
/// state is what lets a source route an unknown item deliberately instead of silently.
/// </summary>
public enum FeatureState
{
    /// <summary>The feature is known not to apply.</summary>
    Absent,

    /// <summary>The feature applies.</summary>
    Present,

    /// <summary>The source could not determine whether the feature applies.</summary>
    Unknown,
}

/// <summary>
/// What a feature's value means: a binary presence, a term count, or a numeric measurement.
/// </summary>
/// <remarks>
/// The distinction is what lets a linear model apply sublinear TF-IDF to a count and a z-score to a
/// measurement without applying either to the other. A feature with no value is
/// <see cref="Binary"/>.
/// </remarks>
public enum FeatureKind
{
    /// <summary>The feature is present or absent; its value is 1 when present.</summary>
    Binary,

    /// <summary>The feature carries a count — a term frequency, typically.</summary>
    Count,

    /// <summary>The feature carries a numeric measurement.</summary>
    Numeric,
}

/// <summary>
/// The features of one item, as a question sees them: a set of names, no domain.
/// </summary>
/// <remarks>
/// A feature is an opaque, non-empty string. What it means — a term, a time bucket, a transition,
/// a process name, the fact that an item is generic or excluded — is decided entirely by the
/// <see cref="IFeatureSource{TItem}"/> that produced it. The classifier only asks whether a name
/// is present, and, when the name carries one, what its numeric value is.
/// </remarks>
public interface IFeatureSet
{
    /// <summary>Whether the set contains <paramref name="feature"/>.</summary>
    /// <param name="feature">The feature name to test.</param>
    /// <returns><c>true</c> when the feature is present.</returns>
    bool Contains(string feature);

    /// <summary>
    /// The numeric value attached to <paramref name="feature"/>, or null when the feature is
    /// absent or carries no value. A <see cref="double.NaN"/> value is treated as missing by the
    /// threshold question, but a numeric key with NaN is still present for a presence question:
    /// report the feature as <see cref="FeatureState.Unknown"/> instead of encoding it as NaN.
    /// </summary>
    /// <param name="feature">The feature name to read.</param>
    /// <returns>The value, or null.</returns>
    double? NumericValue(string feature);

    /// <summary>The feature names in the set. Order is not part of the contract.</summary>
    IReadOnlyCollection<string> Features { get; }

    /// <summary>
    /// What the set knows about <paramref name="feature"/>. <see cref="FeatureState.Present"/>
    /// implies <see cref="Contains"/>; <see cref="FeatureState.Unknown"/> does not.
    /// </summary>
    /// <param name="feature">The feature name to inspect.</param>
    /// <returns>The state of the feature.</returns>
    FeatureState State(string feature);

    /// <summary>The features the source could not determine, in no particular order.</summary>
    IReadOnlyCollection<string> UnknownFeatures { get; }

    /// <summary>What the feature's value means. An absent or unknown feature is <see cref="FeatureKind.Binary"/>.</summary>
    /// <param name="feature">The feature name to inspect.</param>
    /// <returns>The feature's kind.</returns>
    FeatureKind Kind(string feature);
}

/// <summary>
/// The default <see cref="IFeatureSet"/>: a set of names with ordinal comparison, optionally with
/// a numeric value attached to some of them.
/// </summary>
/// <remarks>
/// Small sets — a text document's terms, typically — are stored as a deduplicated array and tested
/// with a linear scan; that is cheaper than a <see cref="HashSet{T}"/> for the sizes a document
/// produces, and it is what keeps the per-document allocation down in a tree build. A set above
/// <see cref="SmallSetThreshold"/> switches to a hash set, where the linear scan would stop paying.
/// </remarks>
public sealed class FeatureSet : IFeatureSet
{
    private const int SmallSetThreshold = 64;

    internal const int SmallSetCapacity = SmallSetThreshold;

    private const byte BinaryKind = 0;
    private const byte CountKind = 1;
    private const byte NumericKind = 2;

    private readonly string[]? _small;
    private readonly HashSet<string>? _large;
    private readonly Dictionary<string, double>? _numeric;
    private readonly Dictionary<string, double>? _counts;
    private readonly HashSet<string>? _unknown;

    // Small sets keep their Count/Numeric values aligned with the names instead of building two
    // string-keyed dictionaries for a handful of features. Binary-only sets leave both null.
    private readonly byte[]? _smallKinds;
    private readonly double[]? _smallValues;

    private FeatureSet(
        string[]? small,
        HashSet<string>? large,
        Dictionary<string, double>? numeric,
        Dictionary<string, double>? counts,
        HashSet<string>? unknown,
        byte[]? smallKinds = null,
        double[]? smallValues = null)
    {
        _small = small;
        _large = large;
        _numeric = numeric;
        _counts = counts;
        _unknown = unknown;
        _smallKinds = smallKinds;
        _smallValues = smallValues;
    }

    /// <summary>
    /// Creates a count-only set from a dictionary whose keys are already unique, non-empty terms.
    /// Internal because it takes ownership of <paramref name="counts"/> and skips the public
    /// constructor's copy-and-merge pass.
    /// </summary>
    internal static FeatureSet FromCounts(Dictionary<string, double> counts)
    {
        if (counts.Count <= SmallSetThreshold)
        {
            var names = new string[counts.Count];
            var values = new double[counts.Count];
            var kinds = new byte[counts.Count];
            int i = 0;

            foreach (var pair in counts)
            {
                names[i] = pair.Key;
                values[i] = pair.Value;
                kinds[i] = CountKind;
                i++;
            }

            return new FeatureSet(names, large: null, numeric: null, counts: null, unknown: null, kinds, values);
        }

        var manyNames = new string[counts.Count];
        int at = 0;

        foreach (string key in counts.Keys)
            manyNames[at++] = key;

        return new FeatureSet(
            small: null,
            large: new HashSet<string>(manyNames, StringComparer.Ordinal),
            numeric: null,
            counts,
            unknown: null);
    }

    /// <summary>
    /// Creates a small count-only set from arrays a trusted producer has already deduplicated and
    /// validated. Internal so callers cannot skip the public checks.
    /// </summary>
    internal static FeatureSet FromSmallCounts(string[] distinctNames, double[] counts)
    {
        var kinds = new byte[distinctNames.Length];
        Array.Fill(kinds, CountKind);
        return new FeatureSet(
            distinctNames, large: null, numeric: null, counts: null, unknown: null, kinds, counts);
    }

    /// <summary>
    /// Creates a binary set from names a trusted producer has already deduplicated and validated
    /// (the tokenizer's normalized terms). Internal so callers cannot skip the public checks.
    /// </summary>
    internal static FeatureSet FromDistinctNames(string[] names)
    {
        if (names.Length <= SmallSetThreshold)
            return new FeatureSet(names, large: null, numeric: null, counts: null, unknown: null);

        return new FeatureSet(
            small: null,
            large: new HashSet<string>(names, StringComparer.Ordinal),
            numeric: null,
            counts: null,
            unknown: null);
    }

    /// <summary>Creates a binary set from a trusted producer's already-distinct hash set.</summary>
    internal static FeatureSet FromNamesSet(HashSet<string> names) =>
        new(small: null, large: names, numeric: null, counts: null, unknown: null);

    /// <summary>Creates a binary feature set from names; duplicates collapse.</summary>
    /// <param name="features">The feature names. Each must be non-empty.</param>
    public FeatureSet(IEnumerable<string> features)
        : this(features, numericValues: null, unknownFeatures: null, countValues: null)
    {
    }

    /// <summary>
    /// Creates a feature set from names and, optionally, the numeric value of some of them. A
    /// numeric key is a feature too: it is added to the set even when it is absent from
    /// <paramref name="features"/>.
    /// </summary>
    /// <param name="features">The binary feature names. Each must be non-empty.</param>
    /// <param name="numericValues">The numeric values, keyed by feature name; null for a binary set.</param>
    public FeatureSet(
        IEnumerable<string> features,
        IReadOnlyDictionary<string, double>? numericValues)
        : this(features, numericValues, unknownFeatures: null, countValues: null)
    {
    }

    /// <summary>
    /// Creates a feature set from names, numeric values and the features the source could not
    /// determine. A feature cannot be both present and unknown.
    /// </summary>
    /// <param name="features">The present feature names. Each must be non-empty.</param>
    /// <param name="numericValues">The numeric values, keyed by feature name; null for a binary set.</param>
    /// <param name="unknownFeatures">The features whose state is unknown; null when every feature is decided.</param>
    public FeatureSet(
        IEnumerable<string> features,
        IReadOnlyDictionary<string, double>? numericValues,
        IEnumerable<string>? unknownFeatures)
        : this(features, numericValues, unknownFeatures, countValues: null)
    {
    }

    /// <summary>
    /// Creates a feature set from names, numeric values, counts and the features the source could
    /// not determine. A feature cannot be both present and unknown, nor both numeric and a count.
    /// </summary>
    /// <param name="features">The present feature names. Each must be non-empty.</param>
    /// <param name="numericValues">The numeric values, keyed by feature name; null for none.</param>
    /// <param name="unknownFeatures">The features whose state is unknown; null when every feature is decided.</param>
    /// <param name="countValues">The term counts, keyed by feature name; null for none.</param>
    public FeatureSet(
        IEnumerable<string> features,
        IReadOnlyDictionary<string, double>? numericValues,
        IEnumerable<string>? unknownFeatures,
        IReadOnlyDictionary<string, double>? countValues)
    {
        ArgumentNullException.ThrowIfNull(features);
        ValidateKinds(numericValues, countValues);

        IReadOnlyList<string> buffer = features as IReadOnlyList<string> ?? features.ToList();
        var (small, large, numeric, counts, smallKinds, smallValues) =
            Build(buffer, numericValues, countValues);

        _small = small;
        _large = large;
        _numeric = numeric;
        _counts = counts;
        _smallKinds = smallKinds;
        _smallValues = smallValues;
        _unknown = unknownFeatures is null ? null : BuildUnknown(unknownFeatures, small, large);
    }

    private static void ValidateKinds(
        IReadOnlyDictionary<string, double>? numericValues,
        IReadOnlyDictionary<string, double>? countValues)
    {
        if (numericValues is null || countValues is null)
            return;

        foreach (string feature in countValues.Keys)
        {
            if (numericValues.ContainsKey(feature))
                throw new ArgumentException("A feature cannot be both numeric and a count.", nameof(countValues));
        }
    }

    private static (
        string[]? Small,
        HashSet<string>? Large,
        Dictionary<string, double>? Numeric,
        Dictionary<string, double>? Counts,
        byte[]? SmallKinds,
        double[]? SmallValues) Build(
        IReadOnlyList<string> buffer,
        IReadOnlyDictionary<string, double>? numericValues,
        IReadOnlyDictionary<string, double>? countValues)
    {
        int extra = (numericValues?.Count ?? 0) + (countValues?.Count ?? 0);

        if (extra == 0)
        {
            var (smallOnly, largeOnly) = BuildNames(buffer, "features");
            return (smallOnly, largeOnly, null, null, null, null);
        }

        var combined = new string[buffer.Count + extra];
        int count = 0;

        foreach (string feature in buffer)
            combined[count++] = feature;

        if (numericValues is not null)
        {
            foreach (string feature in numericValues.Keys)
                combined[count++] = feature;
        }

        if (countValues is not null)
        {
            foreach (string feature in countValues.Keys)
                combined[count++] = feature;
        }

        var (names, set) = BuildNames(combined, "features");

        if (names is null)
            return (null, set, Copy(numericValues), Copy(countValues), null, null);

        var kinds = new byte[names.Length];
        var values = new double[names.Length];

        if (numericValues is not null)
        {
            foreach (var pair in numericValues)
            {
                int index = Array.IndexOf(names, pair.Key);
                if (index >= 0)
                {
                    kinds[index] = NumericKind;
                    values[index] = pair.Value;
                }
            }
        }

        if (countValues is not null)
        {
            foreach (var pair in countValues)
            {
                int index = Array.IndexOf(names, pair.Key);
                if (index >= 0)
                {
                    kinds[index] = CountKind;
                    values[index] = pair.Value;
                }
            }
        }

        return (names, null, null, null, kinds, values);
    }

    private static Dictionary<string, double>? Copy(IReadOnlyDictionary<string, double>? values)
    {
        if (values is null)
            return null;

        var copy = new Dictionary<string, double>(values.Count, StringComparer.Ordinal);

        foreach (var pair in values)
            copy[pair.Key] = pair.Value;

        return copy;
    }

    private static HashSet<string>? BuildUnknown(
        IEnumerable<string> unknownFeatures,
        string[]? small,
        HashSet<string>? large)
    {
        var unknown = new HashSet<string>(StringComparer.Ordinal);

        foreach (string feature in unknownFeatures)
        {
            if (string.IsNullOrEmpty(feature))
                throw new ArgumentException("Feature names must be non-empty strings.", nameof(unknownFeatures));

            bool present = large is not null
                ? large.Contains(feature)
                : small is not null && ContainsIn(small, feature);

            if (present)
                throw new ArgumentException("A feature cannot be both present and unknown.", nameof(unknownFeatures));

            unknown.Add(feature);
        }

        return unknown.Count == 0 ? null : unknown;
    }

    private static bool ContainsIn(string[] names, string feature)
    {
        for (int i = 0; i < names.Length; i++)
        {
            if (string.Equals(names[i], feature, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static int IndexOf(string[] names, string feature)
    {
        for (int i = 0; i < names.Length; i++)
        {
            if (string.Equals(names[i], feature, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    /// <summary>An empty feature set.</summary>
    public static FeatureSet Empty { get; } = new(Array.Empty<string>());

    /// <inheritdoc />
    public IReadOnlyCollection<string> Features => _large is not null ? _large : _small!;

    /// <inheritdoc />
    public bool Contains(string feature)
    {
        ArgumentNullException.ThrowIfNull(feature);

        if (_large is not null)
            return _large.Contains(feature);

        return ContainsIn(_small!, feature);
    }

    /// <summary>
    /// Reads both the value and the kind in one probe. Internal for hot classification loops that
    /// would otherwise scan a small set twice (once for Kind, once for NumericValue).
    /// </summary>
    internal double? GetValue(string feature, out FeatureKind kind)
    {
        ArgumentNullException.ThrowIfNull(feature);

        if (_small is not null)
        {
            if (_smallKinds is not { } kinds)
            {
                kind = FeatureKind.Binary;
                return null;
            }

            int index = IndexOf(_small, feature);
            if (index < 0)
            {
                kind = FeatureKind.Binary;
                return null;
            }

            kind = kinds[index] switch
            {
                CountKind => FeatureKind.Count,
                NumericKind => FeatureKind.Numeric,
                _ => FeatureKind.Binary,
            };

            return kind == FeatureKind.Binary ? null : _smallValues![index];
        }

        if (_counts is not null && _counts.TryGetValue(feature, out double count))
        {
            kind = FeatureKind.Count;
            return count;
        }

        if (_numeric is not null && _numeric.TryGetValue(feature, out double value))
        {
            kind = FeatureKind.Numeric;
            return value;
        }

        kind = FeatureKind.Binary;
        return null;
    }

    /// <inheritdoc />
    public double? NumericValue(string feature)
    {
        ArgumentNullException.ThrowIfNull(feature);

        if (_small is not null)
        {
            if (_smallKinds is not { } kinds)
                return null;

            int index = IndexOf(_small, feature);
            return index >= 0 && kinds[index] != BinaryKind ? _smallValues![index] : null;
        }

        if (_counts is not null && _counts.TryGetValue(feature, out double count))
            return count;

        return _numeric is not null && _numeric.TryGetValue(feature, out double value) ? value : null;
    }

    /// <inheritdoc />
    public FeatureKind Kind(string feature)
    {
        ArgumentNullException.ThrowIfNull(feature);

        if (_small is not null)
        {
            if (_smallKinds is not { } kinds)
                return FeatureKind.Binary;

            int index = IndexOf(_small, feature);
            if (index < 0)
                return FeatureKind.Binary;

            return kinds[index] switch
            {
                CountKind => FeatureKind.Count,
                NumericKind => FeatureKind.Numeric,
                _ => FeatureKind.Binary,
            };
        }

        if (_counts is not null && _counts.ContainsKey(feature))
            return FeatureKind.Count;

        return _numeric is not null && _numeric.ContainsKey(feature)
            ? FeatureKind.Numeric
            : FeatureKind.Binary;
    }

    /// <inheritdoc />
    public FeatureState State(string feature)
    {
        ArgumentNullException.ThrowIfNull(feature);

        if (Contains(feature))
            return FeatureState.Present;

        return _unknown is not null && _unknown.Contains(feature)
            ? FeatureState.Unknown
            : FeatureState.Absent;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> UnknownFeatures =>
        _unknown is not null ? (IReadOnlyCollection<string>)_unknown : Array.Empty<string>();

    private static (string[]? Small, HashSet<string>? Large) BuildNames(
        IReadOnlyList<string> names,
        string paramName)
    {
        if (names.Count <= SmallSetThreshold)
        {
            var small = new string[names.Count];
            int count = 0;

            foreach (string feature in names)
            {
                if (string.IsNullOrEmpty(feature))
                    throw new ArgumentException("Feature names must be non-empty strings.", paramName);

                bool duplicate = false;

                for (int i = 0; i < count; i++)
                {
                    if (string.Equals(small[i], feature, StringComparison.Ordinal))
                    {
                        duplicate = true;
                        break;
                    }
                }

                if (!duplicate)
                    small[count++] = feature;
            }

            return (count == small.Length ? small : small[..count], null);
        }

        var large = new HashSet<string>(names.Count, StringComparer.Ordinal);

        foreach (string feature in names)
        {
            if (string.IsNullOrEmpty(feature))
                throw new ArgumentException("Feature names must be non-empty strings.", paramName);

            large.Add(feature);
        }

        return (null, large);
    }
}

/// <summary>
/// Extracts the features of an item — the seam that keeps the question trees domain-agnostic.
/// </summary>
/// <remarks>
/// Implement this once per domain and compose it with <see cref="CompositeFeatureSource{TItem}"/>
/// when several dimensions have to count together. Every dimension is expressed the same way: a
/// name the caller chose, with an optional numeric value. A time is a bucket name or a number, a
/// transition is a pair name, a process is an identifier, and a derived flag is simply another
/// name.
/// </remarks>
/// <typeparam name="TItem">The item type the classifier or divider is built over.</typeparam>
public interface IFeatureSource<in TItem>
{
    /// <summary>Returns the features of one item.</summary>
    /// <param name="item">The item to reduce.</param>
    /// <returns>The item's features.</returns>
    IFeatureSet FeaturesOf(TItem item);
}

/// <summary>
/// The text feature space: the normalized terms of <see cref="SearchDocument.Text"/>.
/// </summary>
/// <remarks>
/// This is the default source behind the non-generic <see cref="DecisionTreeClassifier"/> and
/// <see cref="CorpusDivider"/>. Use it directly when text is one dimension among several and the
/// other dimensions come from another source.
/// </remarks>
public sealed class TextFeatureSource : IFeatureSource<SearchDocument>
{
    /// <summary>
    /// Slots in the bounded canonical-string cache below. A power of two so the hash masks directly.
    /// </summary>
    private const int FeatureNameCacheSize = 4096;

    private const int FeatureNameCacheMask = FeatureNameCacheSize - 1;

    /// <summary>
    /// Longest normalized term the cache will retain. Normal terms are short; this caps the worst-case
    /// retained characters to 4096 × 64, so the cache is bounded in both slots and bytes.
    /// </summary>
    private const int FeatureNameMaxLength = 64;

    private readonly ITokenizer _tokenizer;
    private readonly bool _emitTermFrequency;
    private readonly int _maxNgram;

    /// <summary>
    /// Direct-mapped, lock-free canonical strings for normalized terms. A hit lets a span token become
    /// a feature name without allocating a string; the slot stores an immutable string, so concurrent
    /// readers see either the old or the new canonical spelling and both compare equal by value. The
    /// cache never grows and a longer-than-<see cref="FeatureNameMaxLength"/> term bypasses it.
    /// </summary>
    private readonly string?[] _featureNames = new string?[FeatureNameCacheSize];

    /// <param name="tokenizer">Tokenizer used to reduce text to terms (default: <see cref="Tokenizer.Default"/>).</param>
    /// <param name="emitTermFrequency">
    /// When true, each term carries its count as a <see cref="FeatureKind.Count"/> feature, so a
    /// linear model can apply sublinear TF-IDF. When false, terms are binary.
    /// </param>
    /// <param name="maxNgram">
    /// Longest n-gram emitted, in addition to every shorter one. <c>1</c> — the default — emits
    /// unigrams only. An n-gram feature is named <c>n:term term</c>, so a bigram cannot collide
    /// with a unigram that happens to contain a space (tokens never do).
    /// </param>
    public TextFeatureSource(
        ITokenizer? tokenizer = null,
        bool emitTermFrequency = false,
        int maxNgram = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxNgram);

        _tokenizer = tokenizer ?? Tokenizer.Default;
        _emitTermFrequency = emitTermFrequency;
        _maxNgram = maxNgram;
    }

    /// <inheritdoc />
    public IFeatureSet FeaturesOf(SearchDocument item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (_maxNgram == 1 &&
            _tokenizer is ISpanTokenizer spanTokenizer &&
            !string.IsNullOrEmpty(item.Text))
        {
            FeatureSet? spanFeatures = _emitTermFrequency
                ? TryCountFeaturesFromSpans(item.Text, spanTokenizer)
                : TryFeaturesFromSpans(item.Text, spanTokenizer);

            if (spanFeatures is not null)
                return spanFeatures;
        }

        IReadOnlyList<string> terms = _tokenizer.Tokenize(item.Text);

        if (!_emitTermFrequency)
            return new FeatureSet(_maxNgram == 1 ? terms : Ngrams(terms));

        List<string>? features = _maxNgram == 1 ? null : Ngrams(terms);
        var counts = new Dictionary<string, double>(terms.Count, StringComparer.Ordinal);

        if (features is null)
        {
            foreach (string term in terms)
                counts[term] = counts.TryGetValue(term, out double count) ? count + 1 : 1;
        }
        else
        {
            foreach (string feature in features)
                counts[feature] = counts.TryGetValue(feature, out double count) ? count + 1 : 1;
        }

        return FeatureSet.FromCounts(counts);
    }

    /// <summary>
    /// Builds the binary feature set from the tokenizer's normalized terms without materializing
    /// one string per token occurrence: slices of the source compare as spans, and only a term's
    /// first occurrence is materialized. Declines on a long token stream (the small-set linear
    /// dedupe is not for that shape) or when the tokenizer's analysis cannot serve the span path;
    /// the caller then falls back to the general string path.
    /// </summary>
    private string InternTerm(ReadOnlySpan<char> span)
    {
        if (span.Length > FeatureNameMaxLength)
            return span.ToString();

        int slot = string.GetHashCode(span, StringComparison.Ordinal) & FeatureNameCacheMask;
        string? cached = _featureNames[slot];

        if (cached is not null && cached.AsSpan().SequenceEqual(span))
            return cached;

        string created = span.ToString();
        _featureNames[slot] = created;

        return created;
    }

    private string InternTerm(string term)
    {
        if (term.Length > FeatureNameMaxLength)
            return term;

        int slot = string.GetHashCode(term.AsSpan(), StringComparison.Ordinal) & FeatureNameCacheMask;
        string? cached = _featureNames[slot];

        if (cached is not null && string.Equals(cached, term, StringComparison.Ordinal))
            return cached;

        _featureNames[slot] = term;

        return term;
    }

    private FeatureSet? TryFeaturesFromSpans(string text, ISpanTokenizer tokenizer)
    {
        var buffer = ArrayPool<NormalizedTerm>.Shared.Rent(text.Length);
        int written = 0;

        try
        {
            int count = tokenizer.TokenizeNormalized(text.AsSpan(), buffer);

            if (count < 0)
            {
                written = text.Length;
                return null;
            }

            written = count;

            if (count > FeatureSet.SmallSetCapacity)
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                var setLookup = set.GetAlternateLookup<ReadOnlySpan<char>>();

                for (int i = 0; i < count; i++)
                {
                    var term = buffer[i];
                    ReadOnlySpan<char> span = term.View(text.AsSpan());
                    if (setLookup.Contains(span))
                        continue;

                    set.Add(term.Materialized is { } materialized
                        ? InternTerm(materialized)
                        : InternTerm(span));
                }

                return FeatureSet.FromNamesSet(set);
            }

            var names = new string[count];
            int unique = 0;

            for (int i = 0; i < count; i++)
            {
                var term = buffer[i];
                ReadOnlySpan<char> span = term.View(text.AsSpan());
                bool duplicate = false;

                for (int j = 0; j < unique; j++)
                {
                    if (names[j].AsSpan().SequenceEqual(span))
                    {
                        duplicate = true;
                        break;
                    }
                }

                if (!duplicate)
                    names[unique++] = term.Materialized is { } materialized
                        ? InternTerm(materialized)
                        : InternTerm(span);
            }

            return unique == count
                ? FeatureSet.FromDistinctNames(names)
                : FeatureSet.FromDistinctNames(names[..unique]);
        }
        finally
        {
            buffer.AsSpan(0, written).Clear();
            ArrayPool<NormalizedTerm>.Shared.Return(buffer);
        }
    }

    /// <summary>The count counterpart of <see cref="TryFeaturesFromSpans"/>.</summary>
    private FeatureSet? TryCountFeaturesFromSpans(string text, ISpanTokenizer tokenizer)
    {
        var buffer = ArrayPool<NormalizedTerm>.Shared.Rent(text.Length);
        int written = 0;

        try
        {
            int count = tokenizer.TokenizeNormalized(text.AsSpan(), buffer);

            if (count < 0)
            {
                written = text.Length;
                return null;
            }

            written = count;

            if (count > FeatureSet.SmallSetCapacity)
            {
                var largeCounts = new Dictionary<string, double>(StringComparer.Ordinal);

                for (int i = 0; i < count; i++)
                {
                    var term = buffer[i];
                    string canonical = term.Materialized is { } materialized
                        ? InternTerm(materialized)
                        : InternTerm(term.View(text.AsSpan()));
                    largeCounts[canonical] = largeCounts.TryGetValue(canonical, out double prior) ? prior + 1 : 1;
                }

                return FeatureSet.FromCounts(largeCounts);
            }

            var names = new string[count];
            var counts = new double[count];
            int unique = 0;

            for (int i = 0; i < count; i++)
            {
                var term = buffer[i];
                ReadOnlySpan<char> span = term.View(text.AsSpan());
                int found = -1;

                for (int j = 0; j < unique; j++)
                {
                    if (names[j].AsSpan().SequenceEqual(span))
                    {
                        found = j;
                        break;
                    }
                }

                if (found < 0)
                {
                    names[unique] = term.Materialized is { } materialized
                        ? InternTerm(materialized)
                        : InternTerm(span);
                    counts[unique] = 1;
                    unique++;
                }
                else
                {
                    counts[found]++;
                }
            }

            if (unique != count)
            {
                names = names[..unique];
                counts = counts[..unique];
            }

            return FeatureSet.FromSmallCounts(names, counts);
        }
        finally
        {
            buffer.AsSpan(0, written).Clear();
            ArrayPool<NormalizedTerm>.Shared.Return(buffer);
        }
    }

    private List<string> Ngrams(IReadOnlyList<string> terms)
    {
        var features = new List<string>(terms.Count);

        for (int size = 1; size <= _maxNgram; size++)
        {
            for (int start = 0; start + size <= terms.Count; start++)
            {
                features.Add(size == 1
                    ? terms[start]
                    : size + ":" + string.Join(" ", terms.Skip(start).Take(size)));
            }
        }

        return features;
    }
}

/// <summary>
/// Combines several feature sources by union: an item carries every feature any source reports.
/// </summary>
/// <remarks>
/// The composition point for multi-dimensional models — text plus derived flags, text plus
/// bucketed time, several independent encodings of the same event. A source cannot remove a
/// feature another source added; if two dimensions collide on a name, they are the same feature
/// and the later source's numeric value wins.
/// </remarks>
/// <typeparam name="TItem">The item type the sources read.</typeparam>
public sealed class CompositeFeatureSource<TItem> : IFeatureSource<TItem>
{
    private readonly IReadOnlyList<IFeatureSource<TItem>> _sources;

    /// <summary>Creates a source that unions the features of <paramref name="sources"/>.</summary>
    /// <param name="sources">At least one feature source.</param>
    public CompositeFeatureSource(params IFeatureSource<TItem>[] sources)
    {
        ArgumentNullException.ThrowIfNull(sources);

        if (sources.Length == 0)
            throw new ArgumentException("At least one feature source is required.", nameof(sources));

        foreach (var source in sources)
            ArgumentNullException.ThrowIfNull(source);

        // Copied so a caller mutating the array it passed cannot change the model's feature space.
        _sources = [.. sources];
    }

    /// <inheritdoc />
    public IFeatureSet FeaturesOf(TItem item)
    {
        var union = new HashSet<string>(StringComparer.Ordinal);
        var unknown = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, double>? numeric = null;
        Dictionary<string, double>? counts = null;

        foreach (var source in _sources)
        {
            IFeatureSet features = source.FeaturesOf(item);

            foreach (string feature in features.Features)
            {
                union.Add(feature);

                FeatureKind kind = features.Kind(feature);

                if (kind == FeatureKind.Numeric && features.NumericValue(feature) is { } value)
                {
                    numeric ??= new Dictionary<string, double>(StringComparer.Ordinal);
                    numeric[feature] = value;
                }
                else if (kind == FeatureKind.Count && features.NumericValue(feature) is { } count)
                {
                    counts ??= new Dictionary<string, double>(StringComparer.Ordinal);
                    counts[feature] = count;
                }
            }

            foreach (string feature in features.UnknownFeatures)
                unknown.Add(feature);
        }

        // A source that knows the feature wins over one that could not decide it.
        foreach (string feature in union)
            unknown.Remove(feature);

        return new FeatureSet(union, numeric, unknown, counts);
    }
}

/// <summary>
/// Suppresses an inner feature source for the items a mask predicate selects, and reports the
/// mask's own features instead.
/// </summary>
/// <remarks>
/// This is the generic « excluded » / « generic » seam: the caller decides what the mask means,
/// the library only knows that when it is true the inner dimensions are not trusted and the mask
/// features are. It is not a filter over individual features — a masked item carries the mask
/// features and nothing from the inner source, so the tree learns a separate branch rather than
/// a split that mixes a generic item's text with its flag.
/// </remarks>
/// <typeparam name="TItem">The item type the sources read.</typeparam>
public sealed class MaskedFeatureSource<TItem> : IFeatureSource<TItem>
{
    private readonly IFeatureSource<TItem> _inner;
    private readonly Func<TItem, bool> _isMasked;
    private readonly string[] _maskFeatures;

    /// <summary>Creates a source that replaces the inner features with the mask's when masked.</summary>
    /// <param name="inner">The source whose features are suppressed.</param>
    /// <param name="isMasked">Returns true for an item whose inner features must not be used.</param>
    /// <param name="maskFeatures">The feature names reported for a masked item. Each must be non-empty.</param>
    public MaskedFeatureSource(
        IFeatureSource<TItem> inner,
        Func<TItem, bool> isMasked,
        params string[] maskFeatures)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(isMasked);
        ArgumentNullException.ThrowIfNull(maskFeatures);

        foreach (string feature in maskFeatures)
        {
            if (string.IsNullOrEmpty(feature))
                throw new ArgumentException("Feature names must be non-empty strings.", nameof(maskFeatures));
        }

        _inner = inner;
        _isMasked = isMasked;
        _maskFeatures = [.. maskFeatures];
    }

    /// <inheritdoc />
    public IFeatureSet FeaturesOf(TItem item) =>
        _isMasked(item) ? new FeatureSet(_maskFeatures) : _inner.FeaturesOf(item);
}

/// <summary>
/// Turns every unknown feature into an explicit binary indicator named <c>prefix + feature</c>, so
/// a model that only asks binary questions can learn the difference between "absent" and "I could
/// not tell".
/// </summary>
/// <remarks>
/// The models stay binary: the indicator is present when the inner source reported the feature as
/// unknown and absent otherwise. The caller owns the prefix, so it should be one no real feature
/// uses; a collision collapses the two into the same name.
/// </remarks>
/// <typeparam name="TItem">The item type the source reads.</typeparam>
public sealed class UnknownIndicatorSource<TItem> : IFeatureSource<TItem>
{
    private readonly IFeatureSource<TItem> _inner;
    private readonly string _prefix;

    /// <summary>Creates a source that reports unknown features as prefixed indicators.</summary>
    /// <param name="inner">The source whose unknown features are made explicit.</param>
    /// <param name="prefix">The non-empty prefix for the indicator names. Default: <c>unknown:</c>.</param>
    public UnknownIndicatorSource(IFeatureSource<TItem> inner, string prefix = "unknown:")
    {
        ArgumentNullException.ThrowIfNull(inner);

        if (string.IsNullOrEmpty(prefix))
            throw new ArgumentException("The prefix must be a non-empty string.", nameof(prefix));

        _inner = inner;
        _prefix = prefix;
    }

    /// <inheritdoc />
    public IFeatureSet FeaturesOf(TItem item)
    {
        IFeatureSet inner = _inner.FeaturesOf(item);

        if (inner.UnknownFeatures.Count == 0)
            return inner;

        var present = new List<string>(inner.Features.Count + inner.UnknownFeatures.Count);
        Dictionary<string, double>? numeric = null;
        Dictionary<string, double>? counts = null;

        foreach (string feature in inner.Features)
        {
            present.Add(feature);

            FeatureKind kind = inner.Kind(feature);

            if (kind == FeatureKind.Numeric && inner.NumericValue(feature) is { } value)
            {
                numeric ??= new Dictionary<string, double>(StringComparer.Ordinal);
                numeric[feature] = value;
            }
            else if (kind == FeatureKind.Count && inner.NumericValue(feature) is { } count)
            {
                counts ??= new Dictionary<string, double>(StringComparer.Ordinal);
                counts[feature] = count;
            }
        }

        foreach (string feature in inner.UnknownFeatures)
            present.Add(_prefix + feature);

        return new FeatureSet(present, numeric, unknownFeatures: null, countValues: counts);
    }
}

/// <summary>
/// A feature source built from a delegate, for the one-off projection that does not deserve a
/// class.
/// </summary>
/// <typeparam name="TItem">The item type the delegate reads.</typeparam>
public sealed class DelegateFeatureSource<TItem> : IFeatureSource<TItem>
{
    private readonly Func<TItem, IEnumerable<string>> _features;

    /// <summary>Creates a source from a projection.</summary>
    /// <param name="features">Returns the feature names of one item.</param>
    public DelegateFeatureSource(Func<TItem, IEnumerable<string>> features)
    {
        ArgumentNullException.ThrowIfNull(features);

        _features = features;
    }

    /// <inheritdoc />
    public IFeatureSet FeaturesOf(TItem item)
    {
        IEnumerable<string> features = _features(item);

        ArgumentNullException.ThrowIfNull(features);

        return new FeatureSet(features);
    }
}
