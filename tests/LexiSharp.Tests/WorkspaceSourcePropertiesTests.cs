using System.Globalization;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Cli;
using LexiSharp.Core;
using LexiSharp.Sources;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Properties for the pure decisions behind workspace indexing and MCP context: chunk collapse,
/// metadata stamping, test-file boost, source collapsing and dual-level passage selection.
/// </summary>
public class WorkspaceSourcePropertiesTests
{
    private static readonly string[] Sources = ["a.md", "dir/b.cs", "notes/c.md", "tests/T.cs"];
    private static readonly string[] TextPieces = ["alpha\n", "beta\n", "", "gamma delta\n", "line1\nline2\n"];
    private static readonly string[] PathExtensions =
        ["", ".cs", ".CS", ".csproj", ".xml", ".json", ".jsonc", ".yml", ".yaml", ".ts", ".tsx",
         ".js", ".jsx", ".mjs", ".cjs", ".py", ".md", ".markdown", ".mdx", ".txt", ".sh", ".ps1",
         ".sql", ".html", ".css", ".razor", ".cshtml", ".toml", ".foo", "."];

    private static Gen<string> Text() =>
        from length in Gen.Choose(0, 16)
        from chars in Gen.Elements(new[] { 'a', 'b', '\n', '\r', ' ' }).ArrayOf(length)
        select new string(chars);

    private static Gen<bool> Bool() =>
        from value in Gen.Choose(0, 1)
        select value == 1;

    // ---- WorkspaceChunkCollapse --------------------------------------------------------------

    private sealed record ChunkSpec(
        string IdSource,
        string? FieldSource,
        int? Start,
        string Text,
        bool IncludeLocation,
        string? Category,
        string? TextField);

    private static Gen<ChunkSpec> ChunkSpecGen() =>
        from idSource in Gen.Elements(Sources)
        from fieldMode in Gen.Choose(0, 3)
        from aliasIndex in Gen.Choose(0, Sources.Length - 1)
        from startMode in Gen.Choose(0, 3)
        from startValue in Gen.Choose(0, 30)
        from text in Gen.Elements(TextPieces)
        from includeLocation in Bool()
        from category in Gen.Elements(new string?[] { null, "cat-a", "cat-b" })
        from textField in Gen.Elements(new string?[] { null, "title-a", "title-b" })
        select new ChunkSpec(
            idSource,
            fieldMode switch
            {
                0 => null,
                1 => string.Empty,
                2 => idSource,
                _ => Sources[aliasIndex],
            },
            startMode switch
            {
                0 => null,
                1 => -1,
                2 => startValue,
                _ => int.MaxValue,
            },
            text,
            includeLocation,
            category,
            textField);

    private static Gen<(List<SearchDocument> Chunks, int[] Keys)> ChunkList()
    {
        return from count in Gen.Choose(0, 8)
               from specs in Gen.ArrayOf(ChunkSpecGen(), count)
               from keys in Gen.ArrayOf(Gen.Choose(0, 1_000_000), count)
               select (BuildChunks(specs), keys);
    }

    private static List<SearchDocument> BuildChunks(ChunkSpec[] specs)
    {
        var chunks = new List<SearchDocument>(specs.Length);
        string[] locationKeys = ["page", "sheet", "range", "slide", "heading"];

        for (int i = 0; i < specs.Length; i++)
        {
            ChunkSpec spec = specs[i];
            var fields = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TextChunk.ChunkIndexField] = i.ToString(CultureInfo.InvariantCulture),
                ["custom"] = "v" + i.ToString(CultureInfo.InvariantCulture),
            };

            if (spec.FieldSource is not null)
                fields[TextChunk.SourceField] = spec.FieldSource;

            if (spec.Start is int start)
                fields[TextChunk.ChunkStartField] = start.ToString(CultureInfo.InvariantCulture);
            else if (spec.Start is null)
                fields[TextChunk.ChunkStartField] = "bad";

            if (spec.IncludeLocation)
            {
                fields[locationKeys[i % locationKeys.Length]] = "loc";
                fields[TextChunk.ChunkLengthField] = spec.Text.Length.ToString(CultureInfo.InvariantCulture);
            }

            chunks.Add(new SearchDocument(
                $"{spec.IdSource}#{i}",
                spec.Text,
                fields,
                spec.Category,
                spec.TextField is null
                    ? null
                    : new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = spec.TextField }));
        }

        return chunks;
    }

    private static string EffectiveSource(SearchDocument chunk) =>
        chunk.Fields is { } fields
        && fields.TryGetValue(TextChunk.SourceField, out string? value)
        && !string.IsNullOrEmpty(value)
            ? value
            : chunk.Id.Split('#')[0];

    private static int EffectiveStart(SearchDocument chunk) =>
        chunk.Fields is { } fields
        && fields.TryGetValue(TextChunk.ChunkStartField, out string? startText)
        && int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int start)
        && start >= 0
            ? start
            : int.MaxValue;

    private static List<SearchDocument> ReferenceCollapse(IReadOnlyList<SearchDocument> chunks)
    {
        var groups = new Dictionary<string, List<SearchDocument>>(StringComparer.Ordinal);

        foreach (SearchDocument chunk in chunks)
        {
            string source = EffectiveSource(chunk);

            if (!groups.TryGetValue(source, out List<SearchDocument>? list))
            {
                list = [];
                groups[source] = list;
            }

            list.Add(chunk);
        }

        var files = new List<SearchDocument>();

        foreach ((string source, List<SearchDocument> sourceChunks) in groups)
        {
            var sorted = sourceChunks
                .OrderBy(EffectiveStart)
                .ThenBy(chunk => chunk.Id, StringComparer.Ordinal)
                .ToList();
            string text = string.Concat(sorted.Select(chunk => chunk.Text));
            var fields = new Dictionary<string, string>(sorted[0].Fields!, StringComparer.Ordinal);
            fields.Remove(TextChunk.ChunkIndexField);
            fields.Remove(TextChunk.ChunkStartField);
            fields.Remove(TextChunk.ChunkLengthField);
            fields.Remove("page");
            fields.Remove("sheet");
            fields.Remove("range");
            fields.Remove("slide");
            fields.Remove("heading");
            fields["path"] = source;
            fields["filename"] = source[(Math.Max(source.LastIndexOf('/'), source.LastIndexOf('\\')) + 1)..];
            string extension = Path.GetExtension(source);
            fields["extension"] = extension.Length > 1 ? extension[1..].ToLowerInvariant() : string.Empty;
            fields["line_start"] = "1";
            fields["line_end"] = ReferenceLineNumber(text, Math.Max(0, text.Length - 1))
                .ToString(CultureInfo.InvariantCulture);

            files.Add(new SearchDocument(
                source,
                text,
                fields,
                sorted[0].Category,
                sorted[0].TextFields));
        }

        return files;
    }

    private static void AssertSameWorkspaceDocument(SearchDocument expected, SearchDocument actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Text, actual.Text);
        Assert.Equal(expected.Fields, actual.Fields);
        Assert.Equal(expected.Category, actual.Category);
        Assert.Equal(expected.TextFields, actual.TextFields);
    }

    [Property(MaxTest = 150)]
    public Property CollapseChunksToFiles_ReconstructsSortedTextAndStripsChunkMetadata() =>
        Prop.ForAll(Arb.From(ChunkList()), sample =>
        {
            IReadOnlyList<SearchDocument> actual = WorkspaceChunkCollapse.CollapseChunksToFiles(sample.Chunks);
            List<SearchDocument> expected = ReferenceCollapse(sample.Chunks);

            if (actual.Count != expected.Count)
                return false;

            var expectedById = expected.ToDictionary(document => document.Id, StringComparer.Ordinal);

            foreach (SearchDocument document in actual)
            {
                if (!expectedById.TryGetValue(document.Id, out SearchDocument? wanted)
                    || document.Text != wanted.Text
                    || !document.Fields!.SequenceEqual(wanted.Fields!)
                    || document.Category != wanted.Category
                    || !Equals(document.TextFields, wanted.TextFields))
                    return false;

                foreach (string removed in new[]
                         {
                             TextChunk.ChunkIndexField, TextChunk.ChunkStartField, TextChunk.ChunkLengthField,
                             "page", "sheet", "range", "slide", "heading",
                         })
                {
                    if (document.Fields is not null && document.Fields.ContainsKey(removed))
                        return false;
                }
            }

            return true;
        });

    [Property(MaxTest = 120)]
    public Property CollapseChunksToFiles_PermutingInputKeepsEachFileIdentical() =>
        Prop.ForAll(Arb.From(ChunkList()), sample =>
        {
            IReadOnlyList<SearchDocument> baseline = WorkspaceChunkCollapse.CollapseChunksToFiles(sample.Chunks);
            int[] order = Enumerable.Range(0, sample.Chunks.Count)
                .OrderBy(index => sample.Keys[index])
                .ToArray();
            var permuted = order.Select(index => sample.Chunks[index]).ToList();
            IReadOnlyList<SearchDocument> shuffled = WorkspaceChunkCollapse.CollapseChunksToFiles(permuted);

            if (baseline.Count != shuffled.Count)
                return false;

            var byId = shuffled.ToDictionary(document => document.Id, StringComparer.Ordinal);

            foreach (SearchDocument file in baseline)
            {
                if (!byId.TryGetValue(file.Id, out SearchDocument? other)
                    || file.Text != other.Text
                    || !file.Fields!.SequenceEqual(other.Fields!))
                    return false;
            }

            return true;
        });

    [Property(MaxTest = 150)]
    public Property CollapseChunkGroup_KeepsFirstSortedCategoryAndTextFields() =>
        Prop.ForAll(Arb.From(ChunkList()), sample =>
        {
            if (sample.Chunks.Count == 0)
                return true;

            string source = EffectiveSource(sample.Chunks[0]);
            List<SearchDocument> group = sample.Chunks
                .Where(chunk => EffectiveSource(chunk) == source)
                .ToList();
            var copy = group.ToList();
            SearchDocument collapsed = WorkspaceChunkCollapse.CollapseChunkGroup(source, copy);

            var sorted = group
                .OrderBy(EffectiveStart)
                .ThenBy(chunk => chunk.Id, StringComparer.Ordinal)
                .ToList();

            return collapsed.Id == source
                && collapsed.Text == string.Concat(sorted.Select(chunk => chunk.Text))
                && collapsed.Category == sorted[0].Category
                && Equals(collapsed.TextFields, sorted[0].TextFields)
                && collapsed.Fields!["line_end"] == ReferenceLineNumber(
                    collapsed.Text,
                    Math.Max(0, collapsed.Text.Length - 1)).ToString(CultureInfo.InvariantCulture);
        });

    [Property(MaxTest = 100)]
    public Property SourcePath_PrefersNonEmptySourceFieldElseIdPrefix() =>
        Prop.ForAll(
            Arb.From(
                from idSource in Gen.Elements(Sources)
                from mode in Gen.Choose(0, 2)
                from alias in Gen.Elements(Sources)
                from index in Gen.Choose(0, 9)
                select (IdSource: idSource, Mode: mode, Alias: alias, Index: index)),
            sample =>
            {
                var fields = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [TextChunk.ChunkIndexField] = "0",
                };

                if (sample.Mode == 1)
                    fields[TextChunk.SourceField] = string.Empty;
                else if (sample.Mode == 2)
                    fields[TextChunk.SourceField] = sample.Alias;

                var chunk = new SearchDocument($"{sample.IdSource}#{sample.Index}", "text", fields);
                string expected = sample.Mode == 2 ? sample.Alias : sample.IdSource;

                return WorkspaceChunkCollapse.SourcePath(chunk) == expected
                    && WorkspaceChunkCollapse.SourcePath(new SearchDocument($"{sample.IdSource}#{sample.Index}", "text")) == sample.IdSource;
            });

    [Property(MaxTest = 100)]
    public Property IsChunkDocument_IsTrueExactlyWhenChunkIndexFieldExists() =>
        Prop.ForAll(
            Arb.From(
                from hasFields in Bool()
                from hasIndex in Bool()
                from indexValue in Gen.Elements(new[] { "", "0", "42" })
                select (HasFields: hasFields, HasIndex: hasIndex, IndexValue: indexValue)),
            sample =>
            {
                IReadOnlyDictionary<string, string>? fields = !sample.HasFields
                    ? null
                    : sample.HasIndex
                        ? new Dictionary<string, string>(StringComparer.Ordinal) { [TextChunk.ChunkIndexField] = sample.IndexValue }
                        : new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = "t" };
                var document = new SearchDocument("file.md", "text", fields);

                return WorkspaceChunkCollapse.IsChunkDocument(document) == (sample.HasFields && sample.HasIndex);
            });

    [Fact]
    public void CollapseChunksToFiles_HandlesChunksWithoutFields()
    {
        var chunk = new SearchDocument("a.md#0", "hello", Fields: null, Category: "cat");

        SearchDocument file = Assert.Single(WorkspaceChunkCollapse.CollapseChunksToFiles([chunk]));

        Assert.Equal("a.md", file.Id);
        Assert.Equal("hello", file.Text);
        Assert.Equal("a.md", file.Fields!["path"]);
        Assert.Equal("a.md", file.Fields["filename"]);
        Assert.Equal("1", file.Fields["line_start"]);
        Assert.Equal("1", file.Fields["line_end"]);
        Assert.Equal("cat", file.Category);
    }

    // ---- WorkspaceMetadata -------------------------------------------------------------------

    private static int ReferenceLineNumber(string text, int offset)
    {
        if (offset <= 0)
            return 1;

        offset = Math.Min(offset, text.Length);
        int line = 1;

        for (int i = 0; i < offset; i++)
            if (text[i] == '\n')
                line++;

        return line;
    }

    private static string ReferenceLanguage(string path)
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

    private static bool ReferenceIsTestPath(string path)
    {
        string normalized = path.Replace('\\', '/').ToLowerInvariant();

        foreach (string segment in normalized.Split('/'))
        {
            if (segment is "test" or "tests" or "__tests__" or "spec" or "specs" or "testdata"
                || segment.EndsWith(".tests", StringComparison.Ordinal))
                return true;
        }

        string fileName = normalized[(normalized.LastIndexOf('/') + 1)..];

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

    [Property(MaxTest = 500)]
    public Property LineNumberAt_CountsNewlinesBeforeTheClampedOffset() =>
        Prop.ForAll(
            Arb.From(from text in Text() from offset in Gen.Choose(-5, 25) select (Text: text, Offset: offset)),
            sample =>
            {
                int expected = ReferenceLineNumber(sample.Text, sample.Offset);
                int actual = WorkspaceMetadata.LineNumberAt(sample.Text, sample.Offset);

                return actual == expected
                    && actual >= 1
                    && actual <= sample.Text.Count(c => c == '\n') + 1;
            });

    [Property(MaxTest = 100)]
    public Property LineNumberAt_IsMonotonicInOffset() =>
        Prop.ForAll(
            Arb.From(from text in Text() from a in Gen.Choose(0, 20) from b in Gen.Choose(0, 20) select (Text: text, A: a, B: b)),
            sample =>
            {
                int low = Math.Min(sample.A, sample.B);
                int high = Math.Max(sample.A, sample.B);

                return WorkspaceMetadata.LineNumberAt(sample.Text, low)
                    <= WorkspaceMetadata.LineNumberAt(sample.Text, high);
            });

    [Property(MaxTest = 500)]
    public Property Language_MapsExtensionsCaseInsensitivelyAndFallsBackToTheName() =>
        Prop.ForAll(
            Arb.From(
                from stem in Gen.Elements(new[] { "file", "README", "archive.tar", "dir/notes" })
                from extension in Gen.Elements(PathExtensions)
                select new { Stem = stem, Extension = extension }),
            sample =>
            {
                string path = sample.Stem + sample.Extension;

                return WorkspaceMetadata.Language(path) == ReferenceLanguage(path);
            });

    [Fact]
    public void IsTestPath_RecognizesTsxAndJsxTestFiles()
    {
        Assert.True(WorkspaceMetadata.IsTestPath("src/Button.test.tsx"));
        Assert.True(WorkspaceMetadata.IsTestPath("src/Button.spec.tsx"));
        Assert.True(WorkspaceMetadata.IsTestPath("src/Button.test.jsx"));
        Assert.True(WorkspaceMetadata.IsTestPath("src/Button.spec.jsx"));
        Assert.False(WorkspaceMetadata.IsTestPath("src/Button.tsx"));
    }

    [Property(MaxTest = 500)]
    public Property IsTestPath_MatchesDirectoryAndFileNameRules() =>
        Prop.ForAll(
            Arb.From(
                from count in Gen.Choose(0, 4)
                from segments in Gen.ArrayOf(
                    Gen.Elements(new[] { "src", "docs", "tests", "test", "__tests__", "spec", "specs", "testdata",
                                  "foo.tests", "lib", "TEST", "docs" }),
                    count)
                from separator in Gen.Elements(new[] { '/', '\\' })
                from fileName in Gen.Elements(new[]
                    { "Math.cs", "MathTests.cs", "math.test.ts", "math.spec.ts", "math.test.js",
                     "math.spec.js", "test_math.py", "math_test.py", "README.md", "TOOLS.CS", "notes.txt" })
                select string.Join(separator, segments.Append(fileName))),
            path => WorkspaceMetadata.IsTestPath(path) == ReferenceIsTestPath(path));

    private static Gen<LoadedDocument> LoadedDocumentGen() =>
        from id in Gen.Elements(new[] { "src/Math.cs", "tests/MathTests.cs", "docs/notes.md", "README.md", "force.TXT" })
        from text in Text()
        from category in Gen.Elements(new string?[] { null, "cat" })
        select new LoadedDocument(
            id,
            text,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = id },
            category,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = "Title" });

    private static (int Start, int Length, bool HasChunkStart, bool HasChunkLength)
        ReferenceChunkRange(IReadOnlyDictionary<string, string>? fields, int textLength)
    {
        if (fields is not null
            && fields.TryGetValue(TextChunk.ChunkStartField, out string? startText)
            && fields.TryGetValue(TextChunk.ChunkLengthField, out string? lengthText)
            && int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedStart)
            && int.TryParse(lengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLength)
            && parsedStart >= 0)
            return (Math.Min(parsedStart, textLength), Math.Max(0, parsedLength), true, true);

        return (0, textLength, false, false);
    }

    [Property(MaxTest = 200)]
    public Property WithWorkspaceMetadata_StampsLinesAndPreservesExistingFields() =>
        Prop.ForAll(
            Arb.From(
                from source in LoadedDocumentGen()
                from useChunk in Bool()
                from start in Gen.Choose(-2, 25)
                from length in Gen.Choose(-2, 30)
                select (Source: source, UseChunk: useChunk, Start: start, Length: length)),
            sample =>
            {
                IReadOnlyDictionary<string, string>? fields;
                if (sample.UseChunk)
                {
                    fields = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [TextChunk.ChunkStartField] = sample.Start.ToString(CultureInfo.InvariantCulture),
                        [TextChunk.ChunkLengthField] = sample.Length.ToString(CultureInfo.InvariantCulture),
                        ["keep"] = "yes",
                    };
                }
                else
                {
                    fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["keep"] = "yes" };
                }

                IReadOnlyDictionary<string, string>? original = fields is null
                    ? null
                    : new Dictionary<string, string>(fields, StringComparer.Ordinal);
                var document = new SearchDocument(sample.Source.Id + "#0", sample.Source.Text, fields, sample.Source.Category, sample.Source.TextFields);
                IReadOnlyList<SearchDocument> stamped = WorkspaceMetadata.WithWorkspaceMetadata(sample.Source, [document]);
                SearchDocument result = Assert.Single(stamped);

                (int start, int length, _, _) = ReferenceChunkRange(fields, sample.Source.Text.Length);
                int lastOffset = length > 0
                    ? Math.Min(sample.Source.Text.Length - 1, start + length - 1)
                    : start;
                int expectedStart = ReferenceLineNumber(sample.Source.Text, start);
                int expectedEnd = ReferenceLineNumber(sample.Source.Text, lastOffset);

                bool expectedIsTest = ReferenceIsTestPath(sample.Source.Id);

                string expectedFileName = sample.Source.Id[(Math.Max(sample.Source.Id.LastIndexOf('/'), sample.Source.Id.LastIndexOf('\\')) + 1)..];
                string expectedExtension = Path.GetExtension(sample.Source.Id);
                expectedExtension = expectedExtension.Length > 1 ? expectedExtension[1..].ToLowerInvariant() : string.Empty;

                return result.Fields!["path"] == sample.Source.Id
                    && result.Fields["filename"] == expectedFileName
                    && result.Fields["extension"] == expectedExtension
                    && result.Fields["language"] == ReferenceLanguage(sample.Source.Id)
                    && result.Fields["is_test"] == (expectedIsTest ? "true" : "false")
                    && result.Fields["line_start"] == expectedStart.ToString(CultureInfo.InvariantCulture)
                    && result.Fields["line_end"] == expectedEnd.ToString(CultureInfo.InvariantCulture)
                    && result.Fields["keep"] == "yes"
                    && result.Category == sample.Source.Category
                    && Equals(result.TextFields, sample.Source.TextFields)
                    && (original is null || fields is null || fields.SequenceEqual(original));
            });

    [Fact]
    public void WithWorkspaceMetadata_HandlesDocumentsWithoutFields()
    {
        var source = new LoadedDocument("src/Empty.cs", "line1\nline2\n");
        var document = new SearchDocument("src/Empty.cs#0", source.Text, Fields: null);

        SearchDocument result = Assert.Single(WorkspaceMetadata.WithWorkspaceMetadata(source, [document]));

        Assert.Equal("src/Empty.cs", result.Fields!["path"]);
        Assert.Equal("Empty.cs", result.Fields["filename"]);
        Assert.Equal("csharp", result.Fields["language"]);
        Assert.Equal("false", result.Fields["is_test"]);
        Assert.Equal("1", result.Fields["line_start"]);
        Assert.Equal("2", result.Fields["line_end"]);
    }

    private static Gen<string> NewlineHeavyText() =>
        from length in Gen.Choose(0, 20)
        from chars in Gen.Elements(new[] { 'a', 'b', '\n', '\n', '\r' }).ArrayOf(length)
        select new string(chars);

    [Property(MaxTest = 400)]
    public Property WithWorkspaceMetadata_LineEndIsTheLastCharacterOffset() =>
        Prop.ForAll(
            Arb.From(
                from text in NewlineHeavyText()
                from start in Gen.Choose(0, text.Length)
                from length in Gen.Choose(0, text.Length - start + 2)
                select (Text: text, Start: start, Length: length)),
            sample =>
            {
                var source = new LoadedDocument("src/Chunk.cs", sample.Text);
                var document = new SearchDocument(
                    "src/Chunk.cs#0",
                    sample.Text,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [TextChunk.ChunkStartField] = sample.Start.ToString(CultureInfo.InvariantCulture),
                        [TextChunk.ChunkLengthField] = sample.Length.ToString(CultureInfo.InvariantCulture),
                    });

                SearchDocument result = Assert.Single(WorkspaceMetadata.WithWorkspaceMetadata(source, [document]));
                int start = Math.Min(sample.Start, sample.Text.Length);
                int length = Math.Max(0, sample.Length);
                int lastOffset = length > 0
                    ? Math.Min(sample.Text.Length - 1, start + length - 1)
                    : start;

                return result.Fields!["line_start"] == ReferenceLineNumber(sample.Text, start).ToString(CultureInfo.InvariantCulture)
                    && result.Fields["line_end"] == ReferenceLineNumber(sample.Text, lastOffset).ToString(CultureInfo.InvariantCulture);
            });

    [Property(MaxTest = 150)]
    public Property WithDocumentMetadata_UsesPathFieldElseIdPrefixAndStampsMetadata() =>
        Prop.ForAll(
            Arb.From(
                from idSource in Gen.Elements(Sources)
                from index in Gen.Choose(0, 9)
                from mode in Gen.Choose(0, 3)
                from pathValue in Gen.Elements(new[] { "", "custom/path.cs", "docs/README.md" })
                select (IdSource: idSource, Index: index, Mode: mode, PathValue: pathValue)),
            sample =>
            {
                Dictionary<string, string>? fields = sample.Mode switch
                {
                    0 => null,
                    1 => new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = sample.PathValue, ["keep"] = "1" },
                    2 => new Dictionary<string, string>(StringComparer.Ordinal) { ["keep"] = "2" },
                    _ => new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = sample.PathValue },
                };
                IReadOnlyDictionary<string, string>? original = fields is null
                    ? null
                    : new Dictionary<string, string>(fields, StringComparer.Ordinal);
                var document = new SearchDocument($"{sample.IdSource}#{sample.Index}", "text", fields);

                IReadOnlyList<SearchDocument> stamped = WorkspaceMetadata.WithDocumentMetadata([document]);
                SearchDocument result = Assert.Single(stamped);
                string expectedPath = sample.Mode is 1 or 3 ? sample.PathValue : sample.IdSource;

                string expectedFileName = expectedPath[(Math.Max(expectedPath.LastIndexOf('/'), expectedPath.LastIndexOf('\\')) + 1)..];
                string expectedExtension = Path.GetExtension(expectedPath);
                expectedExtension = expectedExtension.Length > 1 ? expectedExtension[1..].ToLowerInvariant() : string.Empty;

                return result.Fields!["path"] == expectedPath
                    && result.Fields["filename"] == expectedFileName
                    && result.Fields["extension"] == expectedExtension
                    && result.Fields["language"] == ReferenceLanguage(expectedPath)
                    && result.Fields["is_test"] == (ReferenceIsTestPath(expectedPath) ? "true" : "false")
                    && (sample.Mode != 2 || result.Fields["keep"] == "2")
                    && (original is null || fields is null || fields.SequenceEqual(original));
            });

    [Fact]
    public void WithDocumentMetadata_EmptyInputReturnsSameInstance()
    {
        IReadOnlyList<SearchDocument> empty = Array.Empty<SearchDocument>();
        Assert.Same(empty, WorkspaceMetadata.WithDocumentMetadata(empty));
    }

    // ---- WorkspaceBoost and SourceCollapsingSearchEngine -------------------------------------

    [Property(MaxTest = 300)]
    public Property WorkspaceBoost_DampsOnlyTestDocumentsUnlessFactorIsOne() =>
        Prop.ForAll(
            Arb.From(
                from hasFields in Bool()
                from isTest in Gen.Elements(new string?[] { null, "true", "TRUE", "True", "false", "", "1" })
                from factor in Gen.Elements(new[] { 0.0, 0.25, 0.5, 0.75, 1.0, 1.5, 2.0 })
                select (HasFields: hasFields, IsTest: isTest, Factor: factor)),
            sample =>
            {
                IReadOnlyDictionary<string, string>? fields = !sample.HasFields
                    ? null
                    : sample.IsTest is null
                        ? new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = "t" }
                        : new Dictionary<string, string>(StringComparer.Ordinal) { ["is_test"] = sample.IsTest };
                var result = new SearchResult("doc", 1.0, new SearchDocument("doc", "text", fields));

                ScoreBoost expected = sample.Factor == 1.0
                    || !sample.HasFields
                    || sample.IsTest is null
                    || !string.Equals(sample.IsTest, "true", StringComparison.OrdinalIgnoreCase)
                        ? ScoreBoost.None()
                        : ScoreBoost.Factor(sample.Factor);
                ScoreBoost actual = WorkspaceBoost.Apply(result, sample.Factor);

                return actual == expected;
            });

    private sealed class FakeEngine : ITextSearchEngine
    {
        private readonly IReadOnlyList<SearchResult> _hits;
        private readonly bool _throwOnSearch;

        public FakeEngine(IReadOnlyList<SearchResult> hits, bool throwOnSearch = false)
        {
            _hits = hits;
            _throwOnSearch = throwOnSearch;
        }

        public int SearchCalls { get; private set; }
        public SearchOptions? LastOptions { get; private set; }
        public string? LastQuery { get; private set; }
        public int IndexCalls { get; private set; }
        public int AddCalls { get; private set; }
        public int RemoveCalls { get; private set; }
        public int ClearCalls { get; private set; }
        public bool? RemovedResult { get; set; }

        public void Index(IEnumerable<SearchDocument> documents)
        {
            IndexCalls++;
            _ = documents.ToList();
        }

        public void Add(SearchDocument document) => AddCalls++;

        public bool Remove(string documentId)
        {
            RemoveCalls++;
            return RemovedResult ?? false;
        }

        public void Clear() => ClearCalls++;

        public IReadOnlyList<SearchResult> Search(
            string query,
            SearchOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            SearchCalls++;
            LastQuery = query;
            LastOptions = options;

            if (_throwOnSearch)
                throw new InvalidOperationException("Empty requests must not reach the inner engine.");

            return _hits;
        }
    }

    private static Gen<(string Source, string FieldSourceMode, int Index)> HitKey() =>
        from source in Gen.Elements(Sources)
        from mode in Gen.Choose(0, 3)
        from index in Gen.Choose(0, 9)
        select (source, mode switch
        {
            0 => string.Empty,
            1 => source,
            2 => Sources[(index + 1) % Sources.Length],
            _ => "docs/alias.md",
        }, index);

    private static Gen<List<SearchResult>> Hits(int minCount, int maxCount) =>
        from count in Gen.Choose(minCount, maxCount)
        from keys in Gen.ArrayOf(HitKey(), count)
        from texts in Gen.ArrayOf(Gen.Elements(TextPieces), count)
        from scores in Gen.ArrayOf(Gen.Choose(1, 100), count)
        select keys.Select((key, i) =>
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            if (key.FieldSourceMode.Length > 0)
                fields[TextChunk.SourceField] = key.FieldSourceMode;
            return new SearchResult(
                $"{key.Source}#{key.Index}",
                scores[i] / 10.0,
                new SearchDocument(
                    $"{key.Source}#{key.Index}",
                    texts[i],
                    fields.Count == 0 ? null : fields,
                    i % 2 == 0 ? null : "cat",
                    i % 3 == 0 ? null : new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = "T" }));
        }).ToList();

    private static string ReferenceSource(SearchDocument document) =>
        document.Fields is { } fields
        && fields.TryGetValue(TextChunk.SourceField, out string? value)
        && !string.IsNullOrEmpty(value)
            ? value
            : document.Id.Split('#')[0];

    private static List<SearchResult> ReferenceSourceCollapse(
        IReadOnlyList<SearchResult> hits,
        SearchOptions options)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var collapsed = new List<SearchResult>();

        foreach (SearchResult hit in hits)
        {
            string source = ReferenceSource(hit.Document);

            if (!seen.Add(source))
                continue;

            collapsed.Add(new SearchResult(
                source,
                hit.Score,
                new SearchDocument(
                    source,
                    hit.Document.Text,
                    hit.Document.Fields,
                    hit.Document.Category,
                    hit.Document.TextFields)));

            if (collapsed.Count >= options.Limit)
                break;
        }

        return collapsed;
    }

    [Property(MaxTest = 150)]
    public Property SourceCollapsingSearchEngine_KeepsFirstHitPerSourceUpToLimit() =>
        Prop.ForAll(
            Arb.From(
                from hits in Hits(0, 12)
                from limit in Gen.Choose(1, 60)
                from offset in Gen.Choose(0, 3)
                from parseSyntax in Bool()
                select (Hits: hits, Limit: limit, Offset: offset, ParseSyntax: parseSyntax)),
            sample =>
            {
                var options = new SearchOptions(Limit: sample.Limit, Offset: sample.Offset, ParseQuerySyntax: sample.ParseSyntax);
                var inner = new FakeEngine(sample.Hits);
                var engine = new SourceCollapsingSearchEngine(inner);
                IReadOnlyList<SearchResult> actual = engine.Search("query", options);

                List<SearchResult> expected = ReferenceSourceCollapse(sample.Hits, options);
                int expectedPool = Math.Clamp(Math.Max(sample.Limit * 8, 200), 200, 2000);

                return actual.Count == expected.Count
                    && actual.Zip(expected).All(pair =>
                        pair.First.DocumentId == pair.Second.DocumentId
                        && pair.First.Score == pair.Second.Score
                        && pair.First.Document == pair.Second.Document)
                    && actual.Select(hit => hit.DocumentId).Distinct().Count() == actual.Count
                    && inner.SearchCalls == 1
                    && inner.LastQuery == "query"
                    && inner.LastOptions is not null
                    && inner.LastOptions.Limit == expectedPool
                    && inner.LastOptions.Offset == 0
                    && inner.LastOptions.ParseQuerySyntax == sample.ParseSyntax;
            });

    [Property(MaxTest = 100)]
    public Property SourceCollapsingSearchEngine_EmptyOptionsSkipTheInnerEngine() =>
        Prop.ForAll(
            Arb.From(from limit in Gen.Choose(-2, 0) from offset in Gen.Choose(-2, 2) select (Limit: limit, Offset: offset)),
            sample =>
            {
                var inner = new FakeEngine([], throwOnSearch: true);
                var engine = new SourceCollapsingSearchEngine(inner);
                var options = new SearchOptions(Limit: sample.Limit, Offset: sample.Offset);
                IReadOnlyList<SearchResult> actual = engine.Search("query", options);

                return options.IsEmpty
                    && actual.Count == 0
                    && inner.SearchCalls == 0;
            });

    [Fact]
    public void SourceCollapsingSearchEngine_DelegatesMutations()
    {
        var inner = new FakeEngine([]) { RemovedResult = true };
        var engine = new SourceCollapsingSearchEngine(inner);
        var document = new SearchDocument("doc", "text");

        engine.Index([document]);
        engine.Add(document);
        bool removed = engine.Remove("doc");
        engine.Clear();

        Assert.Equal(1, inner.IndexCalls);
        Assert.Equal(1, inner.AddCalls);
        Assert.Equal(1, inner.RemoveCalls);
        Assert.Equal(1, inner.ClearCalls);
        Assert.True(removed);
    }

    // ---- PassageSelection ---------------------------------------------------------------------

    private static readonly string[] PassageIds = ["a.md#0", "a.md#1", "a.md#2", "b.cs#0", "b.cs#1", "c.md#0"];

    private static Gen<SearchDocument> PassageDocument() =>
        from id in Gen.Elements(PassageIds)
        from text in Gen.Elements(TextPieces)
        from chunkIndex in Gen.Elements(new string?[] { null, "0", "1", "2", "", "bad" })
        from sourceMode in Gen.Choose(0, 2)
        select new SearchDocument(
            id,
            text,
            BuildPassageFields(id, chunkIndex, sourceMode));

    private static Dictionary<string, string> BuildPassageFields(string id, string? chunkIndex, int sourceMode)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);

        if (sourceMode == 1)
            fields[TextChunk.SourceField] = string.Empty;
        else if (sourceMode == 2)
            fields[TextChunk.SourceField] = id.Split('#')[0];

        if (chunkIndex is not null)
            fields[TextChunk.ChunkIndexField] = chunkIndex;

        return fields;
    }

    private static Gen<SearchResult> SearchHit() =>
        from id in Gen.Elements(PassageIds)
        from text in Gen.Elements(TextPieces)
        from score in Gen.Choose(1, 100)
        from pathMode in Gen.Choose(0, 2)
        from sourceMode in Gen.Choose(0, 2)
        from chunkIndex in Gen.Elements(new string?[] { null, "0", "1", "2" })
        select new SearchResult(
            id,
            score / 10.0,
            new SearchDocument(
                id,
                text,
                BuildHitFields(id, pathMode, sourceMode, chunkIndex)));

    private static Dictionary<string, string> BuildHitFields(string id, int pathMode, int sourceMode, string? chunkIndex)
    {
        var fields = BuildPassageFields(id, chunkIndex, sourceMode);
        string prefix = id.Split('#')[0];

        if (pathMode == 1)
            fields["path"] = prefix;
        else if (pathMode == 2)
            fields["path"] = $"dir/{prefix}";

        return fields;
    }

    private static Gen<(List<SearchResult> FileHits, List<SearchResult> PassageHits,
        Dictionary<string, List<SearchDocument>>? Fallbacks)> PassageSample() =>
        from fileCount in Gen.Choose(0, 5)
        from passageCount in Gen.Choose(0, 10)
        from fileHits in Gen.ArrayOf(SearchHit(), fileCount)
        from passageHits in Gen.ArrayOf(SearchHit(), passageCount)
        from useFallbacks in Bool()
        from fallbackSources in Gen.ArrayOf(Gen.Elements(Sources), 3)
        from fallbackDocs in Gen.ArrayOf(PassageDocument(), 6)
        select (
            fileHits.ToList(),
            passageHits.ToList(),
            useFallbacks
                ? fallbackSources
                    .GroupBy(source => source, StringComparer.Ordinal)
                    .ToDictionary(
                        g => g.Key,
                        g => fallbackDocs
                            .Take(g.Count() + 1)
                            .ToList(),
                        StringComparer.Ordinal)
                : null);

    private static string ReferenceFileSource(SearchDocument file) =>
        file.Fields is { } fields
        && fields.TryGetValue("path", out string? path)
        && !string.IsNullOrEmpty(path)
            ? path
            : PassageSelection.PassageSource(file);

    private static int ReferenceChunkOrder(SearchDocument passage)
    {
        if (passage.Fields is { } fields
            && fields.TryGetValue(TextChunk.ChunkIndexField, out string? text)
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
            return index;

        return 0;
    }

    private static List<SearchResult> ReferencePassageSelect(
        IReadOnlyList<SearchResult> fileHits,
        IReadOnlyList<SearchResult> passageHits,
        IReadOnlyDictionary<string, List<SearchDocument>>? passagesBySource)
    {
        if (fileHits.Count == 0)
            return fileHits.ToList();

        var bySource = new Dictionary<string, List<SearchResult>>(StringComparer.Ordinal);

        foreach (SearchResult hit in passageHits)
        {
            string source = ReferenceSource(hit.Document);

            if (!bySource.TryGetValue(source, out List<SearchResult>? list))
            {
                list = [];
                bySource[source] = list;
            }

            list.Add(hit);
        }

        var selected = new List<SearchResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (SearchResult fileHit in fileHits)
        {
            string source = ReferenceFileSource(fileHit.Document);
            int added = 0;

            if (bySource.TryGetValue(source, out List<SearchResult>? chunkHits))
            {
                foreach (SearchResult chunkHit in chunkHits)
                {
                    if (seen.Add(chunkHit.DocumentId))
                    {
                        selected.Add(new SearchResult(chunkHit.DocumentId, fileHit.Score, chunkHit.Document));
                        added++;
                    }

                    if (added >= 3)
                        break;
                }
            }

            if (added == 0
                && passagesBySource is not null
                && passagesBySource.TryGetValue(source, out List<SearchDocument>? fallback)
                && fallback.Count > 0)
            {
                SearchDocument first = fallback
                    .OrderBy(ReferenceChunkOrder)
                    .First();

                if (seen.Add(first.Id))
                    selected.Add(new SearchResult(first.Id, fileHit.Score, first));
            }
        }

        return selected;
    }

    [Property(MaxTest = 150)]
    public Property PassageSelection_MatchesReferenceAndDeduplicates() =>
        Prop.ForAll(Arb.From(PassageSample()), sample =>
        {
            IReadOnlyList<SearchResult> actual = PassageSelection.Select(
                sample.FileHits,
                sample.PassageHits,
                sample.Fallbacks);
            List<SearchResult> expected = ReferencePassageSelect(
                sample.FileHits,
                sample.PassageHits,
                sample.Fallbacks);

            if (actual.Count != expected.Count)
                return false;

            for (int i = 0; i < actual.Count; i++)
            {
                if (actual[i].DocumentId != expected[i].DocumentId
                    || actual[i].Score != expected[i].Score
                    || actual[i].Document != expected[i].Document)
                    return false;
            }

            return actual.Select(hit => hit.DocumentId).Distinct(StringComparer.Ordinal).Count() == actual.Count;
        });

    [Property(MaxTest = 100)]
    public Property PassageSelection_CapsEachFileAtThreePassages() =>
        Prop.ForAll(
            Arb.From(from count in Gen.Choose(4, 8) from score in Gen.Choose(1, 100) select (Count: count, Score: score)),
            sample =>
            {
                var fileHit = new SearchResult(
                    "a.md",
                    sample.Score / 10.0,
                    new SearchDocument(
                        "a.md",
                        "file",
                        new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = "a.md" }));
                var passageHits = Enumerable.Range(0, sample.Count)
                    .Select(index => new SearchResult(
                        $"a.md#{index}",
                        index,
                        new SearchDocument(
                            $"a.md#{index}",
                            "passage " + index.ToString(CultureInfo.InvariantCulture),
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                [TextChunk.SourceField] = "a.md",
                                [TextChunk.ChunkIndexField] = index.ToString(CultureInfo.InvariantCulture),
                            })))
                    .ToList();

                IReadOnlyList<SearchResult> selection = PassageSelection.Select([fileHit], passageHits, null);

                return selection.Count == 3
                    && selection.Select(hit => hit.DocumentId)
                        .SequenceEqual(["a.md#0", "a.md#1", "a.md#2"])
                    && selection.All(hit => hit.Score == fileHit.Score);
            });

    [Property(MaxTest = 150)]
    public Property PassageSelection_FallbackPicksLowestChunkIndex() =>
        Prop.ForAll(
            Arb.From(
                from count in Gen.Choose(1, 6)
                from indices in Gen.ArrayOf(Gen.Elements(new string?[] { null, "0", "1", "2", "3", "", "bad" }), count)
                from orderKeys in Gen.ArrayOf(Gen.Choose(0, 1000), count)
                from score in Gen.Choose(1, 100)
                select (Indices: indices, OrderKeys: orderKeys, Score: score)),
            sample =>
            {
                var fileHit = new SearchResult(
                    "a.md",
                    sample.Score / 10.0,
                    new SearchDocument(
                        "a.md",
                        "file",
                        new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = "a.md" }));
                int[] order = Enumerable.Range(0, sample.Indices.Length)
                    .OrderBy(index => sample.OrderKeys[index])
                    .ToArray();
                var fallback = order.Select(index =>
                {
                    var fields = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [TextChunk.SourceField] = "a.md",
                    };

                    if (sample.Indices[index] is string indexText)
                        fields[TextChunk.ChunkIndexField] = indexText;

                    return new SearchDocument($"a.md#{index}", "chunk " + index.ToString(CultureInfo.InvariantCulture), fields);
                }).ToList();
                var fallbacks = new Dictionary<string, List<SearchDocument>>(StringComparer.Ordinal)
                {
                    ["a.md"] = fallback,
                };

                IReadOnlyList<SearchResult> selection = PassageSelection.Select(
                    [fileHit],
                    Array.Empty<SearchResult>(),
                    fallbacks);
                SearchDocument expected = fallback
                    .Select((document, position) => (document, position, order: ReferenceChunkOrder(document)))
                    .OrderBy(item => item.order)
                    .ThenBy(item => item.position)
                    .First()
                    .document;

                return selection.Count == 1
                    && selection[0].DocumentId == expected.Id
                    && selection[0].Score == fileHit.Score
                    && selection[0].Document == expected;
            });

    [Property(MaxTest = 200)]
    public Property PassageAndFileSource_UseNonEmptyFieldsElseIdPrefix() =>
        Prop.ForAll(
            Arb.From(
                from id in Gen.Elements(PassageIds)
                from sourceMode in Gen.Choose(0, 2)
                from pathMode in Gen.Choose(0, 2)
                from utterance in Gen.Elements(new[] { "src", "alias" })
                select (Id: id, SourceMode: sourceMode, PathMode: pathMode, Utterance: utterance)),
            sample =>
            {
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);

                if (sample.SourceMode == 1)
                    fields[TextChunk.SourceField] = string.Empty;
                else if (sample.SourceMode == 2)
                    fields[TextChunk.SourceField] = sample.Utterance;

                if (sample.PathMode == 1)
                    fields["path"] = string.Empty;
                else if (sample.PathMode == 2)
                    fields["path"] = sample.Utterance;

                var document = new SearchDocument(sample.Id, "text", fields);
                string idPrefix = sample.Id.Split('#')[0];
                string expectedSource = sample.SourceMode == 2 ? sample.Utterance : idPrefix;
                string expectedFile = sample.PathMode == 2 ? sample.Utterance : expectedSource;

                return PassageSelection.PassageSource(document) == expectedSource
                    && PassageSelection.FileSource(document) == expectedFile;
            });

    [Fact]
    public void PassageSelection_EmptyFallbackListIsSkipped()
    {
        var fileHit = new SearchResult(
            "a.md",
            1.0,
            new SearchDocument(
                "a.md",
                "file",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = "a.md" }));
        var fallbacks = new Dictionary<string, List<SearchDocument>>(StringComparer.Ordinal)
        {
            ["a.md"] = [],
        };

        Assert.Empty(PassageSelection.Select([fileHit], [], fallbacks));
    }

    [Fact]
    public void PassageSelection_EmptyFileHitsReturnsTheSameList()
    {
        SearchResult[] empty = [];
        Assert.Same(empty, PassageSelection.Select(empty, [], null));
    }
}
