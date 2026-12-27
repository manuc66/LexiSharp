using System.Buffers.Binary;
using System.Text;
using LexiSharp.Core;

namespace LexiSharp.Indexing;

/// <summary>
/// LXSP v1 serializer for sparse entries and the immutable block-max snapshot: documents, sorted
/// term dictionary, postings, stored document order and sparse term-block layout. The header and
/// every section carry CRC32 checksums; files are written atomically and loaded without
/// re-embedding, re-clustering or constant corruption validation errors.
/// </summary>
public static class SparseIndexStorage
{
    private const int HeaderBytes = 64;
    private const int SectionCount = 5;
    private const int SectionEntryBytes = 24;
    private const uint CurrentVersion = 1;

    private static readonly byte[] Magic = "LXSP"u8.ToArray();

    /// <summary>Writes sparse entries to an LXSP v1 file atomically.</summary>
    public static void SaveFile(IEnumerable<SparseIndexEntry> entries, string path)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(path);
        LexiSharp.PathSafety.ThrowIfUnsafe(path);
        WriteAtomic(path, Save(entries));
    }

    /// <summary>Loads sparse entries from an LXSP v1 file.</summary>
    public static IReadOnlyList<SparseIndexEntry> LoadFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Load(File.ReadAllBytes(path));
    }

    /// <summary>Serializes sparse entries or an engine as deterministic LXSP v1.</summary>
    public static byte[] Save(SparseTextSearchEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return Save(engine.ExportOrdered());
    }

    /// <summary>Restores a sparse text engine from LXSP without re-embedding.</summary>
    public static SparseTextSearchEngine LoadText(ReadOnlySpan<byte> payload, ISparseEmbeddingProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var engine = new SparseTextSearchEngine(provider);
        engine.Import(Load(payload));
        return engine;
    }

    /// <summary>Serializes sparse entries or an engine as deterministic LXSP v1.</summary>
    public static void Save(SparseTextSearchEngine engine, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(destination);
        Save(engine.ExportOrdered(), destination);
    }

    /// <summary>Restores a sparse text engine from LXSP without re-embedding.</summary>
    public static SparseTextSearchEngine LoadText(Stream source, ISparseEmbeddingProvider provider)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(provider);
        var engine = new SparseTextSearchEngine(provider);
        engine.Import(Load(source));
        return engine;
    }

    /// <summary>Serializes sparse entries or an engine as deterministic LXSP v1.</summary>
    public static void Save(IEnumerable<SparseIndexEntry> entries, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        byte[] bytes = Save(entries);
        destination.Write(bytes, 0, bytes.Length);
    }

    /// <summary>Loads sparse entries from LXSP v1.</summary>
    public static IReadOnlyList<SparseIndexEntry> Load(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source is MemoryStream memory && memory.TryGetBuffer(out ArraySegment<byte> segment))
            return Load(segment.AsSpan());

        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return Load(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    /// <summary>Serializes sparse entries or an engine as deterministic LXSP v1.</summary>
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

    /// <summary>Loads sparse entries from LXSP v1.</summary>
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
    /// <summary>Serializes a block-max sparse engine with its stored layout.</summary>
    public static byte[] SaveBlockMax(SparseBlockMaxSearchEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var snapshot = engine.ExportStorageSnapshot();
        bool uint8 = snapshot.Options.Precision == SparseBlockPrecision.Uint8;
        uint flags = 1u | (uint8 ? 2u : 0u) | ((uint)(int)snapshot.Options.Plan << 2);
        byte[] docBytes = WriteDocuments([.. snapshot.Documents]);
        byte[] termBytes = WriteTermNames(snapshot.TermNames);
        byte[] layoutBytes = WriteBlockMaxLayout(snapshot, uint8);
        byte[] orderBytes = WriteOrder(snapshot.Order);
        return WriteContainer(
            flags,
            snapshot.Options.BlockSize,
            (int)snapshot.Options.Order,
            snapshot.Documents.Length,
            snapshot.TermNames.Length,
            snapshot.PostingPositions.Length,
            snapshot.BlockIds.Length,
            snapshot.QuantizationMaxWeight,
            [docBytes, termBytes, [], layoutBytes, orderBytes]);
    }

    /// <summary>Serializes a block-max sparse engine with its stored layout.</summary>
    public static void SaveBlockMax(SparseBlockMaxSearchEngine engine, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(destination);
        byte[] bytes = SaveBlockMax(engine);
        destination.Write(bytes, 0, bytes.Length);
    }

    /// <summary>Restores a block-max sparse engine from LXSP without re-clustering.</summary>
    public static SparseBlockMaxSearchEngine LoadBlockMax(Stream source, ISparseEmbeddingProvider provider)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(provider);
        if (source is MemoryStream memory && memory.TryGetBuffer(out ArraySegment<byte> segment))
            return LoadBlockMax(segment.AsSpan(), provider);
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return LoadBlockMax(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), provider);
    }

    /// <summary>Writes a block-max sparse engine to an LXSP file atomically.</summary>
    public static void SaveBlockMaxFile(SparseBlockMaxSearchEngine engine, string path)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(path);
        LexiSharp.PathSafety.ThrowIfUnsafe(path);
        WriteAtomic(path, SaveBlockMax(engine));
    }

    /// <summary>Loads a block-max sparse engine from an LXSP file.</summary>
    public static SparseBlockMaxSearchEngine LoadBlockMaxFile(string path, ISparseEmbeddingProvider provider)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(provider);
        return LoadBlockMax(File.ReadAllBytes(path), provider);
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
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
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    /// <summary>Restores a block-max sparse engine from LXSP without re-clustering.</summary>
    public static SparseBlockMaxSearchEngine LoadBlockMax(
        ReadOnlySpan<byte> payload, ISparseEmbeddingProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var header = ReadContainer(payload, out byte[][] sections);
        if ((header.Flags & 1) == 0)
            throw new InvalidDataException("LXSP payload has no stored block-max layout.");
        if (header.BlockSize <= 0 || header.DocumentCount < 0 || header.TermCount < 0
            || header.PostingCount < 0 || header.PostingCount > int.MaxValue
            || header.BlockEntryCount < 0 || header.BlockEntryCount > int.MaxValue)
            throw new InvalidDataException("LXSP block-max header is invalid.");

        var orderEnum = (SparseBlockOrder)header.BlockOrder;
        var planEnum = (SparseBlockQueryPlan)((header.Flags >> 2) & 3);
        if (!Enum.IsDefined(orderEnum) || !Enum.IsDefined(planEnum) || (header.Flags & ~0xFu) != 0)
            throw new InvalidDataException("LXSP block-max options are invalid.");

        bool uint8 = (header.Flags & 2) != 0;
        var options = new SparseBlockMaxOptions
        {
            BlockSize = header.BlockSize,
            Order = orderEnum,
            Precision = uint8 ? SparseBlockPrecision.Uint8 : SparseBlockPrecision.Float32,
            Plan = planEnum,
        };

        try
        {
            List<SearchDocument> docs = ReadDocuments(sections[0], header.DocumentCount);
            string[] terms = ReadTermNames(sections[1], header.TermCount);
            var layout = ReadBlockMaxLayout(sections[3], header, terms.Length, uint8);
            int[] order = ReadOrder(sections[4], header.DocumentCount);

            var snapshot = new SparseBlockMaxStorageSnapshot
            {
                Documents = [.. docs],
                TermNames = terms,
                Order = order,
                Options = options,
                QuantizationMaxWeight = header.QuantizationMaxWeight,
                BlockCount = (header.DocumentCount + header.BlockSize - 1) / header.BlockSize,
                PostingOffsets = layout.PostingOffsets,
                PostingPositions = layout.PostingPositions,
                PostingFloatWeights = layout.PostingFloatWeights,
                PostingByteWeights = layout.PostingByteWeights,
                BlockOffsets = layout.BlockOffsets,
                BlockIds = layout.BlockIds,
                BlockPostingStarts = layout.BlockPostingStarts,
                FloatMaxima = layout.FloatMaxima,
                ByteMaxima = layout.ByteMaxima,
            };
            return new SparseBlockMaxSearchEngine(snapshot, provider);
        }
        catch (Exception exception) when (exception is EndOfStreamException or IOException or ArgumentException or OverflowException)
        {
            throw new InvalidDataException("Sparse index block-max section body is malformed.", exception);
        }
    }

    private static byte[] WriteTermNames(string[] terms)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        foreach (string term in terms) WriteString(writer, term);
        writer.Flush();
        return buffer.ToArray();
    }

    private static string[] ReadTermNames(ReadOnlySpan<byte> bytes, int count)
    {
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var terms = new string[count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string term = ReadString(reader);
            if (term.Length == 0 || !seen.Add(term))
                throw new InvalidDataException("Term dictionary is empty or duplicated.");
            terms[i] = term;
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Trailing bytes in term section.");
        return terms;
    }

    private static byte[] WriteBlockMaxLayout(SparseBlockMaxStorageSnapshot s, bool uint8)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        foreach (int value in s.PostingOffsets) w.Write(value);
        foreach (int value in s.PostingPositions) w.Write(value);

        if (uint8)
        {
            foreach (byte value in s.PostingByteWeights!) w.Write(value);
        }
        else
        {
            foreach (float value in s.PostingFloatWeights!) w.Write(BitConverter.SingleToInt32Bits(value));
        }

        foreach (int value in s.BlockOffsets) w.Write(value);
        foreach (int value in s.BlockIds) w.Write(value);
        foreach (int value in s.BlockPostingStarts) w.Write(value);

        if (uint8)
        {
            foreach (byte value in s.ByteMaxima!) w.Write(value);
        }
        else
        {
            foreach (float value in s.FloatMaxima!) w.Write(BitConverter.SingleToInt32Bits(value));
        }

        w.Flush();
        return buffer.ToArray();
    }

    private static (int[] PostingOffsets, int[] PostingPositions, float[]? PostingFloatWeights, byte[]? PostingByteWeights,
        int[] BlockOffsets, int[] BlockIds, int[] BlockPostingStarts, float[]? FloatMaxima, byte[]? ByteMaxima)
        ReadBlockMaxLayout(ReadOnlySpan<byte> bytes, (uint Flags, int BlockSize, int BlockOrder, int DocumentCount, int TermCount,
            long PostingCount, long BlockEntryCount, double QuantizationMaxWeight) header, int termCount, bool uint8)
    {
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        using var r = new BinaryReader(stream, Encoding.UTF8);
        int postings = (int)header.PostingCount;
        int entries = (int)header.BlockEntryCount;
        int[] postingOffsets = ReadIntArray(r, termCount + 1, validate: offsets =>
        {
            if (offsets[0] != 0 || offsets[termCount] != postings)
                throw new InvalidDataException("Posting offsets are invalid.");
            for (int i = 0; i < termCount; i++)
                if (offsets[i] > offsets[i + 1]) throw new InvalidDataException("Posting offsets are not monotonic.");
        });
        int[] positions = ReadIntArray(r, postings, validate: values =>
        {
            for (int i = 0; i < values.Length; i++)
                if ((uint)values[i] >= (uint)header.DocumentCount)
                    throw new InvalidDataException("Posting position is out of range.");
        });
        float[]? floatWeights = null;
        byte[]? byteWeights = null;

        if (uint8)
        {
            byteWeights = r.ReadBytes(postings);
            if (byteWeights.Length != postings || byteWeights.Any(value => value == 0))
                throw new InvalidDataException("Quantized postings are invalid.");
        }
        else
        {
            floatWeights = ReadFloatArray(r, postings);
            for (int i = 0; i < floatWeights.Length; i++)
                if (!float.IsFinite(floatWeights[i]) || floatWeights[i] <= 0)
                    throw new InvalidDataException("Stored posting weight is invalid.");
        }

        int[] blockOffsets = ReadIntArray(r, termCount + 1, validate: offsets =>
        {
            if (offsets[0] != 0 || offsets[termCount] != entries)
                throw new InvalidDataException("Block offsets are invalid.");
            for (int i = 0; i < termCount; i++)
                if (offsets[i] > offsets[i + 1]) throw new InvalidDataException("Block offsets are not monotonic.");
        });
        int blockCount = (header.DocumentCount + header.BlockSize - 1) / header.BlockSize;
        int[] blockIds = ReadIntArray(r, entries, validate: values =>
        {
            for (int i = 0; i < values.Length; i++)
                if ((uint)values[i] >= (uint)blockCount) throw new InvalidDataException("Block id is out of range.");
        });
        for (int t = 0; t < termCount; t++)
            for (int i = blockOffsets[t] + 1; i < blockOffsets[t + 1]; i++)
                if (blockIds[i] <= blockIds[i - 1]) throw new InvalidDataException("Block ids are not strictly ordered.");
        int[] starts = ReadIntArray(r, entries, validate: values =>
        {
            for (int t = 0; t < termCount; t++)
                for (int i = blockOffsets[t]; i < blockOffsets[t + 1]; i++)
                    if (values[i] < postingOffsets[t] || values[i] > postingOffsets[t + 1])
                        throw new InvalidDataException("Block posting start is out of range.");
        });
        float[]? floatMaxima = null;
        byte[]? byteMaxima = null;
        if (uint8)
        {
            byteMaxima = r.ReadBytes(entries);
            if (byteMaxima.Length != entries || byteMaxima.Any(value => value == 0))
                throw new InvalidDataException("Block maxima are invalid.");
        }
        else
        {
            floatMaxima = ReadFloatArray(r, entries);
            for (int i = 0; i < floatMaxima.Length; i++)
                if (!float.IsFinite(floatMaxima[i]) || floatMaxima[i] <= 0)
                    throw new InvalidDataException("Block maximum is invalid.");
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Trailing bytes in block-max layout.");
        return (postingOffsets, positions, floatWeights, byteWeights, blockOffsets, blockIds, starts, floatMaxima, byteMaxima);
    }

    private static byte[] WriteOrder(int[] order)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        foreach (int value in order) w.Write(value);
        w.Flush();
        return buffer.ToArray();
    }

    private static int[] ReadOrder(ReadOnlySpan<byte> bytes, int count)
    {
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        using var r = new BinaryReader(stream, Encoding.UTF8);
        int[] order = ReadIntArray(r, count, validate: values =>
        {
            var seen = new bool[count];
            for (int i = 0; i < values.Length; i++)
            {
                if ((uint)values[i] >= (uint)count || seen[values[i]])
                    throw new InvalidDataException("Document order is not a permutation.");
                seen[values[i]] = true;
            }
        });
        if (stream.Position != stream.Length) throw new InvalidDataException("Trailing bytes in order section.");
        return order;
    }

    private static int[] ReadIntArray(BinaryReader r, int length, Action<int[]> validate)
    {
        if (length < 0 || length > 100_000_000) throw new InvalidDataException("Invalid array length.");
        int[] values = new int[length];
        for (int i = 0; i < length; i++) values[i] = r.ReadInt32();
        validate(values);
        return values;
    }

    private static float[] ReadFloatArray(BinaryReader r, int length)
    {
        if (length < 0 || length > 100_000_000) throw new InvalidDataException("Invalid array length.");
        float[] values = new float[length];
        for (int i = 0; i < length; i++) values[i] = BitConverter.Int32BitsToSingle(r.ReadInt32());
        return values;
    }

    private static byte[] WriteContainer(
        uint flags, int blockSize, int blockOrder, int documentCount, int termCount,
        long postingCount, long blockEntryCount, double quantizationMaxWeight, byte[][] sectionBytes)
    {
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
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], (int)flags);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], blockSize);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], blockOrder);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], documentCount);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], termCount);
        BinaryPrimitives.WriteInt64LittleEndian(header[32..], postingCount);
        BinaryPrimitives.WriteInt64LittleEndian(header[40..], blockEntryCount);
        BinaryPrimitives.WriteDoubleLittleEndian(header[48..], quantizationMaxWeight);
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
        byte[] headAndTable = [.. output.AsSpan(0, 56), .. table];
        BinaryPrimitives.WriteUInt32LittleEndian(header[56..], SegmentJournal.Crc32(headAndTable));
        for (int s = 0; s < SectionCount; s++) sectionBytes[s].CopyTo(output, offsets[s]);
        return output;
    }

    private static (uint Flags, int BlockSize, int BlockOrder, int DocumentCount, int TermCount,
        long PostingCount, long BlockEntryCount, double QuantizationMaxWeight) ReadContainer(
        ReadOnlySpan<byte> payload, out byte[][] sections)
    {
        if (payload.Length < HeaderBytes + SectionCount * SectionEntryBytes)
            throw new InvalidDataException("Sparse index payload is truncated.");
        if (!payload[..4].SequenceEqual(Magic))
            throw new InvalidDataException("Sparse index magic is invalid.");
        int version = BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);
        if (version != (int)CurrentVersion)
            throw new InvalidDataException($"Unsupported sparse index version {version}.");
        int headerBytes = BinaryPrimitives.ReadInt32LittleEndian(payload[8..]);
        if (headerBytes != HeaderBytes || BinaryPrimitives.ReadInt32LittleEndian(payload[60..]) != SectionCount)
            throw new InvalidDataException("Sparse index header is invalid.");
        uint flags = (uint)BinaryPrimitives.ReadInt32LittleEndian(payload[12..]);
        int blockSize = BinaryPrimitives.ReadInt32LittleEndian(payload[16..]);
        int blockOrder = BinaryPrimitives.ReadInt32LittleEndian(payload[20..]);
        int docs = BinaryPrimitives.ReadInt32LittleEndian(payload[24..]);
        int terms = BinaryPrimitives.ReadInt32LittleEndian(payload[28..]);
        long postings = BinaryPrimitives.ReadInt64LittleEndian(payload[32..]);
        long entries = BinaryPrimitives.ReadInt64LittleEndian(payload[40..]);
        double maxWeight = BinaryPrimitives.ReadDoubleLittleEndian(payload[48..]);
        if (docs < 0 || terms < 0 || postings < 0 || entries < 0)
            throw new InvalidDataException("Sparse index counts are negative.");
        int tableLength = SectionCount * SectionEntryBytes;
        if (headerBytes + tableLength > payload.Length)
            throw new InvalidDataException("Sparse index section table is truncated.");
        byte[] headAndTable = [.. payload[..56], .. payload.Slice(headerBytes, tableLength)];
        if (SegmentJournal.Crc32(headAndTable) != BinaryPrimitives.ReadUInt32LittleEndian(payload[56..]))
            throw new InvalidDataException("Sparse index header checksum mismatch.");
        sections = new byte[SectionCount][];
        for (int s = 0; s < SectionCount; s++)
        {
            int at = headerBytes + s * SectionEntryBytes;
            if (payload[at] != s) throw new InvalidDataException("Sparse index section kind is invalid.");
            long off = BinaryPrimitives.ReadInt64LittleEndian(payload[(at + 4)..]);
            long len = BinaryPrimitives.ReadInt64LittleEndian(payload[(at + 12)..]);
            if (off < headerBytes + tableLength || len < 0 || off > payload.Length - len || len > int.MaxValue)
                throw new InvalidDataException("Sparse index section bounds are invalid.");
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(payload[(at + 20)..]);
            if (SegmentJournal.Crc32(payload.Slice((int)off, (int)len)) != crc)
                throw new InvalidDataException("Sparse index section checksum mismatch.");
            sections[s] = payload.Slice((int)off, (int)len).ToArray();
        }
        return (flags, blockSize, blockOrder, docs, terms, postings, entries, maxWeight);
    }

}
