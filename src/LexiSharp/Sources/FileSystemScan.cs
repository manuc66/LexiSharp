namespace LexiSharp.Sources;

/// <summary>
/// Shared helpers to enumerate files for the text loaders: extension filtering, hidden-path
/// skipping and forward-slash normalized relative ids.
/// </summary>
internal static class FileSystemScan
{
    /// <summary>
    /// Enumerates the files under <paramref name="root"/> whose extension is listed in
    /// <paramref name="extensions"/> (ordinal, case-insensitive), in deterministic order.
    /// Hidden files and files under a hidden directory are skipped, as are files under a
    /// directory named in <paramref name="excludedDirectories"/> (for example build output
    /// directories such as <c>bin</c>, <c>obj</c> or <c>node_modules</c>).
    /// </summary>
    /// <remarks>
    /// The order is ordinal-sorted, and it has to be. <see cref="Directory.EnumerateFiles(string, string,
    /// SearchOption)"/> yields entries in raw <c>readdir</c> order, which is a property of the
    /// filesystem rather than of the tree: an ext4 directory with <c>dir_index</c> returns hashed
    /// names, and the same checkout enumerates differently on a developer machine and on a CI
    /// runner. Document insertion order is observable, because ranking breaks score ties on
    /// enumeration order, so an unsorted walk made result order environment-dependent.
    /// </remarks>
    public static IEnumerable<string> Enumerate(
        string root,
        IReadOnlyList<string> extensions,
        bool recursive,
        IReadOnlyCollection<string>? excludedDirectories = null,
        IReadOnlyCollection<string>? excludedPatterns = null,
        Func<string, bool>? includeFile = null)
    {
        PathSafety.ThrowIfUnsafe(root, nameof(root));

        var wanted = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
        var excluded = excludedDirectories is { Count: > 0 }
            ? new HashSet<string>(excludedDirectories, StringComparer.OrdinalIgnoreCase)
            : null;
        IgnoreRules? ignore = IgnoreRules.Create(excludedPatterns);
        var matches = new List<string>();

        void Visit(string directory)
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                string relative = RelativeId(root, file);

                if (!wanted.Contains(Path.GetExtension(file)))
                    continue;

                if (!SourceScanFilters.IsVisible(relative))
                    continue;

                if (SourceScanFilters.IsExcluded(Path.GetDirectoryName(relative) ?? string.Empty, excluded))
                    continue;

                if (ignore is not null && ignore.IsIgnored(relative, isDirectory: false))
                    continue;

                if (includeFile is not null && !includeFile(file))
                    continue;

                matches.Add(file);
            }

            if (!recursive)
                return;

            foreach (string child in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
            {
                string relative = RelativeId(root, child);

                if (!SourceScanFilters.IsVisible(relative))
                    continue;

                if (SourceScanFilters.IsExcluded(relative, excluded))
                    continue;

                if (ignore is not null && ignore.IsIgnored(relative, isDirectory: true))
                    continue;

                Visit(child);
            }
        }

        Visit(root);

        // Collected before yielding: a total order cannot be produced by streaming an unordered
        // sequence, and the alternative -- letting callers sort -- pushes the requirement onto
        // every one of them.
        matches.Sort(StringComparer.Ordinal);

        return matches;
    }

    /// <summary>The file path relative to <paramref name="root"/>, with forward-slash separators.</summary>
    public static string RelativeId(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file);

        if (Path.DirectorySeparatorChar == '/')
            return relative;

        return relative.Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');
    }
}