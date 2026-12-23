using System.Globalization;
using System.Text;

namespace LexiSharp.StaticEmbeddings;

/// <summary>
/// Binary snapshot of a parsed <see cref="StaticEmbeddingTokenizer"/> used by the browser demo to
/// skip re-parsing the large <c>tokenizer.json</c> on later visits. The snapshot carries the
/// original fingerprint, so a reloaded tokenizer signs embeddings exactly like a JSON load.
/// </summary>
internal static class StaticTokenizerBinary
{
    private const int Magic = 0x4B54534C;
    private const int Version = 1;

    public static byte[] Serialize(StaticEmbeddingTokenizer tokenizer)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Version);
        WriteNormalizer(writer, tokenizer.Normalizer);
        WritePreTokenizer(writer, tokenizer.PreTokenizer);
        WriteModel(writer, tokenizer.Model);
        WriteAddedTokens(writer, tokenizer.NonNormalizedAddedTokens);
        WriteAddedTokens(writer, tokenizer.NormalizedAddedTokens);
        writer.Write(tokenizer.VocabularySize);
        writer.Write(tokenizer.Fingerprint);
        writer.Flush();
        return stream.ToArray();
    }

    public static StaticEmbeddingTokenizer Deserialize(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);

            if (reader.ReadInt32() != Magic || reader.ReadInt32() != Version)
                throw new InvalidDataException("Unsupported tokenizer snapshot header.");

            StaticTokenizerNormalizer? normalizer = ReadNormalizer(reader);
            StaticTokenizerPreTokenizer? preTokenizer = ReadPreTokenizer(reader);
            StaticTokenizerModel model = ReadModel(reader);
            AddedToken[] nonNormalized = ReadAddedTokens(reader);
            AddedToken[] normalized = ReadAddedTokens(reader);
            int vocabularySize = reader.ReadInt32();
            string fingerprint = reader.ReadString();

            if (stream.Position != bytes.Length || vocabularySize <= 0)
                throw new InvalidDataException("Malformed tokenizer snapshot.");

            var addedTokens = new List<AddedToken>(nonNormalized.Length + normalized.Length);
            addedTokens.AddRange(nonNormalized);
            addedTokens.AddRange(normalized);
            return StaticEmbeddingTokenizer.FromBinaryParts(
                normalizer,
                preTokenizer,
                model,
                addedTokens,
                vocabularySize,
                fingerprint);
        }
        catch (Exception exception) when (
            exception is EndOfStreamException
                or IOException
                or FormatException
                or ArgumentException
                or NotSupportedException)
        {
            throw new InvalidDataException("The tokenizer snapshot is malformed.", exception);
        }
    }

    private static void WriteNormalizer(BinaryWriter writer, StaticTokenizerNormalizer? normalizer)
    {
        switch (normalizer)
        {
            case null:
                writer.Write((byte)0);
                break;

            case BertNormalizer bert:
                writer.Write((byte)1);
                writer.Write(bert.CleanText);
                writer.Write(bert.HandleChineseCharacters);
                writer.Write(bert.Lowercase);
                writer.Write(bert.StripAccents);
                break;

            case SequenceNormalizer sequence:
                writer.Write((byte)2);
                writer.Write(sequence.Normalizers.Length);

                foreach (StaticTokenizerNormalizer item in sequence.Normalizers)
                    WriteNormalizer(writer, item);
                break;

            case PrecompiledNormalizer precompiled:
                writer.Write((byte)3);
                writer.Write(precompiled.Array.Length);

                foreach (uint unit in precompiled.Array)
                    writer.Write(unit);

                writer.Write(precompiled.Normalized.Length);
                writer.Write(precompiled.Normalized);
                break;

            case ReplaceNormalizer replace:
                writer.Write((byte)4);
                writer.Write(replace.IsRegex);
                writer.Write(replace.Pattern);
                writer.Write(replace.Content);
                break;

            case StripNormalizer strip:
                writer.Write((byte)5);
                writer.Write(strip.StripLeft);
                writer.Write(strip.StripRight);
                break;

            case LowercaseNormalizer:
                writer.Write((byte)6);
                break;

            case UnicodeNormalizer unicode:
                writer.Write((byte)7);
                writer.Write((int)unicode.Form);
                break;

            default:
                throw new NotSupportedException($"Cannot serialize normalizer {normalizer.GetType().Name}.");
        }
    }

    private static StaticTokenizerNormalizer? ReadNormalizer(BinaryReader reader)
    {
        byte kind = reader.ReadByte();

        switch (kind)
        {
            case 0:
                return null;

            case 1:
                return new BertNormalizer(
                    reader.ReadBoolean(),
                    reader.ReadBoolean(),
                    reader.ReadBoolean(),
                    reader.ReadBoolean());

            case 2:
            {
                int count = ReadCount(reader, 100_000);
                var items = new StaticTokenizerNormalizer[count];

                for (int i = 0; i < count; i++)
                    items[i] = ReadNormalizer(reader) ?? throw new InvalidDataException("Null normalizer inside a sequence.");

                return new SequenceNormalizer(items);
            }

            case 3:
            {
                int unitCount = ReadCount(reader, 100_000_000);
                var array = new uint[unitCount];

                for (int i = 0; i < unitCount; i++)
                    array[i] = reader.ReadUInt32();

                int normalizedLength = ReadCount(reader, 100_000_000);
                byte[] normalized = reader.ReadBytes(normalizedLength);

                if (normalized.Length != normalizedLength || unitCount == 0)
                    throw new InvalidDataException("Malformed precompiled charsmap.");

                return new PrecompiledNormalizer(array, normalized);
            }

            case 4:
            {
                bool isRegex = reader.ReadBoolean();
                string pattern = reader.ReadString();
                string content = reader.ReadString();
                return isRegex
                    ? ReplaceNormalizer.FromRegex(pattern, content)
                    : ReplaceNormalizer.FromString(pattern, content);
            }

            case 5:
                return new StripNormalizer(reader.ReadBoolean(), reader.ReadBoolean());

            case 6:
                return new LowercaseNormalizer();

            case 7:
            {
                var form = (NormalizationForm)reader.ReadInt32();

                if (form is not (NormalizationForm.FormC
                    or NormalizationForm.FormD
                    or NormalizationForm.FormKC
                    or NormalizationForm.FormKD))
                {
                    throw new InvalidDataException("Invalid Unicode normalization form.");
                }

                return new UnicodeNormalizer(form);
            }

            default:
                throw new InvalidDataException($"Unknown normalizer kind {kind}.");
        }
    }

    private static void WritePreTokenizer(BinaryWriter writer, StaticTokenizerPreTokenizer? preTokenizer)
    {
        switch (preTokenizer)
        {
            case null:
                writer.Write((byte)0);
                break;

            case BertPreTokenizer:
                writer.Write((byte)1);
                break;

            case WhitespacePreTokenizer:
                writer.Write((byte)2);
                break;

            case WhitespaceSplitPreTokenizer:
                writer.Write((byte)3);
                break;

            case FixedLengthPreTokenizer fixedLength:
                writer.Write((byte)4);
                writer.Write(fixedLength.Length);
                break;

            case MetaspacePreTokenizer metaspace:
                writer.Write((byte)5);
                writer.Write(metaspace.Replacement);
                writer.Write((byte)metaspace.PrependScheme);
                writer.Write(metaspace.SplitEnabled);
                break;

            case SequencePreTokenizer sequence:
                writer.Write((byte)6);
                writer.Write(sequence.Pretokenizers.Length);

                foreach (StaticTokenizerPreTokenizer item in sequence.Pretokenizers)
                    WritePreTokenizer(writer, item);
                break;

            default:
                throw new NotSupportedException($"Cannot serialize pre-tokenizer {preTokenizer.GetType().Name}.");
        }
    }

    private static StaticTokenizerPreTokenizer? ReadPreTokenizer(BinaryReader reader)
    {
        byte kind = reader.ReadByte();

        switch (kind)
        {
            case 0:
                return null;

            case 1:
                return new BertPreTokenizer();

            case 2:
                return new WhitespacePreTokenizer();

            case 3:
                return new WhitespaceSplitPreTokenizer();

            case 4:
            {
                int length = reader.ReadInt32();

                if (length <= 0)
                    throw new InvalidDataException("Invalid FixedLength length.");

                return new FixedLengthPreTokenizer(length);
            }

            case 5:
            {
                string replacement = reader.ReadString();
                var scheme = (MetaspacePrependScheme)reader.ReadByte();

                if (replacement.Length == 0 || !Enum.IsDefined(scheme))
                    throw new InvalidDataException("Invalid Metaspace settings.");

                return new MetaspacePreTokenizer(replacement, scheme, reader.ReadBoolean());
            }

            case 6:
            {
                int count = ReadCount(reader, 100_000);
                var items = new StaticTokenizerPreTokenizer[count];

                for (int i = 0; i < count; i++)
                    items[i] = ReadPreTokenizer(reader) ?? throw new InvalidDataException("Null pre-tokenizer inside a sequence.");

                return new SequencePreTokenizer(items);
            }

            default:
                throw new InvalidDataException($"Unknown pre-tokenizer kind {kind}.");
        }
    }

    private static void WriteModel(BinaryWriter writer, StaticTokenizerModel model)
    {
        switch (model)
        {
            case WordPieceTokenizerModel wordPiece:
                writer.Write((byte)1);
                WriteVocabulary(writer, wordPiece.Vocabulary);
                writer.Write(wordPiece.UnknownId);
                writer.Write(wordPiece.ContinuingPrefix);
                writer.Write(wordPiece.MaxInputCharsPerWord);
                writer.Write(wordPiece.MaxVocabularyId);
                break;

            case WordLevelTokenizerModel wordLevel:
                writer.Write((byte)2);
                WriteVocabulary(writer, wordLevel.Vocabulary);
                writer.Write(wordLevel.UnknownId);
                writer.Write(wordLevel.MaxVocabularyId);
                break;

            case UnigramTokenizerModel unigram:
                writer.Write((byte)3);
                unigram.WriteTo(writer);
                break;

            default:
                throw new NotSupportedException($"Cannot serialize tokenizer model {model.GetType().Name}.");
        }
    }

    private static void WriteVocabulary(BinaryWriter writer, Dictionary<string, int> vocabulary)
    {
        writer.Write(vocabulary.Count);

        foreach (KeyValuePair<string, int> entry in vocabulary)
        {
            writer.Write(entry.Key);
            writer.Write(entry.Value);
        }
    }

    private static Dictionary<string, int> ReadVocabulary(BinaryReader reader)
    {
        int count = ReadCount(reader, 20_000_000);
        var vocabulary = new Dictionary<string, int>(count, StringComparer.Ordinal);

        for (int i = 0; i < count; i++)
        {
            string token = reader.ReadString();
            int id = reader.ReadInt32();

            if (id < 0)
                throw new InvalidDataException("Negative vocabulary id.");

            vocabulary[token] = id;
        }

        if (vocabulary.Count == 0)
            throw new InvalidDataException("Empty vocabulary snapshot.");

        return vocabulary;
    }

    private static StaticTokenizerModel ReadModel(BinaryReader reader)
    {
        byte kind = reader.ReadByte();

        switch (kind)
        {
            case 1:
            {
                Dictionary<string, int> vocabulary = ReadVocabulary(reader);
                int unknownId = reader.ReadInt32();
                string continuingPrefix = reader.ReadString();
                int maxInputCharsPerWord = reader.ReadInt32();
                int maxVocabularyId = reader.ReadInt32();

                if (maxInputCharsPerWord <= 0 || maxVocabularyId < 0)
                    throw new InvalidDataException("Invalid WordPiece snapshot.");

                return new WordPieceTokenizerModel(
                    vocabulary,
                    unknownId,
                    continuingPrefix,
                    maxInputCharsPerWord,
                    maxVocabularyId);
            }

            case 2:
            {
                Dictionary<string, int> vocabulary = ReadVocabulary(reader);
                int unknownId = reader.ReadInt32();
                int maxVocabularyId = reader.ReadInt32();

                if (maxVocabularyId < 0)
                    throw new InvalidDataException("Invalid WordLevel snapshot.");

                return new WordLevelTokenizerModel(vocabulary, unknownId, maxVocabularyId);
            }

            case 3:
                return UnigramTokenizerModel.ReadFrom(reader);

            default:
                throw new InvalidDataException($"Unknown tokenizer model kind {kind}.");
        }
    }

    private static void WriteAddedTokens(BinaryWriter writer, AddedToken[] tokens)
    {
        writer.Write(tokens.Length);

        foreach (AddedToken token in tokens)
        {
            writer.Write(token.Content);
            writer.Write(token.Id);
            writer.Write(token.SingleWord);
            writer.Write(token.Lstrip);
            writer.Write(token.Rstrip);
            writer.Write(token.Normalized);
            writer.Write(token.Special);
        }
    }

    private static AddedToken[] ReadAddedTokens(BinaryReader reader)
    {
        int count = ReadCount(reader, 20_000_000);
        var tokens = new AddedToken[count];

        for (int i = 0; i < count; i++)
        {
            string content = reader.ReadString();
            int id = reader.ReadInt32();
            bool singleWord = reader.ReadBoolean();
            bool lstrip = reader.ReadBoolean();
            bool rstrip = reader.ReadBoolean();
            bool normalized = reader.ReadBoolean();
            bool special = reader.ReadBoolean();

            if (content.Length == 0 || id < 0)
                throw new InvalidDataException("Invalid added token snapshot.");

            tokens[i] = new AddedToken(content, id, singleWord, lstrip, rstrip, normalized, special);
        }

        return tokens;
    }

    private static int ReadCount(BinaryReader reader, int maximum)
    {
        int count = reader.ReadInt32();

        if (count < 0 || count > maximum)
            throw new InvalidDataException($"Invalid snapshot count {count.ToString(CultureInfo.InvariantCulture)}.");

        return count;
    }
}
