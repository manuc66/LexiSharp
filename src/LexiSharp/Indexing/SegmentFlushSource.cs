using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using LexiSharp.Core;

namespace LexiSharp.Indexing;

/// <summary>
/// A chain's live corpus, renumbered densely, as the index <see cref="SegmentWriter"/> writes from.
/// </summary>
/// <remarks>
/// <para>
/// A segment cannot hold a gap — <see cref="SegmentWriter"/> refuses a corpus with a free ordinal slot —
/// so writing one from a chain is a compaction rather than a copy. Tombstoned documents drop out, the
/// live ones are renumbered <c>0 … count-1</c>, and the ordinals rearrange underneath them. That is why
/// a commit is the one point in a chain's life at which every ordinal changes, and it is a step the
/// caller schedules rather than something a query does.
/// </para>
/// <para>
/// Everything a write needs is already measured in this file's prototype: a segment write at 40,000
/// documents costs <b>about 0.9 s and 126 MB allocated</b> for a 108 MB segment. That is the number a
/// caller commits for, and it is why a commit is a batch operation.
/// </para>
/// <para>
/// The vocabulary is the union of the chain's, in code-point order, because that is the order the
/// format's dictionary is read in. A term held by two segments is one entry.
/// </para>
/// </remarks>
internal sealed class SegmentFlushSource : ITextIndex, ISpanAccumulatingIndex, IVocabularyIndex
{
    private readonly SegmentChain _chain;

    /// <summary>Dense local ordinal → the chain-wide ordinal that owns it, or -1 for a dead slot.</summary>
    /// <remarks>Null when the corpus is a full overlay: local ordinal equals chain ordinal.</remarks>
    private readonly int[]? _renumber;

    /// <summary>Whether the chain's ordinals renumber to themselves, in which case compaction is a copy.</summary>
    private readonly bool _identity;

    /// <summary>
    /// The lists one term's resolution fills, kept across terms and cleared for each.
    /// </summary>
    /// <remarks>
    /// The writer resolves every term in the dictionary, one after another, so the six lists a
    /// resolution needs are the same six every time. Allocating them per term paid a `List` object and
    /// its doubling growth once per term — 100,000 times for a corpus of 2M posting entries, where the
    /// fixed cost of the machinery dwarfs the entries it carries. Measured with the benchmark's two
    /// rows, the write is 89% of a commit's allocation and this is where most of it goes.
    /// </remarks>
    private readonly List<int> _ordinals = [];
    private readonly List<int> _frequencies = [];
    private readonly List<int> _compacted = [];
    private readonly List<int> _compactedFrequencies = [];

    private List<int>? _positions;
    private List<int>? _compactedPositions;

    private readonly int _count;

    /// <summary>Dense length table, or null when the full-overlay path reads the overlay's own.</summary>
    private readonly int[]? _lengths;

    private readonly string[] _terms;

    /// <summary>Local ordinal to document, or null when the full-overlay path reads the chain directly.</summary>
    private readonly SearchDocument?[]? _byLocal;

    public SegmentFlushSource(SegmentChain chain)
    {
        ArgumentNullException.ThrowIfNull(chain);

        _chain = chain;

        // Bounded by the ordinal space the fold addresses, not by the live document count: a document
        // removed from the overlay frees its ordinal but the space keeps it, so the live count is
        // smaller than the range a valid ordinal can land in.
        int space = chain.OrdinalSpace;

        // A store whose live corpus is only the overlay with every ordinal slot occupied is the common
        // commit right after a load: no tombstones, no gaps, local ordinal equals chain ordinal. The
        // overlay already owns the lengths and the documents, so the flush source needs neither a
        // renumber table nor a document array — 240 KB at the 20,000-document benchmark.
        bool overlayOnly = true;

        for (int i = 0; i < chain.SegmentsForTest.Count; i++)
        {
            if (chain.SegmentsForTest[i].Count > 0)
            {
                overlayOnly = false;
                break;
            }
        }

        if (overlayOnly && chain.Count == space)
        {
            _renumber = null;
            _identity = true;
            _lengths = null;
            _byLocal = null;
            _count = space;
            _terms = chain.CollectLiveDistinctTerms();
            return;
        }

        var renumber = new int[space];
        var lengths = new int[space];

        // The live documents, in chain order, renumbered densely. Tombstoned and freed ordinals map to
        // -1 and are skipped everywhere below.
        var byLocal = new SearchDocument?[space];
        int local = 0;
        bool identity = true;

        for (int ordinal = 0; ordinal < space; ordinal++)
        {
            var document = chain.DocumentAt(ordinal);

            if (document is null)
            {
                renumber[ordinal] = -1;
                identity = false;

                continue;
            }

            renumber[ordinal] = local;
            identity &= local == ordinal;
            byLocal[local] = document;
            lengths[local] = chain.DocumentLength(document.Id);
            local++;
        }

        _renumber = renumber;
        _lengths = lengths;
        _byLocal = byLocal;

        // Whether the renumbering is the identity — no tombstone, no freed ordinal, no gap. When it is,
        // the compaction below has nothing to drop and nothing to merge, and the lists it builds are
        // three of the six a term's resolution allocates.
        _identity = identity;
        _count = local;
        _terms = chain.CollectLiveDistinctTerms();
    }

    public int Count => _count;

    public int VocabularySize => _terms.Length;

    public long CorpusTokenCount
    {
        get
        {
            if (_lengths is not { } lengths)
                return _chain.CorpusTokenCount;

            long tokens = 0;

            for (int ordinal = 0; ordinal < _count; ordinal++)
                tokens += lengths[ordinal];

            return tokens;
        }
    }

    public double AverageDocumentLength => _count == 0 ? 0 : (double)CorpusTokenCount / _count;

    public IEnumerable<string> Vocabulary => _terms;

    /// <summary>
    /// The one-shot vocabulary array the writer owns for this flush. The writer sorts it in place by
    /// code point instead of copying it into another list first; no other caller reads it after.
    /// </summary>
    internal string[] TermsForWrite => _terms;

    public IReadOnlyCollection<SearchDocument> Documents
    {
        get
        {
            var documents = new SearchDocument[_count];

            if (_byLocal is null)
            {
                for (int ordinal = 0; ordinal < _count; ordinal++)
                {
                    documents[ordinal] = _chain.DocumentAt(ordinal)
                        ?? throw new InvalidOperationException(
                            $"the chain holds ordinal {ordinal}, which has no document behind it");
                }

                return documents;
            }

            var renumber = _renumber!;

            for (int ordinal = 0; ordinal < renumber.Length; ordinal++)
            {
                if (renumber[ordinal] < 0)
                    continue;

                // The renumber table maps a chain ordinal to a compact slot only for a document that is
                // live, so a null here is a broken table rather than a gap to skip.
                documents[renumber[ordinal]] = _chain.DocumentAt(ordinal)
                    ?? throw new InvalidOperationException(
                        $"the chain holds ordinal {ordinal}, which has no document behind it");
            }

            return documents;
        }
    }

    public bool Contains(string documentId) => _chain.Contains(documentId);

    public int DocumentFrequency(string term) => _chain.DocumentFrequency(term);

    public int CorpusFrequency(string term) => _chain.CorpusFrequency(term);

    /// <summary>
    /// Capacity for one term's postings, summed across the chain's sources.
    /// </summary>
    /// <remarks>
    /// Summed as <b>occurrences</b>, not document frequencies: a segment's df counts distinct
    /// documents while its postings hold one entry per occurrence, and a term appearing twice in a
    /// document is two entries. This is measured by walking the postings, and the walk happens here
    /// rather than in the caller so that the writer's own cursor over a term's region is not disturbed
    /// by a second walk of the same segment.
    /// </remarks>
    private int PostingCapacity(string term)
    {
        int capacity = 0;

        for (int s = 0; s < _chain.SegmentCount; s++)
            capacity += _chain.SegmentsForTest[s].CountPostings(term);

        capacity += _chain.OverlayPostingCount(term);

        return capacity;
    }

    public int TermFrequency(string documentId, string term) => _chain.TermFrequency(documentId, term);

    public int DocumentLength(string documentId) => _chain.DocumentLength(documentId);

    public IReadOnlyList<string> GetTerms(string documentId) => _chain.GetTerms(documentId);

    public IReadOnlyList<int> GetTermPositions(string documentId, string term) =>
        _chain.GetTermPositions(documentId, term);

    public bool TryGetDocument(string documentId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SearchDocument? document) =>
        _chain.TryGetDocument(documentId, out document);

    public TextIndexStatistics GetStatistics() => TextIndexStatistics.From(this);

    public IReadOnlyCollection<string> Fields => [TextFields.Default];

    int IAccumulatingIndex.OrdinalSpace => _count;

    SearchDocument? IAccumulatingIndex.DocumentAt(int ordinal) =>
        ordinal >= 0 && ordinal < _count
            ? (_byLocal is { } byLocal ? byLocal[ordinal] : _chain.DocumentAt(ordinal))
            : null;

    int IAccumulatingIndex.OrdinalOf(string documentId)
    {
        int chainOrdinal = _chain.OrdinalOf(documentId);

        if (chainOrdinal < 0)
            return -1;

        return _renumber is { } renumber ? renumber[chainOrdinal] : chainOrdinal;
    }

    void IAccumulatingIndex.Accumulate<TWeight>(TWeight weight, ScoreAccumulator accumulator) =>
        throw new NotSupportedException("a flush source is written, not searched");

    /// <summary>
    /// Resolves a term to its postings in the dense space, across every generation and the overlay.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One walk per source, in generation order then the overlay — the same order the fold sees them,
    /// so the frequencies are the numbers the read path summed. The walk appends to a list rather than
    /// into a pre-sized array: the size a term's postings will take is not known without walking them,
    /// and a second walk to find out would disturb the reader's scratch.
    /// </para>
    /// <para>
    /// A <see cref="SegmentReader"/> that cannot view its bytes fetches blocks into one scratch buffer,
    /// so two walks of the same segment interleaved overwrite each other. Every walk here is finished
    /// before the next begins.
    /// </para>
    /// </remarks>
    bool ISpanAccumulatingIndex.TryResolvePostings(ReadOnlySpan<char> term, bool withPositions, out PostingView postings)
    {
        var ordinals = _ordinals;
        var frequencies = _frequencies;
        var positions = withPositions ? _positions ??= [] : null;

        ordinals.Clear();
        frequencies.Clear();
        positions?.Clear();

        for (int s = 0; s < _chain.SegmentCount; s++)
            _chain.SegmentsForTest[s].AppendGlobalPostings(
                term,
                _chain.BaseOf(s),
                ordinals,
                frequencies,
                positions);

        // The overlay's postings are held in memory, so they cost no fetch and no walk of a region.
        _chain.CollectOverlayPostings(term, ordinals, frequencies, positions);

        if (_identity)
        {
            // Nothing to drop and nothing to merge: the ordinals already ascend, strictly, in the dense
            // space. The arrays are still copies, because a PostingView's span does not keep its source
            // alive, but the three lists and their doubling growth are not.
            // The lists are fields, reused term by term, and their spans are handed over instead of
            // copied into arrays: three ToArray calls a term, over every term of the dictionary, were
            // about 130 MB of a 100,000-document commit. The lists outlive the view, so the spans stay
            // valid for the whole write.
            ReadOnlySpan<int> lengths = _lengths is { } lengthArray ? lengthArray : _chain.OverlayLengths;

            postings = new PostingView(
                CollectionsMarshal.AsSpan(ordinals),
                CollectionsMarshal.AsSpan(frequencies),
                lengths,
                positions is null ? default : CollectionsMarshal.AsSpan(positions),
                positions);

            return true;
        }

        // Renumber into the dense space, dropping the tombstoned and the freed, and aggregate the
        // occurrences a document holds into one entry: the layout stores one (ordinal, frequency) pair
        // per document with an ascending, strictly distinct ordinal, and a document holding a term three
        // times is one posting with a frequency of 3 — not three postings.
        var compacted = _compacted;
        var compactedFrequencies = _compactedFrequencies;
        var compactedPositions = withPositions ? _compactedPositions ??= [] : null;
        var renumbering = _renumber!;

        compacted.Clear();
        compactedFrequencies.Clear();
        compactedPositions?.Clear();
        int positionAt = 0;

        for (int i = 0; i < ordinals.Count; i++)
        {
            int renumbered = renumbering[ordinals[i]];
            int frequency = frequencies[i];
            int nextPositionAt = positionAt + frequency;

            if (renumbered < 0)
            {
                positionAt = nextPositionAt;

                continue;
            }

            int local = renumbered;

            // The sources are walked in ascending ordinal order and each document's occurrences land
            // consecutively, so the last entry written is this document's when the ordinals repeat.
            if (compacted.Count > 0 && compacted[^1] == local)
            {
                compactedFrequencies[^1] += frequency;

                AppendPositions(compactedPositions, positions, positionAt, nextPositionAt);

                positionAt = nextPositionAt;

                continue;
            }

            compacted.Add(local);
            compactedFrequencies.Add(frequency);

            AppendPositions(compactedPositions, positions, positionAt, nextPositionAt);

            positionAt = nextPositionAt;
        }

        if (compacted.Count == 0)
        {
            // Defensive view: the flush vocabulary is live-only, so the writer should not resolve a
            // term with no live postings. Keep an empty view here rather than letting the writer build
            // offsets from an empty list.
            postings = new PostingView([], [], _lengths!);

            return true;
        }

        postings = new PostingView(
            CollectionsMarshal.AsSpan(compacted),
            CollectionsMarshal.AsSpan(compactedFrequencies),
            _lengths!,
            compactedPositions is null ? default : CollectionsMarshal.AsSpan(compactedPositions),
            compactedPositions);

        return true;
    }

    /// <summary>
    /// Copies <c>[from, to)</c> of <paramref name="source"/> into <paramref name="target"/>, when the
    /// caller is compacting positions at all.
    /// </summary>
    /// <remarks>
    /// The two lists exist under the same flag — both are held only while positions are being
    /// resolved — so the read is checked on the pair rather than on one and an assumption about
    /// the other. That is the whole content of the two <c>!</c> it replaces, and it is stated once
    /// here instead of at each of the two places a document's positions land.
    /// </remarks>
    private static void AppendPositions(List<int>? target, List<int>? source, int from, int to)
    {
        if (target is { } into && source is { } positions)
            for (int k = from; k < to; k++)
                into.Add(positions[k]);
    }

    void ITextIndex.Index(IEnumerable<SearchDocument> documents) =>
        throw new NotSupportedException("a flush source is written, not written to");

    void ITextIndex.Add(SearchDocument document) =>
        throw new NotSupportedException("a flush source is written, not written to");

    bool ITextIndex.Remove(string documentId) =>
        throw new NotSupportedException("a flush source is written, not written to");

    void ITextIndex.Clear() =>
        throw new NotSupportedException("a flush source is written, not written to");

    int ISpanAccumulatingIndex.SpanDocumentFrequency(ReadOnlySpan<char> term) =>
        _chain.DocumentFrequency(term.ToString());

    void ISpanAccumulatingIndex.AccumulateResolved<TWeight>(in PostingView postings, TWeight weight, ScoreAccumulator accumulator) =>
        throw new NotSupportedException("a flush source is written, not searched");
}
