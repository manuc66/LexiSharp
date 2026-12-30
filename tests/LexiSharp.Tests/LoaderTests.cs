using LexiSharp.Sources;
using Xunit;

namespace LexiSharp.Tests;

public class LoaderTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = Directory.CreateTempSubdirectory("lexisharp-sources-").FullName;
        }

        public string Path { get; }

        public string Write(string relativePath, string content)
        {
            string fullPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, relativePath));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content);
            return fullPath;
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private const string FrontMatter =
        """
        ---
        title: My Title
        category: docs
        tags: [alpha, beta]
        custom: hello "quoted"
        ---
        # Body heading
        The body text.
        """;

    [Fact]
    public void MarkdownLoader_Parse_SplitsFrontMatterFromBody()
    {
        var document = MarkdownLoader.Parse(FrontMatter);

        Assert.Equal("document", document.Id);
        Assert.Equal("docs", document.Category);
        Assert.Equal("# Body heading\nThe body text.", document.Text);
        Assert.Equal("My Title", document.Fields!["title"]);
        Assert.Equal("docs", document.Fields["category"]);
        Assert.Equal("alpha, beta", document.Fields["tags"]);
        Assert.Equal("hello \"quoted\"", document.Fields["custom"]);
    }

    [Fact]
    public void MarkdownLoader_Parse_FirstHeadingFillsTitleWhenNoFrontMatterTitle()
    {
        const string markdown = "# Architecture notes\n\nGuidelines for the distributed system.";

        var document = MarkdownLoader.Parse(markdown);

        Assert.Equal("Architecture notes", document.Fields!["title"]);
        Assert.Equal(markdown, document.Text);
    }

    [Fact]
    public void MarkdownLoader_Parse_NoTextFieldsByDefault()
    {
        // Front matter is metadata for filtering by default. Promoting all of it to indexed text
        // would make a date or an author id match queries, so nothing is promoted unless named.
        var document = MarkdownLoader.Parse(FrontMatter);

        Assert.Null(document.TextFields);
    }

    [Fact]
    public void MarkdownLoader_Parse_PromotesTheNamedKeysToTextFields()
    {
        var document = MarkdownLoader.Parse(
            FrontMatter, new MarkdownLoadOptions { TextFieldNames = ["title", "summary"] });

        // Only the keys this document actually carries, and 'summary' is not in this front matter.
        Assert.NotNull(document.TextFields);
        Assert.Equal("My Title", document.TextFields!["title"]);
        Assert.DoesNotContain("summary", document.TextFields.Keys);
    }

    [Fact]
    public void MarkdownLoader_APromotedKeyStaysAFieldToo()
    {
        var document = MarkdownLoader.Parse(
            FrontMatter, new MarkdownLoadOptions { TextFieldNames = ["title"] });

        // Promotion is in addition to, not instead of: the title remains filterable and facetable
        // as metadata while also becoming searchable text.
        Assert.Equal("My Title", document.Fields!["title"]);
        Assert.Equal("My Title", document.TextFields!["title"]);

        var searchDocument = document.ToSearchDocument();

        Assert.Equal("My Title", searchDocument.Fields!["title"]);
        Assert.Equal("My Title", searchDocument.TextFields!["title"]);
    }

    [Fact]
    public void MarkdownLoader_PromotionSeesTheHeadingSynthesizedTitle()
    {
        const string markdown = "# Architecture notes\n\nGuidelines for the distributed system.";

        var document = MarkdownLoader.Parse(
            markdown, new MarkdownLoadOptions { TextFieldNames = ["title"] });

        // The title did not come from front matter, but it is the document's title all the same.
        Assert.Equal("Architecture notes", document.TextFields!["title"]);
    }

    [Fact]
    public void MarkdownLoader_PromotionSkipsBlankValues()
    {
        var document = MarkdownLoader.Parse(
            "---\ntitle: \ncategory: docs\n---\n\nbody text",
            new MarkdownLoadOptions { TextFieldNames = ["title"] });

        // A declared-but-empty key is not a text field; promoting it would add a field no document
        // fills, and drag that field's average length around.
        Assert.Null(document.TextFields);
    }

    [Fact]
    public void MarkdownLoader_Parse_NoFrontMatter_KeepsWholeTextAsBody()
    {
        var document = MarkdownLoader.Parse("just a plain note");

        Assert.Equal("just a plain note", document.Text);
        Assert.Null(document.Category);
        Assert.Contains("document", document.Fields!["source"]);
    }

    [Fact]
    public void MarkdownLoader_LoadFile_UsesFullPathAsId()
    {
        using var dir = new TempDir();
        string path = dir.Write("note.md", "---\ntitle: Note\n---\nbody here");

        var document = MarkdownLoader.LoadFile(path);

        Assert.Equal(System.IO.Path.GetFullPath(path), document.Id);
        Assert.Equal("Note", document.Fields!["title"]);
    }

    [Fact]
    public void MarkdownLoader_LoadDirectory_RelativeIds_RecursiveAndFiltered()
    {
        using var dir = new TempDir();
        dir.Write("a.md", "---\ntitle: A\n---\nalpha body");
        dir.Write("notes/b.markdown", "# B\n\nbeta body");
        dir.Write("notes/c.txt", "not markdown");
        dir.Write("notes/.hidden/d.md", "hidden body");

        var documents = MarkdownLoader.LoadDirectory(dir.Path);

        Assert.Equal(new[] { "a.md", "notes/b.markdown" }, documents.Select(d => d.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal("B", documents.Single(d => d.Id == "notes/b.markdown").Fields!["title"]);
    }

    [Fact]
    public void MarkdownLoader_LoadDirectory_NonRecursive_TopLevelOnly()
    {
        using var dir = new TempDir();
        dir.Write("a.md", "top level");
        dir.Write("sub/b.md", "nested");

        var documents = MarkdownLoader.LoadDirectory(dir.Path, new MarkdownLoadOptions { Recursive = false });

        Assert.Equal(new[] { "a.md" }, documents.Select(d => d.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void MarkdownLoader_LoadDirectory_SkipsExcludedDirectories()
    {
        using var dir = new TempDir();
        dir.Write("a.md", "alpha");
        dir.Write("bin/b.md", "beta");
        dir.Write("nested/node_modules/c.md", "gamma");

        var documents = MarkdownLoader.LoadDirectory(
            dir.Path,
            new MarkdownLoadOptions { ExcludedDirectories = ["bin", "node_modules"] });

        Assert.Equal(new[] { "a.md" }, documents.Select(d => d.Id).ToArray());
    }

    [Fact]
    public void MarkdownLoader_LoadDirectory_ExcludesRelativePathWithoutExcludingSameNameElsewhere()
    {
        using var dir = new TempDir();
        dir.Write("bench/data/train.md", "excluded");
        dir.Write("notes/data/keep.md", "kept");

        var documents = MarkdownLoader.LoadDirectory(
            dir.Path,
            new MarkdownLoadOptions { ExcludedDirectories = ["bench/data"] });

        Assert.Equal(new[] { "notes/data/keep.md" }, documents.Select(d => d.Id).ToArray());
    }

    [Fact]
    public void MarkdownLoader_LoadDirectory_SkipsExcludedGlobPatternsWithNegation()
    {
        using var dir = new TempDir();
        dir.Write("keep.md", "kept");
        dir.Write("draft.local.md", "ignored by *.local.md");
        dir.Write("important.local.md", "unignored");
        dir.Write("artifacts/generated.md", "ignored directory");

        var documents = MarkdownLoader.LoadDirectory(
            dir.Path,
            new MarkdownLoadOptions
            {
                ExcludedPatterns = ["*.local.md", "!important.local.md", "artifacts/"],
            });

        Assert.Equal(
            new[] { "important.local.md", "keep.md" },
            documents.Select(d => d.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void TextFileLoader_ScanDirectory_SkipsExcludedDirectories()
    {
        using var dir = new TempDir();
        dir.Write("src/a.cs", "class A");
        dir.Write("bin/b.cs", "class B");
        dir.Write("src/obj/c.cs", "class C");

        var documents = TextFileLoader.ScanDirectory(
            dir.Path,
            new TextFileLoadOptions { Extensions = [".cs"], ExcludedDirectories = ["bin", "obj"] });

        Assert.Equal(new[] { "src/a.cs" }, documents.Select(d => d.Id).ToArray());
    }

    [Fact]
    public void TextFileLoader_ScanDirectory_LoadsWholeFileWithMetadata()
    {
        using var dir = new TempDir();
        dir.Write("readme.md", "# Readme\ncontent");
        dir.Write("data.txt", "raw text");

        var documents = TextFileLoader.ScanDirectory(dir.Path);

        Assert.Equal(2, documents.Count);
        var data = documents.Single(d => d.Id == "data.txt");
        Assert.Equal("raw text", data.Text);
        Assert.Equal("data.txt", data.Fields!["title"]);
        Assert.Equal("data.txt", data.Fields["source"]);
    }

    [Fact]
    public void JsonDocumentsLoader_Parse_ReadsScalarsAndFields()
    {
        const string json =
            """
            [
              { "id": "1", "text": "hello world", "lang": "en", "tags": ["a", "b"], "flag": true },
              { "id": "2", "text": "second" }
            ]
            """;

        var documents = JsonDocumentsLoader.Parse(json);

        Assert.Equal(2, documents.Count);
        Assert.Equal("1", documents[0].Id);
        Assert.Equal("hello world", documents[0].Text);
        Assert.Equal("en", documents[0].Fields!["lang"]);
        Assert.Equal("a, b", documents[0].Fields!["tags"]);
        Assert.Equal("true", documents[0].Fields!["flag"]);
        Assert.Equal("2", documents[1].Id);
    }

    [Fact]
    public void JsonDocumentsLoader_Parse_RespectsCustomPropertyNames()
    {
        const string json =
            """
            [{ "docid": "a", "content": "some text", "bucket": "hot", "extra": "x" }]
            """;

        var options = new JsonDocumentLoadOptions
        {
            IdProperty = "docid",
            TextProperty = "content",
            CategoryProperty = "bucket",
        };

        var document = JsonDocumentsLoader.Parse(json, options).Single();

        Assert.Equal("a", document.Id);
        Assert.Equal("some text", document.Text);
        Assert.Equal("hot", document.Category);
        Assert.Equal("x", document.Fields!["extra"]);
        Assert.DoesNotContain("bucket", document.Fields.Keys);
    }

    [Fact]
    public void JsonDocumentsLoader_Parse_NoAdditionalFields()
    {
        const string json =
            """
            [{ "id": "a", "text": "some text", "lang": "en" }]
            """;

        var document = JsonDocumentsLoader.Parse(json, new JsonDocumentLoadOptions
        {
            AdditionalPropertiesAsFields = false,
        }).Single();

        Assert.Empty(document.Fields!);
    }

    [Fact]
    public void JsonDocumentsLoader_Parse_ThrowsOnMissingText()
    {
        const string json = """[{ "id": "a" }]""";

        var exception = Assert.Throws<ArgumentException>(() => JsonDocumentsLoader.Parse(json));
        Assert.Contains("'text'", exception.Message);
    }

    [Fact]
    public void JsonDocumentsLoader_Parse_ThrowsWhenRootIsNotAnArray()
    {
        const string json = """{ "id": "a", "text": "b" }""";

        Assert.Throws<ArgumentException>(() => JsonDocumentsLoader.Parse(json));
    }

    [Fact]
    public void JsonDocumentsLoader_LoadFile_ReadsFromDisk()
    {
        using var dir = new TempDir();
        string path = dir.Write("docs.json", """[{ "id": "1", "text": "loaded from disk" }]""");

        var document = JsonDocumentsLoader.LoadFile(path).Single();

        Assert.Equal("loaded from disk", document.Text);
    }

    [Fact]
    public void LoadedDocument_IndexesThroughTheFacade()
    {
        var index = new LexiSharpIndex<LoadedDocument>(o =>
        {
            o.Id = d => d.Id;
            o.Text = d => d.Text;
            o.Fields = d => d.Fields;
            o.Category = d => d.Category;
        });

        index.Add(MarkdownLoader.Parse("---\ntitle: Distributed systems\ncategory: architecture\n---\nthe router orchestrates the services"));

        var hit = Assert.Single(index.Search("orchestrates"));

        Assert.Equal("architecture", hit.Document.Category);
        Assert.Equal("Distributed systems", hit.Document.Fields!["title"]);
    }

    [Fact]
    public void TextFileLoader_ScanDirectory_SkipsBinaryFiles()
    {
        using var dir = new TempDir();
        dir.Write("good.txt", "hello world");
        string bad = System.IO.Path.Combine(dir.Path, "bad.txt");
        File.WriteAllBytes(bad, new byte[] { 0x7F, 0x45, 0x4C, 0x46, 0x00, 0x01, 0x02 });

        var documents = TextFileLoader.ScanDirectory(dir.Path);

        var doc = Assert.Single(documents);
        Assert.Equal("good.txt", doc.Id);
    }

    [Fact]
    public void MarkdownLoader_LoadDirectory_SkipsBinaryFiles()
    {
        using var dir = new TempDir();
        dir.Write("good.md", "# Hello\nworld");
        string bad = System.IO.Path.Combine(dir.Path, "bad.md");
        File.WriteAllBytes(bad, new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00, 0x00, 0x00 });

        var documents = MarkdownLoader.LoadDirectory(dir.Path);

        var doc = Assert.Single(documents);
        Assert.Equal("good.md", doc.Id);
    }

    [Fact]
    public void TextFileLoader_ScanDirectory_SkipsOversizedFiles()
    {
        using var dir = new TempDir();
        dir.Write("small.txt", "ok");
        dir.Write("big.txt", "this is too large");

        var documents = TextFileLoader.ScanDirectory(dir.Path, new TextFileLoadOptions { MaxInputBytes = 5 });

        var doc = Assert.Single(documents);
        Assert.Equal("small.txt", doc.Id);
    }

    [Fact]
    public void MarkdownLoader_LoadFile_ThrowsOnBinaryFile()
    {
        using var dir = new TempDir();
        string path = System.IO.Path.Combine(dir.Path, "bad.md");
        File.WriteAllBytes(path, new byte[] { 0x00, 0x01, 0x02, 0x03 });

        Assert.Throws<InvalidDataException>(() => MarkdownLoader.LoadFile(path));
    }
}