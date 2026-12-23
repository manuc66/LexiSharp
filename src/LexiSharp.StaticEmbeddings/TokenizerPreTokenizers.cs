using System.Buffers;
using System.Text;

namespace LexiSharp.StaticEmbeddings;

/// <summary>A pre-tokenizer mapping a normalized piece into one or more pieces.</summary>
internal abstract class StaticTokenizerPreTokenizer
{
    public abstract List<PrePiece> Split(string text, bool atStart);
}

internal sealed class BertPreTokenizer : StaticTokenizerPreTokenizer
{
    public override List<PrePiece> Split(string text, bool atStart)
    {
        var pieces = new List<PrePiece>();

        if (text.Length == 0)
            return pieces;

        var word = new StringBuilder();
        int wordStart = -1;
        int index = 0;

        while (index < text.Length)
        {
            int start = index;

            if (Rune.DecodeFromUtf16(text.AsSpan(index), out Rune rune, out int consumed) != OperationStatus.Done)
            {
                consumed = 1;
                rune = Rune.ReplacementChar;
            }

            if (TokenizerText.IsWhitespace(rune))
            {
                FlushWord();
            }
            else if (TokenizerText.IsPunctuation(rune))
            {
                FlushWord();
                pieces.Add(new PrePiece(text.Substring(start, consumed), atStart && start == 0));
            }
            else
            {
                if (wordStart < 0)
                    wordStart = start;

                word.Append(text, start, consumed);
            }

            index += consumed;
        }

        FlushWord();
        return pieces;

        void FlushWord()
        {
            if (word.Length == 0)
                return;

            pieces.Add(new PrePiece(word.ToString(), atStart && wordStart == 0));
            word.Clear();
            wordStart = -1;
        }
    }
}

internal sealed class WhitespaceSplitPreTokenizer : StaticTokenizerPreTokenizer
{
    public override List<PrePiece> Split(string text, bool atStart)
    {
        var pieces = new List<PrePiece>();
        int index = 0;

        while (index < text.Length)
        {
            int start = index;

            while (index < text.Length)
            {
                if (Rune.DecodeFromUtf16(text.AsSpan(index), out Rune rune, out int consumed) != OperationStatus.Done)
                {
                    consumed = 1;
                }

                if (Rune.IsWhiteSpace(rune))
                    break;

                index += consumed;
            }

            if (index > start)
                pieces.Add(new PrePiece(text[start..index], atStart && start == 0));

            if (index >= text.Length)
                break;

            if (Rune.DecodeFromUtf16(text.AsSpan(index), out _, out int skipped) != OperationStatus.Done)
                skipped = 1;

            index += skipped;
        }

        return pieces;
    }
}

internal sealed class WhitespacePreTokenizer : StaticTokenizerPreTokenizer
{
    public override List<PrePiece> Split(string text, bool atStart)
    {
        var pieces = new List<PrePiece>();
        int pieceStart = -1;
        int kind = 0;
        int index = 0;

        while (index < text.Length)
        {
            int start = index;

            if (Rune.DecodeFromUtf16(text.AsSpan(index), out Rune rune, out int consumed) != OperationStatus.Done)
            {
                consumed = 1;
                rune = Rune.ReplacementChar;
            }

            int runeKind;

            if (Rune.IsWhiteSpace(rune))
                runeKind = 0;
            else if (TokenizerText.IsWordRune(rune))
                runeKind = 1;
            else
                runeKind = 2;

            if (runeKind != kind)
            {
                if (kind != 0 && pieceStart >= 0)
                    pieces.Add(new PrePiece(text[pieceStart..start], atStart && pieceStart == 0));

                kind = runeKind;
                pieceStart = runeKind == 0 ? -1 : start;
            }

            index += consumed;
        }

        if (kind != 0 && pieceStart >= 0)
            pieces.Add(new PrePiece(text[pieceStart..], atStart && pieceStart == 0));

        return pieces;
    }
}

internal sealed class FixedLengthPreTokenizer : StaticTokenizerPreTokenizer
{
    private readonly int _length;

    public FixedLengthPreTokenizer(int length)
    {
        _length = length;
    }

    internal int Length => _length;

    public override List<PrePiece> Split(string text, bool atStart)
    {
        var pieces = new List<PrePiece>();

        if (text.Length == 0)
            return pieces;

        var boundaries = new List<int> { 0 };
        int index = 0;

        while (index < text.Length)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(index), out _, out int consumed) != OperationStatus.Done)
                consumed = 1;

            index += consumed;
            boundaries.Add(index);
        }

        int runeCount = boundaries.Count - 1;

        for (int startRune = 0; startRune < runeCount; startRune += _length)
        {
            int endRune = Math.Min(startRune + _length, runeCount);
            int start = boundaries[startRune];
            int end = boundaries[endRune];
            pieces.Add(new PrePiece(text[start..end], atStart && start == 0));
        }

        return pieces;
    }
}

internal enum MetaspacePrependScheme
{
    Always,
    First,
    Never,
}

internal sealed class MetaspacePreTokenizer : StaticTokenizerPreTokenizer
{
    private readonly int _replacementRune;
    private readonly string _replacement;
    private readonly MetaspacePrependScheme _prependScheme;
    private readonly bool _split;

    public MetaspacePreTokenizer(string replacement, MetaspacePrependScheme prependScheme, bool split)
    {
        _replacement = replacement;
        _replacementRune = replacement.EnumerateRunes().First().Value;
        _prependScheme = prependScheme;
        _split = split;
    }

    internal string Replacement => _replacement;

    internal MetaspacePrependScheme PrependScheme => _prependScheme;

    internal bool SplitEnabled => _split;

    public override List<PrePiece> Split(string text, bool atStart)
    {
        var pieces = new List<PrePiece>();

        if (text.Length == 0)
            return pieces;

        string transformed = text.Contains(' ') ? text.Replace(" ", _replacement, StringComparison.Ordinal) : text;

        bool shouldPrepend = _prependScheme switch
        {
            MetaspacePrependScheme.Always => true,
            MetaspacePrependScheme.First => atStart,
            _ => false,
        };

        if (shouldPrepend && !transformed.StartsWith(_replacement, StringComparison.Ordinal))
            transformed = _replacement + transformed;

        if (!_split)
        {
            pieces.Add(new PrePiece(transformed, atStart));
            return pieces;
        }

        int currentDelimiter = -1;
        int index = 0;

        while (index < transformed.Length)
        {
            int start = index;

            if (Rune.DecodeFromUtf16(transformed.AsSpan(index), out Rune rune, out int consumed) != OperationStatus.Done)
            {
                consumed = 1;
                rune = Rune.ReplacementChar;
            }

            if (rune.Value == _replacementRune)
            {
                if (currentDelimiter < 0)
                {
                    if (start > 0)
                        pieces.Add(new PrePiece(transformed[..start], atStart));
                }
                else
                {
                    pieces.Add(new PrePiece(
                        transformed[currentDelimiter..start],
                        atStart && currentDelimiter == 0));
                }

                currentDelimiter = start;
            }

            index += consumed;
        }

        if (currentDelimiter >= 0)
        {
            pieces.Add(new PrePiece(
                transformed[currentDelimiter..],
                atStart && currentDelimiter == 0));
        }
        else
        {
            pieces.Add(new PrePiece(transformed, atStart));
        }

        return pieces;
    }
}

internal sealed class SequencePreTokenizer : StaticTokenizerPreTokenizer
{
    private readonly StaticTokenizerPreTokenizer[] _pretokenizers;

    public SequencePreTokenizer(StaticTokenizerPreTokenizer[] pretokenizers)
    {
        _pretokenizers = pretokenizers;
    }

    internal StaticTokenizerPreTokenizer[] Pretokenizers => _pretokenizers;

    public override List<PrePiece> Split(string text, bool atStart)
    {
        var current = new List<PrePiece> { new(text, atStart) };

        foreach (StaticTokenizerPreTokenizer pretokenizer in _pretokenizers)
        {
            var next = new List<PrePiece>();

            foreach (PrePiece piece in current)
                next.AddRange(pretokenizer.Split(piece.Text, piece.AtStart));

            current = next;

            if (current.Count == 0)
                break;
        }

        return current;
    }
}
