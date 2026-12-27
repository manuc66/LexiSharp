using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace LexiSharp.Benchmarks;

/// <summary>Header of a CIFF v1 index, as defined by the Common Index File Format protobuf.</summary>
internal sealed record CiffHeader(
    int Version,
    int NumPostingsLists,
    int NumDocs,
    int TotalPostingsLists,
    int TotalDocs,
    long TotalTermsInCollection,
    double AverageDocLength,
    string Description);

/// <summary>
/// One CIFF posting. <see cref="DocumentId"/> is the decoded absolute id; the file stores the
/// delta-gap encoding described by CIFF, and <see cref="TermFrequency"/> carries the quantized
/// learned-sparse impact (BMP's CIFF files are 8-bit quantized).
/// </summary>
internal readonly record struct CiffPosting(int DocumentId, int TermFrequency);

internal sealed record CiffPostingsList(
    string Term,
    long DocumentFrequency,
    long CollectionFrequency,
    IReadOnlyList<CiffPosting> Postings);

internal sealed record CiffDocRecord(int DocumentId, string CollectionDocumentId, int DocumentLength);

internal sealed record CiffIndex(
    CiffHeader Header,
    IReadOnlyList<CiffPostingsList> PostingsLists,
    IReadOnlyList<CiffDocRecord> Documents);

/// <summary>
/// A minimal BCL-only CIFF v1 reader/writer: delimited protobuf messages (Header, PostingsList ×
/// num_postings_lists, DocRecord × num_docs), matching the schema of osirrc/ciff.
/// </summary>
/// <remarks>
/// <para>
/// This is the bench's interchange seam, not a library storage format: it reads and writes the
/// exact wire layout PISA's <c>ciff2bmp</c>/<c>ciff2pisa</c> and CIFF Hub exchange, so the BMP
/// prototype's quantized index can be compared against PISA/BMP without repacking. The file may
/// be gzip-compressed by giving it a <c>.gz</c> suffix.
/// </para>
/// <para>
/// Only the fields CIFF v1 defines are read; unknown fields are skipped by wire type so a
/// producer adding an optional field does not break the import. Posting docids are gap-encoded
/// on the wire and decoded to absolute ids in <see cref="CiffPosting"/>; the writer accepts
/// absolute ids and encodes the gaps.
/// </para>
/// </remarks>
internal static class CiffCodec
{
    private const int Version = 1;

    public static CiffIndex Read(string path)
    {
        LexiSharp.PathSafety.ThrowIfUnsafe(path, nameof(path));

        using Stream raw = File.OpenRead(path);
        using Stream input = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(raw, CompressionMode.Decompress)
            : raw;

        byte[] headerBytes = ReadDelimited(input, "Header");
        var headerReader = new ProtoReader(headerBytes);
        var header = ReadHeader(ref headerReader);

        if (header.Version != Version)
            throw new InvalidDataException($"CIFF version {header.Version} is not supported (expected {Version}).");

        if (header.NumPostingsLists < 0 || header.NumDocs < 0)
            throw new InvalidDataException("CIFF header has a negative count.");

        var postingsLists = new List<CiffPostingsList>(header.NumPostingsLists);

        for (int i = 0; i < header.NumPostingsLists; i++)
        {
            var reader = new ProtoReader(ReadDelimited(input, $"PostingsList #{i}"));
            postingsLists.Add(ReadPostingsList(ref reader));
        }

        var documents = new List<CiffDocRecord>(header.NumDocs);

        for (int i = 0; i < header.NumDocs; i++)
        {
            var reader = new ProtoReader(ReadDelimited(input, $"DocRecord #{i}"));
            documents.Add(ReadDocRecord(ref reader));
        }

        if (input.ReadByte() != -1)
            throw new InvalidDataException("CIFF file has trailing bytes after the declared messages.");

        return new CiffIndex(header, postingsLists, documents);
    }

    public static void Write(string path, CiffIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(index.Header);
        LexiSharp.PathSafety.ThrowIfUnsafe(path, nameof(path));

        if (index.PostingsLists.Count != index.Header.NumPostingsLists)
            throw new ArgumentException("Header num_postings_lists does not match the postings list count.", nameof(index));

        if (index.Documents.Count != index.Header.NumDocs)
            throw new ArgumentException("Header num_docs does not match the document count.", nameof(index));

        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        using Stream raw = File.Create(path);
        using Stream output = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(raw, CompressionLevel.Optimal)
            : raw;

        WriteDelimited(output, WriteHeader(index.Header));

        foreach (CiffPostingsList list in index.PostingsLists)
            WriteDelimited(output, WritePostingsList(list));

        foreach (CiffDocRecord record in index.Documents)
            WriteDelimited(output, WriteDocRecord(record));
    }

    private static CiffHeader ReadHeader(ref ProtoReader reader)
    {
        int version = 0;
        int numPostingsLists = 0;
        int numDocs = 0;
        int totalPostingsLists = 0;
        int totalDocs = 0;
        long totalTerms = 0;
        double averageDocLength = 0;
        string description = string.Empty;

        while (reader.TryReadTag(out int field, out int wire))
        {
            switch (field)
            {
                case 1 when wire == 0:
                    version = (int)reader.ReadVarint();
                    break;
                case 2 when wire == 0:
                    numPostingsLists = (int)reader.ReadVarint();
                    break;
                case 3 when wire == 0:
                    numDocs = (int)reader.ReadVarint();
                    break;
                case 4 when wire == 0:
                    totalPostingsLists = (int)reader.ReadVarint();
                    break;
                case 5 when wire == 0:
                    totalDocs = (int)reader.ReadVarint();
                    break;
                case 6 when wire == 0:
                    totalTerms = (long)reader.ReadVarint();
                    break;
                case 7 when wire == 1:
                    averageDocLength = reader.ReadDoubleLittleEndian();
                    break;
                case 8 when wire == 2:
                    description = Encoding.UTF8.GetString(reader.ReadLengthDelimited());
                    break;
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        return new CiffHeader(
            version,
            numPostingsLists,
            numDocs,
            totalPostingsLists,
            totalDocs,
            totalTerms,
            averageDocLength,
            description);
    }

    private static CiffPostingsList ReadPostingsList(ref ProtoReader reader)
    {
        string term = string.Empty;
        long df = 0;
        long cf = 0;
        var rawPostings = new List<(int Gap, int Tf)>();

        while (reader.TryReadTag(out int field, out int wire))
        {
            switch (field)
            {
                case 1 when wire == 2:
                    term = Encoding.UTF8.GetString(reader.ReadLengthDelimited());
                    break;
                case 2 when wire == 0:
                    df = (long)reader.ReadVarint();
                    break;
                case 3 when wire == 0:
                    cf = (long)reader.ReadVarint();
                    break;
                case 4 when wire == 2:
                    var postingReader = new ProtoReader(reader.ReadLengthDelimited());
                    rawPostings.Add(ReadPosting(ref postingReader));
                    break;
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        if (rawPostings.Count != df)
        {
            throw new InvalidDataException(
                $"CIFF PostingsList '{term}' declares df={df} but holds {rawPostings.Count} postings.");
        }

        var postings = new List<CiffPosting>(rawPostings.Count);
        int previous = -1;

        foreach (var (gap, tf) in rawPostings)
        {
            if (tf < 0)
                throw new InvalidDataException($"CIFF posting for '{term}' has a negative tf/impact.");

            int documentId = previous < 0 ? gap : previous + gap;

            if (gap < 0 || (previous >= 0 && gap == 0) || documentId < 0)
                throw new InvalidDataException($"CIFF posting gaps for '{term}' are not strictly ascending.");

            if (previous >= 0 && documentId <= previous)
                throw new InvalidDataException($"CIFF posting docids for '{term}' are not strictly ascending.");

            postings.Add(new CiffPosting(documentId, tf));
            previous = documentId;
        }

        return new CiffPostingsList(term, df, cf, postings);
    }

    private static (int Gap, int Tf) ReadPosting(ref ProtoReader reader)
    {
        int gap = 0;
        int tf = 0;

        while (reader.TryReadTag(out int field, out int wire))
        {
            switch (field)
            {
                case 1 when wire == 0:
                    gap = (int)reader.ReadVarint();
                    break;
                case 2 when wire == 0:
                    tf = (int)reader.ReadVarint();
                    break;
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        return (gap, tf);
    }

    private static CiffDocRecord ReadDocRecord(ref ProtoReader reader)
    {
        int documentId = 0;
        string collectionDocumentId = string.Empty;
        int documentLength = 0;

        while (reader.TryReadTag(out int field, out int wire))
        {
            switch (field)
            {
                case 1 when wire == 0:
                    documentId = (int)reader.ReadVarint();
                    break;
                case 2 when wire == 2:
                    collectionDocumentId = Encoding.UTF8.GetString(reader.ReadLengthDelimited());
                    break;
                case 3 when wire == 0:
                    documentLength = (int)reader.ReadVarint();
                    break;
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        return new CiffDocRecord(documentId, collectionDocumentId, documentLength);
    }

    private static byte[] WriteHeader(CiffHeader header)
    {
        using var buffer = new MemoryStream(128);
        WriteVarintField(buffer, 1, header.Version);
        WriteVarintField(buffer, 2, header.NumPostingsLists);
        WriteVarintField(buffer, 3, header.NumDocs);
        WriteVarintField(buffer, 4, header.TotalPostingsLists);
        WriteVarintField(buffer, 5, header.TotalDocs);
        WriteVarintField(buffer, 6, header.TotalTermsInCollection);
        WriteTag(buffer, 7, 1);
        Span<byte> bits = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(bits, header.AverageDocLength);
        buffer.Write(bits);
        WriteStringField(buffer, 8, header.Description);
        return buffer.ToArray();
    }

    private static byte[] WritePostingsList(CiffPostingsList list)
    {
        using var buffer = new MemoryStream(Math.Max(64, list.Postings.Count * 4));
        using var postingBuffer = new MemoryStream(8);
        WriteStringField(buffer, 1, list.Term);
        WriteVarintField(buffer, 2, list.DocumentFrequency);
        WriteVarintField(buffer, 3, list.CollectionFrequency);

        int previous = -1;

        foreach (CiffPosting posting in list.Postings)
        {
            if (posting.DocumentId < 0 || (previous >= 0 && posting.DocumentId <= previous))
            {
                throw new ArgumentException(
                    $"Postings for term '{list.Term}' must be in strictly ascending absolute docid order.");
            }

            int gap = previous < 0 ? posting.DocumentId : posting.DocumentId - previous;
            previous = posting.DocumentId;

            postingBuffer.SetLength(0);
            WriteVarintField(postingBuffer, 1, gap);
            WriteVarintField(postingBuffer, 2, posting.TermFrequency);

            WriteTag(buffer, 4, 2);
            WriteVarint(buffer, (ulong)postingBuffer.Length);
            postingBuffer.Position = 0;
            postingBuffer.CopyTo(buffer);
        }

        return buffer.ToArray();
    }

    private static byte[] WriteDocRecord(CiffDocRecord record)
    {
        using var buffer = new MemoryStream(64);
        WriteVarintField(buffer, 1, record.DocumentId);
        WriteStringField(buffer, 2, record.CollectionDocumentId);
        WriteVarintField(buffer, 3, record.DocumentLength);
        return buffer.ToArray();
    }

    private static void WriteDelimited(Stream output, byte[] message)
    {
        WriteVarint(output, (ulong)message.Length);
        output.Write(message, 0, message.Length);
    }

    private static byte[] ReadDelimited(Stream input, string what)
    {
        int first = input.ReadByte();

        if (first < 0)
            throw new InvalidDataException($"CIFF file ended before {what}.");

        ulong length = (ulong)(first & 0x7F);
        int shift = 7;
        int current = first;

        while ((current & 0x80) != 0)
        {
            current = input.ReadByte();

            if (current < 0)
                throw new InvalidDataException($"CIFF file ended inside the length of {what}.");

            if (shift >= 64)
                throw new InvalidDataException($"CIFF length of {what} has an invalid varint.");

            length |= (ulong)(current & 0x7F) << shift;
            shift += 7;
        }

        if (length > int.MaxValue / 2)
            throw new InvalidDataException($"CIFF {what} declares an implausible length {length:N0}.");

        byte[] bytes = new byte[(int)length];
        int read = 0;

        while (read < bytes.Length)
        {
            int got = input.Read(bytes, read, bytes.Length - read);
            if (got <= 0)
                throw new InvalidDataException($"CIFF file ended inside {what}.");

            read += got;
        }

        return bytes;
    }

    private static void WriteTag(Stream output, int field, int wireType) =>
        WriteVarint(output, (ulong)((field << 3) | wireType));

    private static void WriteVarintField(Stream output, int field, long value)
    {
        WriteTag(output, field, 0);
        WriteVarint(output, unchecked((ulong)value));
    }

    private static void WriteStringField(Stream output, int field, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteTag(output, field, 2);
        WriteVarint(output, (ulong)bytes.Length);
        output.Write(bytes, 0, bytes.Length);
    }

    private static void WriteVarint(Stream output, ulong value)
    {
        while (value >= 0x80)
        {
            output.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        output.WriteByte((byte)value);
    }

    private ref struct ProtoReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _position;

        public ProtoReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _position = 0;
        }

        public bool TryReadTag(out int field, out int wireType)
        {
            if (_position >= _data.Length)
            {
                field = 0;
                wireType = 0;
                return false;
            }

            ulong tag = ReadVarint();

            if (tag == 0 || (tag >> 3) == 0)
                throw new InvalidDataException($"Invalid protobuf tag {tag}.");

            field = (int)(tag >> 3);
            wireType = (int)(tag & 7);
            return true;
        }

        public ulong ReadVarint()
        {
            ulong result = 0;
            int shift = 0;

            while (true)
            {
                if (_position >= _data.Length)
                    throw new InvalidDataException("Truncated protobuf varint.");

                byte current = _data[_position++];
                result |= (ulong)(current & 0x7F) << shift;

                if ((current & 0x80) == 0)
                    return result;

                shift += 7;

                if (shift >= 70)
                    throw new InvalidDataException("Protobuf varint exceeds 64 bits.");
            }
        }

        public double ReadDoubleLittleEndian()
        {
            if (_position + 8 > _data.Length)
                throw new InvalidDataException("Truncated protobuf fixed64.");

            double value = BinaryPrimitives.ReadDoubleLittleEndian(_data.Slice(_position, 8));
            _position += 8;
            return value;
        }

        public ReadOnlySpan<byte> ReadLengthDelimited()
        {
            ulong length = ReadVarint();

            if (length > (ulong)(_data.Length - _position))
                throw new InvalidDataException("Truncated protobuf length-delimited field.");

            var value = _data.Slice(_position, (int)length);
            _position += (int)length;
            return value;
        }

        public void SkipField(int wireType)
        {
            switch (wireType)
            {
                case 0:
                    _ = ReadVarint();
                    break;
                case 1:
                    if (_position + 8 > _data.Length)
                        throw new InvalidDataException("Truncated protobuf fixed64 field.");
                    _position += 8;
                    break;
                case 2:
                    _ = ReadLengthDelimited();
                    break;
                case 5:
                    if (_position + 4 > _data.Length)
                        throw new InvalidDataException("Truncated protobuf fixed32 field.");
                    _position += 4;
                    break;
                default:
                    throw new InvalidDataException($"Unsupported protobuf wire type {wireType}.");
            }
        }
    }
}
