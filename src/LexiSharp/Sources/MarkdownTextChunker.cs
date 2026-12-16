using LexiSharp.Core;

namespace LexiSharp.Sources;

/// <summary>
/// The structure-aware <see cref="ITextChunker"/>: markdown headings (<c>#</c> to
/// <c>######</c>) are hard boundaries — a chunk never straddles two sections — and the
/// grouping inside each section is delegated to an inner chunker (the
/// <see cref="SentenceTextChunker"/> by default), with spans rebased onto the whole document
/// and indexes renumbered in reading order.
/// </summary>
/// <remarks>
/// <para>
/// Why a separate opt-in class rather than a flag on the sentence chunker: heading structure
/// is a property of markdown sources, not of text in general, and every framework that splits
/// on headers ships it as its own splitter for exactly that reason. Making it the default
/// would silently change chunking for plain-text corpora; leaving it a class keeps the
/// sentence chunker's contract about sentences only. The preamble before the first heading is
/// a section of its own. A heading line is part of its section's text, so the section's first
/// chunk starts with the heading verbatim; later chunks of the same section do not repeat it
/// (contextual enrichment or parent expansion are the tools for that, not chunk text).
/// </para>
/// <para>
/// Detection is line-based and deliberately small: up to three leading spaces, one to six
/// <c>#</c>, then a space or end of line; lines inside ``` or ~~~ fences are never headings.
/// It is not a markdown parser — setext headings (underlined with <c>===</c>/<c>---</c>),
/// nested fences and headings indented past three spaces are not recognized, and a fence
/// marker inside a paragraph toggles fence state like anywhere else. Chunks are still verbatim
/// slices whenever the inner chunker produces slices: inner offsets are rebased by the
/// section's start, and a synthesized inner chunk (<c>Start = -1</c>) stays synthesized.
/// </para>
/// </remarks>
public sealed class MarkdownTextChunker : ITextChunker
{
    private readonly ITextChunker _inner;

    /// <param name="inner">
    /// The chunker applied inside each section; null uses a default <see cref="SentenceTextChunker"/>.
    /// </param>
    public MarkdownTextChunker(ITextChunker? inner = null)
    {
        _inner = inner ?? new SentenceTextChunker();
    }

    /// <inheritdoc />
    public string Name => $"markdown({_inner.Name})";

    /// <inheritdoc />
    public IReadOnlyList<TextChunk> Chunk(string documentId, string text)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentNullException.ThrowIfNull(text);

        var chunks = new List<TextChunk>();
        int index = 0;

        foreach ((int start, int end) in SectionSpans(text))
        {
            var innerChunks = _inner.Chunk(documentId, text.Substring(start, end - start));

            if (innerChunks is null)
                throw new InvalidOperationException($"The chunker '{_inner.Name}' returned null chunks for document '{documentId}'.");

            foreach (TextChunk chunk in innerChunks)
            {
                if (chunk is null)
                    throw new InvalidOperationException($"The chunker '{_inner.Name}' returned a null chunk for document '{documentId}'.");

                if (!string.Equals(chunk.DocumentId, documentId, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"The chunker '{_inner.Name}' returned a chunk for document '{chunk.DocumentId}' while chunking '{documentId}'.");

                int rebasedStart = chunk.Start >= 0 ? start + chunk.Start : -1;
                chunks.Add(new TextChunk(documentId, index++, chunk.Text, rebasedStart, chunk.Length));
            }
        }

        return chunks;
    }

    /// <summary>
    /// The spans of the heading-delimited sections, preamble first when it holds any
    /// non-whitespace. Blank-only regions produce no section.
    /// </summary>
    private static List<(int Start, int End)> SectionSpans(string text)
    {
        var headingStarts = new List<int>();
        bool inFence = false;
        int position = 0;

        while (position <= text.Length)
        {
            int lineStart = position;
            int newline = text.IndexOf('\n', position);
            int lineEnd = newline < 0 ? text.Length : newline;

            if (lineEnd > lineStart && text[lineEnd - 1] == '\r')
                lineEnd--;

            int content = SkipUpToThreeSpaces(text, lineStart, lineEnd);

            if (IsFence(text, content, lineEnd))
            {
                inFence = !inFence;
            }
            else if (!inFence && IsHeading(text, content, lineEnd))
            {
                headingStarts.Add(lineStart);
            }

            if (newline < 0)
                break;

            position = newline + 1;
        }

        var sections = new List<(int Start, int End)>();
        int sectionStart = 0;

        foreach (int headingStart in headingStarts)
        {
            if (headingStart > sectionStart && ContainsNonWhitespace(text, sectionStart, headingStart))
                sections.Add((sectionStart, headingStart));

            sectionStart = headingStart;
        }

        if (sectionStart < text.Length && ContainsNonWhitespace(text, sectionStart, text.Length))
            sections.Add((sectionStart, text.Length));

        return sections;
    }

    private static int SkipUpToThreeSpaces(string text, int start, int end)
    {
        int i = start;
        int spaces = 0;

        while (i < end && text[i] == ' ' && spaces < 3)
        {
            i++;
            spaces++;
        }

        return i;
    }

    private static bool IsFence(string text, int content, int end) =>
        end - content >= 3
        && ((text[content] == '`' && text[content + 1] == '`' && text[content + 2] == '`')
            || (text[content] == '~' && text[content + 1] == '~' && text[content + 2] == '~'));

    private static bool IsHeading(string text, int content, int end)
    {
        int i = content;
        int hashes = 0;

        while (i < end && text[i] == '#')
        {
            i++;
            hashes++;
        }

        return hashes is >= 1 and <= 6 && (i >= end || text[i] is ' ' or '\t');
    }

    private static bool ContainsNonWhitespace(string text, int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
                return true;
        }

        return false;
    }
}
