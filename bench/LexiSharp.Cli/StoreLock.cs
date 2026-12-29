namespace LexiSharp.Cli;

/// <summary>
/// Cross-process, re-entrant lock on a persistent store's <c>watch.lock</c> file.
/// </summary>
/// <remarks>
/// Serializes Build, Sync, delta consumption and vector-cache writes so two MCP servers or an
/// external <c>segment watch</c> operating on the same store cannot interleave partial updates.
/// Re-entrancy is tracked per thread by <see cref="StoreLockDepths"/>; callers hold the lock only
/// inside synchronous store operations and must not await while holding it.
/// </remarks>
internal sealed class StoreLock : IDisposable
{
    [ThreadStatic]
    private static Dictionary<string, int>? _depths;

    private readonly string _path;
    private readonly FileStream? _stream;
    private readonly bool _reentrant;

    private StoreLock(string path, FileStream? stream, bool reentrant)
    {
        _path = path;
        _stream = stream;
        _reentrant = reentrant;
    }

    internal static StoreLock Acquire(string storeDir)
    {
        Directory.CreateDirectory(storeDir);
        string path = Path.GetFullPath(Path.Combine(storeDir, "watch.lock"));

        var depths = new Dictionary<string, int>(_depths ?? new Dictionary<string, int>(StringComparer.Ordinal), StringComparer.Ordinal);
        bool reentrant = StoreLockDepths.TryEnter(depths, path);
        _depths = depths;

        if (reentrant)
            return new StoreLock(path, null, reentrant: true);

        FileStream? stream = null;

        for (int attempt = 0; attempt < 150; attempt++)
        {
            try
            {
                stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return new StoreLock(path, stream, reentrant: false);
            }
            catch (IOException) when (attempt < 149)
            {
                Thread.Sleep(100);
            }
        }

        var rollback = new Dictionary<string, int>(_depths!, StringComparer.Ordinal);
        StoreLockDepths.Leave(rollback, path, reentrant: false);
        _depths = rollback;
        throw new IOException($"Could not acquire store lock '{path}': another process is using the store.");
    }

    public void Dispose()
    {
        var depths = new Dictionary<string, int>(_depths ?? new Dictionary<string, int>(StringComparer.Ordinal), StringComparer.Ordinal);
        StoreLockDepths.Leave(depths, _path, _reentrant);
        _depths = depths;
        _stream?.Dispose();
    }
}
