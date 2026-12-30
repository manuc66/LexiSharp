using System.Globalization;
using LexiSharp.Core;
using LexiSharp.Sources;

namespace LexiSharp.Cli;

/// <summary>
/// Pure workspace metadata decisions: language classification, test-path detection, source line
/// lookup and stamping <c>path</c>/<c>language</c>/<c>is_test</c>/<c>line_start</c>/<c>line_end</c>
/// on file documents and chunks.
/// </summary>
internal static class WorkspaceMetadata
{
    /// <summary>Stamps workspace metadata on flattened document chunks that carry no source text.</summary>
    internal static IReadOnlyList<SearchDocument> WithDocumentMetadata(IReadOnlyList<SearchDocument> documents)
    {
        if (documents.Count == 0)
            return documents;

        var result = new List<SearchDocument>(documents.Count);

        foreach (SearchDocument document in documents)
        {
            string path = document.Fields is { } sourceFields && sourceFields.TryGetValue("path", out string? value)
                ? value
                : document.Id.Split('#')[0];
            var fields = document.Fields is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(document.Fields, StringComparer.Ordinal);

            fields["path"] = path;
            fields["filename"] = FileName(path);
            fields["extension"] = Extension(path);
            fields["language"] = Language(path);
            fields["is_test"] = IsTestPath(path) ? "true" : "false";
            result.Add(document with { Fields = fields });
        }

        return result;
    }

    /// <summary>
    /// Stamps workspace metadata on each chunk/document: <c>path</c>, <c>filename</c>, <c>language</c>,
    /// <c>is_test</c>, <c>line_start</c> and <c>line_end</c> (1-based source lines), on top of the
    /// chunk provenance fields. These are ordinary filterable/facetable fields.
    /// </summary>
    internal static IReadOnlyList<SearchDocument> WithWorkspaceMetadata(
        LoadedDocument source,
        IReadOnlyList<SearchDocument> documents)
    {
        string language = Language(source.Id);
        string isTest = IsTestPath(source.Id) ? "true" : "false";
        string fileName = FileName(source.Id);
        var result = new List<SearchDocument>(documents.Count);

        foreach (SearchDocument document in documents)
        {
            var fields = document.Fields is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(document.Fields, StringComparer.Ordinal);

            fields["path"] = source.Id;
            fields["filename"] = fileName;
            fields["extension"] = Extension(source.Id);
            fields["language"] = language;
            fields["is_test"] = isTest;

            int start = 0;
            int length = source.Text.Length;

            if (fields.TryGetValue(TextChunk.ChunkStartField, out string? startText)
                && fields.TryGetValue(TextChunk.ChunkLengthField, out string? lengthText)
                && int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedStart)
                && int.TryParse(lengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLength)
                && parsedStart >= 0)
            {
                start = Math.Min(parsedStart, source.Text.Length);
                length = Math.Max(0, parsedLength);
            }

            int lastOffset = length > 0
                ? Math.Min(source.Text.Length - 1, start + length - 1)
                : start;
            fields["line_start"] = LineNumberAt(source.Text, start).ToString(CultureInfo.InvariantCulture);
            fields["line_end"] = LineNumberAt(source.Text, lastOffset).ToString(CultureInfo.InvariantCulture);

            result.Add(document with { Fields = fields });
        }

        return result;
    }

    /// <summary>1-based line number containing <paramref name="offset"/> in <paramref name="text"/>.</summary>
    internal static int LineNumberAt(string text, int offset)
    {
        if (offset <= 0)
            return 1;

        offset = Math.Min(offset, text.Length);
        int line = 1;

        for (int i = 0; i < offset; i++)
        {
            if (text[i] == '\n')
                line++;
        }

        return line;
    }

    /// <summary>File name component of a workspace path, handling both slash styles.</summary>
    internal static string FileName(string path)
    {
        int slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        return slash >= 0 ? path[(slash + 1)..] : path;
    }

    /// <summary>Lowercased file extension without the leading dot, or empty when none.</summary>
    internal static string Extension(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Length > 1 ? extension[1..].ToLowerInvariant() : string.Empty;
    }

    /// <summary>Coarse language label derived from the file extension.</summary>
    internal static string Language(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();

        return extension switch
        {
            ".cs" => "csharp",
            ".csproj" or ".props" or ".targets" or ".sln" or ".slnx" or ".xml" => "xml",
            ".json" or ".jsonc" => "json",
            ".yml" or ".yaml" => "yaml",
            ".ts" or ".tsx" => "typescript",
            ".js" or ".jsx" or ".mjs" or ".cjs" => "javascript",
            ".py" => "python",
            ".md" or ".markdown" or ".mdx" => "markdown",
            ".txt" => "text",
            ".sh" => "shell",
            ".ps1" => "powershell",
            ".sql" => "sql",
            ".html" => "html",
            ".css" => "css",
            ".razor" or ".cshtml" => "razor",
            ".toml" => "toml",
            _ => extension.TrimStart('.') is { Length: > 0 } name ? name : "text",
        };
    }

    /// <summary>Whether a path looks like test code by directory or file name.</summary>
    internal static bool IsTestPath(string path)
    {
        string normalized = path.Replace('\\', '/').ToLowerInvariant();

        foreach (string segment in normalized.Split('/'))
        {
            if (segment is "test" or "tests" or "__tests__" or "spec" or "specs" or "testdata"
                || segment.EndsWith(".tests", StringComparison.Ordinal))
                return true;
        }

        string fileName = Path.GetFileName(normalized);

        return fileName.EndsWith("test.cs", StringComparison.Ordinal)
            || fileName.EndsWith("tests.cs", StringComparison.Ordinal)
            || fileName.EndsWith(".test.ts", StringComparison.Ordinal)
            || fileName.EndsWith(".spec.ts", StringComparison.Ordinal)
            || fileName.EndsWith(".test.tsx", StringComparison.Ordinal)
            || fileName.EndsWith(".spec.tsx", StringComparison.Ordinal)
            || fileName.EndsWith(".test.js", StringComparison.Ordinal)
            || fileName.EndsWith(".spec.js", StringComparison.Ordinal)
            || fileName.EndsWith(".test.jsx", StringComparison.Ordinal)
            || fileName.EndsWith(".spec.jsx", StringComparison.Ordinal)
            || fileName.StartsWith("test_", StringComparison.Ordinal)
            || fileName.EndsWith("_test.py", StringComparison.Ordinal);
    }
}
