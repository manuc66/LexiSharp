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

    /// <summary>Browser Cache Storage bucket for pinned checkpoint files.</summary>
    public const string CacheName = "lexisharp-checkpoints-v1";

    /// <summary>Query value selecting the English pinned demo checkpoint.</summary>
    public const string DemoModelKey = "hf";

    /// <summary>Repository the one-click English demo downloads its checkpoint from.</summary>
    public const string DemoRepository = "minishlab/potion-base-8M";

    /// <summary>
    /// Commit of <see cref="DemoRepository"/> the demo pins. A branch name would make the demo
    /// change under its own feet; a commit gives the same bytes, and the same
    /// <c>EmbeddingSignature</c>, on every visit.
    /// </summary>
    public const string DemoRevision = "bf8b056651a2c21b8d2565580b8569da283cab23";

    /// <summary>The three checkpoint files the English demo fetches, in download order.</summary>
    public static IReadOnlyList<string> DemoFiles { get; } = ["config.json", "tokenizer.json", "model.safetensors"];

    /// <summary>Query value selecting the pinned multilingual demo checkpoint.</summary>
    public const string MultilingualDemoModelKey = "hf-multilingual";

    /// <summary>Repository the one-click multilingual demo downloads its checkpoint from.</summary>
    public const string MultilingualDemoRepository = "minishlab/blink-multilingual-64M-int8";

    /// <summary>Commit of <see cref="MultilingualDemoRepository"/> the demo pins.</summary>
    public const string MultilingualDemoRevision = "6221f95907a4522e78e9e7663ec65bf86edcffa7";

    /// <summary>The three checkpoint files the multilingual demo fetches, in download order.</summary>
    public static IReadOnlyList<string> MultilingualDemoFiles { get; } = ["config.json", "tokenizer.json", "model.safetensors"];

    /// <summary>
    /// Resolves a <c>?model=</c> value to one of the pinned Hugging Face checkpoints. Returns false
    /// for a served folder path, which the page loads from its own origin instead.
    /// </summary>
    public static bool TryResolveDemo(
        string? requested,
        out string repository,
        out string revision,
        out IReadOnlyList<string> files)
    {
        if (string.Equals(requested, DemoModelKey, StringComparison.OrdinalIgnoreCase))
        {
            repository = DemoRepository;
            revision = DemoRevision;
            files = DemoFiles;
            return true;
        }

        if (string.Equals(requested, MultilingualDemoModelKey, StringComparison.OrdinalIgnoreCase))
        {
            repository = MultilingualDemoRepository;
            revision = MultilingualDemoRevision;
            files = MultilingualDemoFiles;
            return true;
        }

        repository = string.Empty;
        revision = string.Empty;
        files = Array.Empty<string>();
        return false;
    }

    /// <summary>
    /// Builds the Hugging Face URL of one file of a pinned checkpoint. The repository returns the
    /// bytes with the caller's origin in <c>access-control-allow-origin</c>, so the browser can
    /// fetch them directly without a proxy.
    /// </summary>
    public static Uri FileUrl(string repository, string revision, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        string[] parts = repository.Split('/');
        if (parts.Length != 2 || parts.Any(part => part.Length == 0))
            throw new ArgumentException("A Hugging Face repository must be '<owner>/<name>'.", nameof(repository));

        string ownerAndName = string.Join('/', parts.Select(Uri.EscapeDataString));

        return new Uri(
            $"https://huggingface.co/{ownerAndName}/resolve/{Uri.EscapeDataString(revision)}/{Uri.EscapeDataString(fileName)}");
    }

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
            tokenizer = StaticEmbeddingTokenizer.FromUtf8Json(tokenizerJson);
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
