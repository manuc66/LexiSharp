using System.Security.Cryptography;
using System.Text;
using LexiSharp.StaticEmbeddings;
using LexiSharp.WasmDemo;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// The browser demo's checkpoint loader: it rebuilds the directory layout of
/// <see cref="StaticEmbeddingModel"/> from file names so the same three files work whether they
/// are fetched over HTTP or picked with an <c>InputFile</c>.
/// </summary>
public sealed class WasmCheckpointTests
{
    private static string TinyFixtureDirectory =>
        Path.Combine(AppContext.BaseDirectory, "TestData", "static-embeddings", "tiny");

    [Fact]
    public void LoadsTheSameModelFromBytesAsFromTheDirectory()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["model.safetensors"] = ReadFixture("model.safetensors"),
            ["config.json"] = ReadFixture("config.json"),
            ["tokenizer.json"] = ReadFixture("tokenizer.json"),
        };

        StaticEmbeddingModel fromFiles = WasmCheckpoint.FromFiles(files);
        var fromDirectory = new StaticEmbeddingModel(TinyFixtureDirectory);

        Assert.Equal(fromDirectory.Name, fromFiles.Name);
        Assert.Equal(fromDirectory.Dimension, fromFiles.Dimension);
        Assert.Equal(fromDirectory.EmbeddingSignature, fromFiles.EmbeddingSignature);
        Assert.True(fromDirectory.GetEmbedding("hello renewing").Span
            .SequenceEqual(fromFiles.GetEmbedding("hello renewing").Span));
    }

    [Fact]
    public async Task AsyncLoaderAcceptsACachedTokenizerAndPrecomputedSignature()
    {
        byte[] safetensors = ReadFixture("model.safetensors");
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["model.safetensors"] = safetensors,
            ["config.json"] = ReadFixture("config.json"),
            ["tokenizer.json"] = ReadFixture("tokenizer.json"),
        };
        StaticEmbeddingTokenizer tokenizer = StaticEmbeddingTokenizer.FromDirectory(TinyFixtureDirectory);
        StaticEmbeddingTokenizer cached = StaticEmbeddingTokenizer.DeserializeBinary(tokenizer.SerializeBinary());
        StageReport report = new();
        Func<byte[], byte[], Task<string?>> hasher = (prefix, suffix) =>
        {
            byte[] combined = new byte[prefix.Length + safetensors.Length + suffix.Length];
            prefix.CopyTo(combined, 0);
            safetensors.CopyTo(combined, prefix.Length);
            suffix.CopyTo(combined, prefix.Length + safetensors.Length);
            return Task.FromResult<string?>(Convert.ToHexString(SHA256.HashData(combined)));
        };

        StaticEmbeddingModel model = await WasmCheckpoint.FromFilesAsync(files, report.OnStage, cached, hasher);
        var expected = new StaticEmbeddingModel(TinyFixtureDirectory);

        Assert.Equal(expected.EmbeddingSignature, model.EmbeddingSignature);
        Assert.True(expected.GetEmbedding("hello renewing").Span.SequenceEqual(model.GetEmbedding("hello renewing").Span));
        Assert.DoesNotContain("Parsing tokenizer…", report.Stages);
        Assert.Contains("Loading weights…", report.Stages);
    }

    private sealed class StageReport
    {
        public List<string> Stages { get; } = [];

        public Task OnStage(string stage)
        {
            Stages.Add(stage);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void AcceptsMixedCaseFileNamesAndFallsBackToVocabTxt()
    {
        string[] vocabulary =
        [
            "[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]",
            "hello", "world", "refresh", "token", "credentials",
            "renew", "new", "##ing", "##s", "cafe", "istanbul", "a",
        ];

        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Model.Safetensors"] = ReadFixture("model.safetensors"),
            ["CONFIG.JSON"] = ReadFixture("config.json"),
            ["VOCAB.TXT"] = Encoding.UTF8.GetBytes(string.Join('\n', vocabulary) + "\n"),
        };

        StaticEmbeddingModel model = WasmCheckpoint.FromFiles(files);
        var expected = new StaticEmbeddingModel(TinyFixtureDirectory);

        Assert.Equal(expected.Dimension, model.Dimension);
        Assert.Equal(expected.Tokenizer.UnknownId, model.Tokenizer.UnknownId);
        Assert.Equal(
            expected.Tokenizer.Tokenize("hello renewing"),
            model.Tokenizer.Tokenize("hello renewing"));
        Assert.True(expected.GetEmbedding("hello renewing").Span
            .SequenceEqual(model.GetEmbedding("hello renewing").Span));
    }

    [Fact]
    public void MissingFilesAreReportedByName()
    {
        var noWeights = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["config.json"] = ReadFixture("config.json"),
            ["tokenizer.json"] = ReadFixture("tokenizer.json"),
        };
        Assert.Contains(
            "model.safetensors",
            Assert.Throws<InvalidDataException>(() => WasmCheckpoint.FromFiles(noWeights)).Message);

        var noConfig = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["model.safetensors"] = ReadFixture("model.safetensors"),
            ["tokenizer.json"] = ReadFixture("tokenizer.json"),
        };
        Assert.Contains(
            "config.json",
            Assert.Throws<InvalidDataException>(() => WasmCheckpoint.FromFiles(noConfig)).Message);

        var noTokenizer = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["model.safetensors"] = ReadFixture("model.safetensors"),
            ["config.json"] = ReadFixture("config.json"),
        };
        Assert.Contains(
            "tokenizer",
            Assert.Throws<InvalidDataException>(() => WasmCheckpoint.FromFiles(noTokenizer)).Message);
    }

    [Fact]
    public void DemoCheckpointIsPinnedToACommitOnHuggingFace()
    {
        Assert.Equal("minishlab/potion-base-8M", WasmCheckpoint.DemoRepository);
        Assert.Matches("^[0-9a-f]{40}$", WasmCheckpoint.DemoRevision);
        Assert.Equal(
            new[] { "config.json", "tokenizer.json", "model.safetensors" },
            WasmCheckpoint.DemoFiles);

        foreach (string fileName in WasmCheckpoint.DemoFiles)
        {
            Uri url = WasmCheckpoint.FileUrl(
                WasmCheckpoint.DemoRepository, WasmCheckpoint.DemoRevision, fileName);

            Assert.Equal(
                $"https://huggingface.co/minishlab/potion-base-8M/resolve/{WasmCheckpoint.DemoRevision}/{fileName}",
                url.AbsoluteUri);
        }
    }

    [Fact]
    public void MultilingualDemoCheckpointIsPinnedToACommitOnHuggingFace()
    {
        Assert.Equal("minishlab/blink-multilingual-64M-int8", WasmCheckpoint.MultilingualDemoRepository);
        Assert.Matches("^[0-9a-f]{40}$", WasmCheckpoint.MultilingualDemoRevision);
        Assert.Equal(
            new[] { "config.json", "tokenizer.json", "model.safetensors" },
            WasmCheckpoint.MultilingualDemoFiles);

        foreach (string fileName in WasmCheckpoint.MultilingualDemoFiles)
        {
            Uri url = WasmCheckpoint.FileUrl(
                WasmCheckpoint.MultilingualDemoRepository, WasmCheckpoint.MultilingualDemoRevision, fileName);

            Assert.Equal(
                $"https://huggingface.co/minishlab/blink-multilingual-64M-int8/resolve/{WasmCheckpoint.MultilingualDemoRevision}/{fileName}",
                url.AbsoluteUri);
        }
    }

    [Fact]
    public void ResolvesThePinnedDemoKeysAndLeavesServedFoldersAlone()
    {
        Assert.True(WasmCheckpoint.TryResolveDemo("hf", out string repository, out string revision, out IReadOnlyList<string> files));
        Assert.Equal(WasmCheckpoint.DemoRepository, repository);
        Assert.Equal(WasmCheckpoint.DemoRevision, revision);
        Assert.Equal(WasmCheckpoint.DemoFiles, files);

        Assert.True(WasmCheckpoint.TryResolveDemo("HF-MULTILINGUAL", out repository, out revision, out files));
        Assert.Equal(WasmCheckpoint.MultilingualDemoRepository, repository);
        Assert.Equal(WasmCheckpoint.MultilingualDemoRevision, revision);
        Assert.Equal(WasmCheckpoint.MultilingualDemoFiles, files);

        Assert.False(WasmCheckpoint.TryResolveDemo("models/potion-base-8M", out repository, out revision, out files));
        Assert.False(WasmCheckpoint.TryResolveDemo(null, out _, out _, out _));
        Assert.Equal(string.Empty, repository);
        Assert.Equal(string.Empty, revision);
        Assert.Empty(files);
    }

    [Fact]
    public void LoadsTheMultilingualFixtureFromBytes()
    {
        string directory = Path.Combine(
            AppContext.BaseDirectory, "TestData", "static-embeddings", "multilingual-unigram");
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["model.safetensors"] = File.ReadAllBytes(Path.Combine(directory, "model.safetensors")),
            ["config.json"] = File.ReadAllBytes(Path.Combine(directory, "config.json")),
            ["tokenizer.json"] = File.ReadAllBytes(Path.Combine(directory, "tokenizer.json")),
        };

        StaticEmbeddingModel fromFiles = WasmCheckpoint.FromFiles(files);
        var fromDirectory = new StaticEmbeddingModel(directory);

        Assert.Equal(fromDirectory.EmbeddingSignature, fromFiles.EmbeddingSignature);
        Assert.Equal(fromDirectory.Tokenizer.Tokenize("Hello, world!"), fromFiles.Tokenizer.Tokenize("Hello, world!"));
        Assert.True(fromDirectory.GetEmbedding("Hello, world!").Span
            .SequenceEqual(fromFiles.GetEmbedding("Hello, world!").Span));
    }

    [Fact]
    public void RepositoryMustBeOwnerSlashName()
    {
        Assert.Throws<ArgumentException>(() => WasmCheckpoint.FileUrl("potion-base-8M", "rev", "config.json"));
        Assert.Throws<ArgumentException>(() => WasmCheckpoint.FileUrl("owner/", "rev", "config.json"));
        Assert.Throws<ArgumentException>(() => WasmCheckpoint.FileUrl("a/b/c", "rev", "config.json"));
        Assert.Throws<ArgumentException>(() => WasmCheckpoint.FileUrl("owner/name", " ", "config.json"));
    }

    private static byte[] ReadFixture(string name) =>
        File.ReadAllBytes(Path.Combine(TinyFixtureDirectory, name));
}
