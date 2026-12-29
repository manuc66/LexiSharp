namespace LexiSharp.Cli;

/// <summary>
/// Pure re-entrancy counter for <see cref="StoreLock"/>, separated from file I/O so nesting and
/// release invariants can be property-tested without touching the filesystem.
/// </summary>
internal static class StoreLockDepths
{
    internal static bool TryEnter(Dictionary<string, int> depths, string path)
    {
        if (depths.TryGetValue(path, out int depth) && depth > 0)
        {
            depths[path] = depth + 1;
            return true;
        }

        depths[path] = 1;
        return false;
    }

    internal static void Leave(Dictionary<string, int> depths, string path, bool reentrant)
    {
        if (reentrant
            && depths.TryGetValue(path, out int depth)
            && depth > 1)
        {
            depths[path] = depth - 1;
            return;
        }

        depths.Remove(path);
    }

    internal static int Depth(Dictionary<string, int> depths, string path) =>
        depths.TryGetValue(path, out int depth) ? depth : 0;
}
