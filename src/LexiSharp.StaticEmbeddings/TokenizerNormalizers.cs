using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LexiSharp.StaticEmbeddings;

/// <summary>A text normalizer applied to the non-added-token parts of the input.</summary>
internal abstract class StaticTokenizerNormalizer
{
    public abstract string Normalize(string text);
}

internal sealed class BertNormalizer : StaticTokenizerNormalizer
{
    public BertNormalizer(bool cleanText, bool handleChineseCharacters, bool lowercase, bool stripAccents)
    {
        CleanText = cleanText;
        HandleChineseCharacters = handleChineseCharacters;
        Lowercase = lowercase;
        StripAccents = stripAccents;
    }

    public bool CleanText { get; }

    public bool HandleChineseCharacters { get; }

    public bool Lowercase { get; }

    public bool StripAccents { get; }

    public override string Normalize(string text)
    {
        string current = text;

        if (CleanText)
        {
            var cleaned = new StringBuilder(current.Length);

            foreach (Rune rune in current.EnumerateRunes())
            {
                if (rune.Value == 0 || rune.Value == 0xFFFD || TokenizerText.IsControl(rune))
                    continue;

                if (Rune.IsWhiteSpace(rune))
                    cleaned.Append(' ');
                else
                    cleaned.Append(rune.ToString());
            }

            current = cleaned.ToString();
        }

        if (HandleChineseCharacters)
            current = HandleChinese(current);

        // The reference normalizer strips accents before lowercasing: NF-D, drop non-spacing
        // marks, then lowercase.
        if (StripAccents)
            current = TokenizerText.StripNonSpacingMarks(current);

        if (Lowercase)
            current = TokenizerText.ToLowercase(current);

        return current;
    }

    private static string HandleChinese(string text)
    {
        var builder = new StringBuilder(text.Length + 8);

        foreach (Rune rune in text.EnumerateRunes())
        {
            if (TokenizerText.IsChineseCharacter(rune.Value))
            {
                builder.Append(' ');
                builder.Append(rune.ToString());
                builder.Append(' ');
            }
            else
            {
                builder.Append(rune.ToString());
            }
        }

        return builder.ToString();
    }
}

internal sealed class LowercaseNormalizer : StaticTokenizerNormalizer
{
    public override string Normalize(string text) => TokenizerText.ToLowercase(text);
}

internal sealed class UnicodeNormalizer : StaticTokenizerNormalizer
{
    private readonly NormalizationForm _form;

    public UnicodeNormalizer(NormalizationForm form)
    {
        _form = form;
    }

    internal NormalizationForm Form => _form;

    public override string Normalize(string text) => text.Normalize(_form);
}

internal sealed class StripNormalizer : StaticTokenizerNormalizer
{
    private readonly bool _stripLeft;
    private readonly bool _stripRight;

    public StripNormalizer(bool stripLeft, bool stripRight)
    {
        _stripLeft = stripLeft;
        _stripRight = stripRight;
    }

    internal bool StripLeft => _stripLeft;

    internal bool StripRight => _stripRight;

    public override string Normalize(string text) => TokenizerText.TrimWhitespace(text, _stripLeft, _stripRight);
}

internal sealed class SequenceNormalizer : StaticTokenizerNormalizer
{
    private readonly StaticTokenizerNormalizer[] _normalizers;

    public SequenceNormalizer(StaticTokenizerNormalizer[] normalizers)
    {
        _normalizers = normalizers;
    }

    internal StaticTokenizerNormalizer[] Normalizers => _normalizers;

    public override string Normalize(string text)
    {
        string current = text;

        foreach (StaticTokenizerNormalizer normalizer in _normalizers)
            current = normalizer.Normalize(current);

        return current;
    }
}

internal sealed class ReplaceNormalizer : StaticTokenizerNormalizer
{
    private readonly string? _literalPattern;
    private readonly Regex? _regex;
    private readonly string _pattern;
    private readonly string _content;

    private ReplaceNormalizer(string pattern, bool isRegex, Regex? regex, string content)
    {
        _pattern = pattern;
        IsRegex = isRegex;
        _literalPattern = isRegex ? null : pattern;
        _regex = regex;
        _content = content;
    }

    internal string Pattern => _pattern;

    internal bool IsRegex { get; }

    internal string Content => _content;

    public static ReplaceNormalizer FromString(string pattern, string content)
    {
        if (pattern.Length > 0)
            return new ReplaceNormalizer(pattern, isRegex: false, regex: null, content);

        return FromRegex(pattern, content);
    }

    public static ReplaceNormalizer FromRegex(string pattern, string content)
    {
        try
        {
            var regex = new Regex(
                pattern,
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            return new ReplaceNormalizer(pattern, isRegex: true, regex, content);
        }
        catch (NotSupportedException exception)
        {
            throw new NotSupportedException(
                $"Unsupported Replace regex '{pattern}' in tokenizer.json: {exception.Message}",
                exception);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException(
                $"Invalid Replace regex '{pattern}' in tokenizer.json: {exception.Message}",
                exception);
        }
    }

    public override string Normalize(string text)
    {
        if (_literalPattern is not null)
            return text.Replace(_literalPattern, _content, StringComparison.Ordinal);

        string content = _content;
        return _regex!.Replace(text, _ => content);
    }
}

/// <summary>
/// The SentencePiece precompiled normalizer: a double-array trie mapping grapheme clusters
/// (shorter than 6 UTF-8 bytes) or individual characters to replacement strings.
/// </summary>
internal sealed class PrecompiledNormalizer : StaticTokenizerNormalizer
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly uint[] _array;
    private readonly byte[] _normalized;

    internal PrecompiledNormalizer(uint[] array, byte[] normalized)
    {
        _array = array;
        _normalized = normalized;
    }

    internal uint[] Array => _array;

    internal byte[] Normalized => _normalized;

    public static PrecompiledNormalizer FromBase64(string charsMap)
    {
        byte[] bytes;

        try
        {
            bytes = Convert.FromBase64String(charsMap);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("'normalizer.precompiled_charsmap' is not valid base64.", exception);
        }

        if (bytes.Length < 4)
            throw new InvalidDataException("'normalizer.precompiled_charsmap' is too small.");

        uint trieSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));

        if ((trieSize & 3) != 0 || trieSize > (uint)(bytes.Length - 4))
            throw new InvalidDataException("'normalizer.precompiled_charsmap' has an invalid trie size.");

        int unitCount = (int)(trieSize / 4);

        if (unitCount == 0)
            throw new InvalidDataException("'normalizer.precompiled_charsmap' has an empty trie.");

        var array = new uint[unitCount];
        int offset = 4;

        for (int i = 0; i < unitCount; i++)
        {
            array[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + (i * 4), 4));
        }

        int normalizedStart = 4 + (int)trieSize;
        var normalized = new byte[bytes.Length - normalizedStart];
        Buffer.BlockCopy(bytes, normalizedStart, normalized, 0, normalized.Length);

        try
        {
            _ = StrictUtf8.GetCharCount(normalized);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException(
                "'normalizer.precompiled_charsmap' has a replacement table that is not valid UTF-8.",
                exception);
        }

        return new PrecompiledNormalizer(array, normalized);
    }

    public override string Normalize(string text)
    {
        if (text.Length == 0)
            return text;

        var builder = new StringBuilder(text.Length);
        int index = 0;

        while (index < text.Length)
        {
            int length = StringInfo.GetNextTextElementLength(text.AsSpan(index));

            if (length <= 0)
                length = 1;

            ReadOnlySpan<char> grapheme = text.AsSpan(index, length);

            if (Encoding.UTF8.GetByteCount(grapheme) < 6)
            {
                string? whole = Transform(grapheme);

                if (whole is not null)
                {
                    builder.Append(whole);
                    index += length;
                    continue;
                }
            }

            int inner = 0;

            while (inner < length)
            {
                if (Rune.DecodeFromUtf16(grapheme[inner..], out _, out int consumed) != OperationStatus.Done)
                    consumed = 1;

                ReadOnlySpan<char> part = grapheme.Slice(inner, consumed);
                string? replacement = Transform(part);
                builder.Append(replacement ?? part.ToString());
                inner += consumed;
            }

            index += length;
        }

        return builder.ToString();
    }

    private string? Transform(ReadOnlySpan<char> chars)
    {
        Span<byte> buffer = stackalloc byte[16];
        int byteCount = Encoding.UTF8.GetByteCount(chars);
        byte[]? rented = null;

        if (byteCount > buffer.Length)
        {
            rented = new byte[byteCount];
            byteCount = Encoding.UTF8.GetBytes(chars, rented);
            return TransformBytes(rented.AsSpan(0, byteCount));
        }

        byteCount = Encoding.UTF8.GetBytes(chars, buffer);
        return TransformBytes(buffer[..byteCount]);
    }

    private string? TransformBytes(ReadOnlySpan<byte> key)
    {
        int nodePosition = 0;
        uint unit = _array[nodePosition];
        nodePosition ^= Offset(unit);

        foreach (byte value in key)
        {
            if (value == 0)
                break;

            nodePosition ^= value;

            if ((uint)nodePosition >= (uint)_array.Length)
                return null;

            unit = _array[nodePosition];

            if (Label(unit) != value)
                return null;

            nodePosition ^= Offset(unit);

            if (HasLeaf(unit))
            {
                if ((uint)nodePosition >= (uint)_array.Length)
                    return null;

                int valueIndex = Value(_array[nodePosition]);

                if (valueIndex < 0 || valueIndex > _normalized.Length)
                    return null;

                int end = valueIndex;

                while (end < _normalized.Length && _normalized[end] != 0)
                    end++;

                try
                {
                    return StrictUtf8.GetString(_normalized, valueIndex, end - valueIndex);
                }
                catch (DecoderFallbackException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    private static bool HasLeaf(uint unit) => ((unit >> 8) & 1u) == 1u;

    private static int Value(uint unit) => (int)(unit & 0x7FFFFFFFu);

    private static int Label(uint unit) => (int)(unit & 0x800000FFu);

    private static int Offset(uint unit) => (int)((unit >> 10) << (int)((unit & (1u << 9)) >> 6));
}
