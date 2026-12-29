using System.Globalization;
using System.Text.Json;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;

namespace LexiSharp.Cli;

/// <summary>
/// The <c>segment</c> command: build a corpus into a store on disk, change it, and search it.
/// </summary>
/// <remarks>
/// Every subcommand is durable on its own, because a store's overlay is not: an <c>add</c> that is not
/// committed is lost when the process exits, so the CLI commits where the change would otherwise
/// disappear. The analysis is recorded beside the segments and every read uses the recorded one — a
/// store's dictionary holds normalized terms, and searching it with a different tokenizer reads a
/// different index without saying so.
/// </remarks>
public static class SegmentCommands
{
    internal const string Usage =
        "Usage: lexisharp segment build <corpus-dir> [--store <dir>] [--analyzer <name>] [--workspace] [--documents] [--exclude <dir>]... [--no-default-excludes]\n"
        + "  Index the corpus into a store and commit it. The store defaults to .lexisharp in the\n"
        + "  current directory, which is where 'lexisharp search' looks. Analyzer: default or english.\n"
        + "Usage: lexisharp segment add <store-dir> --corpus <dir> [--workspace] [--documents] [--exclude <dir>]... [--no-default-excludes]\n"
        + "  Add the corpus's documents to the store's live overlay and commit.\n"
        + "Usage: lexisharp segment remove <store-dir> --id <doc-id>\n"
        + "  Tombstone a document and commit.\n"
        + "Usage: lexisharp segment commit <store-dir>\n"
        + "  Compact the store: merge its tombstones and rewrite one segment on disk.\n"
        + "Usage: lexisharp segment search <store-dir> --query <text> [--top-k <n>] [--json <path>] [--test-boost <factor>]\n"
        + "  Search the committed store and print the ranked hits.\n"
        + "Usage: lexisharp segment info <store-dir>\n"
        + "  Report the store's counts without searching it.\n"
        + "Usage: lexisharp segment sync <store-dir> --corpus <dir> [--workspace] [--documents] [--exclude <dir>]... [--no-default-excludes] [--commit]\n"
        + "  Incrementally update the store: add new documents, replace changed ones, tombstone removed ones.\n"
        + "Usage: lexisharp segment watch <store-dir> --corpus <dir> [--workspace] [--documents] [--exclude <dir>]... [--no-default-excludes] [--commit]\n"
        + "  Watch the corpus and apply segment sync automatically (debounced); Ctrl+C to stop.\n"
        + "  --workspace loads markdown, text and source files, chunked (same loader as search/mcp);\n"
        + "  --documents also extracts PDF, Word, Excel, PowerPoint, OpenDocument, ebook, email, HTML,\n"
        + "  CSV and other document formats (OfficeIMO.Reader); implies --workspace for chunked citations;\n"
        + "  --exclude/--no-default-excludes configure its directory skip list; --commit compacts after sync.";

    private static readonly JsonSerializerOptions ManifestJson = new() { WriteIndented = true };

    /// <summary>The analysis a store was built with, recorded beside its segments.</summary>
    private sealed record StoreManifest(
        string Analyzer,
        int Documents,
        bool Workspace = false,
        bool IncludeDocuments = false);

    public static int Run(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("segment needs a subcommand.");
            Console.Error.WriteLine(Usage);
            return 2;
        }

        if (args[0] is "--help" or "-h" or "help")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        string subcommand = args[0];
        string? storeDir = null;
        string? corpusDir = null;
        string? query = null;
        string? documentId = null;
        string? jsonPath = null;
        string analyzer = "default";
        int topK = 10;
        double testBoost = 1.0;
        bool workspace = false;
        bool includeDocuments = false;
        bool noDefaultExcludes = false;
        bool commitAfterSync = false;
        var excludes = new List<string>();

        int i = 1;
        while (i < args.Length)
        {
            switch (args[i])
            {
                case "--workspace":
                    workspace = true;
                    i++;
                    continue;
                case "--documents":
                    includeDocuments = true;
                    i++;
                    continue;
                case "--no-default-excludes":
                    noDefaultExcludes = true;
                    i++;
                    continue;
                case "--commit":
                    commitAfterSync = true;
                    i++;
                    continue;
                case "--exclude" when i + 1 < args.Length:
                    excludes.Add(args[i + 1]);
                    i += 2;
                    continue;
                case "--store" when i + 1 < args.Length:
                    storeDir = args[i + 1];
                    i += 2;
                    continue;
                case "--corpus" when i + 1 < args.Length:
                    corpusDir = args[i + 1];
                    i += 2;
                    continue;
                case "--query" when i + 1 < args.Length:
                    query = args[i + 1];
                    i += 2;
                    continue;
                case "--id" when i + 1 < args.Length:
                    documentId = args[i + 1];
                    i += 2;
                    continue;
                case "--json" when i + 1 < args.Length:
                    jsonPath = args[i + 1];
                    i += 2;
                    continue;
                case "--analyzer" when i + 1 < args.Length:
                    analyzer = args[i + 1];
                    i += 2;
                    continue;
                case "--top-k" when i + 1 < args.Length:
                    if (!int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int depth) || depth <= 0)
                    {
                        Console.Error.WriteLine($"--top-k expects a positive integer, got '{args[i + 1]}'.");
                        return 2;
                    }

                    topK = depth;
                    i += 2;
                    continue;
                case "--test-boost" when i + 1 < args.Length:
                    if (!double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out testBoost)
                        || double.IsNaN(testBoost) || double.IsInfinity(testBoost) || testBoost < 0)
                    {
                        Console.Error.WriteLine($"--test-boost expects a non-negative finite number, got '{args[i + 1]}'.");
                        return 2;
                    }

                    i += 2;
                    continue;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        Console.Error.WriteLine($"Unknown argument: {args[i]}");
                        Console.Error.WriteLine(Usage);
                        return 2;
                    }

                    // The one positional is the corpus to build from, or the store to read: build
                    // names the corpus first and the store with --store, every other subcommand names
                    // the store first.
                    if (subcommand == "build" ? corpusDir is not null : storeDir is not null)
                    {
                        Console.Error.WriteLine($"Unknown argument: {args[i]}");
                        Console.Error.WriteLine(Usage);
                        return 2;
                    }

                    if (subcommand == "build")
                        corpusDir = args[i];
                    else
                        storeDir = args[i];

                    i++;
                    continue;
            }
        }

        try
        {
            foreach (var candidate in new[] { corpusDir, storeDir, jsonPath })
                if (candidate is not null)
                    LexiSharp.PathSafety.ThrowIfUnsafe(candidate, "path");

            return subcommand switch
            {
                "build" => Build(corpusDir, storeDir, analyzer, workspace, includeDocuments, excludes, noDefaultExcludes),
                "add" => Add(storeDir, corpusDir, workspace, includeDocuments, excludes, noDefaultExcludes),
                "remove" => Remove(storeDir, documentId),
                "commit" => Commit(storeDir),
                "search" => Search(storeDir, query, topK, jsonPath, testBoost),
                "info" => Info(storeDir),
                "sync" => SyncCommand(storeDir, corpusDir, workspace, includeDocuments, excludes, noDefaultExcludes, commitAfterSync),
                "watch" => WatchCommand(storeDir, corpusDir, workspace, includeDocuments, excludes, noDefaultExcludes, commitAfterSync),
                _ => Unknown(subcommand),
            };
        }
        catch (Exception exception) when (
            exception is IOException
                or ArgumentException
                or UnauthorizedAccessException
                or JsonException
                or FormatException
                or OverflowException)
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            return exception is ArgumentException or FormatException or OverflowException ? 2 : 1;
        }
    }

    private static int Unknown(string subcommand)
    {
        Console.Error.WriteLine($"Unknown segment subcommand: {subcommand}");
        Console.Error.WriteLine(Usage);
        return 2;
    }

    internal static int Build(
        string? corpusDir,
        string? storeDir,
        string analyzer,
        bool workspace,
        bool includeDocuments,
        IReadOnlyCollection<string> excludes,
        bool noDefaultExcludes,
        TextWriter? output = null,
        string? signatureCachePath = null,
        bool skipIfExists = false)
    {
        using (StoreLock.Acquire(storeDir ?? NestedStoreDirectory))
        {
            if (skipIfExists && File.Exists(ManifestPath(storeDir ?? NestedStoreDirectory)))
                return 0;

            return BuildCore(
                corpusDir, storeDir, analyzer, workspace, includeDocuments,
                excludes, noDefaultExcludes, output, signatureCachePath);
        }
    }

    private static int BuildCore(
        string? corpusDir,
        string? storeDir,
        string analyzer,
        bool workspace,
        bool includeDocuments,
        IReadOnlyCollection<string> excludes,
        bool noDefaultExcludes,
        TextWriter? output,
        string? signatureCachePath)
    {
        output ??= Console.Out;
        if (corpusDir is null)
        {
            Console.Error.WriteLine("build requires <corpus-dir>.");
            return 2;
        }

        storeDir ??= NestedStoreDirectory;
        bool useWorkspace = workspace || includeDocuments;

        var documents = LoadStoreDocuments(corpusDir, useWorkspace, includeDocuments, excludes, noDefaultExcludes);
        var tokenizer = BuildTokenizer(analyzer);

        Directory.CreateDirectory(storeDir);

        using var store = new SegmentedTextIndex(storeDir, tokenizer);
        var previousIds = store.Documents.Select(document => document.Id).ToList();
        store.Index(documents);
        using var committed = store.Commit();

        WriteManifest(storeDir, analyzer, committed.Count, useWorkspace, includeDocuments);
        AppendDelta(storeDir, previousIds, documents.Select(document => document.Id).ToList());
        WriteSignatures(
            signatureCachePath,
            signatureCachePath is null
                ? null
                : Program.ResolveChangedFiles(
                    corpusDir, excludes, !noDefaultExcludes, includeDocuments,
                    new Dictionary<string, Program.FileSignature>(StringComparer.Ordinal)).Current);

        output.WriteLine($"Built {committed.Count.ToString("N0", CultureInfo.InvariantCulture)} documents from {corpusDir}");
        output.WriteLine($"Store:   {Path.GetFullPath(storeDir)} ({committed.SegmentCount} segment, analyzer {analyzer})");
        return 0;
    }

    private static int Add(
        string? storeDir,
        string? corpusDir,
        bool workspace,
        bool includeDocuments,
        IReadOnlyCollection<string> excludes,
        bool noDefaultExcludes)
    {
        if (storeDir is null || corpusDir is null)
        {
            Console.Error.WriteLine("add requires <store-dir> and --corpus <dir>.");
            return 2;
        }

        using (StoreLock.Acquire(storeDir))
        {
            var tokenizer = ReadTokenizer(storeDir, out string analyzer);
            StoreManifest manifest = ReadManifest(storeDir);
            bool useDocuments = includeDocuments || manifest.IncludeDocuments;
            bool useWorkspace = workspace || manifest.Workspace || useDocuments;
            var documents = LoadStoreDocuments(corpusDir, useWorkspace, useDocuments, excludes, noDefaultExcludes);

            using var store = new SegmentedTextIndex(storeDir, tokenizer);

            foreach (var document in documents)
                store.Add(document);

            using var committed = store.Commit();
            WriteManifest(storeDir, analyzer, committed.Count, useWorkspace, useDocuments);
            AppendDelta(storeDir, [], documents.Select(document => document.Id).ToList());

            Console.WriteLine($"Added {documents.Count.ToString("N0", CultureInfo.InvariantCulture)} documents; {committed.Count.ToString("N0", CultureInfo.InvariantCulture)} now in the store.");
            return 0;
        }
    }

    private static int Remove(string? storeDir, string? documentId)
    {
        if (storeDir is null || documentId is null)
        {
            Console.Error.WriteLine("remove requires <store-dir> and --id <doc-id>.");
            return 2;
        }

        using (StoreLock.Acquire(storeDir))
        {
            var tokenizer = ReadTokenizer(storeDir, out string analyzer);

            using var store = new SegmentedTextIndex(storeDir, tokenizer);

            if (!store.Remove(documentId))
            {
                Console.Error.WriteLine($"No document '{documentId}' in the store.");
                return 1;
            }

            int tombstones = store.TombstoneCount;

            using var committed = store.Commit();
            StoreManifest manifest = ReadManifest(storeDir);
            WriteManifest(storeDir, analyzer, committed.Count, manifest.Workspace, manifest.IncludeDocuments);
            AppendDelta(storeDir, [documentId], []);

            Console.WriteLine($"Removed '{documentId}'; {tombstones} tombstone(s) reclaimed, {committed.Count.ToString("N0", CultureInfo.InvariantCulture)} documents remain.");
            return 0;
        }
    }

    private static int Commit(string? storeDir)
    {
        if (storeDir is null)
        {
            Console.Error.WriteLine("commit requires <store-dir>.");
            return 2;
        }

        using (StoreLock.Acquire(storeDir))
        {
            var tokenizer = ReadTokenizer(storeDir, out string analyzer);

            using var store = new SegmentedTextIndex(storeDir, tokenizer);

            int before = store.Count;
            int segments = store.SegmentCount;

            using var committed = store.Commit();
            StoreManifest manifest = ReadManifest(storeDir);
            WriteManifest(storeDir, analyzer, committed.Count, manifest.Workspace, manifest.IncludeDocuments);

            Console.WriteLine($"Committed {before.ToString("N0", CultureInfo.InvariantCulture)} documents from {segments} segment(s) to {committed.Count.ToString("N0", CultureInfo.InvariantCulture)} in {committed.SegmentCount} segment on disk.");
            return 0;
        }
    }

    private static int Search(string? storeDir, string? query, int topK, string? jsonPath, double testBoost = 1.0)
    {
        if (storeDir is null || query is null)
        {
            Console.Error.WriteLine("search requires <store-dir> and --query <text>.");
            return 2;
        }

        var tokenizer = ReadTokenizer(storeDir, out string analyzer);
        bool workspaceStore = ReadManifest(storeDir).Workspace;

        using var store = new SegmentedTextIndex(storeDir, tokenizer);
        ITextScorer scorer = workspaceStore ? new Bm25PlusScorer() : new Bm25Scorer();
        ITextSearchEngine engine = new RankedTextSearchEngine(store, scorer, tokenizer);

        if (testBoost != 1.0)
            engine = new BoostedTextSearchEngine(engine, result => WorkspaceBoost.Apply(result, testBoost), maxCandidates: 200);

        var results = engine.Search(query, new SearchOptions(topK));

        Console.WriteLine($"Store:   {Path.GetFullPath(storeDir)} ({store.Count.ToString("N0", CultureInfo.InvariantCulture)} documents, analyzer {analyzer})");
        Console.WriteLine($"Query:   {ConsoleText.Line(query, 200)}");
        Console.WriteLine();

        for (int i = 0; i < results.Count; i++)
        {
            var result = results[i];

            // The id and the text come from the corpus: neither reaches the terminal with a control
            // or format character intact. See ConsoleText.
            Console.WriteLine($"{(i + 1).ToString(CultureInfo.InvariantCulture),3}. {result.Score.ToString("0.0000", CultureInfo.InvariantCulture),10}  {ConsoleText.Line(result.DocumentId, 200)}");
            Console.WriteLine($"     {ConsoleText.Line(result.Document.Text, 96)}");
        }

        if (results.Count == 0)
            Console.WriteLine("(no matches)");

        if (jsonPath is not null)
        {
            WriteRunJson(jsonPath, query, results);
            Console.WriteLine();
            Console.WriteLine($"Results written to {jsonPath}");
        }

        return 0;
    }

    private static int Info(string? storeDir)
    {
        if (storeDir is null)
        {
            Console.Error.WriteLine("info requires <store-dir>.");
            return 2;
        }

        var tokenizer = ReadTokenizer(storeDir, out string analyzer);

        using var store = new SegmentedTextIndex(storeDir, tokenizer);

        Console.WriteLine($"Store:       {Path.GetFullPath(storeDir)}");
        Console.WriteLine($"Analyzer:    {analyzer}");
        Console.WriteLine($"Documents:   {store.Count.ToString("N0", CultureInfo.InvariantCulture)}");
        Console.WriteLine($"Segments:    {store.SegmentCount}");
        Console.WriteLine($"Tombstones:  {store.TombstoneCount}");
        Console.WriteLine($"Pending:     {store.PendingCount}");
        Console.WriteLine($"Vocabulary:  {store.VocabularySize.ToString("N0", CultureInfo.InvariantCulture)}");
        Console.WriteLine($"Tokens:      {store.CorpusTokenCount.ToString("N0", CultureInfo.InvariantCulture)}");
        Console.WriteLine($"ShouldMerge: {store.ShouldMerge()}");
        return 0;
    }

    private static void WriteRunJson(string path, string query, IReadOnlyList<SearchResult> results)
    {
        LexiSharp.PathSafety.ThrowIfUnsafe(path, nameof(path));

        var payload = new
        {
            query,
            results = results.Select(result => new
            {
                id = result.DocumentId,
                score = result.Score,
            }),
        };

        File.WriteAllText(path, JsonSerializer.Serialize(payload, ManifestJson));
    }

    /// <summary>The tokenizer an analyzer name denotes. Mirrors the evaluation harness's names.</summary>
    private static Tokenizer BuildTokenizer(string analyzer) => analyzer switch
    {
        "default" => Tokenizer.Default,
        "english" => new Tokenizer(new TokenizerOptions
        {
            Stemmer = new PorterStemmer(),
            RemoveStopWords = true,
            StopWords = StopWords.EnglishFunction,
            KeepSingleCharTerms = true,
        }),
        _ => throw new ArgumentException(
            $"Unknown analyzer '{analyzer}'. Expected 'default' or 'english'."),
    };

    private static string ManifestPath(string storeDir) => Path.Combine(storeDir, "store.json");

    /// <summary>
    /// Where <c>build</c> puts a store when the caller names none, and where <c>search</c> looks when
    /// the directory it was given is not a store itself.
    /// </summary>
    internal const string NestedStoreDirectory = ".lexisharp";

    /// <summary>
    /// Reads the live documents of the store resolved from <paramref name="path"/> for serving
    /// commands (<c>mcp</c>), using the analyzer recorded in its manifest.
    /// </summary>
    internal static bool TryReadStore(
        string path,
        out Tokenizer tokenizer,
        out string analyzer,
        out IReadOnlyList<SearchDocument> documents)
    {
        if (!TryResolveStore(path, out string storeDir))
        {
            tokenizer = Tokenizer.Default;
            analyzer = string.Empty;
            documents = Array.Empty<SearchDocument>();
            return false;
        }

        analyzer = ReadManifest(storeDir).Analyzer;
        tokenizer = BuildTokenizer(analyzer);

        using var reader = SegmentedTextIndex.OpenReader(storeDir, tokenizer);
        documents = reader.Documents.ToList();
        return true;
    }

    /// <summary>
    /// The store a search should read, when the path names one: the directory itself, or the
    /// <c>.lexisharp</c> directory inside it.
    /// </summary>
    /// <remarks>
    /// The test is the manifest rather than a segment file, because the manifest is what records the
    /// analyzer. A directory whose segments have no manifest cannot be opened without guessing an
    /// analysis, so it is not a store this command can search — and reporting "not a store" about it
    /// would be the wrong answer to the wrong question.
    /// </remarks>
    internal static bool TryResolveStore(string path, out string storeDirectory)
    {
        if (File.Exists(ManifestPath(path)))
        {
            storeDirectory = path;
            return true;
        }

        string nested = Path.Combine(path, NestedStoreDirectory);

        if (File.Exists(ManifestPath(nested)))
        {
            storeDirectory = nested;
            return true;
        }

        storeDirectory = string.Empty;
        return false;
    }

    private static void WriteManifest(
        string storeDir,
        string analyzer,
        int documents,
        bool workspace = false,
        bool includeDocuments = false)
    {
        LexiSharp.PathSafety.ThrowIfUnsafe(storeDir, nameof(storeDir));

        Directory.CreateDirectory(storeDir);
        string path = ManifestPath(storeDir);
        LexiSharp.PathSafety.ThrowIfUnsafe(path, nameof(path));
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(new StoreManifest(analyzer, documents, workspace, includeDocuments), ManifestJson));
    }

    private static StoreManifest ReadManifest(string storeDir)
    {
        string path = ManifestPath(storeDir);

        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"Not a store: {path} was not found. Run 'lexisharp segment build' first.", path);

        return JsonSerializer.Deserialize<StoreManifest>(File.ReadAllText(path))
            ?? throw new FormatException($"Malformed store manifest: {path}");
    }

    private static IReadOnlyList<SearchDocument> LoadStoreDocuments(
        string corpusDir,
        bool workspace,
        bool includeDocuments,
        IReadOnlyCollection<string> excludes,
        bool noDefaultExcludes,
        Func<string, bool>? includeFile = null) =>
        workspace || includeDocuments
            ? Program.LoadWorkspaceCorpus(
                corpusDir,
                excludes,
                !noDefaultExcludes,
                chunkDocuments: true,
                includeDocuments: includeDocuments,
                includeFile: includeFile)
            : Program.LoadCorpus(corpusDir);

    private static int SyncCommand(
        string? storeDir,
        string? corpusDir,
        bool workspace,
        bool includeDocuments,
        IReadOnlyCollection<string> excludes,
        bool noDefaultExcludes,
        bool commit)
    {
        if (storeDir is null || corpusDir is null)
        {
            Console.Error.WriteLine("sync requires <store-dir> and --corpus <dir>.");
            return 2;
        }

        return Sync(storeDir, corpusDir, workspace, excludes, noDefaultExcludes, commit, includeDocuments);
    }

    internal static int Sync(
        string storeDir,
        string corpusDir,
        bool workspace,
        IReadOnlyCollection<string> excludes,
        bool noDefaultExcludes,
        bool commit = false,
        bool includeDocuments = false,
        Action<IReadOnlyList<string>, IReadOnlyList<SearchDocument>>? onDiff = null,
        TextWriter? output = null,
        string? signatureCachePath = null,
        bool verifyHashes = false)
    {
        using (StoreLock.Acquire(storeDir))
            return SyncCore(
                storeDir, corpusDir, workspace, excludes, noDefaultExcludes,
                commit, includeDocuments, onDiff, output, signatureCachePath, verifyHashes);
    }

    private static int SyncCore(
        string storeDir,
        string corpusDir,
        bool workspace,
        IReadOnlyCollection<string> excludes,
        bool noDefaultExcludes,
        bool commit,
        bool includeDocuments,
        Action<IReadOnlyList<string>, IReadOnlyList<SearchDocument>>? onDiff,
        TextWriter? output,
        string? signatureCachePath,
        bool verifyHashes)
    {
        output ??= Console.Out;
        var tokenizer = ReadTokenizer(storeDir, out string analyzer);
        StoreManifest manifest = ReadManifest(storeDir);
        bool useDocuments = includeDocuments || manifest.IncludeDocuments;
        bool useWorkspace = workspace || manifest.Workspace || useDocuments;

        Dictionary<string, Program.FileSignature> cachedSignatures = ReadSignatures(signatureCachePath);
        Program.FileScanDelta? scan = null;
        Func<string, bool>? includeFile = null;
        HashSet<string>? reloadPaths = null;

        if (signatureCachePath is not null)
        {
            scan = Program.ResolveChangedFiles(
                corpusDir,
                excludes,
                !noDefaultExcludes,
                useDocuments,
                cachedSignatures,
                verifyHashes: verifyHashes);
            var changed = scan.ChangedPaths;
            includeFile = path => changed.Contains(path);
            reloadPaths = new HashSet<string>(
                scan.ChangedRelativeIds.Concat(scan.RemovedRelativeIds), StringComparer.Ordinal);
        }

        IReadOnlyList<SearchDocument> documents = includeFile is not null && scan!.ChangedPaths.Count == 0
            ? Array.Empty<SearchDocument>()
            : LoadStoreDocuments(
                corpusDir, useWorkspace, useDocuments, excludes, noDefaultExcludes, includeFile);

        using var store = new SegmentedTextIndex(storeDir, tokenizer);
        var existing = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);

        foreach (SearchDocument document in store.Documents)
            existing[document.Id] = document;

        IReadOnlyDictionary<string, SearchDocument> next = SegmentDiff.MergeNext(
            existing.Values, reloadPaths, documents);
        SegmentDiffResult diff = SegmentDiff.ComputeDiff(existing, next);
        List<string> removedIds = diff.RemovedIds;
        List<SearchDocument> upsertedDocuments = diff.UpsertedDocuments;
        int added = diff.Added;
        int updated = diff.Updated;
        int unchanged = diff.Unchanged;

        // Apply to the live server before committing anything on disk. ApplyChanges is
        // idempotent, so a failure here leaves the store untouched and the next sync retries;
        // a later store failure is absorbed by the same idempotent diff on the next sync.
        onDiff?.Invoke(removedIds, upsertedDocuments);

        foreach (string id in removedIds)
            store.Remove(id);

        foreach (SearchDocument document in upsertedDocuments)
            store.Add(document);

        int changes = added + updated + removedIds.Count;
        int count;

        if (changes > 0 && commit)
        {
            using SegmentedTextIndex committed = store.Commit();
            count = committed.Count;
        }
        else
        {
            count = store.Count;
        }

        if (changes > 0)
        {
            WriteManifest(storeDir, analyzer, count, useWorkspace, useDocuments);
            AppendDelta(storeDir, removedIds, upsertedDocuments.Select(document => document.Id).ToList());
        }

        if (changes > 0 || (signatureCachePath is not null && !File.Exists(signatureCachePath)))
            WriteSignatures(signatureCachePath, scan?.Current);

        if (changes > 0)
            output.WriteLine(
                $"Synced {corpusDir}: {added.ToString("N0", CultureInfo.InvariantCulture)} added, "
            + $"{updated.ToString("N0", CultureInfo.InvariantCulture)} updated, "
            + $"{removedIds.Count.ToString("N0", CultureInfo.InvariantCulture)} removed, "
            + $"{unchanged.ToString("N0", CultureInfo.InvariantCulture)} unchanged; "
            + $"{count.ToString("N0", CultureInfo.InvariantCulture)} document(s) in the store.");
        return 0;
    }

    private const int DeltaWindow = 32;

    /// <summary>Appends this sync's changed ids as a new version in the store's delta log.</summary>
    internal static void AppendDelta(string storeDir, IReadOnlyList<string> removed, IReadOnlyList<string> upserted)
    {
        string path = Path.Combine(storeDir, "delta.json");
        StoreDeltaLog log = ReadDeltaLog(path) ?? new StoreDeltaLog(0, []);
        long nextVersion = log.LastVersion + 1;
        log = log with { LastVersion = nextVersion };
        log.Entries.Add(new StoreDeltaEntry(nextVersion, removed.ToList(), upserted.ToList()));

        if (log.Entries.Count > DeltaWindow)
            log.Entries.RemoveRange(0, log.Entries.Count - DeltaWindow);

        File.WriteAllText(path, JsonSerializer.Serialize(log));
    }

    /// <summary>
    /// Reads all delta entries newer than <paramref name="sinceVersion"/> merged into one change.
    /// Returns false when the log is absent or the requested versions have been pruned.
    /// </summary>
    internal static bool TryReadDeltasSince(
        string storeDir,
        long sinceVersion,
        out List<string> removed,
        out List<string> upserted,
        out long version)
    {
        removed = [];
        upserted = [];
        version = sinceVersion;

        StoreDeltaLog? log = ReadDeltaLog(Path.Combine(storeDir, "delta.json"));

        if (log is null || sinceVersion >= log.LastVersion)
            return false;

        List<StoreDeltaEntry> relevant = log.Entries.Where(entry => entry.Version > sinceVersion).ToList();

        if (relevant.Count == 0 || relevant[0].Version > sinceVersion + 1)
            return false;

        // Apply versions in order: a later removal must win over an earlier upsert.
        var state = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (StoreDeltaEntry entry in relevant.OrderBy(item => item.Version))
        {
            foreach (string id in entry.Removed)
                state[id] = false;

            foreach (string id in entry.Upserted)
                state[id] = true;
        }

        removed = state.Where(item => !item.Value).Select(item => item.Key).ToList();
        upserted = state.Where(item => item.Value).Select(item => item.Key).ToList();
        version = log.LastVersion;
        return true;
    }

    internal static long CurrentDeltaVersion(string storeDir) =>
        ReadDeltaLog(Path.Combine(storeDir, "delta.json"))?.LastVersion ?? 0;

    private static StoreDeltaLog? ReadDeltaLog(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize<StoreDeltaLog>(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return null;
        }
    }

    internal sealed record StoreDeltaEntry(long Version, List<string> Removed, List<string> Upserted);
    internal sealed record StoreDeltaLog(long LastVersion, List<StoreDeltaEntry> Entries);

    private static Dictionary<string, Program.FileSignature> ReadSignatures(string? path)
    {
        if (path is null || !File.Exists(path))
            return new Dictionary<string, Program.FileSignature>(StringComparer.Ordinal);

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, Program.FileSignature>>(File.ReadAllText(path))
                ?? new Dictionary<string, Program.FileSignature>(StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            // A truncated or unreadable cache just triggers one full rescan.
            return new Dictionary<string, Program.FileSignature>(StringComparer.Ordinal);
        }
    }

    private static void WriteSignatures(string? path, IReadOnlyDictionary<string, Program.FileSignature>? current)
    {
        if (path is null || current is null)
            return;

        File.WriteAllText(path, JsonSerializer.Serialize(current));
    }

    private static int WatchCommand(
        string? storeDir,
        string? corpusDir,
        bool workspace,
        bool includeDocuments,
        IReadOnlyCollection<string> excludes,
        bool noDefaultExcludes,
        bool commit)
    {
        if (storeDir is null || corpusDir is null)
        {
            Console.Error.WriteLine("watch requires <store-dir> and --corpus <dir>.");
            return 2;
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;

        try
        {
            Watch(storeDir, corpusDir, workspace, excludes, noDefaultExcludes, commit, cts.Token, includeDocuments);
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    /// <summary>
    /// Watches <paramref name="corpusDir"/> with a debounce and applies an incremental
    /// <see cref="Sync"/> after each burst of file-system events.
    /// </summary>
    internal static void Watch(
        string storeDir,
        string corpusDir,
        bool workspace,
        IReadOnlyCollection<string> excludes,
        bool noDefaultExcludes,
        bool commit,
        CancellationToken cancellationToken,
        bool includeDocuments = false)
    {
        var root = Path.GetFullPath(corpusDir);

        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Corpus directory not found: {root}");

        // Initial sync catches edits made while no watcher was running.
        Sync(storeDir, corpusDir, workspace, excludes, noDefaultExcludes, commit, includeDocuments);

        using var watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        using var signal = new AutoResetEvent(false);
        FileSystemEventHandler onChanged = (_, _) => signal.Set();
        RenamedEventHandler onRenamed = (_, _) => signal.Set();
        ErrorEventHandler onError = (_, eventArgs) =>
            Console.Error.WriteLine($"lexisharp segment watch: {eventArgs.GetException().Message}");

        watcher.Changed += onChanged;
        watcher.Created += onChanged;
        watcher.Deleted += onChanged;
        watcher.Renamed += onRenamed;
        watcher.Error += onError;
        watcher.EnableRaisingEvents = true;

        Console.WriteLine($"Watching {root} -> {Path.GetFullPath(storeDir)} (Ctrl+C to stop)");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!signal.WaitOne(500))
                    continue;

                // Coalesce the burst of events a save produces (write, rename, temp file).
                while (!cancellationToken.IsCancellationRequested && signal.WaitOne(300))
                {
                }

                if (cancellationToken.IsCancellationRequested)
                    break;

                try
                {
                    Sync(storeDir, corpusDir, workspace, excludes, noDefaultExcludes, commit, includeDocuments);
                }
                catch (Exception exception) when (
                    exception is IOException
                        or InvalidDataException
                        or ArgumentException
                        or UnauthorizedAccessException
                        or JsonException)
                {
                    Console.Error.WriteLine($"lexisharp segment watch: sync failed: {exception.Message}");
                }
            }
        }
        finally
        {
            watcher.EnableRaisingEvents = false;
        }
    }

    /// <summary>
    /// The tokenizer the store was built with, from the manifest beside its segments.
    /// </summary>
    /// <exception cref="FileNotFoundException">The directory is not a store.</exception>
    /// <exception cref="FormatException">The manifest is missing or malformed.</exception>
    private static ITokenizer ReadTokenizer(string storeDir, out string analyzer)
    {
        string path = ManifestPath(storeDir);
        LexiSharp.PathSafety.ThrowIfUnsafe(storeDir, nameof(storeDir));
        LexiSharp.PathSafety.ThrowIfUnsafe(path, nameof(path));

        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"Not a store: {path} was not found. Run 'lexisharp segment build' first.", path);
        }

        var manifest = JsonSerializer.Deserialize<StoreManifest>(File.ReadAllText(path))
            ?? throw new FormatException($"Malformed store manifest: {path}");

        analyzer = manifest.Analyzer;

        return BuildTokenizer(analyzer);
    }
}
