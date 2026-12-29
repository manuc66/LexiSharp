namespace LexiSharp.Sources;

/// <summary>
/// Pure path filtering decisions for source scanning: hidden-component detection and normalized
/// directory exclusion by bare name or relative path prefix.
/// </summary>
internal static class SourceScanFilters
{
    /// <summary>
    /// Whether any directory component of <paramref name="relativeDirectory"/> is excluded. An
    /// entry without a separator matches a directory name anywhere in the tree; an entry with one
    /// (for example <c>bench/data</c>) matches that relative directory prefix only.
    /// </summary>
    public static bool IsExcluded(string relativeDirectory, HashSet<string>? excluded)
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
            }
            else
            {
                foreach (var part in relativeDirectory.Split('/'))
                {
                    if (string.Equals(part, entry, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether no path component starts with a dot.</summary>
    public static bool IsVisible(string relative)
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
}
