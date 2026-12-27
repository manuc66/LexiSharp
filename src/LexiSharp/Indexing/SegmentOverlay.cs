using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Indexing;

/// <summary>
/// The live half of a chain: documents added since the last commit, and their postings.
/// </summary>
/// <remarks>
/// <para>
/// A segment is written once and read many times, so a write cannot land in one. It lands here, and
/// this is what makes the overlay a *live* index rather than a segment: an <c>Add</c> is a tokenization
/// and a dictionary write, not the about 0.9 s and 126 MB a segment write costs at 40,000 documents
/// (measured). What that buys is immediate visibility; what it costs is that nothing here is durable
/// until a <c>Commit</c> flushes it into a segment.
/// </para>
/// <para>
/// <b>The overlay is bounded by a threshold, and the threshold is measured.</b> Reading a query from an
/// overlay costs 2.4-2.6 µs a document and is linear in the overlay's size, so an overlay of 1,000
/// documents is <b>3.83×</b> and one of 10,000 is <b>32.4×</b> the same documents written into a
/// segment. The overlay is a place writes wait, not a place they stay; a caller flushes it when it
/// passes a few hundred documents.
/// </para>
/// <para>
/// Ordinals are handed out from a counter that starts where the segments end, and a freed ordinal is
/// reused before the counter grows — the same rule <c>InMemoryTextIndex</c> follows, so the ordinal
/// space tracks the live overlay rather than every document it has ever held. The accumulator is rented
/// at the chain's ordinal space per search, so unbounded growth there would be a per-query tax.
/// </para>
/// <para>
/// Postings are appended in insertion order, which is ascending ordinal order because a document's
/// ordinal is handed out before its terms are indexed. That is the order the fold must see: a segment's
/// blocks ascend by ordinal and so do the entries inside them, and the accumulator's first touch is a
/// write while every later touch is an add, so the sums are bit-identical to the in-memory index's.
/// </para>
/// </remarks>
internal sealed class SegmentOverlay
{
    private readonly ITokenizer _tokenizer;
    private readonly List<SearchDocument?> _documents = [];

    /// <summary>
    /// Every term's positions, in the same order as that term's <see cref="TermPositions.Postings"/> entries: entry
    /// <c>i</c> owns the next <c>Frequencies[i]</c> of them.
    /// </summary>
    /// <remarks>
    /// Term-major, because a segment write is: the writer resolves one term at a time and wants that
    /// term's positions. Kept document-major instead — the natural shape when a document is added — the
    /// write's transpose became a scan of every document once per term it holds, and measured at 20,632
    /// ms of CPU for one 100,000-document commit against 948 ms from a segment: 22x, and two thirds of
    /// the commit. The two layouts hold the same values; this is the one the reader asks for.
    /// </remarks>
    private readonly Dictionary<string, TermPositions> _positionsByTerm = new(StringComparer.Ordinal);

    /// <summary>
    /// Looks a term up without materializing it, so a document's tokens cost a reference each rather
    /// than a string each.
    /// </summary>
    /// <remarks>
    /// The tokenizer allocates a string per token and this store keeps one per distinct term, so the
    /// other 12.3M of a 100,000-document build were created and immediately dropped — measured at
    /// 69.81% of the build's CPU in the collector. A term is materialized here only when it is new,
    /// which is once per vocabulary entry.
    /// </remarks>
    private readonly Dictionary<string, TermPositions>.AlternateLookup<ReadOnlySpan<char>> _spanPositions;

    /// <summary>The destination one run's normalized terms are written into, grown as needed.</summary>
    private NormalizedTerm[] _normalized = new NormalizedTerm[256];

    /// <summary>The body's normalized terms, kept while the fields are probed so the body is tokenized once.</summary>
    private NormalizedTerm[] _bodyTerms = new NormalizedTerm[256];

    /// <summary>
    /// Scratch for the terms one document touched. The overlay is single-writer, and this used to be a
    /// fresh array of the document's token count per <c>Add</c> — 20 MB over the 20k x 124 corpus.
    /// </summary>
    private TermPositions[] _touched = new TermPositions[256];

    /// <summary>
    /// One term's state in the overlay: its positions, and where the document being added stopped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The positions are term-major and in the same order as <see cref="TermPositions.Postings"/>' entries for the
    /// term, so a look-up is a slice. <see cref="CurrentFrequency"/> is the count for the document
    /// <see cref="LastOrdinal"/> names, which is what lets <see cref="Add"/> write that document's
    /// posting entry without a second pass over its terms.
    /// </para>
    /// <para>
    /// Before this, <c>Add</c> allocated a <c>Dictionary&lt;string, int&gt;</c> per document to count
    /// them, filled it with a hashed insert per token, and walked the document's terms again to read it
    /// back. Measured at 100,000 documents that was 11,912 ms of CPU against 904 ms for tokenizing the
    /// same corpus: 93% of building an overlay was the bookkeeping around the tokens, and most of it was
    /// that dictionary.
    /// </para>
    /// </remarks>
    private sealed class TermPositions(string term)
    {
        /// <summary>The term, so a touched entry can be written without looking it up again.</summary>
        public string Term { get; } = term;

        /// <summary>The term's positions, ascending within a document and grouped by document.</summary>
        public PooledList<int> Positions { get; } = new();

        /// <summary>This term's postings in the overlay, ascending by ordinal.</summary>
        public PooledList<(int Ordinal, int Frequency)> Postings { get; } = new();

        /// <summary>The last document this term was seen in, or <c>-1</c>.</summary>
        public int LastOrdinal { get; set; } = -1;

        /// <summary>How many times the term occurs in <see cref="LastOrdinal"/>.</summary>
        public int CurrentFrequency { get; set; }
    }

    /// <summary>
    /// A growable list backed by pooled arrays once it leaves the small capacities. The overlay keeps
    /// one positions and one postings list per term; with 100,000 terms the old <see cref="List{T}"/>
    /// doubling copied every term's arrays all the way up and left every old array for the collector —
    /// measured as the largest remaining allocation of a store build. Arrays of 16 elements or more are
    /// returned to <see cref="ArrayPool{T}"/> on growth and released when a term leaves the overlay;
    /// 4- and 8-element arrays stay plain so a rare term pays no more than the list it replaced.
    /// </summary>
    private sealed class PooledList<T> : IReadOnlyList<T>
        where T : unmanaged
    {
        private const int PooledMinimumLength = 16;

        private T[]? _items;

        public int Count { get; private set; }

        public T this[int index] => _items![index];

        public void Add(T item)
        {
            EnsureCapacity(Count + 1);
            _items![Count++] = item;
        }

        public void Insert(int index, T item)
        {
            if (index == Count)
            {
                Add(item);
                return;
            }

            EnsureCapacity(Count + 1);

            if (index < Count)
                Array.Copy(_items!, index, _items!, index + 1, Count - index);

            _items![index] = item;
            Count++;
        }

        /// <summary>
        /// Moves the last <paramref name="count"/> items to <paramref name="index"/>, shifting
        /// everything between them right. Used when a document reuses a freed ordinal below the
        /// last posting already in the list: its positions were appended during tokenization and
        /// must travel with the posting to the ordered slot.
        /// </summary>
        public void MoveTailTo(int index, int count)
        {
            int tailStart = Count - count;

            if (count <= 0 || index >= tailStart)
                return;

            T[] rented = ArrayPool<T>.Shared.Rent(count);

            try
            {
                Array.Copy(_items!, tailStart, rented, 0, count);
                Array.Copy(_items!, index, _items!, index + count, tailStart - index);
                Array.Copy(rented, 0, _items!, index, count);
            }
            finally
            {
                ArrayPool<T>.Shared.Return(rented);
            }
        }

        private void EnsureCapacity(int capacity)
        {
            if (_items is null)
            {
                _items = Allocate(Math.Max(4, capacity));
                return;
            }

            if (capacity <= _items.Length)
                return;

            int length = Math.Max(capacity, _items.Length * 2);
            T[] larger = Allocate(length);
            Array.Copy(_items, larger, Count);
            Return(_items);
            _items = larger;
        }

        public void RemoveAt(int index) => RemoveRange(index, 1);

        public void RemoveRange(int index, int count)
        {
            if (count <= 0)
                return;

            int end = index + count;

            if (end < Count)
                Array.Copy(_items!, end, _items!, index, Count - end);

            Count -= count;
        }

        /// <summary>Returns the backing array to the pool when the term disappears from the overlay.</summary>
        public void Release()
        {
            if (_items is not null)
            {
                Return(_items);
                _items = null;
            }

            Count = 0;
        }

        public IEnumerator<T> GetEnumerator() =>
            ((IEnumerable<T>)new ArraySegment<T>(_items ?? Array.Empty<T>(), 0, Count)).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private static T[] Allocate(int capacity) =>
            capacity >= PooledMinimumLength
                ? ArrayPool<T>.Shared.Rent(capacity)
                : new T[capacity];

        private static void Return(T[] items)
        {
            if (items.Length >= PooledMinimumLength)
                ArrayPool<T>.Shared.Return(items);
        }
    }
    private readonly List<int> _free = [];
    private readonly List<int> _lengths = [];
    private readonly Dictionary<string, int> _ordinals = new(StringComparer.Ordinal);

    /// <summary>The terms each overlay-local ordinal carries, so a removal drops exactly those postings.</summary>
    private readonly List<string[]> _termsByOrdinal = [];

    private int _live;
    private int _tokens;

    public SegmentOverlay(ITokenizer? tokenizer = null)
    {
        _tokenizer = tokenizer ?? Tokenizer.Default;
        _spanPositions = _positionsByTerm.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>Documents the overlay holds.</summary>
    public int Count => _live;

    /// <summary>Tokens the overlay's documents hold, for the corpus statistics.</summary>
    public long TokenCount => _tokens;

    /// <summary>Ordinal capacity handed out so far, including freed slots.</summary>
    public int OrdinalCapacity => _documents.Count;

    /// <summary>The document at an overlay-local ordinal, or <c>null</c> when that slot is free.</summary>
    public SearchDocument? DocumentAt(int ordinal) =>
        ordinal >= 0 && ordinal < _documents.Count ? _documents[ordinal] : null;

    /// <summary>The overlay-local ordinal of a live document, or <c>-1</c>.</summary>
    public int OrdinalOf(string documentId) =>
        documentId is not null && _ordinals.TryGetValue(documentId, out int ordinal) ? ordinal : -1;

    /// <summary>The token count of the document at an overlay-local ordinal.</summary>
    public int LengthAt(int ordinal) => _lengths[ordinal];

    /// <summary>
    /// Every overlay-local document length, indexed by overlay-local ordinal — the overlay's own
    /// array, not a copy.
    /// </summary>
    /// <remarks>
    /// The accumulation pass needs a length per posting entry and reads it by ordinal. It used to be
    /// handed a fresh <c>int[]</c> the chain built from these values on every query, which is a copy of
    /// an array the overlay already owns; a span over the list is the same values with no copy. Valid
    /// until the overlay is written to, which an accumulation never does.
    /// </remarks>
    public ReadOnlySpan<int> Lengths => CollectionsMarshal.AsSpan(_lengths);

    /// <summary>
    /// Adds or replaces a document, and returns the overlay-local ordinal it now holds.
    /// </summary>
    /// <remarks>
    /// Replacing removes the document's existing postings first, so a term it no longer carries stops
    /// matching and one it now carries starts — without that, a replaced document would score under both
    /// its old and its new text.
    /// </remarks>
    public int Add(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        int ordinal;

        if (_ordinals.TryGetValue(document.Id, out ordinal))
        {
            RemovePostings(ordinal);
            // Replacing keeps the ordinal but not its old token count: without this subtraction the
            // overlay's TokenCount and the chain's AverageDocumentLength keep the previous revision's
            // length forever, moving every surviving BM25 score.
            _tokens -= _lengths[ordinal];
            _lengths[ordinal] = 0;
        }
        else
        {
            ordinal = _free.Count > 0 ? _free[^1] : _documents.Count;

            if (_free.Count > 0)
            {
                _free.RemoveAt(_free.Count - 1);
            }
            else
            {
                _documents.Add(null);
                _lengths.Add(0);
                _termsByOrdinal.Add([]);
            }

            _ordinals[document.Id] = ordinal;
            _live++;
        }

        _documents[ordinal] = document;

        // The flat view is the union of the body and every text field, exactly as the in-memory index
        // builds it: a term that only appears in a title must still be reachable, and a document's
        // length for length normalisation is the union's, not the body's. Tokenizing the body alone
        // loses the field-only terms from the dictionary and shortens every length — which moves every
        // score the document takes. The positions the in-memory index records are not recorded here,
        // because a segment holds none; the term multiset and the total length are what the fold reads.
        // The document's tokens, in order — _termsByOrdinal reads it — and the entries this document
        // touched, so the posting entries below need no look-up at all. Both are arrays sized by the
        // tokenization rather than lists that grow: a list and its ToArray were two allocations per
        // document for one array's worth of values, 200,000 of them over a 100,000-document build.
        if (!AddSpans(document, ordinal, out string[] allTerms, out int touchedCount))
            AddStrings(document, ordinal, out allTerms, out touchedCount);

        _lengths[ordinal] = allTerms.Length;
        _tokens += allTerms.Length;

        // The index's shared instances, not the tokenizer's: the array holds the entries' own strings,
        // so it is the document's term list rather than a copy of it.
        _termsByOrdinal[ordinal] = allTerms;

        // One entry per (term, document), carrying the number of occurrences — not one entry per
        // occurrence. The accumulator's first touch writes and every later touch adds, so per-occurrence
        // entries would sum to the right term frequency; the score would still be wrong, because BM25's
        // saturation is not linear. weight(1) + weight(1) is not weight(2): measured on the parity
        // fixture, a document holding a term twice scored 0.4722 through one entry of frequency 2 and
        // 0.6611 through two entries of frequency 1. Every walk over these lists — the fold, the
        // document frequency, the corpus frequency — therefore expects at most one entry per document.
        var touched = _touched;

        for (int i = 0; i < touchedCount; i++)
        {
            var entry = touched[i];
            int frequency = entry.CurrentFrequency;
            var postings = entry.Postings;

            if (postings.Count == 0 || postings[postings.Count - 1].Ordinal < ordinal)
            {
                postings.Add((ordinal, frequency));
                continue;
            }

            // A freed ordinal below the last stored one makes this a sorted insertion, not an
            // append. Positions were appended in token order, so move that document's block to the
            // same slot or RemovePostings/CollectGlobalPostings would pair the wrong positions with
            // the postings.
            int at = 0;
            int positionOffset = 0;

            while (at < postings.Count && postings[at].Ordinal < ordinal)
            {
                positionOffset += postings[at].Frequency;
                at++;
            }

            entry.Positions.MoveTailTo(positionOffset, frequency);
            postings.Insert(at, (ordinal, frequency));
        }

        Array.Clear(touched, 0, touchedCount);

        return ordinal;
    }

    private TermPositions[] EnsureTouched(int count)
    {
        if (_touched.Length < count)
            _touched = new TermPositions[Math.Max(count, _touched.Length * 2)];

        return _touched;
    }

    /// <summary>Removes the document with this id, and returns whether it was here.</summary>
    public bool Remove(string documentId)
    {
        if (documentId is null || !_ordinals.TryGetValue(documentId, out int ordinal))
            return false;

        RemovePostings(ordinal);

        _tokens -= _lengths[ordinal];
        _lengths[ordinal] = 0;
        _documents[ordinal] = null;
        _ordinals.Remove(documentId);
        _free.Add(ordinal);
        _live--;

        return true;
    }

    /// <summary>Whether this overlay holds the term, and its postings if it does.</summary>
    public bool TryGetPostings(string term, [NotNullWhen(true)] out IReadOnlyList<(int Ordinal, int Frequency)>? postings)
    {
        if (term is not null && _positionsByTerm.TryGetValue(term, out var entry))
        {
            postings = entry.Postings;
            return true;
        }

        postings = null;
        return false;
    }

    /// <summary>Every term the overlay holds, in unspecified order.</summary>
    public IEnumerable<string> Terms => _positionsByTerm.Keys;

    /// <summary>Number of distinct terms the overlay holds.</summary>
    internal int TermCount => _positionsByTerm.Count;

    /// <summary>
    /// A sorted snapshot of the overlay's terms, when the overlay is the whole vocabulary of a chain
    /// about to be written. One array instead of a list that grows while keys are copied and then a
    /// second copy to return the array.
    /// </summary>
    internal string[] CollectSortedTerms()
    {
        var terms = new string[_positionsByTerm.Count];
        int at = 0;

        foreach (string term in _positionsByTerm.Keys)
            terms[at++] = term;

        Array.Sort(terms, StringComparer.Ordinal);

        return terms;
    }

    /// <summary>
    /// Writes this overlay's postings for <paramref name="term"/> into <paramref name="destination"/>
    /// as chain-wide ordinals, and returns how many it wrote.
    /// </summary>
    public int CollectGlobalOrdinals(string term, int offset, Span<int> destination)
    {
        if (!_positionsByTerm.TryGetValue(term, out var entry))
            return 0;

        var postings = entry.Postings;
        int written = 0;

        for (int i = 0; i < postings.Count; i++)
        {
            if (written == destination.Length)
                throw new ArgumentException("the destination is smaller than the term's postings", nameof(destination));

            destination[written++] = postings[i].Ordinal + offset;
        }

        return written;
    }

    /// <summary>
    /// Writes this overlay's postings for <paramref name="term"/> into <paramref name="ordinals"/> and
    /// <paramref name="frequencies"/> as chain-wide ordinals, and returns how many it wrote.
    /// </summary>
    public void CollectGlobalPostings(
        ReadOnlySpan<char> term,
        int offset,
        List<int> ordinals,
        List<int> frequencies,
        List<int>? positions = null)
    {
        if (!_spanPositions.TryGetValue(term, out var entry))
            return;

        var postings = entry.Postings;

        if (positions is null)
        {
            for (int i = 0; i < postings.Count; i++)
            {
                var (ordinal, frequency) = postings[i];
                ordinals.Add(ordinal + offset);
                frequencies.Add(frequency);
            }

            return;
        }

        // The positions are already this term's, in entry order: the copy is the look-up.
        var termPositions = entry.Positions;
        int at = 0;

        for (int i = 0; i < postings.Count; i++)
        {
            var (ordinal, frequency) = postings[i];
            ordinals.Add(ordinal + offset);
            frequencies.Add(frequency);

            for (int k = 0; k < frequency; k++)
                positions.Add(termPositions[at++]);
        }
    }

    /// <summary>The token count of the document with this id, or 0.</summary>
    public int LengthOf(string documentId) =>
        _ordinals.TryGetValue(documentId, out int ordinal) ? _lengths[ordinal] : 0;

    /// <summary>The terms of the document with this id, in document order.</summary>
    /// <remarks>
    /// The union the document was indexed with, body then fields, read from the list this overlay
    /// already holds — so it costs no tokenization and cannot disagree with the postings it wrote.
    /// </remarks>
    public IReadOnlyList<string> TermsOf(string documentId) =>
        _ordinals.TryGetValue(documentId, out int ordinal)
            ? _termsByOrdinal[ordinal]
            : [];

    /// <summary>Positions of the term in the document with this id, in document order.</summary>
    /// <remarks>
    /// Recomputed from the stored document, over the same field layout the postings were written
    /// with, so a term that occurs in a title reports the title's positions too.
    /// </remarks>
    public IReadOnlyList<int> PositionsOf(string documentId, string term)
    {
        if (!_ordinals.TryGetValue(documentId, out int ordinal))
            return [];

        // The overlay nulls a slot and drops its postings together, so an ordinal it still names holds
        // its document. Saying that beats a NullReferenceException if it ever stops being true.
        var document = _documents[ordinal]
            ?? throw new InvalidOperationException(
                $"the overlay holds ordinal {ordinal} for '{documentId}', which has no document behind it");

        var positioned = PositionedFields.Positioned(_tokenizer, document);
        var positions = new List<int>();

        for (int i = 0; i < positioned.Count; i++)
        {
            if (string.Equals(positioned[i].Term, term, StringComparison.Ordinal))
                positions.Add(positioned[i].Position);
        }

        return positions;
    }

    /// <summary>The overlay's terms starting with a prefix. The overlay is small by construction.</summary>
    public IEnumerable<string> TermsWithPrefix(string prefix)
    {
        foreach (string term in _positionsByTerm.Keys)
        {
            if (term.StartsWith(prefix, StringComparison.Ordinal))
                yield return term;
        }
    }

    /// <summary>How many times the term appears in the document with this id.</summary>
    public int TermFrequency(string documentId, string term) =>
        _ordinals.TryGetValue(documentId, out int ordinal)
            ? _termsByOrdinal[ordinal].Count(t => string.Equals(t, term, StringComparison.Ordinal))
            : 0;

    /// <summary>How many posting entries the overlay holds for the term — one per occurrence.</summary>
    public int CountPostings(string term) =>
        term is not null && _positionsByTerm.TryGetValue(term, out var entry) ? entry.Postings.Count : 0;

    /// <summary>Total occurrences of the term across the overlay.</summary>
    public int CorpusFrequency(string term)
    {
        int total = 0;

        if (term is not null && _positionsByTerm.TryGetValue(term, out var entry))
        {
            for (int i = 0; i < entry.Postings.Count; i++)
                total += entry.Postings[i].Frequency;
        }

        return total;
    }

    /// <summary>
    /// Folds the term's postings into <paramref name="accumulator"/>, each entry recorded at
    /// <c>overlayLocalOrdinal + <paramref name="offset"/></c>. <paramref name="lengths"/> is indexed by
    /// <b>overlay-local</b> ordinal: the chain owns the length array of the segments' part of the
    /// ordinal space, and the overlay owns the tail.
    /// </summary>
    public void Accumulate<TWeight>(
        TWeight weight,
        ScoreAccumulator accumulator,
        int offset,
        ReadOnlySpan<int> lengths)
        where TWeight : struct, IPostingWeight
    {
        if (!_positionsByTerm.TryGetValue(weight.Term, out var entry))
            return;

        var postings = entry.Postings;

        for (int i = 0; i < postings.Count; i++)
        {
            var (ordinal, frequency) = postings[i];

            accumulator.Record(ordinal + offset, weight.Weight(frequency, lengths[ordinal]));
        }
    }

    /// <summary>Gated fold at the chain offset.</summary>
    public void AccumulateGated<TWeight>(
        TWeight weight,
        ScoreAccumulator accumulator,
        int offset,
        ReadOnlySpan<int> lengths,
        OrdinalEligibility eligibility)
        where TWeight : struct, IPostingWeight
    {
        if (!_positionsByTerm.TryGetValue(weight.Term, out var entry))
            return;

        var postings = entry.Postings;

        for (int i = 0; i < postings.Count; i++)
        {
            var (ordinal, frequency) = postings[i];
            int global = ordinal + offset;

            if (eligibility.IsEligible(global))
                accumulator.Record(global, weight.Weight(frequency, lengths[ordinal]));
        }
    }

    /// <summary>How many of this term's postings the overlay holds, for <c>DocumentFrequency</c>.</summary>
    public int DocumentFrequency(string term) =>
        term is not null && _positionsByTerm.TryGetValue(term, out var entry) ? CountDistinct(entry.Postings) : 0;

    /// <summary>
    /// The largest frequency and the smallest document length this term has in the overlay, which is
    /// what a scorer bounds its contribution with.
    /// </summary>
    /// <remarks>
    /// A linear walk of the term's entries, unlike a segment's O(1) dictionary read. The overlay is
    /// bounded by the commit threshold and is the part a caller flushes, so this is the size that can
    /// afford it; a larger structure would store the pair at write time.
    /// </remarks>
    public bool TryGetTermFrequencyBound(string term, out TermFrequencyBound bound)
    {
        if (term is null || !_positionsByTerm.TryGetValue(term, out var entry) || entry.Postings.Count == 0)
        {
            bound = default;

            return false;
        }

        var postings = entry.Postings;
        int maxFrequency = 0;
        int minLength = int.MaxValue;

        for (int i = 0; i < postings.Count; i++)
        {
            var (ordinal, frequency) = postings[i];

            if (frequency > maxFrequency)
                maxFrequency = frequency;

            int length = _lengths[ordinal];

            if (length < minLength)
                minLength = length;
        }

        bound = new TermFrequencyBound(maxFrequency, minLength);

        return true;
    }

    private static int CountDistinct(IReadOnlyList<(int Ordinal, int Frequency)> postings)
    {
        // Ascending by ordinal, so a run of equal ordinals is one document.
        int documents = 0;
        int previous = -1;

        for (int i = 0; i < postings.Count; i++)
        {
            if (postings[i].Ordinal == previous)
                continue;

            previous = postings[i].Ordinal;
            documents++;
        }

        return documents;
    }

    /// <summary>Drops every posting the document at this ordinal holds.</summary>
    /// <summary>
    /// Records the document's tokens through the span tokenizer, which names each term as a slice of the
    /// text it came from. Returns <c>false</c> when the analysis cannot be served that way — a stemmer,
    /// a stop list, an n-gram pass — and writes nothing, so the caller can use the string path instead.
    /// </summary>
    /// <remarks>
    /// The run layout is the string path's: the body at position zero, then each text field after
    /// <see cref="TextFields.PositionGap"/>. It is asserted against the string path rather than assumed —
    /// see SpanTokenizationParityTests — because a stored position that disagrees with the one
    /// GetTermPositions recomputes is a store that answers a different question than it indexed.
    /// </remarks>
    private bool AddSpans(
        SearchDocument document,
        int ordinal,
        out string[] allTerms,
        out int touchedCount)
    {
        allTerms = [];
        touchedCount = 0;

        if (_tokenizer is not ISpanTokenizer tokenizer)
            return false;

        var fields = document.TextFields is { Count: > 0 } present ? present : null;

        // The body is tokenized once into its own reusable buffer; fields are counted first to size the
        // arrays, then tokenized once more to append. The old path tokenized the body twice and every
        // field three times (count, append, and advance the next run's position).
        int bodyLength = document.Text.Length;

        if (_bodyTerms.Length < bodyLength + 8)
            _bodyTerms = new NormalizedTerm[Math.Max(bodyLength + 8, _bodyTerms.Length * 2)];

        int bodyCount = CountSpans(tokenizer, document.Text, _bodyTerms);

        if (bodyCount < 0)
            return false;

        int total = bodyCount;

        if (fields is not null)
        {
            // Sized for the whole document: a run's term count cannot exceed the characters it came
            // from, so with this destination no run can overflow and -1 means the analysis declines.
            int widest = bodyLength;

            foreach (var (_, text) in fields)
                widest += text.Length;

            if (_normalized.Length < widest + 8)
                _normalized = new NormalizedTerm[Math.Max(widest + 8, _normalized.Length * 2)];

            foreach (var (field, text) in fields)
            {
                TextFields.ValidateNamed(field, nameof(document));

                int count = CountSpans(tokenizer, text, _normalized);

                if (count < 0)
                    return false;

                total += count;
            }
        }

        allTerms = new string[total];
        var touched = EnsureTouched(total);
        int at = 0;

        AppendTerms(
            _bodyTerms,
            document.Text.AsSpan(),
            bodyCount,
            0,
            ordinal,
            allTerms,
            touched,
            ref at,
            ref touchedCount);

        int next = bodyCount;

        if (fields is null)
            return true;

        foreach (var (_, text) in fields)
        {
            next += TextFields.PositionGap;

            int count = CountSpans(tokenizer, text, _normalized);

            AppendTerms(
                _normalized,
                text.AsSpan(),
                count,
                next,
                ordinal,
                allTerms,
                touched,
                ref at,
                ref touchedCount);

            next += count;
        }

        return true;
    }

    /// <summary>The term's entry, materializing its string only when it is new to the vocabulary.</summary>
    private TermPositions EntryFor(ReadOnlySpan<char> term)
    {
        if (_spanPositions.TryGetValue(term, out var entry))
            return entry;

        // Once per distinct term, not once per token: this is where the 12.3M dropped strings were.
        string created = term.ToString();
        entry = new TermPositions(created);
        _positionsByTerm[created] = entry;

        return entry;
    }

    /// <summary>
    /// Appends one already-tokenized run's terms at <paramref name="start"/>.
    /// </summary>
    /// <remarks>
    /// Cannot decline: the caller probes the analysis and sizes the destinations for the whole document
    /// before calling this, so nothing here can leave the overlay half-written.
    /// </remarks>
    private void AppendTerms(
        NormalizedTerm[] source,
        ReadOnlySpan<char> text,
        int count,
        int start,
        int ordinal,
        string[] allTerms,
        TermPositions[] touched,
        ref int at,
        ref int touchedCount)
    {
        for (int i = 0; i < count; i++)
        {
            var term = source[i];

            // The materialized string is the rare case; a term whose normalized form is a slice is
            // looked up without one, and materialized only when it is new to the vocabulary.
            TermPositions entry;

            if (term.Materialized is { } materialized)
            {
                // The out is nullable and read in the branch the lookup returned true in, so
                // neither the declaration nor the read needs a suppression.
                if (!_positionsByTerm.TryGetValue(materialized, out TermPositions? known))
                {
                    entry = new TermPositions(materialized);
                    _positionsByTerm[materialized] = entry;
                }
                else
                {
                    entry = known;
                }
            }
            else
            {
                entry = EntryFor(text.Slice(term.Start, term.Length));
            }

            allTerms[at++] = entry.Term;

            if (entry.LastOrdinal != ordinal)
            {
                entry.LastOrdinal = ordinal;
                entry.CurrentFrequency = 0;
                touched[touchedCount++] = entry;
            }

            entry.Positions.Add(start + i);
            entry.CurrentFrequency++;
        }
    }

    private static int CountSpans(ISpanTokenizer tokenizer, ReadOnlySpan<char> text, NormalizedTerm[] destination)
    {
        int count = tokenizer.TokenizeNormalized(text, destination);

        return count;
    }

    /// <summary>The string path, for an analysis the span tokenizer declines.</summary>
    private void AddStrings(
        SearchDocument document,
        int ordinal,
        out string[] allTerms,
        out int touchedCount)
    {
        var runs = PositionedFields.Runs(_tokenizer, document);

        int total = 0;

        foreach (var run in runs)
            total += run.Terms.Count;

        allTerms = new string[total];
        var touched = EnsureTouched(total);

        int at = 0;
        touchedCount = 0;

        foreach (var run in runs)
        {
            for (int i = 0; i < run.Terms.Count; i++)
            {
                string term = run.Terms[i];

                if (!_positionsByTerm.TryGetValue(term, out var entry))
                {
                    entry = new TermPositions(term);
                    _positionsByTerm[term] = entry;
                }

                allTerms[at++] = entry.Term;

                if (entry.LastOrdinal != ordinal)
                {
                    entry.LastOrdinal = ordinal;
                    entry.CurrentFrequency = 0;
                    touched[touchedCount++] = entry;
                }

                entry.Positions.Add(run.Start + i);
                entry.CurrentFrequency++;
            }
        }
    }

    private void RemovePostings(int ordinal)
    {
        string[] terms = _termsByOrdinal[ordinal];

        foreach (string term in terms)
        {
            if (!_positionsByTerm.TryGetValue(term, out var entry))
                continue;

            var postings = entry.Postings;

            for (int i = postings.Count - 1; i >= 0; i--)
            {
                if (postings[i].Ordinal != ordinal)
                    continue;

                // The entry's positions are the next Frequency of them, after every entry before it.
                int start = 0;

                for (int k = 0; k < i; k++)
                    start += postings[k].Frequency;

                entry.Positions.RemoveRange(start, postings[i].Frequency);
                postings.RemoveAt(i);
            }

            if (postings.Count == 0)
            {
                entry.Positions.Release();
                entry.Postings.Release();
                _positionsByTerm.Remove(term);
            }
            else
            {
                // The ordinal may be reused by the next Add. Forget which document was touched
                // last so AppendSpans/AddStrings emits a fresh posting instead of treating the
                // reused ordinal as already recorded.
                entry.LastOrdinal = -1;
                entry.CurrentFrequency = 0;
            }
        }

        _termsByOrdinal[ordinal] = [];
    }
}
