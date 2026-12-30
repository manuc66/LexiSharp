using System.Text.Json;
using LexiSharp.Cli;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using OfficeIMO.Word;
using Xunit;
using CliProgram = LexiSharp.Cli.Program;

namespace LexiSharp.Tests;

[Collection("segment-cli")]
public sealed class DocumentCliTests
{
    private static string NewTempDir()
    {
        string root = Path.Combine(Path.GetTempPath(), "lexisharp-doc-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void WriteWord(string path, string needle)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var document = WordDocument.Create(path);
        document.AddHeading("Document Title", 1);
        document.AddParagraph(needle);
        document.Save();
    }

    [Fact]
    public void CliSearchIncludesDocumentsOnlyWhenFlagged()
    {
        string root = NewTempDir();

        try
        {
            WriteWord(Path.Combine(root, "report.docx"), "UniqueDocumentNeedle");
            File.WriteAllText(Path.Combine(root, "README.md"), "# Notes\n\nOrdinary workspace note.");

            (int exit, string withoutFlag) = RegressionTestSupport.Capture(() =>
                CliProgram.Main(["search", root, "--query", "UniqueDocumentNeedle", "--top-k", "3"]));
            Assert.Equal(0, exit);
            Assert.DoesNotContain("report.docx", withoutFlag, StringComparison.Ordinal);

            (exit, string withFlag) = RegressionTestSupport.Capture(() =>
                CliProgram.Main(["search", root, "--documents", "--query", "UniqueDocumentNeedle", "--top-k", "3"]));
            Assert.Equal(0, exit);
            Assert.Contains("report.docx", withFlag, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceDocumentChunksCarryCitationMetadata()
    {
        string root = NewTempDir();

        try
        {
            WriteWord(Path.Combine(root, "docs", "report.docx"), "CitationNeedle");

            IReadOnlyList<SearchDocument> documents = CliProgram.LoadWorkspaceCorpus(root, includeDocuments: true);
            SearchDocument chunk = documents.First(d => d.Text.Contains("CitationNeedle", StringComparison.Ordinal));

            Assert.StartsWith("docs/report.docx#", chunk.Id, StringComparison.Ordinal);
            Assert.Equal("docs/report.docx", chunk.Fields!["path"]);
            Assert.Equal("docs/report.docx", chunk.Fields["source"]);
            Assert.Equal("docx", chunk.Fields["format"]);
            Assert.Equal("docx", chunk.Fields["language"]);
            Assert.Equal("false", chunk.Fields["is_test"]);
            Assert.True(int.TryParse(chunk.Fields["chunk_start"], out int start) && start >= 0);
            Assert.Equal(chunk.Text.Length.ToString(), chunk.Fields["chunk_length"]);
            Assert.Contains("Document Title", chunk.Fields["heading"], StringComparison.Ordinal);

            // Without the flag the same folder has no workspace or document sources at all.
            Assert.Throws<ArgumentException>(() => CliProgram.LoadWorkspaceCorpus(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void McpContextReturnsCitedDocumentPassages()
    {
        string root = NewTempDir();

        try
        {
            WriteWord(Path.Combine(root, "docs", "report.docx"), "McpDocumentNeedle");
            File.WriteAllText(Path.Combine(root, "notes.md"), "# Notes\n\nUnrelated markdown.");

            (IReadOnlyList<SearchDocument> files, IReadOnlyList<SearchDocument> passages) =
                CliProgram.LoadWorkspaceCorpusDual(root, includeDocuments: true);

            Assert.Contains(files, d => d.Id == "docs/report.docx");
            Assert.Contains(passages, d => d.Id.StartsWith("docs/report.docx#", StringComparison.Ordinal));

            var server = new McpServer(
                files,
                Tokenizer.Default,
                "default",
                model: null,
                defaultTopK: 10,
                requestLog: null,
                testBoost: 0.75,
                passages: passages,
                scorer: new Bm25PlusScorer());

            string request = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "context",
                    arguments = new { query = "McpDocumentNeedle", budget = 1200 },
                },
            });

            string? response = server.HandleMessage(request);
            Assert.NotNull(response);

            using JsonDocument document = JsonDocument.Parse(response!);
            JsonElement result = document.RootElement.GetProperty("result");
            Assert.False(result.GetProperty("isError").GetBoolean());
            JsonElement payload = result.GetProperty("structuredContent");
            Assert.Contains("McpDocumentNeedle", payload.GetProperty("context").GetString(), StringComparison.Ordinal);

            JsonElement source = payload.GetProperty("sources").EnumerateArray()
                .First(s => s.GetProperty("source").GetString() == "docs/report.docx");
            Assert.StartsWith("docs/report.docx#", source.GetProperty("id").GetString(), StringComparison.Ordinal);
            Assert.Equal(JsonValueKind.Number, source.GetProperty("start").ValueKind);
            Assert.Equal(JsonValueKind.Number, source.GetProperty("length").ValueKind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SegmentBuildWithDocumentsStoresChunksAndSyncReloadsDocuments()
    {
        string corpus = NewTempDir();
        string store = NewTempDir();

        try
        {
            WriteWord(Path.Combine(corpus, "report.docx"), "SegmentDocumentNeedle");

            (int exit, string output) = RegressionTestSupport.Capture(() =>
                SegmentCommands.Run(["build", corpus, "--store", store, "--documents"]));
            Assert.Equal(0, exit);
            Assert.Contains("Built", output, StringComparison.Ordinal);

            using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(store, "store.json"))))
            {
                Assert.True(manifest.RootElement.GetProperty("Workspace").GetBoolean());
                Assert.True(manifest.RootElement.GetProperty("IncludeDocuments").GetBoolean());
            }

            (exit, output) = RegressionTestSupport.Capture(() =>
                SegmentCommands.Run(["search", store, "--query", "SegmentDocumentNeedle", "--top-k", "3"]));
            Assert.Equal(0, exit);
            Assert.Contains("report.docx#", output, StringComparison.Ordinal);

            WriteWord(Path.Combine(corpus, "report.docx"), "SegmentDocumentChanged");

            // Sync without repeating --documents keeps the loader choice recorded in the manifest.
            (exit, output) = RegressionTestSupport.Capture(() =>
                SegmentCommands.Run(["sync", store, "--corpus", corpus]));
            Assert.Equal(0, exit);
            Assert.Contains("updated", output, StringComparison.Ordinal);
            Assert.DoesNotContain("0 updated", output, StringComparison.Ordinal);

            (exit, output) = RegressionTestSupport.Capture(() =>
                SegmentCommands.Run(["search", store, "--query", "SegmentDocumentChanged", "--top-k", "3"]));
            Assert.Equal(0, exit);
            Assert.Contains("report.docx#", output, StringComparison.Ordinal);

            (exit, output) = RegressionTestSupport.Capture(() =>
                SegmentCommands.Run(["search", store, "--query", "SegmentDocumentNeedle", "--top-k", "3"]));
            Assert.Equal(0, exit);
            Assert.Contains("(no matches)", output, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(corpus)) Directory.Delete(corpus, recursive: true);
            if (Directory.Exists(store)) Directory.Delete(store, recursive: true);
        }
    }
}
