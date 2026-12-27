using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Indexing;

/// <summary>
/// In-memory inverted index: for each term, the documents containing it and the
/// positions within each document. Exposes the corpus statistics required by scorers.
/// </summary>
/// <remarks>
/// Mutations (<c>Add</c>/<c>Remove</c>/<c>Clear</c>/...) are not thread-safe: apply them from a
/// single thread (or synchronize externally). Read-only queries hold no shared mutable state and
/// may run concurrently with one another.
/// </remarks>
public sealed class InMemoryTextIndex : ITextIndex, IUnorderedCandidateIndex, IVocabularyIndex, IVocabularyPrefixIndex, IVocabularyFuzzyIndex, IAccumulatingIndex, ISpanAccumulatingIndex, IFieldStatisticsIndex, ISpanPostingArrayIndex, ITermPositionMemoryIndex, IPhraseCandidateIndex
{
    private readonly ITokenizer _tokenizer;
    private readonly bool _storePositions;

    /// <summary>Document id → the document's ordinal. The one map ids are resolved through.</summary>
    private readonly Dictionary<string, int> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PostingList> _postings = new(StringComparer.Ordinal);

    /// <summary>
    /// The same terms in code-unit order, for a prefix range. The map answers an exact term; this
    /// set answers "every term with this prefix" without walking the map's arbitrary key order.
    /// </summary>
    /// <remarks>
    /// A prefix query is a range, and a range needs an ordered structure that supports insertion and
    /// removal between queries. Keeping a sorted array instead would make every prefix query after a
    /// write pay an O(V log V) sort — measured at about 50 ms for 200,000 terms — so the ordered view
    /// is maintained incrementally, at O(log V) per vocabulary change. It holds the same string
    /// instances the posting map owns, not copies.
    /// </remarks>
    private readonly SortedSet<string> _sortedTerms = new(StringComparer.Ordinal);

    /// <summary>
    /// The fuzzy trie, built on the first fuzzy atom and then kept current by add/remove.
    /// </summary>
    /// <remarks>
    /// The build was measured at about 0.11 s and 46 MiB allocated for 200,000 terms; a single fuzzy
    /// atom pays that once and every later atom is tens of microseconds. The trie is built under the
    /// same single-writer contract as the postings; a query never observes a half-built one.
    /// </remarks>
    private FuzzyTrie? _fuzzyTrie;

    private readonly object _fuzzyTrieLock = new();

    /// <summary>
    /// The largest vocabulary for which the fuzzy trie is built.
    /// </summary>
    /// <remarks>
    /// The trie holds a node per character, so its cost grows with the vocabulary and not with the
    /// number of matches. Measured at 200,000 terms: ~110 ms to build and 46 MiB allocated. Above this
    /// limit a trie that does not exist yet is not built and the resolver walks the vocabulary
    /// instead; the walk is slower per atom, but it is bounded and allocates almost nothing. A trie
    /// built below the limit keeps serving the terms added later. Internal so a test can lower the
    /// limit without building a quarter-million-term corpus.
    /// </remarks>
    /// <summary>
    /// The largest vocabulary for which the fuzzy trie is built. Exposed (and init-only) so a
    /// caller can lower it for testing or for a memory-constrained host without rebuilding the
    /// corpus; raising it above the measured limit is not recommended.
    /// </summary>
    public int FuzzyTrieTermLimit { get; init; } = 250_000;

    /// <summary>
    /// <see cref="_postings"/> seen through <see cref="ReadOnlySpan{T}"/>, so a query term that is
    /// its own normalized form is resolved without being materialized as a string first.
    /// </summary>
    private readonly Dictionary<string, PostingList>.AlternateLookup<ReadOnlySpan<char>> _spanPostings;

    private readonly Dictionary<string, IReadOnlyList<string>> _tokens = new(StringComparer.Ordinal);

    /// <summary>
    /// The corpus in slot order: <c>list[ordinal]</c> is the document living in that slot, or
    /// <c>null</c> when the slot is free. This is what <see cref="Documents"/> and the ordered
    /// candidate path walk, and what the term-at-a-time pass resolves an ordinal through.
    /// </summary>
    /// <remarks>
    /// A list rather than the dictionary's own value collection, because the scoring pass addresses
    /// documents by ordinal and one structure should answer both questions. Order is insertion
    /// order, which is the order the value collection already gave; the difference is that a freed
    /// slot is now reused deterministically rather than by the dictionary's hash-anchored
    /// free-slot scan, so enumeration does not depend on the id hashes.
    /// </remarks>
    private readonly List<SearchDocument?> _byOrdinal = [];
    private readonly Dictionary<string, Dictionary<string, int[]>> _positionCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _positionCacheOrder = new();
    private const int PositionCacheCapacity = 256;
    private readonly object _positionCacheLock = new();

    /// <summary>Slots freed by <see cref="Remove"/>, reused before the list grows.</summary>
    private readonly List<int> _freeOrdinals = [];

    /// <summary>
    /// Token count per document, indexed by ordinal. The single source of truth for document
    /// length: an array rather than a field on a per-document object because the term-at-a-time pass
    /// reads it once per posting entry, and a 4-byte-per-document read beats a dependent load
    /// through an object for the very reason the flat posting lists exist.
    /// </summary>
    private int[] _lengthsByOrdinal = [];

    /// <summary>
    /// Bumped by every corpus mutation. The derived per-term posting copies carry the epoch they
    /// were built from, so a stale copy is recognised and rebuilt rather than silently used.
    /// <para>
    /// <c>_epoch++</c> is deliberately non-atomic and the scoring pass reads this field plainly:
    /// that is sound only because the documented contract is one writer with no write overlapping a
    /// read. The memory model is not what protects this — the contract is — so if the single-writer
    /// assumption ever changes, the first casualty is this counter, not the volatile postings.
    /// </para>
    /// </summary>
    private int _epoch;

    /// <summary>
    /// Cached quantization of <see cref="_lengthsByOrdinal"/>, published with a volatile write for
    /// the same reason <see cref="PostingList.Flat"/> is: two concurrent readers can miss and both
    /// build. They build identical arrays from an unchanged <see cref="_lengthsByOrdinal"/> and the
    /// reference assignments are atomic, so the loser is wasted work — but the volatile keeps the
    /// array's contents visible to a reader that observed the publication, exactly as the flat
    /// posting copies' immutability does for them.
    /// </summary>
    private int[]? _quantizedLengthsByOrdinal;

    /// <summary>
    /// One term's inverted list, and the single string instance the whole index uses for that term.
    /// </summary>
    /// <remarks>
    /// The tokenizer allocates a fresh string for every token occurrence, so an index that stored
    /// what it was handed would hold one string object per token — 500k objects to represent 38
    /// distinct words on a 10k-document / 500k-token corpus. Keeping the first-seen instance in the
    /// posting list makes the corpus hold a vocabulary instead: measured 21.1 MB of token strings
    /// becomes 4.1 MB, and the whole index 58.9 MB becomes 40.9 MB.
    /// <para>
    /// It is free to maintain because this is the map the index already had to consult: resolving a
    /// term to its posting list is one lookup whether or not the shared instance is tracked, so the
    /// canonical form rides along instead of costing a second hash of every token.
    /// </para>
    /// </remarks>
    /// <summary>
    /// A trie over the vocabulary with a Levenshtein row per visited prefix. A subtree is pruned
    /// when every cell in its row is above the budget, because appending the same characters to both
    /// strings cannot lower the distance below the prefix's.
    /// </summary>
    /// <remarks>
    /// A removal clears the terminal flag and keeps the path, so re-adding the term is a walk and two
    /// writes. The path's nodes stay until a rebuild; that is the price of avoiding a map from term
    /// to node, and it is bounded by the vocabulary that was there when the trie was built.
    /// </remarks>
    private sealed class FuzzyTrie
    {
        private readonly TrieNode _root = new();

        public void Add(string term)
        {
            TrieNode node = _root;

            foreach (char c in term)
            {
                if (!node.Children.TryGetValue(c, out TrieNode? child))
                {
                    child = new TrieNode();
                    node.Children[c] = child;
                }

                node = child;
            }

            node.Terminal = true;
            node.Term = term;
        }

        public void Remove(string term)
        {
            TrieNode node = _root;

            foreach (char c in term)
            {
                if (!node.Children.TryGetValue(c, out TrieNode? child))
                    return;

                node = child;
            }

            node.Terminal = false;
        }

        public IReadOnlyList<FuzzyVocabularyMatch> Within(string term, int maxEdits)
        {
            var results = new List<FuzzyVocabularyMatch>();
            Span<int> initial = stackalloc int[term.Length + 1];

            for (int i = 0; i < initial.Length; i++)
                initial[i] = i;

            foreach (var (c, child) in _root.Children)
                Visit(c, child, initial, term, maxEdits, results);

            return results;
        }

        private static void Visit(
            char edge,
            TrieNode node,
            ReadOnlySpan<int> previous,
            string term,
            int maxEdits,
            List<FuzzyVocabularyMatch> results)
        {
            Span<int> current = stackalloc int[previous.Length];
            current[0] = previous[0] + 1;
            int minimum = current[0];

            for (int j = 1; j < current.Length; j++)
            {
                int substitute = previous[j - 1] + (term[j - 1] == edge ? 0 : 1);
                int value = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), substitute);
                current[j] = value;

                if (value < minimum)
                    minimum = value;
            }

            if (minimum > maxEdits)
                return;

            if (node.Terminal && current[^1] <= maxEdits)
                results.Add(new FuzzyVocabularyMatch(node.Term!, current[^1]));

            foreach (var (c, child) in node.Children)
                Visit(c, child, current, term, maxEdits, results);
        }

        private sealed class TrieNode
        {
            public Dictionary<char, TrieNode> Children { get; } = [];

            public bool Terminal { get; set; }

            public string? Term { get; set; }
        }
    }

    private sealed class PostingList(string term)
    {
        /// <summary>The shared instance for this term's value; store this, not the caller's string.</summary>
        public string Term { get; } = term;

        /// <summary>
        /// Total occurrences of this term across the corpus. Kept on the posting list rather than
        /// in a second string-keyed map: every token occurrence used to re-hash the shared term
        /// twice to bump this counter, on the ingestion hot path.
        /// </summary>
        public int CorpusFrequency;

        private int _singleFieldDfId = NoField;
        private int _singleFieldDf;
        private Dictionary<int, int>? _fieldDocumentFrequencies;

        /// <summary>
        /// Number of documents in which this term appears in the given field. Most corpora have a
        /// single field, so that case lives in two ints; a multi-field term allocates the map only
        /// when it actually appears in a second field.
        /// </summary>
        public int GetFieldDocumentFrequency(int fieldId)
        {
            if (fieldId < 0)
                return 0;

            if (_fieldDocumentFrequencies is { } byField)
                return byField.TryGetValue(fieldId, out int count) ? count : 0;

            return _singleFieldDfId == fieldId ? _singleFieldDf : 0;
        }

        public void IncrementFieldDocumentFrequency(int fieldId)
        {
            if (fieldId < 0)
                return;

            if (_fieldDocumentFrequencies is { } byField)
            {
                byField[fieldId] = byField.TryGetValue(fieldId, out int count) ? count + 1 : 1;
                return;
            }

            if (_singleFieldDfId == NoField)
            {
                _singleFieldDfId = fieldId;
                _singleFieldDf = 1;
            }
            else if (_singleFieldDfId == fieldId)
            {
                _singleFieldDf++;
            }
            else
            {
                _fieldDocumentFrequencies = new Dictionary<int, int>
                {
                    [_singleFieldDfId] = _singleFieldDf,
                    [fieldId] = 1,
                };
            }
        }

        public void DecrementFieldDocumentFrequency(int fieldId)
        {
            if (fieldId < 0)
                return;

            if (_fieldDocumentFrequencies is { } byField)
            {
                if (byField.TryGetValue(fieldId, out int count))
                {
                    if (count <= 1)
                        byField.Remove(fieldId);
                    else
                        byField[fieldId] = count - 1;
                }
                return;
            }

            if (_singleFieldDfId == fieldId)
            {
                _singleFieldDf--;
                if (_singleFieldDf == 0)
                    _singleFieldDfId = NoField;
            }
        }

        // Multi-field documents only: per-document, per-field occurrence counts for the entries
        // that carry at least one named-field token. Single-field entries are implicit (the field is
        // DefaultFieldId and the count is TermEntry.Count), so the common corpus allocates nothing
        // here and TermEntry stays its original size. The value is inline for up to two fields —
        // the body-plus-title shape — and only allocates a map for a third.
        private Dictionary<int, FieldCounts>? _fieldCountsByOrdinal;

        public int GetFieldTermFrequency(int ordinal, int fieldId, int totalCount)
        {
            if (fieldId < 0)
                return 0;

            if (_fieldCountsByOrdinal is { } map && map.TryGetValue(ordinal, out var counts))
                return counts.Get(fieldId);

            return fieldId == DefaultFieldId ? totalCount : 0;
        }

        /// <summary>
        /// Named-field frequency without resolving the term entry: a named-field occurrence can only
        /// exist where the side map has an entry, so the caller skips the ByOrdinal probe entirely.
        /// </summary>
        public int GetNamedFieldTermFrequency(int ordinal, int fieldId) =>
            _fieldCountsByOrdinal is { } map && map.TryGetValue(ordinal, out var counts)
                ? counts.Get(fieldId)
                : 0;

        public void RecordFieldOccurrence(int ordinal, int fieldId, int totalBefore)
        {
            if (fieldId < 0)
            {
                _fieldCountsByOrdinal ??= new Dictionary<int, FieldCounts>();
                if (!_fieldCountsByOrdinal.ContainsKey(ordinal))
                    _fieldCountsByOrdinal[ordinal] = default;
                return;
            }

            if (_fieldCountsByOrdinal is not { } map)
            {
                if (fieldId == DefaultFieldId)
                    return;

                _fieldCountsByOrdinal = new Dictionary<int, FieldCounts>
                {
                    [ordinal] = FieldCounts.Initial(fieldId, totalBefore),
                };
                return;
            }

            if (map.TryGetValue(ordinal, out var counts))
            {
                counts.Add(fieldId);
                map[ordinal] = counts;
                return;
            }

            if (fieldId == DefaultFieldId)
                return;

            map[ordinal] = FieldCounts.Initial(fieldId, totalBefore);
        }

        public void MarkNoField(int ordinal)
        {
            _fieldCountsByOrdinal ??= new Dictionary<int, FieldCounts>();
            _fieldCountsByOrdinal[ordinal] = default;
        }

        public void RemoveFieldOccurrences(int ordinal)
        {
            if (_fieldCountsByOrdinal is { } map && map.Remove(ordinal, out var counts))
            {
                counts.DecrementFieldDocumentFrequencies(this);
                return;
            }

            DecrementFieldDocumentFrequency(DefaultFieldId);
        }

        /// <summary>
        /// Document ordinal → where the term sits in that document: its positions.
        /// </summary>
        /// <remarks>
        /// Keyed on the ordinal so removal and reads resolve the document in one step once the term
        /// is resolved; the flat copy (sorted by ordinal) is still what the accumulation pass walks.
        /// </remarks>
        public Dictionary<int, TermEntry> ByOrdinal { get; } = new();

        private FlatPosting? _flat;

        /// <summary>
        /// The contiguous view of <see cref="ByOrdinal"/>, or <c>null</c> when there is none for
        /// the current corpus.
        /// </summary>
        /// <remarks>
        /// <b>Concurrent readers:</b> two searches can miss at the same time and both build a copy.
        /// They build identical arrays and the reference is published with a volatile write, so the
        /// loser is wasted work rather than a correctness problem — as long as a half-built array
        /// can never be observed, which is why the epoch and the arrays travel together inside one
        /// immutable object rather than in two fields.
        /// </remarks>
        public FlatPosting? Flat => Volatile.Read(ref _flat);

        /// <summary>Publishes a freshly built copy for concurrent readers.</summary>
        public void PublishFlat(FlatPosting flat) => Volatile.Write(ref _flat, flat);
    }

    private const int DefaultFieldId = 0;
    private const int NoField = -1;

    /// <summary>
    /// Per-field occurrence counts for one (term, document) pair in a multi-field document.
    /// Two fields live inline so the common body+title document does not allocate a dictionary per
    /// term entry; a third field promotes the value to a map.
    /// </summary>
    private struct FieldCounts
    {
        private int _fieldId1;
        private int _count1;
        private int _fieldId2;
        private int _count2;
        private Dictionary<int, int>? _more;

        public static FieldCounts Initial(int fieldId, int totalBefore)
        {
            var counts = default(FieldCounts);
            counts._fieldId1 = fieldId;
            counts._count1 = 1;

            if (totalBefore > 0)
            {
                counts._fieldId2 = DefaultFieldId;
                counts._count2 = totalBefore;
            }

            return counts;
        }

        public readonly int Get(int fieldId)
        {
            if (_more is { } more)
                return more.TryGetValue(fieldId, out int count) ? count : 0;

            if (_count1 > 0 && _fieldId1 == fieldId)
                return _count1;

            if (_count2 > 0 && _fieldId2 == fieldId)
                return _count2;

            return 0;
        }

        public void Add(int fieldId)
        {
            if (_more is { } more)
            {
                more[fieldId] = more.TryGetValue(fieldId, out int count) ? count + 1 : 1;
                return;
            }

            if (_count1 > 0 && _fieldId1 == fieldId)
            {
                _count1++;
                return;
            }

            if (_count2 > 0 && _fieldId2 == fieldId)
            {
                _count2++;
                return;
            }

            if (_count1 == 0)
            {
                _fieldId1 = fieldId;
                _count1 = 1;
                return;
            }

            if (_count2 == 0)
            {
                _fieldId2 = fieldId;
                _count2 = 1;
                return;
            }

            _more = new Dictionary<int, int>
            {
                [_fieldId1] = _count1,
                [_fieldId2] = _count2,
                [fieldId] = 1,
            };
        }

        public readonly void DecrementFieldDocumentFrequencies(PostingList posting)
        {
            if (_more is { } more)
            {
                foreach (int fieldId in more.Keys)
                    posting.DecrementFieldDocumentFrequency(fieldId);
                return;
            }

            if (_count1 > 0)
                posting.DecrementFieldDocumentFrequency(_fieldId1);

            if (_count2 > 0)
                posting.DecrementFieldDocumentFrequency(_fieldId2);
        }
    }

    /// <summary>
    /// One term's placement inside one document. A struct, deliberately: as a class it would be a
    /// second dependent load per posting entry on every path that walks a posting list.
    /// </summary>
    private struct TermEntry
    {
        public int Ordinal;
        public int Count;
        private int FirstPosition; // -1 means "positions not stored"
        private int[]? _more;
        private int _moreCount;

        public TermEntry(int ordinal, int firstPosition, bool storePositions)
        {
            Ordinal = ordinal;
            Count = 1;
            if (storePositions)
            {
                FirstPosition = firstPosition;
                _more = null;
                _moreCount = 0;
            }
            else
            {
                FirstPosition = -1;
                _more = null;
                _moreCount = 0;
            }
        }

        public void Add(int position)
        {
            Count++;
            if (FirstPosition >= 0)
            {
                if (_more is null)
                {
                    _more = new int[2];
                    _more[0] = position;
                    _moreCount = 1;
                    return;
                }
                if (_moreCount == _more.Length)
                {
                    var grown = new int[_more.Length * 2];
                    Array.Copy(_more, grown, _moreCount);
                    _more = grown;
                }
                _more[_moreCount++] = position;
            }
        }

        public int this[int index] => index == 0 ? FirstPosition : _more![index - 1];

        public int[] ToArray()
        {
            if (FirstPosition < 0) return Array.Empty<int>();
            if (_moreCount == 0) return new[] { FirstPosition };
            var arr = new int[1 + _moreCount];
            arr[0] = FirstPosition;
            Array.Copy(_more!, 0, arr, 1, _moreCount);
            return arr;
        }

        public IEnumerator<int> GetEnumerator()
        {
            if (FirstPosition < 0) yield break;
            yield return FirstPosition;
            for (int i = 0; i < _moreCount; i++) yield return _more![i];
        }
    }

    /// <summary>
    /// A term's postings as two parallel arrays — document ordinals ascending, term frequencies
    /// aligned — plus the index epoch they were built from.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dictionary form is the right shape for «what are this term's positions in this
    /// document?» and the wrong shape for «score every document this term appears in». The second
    /// question is what a query actually asks, and answering it from the dictionary costs a
    /// dependent load per posting entry — the <c>List&lt;int&gt;</c> of positions, a separate heap
    /// object. Measured on a 10,000-document Zipf corpus with three head terms (26,525 posting
    /// entries), the dictionary walk takes 1.21 ms and the identical arithmetic over these arrays
    /// takes 0.12 ms, a ~10x gap that is entirely the pointer chasing.
    /// </para>
    /// <para>
    /// Eight bytes per posting entry, against roughly eighty for the dictionary entry, the
    /// <c>List&lt;int&gt;</c> and its backing array it mirrors — so caching every term's copy costs
    /// about a tenth of what the authoritative form already costs. Measured: a 10,000-document
    /// Zipf index grows 72.5 MB to 72.9 MB once three head terms have been queried, and 41.2 MB
    /// from 40.9 MB on a 38-word corpus, that difference being the ordinals the documents carry.
    /// </para>
    /// <para>
    /// <b>Concurrent readers:</b> two searches can miss the cache at the same time and both build
    /// a copy. They build identical arrays, the reference is published with a volatile write, and
    /// the arrays are immutable once published — so the loser is wasted work, not a correctness
    /// problem. What would not be safe is a half-built array, which is why the epoch and the arrays
    /// travel together inside one immutable object rather than in two fields.
    /// </para>
    /// <para>
    /// Built on first use and rebuilt whenever the corpus changes, which is the trade: a read-only
    /// index pays the build once, and an index mutated between every query pays an O(df · log df)
    /// build per query. That is still cheaper than the walk it replaces, but it is a real cost,
    /// and it is why the build is skipped for the tiny lists that gain nothing from it.
    /// </para>
    /// </remarks>
    private sealed class FlatPosting(
        int epoch,
        int[] ordinals,
        int[] frequencies,
        int[] positionOffsets,
        int[] positions,
        TermFrequencyBound bound)
    {
        public int Epoch { get; } = epoch;

        public int[] Ordinals { get; } = ordinals;

        public int[] Frequencies { get; } = frequencies;

        /// <summary>Cumulative offsets into <see cref="Positions"/>; length is <see cref="Count"/> + 1.</summary>
        public int[] PositionOffsets { get; } = positionOffsets;

        /// <summary>All of the term's positions, flattened in ordinal order.</summary>
        public int[] Positions { get; } = positions;

        /// <summary>
        /// The largest frequency and the smallest document length this term's entries hold.
        /// </summary>
        /// <remarks>
        /// Computed in the same pass that builds the two planes, not in a second walk: the bound is
        /// read by a scorer once per query term, and reading it must not cost a scan of the postings
        /// the query is about to walk anyway.
        /// </remarks>
        public TermFrequencyBound Bound { get; } = bound;

        public int Count => Ordinals.Length;

    }

    // Per-field statistics, populated from SearchDocument.TextFields. The document's main Text is
    // the field TextFields.Default, and it is tracked here as well as in the flat structures above
    // so a field-aware scorer can read every field through one path. Per-document term counts and
    // document frequencies live on PostingList instead of a nested string-keyed field map, so
    // indexing never re-hashes a term string per token.
    private readonly Dictionary<string, int> _fieldIds = new(StringComparer.Ordinal)
    {
        [TextFields.Default] = DefaultFieldId,
    };
    private int _nextFieldId = 1;
    private readonly Dictionary<string, Dictionary<int, int>> _fieldLengths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, int>> _fieldStarts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _fieldTotalTokens = new(StringComparer.Ordinal);

    private long _totalTokens;

    /// <summary>Which document count divides the corpus token count in <see cref="AverageDocumentLength"/>.</summary>
    private readonly AverageLengthDivisor _averageLengthDivisor;

    /// <summary>Whether <see cref="DocumentLength"/> reports the exact length or the byte-quantized one.</summary>
    private readonly DocumentLengthQuantization _documentLengthQuantization;

    /// <summary>
    /// Rounds a document length the way an implementation that stores lengths in one byte does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One byte cannot hold a document's length, so such an index rounds: it encodes the length as the
    /// largest of 256 codes whose decoded value is at or below it, and reads that code back. The codes
    /// are a float with a three-bit mantissa and a five-bit exponent, so lengths up to 40 survive
    /// exactly and the relative error settles around eight per cent — 111 terms reads back as 104,
    /// 469 as 440, 592 as 536.
    /// </para>
    /// <para>
    /// Two properties make this worth reproducing. It always rounds <b>down</b>, so the length
    /// normalization divides by a smaller number and the score comes out slightly higher. And it maps
    /// several distinct lengths onto one value, so documents that differ by up to fifty terms are
    /// penalized identically, which is enough to reorder documents whose scores are close.
    /// </para>
    /// <para>
    /// Written as arithmetic rather than as a 256-entry table: the code is
    /// <c>24 + ((8 + (code &amp; 7)) &lt;&lt; ((code &gt;&gt; 3) - 4))</c> above code 40 and the identity
    /// below it, which reproduces all 256 values of the table exactly. Choosing the group without a
    /// loop is what keeps it affordable here — <c>DocumentLength</c> is called once per candidate
    /// document per query term.
    /// </para>
    /// </remarks>
    internal static int QuantizedLength(int exactLength)
    {
        if (exactLength <= 40)
            return exactLength;

        // The group is the largest power-of-two bucket the length falls in: base = 24 + 2^(e-1), and
        // e is one more than the bit length of (length - 24).
        int exponent = 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)(exactLength - 24));
        int baseLength = 24 + (1 << (exponent - 1));
        int step = 1 << (exponent - 4);

        return baseLength + (((exactLength - baseLength) / step) * step);
    }

    /// <summary>Creates an empty index, tokenizing with <c>Tokenizer.Default</c> unless told otherwise.</summary>
    /// <param name="tokenizer">
    /// The tokenizer whose terms, stop-word removal and stemming shape the index statistics. It
    /// must be the same one the queries are tokenized with, or the terms will not match.
    /// </param>
    /// <param name="averageLengthDivisor">
    /// Which document count divides <see cref="CorpusTokenCount"/> in
    /// <see cref="AverageDocumentLength"/>. <see cref="AverageLengthDivisor"/> (the default) divides by
    /// every indexed document; <see cref="AverageLengthDivisor.NonEmptyDocuments"/> divides by the
    /// documents that hold at least one term, which is the convention the published BM25 baselines
    /// were produced under.
    /// <para>
    /// The two differ only when the corpus holds an empty document — 1 of 8,674 on ArguAna — and the
    /// denominator is the number of documents having at least one term in every implementation this
    /// has been checked against. The gap is about one part in ten thousand, which is far too small to
    /// move a ranking but large enough to change the last bits of a score, and an exact tie is decided
    /// on exactly those bits. Exposed rather than corrected because it is a scoring convention, and a
    /// caller reproducing a published number needs the one that number used.
    /// </para>
    /// </param>
    /// <param name="storePositions">
    /// When false, positions are not stored; they are derived lazily from the token list and memoized
    /// per document. Reduces memory at the cost of O(document length) on the first phrase/proximity
    /// access to a document.
    /// </param>
    public InMemoryTextIndex(
        ITokenizer? tokenizer = null,
        AverageLengthDivisor averageLengthDivisor = AverageLengthDivisor.AllDocuments,
        bool storePositions = true)
    {
        _tokenizer = tokenizer ?? LexiSharp.Linguistics.Tokenizer.Default;
        _averageLengthDivisor = averageLengthDivisor;
        _documentLengthQuantization = DocumentLengthQuantization.Exact;
        _storePositions = storePositions;
        _spanPostings = _postings.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>
    /// An index whose document lengths are quantized. Internal, and reachable only by the evaluation
    /// harness and the tests.
    /// </summary>
    /// <remarks>
    /// <paramref name="documentLengthQuantization"/> chooses how a length is stored for scoring.
    /// <see cref="DocumentLengthQuantization.Exact"/> keeps the real length.
    /// <see cref="DocumentLengthQuantization.OneByte"/> stores it as a single byte through the
    /// arithmetic encoding one implementation uses, which is what makes two documents of 149 and 151
    /// terms score identically under BM25 length normalisation.
    /// <para>
    /// It is a separate constructor rather than a parameter on the public one because it is not a
    /// setting but a different account of what a length is. Measured on BEIR ArguAna, quantizing made
    /// nDCG@10 worse by about 0.006, so it is a device for reproducing a published figure and not an
    /// improvement — and a caller who reaches for it has almost certainly misunderstood what it does.
    /// </para>
    /// </remarks>
    /// <param name="tokenizer">The tokenizer.</param>
    /// <param name="averageLengthDivisor">Which document count divides the corpus token count.</param>
    /// <param name="documentLengthQuantization">How a length is stored for scoring.</param>
    /// <param name="storePositions">Whether positions are stored or derived lazily.</param>
    internal InMemoryTextIndex(
        ITokenizer? tokenizer,
        AverageLengthDivisor averageLengthDivisor,
        DocumentLengthQuantization documentLengthQuantization,
        bool storePositions = true)
    {
        _tokenizer = tokenizer ?? LexiSharp.Linguistics.Tokenizer.Default;
        _averageLengthDivisor = averageLengthDivisor;
        _documentLengthQuantization = documentLengthQuantization;
        _storePositions = storePositions;
        _spanPostings = _postings.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>The tokenizer used to split documents and queries into terms.</summary>
    public ITokenizer Tokenizer => _tokenizer;

    /// <summary>
    /// Whether <see cref="DocumentLength"/> reports exact or byte-quantized lengths. Internal, for
    /// the reason on the enumeration: this is a statement about what a length means, not a knob.
    /// </summary>
    internal DocumentLengthQuantization DocumentLengthQuantization => _documentLengthQuantization;

    /// <summary>Which document count divides the corpus token count in <see cref="AverageDocumentLength"/>.</summary>
    public AverageLengthDivisor LengthDivisor => _averageLengthDivisor;

    /// <summary>
    /// The corpus in insertion order, rebuilt on no allocation: the wrapper reads the live
    /// <see cref="_byOrdinal"/> list, so it tracks additions and removals the way the dictionary's
    /// value collection did.
    /// </summary>
    public IReadOnlyCollection<SearchDocument> Documents => new DocumentView(this);

    /// <inheritdoc />
    public int Count => _documents.Count;

    /// <inheritdoc />
    /// <remarks>
    /// This is the count that divides <see cref="AverageDocumentLength"/>, so a scorer's inverse
    /// document frequency has to be built from the same one. Reading <see cref="Count"/> here instead
    /// while the average is divided by the documents that hold a term produces a mix of the two, which
    /// is neither of the conventions available: it scores with an <c>N</c> one document too large next
    /// to an average taken over fewer documents. Measured on BEIR ArguAna, which holds one document
    /// with no term, the mix puts every score about three parts in a hundred thousand above the value
    /// the implementation it is compared against reports.
    /// </remarks>
    public int StatisticDocumentCount => _averageLengthDivisor == AverageLengthDivisor.AllDocuments
        ? Count
        : Count - CountEmpty();

    /// <summary>
    /// The live corpus view over the ordinal slots. Allocation-free to enumerate and to pass
    /// around, unlike a materialised list, which is what keeps <c>ITextIndex.Documents</c> usable
    /// on a hot path that only wants to walk it.
    /// </summary>
    private sealed class DocumentView(InMemoryTextIndex owner) : IReadOnlyCollection<SearchDocument>
    {
        public int Count => owner._documents.Count;

        public IEnumerator<SearchDocument> GetEnumerator()
        {
            var slots = owner._byOrdinal;

            for (int ordinal = 0; ordinal < slots.Count; ordinal++)
            {
                var document = slots[ordinal];

                if (document is not null)
                    yield return document;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <inheritdoc />
    public double AverageDocumentLength
    {
        get
        {
            if (_averageLengthDivisor == AverageLengthDivisor.NonEmptyDocumentsStoredLengths)
                return AverageOfStoredLengths();

            int divisor = _averageLengthDivisor == AverageLengthDivisor.NonEmptyDocuments
                ? _documents.Count - CountEmpty()
                : Count;

            return divisor == 0 ? 0 : (double)_totalTokens / divisor;
        }
    }

    /// <summary>
    /// The mean of the lengths as this index stores them, over the documents that hold at least one.
    /// </summary>
    /// <remarks>
    /// Both halves have to move together. Averaging quantized lengths while counting non-empty documents
    /// by the exact lengths is a third number again, and none of the three is the one a reference index
    /// was built with. Computed here rather than from a running total because the stored lengths are the
    /// quantized ones and only the array holds them.
    /// </remarks>
    private double AverageOfStoredLengths()
    {
        int[] lengths = _documentLengthQuantization == DocumentLengthQuantization.Exact
            ? _lengthsByOrdinal
            : QuantizedLengths();

        long total = 0;
        int documents = 0;

        for (int i = 0; i < lengths.Length; i++)
        {
            if (lengths[i] <= 0)
                continue;

            total += lengths[i];
            documents++;
        }

        return documents == 0 ? 0 : (double)total / documents;
    }

    /// <summary>
    /// How many indexed documents hold no term at all. One dictionary walk, and only on a statistic
    /// the length-sensitive scorers read once per query, so it is not on a per-document path.
    /// </summary>
    private int CountEmpty()
    {
        int empty = 0;

        foreach (string id in _documents.Keys)
        {
            if (_tokens.TryGetValue(id, out IReadOnlyList<string>? tokens) && tokens.Count == 0)
                empty++;
        }

        return empty;
    }

    /// <inheritdoc />
    public int VocabularySize => _postings.Count;

    /// <inheritdoc />
    public IEnumerable<string> Vocabulary => _sortedTerms;

    /// <summary>
    /// The terms starting with <paramref name="prefix"/>, in code-unit order.
    /// </summary>
    /// <remarks>
    /// The range's upper bound is the prefix with its last code unit below <see cref="char.MaxValue"/>
    /// incremented and the rest dropped. A prefix made only of <c>U+FFFF</c> has no such bound and
    /// falls back to the tail of the set; the <c>StartsWith</c> check then removes the impossible
    /// neighbour a prefix-only upper bound would include.
    /// </remarks>
    IEnumerable<string> IVocabularyPrefixIndex.TermsWithPrefix(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);

        if (_sortedTerms.Count == 0)
            yield break;

        string? upper = UpperBound(prefix);

        if (upper is null)
        {
            // A prefix made only of U+FFFF has no finite upper bound. The case is a noncharacter
            // corner; walking the set is safe and never runs for a normal query.
            foreach (string term in _sortedTerms)
            {
                if (term.StartsWith(prefix, StringComparison.Ordinal))
                    yield return term;
            }

            yield break;
        }

        foreach (string term in _sortedTerms.GetViewBetween(prefix, upper))
        {
            if (term.StartsWith(prefix, StringComparison.Ordinal))
                yield return term;
        }
    }

    /// <summary>The smallest string greater than every string starting with <paramref name="prefix"/>.</summary>
    private static string? UpperBound(string prefix)
    {
        for (int i = prefix.Length - 1; i >= 0; i--)
        {
            if (prefix[i] == char.MaxValue)
                continue;

            char[] chars = new char[i + 1];
            prefix.AsSpan(0, i).CopyTo(chars);
            chars[i] = (char)(prefix[i] + 1);

            return new string(chars);
        }

        return null;
    }

    /// <summary>
    /// Every term within <paramref name="maxEdits"/> of <paramref name="term"/>, using the trie
    /// built on the first such query.
    /// </summary>
    bool IVocabularyFuzzyIndex.TryGetTermsWithinEdits(
        string term,
        int maxEdits,
        out IReadOnlyList<FuzzyVocabularyMatch> matches)
    {
        ArgumentNullException.ThrowIfNull(term);

        if (maxEdits < 0 || _sortedTerms.Count == 0)
        {
            matches = Array.Empty<FuzzyVocabularyMatch>();

            return false;
        }

        // A trie built while the vocabulary was small keeps serving: additions are what it is kept
        // current for, so the cap only stops a build that has not happened yet.
        if (Volatile.Read(ref _fuzzyTrie) is null && _sortedTerms.Count > FuzzyTrieTermLimit)
        {
            matches = Array.Empty<FuzzyVocabularyMatch>();

            return false;
        }

        matches = FuzzyTrieFor().Within(term, maxEdits);

        return true;
    }

    /// <summary>The trie for the current vocabulary, built once and then kept current by add/remove.</summary>
    private FuzzyTrie FuzzyTrieFor()
    {
        FuzzyTrie? current = Volatile.Read(ref _fuzzyTrie);

        if (current is not null)
            return current;

        lock (_fuzzyTrieLock)
        {
            current = _fuzzyTrie;

            if (current is not null)
                return current;

            var built = new FuzzyTrie();

            foreach (string term in _sortedTerms)
                built.Add(term);

            Volatile.Write(ref _fuzzyTrie, built);

            return built;
        }
    }

    /// <summary>Adds a term to the trie when the trie exists; before the first fuzzy query there is nothing to feed.</summary>
    private void AddToFuzzyTrie(string term)
    {
        FuzzyTrie? trie = Volatile.Read(ref _fuzzyTrie);

        trie?.Add(term);
    }

    /// <summary>Tombstones a removed term so a query stops returning it without rebuilding the trie.</summary>
    private void RemoveFromFuzzyTrie(string term)
    {
        FuzzyTrie? trie = Volatile.Read(ref _fuzzyTrie);

        trie?.Remove(term);
    }

    /// <inheritdoc />
    public long CorpusTokenCount => _totalTokens;

    /// <inheritdoc />
    public void Index(IEnumerable<SearchDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);

        Clear();

        foreach (var document in documents)
            Add(document);
    }

    /// <inheritdoc />
    public void Add(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        // Reject invalid named fields before touching an existing document or publishing any of
        // the new body's postings. The empty string is reserved for the default body field.
        if (document.TextFields is { Count: > 0 } textFields)
        {
            foreach (string field in textFields.Keys)
                TextFields.ValidateNamed(field, nameof(SearchDocument.TextFields));
        }

        if (_documents.ContainsKey(document.Id))
            Remove(document.Id);

        // A freed slot is reused before the list grows, so the ordinal space tracks the live
        // corpus instead of every document the index has ever held.
        int ordinal;

        if (_freeOrdinals.Count > 0)
        {
            ordinal = _freeOrdinals[^1];
            _freeOrdinals.RemoveAt(_freeOrdinals.Count - 1);
            _byOrdinal[ordinal] = null;
        }
        else
        {
            ordinal = _byOrdinal.Count;
            _byOrdinal.Add(null);
        }

        // The length array is sized to the ordinal space, doubling so a bulk load stays amortized.
        if (ordinal >= _lengthsByOrdinal.Length)
        {
            int size = _lengthsByOrdinal.Length == 0 ? 4 : _lengthsByOrdinal.Length * 2;
            Array.Resize(ref _lengthsByOrdinal, Math.Max(ordinal + 1, size));
        }

        _byOrdinal[ordinal] = document;
        _documents[document.Id] = ordinal;
        _lengthsByOrdinal[ordinal] = 0;
        InvalidateDerivedPostings();

        // Post returns the index's shared instance of the term, so the token list built here holds
        // one string per distinct value rather than one per occurrence -- the tokenizer hands back
        // a fresh string every time, and retaining those is what made the corpus scale with token
        // count instead of vocabulary size.
        //
        // The body and the text fields come from one layout, PositionedFields, so this index, the
        // store's overlay and a segment all place a field's tokens at the same positions.
        int documentChars = document.Text?.Length ?? 0;

        if (document.TextFields is { Count: > 0 } termFields)
        {
            foreach (var (_, text) in termFields)
                documentChars += text?.Length ?? 0;
        }

        // Tokenized straight into one list, sized from the document's characters: a run is a slice
        // of its source, so this is one allocation per document instead of two growing lists (one
        // per run, one union) plus their copies. Roughly one term per four characters is typical
        // for prose; List grows from here for denser input.
        var allTerms = new List<string>(Math.Max(16, documentChars / 4));
        int length = 0;

        // Body run, then every text field, laid out in the same position space
        // PositionedFields defines (body first, then each field after a gap).
        {
            int bodyFieldId = GetOrAddFieldId(TextFields.Default);
            int bodyCount = TokenizeRunIntoTerms(
                _tokenizer, document.Text ?? string.Empty, document.Id, ordinal, 0, bodyFieldId, allTerms);
            RecordField(TextFields.Default, ordinal, 0, bodyCount);
            length += bodyCount;

            if (document.TextFields is { Count: > 0 } fields)
            {
                int next = bodyCount;

                foreach (var (field, text) in fields)
                {
                    TextFields.ValidateNamed(field, nameof(SearchDocument.TextFields));

                    next += TextFields.PositionGap;
                    int start = next;
                    int fieldId = GetOrAddFieldId(field);

                    int fieldCount = TokenizeRunIntoTerms(
                        _tokenizer, text ?? string.Empty, document.Id, ordinal, start, fieldId, allTerms);
                    RecordField(field, ordinal, start, fieldCount);
                    length += fieldCount;

                    next += fieldCount;
                }
            }
        }

        // Counted once, here, so the flat corpus total is right: every length-normalized scorer
        // divides by it, so missing it silently rescales the whole ranking.
        _totalTokens += length;
        _lengthsByOrdinal[ordinal] = length;
        _tokens[document.Id] = allTerms;
    }

    /// <summary>
    /// Adds one occurrence of <paramref name="term"/> to the flat inverted lists at
    /// <paramref name="position"/>, and returns the index's shared instance of the term — which is
    /// what callers must store, not the string they were handed.
    /// </summary>
    private string Post(string documentId, int ordinal, string term, int position, int fieldId) =>
        Post(documentId, ordinal, term.AsSpan(), position, fieldId);

    /// <summary>
    /// Span-keyed variant: resolves the term through <see cref="_spanPostings"/> and only
    /// materializes a string when the term is new to the vocabulary. Falls back to the string
    /// path's behaviour otherwise.
    /// </summary>
    private string Post(string documentId, int ordinal, ReadOnlySpan<char> term, int position, int fieldId)
    {
        if (!_spanPostings.TryGetValue(term, out var posting))
        {
            string materialized = term.ToString();
            var candidate = new PostingList(materialized);

            if (_postings.TryAdd(materialized, candidate))
            {
                posting = candidate;
                _sortedTerms.Add(materialized);
                AddToFuzzyTrie(materialized);
            }
            else
            {
                posting = _postings[materialized];
            }
        }

        string shared = posting.Term;
        var entries = posting.ByOrdinal;

        if (!entries.TryGetValue(ordinal, out var existing))
        {
            existing = new TermEntry(ordinal, position, _storePositions);
            entries[ordinal] = existing;
            posting.RecordFieldOccurrence(ordinal, fieldId, totalBefore: 0);

            if (fieldId >= 0)
                posting.IncrementFieldDocumentFrequency(fieldId);
        }
        else
        {
            if (fieldId >= 0 &&
                posting.GetFieldTermFrequency(ordinal, fieldId, existing.Count) == 0)
            {
                posting.IncrementFieldDocumentFrequency(fieldId);
            }

            posting.RecordFieldOccurrence(ordinal, fieldId, existing.Count);
            existing.Add(position);
            entries[ordinal] = existing;
        }

        posting.CorpusFrequency++;

        return shared;
    }

    /// <summary>
    /// Tokenizes <paramref name="text"/> and posts every resulting term at positions starting at
    /// <paramref name="startPosition"/>, returning the shared term instances. Uses the span path
    /// when the tokenizer can serve it (no string allocation for terms that are already their own
    /// normal form); falls back to the string path otherwise.
    /// </summary>
    private int TokenizeRunIntoTerms(
        ITokenizer tokenizer,
        string text,
        string documentId,
        int ordinal,
        int startPosition,
        int fieldId,
        List<string> destination)
    {
        int startCount = destination.Count;

        if (tokenizer is ISpanTokenizer spanTok && !string.IsNullOrEmpty(text))
        {
            var buffer = ArrayPool<NormalizedTerm>.Shared.Rent(text.Length);
            int written = 0;

            try
            {
                int count = spanTok.TokenizeNormalized(text.AsSpan(), buffer);

                if (count >= 0)
                {
                    // The builder only writes the count entries; clear just those references on
                    // return instead of the whole character-sized rent. On decline (-1) the contract
                    // does not say how much a foreign tokenizer may have touched, so clear the rent
                    // bound conservatively.
                    written = count;

                    for (int i = 0; i < count; i++)
                    {
                        var span = buffer[i].View(text.AsSpan());
                        destination.Add(Post(documentId, ordinal, span, startPosition + i, fieldId));
                    }

                    return count;
                }

                written = text.Length;
            }
            finally
            {
                buffer.AsSpan(0, written).Clear();
                ArrayPool<NormalizedTerm>.Shared.Return(buffer);
            }
        }

        foreach (var token in tokenizer.Tokenize(text))
        {
            int i = destination.Count - startCount;
            destination.Add(Post(documentId, ordinal, token, startPosition + i, fieldId));
        }

        return destination.Count - startCount;
    }

    private int GetOrAddFieldId(string field)
    {
        if (!_fieldIds.TryGetValue(field, out int fieldId))
        {
            fieldId = _nextFieldId++;
            _fieldIds[field] = fieldId;
        }

        return fieldId;
    }

    /// <summary>
    /// Records one field's tokens in the per-field statistics, replacing whatever the document
    /// had for that field. The document is expected to have been removed already. The terms are the
    /// shared instances returned by Post, so the field maps share the corpus vocabulary.
    /// </summary>
    /// <param name="field">The field the run belongs to.</param>
    /// <param name="ordinal">The ordinal of the document being indexed.</param>
    /// <param name="start">Position of the run's first token in the document's position space.</param>
    /// <param name="termCount">The number of tokens the run contributed.</param>
    private void RecordField(string field, int ordinal, int start, int termCount)
    {
        if (!_fieldLengths.TryGetValue(field, out var lengths))
        {
            lengths = [];
            _fieldLengths[field] = lengths;
        }

        lengths[ordinal] = termCount;

        if (!_fieldStarts.TryGetValue(field, out var starts))
        {
            starts = [];
            _fieldStarts[field] = starts;
        }

        starts[ordinal] = start;

        _fieldTotalTokens[field] = (_fieldTotalTokens.TryGetValue(field, out long total) ? total : 0)
            + termCount;
    }

    /// <summary>
    /// Number of synthetic positions inserted between a document's literal tokens and its
    /// expansion terms, so a phrase query can never bridge across the boundary.
    /// </summary>
    private const int ExpansionPositionOffset = 2;

    /// <summary>
    /// Indexes additional terms for an already-indexed document (the « semantic lexical »
    /// expansion). Each term counts once, at a synthetic position strictly after the
    /// document's literal tokens, and participates in the same statistics (document length,
    /// corpus frequencies) as any regular token. Terms the document already contains are
    /// skipped. The <see cref="SearchDocument"/> itself is left untouched.
    /// </summary>
    /// <param name="documentId">An id currently present in the index.</param>
    /// <param name="additionalTerms">The distinct terms to add.</param>
    public void AddExpansionTerms(string documentId, IEnumerable<string> additionalTerms)
    {
        ArgumentException.ThrowIfNullOrEmpty(documentId);
        ArgumentNullException.ThrowIfNull(additionalTerms);

        if (!_documents.TryGetValue(documentId, out int ordinal))
            throw new KeyNotFoundException($"Unknown document id: '{documentId}'.");

        var existing = new HashSet<string>(_tokens[documentId], StringComparer.Ordinal);
        int nextPosition = _lengthsByOrdinal[ordinal] + ExpansionPositionOffset;

        var added = new List<string>();
        int addedCount = 0;

        foreach (var candidate in additionalTerms)
        {
            if (candidate.Length == 0 || !existing.Add(candidate))
                continue;

            if (!_postings.TryGetValue(candidate, out var posting))
            {
                posting = new PostingList(candidate);
                _postings.Add(candidate, posting);

                // The ordered vocabulary carries every term the map carries, for the prefix range;
                // a term posted here is no different from one posted by Post, so it joins the set in
                // the same place. Skipping it leaves Vocabulary short and the term unreachable by a
                // prefix or fuzzy atom, which is how the semantic lexical index stays searchable.
                _sortedTerms.Add(candidate);

                // Same reason for the fuzzy trie: once built it is kept current by the vocabulary,
                // and a term injected here is vocabulary. It is a no-op before the first fuzzy
                // query, because the trie is then built from _sortedTerms and already holds it.
                AddToFuzzyTrie(candidate);
            }

            string term = posting.Term;

            if (!posting.ByOrdinal.TryGetValue(ordinal, out var placed))
            {
                placed = new TermEntry(ordinal, nextPosition, _storePositions);
                posting.ByOrdinal[ordinal] = placed;
                posting.MarkNoField(ordinal);
            }
            else
            {
                placed.Add(nextPosition);
                posting.ByOrdinal[ordinal] = placed;
            }

            nextPosition++;
            added.Add(term);
            addedCount++;

            posting.CorpusFrequency++;
        }

        if (addedCount == 0)
            return;

        var allTokens = new List<string>(_tokens[documentId]);
        allTokens.AddRange(added);
        _tokens[documentId] = allTokens;

        lock (_positionCacheLock)
            EvictPositionCache(documentId);

        _lengthsByOrdinal[ordinal] += addedCount;
        _totalTokens += addedCount;
        InvalidateDerivedPostings();
    }

    /// <inheritdoc />
    public bool Remove(string documentId)
    {
        if (!_documents.Remove(documentId, out int ordinal))
            return false;

        InvalidateDerivedPostings();

        if (_tokens.TryGetValue(documentId, out var terms))
        {
            foreach (var term in terms)
            {
                if (!_postings.TryGetValue(term, out var posting))
                    continue;

                if (!posting.ByOrdinal.Remove(ordinal, out var removed))
                    continue;

                posting.CorpusFrequency -= removed.Count;
                posting.RemoveFieldOccurrences(ordinal);

                if (posting.ByOrdinal.Count == 0)
                {
                    _postings.Remove(term);
                    _sortedTerms.Remove(term);
                    RemoveFromFuzzyTrie(term);
                }
            }
        }

        _tokens.Remove(documentId);

        lock (_positionCacheLock)
            EvictPositionCache(documentId);

        _totalTokens -= _lengthsByOrdinal[ordinal];

        // Free the slot rather than closing the list up: the ordinals other documents already hold
        // must stay valid, because a search that is running concurrently reads them.
        _lengthsByOrdinal[ordinal] = 0;
        _byOrdinal[ordinal] = null;
        _freeOrdinals.Add(ordinal);

        RemoveFromFieldStatistics(ordinal);

        return true;
    }

    /// <summary>
    /// Marks every derived per-term posting copy stale. One integer bump rather than a walk over
    /// the vocabulary, so a bulk load does not pay a full sweep per document added; the copies
    /// themselves are dropped lazily, the next reader of each term replacing its own.
    /// </summary>
    private void InvalidateDerivedPostings()
    {
        Volatile.Write(ref _quantizedLengthsByOrdinal, null);
        _epoch++;
    }

    /// <summary>
    /// Drops one document from every per-field structure, and forgets a field once no document
    /// carries it any more, so <see cref="Fields"/> never reports a stale name.
    /// </summary>
    private void RemoveFromFieldStatistics(int ordinal)
    {
        foreach (string field in _fieldLengths.Keys.ToList())
        {
            if (!_fieldLengths.TryGetValue(field, out var lengths))
                continue;

            if (!lengths.Remove(ordinal, out int removedLength))
                continue;

            if (_fieldStarts.TryGetValue(field, out var starts))
                starts.Remove(ordinal);

            if (_fieldTotalTokens.TryGetValue(field, out long total) &&
                total - removedLength <= 0)
            {
                _fieldTotalTokens.Remove(field);
            }
            else
            {
                _fieldTotalTokens[field] = total - removedLength;
            }

            if (lengths.Count == 0)
            {
                _fieldLengths.Remove(field);
                _fieldStarts.Remove(field);
                _fieldTotalTokens.Remove(field);
                if (field != TextFields.Default)
                    _fieldIds.Remove(field);
            }
        }
    }

    /// <inheritdoc />
    public void Clear()
    {
        _documents.Clear();
        _postings.Clear();
        _sortedTerms.Clear();
        Volatile.Write(ref _fuzzyTrie, null);
        _tokens.Clear();
        lock (_positionCacheLock)
        {
            _positionCache.Clear();
            _positionCacheOrder.Clear();
        }
        _fieldIds.Clear();
        _fieldIds[TextFields.Default] = DefaultFieldId;
        _nextFieldId = 1;
        _fieldLengths.Clear();
        _fieldStarts.Clear();
        _fieldTotalTokens.Clear();
        _byOrdinal.Clear();
        _freeOrdinals.Clear();
        _lengthsByOrdinal = [];
        _totalTokens = 0;
        InvalidateDerivedPostings();
    }

    /// <inheritdoc />
    public bool Contains(string documentId) => _documents.ContainsKey(documentId);

    /// <inheritdoc />
    public IReadOnlyList<string> GetTerms(string documentId) =>
        _tokens.TryGetValue(documentId, out var terms)
            ? terms.ToList()
            : Array.Empty<string>();

    /// <inheritdoc />
    bool ITermPositionMemoryIndex.TryGetTermPositions(
        string documentId, string term, out ReadOnlyMemory<int> positions)
    {
        positions = default;

        // Lazy positions are derived from the token list and have no flat array to lend.
        if (!_storePositions)
            return false;

        if (!_postings.TryGetValue(term, out var posting))
            return true;

        var flat = FlatFor(posting);

        if (!_documents.TryGetValue(documentId, out int ordinal))
            return true;

        int idx = Array.BinarySearch(flat.Ordinals, ordinal);
        if (idx < 0)
            return true;

        positions = flat.Positions.AsMemory(flat.PositionOffsets[idx], flat.Frequencies[idx]);
        return true;
    }

    /// <inheritdoc />
    bool IPhraseCandidateIndex.TryGetPhraseCandidates(
        IReadOnlyList<string> phrase, out IEnumerable<SearchDocument> documents)
    {
        documents = Array.Empty<SearchDocument>();

        if (!_storePositions)
            return false;

        if (phrase.Count == 0)
            return true;

        var flats = new FlatPosting[phrase.Count];

        for (int i = 0; i < phrase.Count; i++)
        {
            if (!_postings.TryGetValue(phrase[i], out var posting))
                return true;

            flats[i] = FlatFor(posting);
        }

        documents = EnumeratePhraseMatches(flats);
        return true;
    }

    private IEnumerable<SearchDocument> EnumeratePhraseMatches(FlatPosting[] flats)
    {
        int anchorIndex = 0;

        for (int i = 1; i < flats.Length; i++)
        {
            if (flats[i].Count < flats[anchorIndex].Count)
                anchorIndex = i;
        }

        var anchor = flats[anchorIndex];
        var slots = _byOrdinal;

        for (int entry = 0; entry < anchor.Count; entry++)
        {
            int ordinal = anchor.Ordinals[entry];
            int positionsStart = anchor.PositionOffsets[entry];
            int positionsEnd = anchor.PositionOffsets[entry + 1];
            bool matched = false;

            for (int p = positionsStart; p < positionsEnd && !matched; p++)
            {
                int start = anchor.Positions[p] - anchorIndex;
                bool consecutive = true;

                for (int term = 0; term < flats.Length; term++)
                {
                    if (term == anchorIndex)
                        continue;

                    var posting = flats[term];

                    if (!TryFindOrdinal(posting.Ordinals, ordinal, out int postingEntry) ||
                        !ContainsPosition(posting, postingEntry, start + term))
                    {
                        consecutive = false;
                        break;
                    }
                }

                if (consecutive)
                    matched = true;
            }

            if (matched && slots[ordinal] is { } document)
                yield return document;
        }
    }

    private static bool TryFindOrdinal(int[] ordinals, int ordinal, out int index)
    {
        index = Array.BinarySearch(ordinals, ordinal);
        return index >= 0;
    }

    private static bool ContainsPosition(FlatPosting posting, int entry, int position)
    {
        int start = posting.PositionOffsets[entry];
        int end = posting.PositionOffsets[entry + 1];

        for (int i = start; i < end; i++)
        {
            int candidate = posting.Positions[i];

            if (candidate == position)
                return true;

            if (candidate > position)
                return false;
        }

        return false;
    }

    /// <inheritdoc />
    public IReadOnlyList<int> GetTermPositions(string documentId, string term)
    {
        if (!_postings.TryGetValue(term, out var posting))
            return Array.Empty<int>();

        if (!_storePositions)
        {
            // Lazy positions always come from the token list. A flat posting built for scoring
            // contains frequencies but no authoritative positions in this mode.
            return GetLazyPositions(documentId, term);
        }

        var flat = posting.Flat;
        if (flat is not null && flat.Epoch == _epoch &&
            _documents.TryGetValue(documentId, out int ordinal))
        {
            int idx = Array.BinarySearch(flat.Ordinals, ordinal);
            if (idx >= 0)
            {
                int start = flat.PositionOffsets[idx];
                int length = flat.Frequencies[idx];
                return new ArraySegment<int>(flat.Positions, start, length);
            }
        }

        if (_documents.TryGetValue(documentId, out int ord) &&
            posting.ByOrdinal.TryGetValue(ord, out var placed))
        {
            return placed.ToArray();
        }

        return Array.Empty<int>();
    }

    private IReadOnlyList<int> GetLazyPositions(string documentId, string term)
    {
        if (!_tokens.TryGetValue(documentId, out var tokens))
            return Array.Empty<int>();

        lock (_positionCacheLock)
        {
            if (_positionCache.TryGetValue(documentId, out var docCache) &&
                docCache.TryGetValue(term, out var cached))
            {
                TouchPositionCache(documentId);
                return cached;
            }

            var positions = new List<int>(4);
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] == term)
                    positions.Add(i);
            }
            var arr = positions.ToArray();

            if (!_positionCache.TryGetValue(documentId, out docCache))
            {
                docCache = new Dictionary<string, int[]>(StringComparer.Ordinal);
                _positionCache[documentId] = docCache;
                _positionCacheOrder.AddFirst(documentId);
                if (_positionCacheOrder.Count > PositionCacheCapacity)
                {
                    var last = _positionCacheOrder.Last!.Value;
                    _positionCacheOrder.RemoveLast();
                    _positionCache.Remove(last);
                }
            }
            docCache[term] = arr;
            TouchPositionCache(documentId);
            return arr;
        }
    }

    private void EvictPositionCache(string documentId)
    {
        if (!_positionCache.Remove(documentId))
            return;

        var node = _positionCacheOrder.Find(documentId);
        if (node is not null)
            _positionCacheOrder.Remove(node);
    }

    private void TouchPositionCache(string documentId)
    {
        var node = _positionCacheOrder.Find(documentId);
        if (node is not null && node != _positionCacheOrder.First)
        {
            _positionCacheOrder.Remove(node);
            _positionCacheOrder.AddFirst(node);
        }
    }

    /// <inheritdoc />
    public int DocumentFrequency(string term) =>
        _postings.TryGetValue(term, out var posting)
            ? posting.ByOrdinal.Count
            : 0;

    /// <inheritdoc />
    public int CorpusFrequency(string term) =>
        _postings.TryGetValue(term, out var posting)
            ? posting.CorpusFrequency
            : 0;

    /// <inheritdoc />
    public int TermFrequency(string documentId, string term)
    {
        if (!_postings.TryGetValue(term, out var posting))
            return 0;

        var flat = posting.Flat;
        if (flat is not null && flat.Epoch == _epoch &&
            _documents.TryGetValue(documentId, out int ordinal))
        {
            int idx = Array.BinarySearch(flat.Ordinals, ordinal);
            if (idx >= 0)
                return flat.Frequencies[idx];
        }

        if (_documents.TryGetValue(documentId, out int ord) &&
            posting.ByOrdinal.TryGetValue(ord, out var placed))
        {
            return placed.Count;
        }
        return 0;
    }

    /// <inheritdoc />
    public int DocumentLength(string documentId) =>
        _documents.TryGetValue(documentId, out int ordinal)
            ? Quantized(_lengthsByOrdinal[ordinal])
            : 0;

    /// <summary>
    /// The length as <see cref="DocumentLengthQuantization"/> reports it: the exact one by default,
    /// or the byte-quantized one when the index was built to match an implementation that stores
    /// lengths that way.
    /// </summary>
    /// <remarks>
    /// Computed rather than stored, so the option costs one branch per call on a path that already
    /// does a dictionary lookup and an array read. The arithmetic is
    /// <see cref="QuantizedLength"/>, verified against a published index to be exact over 0 to 3000.
    /// </remarks>
    private int Quantized(int exactLength)
    {
        if (_documentLengthQuantization == DocumentLengthQuantization.Exact)
            return exactLength;

        return QuantizedLength(exactLength);
    }

    /// <summary>
    /// The exact lengths, rounded — built once and dropped with the postings, so it cannot go stale
    /// behind a mutation. Null whenever the index reports exact lengths, and then never built.
    /// Published with a volatile write so a reader that observes the publication also observes the
    /// array's contents, the same guarantee <see cref="PostingList.Flat"/> gives its immutable copy.
    /// </summary>
    private int[] QuantizedLengths()
    {
        int[]? quantized = Volatile.Read(ref _quantizedLengthsByOrdinal);

        if (quantized is null)
        {
            int[] exact = _lengthsByOrdinal;

            quantized = new int[exact.Length];

            for (int i = 0; i < exact.Length; i++)
            {
                quantized[i] = QuantizedLength(exact[i]);
            }

            // Two readers can miss and both build; they build identical arrays from an unchanged
            // _lengthsByOrdinal, so the loser is wasted work, never a wrong length.
            Volatile.Write(ref _quantizedLengthsByOrdinal, quantized);
        }

        return quantized;
    }

    /// <inheritdoc />
    public bool TryGetDocument(string documentId, [NotNullWhen(true)] out SearchDocument? document)
    {
        if (_documents.TryGetValue(documentId, out int ordinal))
        {
            // The `!` is not for the assignment, which the out's own type would accept: it is for the
            // [NotNullWhen(true)] postcondition, which the compiler checks here (CS8762 without it).
            // The list's element type is nullable because a removal nulls a slot, not because this
            // path can observe one — an id in _documents names a live ordinal.
            document = _byOrdinal[ordinal]!;
            return true;
        }

        document = null;
        return false;
    }

    /// <inheritdoc />
    public IEnumerable<SearchDocument> GetCandidateDocuments(IReadOnlyList<string> terms)
    {
        ArgumentNullException.ThrowIfNull(terms);

        if (terms.Count == 0 || _postings.Count == 0)
            return Array.Empty<SearchDocument>();

        return terms.Count == 1
            ? EnumerateSingleTerm(terms[0])
            : EnumerateMultiTerm(terms);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The candidate set is identical to <see cref="GetCandidateDocuments"/>; only the order
    /// differs, and the search engine does not depend on it. See
    /// <see cref="IUnorderedCandidateIndex"/> for what the ordering pass costs.
    /// </remarks>
    IEnumerable<SearchDocument> IUnorderedCandidateIndex.GetCandidatesUnordered(IReadOnlyList<string> terms)
    {
        ArgumentNullException.ThrowIfNull(terms);

        if (terms.Count == 0 || _postings.Count == 0)
            return Array.Empty<SearchDocument>();

        // A single term comes out of its posting list in insertion order, which already is the
        // corpus order, so the two paths coincide for it and there is nothing to save.
        return terms.Count == 1
            ? EnumerateSingleTerm(terms[0])
            : EnumerateUnorderedMultiTerm(terms);
    }

    // A single term enumerates its posting list in document-insertion order, which is exactly
    // the corpus order — no candidate set needed, indistinguishable from a full scan.
    private IEnumerable<SearchDocument> EnumerateSingleTerm(string term)
    {
        if (!_postings.TryGetValue(term, out var posting) || posting.ByOrdinal.Count == 0)
            yield break;

        var slots = _byOrdinal;

        foreach (var placed in posting.ByOrdinal.Values)
            yield return slots[placed.Ordinal]!;
    }

    private IEnumerable<SearchDocument> EnumerateMultiTerm(IReadOnlyList<string> terms)
    {
        var candidates = UnionCandidates(terms);

        if (candidates.Count == 0)
            yield break;

        // Re-enumerate the corpus so ties keep the corpus order, performing plain identity
        // lookups (no string hashing) against the local candidate set.
        var slots = _byOrdinal;

        for (int ordinal = 0; ordinal < slots.Count; ordinal++)
        {
            var document = slots[ordinal];

            if (document is not null && candidates.Contains(document))
                yield return document;
        }
    }

    private IEnumerable<SearchDocument> EnumerateUnorderedMultiTerm(IReadOnlyList<string> terms)
    {
        // The union is already deduplicated and complete; the order it comes out in is the
        // posting lists' own, which is what the caller asked for by calling this.
        foreach (var document in UnionCandidates(terms))
            yield return document;
    }

    /// <summary>
    /// Union of the terms' posting lists, each document once, into a set local to this call.
    /// </summary>
    /// <remarks>
    /// The set used to be a shared, epoch-stamped dictionary reused across queries, but that is
    /// a read-vs-read race: two concurrent searches mutate the same map, so one can overwrite
    /// the other's marks and drop (or leak) candidates. The marking state must never outlive
    /// the call, which also keeps it correct across interleaved enumerations.
    /// </remarks>
    private HashSet<SearchDocument> UnionCandidates(IReadOnlyList<string> terms)
    {
        var candidates = new HashSet<SearchDocument>(ReferenceEqualityComparer.Instance);
        var slots = _byOrdinal;

        // Per-query hot path: LINQ Where on these loops would allocate per candidate. // NOSONAR:S3267
        foreach (var term in terms)
        {
            if (_postings.TryGetValue(term, out var posting))
            {
                // Ordinal to document is an array read, so a candidate costs a reference add and a
                // read — no string hash anywhere in the walk. Same invariant as the single-term walk:
                // a posting names a live ordinal, so the `!` is a claim, not a null in disguise.
                foreach (var placed in posting.ByOrdinal.Values)
                    candidates.Add(slots[placed.Ordinal]!);
            }
        }

        return candidates;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The whole of the term-at-a-time pass: resolve the term's list once, then walk it folding
    /// the weight in. No id is hashed anywhere in here — the loop reads a dictionary enumerator,
    /// a term frequency and the length the enumerator already brought into cache.
    /// <para>
    /// Generic over the weight and constrained to a <c>struct</c> on purpose. A
    /// <c>Func</c>-shaped or interface-shaped call here would be an indirect call per posting
    /// entry, which at these volumes costs more than everything else in the loop put together.
    /// </para>
    /// </remarks>
    void IAccumulatingIndex.Accumulate<TWeight>(TWeight weight, ScoreAccumulator accumulator)
    {
        if (!_postings.TryGetValue(weight.Term, out var posting))
            return;

        var flat = FlatFor(posting);

        int[] ordinals = flat.Ordinals;
        int[] frequencies = flat.Frequencies;

        // The hot loop reads the length array directly rather than through DocumentLength, so the
        // quantized lengths have to be an array too. Rounding inside this loop would put an
        // arithmetic sequence on the innermost loop of the whole library for a convention that one
        // caller in one reproduction wants.
        int[] lengths = AccumulationLengths();
        int count = flat.Count;

        for (int i = 0; i < count; i++)
        {
            int ordinal = ordinals[i];
            accumulator.Record(ordinal, weight.Weight(frequencies[i], lengths[ordinal]));
        }
    }

    void IAccumulatingIndex.AccumulateGated<TWeight>(
        TWeight weight, ScoreAccumulator accumulator, OrdinalEligibility? eligibility)
    {
        if (eligibility is null)
        {
            ((IAccumulatingIndex)this).Accumulate(weight, accumulator);
            return;
        }

        if (!_postings.TryGetValue(weight.Term, out var posting))
            return;

        var flat = FlatFor(posting);
        int[] ordinals = flat.Ordinals;
        int[] frequencies = flat.Frequencies;
        int[] lengths = AccumulationLengths();

        for (int i = 0; i < flat.Count; i++)
        {
            int ordinal = ordinals[i];

            if (eligibility.IsEligible(ordinal))
                accumulator.Record(ordinal, weight.Weight(frequencies[i], lengths[ordinal]));
        }
    }

    /// <summary>
    /// The contiguous copy of <paramref name="posting"/>, rebuilt when the corpus has moved under it.
    /// </summary>
    private FlatPosting FlatFor(PostingList posting)
    {
        var flat = posting.Flat;

        if (flat is null || flat.Epoch != _epoch)
        {
            flat = BuildFlatPosting(posting, _epoch);
            posting.PublishFlat(flat);
        }

        return flat;
    }

    /// <summary>The length array the accumulation loops read: the exact one, or the quantized copy.</summary>
    private int[] AccumulationLengths() =>
        _documentLengthQuantization == DocumentLengthQuantization.Exact ? _lengthsByOrdinal : QuantizedLengths();

    /// <inheritdoc />
    int[]? IPostingArrayIndex.LengthsByOrdinal => AccumulationLengths();

    /// <inheritdoc />
    public bool TryGetTermFrequencyBound(string term, out TermFrequencyBound bound)
    {
        ArgumentNullException.ThrowIfNull(term);

        if (_postings.TryGetValue(term, out var posting))
        {
            bound = FlatFor(posting).Bound;
            return true;
        }

        bound = default;
        return false;
    }

    /// <inheritdoc />
    bool IPostingArrayIndex.TryResolvePostingArrays(string term, out PostingArrays postings)
    {
        if (_postings.TryGetValue(term, out var posting))
        {
            var flat = FlatFor(posting);
            postings = new PostingArrays(flat.Ordinals, flat.Frequencies);

            return true;
        }

        postings = default;
        return false;
    }

    /// <inheritdoc />
    bool ISpanPostingArrayIndex.TryResolvePostingArrays(ReadOnlySpan<char> term, out PostingArrays postings)
    {
        if (_spanPostings.TryGetValue(term, out var posting))
        {
            var flat = FlatFor(posting);
            postings = new PostingArrays(flat.Ordinals, flat.Frequencies);

            return true;
        }

        postings = default;
        return false;
    }

    /// <inheritdoc />
    int ISpanAccumulatingIndex.SpanDocumentFrequency(ReadOnlySpan<char> term) =>
        _spanPostings.TryGetValue(term, out var posting) ? posting.ByOrdinal.Count : 0;

    /// <inheritdoc />
    bool ISpanAccumulatingIndex.TryResolvePostings(ReadOnlySpan<char> term, bool withPositions, out PostingView postings)
    {
        if (_spanPostings.TryGetValue(term, out var posting))
        {
            var flat = FlatFor(posting);
            postings = new PostingView(
                flat.Ordinals,
                flat.Frequencies,
                AccumulationLengths(),
                withPositions && _storePositions ? FlatPositionsFor(posting, flat) : null);
            return true;
        }

        postings = default;
        return false;
    }

    /// <summary>
    /// A term's positions flattened to the layout a segment writes: entry by entry, in the flat
    /// ordinals' order, each entry's occurrences ascending.
    /// </summary>
    /// <remarks>
    /// Built on demand, because only a segment write reads it: the accumulation path never touches
    /// <see cref="PostingView.Positions"/>, and building it per term would put the corpus's whole
    /// position count through the collector on every head query.
    /// </remarks>
    private int[] FlatPositionsFor(PostingList posting, FlatPosting flat)
    {
        // Positions are already flattened in ordinal order inside the published copy, so this
        // path no longer walks ByDocument. The shared array is immutable once published.
        return flat.Positions;
    }

    /// <inheritdoc />
    void ISpanAccumulatingIndex.AccumulateResolved<TWeight>(
        in PostingView postings,
        TWeight weight,
        ScoreAccumulator accumulator)
    {
        var ordinals = postings.Ordinals;
        var frequencies = postings.Frequencies;
        var lengths = postings.Lengths;
        int count = postings.Count;

        for (int i = 0; i < count; i++)
        {
            int ordinal = ordinals[i];
            accumulator.Record(ordinal, weight.Weight(frequencies[i], lengths[ordinal]));
        }
    }

    void ISpanAccumulatingIndex.AccumulateResolvedGated<TWeight>(
        in PostingView postings,
        TWeight weight,
        ScoreAccumulator accumulator,
        OrdinalEligibility? eligibility)
    {
        if (eligibility is null)
        {
            ((ISpanAccumulatingIndex)this).AccumulateResolved(postings, weight, accumulator);
            return;
        }

        var ordinals = postings.Ordinals;
        var frequencies = postings.Frequencies;
        var lengths = postings.Lengths;
        int count = postings.Count;

        for (int i = 0; i < count; i++)
        {
            int ordinal = ordinals[i];

            if (eligibility.IsEligible(ordinal))
                accumulator.Record(ordinal, weight.Weight(frequencies[i], lengths[ordinal]));
        }
    }

    /// <summary>
    /// The contiguous copy of one posting list, ordered by document ordinal.
    /// </summary>
    /// <remarks>
    /// Sorting is what turns the accumulator's scatter into a mostly sequential one: the ordinals
    /// come out of the dictionary in hash order, which is close to random, and walking them in
    /// ordinal order lets the score writes sweep forward through the buffer instead of jumping
    /// across it. The sort also means the touched-ordinal list a search produces is ascending, so
    /// two runs over the same corpus visit the same documents in the same order.
    /// </remarks>
    private FlatPosting BuildFlatPosting(PostingList posting, int epoch)
    {
        int count = posting.ByOrdinal.Count;
        var entries = new (int Ordinal, int Frequency, int[] Positions)[count];

        int i = 0;
        foreach (var placed in posting.ByOrdinal.Values)
        {
            entries[i] = (placed.Ordinal, placed.Count, placed.ToArray());
            i++;
        }

        Array.Sort(entries, (a, b) => a.Ordinal.CompareTo(b.Ordinal));

        var ordinals = new int[count];
        var frequencies = new int[count];
        var offsets = new int[count + 1];
        int total = 0;
        for (i = 0; i < count; i++)
        {
            ordinals[i] = entries[i].Ordinal;
            frequencies[i] = entries[i].Frequency;
            offsets[i] = total;
            total += entries[i].Frequency;
        }
        offsets[count] = total;

        // A positionless index still builds this flat posting for frequencies and bounds, but it
        // must not publish a zero-filled array as though those were real positions.
        var positions = _storePositions ? new int[total] : [];
        int at = 0;
        if (_storePositions)
        {
            for (i = 0; i < count; i++)
            {
                entries[i].Positions.CopyTo(positions, at);
                at += entries[i].Frequency;
            }
        }

        // The bound is read against the same length array the accumulation loops read, so a
        // quantized-length index bounds the scores it actually produces rather than the exact ones.
        var bound = TermFrequencyBound.Measure(ordinals, frequencies, AccumulationLengths());

        return new FlatPosting(epoch, ordinals, frequencies, offsets, positions, bound);
    }

    /// <inheritdoc />
    public int OrdinalSpace => _byOrdinal.Count;

    /// <inheritdoc />
    public SearchDocument? DocumentAt(int ordinal) =>
        ordinal >= 0 && ordinal < _byOrdinal.Count ? _byOrdinal[ordinal] : null;

    /// <inheritdoc />
    public int OrdinalOf(string documentId) =>
        documentId is not null && _documents.TryGetValue(documentId, out int ordinal) ? ordinal : -1;

    /// <inheritdoc />
    public TextIndexStatistics GetStatistics() => TextIndexStatistics.From(this);

    /// <inheritdoc />
    /// <remarks>
    /// The default field always comes first, the named ones after it in ordinal order, so the
    /// sequence is stable across runs and safe to assert on.
    /// </remarks>
    public IReadOnlyCollection<string> Fields
    {
        get
        {
            // The default field lives in the same map as the named ones, so it has to be filtered
            // out here rather than prepended blindly — it is not in `named`.
            if (_fieldLengths.Count == 0)
                return [TextFields.Default];

            var named = _fieldLengths.Keys
                .Where(name => name != TextFields.Default)
                .Order(StringComparer.Ordinal)
                .ToArray();

            var fields = new string[named.Length + 1];
            fields[0] = TextFields.Default;
            named.CopyTo(fields, 1);
            return fields;
        }
    }

    /// <summary>
    /// Implements <see cref="IFieldStatisticsIndex"/>: this index always tracks per-field statistics.
    /// </summary>
    public int FieldTermFrequency(string documentId, string field, string term)
    {
        ArgumentException.ThrowIfNullOrEmpty(documentId);
        TextFields.Validate(field, nameof(field));
        ArgumentNullException.ThrowIfNull(term);

        bool defaultField = field.Length == 0;
        int fieldId;

        if (defaultField)
        {
            fieldId = DefaultFieldId;
        }
        else if (!_fieldIds.TryGetValue(field, out fieldId))
        {
            return 0;
        }

        if (!_documents.TryGetValue(documentId, out int ordinal) ||
            !_postings.TryGetValue(term, out var posting))
        {
            return 0;
        }

        if (!defaultField)
            return posting.GetNamedFieldTermFrequency(ordinal, fieldId);

        return posting.ByOrdinal.TryGetValue(ordinal, out var entry)
            ? posting.GetFieldTermFrequency(ordinal, fieldId, entry.Count)
            : 0;
    }

    /// <inheritdoc />
    public int FieldLength(string documentId, string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(documentId);
        TextFields.Validate(field, nameof(field));

        return _documents.TryGetValue(documentId, out int ordinal) &&
               _fieldLengths.TryGetValue(field, out var lengths) &&
               lengths.TryGetValue(ordinal, out int length)
            ? length
            : 0;
    }

    /// <inheritdoc />
    public double AverageFieldLength(string field)
    {
        TextFields.Validate(field, nameof(field));

        if (!_fieldLengths.TryGetValue(field, out var lengths) || lengths.Count == 0)
            return 0;

        return (double)(_fieldTotalTokens.TryGetValue(field, out long total) ? total : 0)
            / lengths.Count;
    }

    /// <inheritdoc />
    public int FieldDocumentFrequency(string field, string term)
    {
        TextFields.Validate(field, nameof(field));
        ArgumentNullException.ThrowIfNull(term);

        int fieldId;
        if (field.Length == 0)
        {
            fieldId = DefaultFieldId;
        }
        else if (!_fieldIds.TryGetValue(field, out fieldId))
        {
            return 0;
        }

        return _postings.TryGetValue(term, out var posting)
            ? posting.GetFieldDocumentFrequency(fieldId)
            : 0;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The postings hold absolute document positions; a field's own run is
    /// <c>[start, start + length)</c>, recorded when the document was indexed. The returned list is
    /// a copy (the field's positions are not contiguous in the flat posting), and it is empty when
    /// the document does not carry the field or the term is not in it.
    /// </remarks>
    public IReadOnlyList<int> FieldTermPositions(string documentId, string field, string term)
    {
        ArgumentException.ThrowIfNullOrEmpty(documentId);
        TextFields.Validate(field, nameof(field));
        ArgumentNullException.ThrowIfNull(term);

        if (!_documents.TryGetValue(documentId, out int ordinal) ||
            !_fieldStarts.TryGetValue(field, out var starts) ||
            !starts.TryGetValue(ordinal, out int start) ||
            !_fieldLengths.TryGetValue(field, out var lengths) ||
            !lengths.TryGetValue(ordinal, out int length) ||
            length == 0)
        {
            return Array.Empty<int>();
        }

        if (!_storePositions)
        {
            var tokens = _tokens.TryGetValue(documentId, out var t) ? t : null;
            if (tokens is null) return Array.Empty<int>();
            int lazyEnd = start + length;
            var lazyInside = new List<int>(4);
            for (int p = 0; p < tokens.Count; p++)
            {
                if (p >= start && p < lazyEnd && tokens[p] == term)
                    lazyInside.Add(p);
            }
            return lazyInside.Count == 0 ? (IReadOnlyList<int>)Array.Empty<int>() : lazyInside;
        }

        if (!_postings.TryGetValue(term, out var posting) ||
            !posting.ByOrdinal.TryGetValue(ordinal, out var placed))
        {
            return Array.Empty<int>();
        }

        int end = start + length;
        List<int>? inside = null;

        foreach (int position in placed)
        {
            if (position >= start && position < end)
                (inside ??= new List<int>(2)).Add(position);
        }

        return inside ?? (IReadOnlyList<int>)Array.Empty<int>();
    }
}
/// <summary>
/// Which document count divides the corpus token count when <see cref="InMemoryTextIndex.AverageDocumentLength"/>
/// is computed.
/// </summary>
public enum AverageLengthDivisor
{
    /// <summary>Every indexed document, including one that holds no term. The library's default.</summary>
    AllDocuments = 0,

    /// <summary>
    /// Only the documents that hold at least one term <b>as the index stores the length</b>, and the
    /// total is the sum of those stored lengths rather than the exact ones. Default: see
    /// <see cref="InMemoryTextIndex"/>.
    /// </summary>
    /// <remarks>
    /// The two settings of <see cref="DocumentLengthQuantization"/> make these three conventions differ
    /// by more than the one part in ten thousand the divisor choice is worth, and the difference is not a
    /// rounding detail. Measured on BEIR ArguAna against the reference implementation's own index, read
    /// out of it rather than assumed: its average document length is <b>108.372651</b>, the mean of the
    /// decoded one-byte lengths (939,916 over 8,673 documents). The mean of the exact lengths is
    /// <b>111.786925</b> — 3.05% higher — so an index that stores quantized lengths and averages the
    /// exact ones is scoring with a length normalisation no implementation uses.
    /// </remarks>
    NonEmptyDocumentsStoredLengths = 2,

    /// <summary>
    /// Only the documents that hold at least one term. The convention the published BM25 baselines
    /// use, so a corpus with an empty document and a target produced under that convention need it.
    /// </summary>
    NonEmptyDocuments = 1,
}

/// <summary>
/// How <see cref="InMemoryTextIndex.DocumentLength"/> reports a document's length.
/// </summary>
/// <remarks>
/// Internal because it is not a setting a caller might reasonably want. <c>OneByte</c> does not
/// report a length more precisely or less precisely — it reports a <em>different quantity</em>, and
/// nothing about the call site says which of the two it is comparing against. A public option here
/// would let a caller depend on a unit whose meaning depends on how an index was built, which is
/// the kind of dependency that surfaces as a wrong number rather than as a compile error. It stays
/// reachable from the evaluation harness, which is the only thing that has a reason to want it.
/// </remarks>
internal enum DocumentLengthQuantization
{
    /// <summary>
    /// The length the tokenizer produced, unrounded. The default, and the only one of the two that is
    /// a measurement of anything.
    /// </summary>
    Exact = 0,

    /// <summary>
    /// The length rounded down to the nearest value an index storing one byte per document can
    /// represent.
    /// </summary>
    /// <remarks>
    /// Not an improvement: it is a rounding, it always rounds down, and it makes scores slightly
    /// higher. It exists for one purpose — a caller reproducing a figure published by an
    /// implementation that stores lengths this way gets a different ranking unless their lengths are
    /// rounded the same way, and a difference in ranking is not a difference anyone can argue away.
    /// Measured on BEIR ArguAna at k1=0.9 and b=0.4, it moves BM25 nDCG@10 by about -0.006 and
    /// recall@100 by about -0.002, so it is worse by both measures here.
    /// </remarks>
    OneByte = 1,
}
