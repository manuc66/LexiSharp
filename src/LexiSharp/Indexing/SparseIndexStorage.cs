using System.Buffers.Binary;
using System.Text;
using LexiSharp.Core;

namespace LexiSharp.Indexing;

/// <summary>
/// Prototype LXSP v1 serializer for canonical sparse entries (documents, sorted term dictionary,
/// term-major postings). Sections, header and every section body are checksummed; layout/order
/// sections are reserved and empty in this increment. Internal until measured and stabilized.
/// </summary>
internal static class SparseIndexStorage
{
    private const int HeaderBytes = 64;
    private const int SectionCount = 5;
    private const int SectionEntryBytes = 24;
    private const uint CurrentVersion = 1;

    private static readonly byte[] Magic = "LXSP"u8.ToArray();

    public static void SaveFile(IEnumerable<SparseIndexEntry> entries, string path)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(path);
        byte[] bytes = Save(entries);
        string temporary = path + ".tmp";

        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    public static IReadOnlyList<SparseIndexEntry> LoadFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Load(File.ReadAllBytes(path));
    }

    public static byte[] Save(SparseTextSearchEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return Save(engine.ExportOrdered());
    }

    public static SparseTextSearchEngine LoadText(ReadOnlySpan<byte> payload, ISparseEmbeddingProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var engine = new SparseTextSearchEngine(provider);
        engine.Import(Load(payload));
        return engine;
    }

    public static void Save(SparseTextSearchEngine engine, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(destination);
        Save(engine.ExportOrdered(), destination);
    }

    public static SparseTextSearchEngine LoadText(Stream source, ISparseEmbeddingProvider provider)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(provider);
        var engine = new SparseTextSearchEngine(provider);
        engine.Import(Load(source));
        return engine;
    }

    public static void Save(IEnumerable<SparseIndexEntry> entries, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        byte[] bytes = Save(entries);
        destination.Write(bytes, 0, bytes.Length);
    }

    public static IReadOnlyList<SparseIndexEntry> Load(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source is MemoryStream memory && memory.TryGetBuffer(out ArraySegment<byte> segment))
            return Load(segment.AsSpan());

        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return Load(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    public static byte[] Save(IEnumerable<SparseIndexEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        IReadOnlyList<SparseIndexEntry> list = entries as IReadOnlyList<SparseIndexEntry> ?? [.. entries];
        var docs = new List<SearchDocument>(list.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var terms = new Dictionary<string, int>(StringComparer.Ordinal);
        long postings = 0;

        foreach (SparseIndexEntry entry in list)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentNullException.ThrowIfNull(entry.Document);
            ArgumentNullException.ThrowIfNull(entry.Weights);

            if (!ids.Add(entry.Document.Id))
                throw new ArgumentException($"Duplicate document id '{entry.Document.Id}'.", nameof(entries));

            docs.Add(entry.Document);

            foreach ((string term, float weight) in entry.Weights)
            {
                if (string.IsNullOrEmpty(term) || !float.IsFinite(weight) || weight <= 0)
                    throw new ArgumentException($"Entry '{entry.Document.Id}' has a non-storable term/weight.", nameof(entries));

                terms[term] = terms.GetValueOrDefault(term) + 1;
                postings++;
            }
        }

        string[] sortedTerms = [.. terms.Keys];
        Array.Sort(sortedTerms, CompareUtf8);
        var termIds = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < sortedTerms.Length; i++) termIds[sortedTerms[i]] = i;

        var postingsByTerm = new List<(int Ordinal, float Weight)>?[sortedTerms.Length];
        for (int d = 0; d < docs.Count; d++)
        {
            foreach ((string term, float weight) in list[d].Weights)
            {
                int id = termIds[term];
                (postingsByTerm[id] ??= []).Add((d, weight));
            }
        }

        byte[] docBytes = WriteDocuments(docs);
        byte[] termBytes = WriteTerms(sortedTerms);
        byte[] postingBytes = WritePostings(sortedTerms.Length, postingsByTerm, postings);

        byte[][] sectionBytes = [docBytes, termBytes, postingBytes, [], []];
        int tableLength = SectionCount * SectionEntryBytes;
        int offset = HeaderBytes + tableLength;
        int[] offsets = new int[SectionCount];
        int[] lengths = new int[SectionCount];
        uint[] crcs = new uint[SectionCount];

        for (int s = 0; s < SectionCount; s++)
        {
            offsets[s] = offset;
            lengths[s] = sectionBytes[s].Length;
            crcs[s] = SegmentJournal.Crc32(sectionBytes[s]);
            offset += lengths[s];
        }

        byte[] output = new byte[offset];
        Span<byte> header = output.AsSpan(0, HeaderBytes);
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], (int)CurrentVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], HeaderBytes);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], 0);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 0);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], 0);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], docs.Count);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], sortedTerms.Length);
        BinaryPrimitives.WriteInt64LittleEndian(header[32..], postings);
        BinaryPrimitives.WriteInt64LittleEndian(header[40..], 0);
        BinaryPrimitives.WriteDoubleLittleEndian(header[48..], 0);
        BinaryPrimitives.WriteInt32LittleEndian(header[60..], SectionCount);
        Span<byte> table = output.AsSpan(HeaderBytes, tableLength);

        for (int s = 0; s < SectionCount; s++)
        {
            int at = s * SectionEntryBytes;
            table[at] = (byte)s;
            BinaryPrimitives.WriteInt64LittleEndian(table[(at + 4)..], offsets[s]);
            BinaryPrimitives.WriteInt64LittleEndian(table[(at + 12)..], lengths[s]);
            BinaryPrimitives.WriteUInt32LittleEndian(table[(at + 20)..], crcs[s]);
        }

        byte[] headerAndTable = [.. output.AsSpan(0, 56), .. table];
        BinaryPrimitives.WriteUInt32LittleEndian(header[56..], SegmentJournal.Crc32(headerAndTable));

        for (int s = 0; s < SectionCount; s++)
            sectionBytes[s].CopyTo(output, offsets[s]);

        return output;
    }

    public static IReadOnlyList<SparseIndexEntry> Load(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < HeaderBytes + (SectionCount * SectionEntryBytes))
            throw new InvalidDataException("Sparse index payload is truncated.");

        if (!payload[..4].SequenceEqual(Magic))
            throw new InvalidDataException("Sparse index magic is invalid.");

        int version = BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);

        if (version != (int)CurrentVersion)
            throw new InvalidDataException($"Unsupported sparse index version {version}.");

        int headerBytes = BinaryPrimitives.ReadInt32LittleEndian(payload[8..]);

        if (BinaryPrimitives.ReadInt32LittleEndian(payload[12..]) != 0
            || BinaryPrimitives.ReadInt32LittleEndian(payload[16..]) != 0
            || BinaryPrimitives.ReadInt32LittleEndian(payload[20..]) != 0)
            throw new InvalidDataException("Sparse index header flags or block layout are unsupported in v1 entry storage.");

        if (headerBytes != HeaderBytes || BinaryPrimitives.ReadInt32LittleEndian(payload[60..]) != SectionCount)
            throw new InvalidDataException("Sparse index header is invalid.");

        int documentCount = BinaryPrimitives.ReadInt32LittleEndian(payload[24..]);
        int termCount = BinaryPrimitives.ReadInt32LittleEndian(payload[28..]);
        long postingCount = BinaryPrimitives.ReadInt64LittleEndian(payload[32..]);

        if (documentCount < 0 || termCount < 0 || postingCount < 0)
            throw new InvalidDataException("Sparse index counts are negative.");

        if (payload.Length > int.MaxValue)
            throw new InvalidDataException("Sparse index payload is too large.");

        int tableLength = SectionCount * SectionEntryBytes;
        if (headerBytes + tableLength > payload.Length)
            throw new InvalidDataException("Sparse index section table is truncated.");

        byte[] headAndTable = [.. payload[..56], .. payload.Slice(headerBytes, tableLength)];
        uint headerCrc = BinaryPrimitives.ReadUInt32LittleEndian(payload[56..]);

        if (SegmentJournal.Crc32(headAndTable) != headerCrc)
            throw new InvalidDataException("Sparse index header checksum mismatch.");

        var sections = new (int Offset, int Length)[SectionCount];
        for (int s = 0; s < SectionCount; s++)
        {
            int at = headerBytes + (s * SectionEntryBytes);
            if (payload[at] != s)
                throw new InvalidDataException("Sparse index section kind is invalid.");

            long off = BinaryPrimitives.ReadInt64LittleEndian(payload[(at + 4)..]);
            long len = BinaryPrimitives.ReadInt64LittleEndian(payload[(at + 12)..]);
            if (off < headerBytes + tableLength || len < 0 || off > payload.Length - len)
                throw new InvalidDataException("Sparse index section bounds are invalid.");

            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(payload[(at + 20)..]);
            if (SegmentJournal.Crc32(payload.Slice((int)off, (int)len)) != crc)
                throw new InvalidDataException("Sparse index section checksum mismatch.");

            sections[s] = ((int)off, (int)len);
        }

        List<SearchDocument> docs;
        string[] terms;
        var weightsByDoc = new Dictionary<string, float>[documentCount];
        for (int i = 0; i < weightsByDoc.Length; i++) weightsByDoc[i] = new Dictionary<string, float>(StringComparer.Ordinal);

        try
        {
            docs = ReadDocuments(payload.Slice(sections[0].Offset, sections[0].Length), documentCount);
            terms = ReadTerms(payload.Slice(sections[1].Offset, sections[1].Length), termCount);
            ReadPostings(payload.Slice(sections[2].Offset, sections[2].Length), terms, postingCount, weightsByDoc);
        }
        catch (Exception exception) when (exception is EndOfStreamException or IOException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException("Sparse index section body is malformed.", exception);
        }

        var entries = new List<SparseIndexEntry>(docs.Count);
        for (int i = 0; i < docs.Count; i++) entries.Add(new SparseIndexEntry(docs[i], weightsByDoc[i]));
        return entries;
    }

    private static byte[] WriteDocuments(List<SearchDocument> docs)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        foreach (SearchDocument doc in docs)
        {
            WriteString(writer, doc.Id);
            WriteString(writer, doc.Text);
            WriteOptionalString(writer, doc.Category);
            WriteMap(writer, doc.Fields);
            WriteMap(writer, doc.TextFields);
        }
        writer.Flush();
        return buffer.ToArray();
    }

    private static List<SearchDocument> ReadDocuments(ReadOnlySpan<byte> bytes, int count)
    {
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var docs = new List<SearchDocument>(count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string id = ReadString(reader);
            if (id.Length == 0 || !ids.Add(id))
                throw new InvalidDataException("Document id is empty or duplicated.");
            string text = ReadString(reader);
            string? category = ReadOptionalString(reader);
            var fields = ReadMap(reader);
            var textFields = ReadMap(reader);
            docs.Add(new SearchDocument(id, text, fields, category, textFields));
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Trailing bytes in documents section.");
        return docs;
    }

    private static byte[] WriteTerms(string[] terms)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        foreach (string term in terms) WriteString(writer, term);
        writer.Flush();
        return buffer.ToArray();
    }

    private static string[] ReadTerms(ReadOnlySpan<byte> bytes, int count)
    {
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var terms = new string[count];
        string? previous = null;
        for (int i = 0; i < count; i++)
        {
            string term = ReadString(reader);
            if (term.Length == 0 || (previous is not null && CompareUtf8(previous, term) >= 0))
                throw new InvalidDataException("Term dictionary is not strictly sorted.");
            terms[i] = previous = term;
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Trailing bytes in term section.");
        return terms;
    }

    private static byte[] WritePostings(
        int termCount,
        List<(int Ordinal, float Weight)>?[] byTerm,
        long expected)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        for (int t = 0; t < termCount; t++)
        {
            var list = byTerm[t] ?? [];
            writer.Write(list.Count);
            int previous = -1;
            foreach ((int ordinal, float weight) in list)
            {
                if (ordinal <= previous) throw new InvalidOperationException("Postings are not strictly ordered.");
                writer.Write(ordinal);
                writer.Write(BitConverter.SingleToInt32Bits(weight));
                previous = ordinal;
            }
        }
        writer.Flush();
        if (buffer.Length == 0 && expected != 0) throw new InvalidOperationException("Posting count mismatch.");
        return buffer.ToArray();
    }

    private static void ReadPostings(
        ReadOnlySpan<byte> bytes,
        string[] terms,
        long expected,
        Dictionary<string, float>[] weightsByDoc)
    {
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        long seen = 0;
        for (int t = 0; t < terms.Length; t++)
        {
            int count = reader.ReadInt32();
            if (count < 0) throw new InvalidDataException("Negative posting count.");
            int previous = -1;
            for (int i = 0; i < count; i++)
            {
                int ordinal = reader.ReadInt32();
                if (ordinal <= previous || ordinal >= weightsByDoc.Length)
                    throw new InvalidDataException("Posting ordinal is invalid.");
                float weight = BitConverter.Int32BitsToSingle(reader.ReadInt32());
                if (!float.IsFinite(weight) || weight <= 0)
                    throw new InvalidDataException("Stored weight is invalid.");
                weightsByDoc[ordinal][terms[t]] = weight;
                previous = ordinal;
                seen++;
            }
        }
        if (reader.BaseStream.Position != reader.BaseStream.Length)
            throw new InvalidDataException("Trailing bytes in postings section.");
        if (seen != expected)
            throw new InvalidDataException("Posting count does not match header.");
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static string ReadString(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length < 0 || length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Invalid string length.");
        return Encoding.UTF8.GetString(reader.ReadBytes(length));
    }

    private static void WriteOptionalString(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is not null) WriteString(writer, value);
    }

    private static string? ReadOptionalString(BinaryReader reader) =>
        reader.ReadBoolean() ? ReadString(reader) : null;

    private static void WriteMap(BinaryWriter writer, IReadOnlyDictionary<string, string>? map)
    {
        writer.Write(map is not null);
        if (map is null) return;
        string[] keys = [.. map.Keys];
        Array.Sort(keys, StringComparer.Ordinal);
        writer.Write(keys.Length);
        foreach (string key in keys)
        {
            WriteString(writer, key);
            WriteString(writer, map[key]);
        }
    }

    private static IReadOnlyDictionary<string, string>? ReadMap(BinaryReader reader)
    {
        if (!reader.ReadBoolean()) return null;
        int count = reader.ReadInt32();
        if (count < 0 || count > 1_000_000) throw new InvalidDataException("Invalid map count.");
        var map = new Dictionary<string, string>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string key = ReadString(reader);
            if (!map.TryAdd(key, ReadString(reader)))
                throw new InvalidDataException("Duplicate map key.");
        }
        return map;
    }

    private static int CompareUtf8(string left, string right) =>
        Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right));
}
