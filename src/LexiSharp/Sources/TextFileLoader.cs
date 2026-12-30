namespace LexiSharp.Sources;

/// <summary>Knobs for <see cref="TextFileLoader"/>.</summary>
public sealed record TextFileLoadOptions
{
    /// <summary>Whether <see cref="TextFileLoader.ScanDirectory"/> descends into subdirectories. Default: <c>true</c>.</summary>
    public bool Recursive { get; init; } = true;

    /// <summary>Extensions treated as text (ordinal, case-insensitive). Default: <c>.txt</c>, <c>.md</c>, <c>.markdown</c>.</summary>
    public IReadOnlyList<string> Extensions { get; init; } = new[] { ".txt", ".md", ".markdown" };

    /// <summary>
    /// Directories skipped under the scanned root, compared case-insensitively. A bare name
    /// (<c>bin</c>, <c>node_modules</c>) matches any directory with that name anywhere in the
    /// tree; a relative path (<c>bench/data</c>) matches only that prefix. Default: none.
    /// </summary>
    public IReadOnlyCollection<string> ExcludedDirectories { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Gitignore-style patterns for paths to skip (<c>*.local.md</c>, <c>artifacts/</c>,
    /// <c>!important.local.md</c>), matched case-sensitively relative to the scanned root.
    /// Default: none.
    /// </summary>
    public IReadOnlyCollection<string> ExcludedPatterns { get; init; } = Array.Empty<string>();

    /// <summary>Optional file predicate used by the CLI's incremental watch to skip unchanged files.</summary>
    internal Func<string, bool>? IncludeFile { get; init; }

    /// <summary>
    /// Maximum file size in bytes. Files larger than this are skipped to avoid unbounded memory use
    /// when a non-text or unexpectedly large file is picked up by extension. Default: 64 MiB.
    /// </summary>
    public long MaxInputBytes { get; init; } = TextFileRead.DefaultMaxInputBytes;
}

/// <summary>
/// Loads plain text files from a directory, whole file content becoming the indexed text.
/// </summary>
/// <remarks>
/// Each document id is the file's path relative to the scanned root, with forward-slash
/// separators; the <c>title</c> field is the file name and <c>source</c> the relative path.
/// Hidden files and files under a hidden directory are skipped.
/// </remarks>
public static class TextFileLoader
{
    /// <summary>Reads every matching text file under <paramref name="root"/>.</summary>
    public static IReadOnlyList<LoadedDocument> ScanDirectory(string root, TextFileLoadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        PathSafety.ThrowIfUnsafe(root, nameof(root));

        var rootPath = Path.GetFullPath(root);
        var loaderOptions = options ?? new TextFileLoadOptions();
        var documents = new List<LoadedDocument>();

        foreach (var file in FileSystemScan.Enumerate(
                     rootPath,
                     loaderOptions.Extensions,
                     loaderOptions.Recursive,
                     loaderOptions.ExcludedDirectories,
                     loaderOptions.ExcludedPatterns,
                     loaderOptions.IncludeFile))
        {
            string? text = TextFileRead.TryReadText(file, loaderOptions.MaxInputBytes);

            if (text is null)
                continue;

            string relativeId = FileSystemScan.RelativeId(rootPath, file);
            var fields = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["title"] = Path.GetFileName(file),
                ["source"] = relativeId,
            };

            documents.Add(new LoadedDocument(relativeId, text, fields));
        }

        return documents;
    }
}
