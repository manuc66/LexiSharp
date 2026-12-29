using System.Globalization;
using LexiSharp.Core;
using LexiSharp.Sources;
using OfficeIMO.Reader;
using OfficeIMO.Reader.All;

namespace LexiSharp.Cli;

/// <summary>Knobs for <see cref="DocumentLoader"/>.</summary>
internal sealed record DocumentLoadOptions
{
    /// <summary>Whether <see cref="DocumentLoader.LoadDirectory"/> descends into subdirectories. Default: <c>true</c>.</summary>
    public bool Recursive { get; init; } = true;

    /// <summary>
    /// Extensions extracted as documents (ordinal, case-insensitive). Default:
    /// <see cref="DocumentLoader.DefaultExtensions"/>.
    /// </summary>
    public IReadOnlyList<string> Extensions { get; init; } = DocumentLoader.DefaultExtensions;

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

    /// <summary>Optional file predicate used by the incremental watch to skip unchanged files.</summary>
    public Func<string, bool>? IncludeFile { get; init; }

    /// <summary>Maximum input file size in bytes. Default: 64 MiB.</summary>
    public long MaxInputBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Maximum tokens per emitted chunk, including hierarchy context. Default: 200.</summary>
    public int MaxTokens { get; init; } = 200;

    /// <summary>Maximum content tokens repeated from the previous chunk. Default: 20.</summary>
    public int OverlapTokens { get; init; } = 20;

    /// <summary>Maximum table rows included per table chunk. Default: 200.</summary>
    public int MaxTableRows { get; init; } = 200;
}

/// <summary>One file that could not be turned into searchable chunks.</summary>
/// <param name="Path">Path relative to the scanned root, with forward-slash separators.</param>
/// <param name="Message">Why extraction produced no indexable document.</param>
internal sealed record DocumentReadFailure(string Path, string Message);

/// <summary>The chunks extracted from a directory plus the files that produced none.</summary>
/// <param name="Documents">Index-ready chunks in deterministic path then reading order.</param>
/// <param name="Failures">Files that were skipped because extraction failed or yielded no text.</param>
internal sealed record DocumentLoadResult(
    IReadOnlyList<SearchDocument> Documents,
    IReadOnlyList<DocumentReadFailure> Failures);

/// <summary>
/// Loads PDF, Office, email, ebook and other document formats into chunked
/// <see cref="SearchDocument"/>s using OfficeIMO.Reader.
/// </summary>
/// <remarks>
/// <para>
/// Each chunk is a <see cref="SearchDocument"/> with an id of the form
/// <c>&lt;relative path&gt;#&lt;index&gt;</c> and the provenance fields the workspace pipeline
/// already understands: <c>path</c> and <c>source</c> (the relative path), <c>chunk_index</c>,
/// <c>chunk_start</c> and <c>chunk_length</c> (offsets into the concatenated extracted text),
/// plus <c>format</c> (the file extension without the dot) and whichever source locations the
/// reader recovered: <c>page</c>, <c>sheet</c>, <c>range</c>, <c>slide</c> and <c>heading</c>.
/// </para>
/// <para>
/// A file that is encrypted, malformed or yields no text is reported in
/// <see cref="DocumentLoadResult.Failures"/> rather than aborting the scan: one bad document in
/// a folder must not hide the good ones. All reads run under OfficeIMO's safe-ingestion bounds
/// (input size, nesting depth, table rows, chunk counts) and never launch an external process or
/// network client; scanned images are not OCR'd unless the host adds an OCR provider itself.
/// </para>
/// </remarks>
internal static class DocumentLoader
{
    private static readonly string[] DefaultExtensionList =
    {
        ".pdf",
        ".doc", ".docx", ".docm", ".dot", ".dotx", ".dotm",
        ".xls", ".xlsx", ".xlsm", ".xlsb", ".xlt", ".xltx", ".xltm",
        ".ppt", ".pptx", ".pptm", ".pps", ".ppsx", ".pot", ".potx",
        ".odt", ".ods", ".odp", ".odg",
        ".rtf", ".epub", ".fb2", ".mobi", ".azw3", ".prc",
        ".cbz", ".cbr", ".cbt", ".cb7",
        ".pages", ".numbers", ".key",
        ".vsdx", ".vsdm", ".vsd", ".vdx",
        ".one", ".onepkg", ".onetoc2",
        ".xps", ".oxps", ".djvu", ".djv", ".chm",
        ".eml", ".msg", ".oft", ".tnef", ".mbox", ".mbx", ".emlx", ".dbx", ".pst", ".ost", ".olm",
        ".ics", ".ifb", ".vcs", ".vcf", ".vcard",
        ".html", ".htm", ".xhtml", ".mht", ".mhtml",
        ".csv", ".tsv", ".dbf",
        ".tex", ".adoc", ".asciidoc", ".asc", ".dbk", ".docbook", ".opml", ".ipynb", ".srt", ".vtt",
        ".pub", ".mpp", ".mpt", ".mpx", ".accdb", ".mdb",
    };

    private static readonly Lazy<OfficeDocumentReader> SharedReader = new(
        () => new OfficeDocumentReaderBuilder().AddAllOfficeIMOHandlers().Build());

    /// <summary>
    /// The extensions loaded when <see cref="DocumentLoadOptions.Extensions"/> is not overridden:
    /// common Office, PDF, OpenDocument, ebook, email, markup and reading formats. Plain text,
    /// Markdown, source code and archive files are deliberately not in the list.
    /// </summary>
    public static IReadOnlyList<string> DefaultExtensions { get; } = Array.AsReadOnly(DefaultExtensionList);

    /// <summary>
    /// Extracts every supported document under <paramref name="root"/> into chunks ready to index.
    /// Hidden paths, excluded directories/patterns and files whose extension is not in the options
    /// are skipped; per-file extraction failures are returned in the result.
    /// </summary>
    public static DocumentLoadResult LoadDirectory(string root, DocumentLoadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        PathSafety.ThrowIfUnsafe(root, nameof(root));

        var loaderOptions = options ?? new DocumentLoadOptions();
        Validate(loaderOptions);

        string rootPath = Path.GetFullPath(root);
        var documents = new List<SearchDocument>();
        var failures = new List<DocumentReadFailure>();

        foreach (string file in FileSystemScan.Enumerate(
                     rootPath,
                     loaderOptions.Extensions,
                     loaderOptions.Recursive,
                     loaderOptions.ExcludedDirectories,
                     loaderOptions.ExcludedPatterns,
                     loaderOptions.IncludeFile))
        {
            string relativeId = FileSystemScan.RelativeId(rootPath, file);

            try
            {
                IReadOnlyList<SearchDocument> chunks = Extract(file, relativeId, loaderOptions);

                if (chunks.Count == 0)
                {
                    failures.Add(new DocumentReadFailure(relativeId, "No extractable text."));
                    continue;
                }

                documents.AddRange(chunks);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failures.Add(new DocumentReadFailure(relativeId, exception.Message));
            }
        }

        return new DocumentLoadResult(documents, failures);
    }

    /// <summary>
    /// Extracts one file into chunks. <paramref name="id"/> is the document id (and the value of
    /// its <c>path</c>/<c>source</c> fields); it defaults to the full path.
    /// </summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="NotSupportedException">The format is not handled by the reader.</exception>
    public static IReadOnlyList<SearchDocument> LoadFile(
        string path,
        string? id = null,
        DocumentLoadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        PathSafety.ThrowIfUnsafe(path, nameof(path));

        var loaderOptions = options ?? new DocumentLoadOptions();
        Validate(loaderOptions);

        string fullPath = Path.GetFullPath(path);
        return Extract(fullPath, id ?? fullPath, loaderOptions);
    }

    private static IReadOnlyList<SearchDocument> Extract(
        string path,
        string id,
        DocumentLoadOptions options)
    {
        string format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var readerOptions = ReaderOptions.CreateSafeIngestion();
        readerOptions.MaxInputBytes = options.MaxInputBytes;
        readerOptions.MaxTableRows = options.MaxTableRows;

        var chunkingOptions = new ReaderHierarchicalChunkingOptions
        {
            MaxTokens = options.MaxTokens,
            OverlapTokens = options.OverlapTokens,
            IncludeContextInText = true,
            PreferMarkdown = true,
        };

        ReaderChunkHierarchyResult result = SharedReader.Value.ReadHierarchical(
            path,
            readerOptions,
            chunkingOptions);

        var documents = new List<SearchDocument>();
        int offset = 0;
        int index = 0;

        foreach (ReaderChunk chunk in result.Chunks)
        {
            if (chunk is null || string.IsNullOrWhiteSpace(chunk.Text))
                continue;

            // Trim the edge whitespace and append a blank line, so the collapsed file text is
            // readable and the cumulative offsets below match what CollapseChunksToFiles builds.
            string text = chunk.Text.Trim() + "\n\n";
            var fields = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["path"] = id,
                [TextChunk.SourceField] = id,
                [TextChunk.ChunkIndexField] = index.ToString(CultureInfo.InvariantCulture),
                [TextChunk.ChunkStartField] = offset.ToString(CultureInfo.InvariantCulture),
                [TextChunk.ChunkLengthField] = text.Length.ToString(CultureInfo.InvariantCulture),
                ["format"] = format,
            };

            AddLocation(fields, chunk.Location);

            documents.Add(new SearchDocument(
                $"{id}#{index.ToString(CultureInfo.InvariantCulture)}",
                text,
                fields));

            offset += text.Length;
            index++;
        }

        return documents;
    }

    private static void AddLocation(Dictionary<string, string> fields, ReaderLocation? location)
    {
        if (location is null)
            return;

        if (location.PageNumber is int page)
            fields["page"] = page.ToString(CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(location.Sheet))
            fields["sheet"] = location.Sheet!;

        if (!string.IsNullOrWhiteSpace(location.A1Range))
            fields["range"] = location.A1Range!;

        if (location.Slide is int slide)
            fields["slide"] = slide.ToString(CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(location.HeadingPath))
            fields["heading"] = location.HeadingPath!;
    }

    private static void Validate(DocumentLoadOptions options)
    {
        if (options.MaxInputBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options.MaxInputBytes), options.MaxInputBytes, "MaxInputBytes must be positive.");

        if (options.MaxTokens <= 0)
            throw new ArgumentOutOfRangeException(nameof(options.MaxTokens), options.MaxTokens, "MaxTokens must be positive.");

        if (options.OverlapTokens < 0 || options.OverlapTokens >= options.MaxTokens)
            throw new ArgumentOutOfRangeException(nameof(options.OverlapTokens), options.OverlapTokens, "OverlapTokens must be non-negative and smaller than MaxTokens.");

        if (options.MaxTableRows <= 0)
            throw new ArgumentOutOfRangeException(nameof(options.MaxTableRows), options.MaxTableRows, "MaxTableRows must be positive.");

        if (options.Extensions is null)
            throw new ArgumentNullException(nameof(options.Extensions));
    }
}
