
using System.Numerics;

namespace LexiSharp.Core;

/// <summary>
/// One term's posting entries as a document-at-a-time pass needs them: the ordinals and term
/// frequencies of the entries, addressable at the same time as every other term's.
/// </summary>
/// <remarks>
/// <para>
/// The term-at-a-time pass resolves one term, walks its list, and moves on; it can afford to hand the
/// list out as a <see cref="PostingView"/> over whatever memory the index owns. A document-at-a-time
/// pass needs every term's list open at once, so it needs references it can keep in an array and index
/// repeatedly — <see cref="PostingView"/> is a <c>ref struct</c> and cannot be stored, and the arrays
/// behind it are what an index can actually lend. This is that plate: the arrays themselves, not a
/// view over them.
/// </para>
/// <para>
/// The ordinal is the index's own, so it indexes <see cref="IPostingArrayIndex.LengthsByOrdinal"/>
/// directly. The entries ascend by ordinal and hold one entry per document, which is the layout the
/// index's flat postings already have.
/// </para>
/// </remarks>
internal readonly struct PostingArrays
{
    public PostingArrays(int[] ordinals, int[] frequencies)
    {
        Ordinals = ordinals;
        Frequencies = frequencies;
    }

    /// <summary>Document ordinals, ascending, one per document carrying the term.</summary>
    public int[] Ordinals { get; }

    /// <summary>Term frequency at the same position in <see cref="Ordinals"/>.</summary>
    public int[] Frequencies { get; }

    /// <summary>Number of posting entries.</summary>
    public int Count => Ordinals.Length;

    /// <summary>A term the index does not hold: nothing to walk, and nothing to contribute.</summary>
    public static PostingArrays Empty => new([], []);
}

/// <summary>
/// Capability of an index that can hand a whole query's posting arrays out at once, which is what a
/// document-at-a-time traversal needs and a term-at-a-time fold does not.
/// </summary>
/// <remarks>
/// <para>
/// The traversal sums one document at a time and keeps only the page window, so it never needs a
/// score buffer as long as the ordinal space — the buffer whose <c>Array.Clear</c> is measured at
/// 9.1-9.6 µs of a 13-21 µs tail query at 500,000 documents. What it does need is a cursor per term,
/// and a cursor is a position in an array that outlives the walk.
/// </para>
/// <para>
/// Internal, like <see cref="IAccumulatingIndex"/>: an index that cannot lend its postings as arrays
/// — one that decodes them a block at a time, or holds them behind a dictionary of occurrences — does
/// not implement this, and the engine keeps the accumulator for it rather than failing.
/// </para>
/// </remarks>
internal interface IPostingArrayIndex
{
    /// <summary>
    /// Token count per ordinal, in the layout the accumulation loops read, or <c>null</c> when this
    /// index cannot expose one array covering its whole ordinal space.
    /// </summary>
    int[]? LengthsByOrdinal { get; }

    /// <summary>
    /// The posting arrays for <paramref name="term"/>, or <c>false</c> when the term is out of
    /// vocabulary. The arrays stay valid for the lifetime of the index, which is what lets a caller
    /// keep one per query term for the whole traversal.
    /// </summary>
    bool TryResolvePostingArrays(string term, out PostingArrays postings);
}

/// <summary>
/// An <see cref="IPostingArrayIndex"/> that can also resolve a term given as characters, so a query
/// term that is its own normalized form never becomes a string on the cursor path either.
/// </summary>
internal interface ISpanPostingArrayIndex : IPostingArrayIndex, IReadOnlyTextIndex
{
    /// <inheritdoc cref="IPostingArrayIndex.TryResolvePostingArrays(string, out PostingArrays)"/>
    bool TryResolvePostingArrays(ReadOnlySpan<char> term, out PostingArrays postings);
}

/// <summary>
/// The destination of a document-at-a-time traversal: one call per document holding at least one
/// query term, with the score already summed in query order.
/// </summary>
/// <remarks>
/// It is an interface rather than a window because the engine, not the traversal, owns what a
/// candidate costs: the finalisation step, the metadata filter, the facet counter and the
/// minimum-score gate all live on the same object here, exactly as they do on the accumulator's
/// finish loop.
/// </remarks>
internal interface IDocumentScoreSink
{
    /// <summary>Offers the document at <paramref name="ordinal"/> with its summed score.</summary>
    void Score(int ordinal, double score);
}

/// <summary>One term's contribution to a document, from that document's term frequency and length.</summary>
/// <remarks>
/// The common half of <see cref="IPostingWeight"/> (which also names its term) and
/// <see cref="IResolvedWeight"/> (whose postings the caller already holds), so one traversal can be
/// generic over either.
/// </remarks>
internal interface IWeightFunction
{
    /// <summary>The term's contribution to a document with this frequency and token count.</summary>
    double Weight(int termFrequency, int documentLength);
}

/// <summary>
/// The document-at-a-time scoring pass: one cursor per query term, the smallest current ordinal
/// scored, and the window updated as each document is finished.
/// </summary>
/// <remarks>
/// <para>
/// A document's score is the sum of its terms in <b>query order</b>, written as a write for the first
/// term that holds it and an add for every term after — the same sequence of operations, on the same
/// <see cref="double"/>s, that the term-at-a-time accumulator performs when it folds the terms one
/// list at a time. That is what makes the page bit-identical, ties included, and the parity tests
/// assert it rather than infer it from a matching ranking.
/// </para>
/// <para>
/// Nothing here is allocated at corpus size, and the walk is proportional to the postings it is
/// given: the cursor array is one <c>int</c> per query term, the score slots are one block wide, and
/// the traversal jumps to the next block holding a posting instead of clearing every block of the
/// ordinal space. The price of that is the per-block scan of the cursors, which is why the engine
/// takes this path only at the sparsest reaches that take an accumulating pass at all: re-measured
/// against the generation-stamped accumulator, the scan costs more per entry everywhere denser
/// (see <c>CursorDensityDivisor</c> in <c>RankedTextSearchEngine</c>).
/// </para>
/// </remarks>
internal static class DocumentAtATime
{
    /// <summary>
    /// Scores every document holding at least one of <paramref name="postings"/>' terms, in ascending
    /// ordinal order, and offers each to <paramref name="sink"/>.
    /// </summary>
    /// <param name="weights">One per posting array, in query order.</param>
    /// <param name="postings">The query terms' posting arrays, aligned with <paramref name="weights"/>.</param>
    /// <param name="lengths">Token count per ordinal; must cover every ordinal in the postings.</param>
    /// <param name="sink">Receives each document's ordinal and score.</param>
    /// <param name="eligibility">Optional per-request ordinal gate evaluated before scoring.</param>
    public static void Score<TWeight>(
        ReadOnlySpan<TWeight> weights,
        Span<PostingArrays> postings,
        int[] lengths,
        IDocumentScoreSink sink,
        OrdinalEligibility? eligibility = null)
        where TWeight : struct, IWeightFunction
    {
        int terms = weights.Length;

        if (terms == 0)
            return;

        // Block-at-a-time: process a contiguous run of document ordinals for every query term before
        // emitting any of them. This keeps each term's postings walk sequential and gives the sink
        // documents in ascending ordinal order, exactly as the cursor merge did, while letting a
        // later SIMD pass work on the per-document score slots. The cursor positions land on the
        // same entries the merge would have reached, so the two are interchangeable.
        // The width of a block is also the width of the presence bitmap below, one bit per slot.
        const int BlockSize = 64;

        // One int per query term: on the stack for any query a person types, and on the heap only
        // for a machine-generated one. The cursors always start at zero, and the initializer is
        // what makes that true rather than an assumption about the caller's buffer.
        Span<int> cursors = terms <= 64 ? stackalloc int[terms] : new int[terms];

        // One slot per document of a block, and one bit per slot saying whether it holds a score.
        // The bitmap is the whole of a block's bookkeeping: a block costs a store to start and a
        // trailing-zero walk to emit, whatever its width, so a block holding one document pays for
        // one document rather than for sixty-four. Nothing clears the slots — a first touch writes,
        // and the emit step zeroes what it read — which is what keeps a sparse query's cost
        // proportional to the postings it walks instead of to the blocks it spans.
        Span<double> scores = stackalloc double[BlockSize];

        int docCount = lengths.Length;

        // The traversal visits the blocks its postings hold, not the corpus's blocks. A block is the
        // unit of the block-at-a-time walk, so clearing one is what lets a document in it be scored
        // — and a block no term reaches holds no document to score, which is what makes skipping it
        // exact rather than an optimisation that could miss one. Without the skip the pass cleared
        // the whole ordinal space 64 entries at a time, so a query reaching three documents paid
        // for every document in the corpus: the cost the traversal exists to avoid, paid in the
        // pass chosen for sparse queries.
        while (true)
        {
            int next = int.MaxValue;

            for (int t = 0; t < terms; t++)
            {
                int at = cursors[t];

                if (at < postings[t].Count && postings[t].Ordinals[at] < next)
                    next = postings[t].Ordinals[at];
            }

            if (next == int.MaxValue)
                break; // every term's postings are exhausted

            int baseOrd = next - (next % BlockSize);
            int blockEnd = Math.Min(baseOrd + BlockSize, docCount);

            ulong touched = 0;

            for (int t = 0; t < terms; t++)
            {
                int[] ordinals = postings[t].Ordinals;
                int[] frequencies = postings[t].Frequencies;
                int at = cursors[t];

                while (at < ordinals.Length && ordinals[at] < blockEnd)
                {
                    int ord = ordinals[at];
                    int idx = ord - baseOrd;
                    ulong bit = 1UL << idx;

                    if (eligibility is not null && !eligibility.IsEligible(ord))
                    {
                        at++;
                        continue;
                    }

                    double contribution = weights[t].Weight(frequencies[at], lengths[ord]);

                    // First touch writes, later ones add — copied from the merge so a contribution
                    // of zero keeps the document alive in the sink, exactly as before. The bit is
                    // what makes a first touch a fact rather than an inference from score == 0.
                    if ((touched & bit) == 0)
                    {
                        scores[idx] = contribution;
                        touched |= bit;
                    }
                    else
                    {
                        scores[idx] += contribution;
                    }

                    at++;
                }

                cursors[t] = at;
            }

            // Ascending slot order, which is ascending ordinal order: the sink sees the documents
            // in the order the block walk produced them, so the offer order matches the merge's.
            while (touched != 0)
            {
                int slot = BitOperations.TrailingZeroCount(touched);
                touched &= touched - 1;

                sink.Score(baseOrd + slot, scores[slot]);
                scores[slot] = 0;
            }
        }
    }
}
