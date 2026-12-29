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

                if (!IsVisible(relative))
                    continue;

                if (IsExcluded(Path.GetDirectoryName(relative) ?? string.Empty, excluded))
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

                if (!IsVisible(relative))
                    continue;

                if (IsExcluded(relative, excluded))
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

    /// <summary>
    /// Whether any directory component of <paramref name="relativeDirectory"/> is excluded. An
    /// entry without a separator matches a directory name anywhere in the tree; an entry with one
    /// (for example <c>bench/data</c>) matches that relative directory prefix only.
    /// </summary>
    private static bool IsExcluded(string relativeDirectory, HashSet<string>? excluded)
    {
        if (excluded is null || relativeDirectory.Length == 0)
            return false;

        relativeDirectory = relativeDirectory
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');

        foreach (string entry in excluded)
        {
            if (entry.Contains('/') || entry.Contains('\\'))
            {
                string normalized = entry.Replace('\\', '/').Trim('/');

                if (normalized.Length > 0
                    && (string.Equals(relativeDirectory, normalized, StringComparison.OrdinalIgnoreCase)
                        || relativeDirectory.StartsWith(normalized + "/", StringComparison.OrdinalIgnoreCase)))
                    return true;

                continue;
            }

            foreach (var part in relativeDirectory.Split('/'))
            {
                if (string.Equals(part, entry, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Whether no path component starts with a dot.</summary>
    private static bool IsVisible(string relative)
    {
        // Spelled out as a collection so the call cannot silently change meaning. Written in
        // expanded-params form -- Split(a, b) -- it binds to a two-separator split only because
        // neither Split(char, int) nor Split(char, StringSplitOptions) accepts a second char, which
        // is a coincidence of the overload set rather than something the call states. The result is
        // unchanged: on Unix the two constants are the same character, so nothing here is
        // observable on the host these tests run on -- it is the Windows path that has two.
        foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar])) // NOSONAR:S3878
        {
            if (part.Length > 0 && part[0] == '.')
                return false;
        }

        return true;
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