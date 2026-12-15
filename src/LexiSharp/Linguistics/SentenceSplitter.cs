using System.Buffers;
using System.Collections.Frozen;

namespace LexiSharp.Linguistics;

/// <summary>
/// A sentence located in a source text, as the half-open character range
/// <c>[Start, Start + Length)</c>.
/// </summary>
/// <param name="Start">Zero-based UTF-16 index of the sentence's first character.</param>
/// <param name="Length">Number of UTF-16 characters the sentence covers.</param>
public readonly record struct SentenceSpan(int Start, int Length)
{
    /// <summary>Exclusive end index (<c>Start + Length</c>) of the sentence in the source text.</summary>
    public int End => Start + Length;

    /// <summary>Returns the sentence's source characters.</summary>
    /// <param name="text">The text the span was produced from.</param>
    /// <exception cref="ArgumentOutOfRangeException">The span does not fit in <paramref name="text"/>.</exception>
    public string Slice(ReadOnlySpan<char> text) => text.Slice(Start, Length).ToString();
}

/// <summary>Configuration for the <see cref="SentenceSplitter"/>.</summary>
public sealed record SentenceSplitterOptions
{
    /// <summary>
    /// Abbreviations, without their trailing period, that do not end a sentence when followed by
    /// a capital letter. Null or empty uses the built-in English/French set. Default: the built-in
    /// set.
    /// </summary>
    /// <remarks>
    /// The built-in list is a starting point, not a complete lexicon: <c>dr</c>, <c>mrs</c>,
    /// <c>etc</c>, <c>fig</c>, <c>m</c>, <c>mme</c> and about thirty others. A single capital letter
    /// (<c>J.</c>) and a dotted initialism (<c>U.S.</c>) never end a sentence regardless of this
    /// set, because no list can enumerate initials.
    /// </remarks>
    public IReadOnlySet<string>? Abbreviations { get; init; }
}

/// <summary>
/// Splits text into sentences and reports where each one sits in the source.
/// </summary>
/// <remarks>
/// <para>
/// A boundary is a terminator (<c>. ! ? … 。 ！ ？ ؟ । ॥</c>) followed by whitespace or the end of
/// the text, or a paragraph break (a blank line). The terminator and any closing quote or bracket
/// after it belong to the sentence, and the span never includes leading or trailing whitespace.
/// </para>
/// <para>
/// A period that does not end a sentence — an abbreviation, an initial, a dotted initialism, a
/// decimal or a domain name — is the reason this is not a <c>Split('.')</c>. The rules are
/// deliberately conservative in one direction: when two readings are plausible the splitter does
/// <b>not</b> split. An under-split sentence is a coarser snippet; an over-split one is a fragment
/// that reads as broken text.
/// </para>
/// <para>
/// A single line break is whitespace, not a boundary, because hard-wrapped prose and line-oriented
/// logs both exist and the two readings conflict. A caller with one sentence per line splits the
/// lines first and passes each line. A list marker (<c>1.</c>) is read as a sentence end; no rule
/// distinguishes it from a numbered year at the end of a sentence without a lexicon.
/// </para>
/// <para>
/// The splitter is immutable and safe for concurrent use. It allocates the result list and nothing
/// per character; the sentences themselves are slices of the caller's text, materialized only when
/// <see cref="SentenceSpan.Slice"/> is called.
/// </para>
/// </remarks>
public sealed class SentenceSplitter
{
    private static readonly SearchValues<char> Terminators =
        SearchValues.Create(".!?\u2026\u3002\uFF01\uFF1F\u061F\u0964\u0965");

    private static readonly SearchValues<char> Closers =
        SearchValues.Create("\"')]}\u2019\u201D\u00BB\u203A");

    private static readonly FrozenSet<string> DefaultAbbreviations = new[]
    {
        "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "etc", "fig", "figs",
        "inc", "ltd", "co", "corp", "dept", "univ", "approx", "al", "cf", "ed", "eds",
        "vol", "vols", "p", "pp", "av", "bd", "mme", "mm", "mlle", "pr", "ste",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly FrozenSet<string> _abbreviations;
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _abbreviationLookup;

    /// <summary>The default configuration: built-in abbreviation list, no custom settings.</summary>
    public static SentenceSplitter Default { get; } = new();

    /// <summary>Creates a splitter.</summary>
    /// <param name="options">Abbreviation overrides; null uses the built-in list.</param>
    public SentenceSplitter(SentenceSplitterOptions? options = null)
    {
        options ??= new SentenceSplitterOptions();

        _abbreviations = options.Abbreviations is { Count: > 0 }
            ? options.Abbreviations.ToFrozenSet(StringComparer.OrdinalIgnoreCase)
            : DefaultAbbreviations;
        _abbreviationLookup = _abbreviations.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>
    /// The abbreviations that suppress a sentence break, without their trailing period, compared
    /// case-insensitively.
    /// </summary>
    public IReadOnlySet<string> Abbreviations => _abbreviations;

    /// <summary>Splits <paramref name="text"/> into sentences, in reading order.</summary>
    /// <param name="text">The text to split.</param>
    /// <returns>One span per sentence; empty for a blank or empty text.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    public IReadOnlyList<SentenceSpan> Split(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        return Split(text.AsSpan());
    }

    /// <summary>Splits <paramref name="text"/> into sentences, in reading order.</summary>
    /// <param name="text">The text to split.</param>
    /// <returns>One span per sentence; empty for a blank or empty text.</returns>
    public IReadOnlyList<SentenceSpan> Split(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
            return Array.Empty<SentenceSpan>();

        var spans = new List<SentenceSpan>();
        int start = -1;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (char.IsWhiteSpace(c))
            {
                if (start >= 0 && (c == '\n' || c == '\r') && IsParagraphBreak(text, i, out int next))
                {
                    Add(spans, text, start, i);
                    start = -1;
                    i = next - 1;
                }

                continue;
            }

            if (start < 0)
                start = i;

            if (!Terminators.Contains(c))
                continue;

            // The terminator, its repeats and any closing quote or bracket right after it all
            // belong to the sentence. "stop." and "stop?!" end the same sentence; "stop.\"" does
            // too when the quote closes the speech.
            int runEnd = i + 1;

            while (runEnd < text.Length
                   && (Terminators.Contains(text[runEnd]) || Closers.Contains(text[runEnd])))
            {
                runEnd++;
            }

            // A terminator glued to the next character is not a boundary: "3.14", "example.com",
            // "e.g.x". Only whitespace or the end of the text closes a sentence.
            if (runEnd < text.Length && !char.IsWhiteSpace(text[runEnd]))
            {
                i = runEnd - 1;
                continue;
            }

            if (c == '.' && IsAbbreviation(text, start, i))
            {
                i = runEnd - 1;
                continue;
            }

            Add(spans, text, start, runEnd);
            start = -1;
            i = runEnd - 1;
        }

        if (start >= 0)
            Add(spans, text, start, text.Length);

        return spans;
    }

    /// <summary>
    /// Whether the whitespace run starting at <paramref name="index"/> contains a blank line, and
    /// where the run ends.
    /// </summary>
    /// <remarks>
    /// <c>\r\n</c> is one line break, not two: the <c>\r</c> counts only when no <c>\n</c> follows
    /// it, which is what keeps a Windows file from splitting at every line.
    /// </remarks>
    private static bool IsParagraphBreak(ReadOnlySpan<char> text, int index, out int end)
    {
        int breaks = 0;

        end = index;

        while (end < text.Length && char.IsWhiteSpace(text[end]))
        {
            if (text[end] == '\n')
                breaks++;
            else if (text[end] == '\r' && (end + 1 >= text.Length || text[end + 1] != '\n'))
                breaks++;

            end++;
        }

        return breaks >= 2;
    }

    /// <summary>
    /// Whether the period at <paramref name="dot"/> closes an abbreviation or an initial rather
    /// than a sentence.
    /// </summary>
    /// <remarks>
    /// The token is read back from the sentence start, letters and periods only, so <c>U.S</c> and
    /// <c>J.R.R</c> arrive whole. A one-letter token is an initial (<c>J. Smith</c>) and a token
    /// made only of one-letter segments is a dotted initialism (<c>U.S.</c>); both are treated as
    /// abbreviations, which means a sentence ending on an initialism is not split. That is the
    /// under-splitting direction the class documents on purpose.
    /// </remarks>
    private bool IsAbbreviation(ReadOnlySpan<char> text, int start, int dot)
    {
        int begin = dot;

        while (begin > start && (char.IsLetter(text[begin - 1]) || text[begin - 1] == '.'))
            begin--;

        ReadOnlySpan<char> token = text[begin..dot];

        if (token.IsEmpty)
            return false;

        if (IsInitialism(token))
            return true;

        return _abbreviationLookup.Contains(token);
    }

    private static bool IsInitialism(ReadOnlySpan<char> token)
    {
        if (token.Length == 1)
            return char.IsLetter(token[0]);

        bool sawDot = false;
        int segmentLength = 0;

        foreach (char c in token)
        {
            if (c == '.')
            {
                if (segmentLength != 1)
                    return false;

                sawDot = true;
                segmentLength = 0;
                continue;
            }

            if (!char.IsLetter(c))
                return false;

            segmentLength++;
        }

        return sawDot && segmentLength == 1;
    }

    private static void Add(List<SentenceSpan> spans, ReadOnlySpan<char> text, int start, int end)
    {
        while (end > start && char.IsWhiteSpace(text[end - 1]))
            end--;

        if (end > start)
            spans.Add(new SentenceSpan(start, end - start));
    }
}
