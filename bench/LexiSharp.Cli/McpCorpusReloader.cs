using System.Text.Json;
using LexiSharp.Core;
using LexiSharp.Indexing;

namespace LexiSharp.Cli;

/// <summary>
/// Watches a corpus directory or a persistent segment store and applies incremental diffs to a
/// live <see cref="McpServer"/> after each debounced change.
/// </summary>
/// <remarks>
/// Diagnostics go to stderr only: stdout stays strictly reserved for MCP protocol frames. All
/// store reads and writes happen under <see cref="StoreLock"/>, and each server tracks the delta
/// versions it has applied, so several MCP servers and an external <c>segment watch</c> can share
/// one store without losing or duplicating changes.
/// </remarks>
internal sealed class McpCorpusReloader : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan DirectoryFallbackScan = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FullHashVerification = TimeSpan.FromMinutes(1);

    private readonly bool _isStore;
    private readonly string _storeDir;
    private readonly string? _ignoredDirectory;
    private readonly string _manifestPath;
    private readonly Func<int> _sync;
    private readonly Action? _onSync;
    private readonly IStoreWatcher _watcher;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;
    private volatile bool _dirty;
    private readonly VerificationState _state;
    private long _lastAppliedVersion;
    private string? _lastManifest;

    private sealed class VerificationState
    {
        public volatile bool VerifyHashes;
    }

    private McpCorpusReloader(
        bool isStore,
        string watchPath,
        string storeDir,
        string? ignoredDirectory,
        VerificationState state,
        IStoreWatcher watcher,
        Func<int> sync,
        Action? onSync)
    {
        _isStore = isStore;
        _storeDir = storeDir;
        _ignoredDirectory = ignoredDirectory;
        _manifestPath = Path.Combine(storeDir, "store.json");
        _state = state;
        _watcher = watcher;
        _sync = sync;
        _onSync = onSync;
        _lastAppliedVersion = SegmentCommands.CurrentDeltaVersion(storeDir);
        _lastManifest = isStore ? TryReadManifest() : null;

        bool ShouldIgnore(string path) => WatchFilters.ShouldIgnore(watchPath, _ignoredDirectory, path);

        FileSystemEventHandler onChanged = (_, args) =>
        {
            if (!ShouldIgnore(args.FullPath))
                _dirty = true;
        };
        RenamedEventHandler onRenamed = (_, args) =>
        {
            if (!ShouldIgnore(args.FullPath))
                _dirty = true;
        };
        ErrorEventHandler onError = (_, args) =>
        {
            // A buffer overflow drops events; force a signature scan to catch up.
            _dirty = true;
            Console.Error.WriteLine($"lexisharp mcp: watch error: {args.GetException().Message}");
        };

        _watcher.Changed += onChanged;
        _watcher.Created += onChanged;
        _watcher.Deleted += onChanged;
        _watcher.Renamed += onRenamed;
        _watcher.Error += onError;
        _watcher.EnableRaisingEvents = true;

        _worker = Task.Run(LoopAsync);
    }

    /// <summary>Watches a persistent store for changes made by <c>segment sync</c> or <c>segment watch</c>.</summary>
    internal static McpCorpusReloader ForStore(
        string storeDir,
        McpServer server,
        Action? onSync = null,
        Func<WatchSetup, IStoreWatcher>? watcherFactory = null)
    {
        long lastApplied = SegmentCommands.CurrentDeltaVersion(storeDir);
        WatchSetup setup = WatchSetup.ForStore(Path.Combine(storeDir, "store.json"));
        IStoreWatcher watcher = watcherFactory is null
            ? new FileSystemWatcherAdapter(setup)
            : watcherFactory(setup);

        return new McpCorpusReloader(
            isStore: true,
            watchPath: storeDir,
            storeDir: storeDir,
            ignoredDirectory: null,
            new VerificationState(),
            watcher,
            onSync: onSync,
            sync: () => ApplyNewDeltas(storeDir, server, ref lastApplied, onSync));
    }

    /// <summary>
    /// Watches a corpus folder and keeps a persistent segment store in sync, applying only the
    /// changed documents to the live server.
    /// </summary>
    internal static McpCorpusReloader ForDirectory(
        string corpusDir,
        string storeDir,
        McpServer server,
        IReadOnlyCollection<string> excludes,
        bool noDefaultExcludes,
        bool includeDocuments,
        Action? onSync = null,
        Func<WatchSetup, IStoreWatcher>? watcherFactory = null)
    {
        var state = new VerificationState();
        long lastApplied = SegmentCommands.CurrentDeltaVersion(storeDir);
        WatchSetup setup = WatchSetup.ForDirectory(corpusDir);
        IStoreWatcher watcher = watcherFactory is null
            ? new FileSystemWatcherAdapter(setup)
            : watcherFactory(setup);

        return new McpCorpusReloader(
            isStore: false,
            watchPath: corpusDir,
            storeDir: storeDir,
            ignoredDirectory: Path.GetRelativePath(Path.GetFullPath(corpusDir), Path.GetFullPath(storeDir)).Replace('\\', '/'),
            state,
            watcher,
            onSync: onSync,
            sync: () =>
            {
                int syncChanges = 0;

                try
                {
                    SegmentCommands.Sync(
                        storeDir,
                        corpusDir,
                        workspace: true,
                        excludes: excludes,
                        noDefaultExcludes: noDefaultExcludes,
                        includeDocuments: includeDocuments,
                        onDiff: (removed, upserted) => syncChanges = removed.Count + upserted.Count,
                        output: Console.Error,
                        signatureCachePath: Path.Combine(storeDir, "files.json"),
                        verifyHashes: state.VerifyHashes);
                }
                catch (Exception exception) when (
                    exception is IOException
                        or InvalidDataException
                        or ArgumentException
                        or UnauthorizedAccessException
                        or JsonException)
                {
                    // Another MCP may already have synced the store; consume its deltas before
                    // deciding this was a real failure.
                    int applied = ApplyNewDeltas(storeDir, server, ref lastApplied, onSync);
                    state.VerifyHashes = false;
                    if (applied > 0)
                        return applied;

                    throw;
                }

                state.VerifyHashes = false;
                return Math.Max(syncChanges, ApplyNewDeltas(storeDir, server, ref lastApplied, onSync));
            });
    }

    private static int ApplyNewDeltas(
        string storeDir,
        McpServer server,
        ref long lastAppliedVersion,
        Action? onSync)
    {
        using (StoreLock.Acquire(storeDir))
        {
            if (SegmentCommands.CurrentDeltaVersion(storeDir) == lastAppliedVersion)
                return 0;

            if (!SegmentCommands.TryReadDeltasSince(
                    storeDir, lastAppliedVersion,
                    out List<string> removed, out List<string> upserted,
                    out long version))
            {
                // No new delta, or the version window was pruned: compare against the store.
                if (!SegmentCommands.TryReadStore(storeDir, out _, out _, out IReadOnlyList<SearchDocument> documents))
                    throw new IOException($"Store manifest unreadable: {Path.Combine(storeDir, "store.json")}");

                McpCorpusChange change = Diff(server.ServedStoreDocuments(), documents);
                int applied = change.RemovedIds.Count + change.UpsertedDocuments.Count;

                if (applied > 0)
                {
                    server.ApplyChanges(change);
                    lastAppliedVersion = SegmentCommands.CurrentDeltaVersion(storeDir);
                    onSync?.Invoke();
                }

                return applied;
            }

            var resolved = new List<SearchDocument>(upserted.Count);

            using (var reader = SegmentedTextIndex.OpenReader(storeDir))
            {
                foreach (string id in upserted)
                    if (reader.TryGetDocument(id, out SearchDocument? document))
                        resolved.Add(document);
            }

            server.ApplyChanges(new McpCorpusChange(removed, resolved));
            lastAppliedVersion = version;
            onSync?.Invoke();
            return removed.Count + resolved.Count;
        }
    }

    /// <summary>Test seam: watches a directory with a caller-supplied watcher and sync callback.</summary>
    internal static McpCorpusReloader ForTest(
        string watchPath,
        string storeDir,
        string? ignoredDirectory,
        Func<int> sync,
        Func<WatchSetup, IStoreWatcher>? watcherFactory = null)
    {
        WatchSetup setup = WatchSetup.ForDirectory(watchPath);
        IStoreWatcher watcher = watcherFactory is null
            ? new FileSystemWatcherAdapter(setup)
            : watcherFactory(setup);

        return new(
            isStore: false,
            watchPath: watchPath,
            storeDir: storeDir,
            ignoredDirectory: ignoredDirectory,
            new VerificationState(),
            watcher,
            onSync: null,
            sync: sync);
    }

    internal static McpCorpusChange Diff(
        IReadOnlyList<SearchDocument> served,
        IReadOnlyList<SearchDocument> next)
    {
        var current = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);

        foreach (SearchDocument document in served)
            current[document.Id] = document;

        var removed = new List<string>();
        var upserted = new List<SearchDocument>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (SearchDocument document in next)
        {
            seen.Add(document.Id);

            if (!current.TryGetValue(document.Id, out SearchDocument? previous)
                || !SegmentDiff.DocumentsEqual(previous, document))
                upserted.Add(document);
        }

        foreach (string id in current.Keys)
            if (!seen.Contains(id))
                removed.Add(id);

        return new McpCorpusChange(removed, upserted);
    }

    private async Task LoopAsync()
    {
        CancellationToken token = _cts.Token;
        DateTime now = DateTime.UtcNow;
        var state = new WatchScheduleState(
            Dirty: false,
            ManifestChanged: false,
            NextFallback: now + DirectoryFallbackScan,
            NextHashVerification: now + FullHashVerification,
            CoalesceDeadline: null);

        while (!token.IsCancellationRequested)
        {
            bool dirty = _dirty;
            _dirty = false;
            bool manifestChanged = false;

            if (_isStore)
            {
                string? manifest = TryReadManifest();
                manifestChanged = manifest is not null
                    && !string.Equals(manifest, _lastManifest, StringComparison.Ordinal);
            }

            now = DateTime.UtcNow;
            WatchTick tick = WatchScheduler.Tick(
                state with { Dirty = dirty, ManifestChanged = manifestChanged },
                now,
                _isStore,
                PollInterval,
                Debounce,
                DirectoryFallbackScan,
                FullHashVerification);
            state = tick.NextState;

            if (tick.Delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(tick.Delay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            if (tick.Decision != WatchDecision.Sync)
                continue;

            string? currentManifest = _isStore ? TryReadManifest() : null;

            if (_isStore && currentManifest is null)
                continue;

            try
            {
                _state.VerifyHashes = tick.VerifyHashes;
                int changes = _sync();

                if (_isStore)
                    _lastManifest = currentManifest;

                if (changes > 0)
                    Console.Error.WriteLine($"lexisharp mcp: corpus changed, applied {changes} document change(s)");
            }
            catch (Exception exception) when (
                exception is IOException
                    or InvalidDataException
                    or ArgumentException
                    or UnauthorizedAccessException
                    or NotSupportedException
                    or JsonException)
            {
                Console.Error.WriteLine($"lexisharp mcp: sync failed: {exception.Message}");
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"lexisharp mcp: unexpected sync error: {exception.Message}");
            }
        }
    }

    private string? TryReadManifest()
    {
        try
        {
            return File.Exists(_manifestPath) ? File.ReadAllText(_manifestPath) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();

        try
        {
            _worker.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }

        _cts.Dispose();
    }
}
