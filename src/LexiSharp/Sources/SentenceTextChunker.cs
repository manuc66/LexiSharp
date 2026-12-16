using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Sources;

/// <summary>
/// The reference <see cref="ITextChunker"/> LexiSharp owns: a recursive, span-preserving
/// grouper — paragraphs first, then the sentences <see cref="SentenceSplitter"/> reports in
/// them, then clauses, words and finally characters when a unit still exceeds the budget.
/// Every chunk is a verbatim slice of the source with its span kept.
/// </summary>
/// <remarks>
/// <para>
/// What is owned here, and why this implementation and no larger one. Chunking is where a RAG
/// pipeline's quality is usually decided, and the honest options differ in what they take on a
/// maintainer's shoulders: a token-aware chunker owns a tokenizer (whose? a model's, which
/// LexiSharp does not ship), a semantic chunker owns embeddings, a structure-aware one owns a
/// markdown or PDF parser. A recursive grouper over units the library already splits — with
/// their spans already tested — owns none of those: boundaries are natural ones (paragraph,
/// sentence, clause, word) before characters, and every chunk is
/// <c>source[Start..Start+Length]</c>. Callers who need semantic or model-token cuts implement
/// <see cref="ITextChunker"/> themselves; the seam is the point, this class is the
/// deterministic starting point.
/// </para>
/// <para>
/// The budget's unit is the caller's measure: characters by default, or whatever
/// <c>measure</c> counts (typically the target model's tokens) when one is supplied — the
/// measure receives each candidate slice whole, because a tokenizer's count over a slice is
/// not the sum of its counts over sentences, and LexiSharp owns no model's tokenizer to
/// assume otherwise. Chunks never straddle a paragraph boundary: a paragraph that fits the
/// budget is its own chunk however small, a larger one is grouped by sentences inside it, a
/// sentence larger still falls back to clauses (<c>, ; :</c>), then words, then a hard
/// character split for a single word over budget — the budget yields only as far down the
/// hierarchy as it must, never before. Optional sentence overlap
/// (<c>overlapSentences</c>) re-seeds each sentence-group
/// chunk with the previous chunk's last sentences (within the same paragraph); it duplicates
/// text the caller then owns at pack time, which is why it defaults to none. The default budget
/// of 1200 is an unmeasured starting point, not a recommendation — no corpus in this repository
/// was measured against it, so tune it (or measure in your model's tokens) on your own data.
/// </para>
/// <para>
/// Markdown structure is not special here either — headings are text lines the splitter reads
/// as prose, and a heading joins its paragraph. For section-respecting cuts use
/// <see cref="MarkdownTextChunker"/>, which makes headings hard boundaries and delegates the
/// grouping inside each section to this chunker (or yours). The splitter is immutable and safe
/// for concurrent use, like <see cref="SentenceSplitter"/> itself.
/// </para>
/// </remarks>
public sealed class SentenceTextChunker : ITextChunker
{
    private readonly SentenceSplitter _splitter;
    private readonly int _budget;
    private readonly Func<string, int> _measure;
    private readonly int _overlapSentences;

    /// <param name="splitter">Sentence splitter to group by; null uses <see cref="SentenceSplitter.Default"/>.</param>
    /// <param name="budget">
    /// Maximum chunk length in measure units. Default: 1200 (characters, with no
    /// <paramref name="measure"/>).
    /// </param>
    /// <param name="measure">
    /// Counts a candidate chunk slice in budget units; null counts characters
    /// (<c>text.Length</c>). A measure that throws propagates its exception; one that returns a
    /// negative cost is rejected.
    /// </param>
    /// <param name="overlapSentences">
    /// Sentences of a finished sentence-group chunk repeated at the start of the next one, in
    /// the same paragraph. Default: 0 (a partition, no duplicated text).
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="budget"/> is not positive, or <paramref name="overlapSentences"/> is negative.
    /// </exception>
    public SentenceTextChunker(SentenceSplitter? splitter = null, int budget = 1200, Func<string, int>? measure = null, int overlapSentences = 0)
    {
        if (budget < 1)
            throw new ArgumentOutOfRangeException(nameof(budget), budget, "budget must be at least 1.");

        if (overlapSentences < 0)
            throw new ArgumentOutOfRangeException(nameof(overlapSentences), overlapSentences, "overlapSentences must be non-negative.");

        _splitter = splitter ?? SentenceSplitter.Default;
        _budget = budget;
        _measure = measure ?? (static text => text.Length);
        _overlapSentences = overlapSentences;
    }

    /// <inheritdoc />
    public string Name => _overlapSentences > 0
        ? $"sentence-chunks({_budget},overlap={_overlapSentences})"
        : $"sentence-chunks({_budget})";

    /// <inheritdoc />
    public IReadOnlyList<TextChunk> Chunk(string documentId, string text)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentNullException.ThrowIfNull(text);

        var chunks = new List<TextChunk>();
        int index = 0;

        void Emit(int start, int end)
        {
            if (end > start)
                chunks.Add(new TextChunk(documentId, index++, text.Substring(start, end - start), start, end - start));
        }

        int MeasureSlice(int start, int end)
        {
            int cost = _measure(text.Substring(start, end - start));

            if (cost < 0)
                throw new InvalidOperationException(
                    $"The budget measure returned a negative cost ({cost}) while chunking document '{documentId}'.");

            return cost;
        }

        void EmitHard(int start, int end)
        {
            // Last resort for a single word over budget: halve until the measure fits (a
            // one-character piece is emitted as-is — no measure can be argued below that).
            if (end - start <= 1 || MeasureSlice(start, end) <= _budget)
            {
                Emit(start, end);
                return;
            }

            int mid = start + (end - start) / 2;
            EmitHard(start, mid);
            EmitHard(mid, end);
        }

        void EmitPieces(IReadOnlyList<(int Start, int End)> pieces, Action<(int Start, int End)> tooLarge)
        {
            int groupStart = -1;
            int groupEnd = -1;

            void Flush()
            {
                if (groupStart >= 0)
                {
                    Emit(groupStart, groupEnd);
                    groupStart = -1;
                }
            }

            foreach (var piece in pieces)
            {
                if (MeasureSlice(piece.Start, piece.End) > _budget)
                {
                    Flush();
                    tooLarge(piece);
                    continue;
                }

                if (groupStart >= 0 && MeasureSlice(groupStart, piece.End) > _budget)
                    Flush();

                if (groupStart < 0)
                    groupStart = piece.Start;

                groupEnd = piece.End;
            }

            Flush();
        }

        void EmitSentenceFallback((int Start, int End) sentence)
        {
            // Clauses first (a sentence is usually too long by clauses, not by words), then
            // words, then the hard split. Each level only runs on pieces the level above
            // could not fit.
            EmitPieces(ClausePieces(text, sentence), piece =>
                EmitPieces(WordPieces(text, piece), word => EmitHard(word.Start, word.End)));
        }

        void ChunkParagraph((int Start, int End) paragraph)
        {
            var spans = _splitter.Split(text.AsSpan(paragraph.Start, paragraph.End - paragraph.Start));
            var group = new List<(int Start, int End)>();

            void FlushGroup()
            {
                if (group.Count > 0)
                    Emit(group[0].Start, group[^1].End);
            }

            foreach (SentenceSpan span in spans)
            {
                var sentence = (Start: paragraph.Start + span.Start, End: paragraph.Start + span.End);

                if (group.Count > 0 && MeasureSlice(group[0].Start, sentence.End) > _budget)
                {
                    var tail = _overlapSentences > 0
                        ? group.Skip(Math.Max(0, group.Count - _overlapSentences)).ToList()
                        : new List<(int Start, int End)>();

                    FlushGroup();
                    group = tail;

                    // An overlap seed the next sentence still cannot join is dropped from the
                    // front: overlap must never manufacture a chunk of repeated text alone.
                    while (group.Count > 0 && MeasureSlice(group[0].Start, sentence.End) > _budget)
                        group.RemoveAt(0);
                }

                if (group.Count == 0 && MeasureSlice(sentence.Start, sentence.End) > _budget)
                {
                    EmitSentenceFallback(sentence);
                    continue;
                }

                group.Add(sentence);
            }

            FlushGroup();
        }

        foreach (var paragraph in ParagraphSpans(text))
        {
            if (MeasureSlice(paragraph.Start, paragraph.End) <= _budget)
                Emit(paragraph.Start, paragraph.End);
            else
                ChunkParagraph(paragraph);
        }

        return chunks;
    }

    /// <summary>
    /// The trimmed spans of the blank-line-separated blocks in <paramref name="text"/>, in
    /// order. A block is consecutive non-blank lines; its span runs from its first non-whitespace
    /// character to just past its last.
    /// </summary>
    private static List<(int Start, int End)> ParagraphSpans(string text)
    {
        var spans = new List<(int Start, int End)>();
        (int Start, int End)? open = null;
        int position = 0;

        while (position <= text.Length)
        {
            int lineStart = position;
            int newline = text.IndexOf('\n', position);
            int lineEnd = newline < 0 ? text.Length : newline;

            if (lineEnd > lineStart && text[lineEnd - 1] == '\r')
                lineEnd--;

            int firstNonWhitespace = -1;
            int lastNonWhitespace = -1;

            for (int k = lineStart; k < lineEnd; k++)
            {
                if (!char.IsWhiteSpace(text[k]))
                {
                    if (firstNonWhitespace < 0)
                        firstNonWhitespace = k;

                    lastNonWhitespace = k;
                }
            }

            if (firstNonWhitespace < 0)
            {
                if (open is { } block)
                {
                    spans.Add(block);
                    open = null;
                }
            }
            else if (open is null)
            {
                open = (firstNonWhitespace, lastNonWhitespace + 1);
            }
            else
            {
                open = (open.Value.Start, lastNonWhitespace + 1);
            }

            if (newline < 0)
                break;

            position = newline + 1;
        }

        if (open is { } last)
            spans.Add(last);

        return spans;
    }

    /// <summary>Clause spans of a sentence: split after <c>, ; :</c>, whitespace trimmed around pieces.</summary>
    private static List<(int Start, int End)> ClausePieces(string text, (int Start, int End) sentence)
    {
        var pieces = new List<(int Start, int End)>();
        int i = sentence.Start;

        while (i < sentence.End)
        {
            while (i < sentence.End && char.IsWhiteSpace(text[i]))
                i++;

            if (i >= sentence.End)
                break;

            int start = i;

            while (i < sentence.End)
            {
                char c = text[i++];
                if (c is ',' or ';' or ':')
                    break;
            }

            int end = i;

            while (end > start && char.IsWhiteSpace(text[end - 1]))
                end--;

            if (end > start)
                pieces.Add((start, end));
        }

        return pieces;
    }

    /// <summary>Word spans of a unit: maximal runs of non-whitespace.</summary>
    private static List<(int Start, int End)> WordPieces(string text, (int Start, int End) unit)
    {
        var pieces = new List<(int Start, int End)>();
        int i = unit.Start;

        while (i < unit.End)
        {
            while (i < unit.End && char.IsWhiteSpace(text[i]))
                i++;

            if (i >= unit.End)
                break;

            int start = i;

            while (i < unit.End && !char.IsWhiteSpace(text[i]))
                i++;

            pieces.Add((start, i));
        }

        return pieces;
    }
}
