namespace LexiSharp.Cli;

/// <summary>Pure configuration for the filesystem watcher used by <see cref="McpCorpusReloader"/>.</summary>
internal sealed record WatchSetup(
    string WatchPath,
    string Filter,
    bool IncludeSubdirectories,
    NotifyFilters Filters,
    int BufferSize)
{
    internal static WatchSetup ForStore(string manifestPath) => new(
        System.IO.Path.GetDirectoryName(manifestPath)!,
        System.IO.Path.GetFileName(manifestPath),
        IncludeSubdirectories: false,
        NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        64 * 1024);

    internal static WatchSetup ForDirectory(string corpusDir) => new(
        corpusDir,
        "*",
        IncludeSubdirectories: true,
        NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
        64 * 1024);

    internal FileSystemWatcher CreateWatcher()
    {
        var watcher = new FileSystemWatcher(WatchPath, Filter);
        watcher.IncludeSubdirectories = IncludeSubdirectories;
        watcher.NotifyFilter = Filters;
        watcher.InternalBufferSize = BufferSize;
        return watcher;
    }
}

/// <summary>Pure path filter that keeps store-internal writes from re-triggering a corpus watch.</summary>
internal static class WatchFilters
{
    internal static bool ShouldIgnore(string watchPath, string? ignoredDirectory, string path)
    {
        if (ignoredDirectory is null)
            return false;

        string relative = Path.GetRelativePath(watchPath, path).Replace('\\', '/');

        return relative.Equals(ignoredDirectory, StringComparison.Ordinal)
            || relative.StartsWith(ignoredDirectory + "/", StringComparison.Ordinal);
    }
}

/// <summary>OS boundary for the watch loop, so subscriptions and error propagation are testable.</summary>
internal interface IStoreWatcher : IDisposable
{
    event FileSystemEventHandler? Changed;
    event FileSystemEventHandler? Created;
    event FileSystemEventHandler? Deleted;
    event RenamedEventHandler? Renamed;
    event ErrorEventHandler? Error;
    bool EnableRaisingEvents { get; set; }
}

internal sealed class FileSystemWatcherAdapter(WatchSetup setup) : IStoreWatcher
{
    private readonly FileSystemWatcher _watcher = setup.CreateWatcher();

    public event FileSystemEventHandler? Changed
    {
        add => _watcher.Changed += value;
        remove => _watcher.Changed -= value;
    }

    public event FileSystemEventHandler? Created
    {
        add => _watcher.Created += value;
        remove => _watcher.Created -= value;
    }

    public event FileSystemEventHandler? Deleted
    {
        add => _watcher.Deleted += value;
        remove => _watcher.Deleted -= value;
    }

    public event RenamedEventHandler? Renamed
    {
        add => _watcher.Renamed += value;
        remove => _watcher.Renamed -= value;
    }

    public event ErrorEventHandler? Error
    {
        add => _watcher.Error += value;
        remove => _watcher.Error -= value;
    }

    public bool EnableRaisingEvents
    {
        get => _watcher.EnableRaisingEvents;
        set => _watcher.EnableRaisingEvents = value;
    }

    public void Dispose() => _watcher.Dispose();
}
