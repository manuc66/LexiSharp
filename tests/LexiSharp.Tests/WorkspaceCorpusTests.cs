using System.Text.Json;
using LexiSharp.Cli;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;
using CliProgram = LexiSharp.Cli.Program;

namespace LexiSharp.Tests;

[Collection("segment-cli")]
public sealed class WorkspaceCorpusTests
{
    private static string NewTempCorpus()
    {
        string root = Path.Combine(Path.GetTempPath(), "lexisharp-workspace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Write(string root, string relativePath, string content)
    {
        string fullPath = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    [Fact]
    public void WorkspaceCorpusIndexesCodeAndSkipsBuildDirectories()
    {
        string root = NewTempCorpus();

        try
        {
            Write(root, "src/TokenStore.cs", "class TokenStore { string RefreshTokenRotation() => \"entropy\"; }");
            Write(root, "bin/Ignored.cs", "class Ignored { string BuildArtifactSentinel() => \"x\"; }");
            Write(root, "src/obj/Generated.cs", "class Generated { string GeneratedSentinel() => \"y\"; }");
            Write(root, "node_modules/pkg/index.js", "const moduleSentinel = 1;");
            Write(root, "README.md", "# Readme\n\nThe workspace documents the token store.");

            IReadOnlyList<SearchDocument> documents = CliProgram.LoadWorkspaceCorpus(root);

            Assert.Contains(documents, d => d.Id.StartsWith("src/TokenStore.cs#", StringComparison.Ordinal));
            Assert.Contains(documents, d => d.Id.StartsWith("README.md#", StringComparison.Ordinal));
            Assert.DoesNotContain(documents, d => d.Id.Contains("Ignored", StringComparison.Ordinal));
            Assert.DoesNotContain(documents, d => d.Id.Contains("Generated", StringComparison.Ordinal));
            Assert.DoesNotContain(documents, d => d.Id.Contains("node_modules", StringComparison.Ordinal));

            SearchDocument codeChunk = documents.First(d => d.Id.StartsWith("src/TokenStore.cs#", StringComparison.Ordinal));
            Assert.Equal("src/TokenStore.cs", codeChunk.Fields!["source"]);
            Assert.Equal("0", codeChunk.Fields["chunk_index"]);
            Assert.Equal("0", codeChunk.Fields["chunk_start"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceCorpusDoesNotExcludeDataByDefaultAndAllowsExplicitOverrides()
    {
        string root = NewTempCorpus();

        try
        {
            Write(root, "data/Spec.cs", "class Spec { string DataSpecSentinel() => \"kept\"; }");
            Write(root, "bench/data/Train.cs", "class Train { string DatasetSentinel() => \"kept\"; }");

            IReadOnlyList<SearchDocument> defaults = CliProgram.LoadWorkspaceCorpus(root);
            Assert.Contains(defaults, d => d.Id.StartsWith("data/Spec.cs#", StringComparison.Ordinal));
            Assert.Contains(defaults, d => d.Id.StartsWith("bench/data/Train.cs#", StringComparison.Ordinal));

            IReadOnlyList<SearchDocument> excluded = CliProgram.LoadWorkspaceCorpus(
                root, ["bench/data"]);
            Assert.Contains(excluded, d => d.Id.StartsWith("data/Spec.cs#", StringComparison.Ordinal));
            Assert.DoesNotContain(excluded, d => d.Id.StartsWith("bench/data/", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceCorpusCanDisableDefaultExcludes()
    {
        string root = NewTempCorpus();

        try
        {
            Write(root, "src/Keep.cs", "class Keep { string SourceKeptSentinel() => \"kept\"; }");
            Write(root, "bin/Kept.cs", "class Kept { string BuildKeptSentinel() => \"kept\"; }");

            IReadOnlyList<SearchDocument> defaults = CliProgram.LoadWorkspaceCorpus(root);
            Assert.Contains(defaults, d => d.Id.StartsWith("src/Keep.cs#", StringComparison.Ordinal));
            Assert.DoesNotContain(defaults, d => d.Id.StartsWith("bin/", StringComparison.Ordinal));

            IReadOnlyList<SearchDocument> overridden = CliProgram.LoadWorkspaceCorpus(
                root, extraExcludedDirectories: null, useDefaultExcludes: false);
            Assert.Contains(overridden, d => d.Id.StartsWith("bin/Kept.cs#", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CliSearchAcceptsExcludeAndNoDefaultExcludesFlags()
    {
        string root = NewTempCorpus();

        try
        {
            Write(root, "src/Keep.cs", "class Keep { string KeepWorkspaceSymbol() => \"ok\"; }");
            Write(root, "lib/Other.cs", "class Other { string OtherWorkspaceSymbol() => \"other\"; }");
            Write(root, "bin/Hidden.cs", "class Hidden { string HiddenBuildSymbol() => \"hidden\"; }");

            (int exit, string output) = RegressionTestSupport.Capture(() =>
                CliProgram.Main(["search", root, "--query", "HiddenBuildSymbol"]));
            Assert.Equal(0, exit);
            Assert.DoesNotContain("bin/Hidden.cs", output, StringComparison.Ordinal);

            (exit, output) = RegressionTestSupport.Capture(() =>
                CliProgram.Main(["search", root, "--query", "HiddenBuildSymbol", "--no-default-excludes"]));
            Assert.Equal(0, exit);
            Assert.Contains("bin/Hidden.cs", output, StringComparison.Ordinal);

            (exit, output) = RegressionTestSupport.Capture(() =>
                CliProgram.Main(["search", root, "--query", "KeepWorkspaceSymbol", "--exclude", "src"]));
            Assert.Equal(0, exit);
            Assert.DoesNotContain("src/Keep.cs", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceCorpusChunksLongMarkdownSoBudgetedContextKeepsThePassage()
    {
        string root = NewTempCorpus();

        try
        {
            var paragraphs = new List<string>();

            for (int i = 0; i < 12; i++)
                paragraphs.Add($"Paragraph {i} with routine filler words about indexing and ranking documents.");

            paragraphs.Insert(6, "The needlephrase appears in this middle paragraph and must fit the context budget.");
            Write(root, "notes/long.md", "# Long notes\n\n" + string.Join("\n\n", paragraphs));

            IReadOnlyList<SearchDocument> documents = CliProgram.LoadWorkspaceCorpus(root);
            List<SearchDocument> chunks = documents.Where(d => d.Id.StartsWith("notes/long.md#", StringComparison.Ordinal)).ToList();

            Assert.True(chunks.Count > 1);
            Assert.All(chunks, chunk => Assert.True(chunk.Text.Length <= 1200, $"chunk was {chunk.Text.Length} chars"));
            Assert.Contains(chunks, chunk => chunk.Fields!["chunk_start"] != "0");

            McpServer server = new(documents, Tokenizer.Default, "default", null, 10);
            string request = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "context",
                    arguments = new { query = "needlephrase", budget = 1200 },
                },
            });

            string? response = server.HandleMessage(request);
            Assert.NotNull(response);

            using JsonDocument document = JsonDocument.Parse(response!);
            JsonElement result = document.RootElement.GetProperty("result");
            Assert.False(result.GetProperty("isError").GetBoolean());
            JsonElement payload = result.GetProperty("structuredContent");
            Assert.True(payload.GetProperty("count").GetInt32() > 0);
            Assert.Contains("needlephrase", payload.GetProperty("context").GetString(), StringComparison.Ordinal);

            JsonElement source = payload.GetProperty("sources")[0];
            Assert.Equal("notes/long.md", source.GetProperty("source").GetString());
            Assert.Equal(JsonValueKind.Number, source.GetProperty("start").ValueKind);
            Assert.Equal(JsonValueKind.Number, source.GetProperty("length").ValueKind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceCorpusRespectsRootGitIgnoreAndGitInfoExclude()
    {
        string root = NewTempCorpus();

        try
        {
            Write(root, ".gitignore", "bench/data/\n*.local.md\n");
            Write(root, ".git/info/exclude", "secret-notes/\n");
            Write(root, "src/Keep.cs", "class Keep { string KeptByWorkspace() => \"ok\"; }");
            Write(root, "bench/data/Train.cs", "class Train { string IgnoredDataset() => \"no\"; }");
            Write(root, "PLAN.local.md", "# local plan\n\nIgnoredLocalPlan");
            Write(root, "secret-notes/Secret.cs", "class Secret { string HiddenNote() => \"no\"; }");

            IReadOnlyList<SearchDocument> documents = CliProgram.LoadWorkspaceCorpus(root);

            Assert.Contains(documents, d => d.Id.StartsWith("src/Keep.cs#", StringComparison.Ordinal));
            Assert.DoesNotContain(documents, d => d.Id.Contains("Train.cs", StringComparison.Ordinal));
            Assert.DoesNotContain(documents, d => d.Id.Contains("PLAN.local.md", StringComparison.Ordinal));
            Assert.DoesNotContain(documents, d => d.Id.Contains("Secret.cs", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceCorpusStampsPathLanguageIsTestAndLineMetadata()
    {
        string root = NewTempCorpus();

        try
        {
            Write(root, "src/Math.cs",
                "using System;\n"
                + "public class Math\n"
                + "{\n"
                + "    public int Add(int a, int b)\n"
                + "    {\n"
                + "        return a + b;\n"
                + "    }\n"
                + "}\n");
            Write(root, "tests/MathTests.cs",
                "public class MathTests\n"
                + "{\n"
                + "    public void Adds()\n"
                + "    {\n"
                + "        int ignored = 0;\n"
                + "    }\n"
                + "}\n");
            Write(root, "docs/notes.md", "# Notes\n\nSome documentation about Add.\n");

            IReadOnlyList<SearchDocument> documents = CliProgram.LoadWorkspaceCorpus(root);

            SearchDocument addChunk = documents.First(d =>
                d.Id.StartsWith("src/Math.cs#", StringComparison.Ordinal)
                && d.Text.Contains("public int Add", StringComparison.Ordinal));
            Assert.Equal("src/Math.cs", addChunk.Fields!["path"]);
            Assert.Equal("Math.cs", addChunk.Fields["filename"]);
            Assert.Equal("cs", addChunk.Fields["extension"]);
            Assert.Equal("csharp", addChunk.Fields["language"]);
            Assert.Equal("false", addChunk.Fields["is_test"]);
            Assert.Equal("4", addChunk.Fields["line_start"]);
            Assert.True(int.Parse(addChunk.Fields["line_end"]) >= 4);
            Assert.True(long.Parse(addChunk.Fields["modified_unix_ms"], System.Globalization.CultureInfo.InvariantCulture) > 0);
            Assert.True(long.Parse(addChunk.Fields["created_unix_ms"], System.Globalization.CultureInfo.InvariantCulture) > 0);
            Assert.True(long.Parse(addChunk.Fields["size_bytes"], System.Globalization.CultureInfo.InvariantCulture) > 0);
            Assert.False(string.IsNullOrWhiteSpace(addChunk.Fields["modified_utc"]));
            Assert.False(string.IsNullOrWhiteSpace(addChunk.Fields["created_utc"]));

            SearchDocument testChunk = documents.First(d => d.Id.StartsWith("tests/MathTests.cs#", StringComparison.Ordinal));
            Assert.Equal("tests/MathTests.cs", testChunk.Fields!["path"]);
            Assert.Equal("MathTests.cs", testChunk.Fields["filename"]);
            Assert.Equal("cs", testChunk.Fields["extension"]);
            Assert.Equal("csharp", testChunk.Fields["language"]);
            Assert.Equal("true", testChunk.Fields["is_test"]);

            SearchDocument markdownChunk = documents.First(d => d.Id.StartsWith("docs/notes.md#", StringComparison.Ordinal));
            Assert.Equal("markdown", markdownChunk.Fields!["language"]);
            Assert.Equal("false", markdownChunk.Fields["is_test"]);
            Assert.Equal("1", markdownChunk.Fields["line_start"]);
            Assert.Equal("notes.md", markdownChunk.Fields["filename"]);
            Assert.Equal("md", markdownChunk.Fields["extension"]);

            // The metadata fields are ordinary filter fields for the engine.
            var index = new InMemoryTextIndex(Tokenizer.Default);
            index.Index(documents);
            var engine = new RankedTextSearchEngine(index, new Bm25Scorer(), Tokenizer.Default);
            IReadOnlyList<SearchResult> filtered = engine.Search(
                "Adds",
                new SearchOptions { Filter = FilterString.Parse("is_test = true AND language = \"csharp\"") });

            IReadOnlyList<SearchResult> byFileMeta = engine.Search(
                "Add",
                new SearchOptions { Filter = FilterString.Parse("filename = \"Math.cs\" AND extension = \"cs\" AND size_bytes > 0 AND modified_unix_ms > 0") });
            Assert.NotEmpty(byFileMeta);
            Assert.All(byFileMeta, hit => Assert.Equal("Math.cs", hit.Document.Fields!["filename"]));

            Assert.NotEmpty(filtered);
            Assert.All(filtered, hit => Assert.Equal("true", hit.Document.Fields!["is_test"]));
            Assert.All(filtered, hit => Assert.StartsWith("tests/", hit.DocumentId, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceCorpusCanBeLoadedUnchunkedForFileLevelEvaluation()
    {
        string root = NewTempCorpus();

        try
        {
            Write(root, "src/Feature.cs", "class Feature { string FileLevelSymbol() => \"ok\"; }");
            Write(root, "README.md", "# Readme\n\nworkspace docs");

            IReadOnlyList<SearchDocument> documents = CliProgram.LoadWorkspaceCorpus(
                root, chunkDocuments: false);

            Assert.Contains(documents, d => d.Id == "src/Feature.cs");
            Assert.Contains(documents, d => d.Id == "README.md");
            Assert.DoesNotContain(documents, d => d.Id.Contains('#', StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CliBenchmarkWorkspaceEvaluatesFileLevelPerSourceAndExportsARun()
    {
        string root = NewTempCorpus();

        try
        {
            Write(root, "src/Alpha.cs", "class Alpha { string AlphaToken() => \"alpha beta\"; }");
            Write(root, "src/Beta.cs", "class Beta { string BetaToken() => \"beta gamma\"; }");
            Write(root, "data/Delta.cs", "class Delta { string DeltaToken() => \"delta\"; }");
            Write(root, "queries.tsv", "q1\tAlphaToken\nq2\tBetaToken\n");
            Write(root, "qrels.tsv", "q1\tsrc/Alpha.cs\t2\nq2\tsrc/Beta.cs\t2\n");

            string runPath = Path.Combine(root, "run.trec");
            (int exit, string output) = RegressionTestSupport.Capture(() => CliProgram.Main(
            [
                "benchmark", root,
                "--workspace",
                "--exclude", "data",
                "--queries", Path.Combine(root, "queries.tsv"),
                "--qrels", Path.Combine(root, "qrels.tsv"),
                "--configs", "bm25",
                "--top-k", "3",
                "--run", runPath,
            ]));

            Assert.Equal(0, exit);
            Assert.Contains("nDCG@3", output, StringComparison.Ordinal);

            string run = File.ReadAllText(runPath);
            Assert.Contains("src/Alpha.cs", run, StringComparison.Ordinal);
            Assert.Contains("src/Beta.cs", run, StringComparison.Ordinal);
            Assert.DoesNotContain("data/Delta.cs", run, StringComparison.Ordinal);
            Assert.DoesNotContain("#", run, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CliBenchmarkRejectsWorkspaceOverridesWithoutWorkspaceFlag()
    {
        string root = NewTempCorpus();

        try
        {
            Write(root, "src/Alpha.cs", "class Alpha { }");
            Write(root, "queries.tsv", "q1\tAlpha\n");
            Write(root, "qrels.tsv", "q1\tsrc/Alpha.cs\t1\n");

            (int exit, string output) = RegressionTestSupport.Capture(() => CliProgram.Main(
            [
                "benchmark", root,
                "--exclude", "bin",
                "--queries", Path.Combine(root, "queries.tsv"),
                "--qrels", Path.Combine(root, "qrels.tsv"),
            ]));

            Assert.Equal(2, exit);
            Assert.Contains("require --workspace", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CliWorkspaceProfileRanksSourceBeforeTestFilesByDefault()
    {
        string root = NewTempCorpus();

        try
        {
            Write(root, "src/Token.cs", "class Token { string RefreshTokenRotation() => \"refresh token rotation\"; }");
            Write(root, "tests/TokenTests.cs",
                "class TokenTests { void RefreshToken() { refresh token test refresh token test refresh token; } }");

            (int exit, string output) = RegressionTestSupport.Capture(() =>
                CliProgram.Main(["search", root, "--query", "refresh token", "--top-k", "2"]));

            Assert.Equal(0, exit);
            int sourceIndex = output.IndexOf("src/Token.cs", StringComparison.Ordinal);
            int testIndex = output.IndexOf("tests/TokenTests.cs", StringComparison.Ordinal);
            Assert.True(sourceIndex >= 0, output);
            Assert.True(testIndex < 0 || sourceIndex < testIndex, output);
            Assert.Contains("BM25+", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CliSearchFindsSourceCodeSymbolsWithoutAnEmbeddingModel()
    {
        string root = NewTempCorpus();

        try
        {
            Write(root, "src/Feature.cs", "public sealed class Feature { public string UniqueSymbolName() => \"ok\"; }");

            (int exit, string output) = RegressionTestSupport.Capture(() =>
                CliProgram.Main(["search", root, "--query", "UniqueSymbolName", "--top-k", "3"]));

            Assert.Equal(0, exit);
            Assert.Contains("src/Feature.cs", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
