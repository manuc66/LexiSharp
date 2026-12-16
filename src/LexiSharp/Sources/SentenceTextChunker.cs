using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Sources;

/// <summary>
/// The reference <see cref="ITextChunker"/> LexiSharp owns: groups consecutive sentences —
/// as <see cref="SentenceSplitter"/> reports them — into chunks within a budget, each chunk a
/// verbatim slice of the source with its span kept.
/// </summary>
/// <remarks>
/// <para>
/// What is owned here, and why this implementation and no larger one. Chunking is where a RAG
/// pipeline's quality is usually decided, and the honest options differ in what they take on a
/// maintainer's shoulders: a token-aware chunker owns a tokenizer (whose? a model's, which
/// LexiSharp does not ship), a semantic chunker owns embeddings, a structure-aware one owns a
/// markdown or PDF parser. Grouping the sentences the library already splits — with their
/// spans already tested — owns none of those: boundaries are sentence boundaries and every
/// chunk is <c>source[Start..Start+Length]</c>. Callers who need semantic, heading-aware or
/// overlapping cuts implement <see cref="ITextChunker"/> themselves; the seam is the point,
/// this class is the deterministic starting point.
/// </para>
/// <para>
/// The budget's unit is the caller's measure: characters by default, or whatever
/// <c>measure</c> counts (typically the target model's tokens) when one is supplied — the
/// measure receives each candidate chunk slice whole, because a tokenizer's count over a slice
/// is not the sum of its counts over sentences, and LexiSharp owns no model's tokenizer to
/// assume otherwise. Two consequences of that size, stated rather than hidden. A sentence
/// longer than the budget becomes a chunk of its own, over budget: splitting it mid-sentence
/// would manufacture the broken fragments <see cref="SentenceSplitter"/> exists to avoid, so
/// the budget yields at sentence boundaries. And there is no overlap between chunks: overlapping
/// chunks duplicate text the packer then has to merge, which is a second owned behaviour; a
/// caller who wants overlap writes their chunker. The default budget of 1200 is an unmeasured
/// starting point, not a recommendation — no corpus in this repository was measured against it,
/// so tune it (or measure in your model's tokens) on your own data.
/// </para>
/// <para>
/// Markdown structure is not special here: headings and code fences are text the sentence
/// splitter reads as prose. The chunker runs over a loaded document's body (front matter
/// already stripped by the loaders), so a heading line joins the first sentence after it
/// rather than anchoring its own chunk. The splitter is immutable and safe for concurrent use,
/// like <see cref="SentenceSplitter"/> itself.
/// </para>
/// </remarks>
public sealed class SentenceTextChunker : ITextChunker
{
    private readonly SentenceSplitter _splitter;
    private readonly int _budget;
    private readonly Func<string, int> _measure;

    /// <param name="splitter">Sentence splitter to group by; null uses <see cref="SentenceSplitter.Default"/>.</param>
    /// <param name="budget">
    /// Maximum chunk length in measure units, sentence boundaries aside. Default: 1200
    /// (characters, with no <paramref name="measure"/>).
    /// </param>
    /// <param name="measure">
    /// Counts a candidate chunk slice in budget units; null counts characters
    /// (<c>text.Length</c>). A measure that throws propagates its exception; one that returns a
    /// negative cost is rejected.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="budget"/> is not positive.</exception>
    public SentenceTextChunker(SentenceSplitter? splitter = null, int budget = 1200, Func<string, int>? measure = null)
    {
        if (budget < 1)
            throw new ArgumentOutOfRangeException(nameof(budget), budget, "budget must be at least 1.");

        _splitter = splitter ?? SentenceSplitter.Default;
        _budget = budget;
        _measure = measure ?? (static text => text.Length);
    }

    /// <inheritdoc />
    public string Name => $"sentence-chunks({_budget})";

    /// <inheritdoc />
    public IReadOnlyList<TextChunk> Chunk(string documentId, string text)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentNullException.ThrowIfNull(text);

        var sentences = _splitter.Split(text);

        if (sentences.Count == 0)
            return Array.Empty<TextChunk>();

        var chunks = new List<TextChunk>(sentences.Count);
        int index = 0;
        int chunkStart = -1;
        int chunkEnd = -1;

        void Flush()
        {
            if (chunkStart < 0)
                return;

            chunks.Add(new TextChunk(
                documentId, index++, text.Substring(chunkStart, chunkEnd - chunkStart), chunkStart, chunkEnd - chunkStart));
            chunkStart = -1;
        }

        foreach (SentenceSpan sentence in sentences)
        {
            // The candidate chunk is the whole source slice from its first sentence's start to
            // this sentence's end, whitespace between sentences included — that slice is the
            // text that gets indexed, so the budget is spent on it, and the measure sees it
            // whole rather than as a sum over sentences.
            if (chunkStart >= 0)
            {
                string candidate = text.Substring(chunkStart, sentence.End - chunkStart);
                int cost = _measure(candidate);

                if (cost < 0)
                    throw new InvalidOperationException(
                        $"The budget measure returned a negative cost ({cost}) while chunking document '{documentId}'.");

                if (cost > _budget)
                    Flush();
            }

            if (chunkStart < 0)
                chunkStart = sentence.Start;

            chunkEnd = sentence.End;
        }

        Flush();

        return chunks;
    }
}
