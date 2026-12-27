using System;

namespace LexiSharp.Indexing;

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
