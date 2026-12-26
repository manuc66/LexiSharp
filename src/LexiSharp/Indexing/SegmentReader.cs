using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using LexiSharp.Core;

namespace LexiSharp.Indexing;

/// <summary>
/// Reads one segment written by <see cref="SegmentWriter"/>: its documents, their token counts, and
/// every term's document frequency and postings.
/// </summary>
/// <remarks>
/// <para>
/// Every lookup lands on an offset the header or a table holds, and every offset is validated where it
/// is read — a segment whose tables point outside itself is refused rather than read as something. A
/// term is found by binary search over the dictionary's UTF-8 bytes, so a lookup never materializes the
/// query term as a string; only <see cref="Terms"/> does, and only when a caller asks for it.
/// </para>
/// <para>
/// The bytes come from a <see cref="SegmentSource"/>, which is what lets the same reader work over a
/// byte array (where every read is a slice) and over a memory-mapped file (where every read is a copy
/// into a scratch buffer). A span returned by a read is valid until the next one.
/// </para>
/// <para>
/// <b>One reader, many searches.</b> A <see cref="SegmentTextIndex"/> opens one reader per segment and
/// every search over that index goes through it, so anything the reader keeps mutable is shared by
/// concurrent searches. That is why the fetch buffer is per <b>thread</b> rather than per reader: a
/// memory-mapped source hands out no spans, so each posting walk copies its block into that buffer and
/// decodes it in place, and one search overwriting another's bytes would turn a frequency into a
/// different document's. The format's own rule still applies on top of this — one source-backed walk
/// at a time on a thread — because two walks on one thread share the buffer exactly as they did when
/// it belonged to the reader.
/// </para>
/// </remarks>
internal sealed class SegmentReader
{
    /// <summary>Bytes fetched when a source cannot be viewed; several posting blocks, so a walk refetches rarely.</summary>
    private const int FetchWindow = 8192;

    private readonly SegmentSource _source;
    private readonly int _documentsTableOffset;
    private readonly int _lengthsOffset;
    private readonly int _termsTableOffset;
    private readonly int _version;

    /// <summary>
    /// The fetch buffer of the calling thread, created on first use and grown when a read is larger
    /// than it. 8 KB per thread that searches a source-backed segment; nothing per search.
    /// </summary>
    /// <remarks>
    /// A static field with <see cref="ThreadStaticAttribute"/> rather than an instance field: the
    /// instance is shared by concurrent searches, the thread is not. The buffer is never handed out
    /// itself — a read returns a span over it that the format already declares valid only until the
    /// next read — so nothing outlives the walk that asked for it.
    /// </remarks>
    [ThreadStatic]
    private static byte[]? _scratchByThread;

    private static byte[] Scratch => _scratchByThread ??= new byte[FetchWindow];

    /// <summary>Reads the segment in <paramref name="bytes"/>.</summary>
    /// <exception cref="InvalidDataException">The bytes are not a segment this reader knows.</exception>
    public SegmentReader(byte[] bytes)
        : this(new ArraySegmentSource(bytes))
    {
    }

    /// <summary>Reads the segment a source holds.</summary>
    /// <exception cref="InvalidDataException">The bytes are not a segment this reader knows.</exception>
    public SegmentReader(SegmentSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (source.Length < SegmentWriter.HeaderBytes)
            throw new InvalidDataException("the segment is shorter than its header");

        if ((uint)source.ReadInt32(0) != SegmentWriter.Magic)
            throw new InvalidDataException("the segment does not start with its magic bytes");

        int version = source.ReadInt32(4);

        if (version < SegmentWriter.OldestReadableVersion || version > SegmentWriter.Version)
            throw new InvalidDataException($"the segment declares version {version}, and this reader reads versions {SegmentWriter.OldestReadableVersion} to {SegmentWriter.Version}; rebuild the index with a current writer.");

        _version = version;
        _source = source;

        if (version < SegmentWriter.Version)
            System.Diagnostics.Trace.TraceWarning(
                "LexiSharp: segment declares version {0}; score bounds are unavailable until the index is rebuilt. Upgrade with 'lexisharp migrate-segment' or rebuild.", version);

        DocumentCount = source.ReadInt32(8);
        TermCount = source.ReadInt32(12);

        if (DocumentCount < 0 || TermCount < 0)
            throw new InvalidDataException("the segment declares a negative count");

        _documentsTableOffset = TableOffset(16, DocumentCount, sizeof(int), "documents");
        _lengthsOffset = TableOffset(24, DocumentCount, sizeof(int), "lengths");
        _termsTableOffset = TableOffset(32, TermCount, sizeof(int), "terms");
        JournalSequence = source.ReadInt64(40);

        if (JournalSequence < 0)
            throw new InvalidDataException("the segment declares a negative journal sequence");
    }

    /// <summary>
    /// The last write-ahead journal entry this segment contains, or zero for a segment written without
    /// a journal.
    /// </summary>
    /// <remarks>
    /// The journal is replayed over the newest generation when a store opens, and this is where the
    /// replay stops: an entry at or below this sequence is already in the segment. Re-applying one
    /// instead would not be harmless — a write of an existing id tombstones the old ordinal and adds a
    /// new one, which changes the corpus rather than reproducing it.
    /// </remarks>
    public long JournalSequence { get; }

    /// <summary>The bytes this segment was read from, or <c>null</c> when the source does not hold them.</summary>
    public byte[]? TryGetBytes() => _source is ArraySegmentSource source ? source.Bytes : null;

    /// <summary>Documents the segment holds.</summary>
    public int DocumentCount { get; }

    /// <summary>The format version the segment declares.</summary>
    public int Version => _version;

    /// <summary>Whether the segment carries per-term frequency bounds (version 6 and later).</summary>
    public bool HasTermFrequencyBounds => _version >= SegmentWriter.Version;

    /// <summary>Terms the segment holds.</summary>
    public int TermCount { get; }

    /// <summary>Every term in the segment, in dictionary order.</summary>
    public IEnumerable<string> Terms
    {
        get
        {
            for (int i = 0; i < TermCount; i++)
                yield return ReadTerm(i);
        }
    }

    /// <summary>The token count of the document at <paramref name="ordinal"/>.</summary>
    public int DocumentLength(int ordinal)
    {
        ArgumentOutOfRange(ordinal);
        return ReadInt32(_lengthsOffset + (ordinal * sizeof(int)), "length");
    }

    /// <summary>The id of the document at <paramref name="ordinal"/>, without decoding its text.</summary>
    /// <remarks>
    /// Separate from <see cref="Document(int)"/> because a reader opening a segment builds an id to ordinal
    /// map, and doing that through <see cref="Document(int)"/> would decode every text in the corpus at open.
    /// </remarks>
    public string DocumentId(int ordinal)
    {
        ArgumentOutOfRange(ordinal);

        int entry = EntryOffset(_documentsTableOffset, ordinal);
        int idLength = ReadInt32(entry, "id length");

        return Encoding.UTF8.GetString(Slice(entry + sizeof(int), idLength, "id"));
    }

    /// <summary>Reads the document at <paramref name="ordinal"/>, with its metadata and text fields.</summary>
    public SearchDocument Document(int ordinal) =>
        Document(ordinal, id: null);

    /// <summary>
    /// Reads the document at <paramref name="ordinal"/>, taking <paramref name="id"/> as the id rather
    /// than decoding it, when the caller already holds it.
    /// </summary>
    /// <remarks>
    /// A segment's reader keeps the id array it built at open, so an index that resolves a document by
    /// ordinal already has the string. Decoding the stored copy would allocate a second one per result
    /// for the same value, which is what this overload exists to avoid; the bytes are still skipped by
    /// the id's length, so the rest of the entry is read at the same offset either way.
    /// </remarks>
    public SearchDocument Document(int ordinal, string? id)
    {
        ArgumentOutOfRange(ordinal);

        int entry = EntryOffset(_documentsTableOffset, ordinal);
        int at;

        if (id is null)
        {
            id = ReadLengthPrefixed(entry, out at);
        }
        else
        {
            // The id's length is stored before its bytes; step over both without materializing them.
            at = entry + sizeof(int) + ReadInt32(entry, "id length");
        }

        string text = ReadLengthPrefixed(at, out at);
        var fields = ReadDictionary(ref at);
        string? category = ReadOptional(ref at);
        var textFields = ReadDictionary(ref at);

        return new SearchDocument(id, text, fields, category, textFields);
    }

    /// <summary>A dictionary written by <see cref="SegmentWriter"/>, or <c>null</c> when it wrote none.</summary>
    private Dictionary<string, string>? ReadDictionary(ref int at)
    {
        int count = ReadInt32(at, "dictionary count");
        at += sizeof(int);

        if (count < 0)
            return null;

        // Each entry needs at least two length-prefixed ints, so a 5 KB segment cannot declare a
        // million entries. Without this bound, corrupt bytes turn a capacity into an
        // OutOfMemoryException rather than the documented InvalidDataException.
        if (count > (_source.Length - at) / (2 * sizeof(int)))
            throw new InvalidDataException("a dictionary declares more entries than fit the segment");

        var values = new Dictionary<string, string>(count, StringComparer.Ordinal);

        for (int i = 0; i < count; i++)
        {
            string key = ReadLengthPrefixed(at, out at);
            string value = ReadLengthPrefixed(at, out at);

            values[key] = value;
        }

        return values;
    }

    /// <summary>A string written by <see cref="SegmentWriter"/>, or <c>null</c> when it wrote none.</summary>
    private string? ReadOptional(ref int at)
    {
        int length = ReadInt32(at, "optional string length");

        if (length < 0)
        {
            at += sizeof(int);
            return null;
        }

        return ReadLengthPrefixed(at, out at);
    }

    /// <summary>
    /// Finds <paramref name="term"/> in the dictionary and reports its document frequency and the
    /// cursor over its postings, or <c>false</c> when the segment does not know it.
    /// </summary>
    public bool TryFindTerm(ReadOnlySpan<char> term, out int documentFrequency, out PostingBlockReader postings)
    {
        if (!TryFindTermEntry(term, out StoredTermEntry entry))
        {
            documentFrequency = 0;
            postings = default;

            return false;
        }

        documentFrequency = entry.DocumentFrequency;
        postings = _source.TryView(entry.PostingsOffset, entry.PostingsLength, out var view)
            ? new PostingBlockReader(view)
            : new PostingBlockReader(_source, entry.PostingsOffset, entry.PostingsLength, Scratch);

        return true;
    }

    /// <summary>
    /// Reads a term's stored frequency bound without building a postings cursor.
    /// </summary>
    /// <remarks>
    /// The term dictionary carries the pair at write time, so this is the same binary search as a
    /// term lookup and no walk of the postings: a scorer asking for a bound must not pay O(df) for a
    /// question the format already answered.
    /// </remarks>
    public bool TryGetTermBound(ReadOnlySpan<char> term, out TermFrequencyBound bound)
    {
        bound = default;

        if (_version < SegmentWriter.Version)
            return false;

        if (!TryFindTermEntry(term, out StoredTermEntry entry))
            return false;

        bound = new TermFrequencyBound(entry.MaxFrequency, entry.MinDocumentLength);

        return true;
    }

    /// <summary>One term's dictionary entry, as the reader compares and returns it.</summary>
    private readonly record struct StoredTermEntry(
        int DocumentFrequency,
        int PostingsOffset,
        int PostingsLength,
        int MaxFrequency,
        int MinDocumentLength);

    /// <summary>
    /// Finds a term's dictionary entry by its UTF-8 bytes, without decoding the stored term.
    /// </summary>
    private bool TryFindTermEntry(ReadOnlySpan<char> term, out StoredTermEntry entry)
    {
        // An empty term encodes to an empty byte string, and an empty byte string compares equal to
        // whichever entry the binary search happens to land on. No vocabulary holds the empty term,
        // so refuse it rather than returning the first term's postings or statistics.
        if (term.IsEmpty)
        {
            entry = default;

            return false;
        }

        Span<byte> encoded = term.Length <= 256 ? stackalloc byte[term.Length * 4] : new byte[term.Length * 4];
        int length = Encoding.UTF8.GetBytes(term, encoded);
        var wanted = encoded[..length];

        int low = 0;
        int high = TermCount - 1;

        while (low <= high)
        {
            int middle = (low + high) / 2;
            int offset = CompareTermEntry(middle, wanted, out int comparison);

            if (comparison == 0)
            {
                entry = ReadStoredTermEntry(offset);

                return true;
            }

            if (comparison < 0)
                low = middle + 1;
            else
                high = middle - 1;
        }

        entry = default;

        return false;
    }

    /// <summary>
    /// The terms starting with <paramref name="prefix"/>, in code-point order. The table is sorted, so
    /// the matches are a contiguous range: one binary search finds its first term, and the walk decodes
    /// until a term no longer starts with the prefix. The terms outside the range are never decoded.
    /// </summary>
    public IEnumerable<string> TermsWithPrefix(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);

        for (int i = LowerBound(prefix); i < TermCount; i++)
        {
            string term = ReadTerm(i);

            if (!term.StartsWith(prefix, StringComparison.Ordinal))
                yield break;

            yield return term;
        }
    }

    /// <summary>Index of the first term at or after <paramref name="prefix"/> in code-point order.</summary>
    private int LowerBound(string prefix)
    {
        Span<byte> encoded = prefix.Length <= 256 ? stackalloc byte[prefix.Length * 4] : new byte[prefix.Length * 4];
        int length = Encoding.UTF8.GetBytes(prefix, encoded);
        var wanted = encoded[..length];

        int low = 0;
        int high = TermCount;

        while (low < high)
        {
            int middle = (low + high) / 2;
            CompareTermEntry(middle, wanted, out int comparison);

            if (comparison < 0)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }

    /// <summary>A term's postings region, resolved once and reusable for any ordinal.</summary>
    internal readonly record struct TermRegion(int PostingsOffset, int PostingsLength)
    {
        /// <summary>Whether the term has no postings at all — an out-of-vocabulary resolve.</summary>
        public bool IsEmpty => PostingsLength <= 0;
    }

    /// <summary>
    /// Resolves <paramref name="term"/> to its postings region, without building a reader. The term
    /// table's binary search is the expensive half of a term look-up, and a caller that asks for the
    /// same term at many ordinals pays it once through this.
    /// </summary>
    public bool TryResolveTerm(ReadOnlySpan<char> term, out TermRegion region)
    {
        if (!TryFindTermEntry(term, out StoredTermEntry entry))
        {
            region = default;

            return false;
        }

        region = new TermRegion(entry.PostingsOffset, entry.PostingsLength);

        return true;
    }

    /// <summary>
    /// The frequency at <paramref name="ordinal"/> inside a region <see cref="TryResolveTerm"/>
    /// returned — the seek and the block walk, with the binary search already paid.
    /// </summary>
    public int FrequencyAt(in TermRegion region, int ordinal)
    {
        var postings = _source.TryView(region.PostingsOffset, region.PostingsLength, out var view)
            ? new PostingBlockReader(view)
            : new PostingBlockReader(_source, region.PostingsOffset, region.PostingsLength, Scratch);

        if (!postings.AdvanceTo(ordinal))
            return 0;

        while (postings.TryReadEntry(out int candidate, out int frequency))
        {
            if (candidate == ordinal)
                return frequency;

            if (candidate > ordinal)
                break;
        }

        return 0;
    }

    /// <summary>The term at <paramref name="index"/>, decoded — the vocabulary enumeration's read.</summary>
    private string ReadTerm(int index)
    {
        int entry = EntryOffset(_termsTableOffset, index);
        int termLength = ReadInt32(entry, "term length");

        return Encoding.UTF8.GetString(Slice(entry + sizeof(int), termLength, "term"));
    }

    /// <summary>
    /// Reads the entry at <paramref name="index"/>, comparing its term against <paramref name="wanted"/>
    /// when one is given.
    /// </summary>
    /// <remarks>
    /// The term's bytes are compared in place and never decoded, because the binary search that calls
    /// this reads only the comparison.
    /// </remarks>
    /// <summary>
    /// Compares the entry at <paramref name="index"/> with the wanted bytes and returns its offset.
    /// </summary>
    /// <remarks>
    /// Only the term is read on a comparison. The five integers that follow it are read by
    /// <see cref="ReadStoredTermEntry"/> once the binary search has found the entry, so a step that
    /// does not match pays for one slice and one comparison rather than five source reads.
    /// </remarks>
    private int CompareTermEntry(int index, ReadOnlySpan<byte> wanted, out int comparison)
    {
        int entry = EntryOffset(_termsTableOffset, index);
        int termLength = ReadInt32(entry, "term length");

        var term = Slice(entry + sizeof(int), termLength, "term");
        comparison = wanted.IsEmpty ? 0 : term.SequenceCompareTo(wanted);

        // The stored term is not decoded. A binary search calls this once per step and reads only the
        // comparison, so decoding it allocated log2(vocabulary) strings per look-up — and decoding it
        // after the reads below would read a scratch buffer they may have refilled. The bytes are
        // compared in place, which is what the search needs.
        return entry;
    }

    /// <summary>Reads the five integers an entry stores after its term bytes.</summary>
    private StoredTermEntry ReadStoredTermEntry(int entry)
    {
        int termLength = ReadInt32(entry, "term length");

        int documentFrequency = ReadInt32(entry + sizeof(int) + termLength, "document frequency");
        int postingsOffset = ReadInt32(entry + (2 * sizeof(int)) + termLength, "postings offset");
        int postingsLength = ReadInt32(entry + (3 * sizeof(int)) + termLength, "postings length");

        // Validate the postings region here rather than at the first view: a corrupt offset or
        // length reaching ArraySegmentSource.TryView throws ArgumentOutOfRangeException instead of
        // the documented InvalidDataException. Empty posting lists (length 0) are allowed at any
        // in-bounds offset; a non-empty region must lie after the header.
        if (postingsLength < 0
            || postingsOffset < 0
            || postingsOffset > _source.Length - postingsLength
            || (postingsLength > 0 && postingsOffset < SegmentWriter.HeaderBytes))
        {
            throw new InvalidDataException("a term's postings run outside the segment");
        }

        if (_version < SegmentWriter.Version)
        {
            return new StoredTermEntry(documentFrequency, postingsOffset, postingsLength, 0, 0);
        }

        return new StoredTermEntry(
            documentFrequency,
            postingsOffset,
            postingsLength,
            ReadInt32(entry + (4 * sizeof(int)) + termLength, "maximum term frequency"),
            ReadInt32(entry + (5 * sizeof(int)) + termLength, "minimum document length"));
    }

    private string ReadLengthPrefixed(int at, out int after)
    {
        int length = ReadInt32(at, "string length");
        after = at + sizeof(int) + length;

        return Encoding.UTF8.GetString(Slice(at + sizeof(int), length, "string"));
    }

    /// <summary>
    /// The bytes at <c>[at, at + length)</c>, viewed when the source can and copied into the calling
    /// thread's scratch when it cannot. <b>Valid until the next read on this thread.</b>
    /// </summary>
    private ReadOnlySpan<byte> Slice(int at, int length, string what)
    {
        if (at < SegmentWriter.HeaderBytes || length < 0 || length > _source.Length - at)
            throw new InvalidDataException($"a {what} runs outside the segment");

        if (_source.TryView(at, length, out var view))
            return view;

        var scratch = Scratch;

        if (scratch.Length < length)
        {
            scratch = new byte[Math.Max(length, scratch.Length * 2)];
            _scratchByThread = scratch;
        }

        _source.Read(at, length, scratch);

        return scratch.AsSpan(0, length);
    }

    private int EntryOffset(int tableOffset, int index) =>
        ReadInt32(tableOffset + (index * sizeof(int)), "table entry");

    private int ReadInt32(int at, string what)
    {
        // Written as a subtraction, not `at + sizeof(int) > _source.Length`: an offset read from the
        // segment is an int, so a value near int.MaxValue wraps the addition negative and passes a
        // check written that way.
        if (at < SegmentWriter.HeaderBytes || at > _source.Length - sizeof(int))
            throw new InvalidDataException($"a {what} points outside the segment");

        return _source.ReadInt32(at);
    }

    private void ArgumentOutOfRange(int ordinal)
    {
        if (ordinal < 0 || ordinal >= DocumentCount)
            throw new ArgumentOutOfRangeException(nameof(ordinal), ordinal, $"the segment holds {DocumentCount} document(s)");
    }

    private int TableOffset(int at, int count, int width, string what)
    {
        long offset = _source.ReadInt64(at);

        if (offset < SegmentWriter.HeaderBytes || (count > 0 && offset + ((long)count * width) > _source.Length))
            throw new InvalidDataException($"the {what} table does not fit the segment");

        return (int)offset;
    }
}
