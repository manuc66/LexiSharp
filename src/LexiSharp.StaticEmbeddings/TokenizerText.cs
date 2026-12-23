using System.Buffers;
using System.Globalization;
using System.Text;

namespace LexiSharp.StaticEmbeddings;

/// <summary>A pre-tokenized piece along with whether it starts at the beginning of the original input.</summary>
internal readonly record struct PrePiece(string Text, bool AtStart);

/// <summary>Unicode predicates and text helpers shared by the tokenizer pipeline.</summary>
internal static class TokenizerText
{
    public static bool IsWhitespace(Rune rune) => Rune.IsWhiteSpace(rune);

    public static bool IsControl(Rune rune)
    {
        if (rune.Value is '\t' or '\n' or '\r')
            return false;

        // The reference BertNormalizer calls `unicode_categories::is_other`, which covers Cc, Cf
        // and Co but deliberately leaves unassigned code points (Cn) in the text. Surrogates
        // cannot reach this method because a Rune is always a Unicode scalar value.
        return Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
            or UnicodeCategory.Format
            or UnicodeCategory.PrivateUse;
    }

    public static bool IsChineseCharacter(int codePoint) =>
        codePoint is >= 0x4E00 and <= 0x9FFF
            or >= 0x3400 and <= 0x4DBF
            or >= 0x20000 and <= 0x2A6DF
            or >= 0x2A700 and <= 0x2B73F
            or >= 0x2B740 and <= 0x2B81F
            or >= 0x2B920 and <= 0x2CEAF
            or >= 0xF900 and <= 0xFAFF
            or >= 0x2F800 and <= 0x2FA1F;

    public static bool IsPunctuation(Rune rune)
    {
        int value = rune.Value;

        if ((value >= '!' && value <= '/')
            || (value >= ':' && value <= '@')
            || (value >= '[' && value <= '`')
            || (value >= '{' && value <= '~'))
        {
            return true;
        }

        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.ConnectorPunctuation
                or UnicodeCategory.DashPunctuation
                or UnicodeCategory.OpenPunctuation
                or UnicodeCategory.ClosePunctuation
                or UnicodeCategory.InitialQuotePunctuation
                or UnicodeCategory.FinalQuotePunctuation
                or UnicodeCategory.OtherPunctuation => true,
            _ => false,
        };
    }

    /// <summary>
    /// Matches Rust's <c>regex</c> <c>\w</c>: Alphabetic, Mark, Decimal_Number,
    /// Connector_Punctuation and Join_Control.
    /// </summary>
    public static bool IsWordRune(Rune rune)
    {
        int value = rune.Value;

        if (value is 0x200C or 0x200D)
            return true;

        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.UppercaseLetter
                or UnicodeCategory.LowercaseLetter
                or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter
                or UnicodeCategory.OtherLetter
                or UnicodeCategory.LetterNumber
                or UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark
                or UnicodeCategory.DecimalDigitNumber
                or UnicodeCategory.ConnectorPunctuation => true,
            _ => false,
        };
    }

    public static int CountRunes(string text)
    {
        int count = 0;
        int index = 0;

        while (index < text.Length)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(index), out _, out int consumed) != OperationStatus.Done)
                consumed = 1;

            index += consumed;
            count++;
        }

        return count;
    }

    public static string ToLowercase(string text)
    {
        // .NET's invariant casing leaves U+0130 unchanged while the reference Rust/Unicode
        // lowercasing expands it to "i" followed by a combining dot above; it is the only code
        // point where the two mappings differ.
        if (!text.Contains('\u0130'))
            return text.ToLowerInvariant();

        string[] parts = text.Split('\u0130');
        var builder = new StringBuilder(text.Length + parts.Length);

        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                builder.Append('i');
                builder.Append('\u0307');
            }

            builder.Append(parts[i].ToLowerInvariant());
        }

        return builder.ToString();
    }

    public static string StripNonSpacingMarks(string text)
    {
        string decomposed = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);

        foreach (Rune rune in decomposed.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) != UnicodeCategory.NonSpacingMark)
                builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    public static string TrimWhitespace(string text, bool left, bool right)
    {
        int start = 0;

        if (left)
        {
            while (start < text.Length)
            {
                if (Rune.DecodeFromUtf16(text.AsSpan(start), out Rune rune, out int consumed) != OperationStatus.Done)
                    break;

                if (!Rune.IsWhiteSpace(rune))
                    break;

                start += consumed;
            }
        }

        int end = text.Length;

        if (right)
        {
            while (end > start)
            {
                if (Rune.DecodeLastFromUtf16(text.AsSpan(0, end), out Rune rune, out int consumed) != OperationStatus.Done)
                    break;

                if (!Rune.IsWhiteSpace(rune))
                    break;

                end -= consumed;
            }
        }

        return start == 0 && end == text.Length ? text : text[start..end];
    }

    public static bool StartsWithWord(string text, int index)
    {
        if (index >= text.Length)
            return false;

        if (Rune.DecodeFromUtf16(text.AsSpan(index), out Rune rune, out _) != OperationStatus.Done)
            return false;

        return IsWordRune(rune);
    }

    public static bool EndsWithWord(string text, int endExclusive)
    {
        if (endExclusive <= 0)
            return false;

        if (Rune.DecodeLastFromUtf16(text.AsSpan(0, endExclusive), out Rune rune, out _) != OperationStatus.Done)
            return false;

        return IsWordRune(rune);
    }

    public static int WalkBackWhitespace(string text, int index)
    {
        while (index > 0)
        {
            if (Rune.DecodeLastFromUtf16(text.AsSpan(0, index), out Rune rune, out int consumed) != OperationStatus.Done)
                break;

            if (!Rune.IsWhiteSpace(rune))
                break;

            index -= consumed;
        }

        return index;
    }

    public static int WalkForwardWhitespace(string text, int index)
    {
        while (index < text.Length)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(index), out Rune rune, out int consumed) != OperationStatus.Done)
                break;

            if (!Rune.IsWhiteSpace(rune))
                break;

            index += consumed;
        }

        return index;
    }

    public static bool TryReadRune(string text, int index, out Rune rune, out int consumed)
    {
        OperationStatus status = Rune.DecodeFromUtf16(text.AsSpan(index), out rune, out consumed);

        if (status != OperationStatus.Done)
        {
            consumed = index < text.Length ? 1 : 0;
            return false;
        }

        return true;
    }
}
