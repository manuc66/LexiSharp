using LexiSharp.Core;

namespace LexiSharp.Sources;

/// <summary>
/// A code-oriented <see cref="ITextChunker"/>: a new chunk starts at a line that looks like a
/// declaration (C#, Java/Kotlin, JavaScript/TypeScript, Python, Rust, Go, ...), while consecutive
/// non-declaration lines are grouped up to the character budget. Overlong declarations fall back
/// to line-boundary splits, and a file with no recognizable declaration behaves like
/// <see cref="LineTextChunker"/>.
/// </summary>
/// <remarks>
/// This is deliberately a lightweight heuristic rather than a parser per language: it keeps
/// verbatim source spans, line boundaries and deterministic output, so chunks remain citable and
/// the metadata stage can stamp line numbers and symbol/file filters without owning a grammar.
/// </remarks>
public sealed class CodeTextChunker : ITextChunker
{
    private readonly int _budget;

    /// <param name="budget">Maximum chunk length in UTF-16 characters. Default: 1200.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="budget"/> is not positive.</exception>
    public CodeTextChunker(int budget = 1200)
    {
        if (budget < 1)
            throw new ArgumentOutOfRangeException(nameof(budget), budget, "budget must be at least 1.");

        _budget = budget;
    }

    /// <inheritdoc />
    public string Name => $"code-symbol-chunks({_budget})";

    /// <inheritdoc />
    public IReadOnlyList<TextChunk> Chunk(string documentId, string text)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentNullException.ThrowIfNull(text);

        var chunks = new List<TextChunk>();

        if (text.Length == 0)
            return chunks;

        int index = 0;
        int currentStart = -1;
        int position = 0;

        void Emit(int start, int end)
        {
            if (end > start)
                chunks.Add(new TextChunk(documentId, index++, text.Substring(start, end - start), start, end - start));
        }

        void EmitLongLine(int start, int end)
        {
            int cursor = start;

            while (cursor < end)
            {
                int sliceEnd = cursor + Math.Min(_budget, end - cursor);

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

            bool startsSymbol = IsDeclaration(text.AsSpan(lineStart, lineLength));

            if (currentStart >= 0 && startsSymbol && lineStart > currentStart)
            {
                Emit(currentStart, lineStart);
                currentStart = -1;
            }

            if (lineLength > _budget)
            {
                if (currentStart >= 0 && currentStart < lineStart)
                    Emit(currentStart, lineStart);

                EmitLongLine(lineStart, lineEnd);
                currentStart = -1;
                continue;
            }

            if (currentStart >= 0 && lineEnd - currentStart > _budget)
            {
                Emit(currentStart, lineStart);
                currentStart = lineStart;
            }

            if (currentStart < 0)
                currentStart = lineStart;
        }

        if (currentStart >= 0 && currentStart < text.Length)
            Emit(currentStart, text.Length);

        return chunks;
    }

    private static bool IsDeclaration(ReadOnlySpan<char> line)
    {
        // Trim trailing CR/LF and leading indentation; nested members in common code sit within
        // a handful of levels, while statements deeper than that are not declaration boundaries.
        while (line.Length > 0 && (line[^1] == '\n' || line[^1] == '\r'))
            line = line[..^1];

        int indent = 0;
        while (indent < line.Length && (line[indent] == ' ' || line[indent] == '\t'))
            indent++;

        if (indent > 12)
            return false;

        ReadOnlySpan<char> trimmed = line[indent..].TrimEnd();

        if (trimmed.Length == 0)
            return false;

        if (trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("/*", StringComparison.Ordinal)
            || trimmed.StartsWith('*')
            || trimmed.StartsWith('#')
            || trimmed.StartsWith('[')
            || trimmed.StartsWith('@')
            || trimmed.StartsWith("\"", StringComparison.Ordinal)
            || trimmed.StartsWith("using ", StringComparison.Ordinal)
            || trimmed.StartsWith("import ", StringComparison.Ordinal)
            || trimmed.StartsWith("package ", StringComparison.Ordinal)
            || trimmed.StartsWith("namespace ", StringComparison.Ordinal))
            return false;

        // Control-flow statements end with a brace but are not declarations.
        if (trimmed.StartsWith("if ", StringComparison.Ordinal)
            || trimmed.StartsWith("if(", StringComparison.Ordinal)
            || trimmed.StartsWith("for ", StringComparison.Ordinal)
            || trimmed.StartsWith("for(", StringComparison.Ordinal)
            || trimmed.StartsWith("foreach ", StringComparison.Ordinal)
            || trimmed.StartsWith("while ", StringComparison.Ordinal)
            || trimmed.StartsWith("while(", StringComparison.Ordinal)
            || trimmed.StartsWith("switch ", StringComparison.Ordinal)
            || trimmed.StartsWith("switch(", StringComparison.Ordinal)
            || trimmed.StartsWith("catch ", StringComparison.Ordinal)
            || trimmed.StartsWith("catch(", StringComparison.Ordinal)
            || trimmed.StartsWith("else", StringComparison.Ordinal)
            || trimmed.StartsWith("using (", StringComparison.Ordinal)
            || trimmed.StartsWith("using(", StringComparison.Ordinal)
            || trimmed.StartsWith("lock ", StringComparison.Ordinal)
            || trimmed.StartsWith("lock(", StringComparison.Ordinal))
            return false;

        if (HasKeywordPrefix(trimmed))
            return true;

        // Top-level declarations without a visibility keyword.
        if (trimmed.StartsWith("class ", StringComparison.Ordinal)
            || trimmed.StartsWith("struct ", StringComparison.Ordinal)
            || trimmed.StartsWith("record ", StringComparison.Ordinal)
            || trimmed.StartsWith("interface ", StringComparison.Ordinal)
            || trimmed.StartsWith("enum ", StringComparison.Ordinal)
            || trimmed.StartsWith("def ", StringComparison.Ordinal)
            || trimmed.StartsWith("async def ", StringComparison.Ordinal)
            || trimmed.StartsWith("fn ", StringComparison.Ordinal)
            || trimmed.StartsWith("func ", StringComparison.Ordinal)
            || trimmed.StartsWith("type ", StringComparison.Ordinal)
            || trimmed.StartsWith("impl ", StringComparison.Ordinal)
            || trimmed.StartsWith("trait ", StringComparison.Ordinal)
            || trimmed.StartsWith("fun ", StringComparison.Ordinal))
            return true;

        if (indent == 0
            && (trimmed.StartsWith("const ", StringComparison.Ordinal)
                || trimmed.StartsWith("let ", StringComparison.Ordinal)
                || trimmed.StartsWith("var ", StringComparison.Ordinal)
                || trimmed.StartsWith("function ", StringComparison.Ordinal)
                || trimmed.StartsWith("async function ", StringComparison.Ordinal)
                || trimmed.StartsWith("export ", StringComparison.Ordinal)))
            return true;

        // Method-like lines without a visibility keyword: Foo(...) { ... }, void Foo() { ... }.
        // Requiring a closing brace on the same line keeps ordinary calls/statements out.
        int openParen = trimmed.IndexOf('(');
        int closeParen = trimmed.IndexOf(')');

        return openParen > 0
            && closeParen > openParen
            && trimmed.EndsWith('{')
            && !trimmed.StartsWith("return ", StringComparison.Ordinal)
            && !trimmed.StartsWith("throw ", StringComparison.Ordinal);
    }

    private static bool HasKeywordPrefix(ReadOnlySpan<char> trimmed)
    {
        // A declaration keyword must be a whole word followed by whitespace or punctuation.
        foreach (string keyword in AccessKeywords)
        {
            if (trimmed.StartsWith(keyword, StringComparison.Ordinal)
                && (trimmed.Length == keyword.Length
                    || char.IsWhiteSpace(trimmed[keyword.Length])
                    || trimmed[keyword.Length] == '('))
                return true;
        }

        return false;
    }

    private static readonly string[] AccessKeywords =
    [
        "public", "private", "protected", "internal", "static", "sealed", "abstract",
        "partial", "async", "override", "virtual", "extern", "unsafe", "readonly",
        "pub", "export", "default", "delegate", "event", "record",
    ];
}
