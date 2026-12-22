using System.Text;
using LexiSharp.StaticEmbeddings;

namespace LexiSharp.WasmDemo;

/// <summary>
/// Builds a <see cref="StaticEmbeddingModel"/> from checkpoint files held in memory. A Blazor
/// WebAssembly tab has no file system, so the directory layout of the desktop loader is
/// reproduced from the file names fetched over HTTP or picked with an <c>InputFile</c>.
/// </summary>
internal static class WasmCheckpoint
{
    /// <summary>Upper bound on one checkpoint file read from disk (<c>model.safetensors</c> is ~29 MB for potion-base-8M).</summary>
    public const long MaxFileBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Resolves <c>model.safetensors</c>, <c>config.json</c> and <c>tokenizer.json</c> (or
    /// <c>vocab.txt</c>) from <paramref name="files"/> and loads the model.
    /// </summary>
    public static StaticEmbeddingModel FromFiles(IReadOnlyDictionary<string, byte[]> files)
    {
        byte[] safetensors = Find(files, "model.safetensors")
            ?? throw new InvalidDataException("The checkpoint has no model.safetensors file.");
        byte[] config = Find(files, "config.json")
            ?? throw new InvalidDataException("The checkpoint has no config.json file.");

        StaticEmbeddingTokenizer tokenizer;

        if (Find(files, "tokenizer.json") is byte[] tokenizerJson)
        {
            tokenizer = StaticEmbeddingTokenizer.FromJson(Encoding.UTF8.GetString(tokenizerJson));
        }
        else if (Find(files, "vocab.txt") is byte[] vocabulary)
        {
            string[] lines = Encoding.UTF8.GetString(vocabulary).Split('\n');

            // File.ReadAllLines drops the final line terminator; match it so the last empty split
            // segment does not become an extra vocabulary id.
            if (lines.Length > 0 && lines[^1].Length == 0)
                lines = lines[..^1];

            tokenizer = StaticEmbeddingTokenizer.FromVocabulary(lines);
        }
        else
        {
            throw new InvalidDataException("The checkpoint has no tokenizer.json or vocab.txt file.");
        }

        return StaticEmbeddingModel.FromBytes(safetensors, config, tokenizer);
    }

    private static byte[]? Find(IReadOnlyDictionary<string, byte[]> files, string name)
    {
        foreach ((string key, byte[] value) in files)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                return value;
        }

        return null;
    }
}
