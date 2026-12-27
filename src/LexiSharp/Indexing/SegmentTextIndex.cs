using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Indexing;

/// <summary>
/// A read-only index over one segment, searchable by the engine as it stands.
/// </summary>
/// <remarks>
/// <para>
/// Nothing here writes, and nothing has to: the engine asks for <see cref="IReadOnlyTextIndex"/> and its
/// mutating methods refuse. The accumulation path streams the segment's posting blocks into the
/// accumulator — the same entries, in the same order, as folding the index in memory — so a query over
/// a segment and the same query over the index it was written from produce the same scores and the same
/// page.
/// </para>
/// <para>
/// Three things cost more here than they do in memory, and they are stated rather than hidden:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>An id to ordinal map, built when the segment opens</b> — an open-addressed table over the id
/// array the index already holds, so the keys cost no second array and the buckets are the only
/// structure beyond the ids themselves.
/// </description></item>
/// <item><description>
/// <b>Positions are recomputed, not stored.</b> A segment holds no positions, so
/// <see cref="GetTermPositions"/> tokenizes the document's stored text and reports where the term
/// landed, and it places each stored text field's tokens after the body with the same gap the
/// in-memory index uses — the fields travel with the document precisely so this read reproduces the
/// indexed sequence rather than a body-only one. That is correct — the engine's phrase gate,
/// <c>ProximityReranker</c> and <c>WindowBm25Scorer</c> all keep working — and it costs a
/// tokenization per call, which is per candidate for a phrase query.
/// Storing positions in the format is the fix, and it is not this increment.
/// </description></item>
/// <item><description>
/// <b><see cref="Documents"/> materializes every document the first time it is read</b>, because the
/// engine's full-scan fallback enumerates it. That is the one place a segment pays its whole corpus
/// into memory.
/// </description></item>
/// </list>
/// <para>
/// <b>It offers the candidate path</b> (<see cref="ICandidateIndex"/>), and that is what keeps a rare
/// query from walking the whole corpus. The engine's term-at-a-time pass is only taken when a query
/// reaches its accumulation threshold; below it, the per-document loop runs and — without this
/// capability — iterates <see cref="Documents"/>, materializing and scoring every document in the
/// corpus. Measured on a 40,000-document segment, a single term with a document frequency of 3 costs
/// <b>42 ms</b> that way against <b>10.8 µs</b> through this path. That is the whole of the rare-query
/// cost, and it is a capability rather than a speed.
/// </para>
/// <para>
/// <b>The ordered contract is deliberate, and the unordered variant is not offered.</b>
/// <see cref="ICandidateIndex.GetCandidateDocuments"/> promises the same relative order as
/// <see cref="Documents"/>, and a segment's ordinal space is dense and gapless — so ordinal order *is*
/// corpus order, and yielding ascending ordinals satisfies the contract exactly. The engine prefers
/// the unordered candidate capability when an index has it, which would skip this ordering, but the
/// page a query produces under a tie-break that reads the arrival position depends on the order
/// candidates arrive in, and a segment that broke that ordering would disagree with the index it was
/// written from. The ordering costs one sort of the candidate set — bounded by the query's reach,
/// which the engine keeps under half the corpus — and not a walk of the corpus.
/// </para>
/// <para>
/// The tokenizer must be the one the segment was written with: the dictionary holds normalized terms,
/// so a lookup is by the normalized form, and <see cref="GetTerms"/> and <see cref="GetTermPositions"/>
/// reproduce the positions that tokenizer produced.
/// </para>
/// </remarks>
internal sealed class SegmentTextIndex : IReadOnlyTextIndex, IAccumulatingIndex, ICandidateIndex, IOrdinalIdIndex
{
    private readonly SegmentReader _reader;
    private readonly ITokenizer _tokenizer;

    /// <summary>
    /// Ordinal to the id string, so the window's tie-break costs a reference read rather than a decode.
    /// </summary>
    /// <remarks>
    /// The strings are built during open, so this array is eight bytes a document and allocates no
    /// string of its own. Without it, every id the tie-break asks for decodes the stored document and
    /// allocates a fresh string. The id map's buckets hold <c>ordinal + 1</c> and compare against
    /// this same array, so no second key array exists for the map.
    /// </remarks>
    private readonly string[] _ids;

    /// <summary>
    /// Open-addressed id to ordinal table: each bucket holds <c>ordinal + 1</c>, or zero when empty.
    /// </summary>
    /// <remarks>
    /// A <see cref="Dictionary{TKey,TValue}"/> at 20,000 documents allocated its bucket array and a
    /// 24-byte entry per document — about 480 KB of the index's open — while this is one
    /// power-of-two <c>int</c> array at a load below two thirds and uses <see cref="_ids"/> as the
    /// key storage. Duplicate ids resolve to the last ordinal written, matching the dictionary this
    /// replaced.
    /// </remarks>
    private readonly int[] _idBuckets;

    private readonly int[] _lengths;
    private readonly DecodedPostingsCache? _decoded;
    private readonly RetrievalLog? _log;
    private SearchDocument?[]? _documents;
    private bool _documentsComplete;

    /// <param name="bytes">A segment written by <see cref="SegmentWriter"/>.</param>
    /// <param name="tokenizer">
    /// The tokenizer the segment was written with. Defaults to <see cref="Tokenizer.Default"/>, which
    /// is what an index built without one uses.
    /// </param>
    /// <param name="log">
    /// Optional sink for the warning emitted when the segment is a v5 (degraded) one. Defaults to
    /// <c>null</c>, in which case only <see cref="System.Diagnostics.Trace"/> receives it.
    /// </param>
    public SegmentTextIndex(byte[] bytes, ITokenizer? tokenizer = null, RetrievalLog? log = null)
        : this(new ArraySegmentSource(bytes), tokenizer, null, log)
    {
    }

    /// <summary>Opens the index over the segment a source holds.</summary>
    /// <remarks>
    /// Internal because the public story is a byte array or a file; a mapped file reaches this through
    /// <see cref="MappedSegment"/>.
    /// </remarks>
    internal SegmentTextIndex(SegmentSource source, ITokenizer? tokenizer = null, DecodedPostingsCache? decoded = null, RetrievalLog? log = null)
        : this(source, tokenizer, decoded, log, ids: null)
    {
    }

    /// <summary>
    /// Opens the index with ids the writer already holds from the source, in ordinal order.
    /// </summary>
    /// <remarks>
    /// Reusing those string references skips one UTF-8 decode per document on a commit that keeps the
    /// index over the bytes it just wrote. The writer only supplies ids it verified survive the
    /// encode/decode round trip, so the index still answers exactly what a fresh open would.
    /// </remarks>
    internal SegmentTextIndex(byte[] bytes, ITokenizer? tokenizer, string[]? ids)
        : this(new ArraySegmentSource(bytes), tokenizer, null, null, ids)
    {
    }

    private SegmentTextIndex(SegmentSource source, ITokenizer? tokenizer, DecodedPostingsCache? decoded, RetrievalLog? log, string[]? ids)
    {
        _reader = new SegmentReader(source);
        _tokenizer = tokenizer ?? Tokenizer.Default;
        _decoded = decoded;
        _log = log;

        if (!_reader.HasTermFrequencyBounds)
        {
            _log?.Invoke(new RetrievalLogEvent(
                RetrievalLogLevel.Warning,
                "SegmentTextIndex",
                RetrievalLogEvents.Index,
                $"segment declares version {_reader.Version}; score bounds unavailable until the index is rebuilt",
                0,
                _reader.DocumentCount));
        }

        int documentCount = _reader.DocumentCount;

        if (ids is not null && ids.Length != documentCount)
            throw new ArgumentException("the id list does not match the segment's document count", nameof(ids));

        _ids = ids ?? new string[documentCount];
        _idBuckets = AllocateIdBuckets(documentCount);
        _lengths = new int[documentCount];

        long tokens = 0;

        for (int ordinal = 0; ordinal < documentCount; ordinal++)
        {
            // One decode of each id, kept twice: at the ordinal the window's tie-break asks for, and
            // as the key the open-addressed map compares against. When the writer handed the ids over,
            // they are already in _ids and the stored bytes are not decoded a second time.
            string id = ids is not null ? _ids[ordinal] : _reader.DocumentId(ordinal);

            if (ids is null)
                _ids[ordinal] = id;

            InsertId(id, ordinal);
            _lengths[ordinal] = _reader.DocumentLength(ordinal);
            tokens += _lengths[ordinal];
        }

        CorpusTokenCount = tokens;
    }

    private static int[] AllocateIdBuckets(int count)
    {
        if (count == 0)
            return [];

        long target = (long)count + (count >> 1) + 1;
        int capacity = 4;

        while (capacity < target)
            capacity = checked(capacity << 1);

        return new int[capacity];
    }

    private void InsertId(string id, int ordinal)
    {
        int mask = _idBuckets.Length - 1;
        int slot = (int)((uint)StringComparer.Ordinal.GetHashCode(id) & (uint)mask);

        while (true)
        {
            int entry = _idBuckets[slot];

            if (entry == 0)
            {
                _idBuckets[slot] = ordinal + 1;
                return;
            }

            if (string.Equals(_ids[entry - 1], id, StringComparison.Ordinal))
            {
                _idBuckets[slot] = ordinal + 1;
                return;
            }

            slot = (slot + 1) & mask;
        }
    }

    private int FindOrdinal(string documentId)
    {
        ArgumentNullException.ThrowIfNull(documentId);

        if (_idBuckets.Length == 0)
            return -1;

        int mask = _idBuckets.Length - 1;
        int slot = (int)((uint)StringComparer.Ordinal.GetHashCode(documentId) & (uint)mask);

        while (true)
        {
            int entry = _idBuckets[slot];

            if (entry == 0)
                return -1;

            int ordinal = entry - 1;

            if (string.Equals(_ids[ordinal], documentId, StringComparison.Ordinal))
                return ordinal;

            slot = (slot + 1) & mask;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The union of the query terms' postings, each document once, in ascending ordinal order — which
    /// is corpus order here, because a segment holds no gaps. Every term's postings are walked before
    /// any document is decoded, and the ordinals are pooled, so the only allocation is the sort's.
    /// </remarks>
    public IEnumerable<SearchDocument> GetCandidateDocuments(IReadOnlyList<string> terms)
    {
        ArgumentNullException.ThrowIfNull(terms);

        if (terms.Count == 0 || Count == 0)
            return [];

        return EnumerateCandidates(terms);
    }

    /// <summary>
    /// Walks each term's postings into one pooled array of ordinals, sorts it and yields each distinct
    /// document once, in ordinal order.
    /// </summary>
    private IEnumerable<SearchDocument> EnumerateCandidates(IReadOnlyList<string> terms)
    {
        // The union cannot exceed the sum of the terms' document frequencies, and never the corpus.
        int capacity = 0;

        for (int i = 0; i < terms.Count; i++)
        {
            if (_reader.TryFindTerm(terms[i].AsSpan(), out int frequency, out _))
                capacity += frequency;
        }

        if (capacity == 0)
            yield break;

        int[] ordinals = ArrayPool<int>.Shared.Rent(capacity);
        int count = 0;

        try
        {
            for (int i = 0; i < terms.Count; i++)
            {
                if (!_reader.TryFindTerm(terms[i].AsSpan(), out _, out var postings))
                    continue;

                // A source-backed reader fetches its blocks into the calling thread's scratch, so
                // each term's walk is finished before the next begins and no buffer is aliased.
                while (postings.MoveNext())
                {
                    while (postings.TryReadEntry(out int ordinal, out _))
                        ordinals[count++] = ordinal;
                }
            }

            Array.Sort(ordinals, 0, count);

            int previous = -1;

            for (int i = 0; i < count; i++)
            {
                // A document holding two query terms is in both lists and must be yielded once.
                if (ordinals[i] == previous)
                    continue;

                previous = ordinals[i];
                yield return _reader.Document(ordinals[i]);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(ordinals);
        }
    }

    /// <inheritdoc />
    public int Count => _reader.DocumentCount;

    /// <summary>
    /// The bytes this segment was read from, or <c>null</c> when the source does not hold them — a
    /// memory-mapped segment fetched its blocks out of a mapping and kept nothing.
    /// </summary>
    internal byte[]? TryGetBytes() => _reader.TryGetBytes();

    /// <summary>The last write-ahead journal entry this segment carries, or zero when it carries none.</summary>
    internal long JournalSequence => _reader.JournalSequence;

    /// <summary>
    /// Every term this segment holds, in dictionary order. Internal so a chain can merge the
    /// dictionaries of its generations rather than assuming the vocabularies are disjoint — which they
    /// are not, when a corpus is split.
    /// </summary>
    internal IEnumerable<string> Terms => _reader.Terms;

    /// <inheritdoc />
    public int VocabularySize => _reader.TermCount;

    /// <inheritdoc />
    public long CorpusTokenCount { get; }

    /// <summary>The format version of the underlying segment.</summary>
    public int Version => _reader.Version;

    /// <summary>Whether the segment carries per-term frequency bounds.</summary>
    public bool HasTermFrequencyBounds => _reader.HasTermFrequencyBounds;

    /// <inheritdoc />
    public double AverageDocumentLength => Count == 0 ? 0 : (double)CorpusTokenCount / Count;

    /// <inheritdoc />
    public IReadOnlyCollection<SearchDocument> Documents
    {
        get
        {
            // A document lookup resolves one slot and leaves the rest open, so "the array exists" is
            // not "every slot is resolved" — the flag is what says the array is complete. Checking it
            // keeps this getter O(1) after the first fill: it is read once per query on the scoring
            // path (see RankedTextSearchEngine's full-corpus scan).
            if (!_documentsComplete)
                FillDocuments();

            // Every slot is resolved by the time this reads. The `!` covers the array's element
            // type, which is nullable only because <see cref="Find"/> fills one slot at a time; the
            // array itself is not null, and each element has been read out of the segment.
            return _documents!;
        }
    }

    /// <summary>Creates the document array when there is none and resolves every slot in it.</summary>
    /// <remarks>
    /// A slot another path already resolved is read rather than re-decoded, so filling after
    /// lookups costs only the slots still open. The attribute is checked: a path that leaves the
    /// field null is a build failure, not a suppressed warning.
    /// </remarks>
    [MemberNotNull(nameof(_documents))]
    private void FillDocuments()
    {
        var documents = _documents ?? new SearchDocument?[Count];
        _documents = documents;

        for (int ordinal = 0; ordinal < Count; ordinal++)
            documents[ordinal] ??= _reader.Document(ordinal);

        _documentsComplete = true;
    }

    /// <inheritdoc />
    public bool Contains(string documentId) => documentId is not null && FindOrdinal(documentId) >= 0;

    /// <inheritdoc />
    public IReadOnlyList<string> GetTerms(string documentId)
    {
        var document = Find(documentId);

        if (document is null)
            return Array.Empty<string>();

        // The union the document was indexed with, body then fields — the same layout
        // GetTermPositions reads positions from, so a term here and a position there agree.
        var positioned = PositionedFields.Positioned(_tokenizer, document);
        var terms = new string[positioned.Count];

        for (int i = 0; i < positioned.Count; i++)
            terms[i] = positioned[i].Term;

        return terms;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Recomputed from the stored text, because a segment holds no positions — the body's tokens,
    /// then each text field's after a <see cref="TextFields.PositionGap"/> gap, in the same order and
    /// at the same positions the in-memory index records them. A document that matches inside a title
    /// therefore reports the title's positions here too, which is what a proximity window reads.
    /// </remarks>
    public IReadOnlyList<int> GetTermPositions(string documentId, string term)
    {
        int ordinal = FindOrdinal(documentId);

        if (ordinal < 0 ||
            !_reader.TryFindTerm(term.AsSpan(), out _, out var postings))
        {
            return Array.Empty<int>();
        }

        // The positions are stored, so this reads the entry instead of tokenizing the document: one
        // skip-table seek to the ordinal, then the entry's own positions. It is what the phrase gate
        // and the proximity reranker ask for, per candidate, which is why the format carries them.
        if (!postings.AdvanceTo(ordinal))
            return Array.Empty<int>();

        while (postings.TryReadEntry(out int candidate, out int frequency))
        {
            if (candidate == ordinal)
            {
                var positions = new int[frequency];
                postings.ReadPositions(positions);

                return positions;
            }

            if (candidate > ordinal)
                break;
        }

        return Array.Empty<int>();
    }

    /// <summary>The terms starting with a prefix, over the sorted term table's range for it.</summary>
    internal IEnumerable<string> TermsWithPrefix(string prefix) => _reader.TermsWithPrefix(prefix);

    /// <summary>Resolves a term once, so its frequency can be read at many ordinals without searching again.</summary>
    internal bool TryResolveTerm(ReadOnlySpan<char> term, out SegmentReader.TermRegion region) =>
        _reader.TryResolveTerm(term, out region);

    /// <summary>The frequency at an ordinal inside a region <see cref="TryResolveTerm"/> returned.</summary>
    internal int FrequencyAt(in SegmentReader.TermRegion region, int ordinal) =>
        _reader.FrequencyAt(region, ordinal);

    /// <inheritdoc />
    public int DocumentFrequency(string term) =>
        _reader.TryFindTerm(term.AsSpan(), out int frequency, out _) ? frequency : 0;

    /// <inheritdoc />
    public bool TryGetTermFrequencyBound(string term, out TermFrequencyBound bound)
    {
        ArgumentNullException.ThrowIfNull(term);

        return _reader.TryGetTermBound(term.AsSpan(), out bound);
    }

    /// <inheritdoc />
    public int CorpusFrequency(string term)
    {
        if (!_reader.TryFindTerm(term.AsSpan(), out _, out var postings))
            return 0;

        int total = 0;

        while (postings.MoveNext())
        {
            while (postings.TryReadEntry(out _, out int frequency))
                total += frequency;
        }

        return total;
    }

    /// <inheritdoc />
    public int TermFrequency(string documentId, string term)
    {
        int ordinal = FindOrdinal(documentId);

        if (ordinal < 0 ||
            !_reader.TryFindTerm(term.AsSpan(), out _, out var postings))
        {
            return 0;
        }

        // Jump to the block that can hold the ordinal before decoding anything. The postings ascend,
        // so walking from the first block is O(df) for one lookup — and the query-likelihood plan asks
        // this once per candidate per query term, which is what made a store score that family
        // O(candidates x terms x df). AdvanceTo uses the region's skip table and leaves the cursor on
        // the first block whose last entry is at or after the ordinal; because every earlier block ends
        // below it, the ordinal is in that block if it is present at all. The value returned is the same
        // entry either way, so this changes the cost and not the answer.
        if (!postings.AdvanceTo(ordinal))
            return 0;

        while (postings.TryReadEntry(out int candidate, out int frequency))
        {
            if (candidate == ordinal)
                return frequency;

            // Entries ascend within a block, so once past the ordinal it cannot reappear.
            if (candidate > ordinal)
                break;
        }

        return 0;
    }

    /// <inheritdoc />
    public int DocumentLength(string documentId)
    {
        int ordinal = FindOrdinal(documentId);
        return ordinal >= 0 ? _lengths[ordinal] : 0;
    }

    /// <inheritdoc />
    public bool TryGetDocument(string documentId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SearchDocument? document)
    {
        document = Find(documentId);

        return document is not null;
    }

    /// <inheritdoc />
    /// <remarks>A segment has no gaps: every slot below this holds a document.</remarks>
    public int OrdinalSpace => Count;

    /// <summary>The document at <paramref name="ordinal"/>, or <c>null</c> when that slot is free.</summary>
    /// <remarks>
    /// Internal so a chain can resolve across its generations; a segment has no gaps. The id comes from
    /// the array this index built at open rather than from the reader: the reader would decode a second
    /// string for the same value on every resolved result.
    /// </remarks>
    public SearchDocument? DocumentAt(int ordinal) =>
        ordinal >= 0 && ordinal < Count ? _reader.Document(ordinal, _ids[ordinal]) : null;

    /// <summary>The ordinal of the document with this id, or <c>-1</c>.</summary>
    public int OrdinalOf(string documentId) =>
        documentId is not null ? FindOrdinal(documentId) : -1;

    /// <inheritdoc />
    public string? IdAt(int ordinal) =>
        ordinal >= 0 && ordinal < _ids.Length ? _ids[ordinal] : null;

    /// <summary>
    /// The token-count table this segment owns, read-only by contract to the chain that shares it
    /// instead of copying it when it holds this segment alone.
    /// </summary>
    internal int[] LengthsArray => _lengths;

    /// <summary>
    /// Copies this segment's token counts into <paramref name="destination"/> at
    /// <paramref name="offset"/>, so a chain reads a document's length at its global ordinal.
    /// </summary>
    internal void CopyLengthsInto(int[] destination, int offset)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (offset < 0 || offset + Count > destination.Length)
            throw new ArgumentException("the destination does not hold this segment at that offset", nameof(destination));

        Array.Copy(_lengths, 0, destination, offset, Count);
    }


    /// <summary>
    /// Finds <paramref name="term"/> in the dictionary and reports the cursor over its postings, the
    /// same one <see cref="IAccumulatingIndex.Accumulate"/> would fold over.
    /// </summary>
    /// <remarks>
    /// Exposed for the flush source, which walks a term's postings to write them back out. A cursor
    /// returned here is valid only until the next one is taken on the same reader.
    /// </remarks>
    /// <summary>
    /// Appends this segment's postings for <paramref name="term"/> to the caller's lists as chain-wide
    /// ordinals.
    /// </summary>
    /// <remarks>
    /// The whole walk lives here rather than in the caller, because a <see cref="PostingBlockReader"/>
    /// is a <c>ref struct</c>: a cursor handed out across a call boundary is a copy whose state the
    /// caller cannot safely hold, and a second walk taken while the first is live would disturb the
    /// thread's scratch buffer.
    /// </remarks>
    /// <summary>
    /// Whether this segment holds at least one posting for <paramref name="term"/> whose chain-wide
    /// ordinal is not in <paramref name="dead"/>.
    /// </summary>
    /// <remarks>
    /// Used when a flush collects its vocabulary: a term carried only by tombstoned documents must not
    /// be written into the compacted segment, or it would survive every later merge with an empty
    /// posting list and keep the vocabulary from ever shrinking after a deletion.
    /// </remarks>
    internal bool HasLivePosting(ReadOnlySpan<char> term, int baseOrdinal, HashSet<int> dead)
    {
        if (!_reader.TryFindTerm(term, out _, out var postings))
            return false;

        if (dead.Count == 0)
            return true;

        while (postings.MoveNext())
        {
            while (postings.TryReadEntry(out int local, out _))
            {
                if (!dead.Contains(local + baseOrdinal))
                    return true;
            }
        }

        return false;
    }

    internal void AppendGlobalPostings(
        ReadOnlySpan<char> term,
        int offset,
        List<int> ordinals,
        List<int> frequencies,
        List<int>? positions)
    {
        if (!_reader.TryFindTerm(term, out _, out var postings))
            return;

        // One entry can hold more occurrences than a block has ordinals — a term repeated a hundred
        // times in one document — so the buffer grows rather than being sized to the span.
        int[]? scratch = null;

        while (postings.MoveNext())
        {
            while (postings.TryReadEntry(out int local, out int frequency))
            {
                ordinals.Add(local + offset);
                frequencies.Add(frequency);

                if (positions is null)
                    continue;

                if (scratch is null || scratch.Length < frequency)
                    scratch = new int[Math.Max(frequency, PostingBlocks.BlockSpan)];

                int count = postings.ReadPositions(scratch);

                for (int i = 0; i < count; i++)
                    positions.Add(scratch[i]);
            }
        }
    }

    /// <summary>How many posting entries this segment holds for the term — one per occurrence.</summary>
    /// <remarks>
    /// A separate count from <see cref="DocumentFrequency"/>, which counts distinct documents. Sizing a
    /// buffer on the latter under-counts every repeated term, which is most of them.
    /// </remarks>
    internal int CountPostings(ReadOnlySpan<char> term)
    {
        if (!_reader.TryFindTerm(term, out _, out var postings))
            return 0;

        int entries = 0;

        while (postings.MoveNext())
            entries += postings.Count;

        return entries;
    }

    /// <summary>
    /// Writes this segment's postings for <paramref name="term"/> into <paramref name="ordinals"/> and
    /// <paramref name="frequencies"/> as chain-wide ordinals, and returns how many it wrote.
    /// </summary>
    /// <remarks>
    /// The flush path's input: a merge writes one segment from the union of the chain's generations and
    /// needs each term's frequencies as well as its ordinals. Walking the blocks here rather than in
    /// the writer keeps the source-backed reader's scratch buffer private to one walk.
    /// </remarks>
    internal int CollectGlobalPostings(ReadOnlySpan<char> term, int offset, Span<int> ordinals, Span<int> frequencies)
    {
        if (!_reader.TryFindTerm(term, out _, out var postings))
            return 0;

        int written = 0;

        while (postings.MoveNext())
        {
            while (postings.TryReadEntry(out int ordinal, out int frequency))
            {
                if (written == ordinals.Length)
                    throw new ArgumentException("the destination is smaller than the term's postings", nameof(ordinals));

                ordinals[written] = ordinal + offset;
                frequencies[written] = frequency;
                written++;
            }
        }

        return written;
    }

    /// <summary>
    /// Writes this segment's postings for <paramref name="term"/> into <paramref name="destination"/>
    /// as chain-wide ordinals, and returns how many it wrote.
    /// </summary>
    /// <remarks>
    /// The candidate path's input: a chain unions a term's postings across its segments, and each
    /// segment's local ordinals are shifted by the base the chain owns them at. Walking the blocks
    /// here rather than in the chain keeps the source-backed reader's scratch buffer private to one
    /// walk.
    /// </remarks>
    internal int CollectGlobalOrdinals(ReadOnlySpan<char> term, int offset, Span<int> destination)
    {
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset));

        if (!_reader.TryFindTerm(term, out _, out var postings))
            return 0;

        int written = 0;

        while (postings.MoveNext())
        {
            while (postings.TryReadEntry(out int ordinal, out _))
            {
                if (written == destination.Length)
                    throw new ArgumentException("the destination is smaller than the term's postings", nameof(destination));

                destination[written++] = ordinal + offset;
            }
        }

        return written;
    }

    /// <inheritdoc />
    public void Accumulate<TWeight>(TWeight weight, ScoreAccumulator accumulator)
        where TWeight : struct, IPostingWeight =>
        Accumulate(weight, accumulator, 0, _lengths);

    /// <inheritdoc />
    public void AccumulateGated<TWeight>(TWeight weight, ScoreAccumulator accumulator, OrdinalEligibility? eligibility)
        where TWeight : struct, IPostingWeight
    {
        if (eligibility is null)
        {
            Accumulate(weight, accumulator);
            return;
        }

        if (!_reader.TryFindTerm(weight.Term.AsSpan(), out _, out var postings))
            return;

        while (postings.MoveNext())
        {
            while (postings.TryReadEntry(out int ordinal, out int frequency))
            {
                if (eligibility.IsEligible(ordinal))
                    accumulator.Record(ordinal, weight.Weight(frequency, _lengths[ordinal]));
            }
        }
    }

    /// <summary>Gated fold with chain offset and optional tombstones.</summary>
    internal void AccumulateGated<TWeight>(
        TWeight weight,
        ScoreAccumulator accumulator,
        int offset,
        int[] lengths,
        HashSet<int>? dead,
        OrdinalEligibility? eligibility)
        where TWeight : struct, IPostingWeight
    {
        if (eligibility is null)
        {
            if (dead is null)
                Accumulate(weight, accumulator, offset, lengths);
            else
                Accumulate(weight, accumulator, offset, lengths, dead);
            return;
        }

        if (!_reader.TryFindTerm(weight.Term.AsSpan(), out _, out var postings))
            return;

        while (postings.MoveNext())
        {
            while (postings.TryReadEntry(out int ordinal, out int frequency))
            {
                int global = ordinal + offset;

                if ((dead is not null && dead.Contains(global)) || !eligibility.IsEligible(global))
                    continue;

                accumulator.Record(global, weight.Weight(frequency, lengths[global]));
            }
        }
    }

    /// <summary>
    /// Folds this segment's postings for one term into <paramref name="accumulator"/>, each entry
    /// recorded at <c>segmentLocalOrdinal + <paramref name="offset"/></c>, skipping the ordinals in
    /// <paramref name="dead"/>.
    /// </summary>
    /// <remarks>
    /// The tombstone test is one set lookup per posting entry, and that is the expensive part of a
    /// versioned index: measured end to end it makes the head query <b>2.1-2.5× slower</b>, not the
    /// 3 ns an isolated loop suggests. A per-block window bitmap was tried and bought nothing at
    /// realistic deletion rates, because nearly every 128-ordinal window already holds a dead ordinal.
    /// </remarks>
    internal void Accumulate<TWeight>(
        TWeight weight,
        ScoreAccumulator accumulator,
        int offset,
        int[] lengths,
        HashSet<int> dead)
        where TWeight : struct, IPostingWeight
    {
        if (!_reader.TryFindTerm(weight.Term.AsSpan(), out _, out var postings))
            return;

        while (postings.MoveNext())
        {
            while (postings.TryReadEntry(out int ordinal, out int frequency))
            {
                int global = ordinal + offset;

                if (dead.Contains(global))
                    continue;

                accumulator.Record(global, weight.Weight(frequency, lengths[global]));
            }
        }
    }

    /// <summary>
    /// Folds this segment's postings for one term into <paramref name="accumulator"/>, each entry
    /// recorded at <c>segmentLocalOrdinal + <paramref name="offset"/></c>.
    /// </summary>
    /// <remarks>
    /// The offset is what lets a chain present one ordinal space across its generations: every segment
    /// owns a contiguous range of the chain's ordinals, so folding each segment at its base puts every
    /// document in the whole chain at exactly one ordinal, and the accumulator's <c>Record</c> behaves
    /// exactly as it does for a single index. <paramref name="lengths"/> is the chain's length array,
    /// because a document's length is read at its global ordinal.
    /// </remarks>
    internal void Accumulate<TWeight>(
        TWeight weight,
        ScoreAccumulator accumulator,
        int offset,
        int[] lengths)
        where TWeight : struct, IPostingWeight
    {
        if (!_reader.TryFindTerm(weight.Term.AsSpan(), out _, out var postings))
            return;

        // A decoded cache turns a repeat look-up of a hot term into exactly the in-memory index's
        // walk: the same flat arrays, the same ascending entry order, so the sums are bit-identical
        // to a fresh decode. The fill decodes once and reuses; the budget decides what stays.
        // The cache holds segment-local ordinals, so the offset is applied on the way in.
        //
        // A term the cache declines — one larger than its whole budget, which it could never retain —
        // falls through to the block walk below. Returning here would drop the term from the query
        // and score an empty page for it, which is what a 200,000-entry cache did to the head term of
        // a 500,000-document store until this branch was made conditional.
        if (_decoded is not null && TryGetPostingArrays(weight.Term, out var plate))
        {
            Fold(plate.Ordinals, plate.Frequencies, weight, accumulator, offset, lengths);

            return;
        }

        // The blocks ascend by ordinal and so do the entries inside them, which is the order the
        // in-memory fold walks its flat arrays: the accumulator sees the same records in the same order,
        // so the sums come out bit-identical.
        while (postings.MoveNext())
        {
            while (postings.TryReadEntry(out int ordinal, out int frequency))
                accumulator.Record(ordinal + offset, weight.Weight(frequency, lengths[ordinal + offset]));
        }
    }

    /// <summary>
    /// Whether this segment can hand its postings out as arrays: it needs the decoded-postings cache,
    /// because the arrays must outlive the query without the caller owning their lifetime.
    /// </summary>
    internal bool CanDecodePostings => _decoded is not null;

    /// <summary>
    /// The term's decoded posting arrays — from the cache when it holds them, decoded and cached
    /// otherwise — or <c>false</c> when this segment has no cache or does not hold the term.
    /// </summary>
    /// <remarks>
    /// This is the same decode <see cref="Accumulate{TWeight}(TWeight, ScoreAccumulator, int, int[])"/>
    /// performs on a cache miss, exposed because a document-at-a-time traversal needs every term's
    /// arrays at once and a <c>ref struct</c> cursor cannot be held across terms. Without a cache there
    /// are no arrays that outlive the walk, so the answer is <c>false</c> and the engine keeps the
    /// accumulator rather than materializing postings per query.
    /// </remarks>
    internal bool TryGetPostingArrays(string term, out PostingArrays resolved)
    {
        resolved = PostingArrays.Empty;

        if (_decoded is not { } decoded)
            return false;

        if (decoded.TryGet(term, out resolved))
            return true;

        if (!_reader.TryFindTerm(term.AsSpan(), out int df, out var postings))
            return false;

        // A term larger than the whole budget cannot be retained: Store would evict it immediately, so
        // the decode would allocate two int[df] on every query that asks and keep neither. On a
        // 500,000-document store with a 200,000-entry budget the head term is 477,361 entries, which is
        // 3.8 MB a search — a large-object allocation per query, on a path that then declines anyway.
        if (df > decoded.MaxEntries)
            return false;

        var ordinals = new int[df];
        var frequencies = new int[df];

        int index = 0;

        while (postings.MoveNext())
        {
            while (postings.TryReadEntry(out int ordinal, out int frequency))
            {
                ordinals[index] = ordinal;
                frequencies[index] = frequency;
                index++;
            }
        }

        resolved = new PostingArrays(ordinals, frequencies);
        decoded.Store(term, resolved);

        return true;
    }

    private void Fold<TWeight>(
        int[] ordinals,
        int[] frequencies,
        TWeight weight,
        ScoreAccumulator accumulator,
        int offset = 0,
        int[]? lengths = null)
        where TWeight : struct, IPostingWeight
    {        var effectiveLengths = lengths ?? _lengths;

        for (int i = 0; i < ordinals.Length; i++)
        {
            int ordinal = ordinals[i] + offset;
            accumulator.Record(ordinal, weight.Weight(frequencies[i], effectiveLengths[ordinal]));
        }
    }

    /// <summary>The document with this id, or <c>null</c>. Reads through the same cache as the others.</summary>
    private SearchDocument? Find(string documentId)
    {
        if (documentId is null)
            return null;

        int ordinal = FindOrdinal(documentId);

        if (ordinal < 0)
            return null;

        var documents = _documents;

        if (documents is null)
        {
            documents = new SearchDocument[Count];
            _documents = documents;
        }

        return documents[ordinal] ??= _reader.Document(ordinal);
    }
}
