using LexiSharp.Core;
using LexiSharp.Indexing;

namespace LexiSharp.Cli;

/// <summary>
/// Compact binary persistence for <see cref="VectorIndexSnapshot"/>, so a watched MCP server can
/// reuse already-computed embeddings across restarts and incremental syncs instead of re-encoding
/// the unchanged corpus.
/// </summary>
internal static class VectorSnapshotFile
{
    private const uint Magic = 0x314C5345; // "LSE1"

    internal static VectorIndexSnapshot? TryLoad(string path, out long deltaVersion)
    {
        deltaVersion = 0;

        if (!File.Exists(path))
            return null;

        try
        {
            using var reader = new BinaryReader(File.OpenRead(path));

            if (reader.ReadUInt32() != Magic)
                return null;

            string? signature = ReadNullableString(reader);
            deltaVersion = reader.ReadInt64();
            int count = reader.ReadInt32();
            if (count < 0)
                return null;

            var entries = new List<VectorIndexEntry>(count);

            for (int i = 0; i < count; i++)
            {
                string id = reader.ReadString();
                string text = reader.ReadString();
                string? category = ReadNullableString(reader);
                var fields = ReadFields(reader);
                var textFields = ReadFields(reader);
                int dimension = reader.ReadInt32();
                var vector = new float[dimension];

                for (int d = 0; d < dimension; d++)
                    vector[d] = reader.ReadSingle();

                entries.Add(new VectorIndexEntry(
                    new SearchDocument(id, text, fields, category, textFields),
                    vector));
            }

            return new VectorIndexSnapshot(entries, signature);
        }
        catch (Exception exception) when (exception is IOException or EndOfStreamException or FormatException)
        {
            deltaVersion = 0;
            return null;
        }
    }

    internal static void Save(string path, VectorIndexSnapshot snapshot, long deltaVersion)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string temporary = path + ".tmp";

        using (var writer = new BinaryWriter(File.Create(temporary)))
        {
            writer.Write(Magic);
            WriteNullableString(writer, snapshot.EmbeddingSignature);
            writer.Write(deltaVersion);
            writer.Write(snapshot.Entries.Count);

            foreach (VectorIndexEntry entry in snapshot.Entries)
            {
                SearchDocument document = entry.Document;
                writer.Write(document.Id);
                writer.Write(document.Text ?? string.Empty);
                WriteNullableString(writer, document.Category);
                WriteFields(writer, document.Fields);
                WriteFields(writer, document.TextFields);

                ReadOnlySpan<float> vector = entry.Vector.Span;
                writer.Write(vector.Length);

                foreach (float value in vector)
                    writer.Write(value);
            }
        }

        File.Move(temporary, path, overwrite: true);
    }

    private static string? ReadNullableString(BinaryReader reader) =>
        reader.ReadBoolean() ? reader.ReadString() : null;

    private static void WriteNullableString(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is not null)
            writer.Write(value);
    }

    private static Dictionary<string, string>? ReadFields(BinaryReader reader)
    {
        if (!reader.ReadBoolean())
            return null;

        int count = reader.ReadInt32();
        var fields = new Dictionary<string, string>(count, StringComparer.Ordinal);

        for (int i = 0; i < count; i++)
            fields[reader.ReadString()] = reader.ReadString();

        return fields;
    }

    private static void WriteFields(BinaryWriter writer, IReadOnlyDictionary<string, string>? fields)
    {
        writer.Write(fields is not null);

        if (fields is null)
            return;

        writer.Write(fields.Count);

        foreach ((string key, string value) in fields)
        {
            writer.Write(key);
            writer.Write(value);
        }
    }
}
