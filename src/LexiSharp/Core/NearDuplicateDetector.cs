using LexiSharp.Linguistics;

namespace LexiSharp.Core;

/// <summary>
/// Configuration for a <see cref="NearDuplicateDetector"/>.
/// </summary>
public sealed record MinHashOptions
{
    /// <summary>Number of hash functions in a signature. Default: <c>128</c>.</summary>
    public int HashCount { get; init; } = 128;

    /// <summary>Tokens per shingle. Default: <c>3</c>.</summary>
    public int ShingleSize { get; init; } = 3;

    /// <summary>
    /// Seed for the permutation coefficients, so a signature is reproducible. Default: <c>7</c>,
    /// the library-wide default seed.
    /// </summary>
    public int Seed { get; init; } = 7;

    /// <summary>
    /// Number of LSH bands. <see cref="BandCount"/> × <see cref="RowsPerBand"/> must equal
    /// <see cref="HashCount"/>. Default: <c>32</c>.
    /// </summary>
    public int BandCount { get; init; } = 32;

    /// <summary>Signature values per band. Default: <c>4</c> (32 × 4 = the default 128 hashes).</summary>
    public int RowsPerBand { get; init; } = 4;

    /// <summary>
    /// Tokenizer that turns a document into the token sequence its shingles are built from.
    /// Null uses <see cref="Tokenizer.Default"/>. Signatures are only comparable within one
    /// tokenizer's term space.
    /// </summary>
    public ITokenizer? Tokenizer { get; init; }
}

/// <summary>
/// A MinHash signature: one minimum per hash function over a document's shingle set. Two
/// signatures estimate the Jaccard similarity of their shingle sets by the fraction of equal
/// positions; the standard error of that estimate is about
/// <c>sqrt(J(1−J)/HashCount)</c>, so a 128-value signature reads a true 0.8 within roughly ±0.04.
/// </summary>
public sealed class MinHashSignature
{
    private readonly ulong[] _hashes;

    /// <summary>Creates a signature from its hash values, copied defensively.</summary>
    /// <param name="hashes">The per-function minima; must not be empty.</param>
    /// <exception cref="ArgumentNullException"><paramref name="hashes"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="hashes"/> is empty.</exception>
    public MinHashSignature(IReadOnlyList<ulong> hashes)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        if (hashes.Count == 0)
            throw new ArgumentException("A signature needs at least one hash value.", nameof(hashes));

        _hashes = hashes.ToArray();
    }

    /// <summary>The per-function minima, in hash-function order.</summary>
    public IReadOnlyList<ulong> Hashes => _hashes;

    /// <summary>
    /// Estimates the Jaccard similarity of the two underlying shingle sets as the fraction of
    /// signature positions that agree.
    /// </summary>
    /// <param name="other">A signature built with the same hash count.</param>
    /// <returns>The agreeing fraction, in [0, 1].</returns>
    /// <exception cref="ArgumentNullException"><paramref name="other"/> is null.</exception>
    /// <exception cref="ArgumentException">The signatures have different hash counts.</exception>
    public double EstimateJaccard(MinHashSignature other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (other._hashes.Length != _hashes.Length)
            throw new ArgumentException(
                $"Signature lengths differ ({_hashes.Length} vs {other._hashes.Length}); both must come from the same HashCount.",
                nameof(other));

        int agreeing = 0;
        for (int i = 0; i < _hashes.Length; i++)
        {
            if (_hashes[i] == other._hashes[i])
                agreeing++;
        }

        return (double)agreeing / _hashes.Length;
    }
}

/// <summary>A set of documents whose shingle sets are pairwise chained at or above a threshold.</summary>
/// <param name="DocumentIds">The group members' ids, in the order the documents were supplied.</param>
public sealed record NearDuplicateGroup(IReadOnlyList<string> DocumentIds);

/// <summary>
/// Finds near-duplicate documents with MinHash signatures over token shingles and LSH banding.
/// </summary>
/// <remarks>
/// <para>
/// Each document becomes a set of hashed token shingles (sequences of
/// <see cref="MinHashOptions.ShingleSize"/> consecutive tokens; a document shorter than one
/// shingle contributes its whole token sequence as a single shingle). The signature keeps the
/// minimum of every hash function over that set, which is what makes the agreeing fraction an
/// estimate of the Jaccard similarity. Bands of the signature generate candidate pairs; a pair
/// is only accepted when the <b>exact</b> Jaccard similarity of the two shingle sets reaches the
/// threshold, so the estimate accelerates the search without deciding it.
/// </para>
/// <para>
/// Grouping is transitive: if A matches B and B matches C, all three are one group even when A
/// and C do not match each other. That is the usual reading of a duplicate cluster, and it is
/// stated here because a long chain of small edits lands in one group. Documents with no tokens
/// have no shingles and no signature worth comparing; they never group, not even with each
/// other. Everything is deterministic for a given <see cref="MinHashOptions.Seed"/>: the
/// permutation coefficients come from a SplitMix64 generator seeded by it, not from
/// <see cref="Random"/>, so a signature does not change between runtimes.
/// </para>
/// </remarks>
public sealed class NearDuplicateDetector
{
    private readonly MinHashOptions _options;
    private readonly ITokenizer _tokenizer;
    private readonly ulong[] _multipliers;
    private readonly ulong[] _offsets;

    /// <summary>Creates a detector.</summary>
    /// <param name="options">Hash count, shingle size, seed and banding; null uses the defaults.</param>
    /// <exception cref="ArgumentException">
    /// The banding does not partition the signature (<see cref="MinHashOptions.BandCount"/> ×
    /// <see cref="MinHashOptions.RowsPerBand"/> ≠ <see cref="MinHashOptions.HashCount"/>).
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="MinHashOptions.HashCount"/>, <see cref="MinHashOptions.ShingleSize"/>,
    /// <see cref="MinHashOptions.BandCount"/> or <see cref="MinHashOptions.RowsPerBand"/> is below 1.
    /// </exception>
    public NearDuplicateDetector(MinHashOptions? options = null)
    {
        _options = options ?? new MinHashOptions();

        if (_options.HashCount < 1)
            throw new ArgumentOutOfRangeException(nameof(options), _options.HashCount, "HashCount must be at least 1.");
        if (_options.ShingleSize < 1)
            throw new ArgumentOutOfRangeException(nameof(options), _options.ShingleSize, "ShingleSize must be at least 1.");
        if (_options.BandCount < 1)
            throw new ArgumentOutOfRangeException(nameof(options), _options.BandCount, "BandCount must be at least 1.");
        if (_options.RowsPerBand < 1)
            throw new ArgumentOutOfRangeException(nameof(options), _options.RowsPerBand, "RowsPerBand must be at least 1.");
        if ((long)_options.BandCount * _options.RowsPerBand != _options.HashCount)
            throw new ArgumentException(
                $"BandCount × RowsPerBand ({_options.BandCount} × {_options.RowsPerBand}) must equal HashCount ({_options.HashCount}).",
                nameof(options));

        _tokenizer = _options.Tokenizer ?? Tokenizer.Default;

        _multipliers = new ulong[_options.HashCount];
        _offsets = new ulong[_options.HashCount];
        var generator = new SplitMix64(unchecked((ulong)_options.Seed));

        for (int i = 0; i < _multipliers.Length; i++)
        {
            _multipliers[i] = generator.Next() | 1UL;
            _offsets[i] = generator.Next();
        }
    }

    /// <summary>The configuration in effect.</summary>
    public MinHashOptions Options => _options;

    /// <summary>Computes the MinHash signature of one text.</summary>
    /// <param name="text">The text to sign.</param>
    /// <returns>The signature; a tokenless text signs to the all-maximum sentinel.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    public MinHashSignature ComputeSignature(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        return ComputeSignature(ShingleSet(_tokenizer.Tokenize(text)));
    }

    /// <summary>Computes the MinHash signature of one document's text.</summary>
    /// <param name="document">The document to sign.</param>
    /// <returns>The signature; a tokenless document signs to the all-maximum sentinel.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    public MinHashSignature ComputeSignature(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        return ComputeSignature(document.Text);
    }

    /// <summary>
    /// Groups documents whose exact shingle-set Jaccard similarity reaches
    /// <paramref name="threshold"/>, generating candidates by LSH banding and confirming each
    /// pair exactly.
    /// </summary>
    /// <param name="documents">The documents to compare; ids must be non-empty and unique.</param>
    /// <param name="threshold">Exact Jaccard similarity a pair must reach to group, in (0, 1]. Default: <c>0.8</c>.</param>
    /// <returns>Groups of at least two documents, in order of first appearance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="documents"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// A document is null, two documents share an id, or an id is null or empty.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="threshold"/> is outside (0, 1].</exception>
    public IReadOnlyList<NearDuplicateGroup> FindGroups(IEnumerable<SearchDocument> documents, double threshold = 0.8)
    {
        ArgumentNullException.ThrowIfNull(documents);

        if (double.IsNaN(threshold) || threshold <= 0 || threshold > 1)
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "Threshold must be in (0, 1].");

        List<SearchDocument> docs = documents.ToList();

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < docs.Count; i++)
        {
            SearchDocument document = docs[i]
                ?? throw new ArgumentException($"Document at index {i} is null.", nameof(documents));
            if (string.IsNullOrEmpty(document.Id))
                throw new ArgumentException($"Document at index {i} has a null or empty id.", nameof(documents));
            if (!seenIds.Add(document.Id))
                throw new ArgumentException($"Duplicate document id '{document.Id}'.", nameof(documents));
        }

        var shingleSets = new List<HashSet<ulong>>(docs.Count);
        var signatures = new List<ulong[]>(docs.Count);

        for (int i = 0; i < docs.Count; i++)
        {
            HashSet<ulong> set = ShingleSet(_tokenizer.Tokenize(docs[i].Text));
            shingleSets.Add(set);
            signatures.Add(ComputeSignature(set).Hashes.ToArray());
        }

        // Candidate pairs: documents sharing a whole band. Bands key on (band, folded values),
        // so documents land together only when every row of some band agrees.
        var buckets = new Dictionary<(int Band, ulong Key), List<int>>();
        for (int i = 0; i < docs.Count; i++)
        {
            if (shingleSets[i].Count == 0)
                continue;

            for (int band = 0; band < _options.BandCount; band++)
            {
                ulong key = 14695981039346656037UL;
                for (int row = 0; row < _options.RowsPerBand; row++)
                {
                    unchecked
                    {
                        key ^= signatures[i][(band * _options.RowsPerBand) + row];
                        key *= 1099511628211UL;
                    }
                }

                (int Band, ulong Key) bucketKey = (band, key);
                if (!buckets.TryGetValue(bucketKey, out List<int>? members))
                {
                    members = new List<int>();
                    buckets[bucketKey] = members;
                }

                members.Add(i);
            }
        }

        var candidates = new HashSet<(int First, int Second)>();
        foreach (List<int> members in buckets.Values)
        {
            for (int a = 0; a < members.Count; a++)
            {
                for (int b = a + 1; b < members.Count; b++)
                    candidates.Add((members[a], members[b]));
            }
        }

        int[] parent = new int[docs.Count];
        for (int i = 0; i < parent.Length; i++)
            parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        foreach ((int first, int second) in candidates.OrderBy(pair => pair.First).ThenBy(pair => pair.Second))
        {
            if (ExactJaccard(shingleSets[first], shingleSets[second]) >= threshold)
            {
                int rootFirst = Find(first);
                int rootSecond = Find(second);
                if (rootFirst != rootSecond)
                    parent[rootSecond] = rootFirst;
            }
        }

        var byRoot = new Dictionary<int, List<int>>();
        for (int i = 0; i < docs.Count; i++)
        {
            int root = Find(i);
            if (!byRoot.TryGetValue(root, out List<int>? members))
            {
                members = new List<int>();
                byRoot[root] = members;
            }

            members.Add(i);
        }

        var groups = new List<NearDuplicateGroup>();
        foreach (List<int> members in byRoot.Values.OrderBy(members => members[0]))
        {
            if (members.Count < 2)
                continue;

            var ids = new List<string>(members.Count);
            foreach (int member in members)
                ids.Add(docs[member].Id);

            groups.Add(new NearDuplicateGroup(ids));
        }

        return groups;
    }

    private MinHashSignature ComputeSignature(HashSet<ulong> shingleSet)
    {
        var hashes = new ulong[_options.HashCount];

        if (shingleSet.Count == 0)
        {
            hashes.AsSpan().Fill(ulong.MaxValue);
            return new MinHashSignature(hashes);
        }

        for (int i = 0; i < hashes.Length; i++)
        {
            ulong minimum = ulong.MaxValue;
            foreach (ulong shingle in shingleSet)
            {
                ulong value = Permute(i, shingle);
                if (value < minimum)
                    minimum = value;
            }

            hashes[i] = minimum;
        }

        return new MinHashSignature(hashes);
    }

    private ulong Permute(int index, ulong value)
    {
        unchecked
        {
            ulong mixed = (_multipliers[index] * value) + _offsets[index];
            mixed = (mixed ^ (mixed >> 30)) * 0xBF58476D1CE4E5B9UL;
            mixed = (mixed ^ (mixed >> 27)) * 0x94D049BB133111EBUL;
            return mixed ^ (mixed >> 31);
        }
    }

    private HashSet<ulong> ShingleSet(IReadOnlyList<string> tokens)
    {
        var set = new HashSet<ulong>();

        if (tokens.Count == 0)
            return set;

        if (tokens.Count < _options.ShingleSize)
        {
            set.Add(HashShingle(tokens, 0, tokens.Count));
            return set;
        }

        for (int i = 0; i + _options.ShingleSize <= tokens.Count; i++)
            set.Add(HashShingle(tokens, i, _options.ShingleSize));

        return set;
    }

    private static ulong HashShingle(IReadOnlyList<string> tokens, int start, int count)
    {
        ulong hash = 14695981039346656037UL;

        unchecked
        {
            for (int i = start; i < start + count; i++)
            {
                foreach (char ch in tokens[i])
                {
                    hash ^= ch;
                    hash *= 1099511628211UL;
                }

                hash ^= 0x1FUL;
                hash *= 1099511628211UL;
            }
        }

        return hash;
    }

    private static double ExactJaccard(HashSet<ulong> left, HashSet<ulong> right)
    {
        if (left.Count == 0 || right.Count == 0)
            return 0.0;

        HashSet<ulong> smaller = left.Count <= right.Count ? left : right;
        HashSet<ulong> larger = ReferenceEquals(smaller, left) ? right : left;

        int intersection = 0;
        foreach (ulong value in smaller)
        {
            if (larger.Contains(value))
                intersection++;
        }

        int union = left.Count + right.Count - intersection;
        return (double)intersection / union;
    }

    /// <summary>
    /// SplitMix64: a small deterministic generator for the permutation coefficients, chosen over
    /// <see cref="Random"/> so signatures are identical across runtimes for a given seed.
    /// </summary>
    private struct SplitMix64
    {
        private ulong _state;

        public SplitMix64(ulong seed) => _state = seed;

        public ulong Next()
        {
            unchecked
            {
                ulong z = (_state += 0x9E3779B97F4A7C15UL);
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }
    }
}
