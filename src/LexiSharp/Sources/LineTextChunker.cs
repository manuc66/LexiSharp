using LexiSharp.Core;

namespace LexiSharp.Sources;

/// <summary>
/// A line-oriented <see cref="ITextChunker"/>: consecutive whole lines are grouped up to the
/// character budget, and only a single line longer than the budget is split further. Every chunk
/// is a verbatim slice of the source with its <see cref="TextChunk.Start"/>/<see cref="TextChunk.Length"/>
/// span preserved, so it can be cited like any other chunk.
/// </summary>
/// <remarks>
/// This is the companion to <see cref="SentenceTextChunker"/> for source code, logs, JSON and other
/// line-structured text: a code file has few sentence terminators, and treating every blank-line
/// separated paragraph as a chunk produced tiny fragments in practice. Lines are kept whole when
/// they fit, so a chunk's boundaries line up with what a reader sees in the editor.
/// </remarks>
public sealed class LineTextChunker : ITextChunker
{
    private readonly int _budget;

    /// <param name="budget">Maximum chunk length in UTF-16 characters. Default: 1200.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="budget"/> is not positive.</exception>
    public LineTextChunker(int budget = 1200)
    {
        if (budget < 1)
            throw new ArgumentOutOfRangeException(nameof(budget), budget, "budget must be at least 1.");

        _budget = budget;
    }

    /// <inheritdoc />
    public string Name => $"line-chunks({_budget})";

    /// <inheritdoc />
    public IReadOnlyList<TextChunk> Chunk(string documentId, string text)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentNullException.ThrowIfNull(text);

        var chunks = new List<TextChunk>();

        if (text.Length == 0)
            return chunks;

        int index = 0;
        int chunkStart = 0;
        int position = 0;

        void Emit(int start, int end)
        {
            if (end > start)
                chunks.Add(new TextChunk(documentId, index++, text.Substring(start, end - start), start, end - start));
        }

        void EmitLongSpan(int start, int end)
        {
            int cursor = start;

            while (cursor < end)
            {
                int length = Math.Min(_budget, end - cursor);
                int sliceEnd = cursor + length;

                // Never cut a UTF-16 surrogate pair in half: the next chunk starts after the
                // whole code point, leaving this one at most one code unit under budget.
                if (sliceEnd < end
                    && sliceEnd > cursor
                    && char.IsHighSurrogate(text[sliceEnd - 1])
                    && char.IsLowSurrogate(text[sliceEnd]))
                    sliceEnd--;

                if (sliceEnd == cursor)
                    sliceEnd++;

                Emit(cursor, sliceEnd);
                cursor = sliceEnd;
            }
        }

        while (position < text.Length)
        {
            int lineStart = position;
            int newline = text.IndexOf('\n', position);
            int lineEnd = newline < 0 ? text.Length : newline + 1;
            int lineLength = lineEnd - lineStart;
            position = lineEnd;

            if (lineLength > _budget)
            {
                if (chunkStart < lineStart)
                    Emit(chunkStart, lineStart);

                EmitLongSpan(lineStart, lineEnd);
                chunkStart = lineEnd;
                continue;
            }

            if (lineStart > chunkStart && lineEnd - chunkStart > _budget)
            {
                Emit(chunkStart, lineStart);
                chunkStart = lineStart;
            }

            // The line now belongs to the current chunk; a line that ends exactly at the budget
            // stays in it and the next line will flush it.
            if (lineEnd == text.Length)
            {
                Emit(chunkStart, lineEnd);
                chunkStart = lineEnd;
            }
            else if (lineEnd - chunkStart == _budget)
            {
                Emit(chunkStart, lineEnd);
                chunkStart = lineEnd;
            }
        }

        if (chunkStart < text.Length)
            Emit(chunkStart, text.Length);

        return chunks;
    }
}
