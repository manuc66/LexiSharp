using System.Text.Json;

namespace LexiSharp.StaticEmbeddings;

/// <summary>Shared helpers for reading the JSON files of a Model2Vec checkpoint.</summary>
internal static class JsonFile
{
    private static readonly JsonDocumentOptions Options = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    public static JsonDocument Parse(ReadOnlyMemory<byte> bytes, string path)
    {
        ReadOnlySpan<byte> span = bytes.Span;
        ReadOnlyMemory<byte> payload = bytes;

        // A UTF-8 BOM is legal in a text file and File.ReadAllText strips it, but parsing raw bytes
        // rejects it; strip it here so a checkpoint saved with a BOM loads the same way.
        if (bytes.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            payload = bytes.Slice(3);

        try
        {
            return JsonDocument.Parse(payload, Options);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"'{path}' is not valid JSON: {exception.Message}", exception);
        }
    }
}
