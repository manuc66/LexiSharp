using System.Reflection;
using System.Text.Json;
using LexiSharp;
using LexiSharp.AspNetCore;
using LexiSharp.Core;
using LexiSharp.Onnx;
using LexiSharp.Postgres;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LexiSharp.BugRepro;

public sealed class IntegrationCorrectnessReproductionTests
{
    private static string Fixture(string name) => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "LexiSharp.Onnx.Tests", "fixtures", name));

    [Fact]
    public void PG_005_WordPieceMustEmitOneUnknownForWholeWord()
    {
        var tokenizer = new BertWordPieceTokenizer(["[PAD]", "[UNK]", "[CLS]", "[SEP]", "play"]);

        Assert.Equal([4, 1], tokenizer.WordPieceIds("playing"));
    }

    [Fact]
    public void PG_006_SentencePieceFingerprintMustIncludeIdMap()
    {
        var plusOne = new SentencePieceOnnxTokenizer(Fixture("tiny-sp.model"), new SentencePieceOnnxTokenizerOptions { IdMap = id => id + 1 });
        var plusTwo = new SentencePieceOnnxTokenizer(Fixture("tiny-sp.model"), new SentencePieceOnnxTokenizerOptions { IdMap = id => id + 2 });

        Assert.NotEqual(plusOne.Fingerprint, plusTwo.Fingerprint);
    }

    [Fact]
    public void PG_007_OnnxSignatureMustNotCollideOnPrefixes()
    {
        var tokenizer = new BertWordPieceTokenizer(Fixture("vocab.txt"));
        using var first = new OnnxTextEncoder(new OnnxTextEncoderOptions
        {
            ModelPath = Fixture("tiny-encoder.onnx"), Tokenizer = tokenizer, Pooling = OnnxPooling.Mean,
            QueryPrefix = "a|b", PassagePrefix = "c",
        });
        using var second = new OnnxTextEncoder(new OnnxTextEncoderOptions
        {
            ModelPath = Fixture("tiny-encoder.onnx"), Tokenizer = tokenizer, Pooling = OnnxPooling.Mean,
            QueryPrefix = "a", PassagePrefix = "b|c",
        });

        Assert.NotEqual(first.EmbeddingSignature, second.EmbeddingSignature);
    }

    [Fact]
    public async Task PG_008_QueuedOnnxCancellationMustCompletePromptly()
    {
        Type schedulerType = typeof(OnnxTextEncoder).Assembly.GetType("LexiSharp.Onnx.OnnxInferenceScheduler")!;
        object scheduler = Activator.CreateInstance(schedulerType, 1, 1)!;
        MethodInfo enqueue = schedulerType.GetMethod("EnqueueAsync")!.MakeGenericMethod(typeof(int));
        using var started = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        try
        {
            Task<int> first = Enqueue(scheduler, () => { started.Set(); release.Wait(); return 1; }, CancellationToken.None);
            started.Wait();
            using var cts = new CancellationTokenSource();
            Task<int> second = Enqueue(scheduler, () => 2, cts.Token);
            cts.Cancel();

            Task winner = await Task.WhenAny(second, Task.Delay(250));
            Assert.Same(second, winner);
            release.Set();
            await first;
            try { await second; } catch (OperationCanceledException) { }
        }
        finally
        {
            release.Set();
            ((IDisposable)scheduler).Dispose();
        }
    }

    [Fact]
    public async Task PG_009_HttpRouteMustBindHighlightSnippetControls()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        var index = new LexiSharpIndex<SearchDocument>();
        index.Add(new SearchDocument("d", "alpha beta gamma"));
        builder.Services.AddSingleton(index);
        var app = builder.Build();
        app.MapLexiSharpSearch<SearchDocument>();
        await app.StartAsync();
        try
        {
            var client = app.GetTestClient();
            HttpResponseMessage response = await client.GetAsync("/search?q=alpha&highlight=true&highlightMaxSnippets=0&highlightPadding=0");
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(0, body.RootElement.GetProperty("hits")[0].GetProperty("snippets").GetArrayLength());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public void PG_010_SparseVocabularyCoordinatesMustFitDimension()
    {
        var construct = () => new PostgresSparseSearchEngine(
            "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=lexisharp;Timeout=1",
            new FakeSparse(),
            new PostgresSparseOptions
            {
                AutoCreateSchema = false,
                Vocabulary = new Dictionary<string, int> { ["term"] = 5 },
                Dimension = 3,
            });

        Assert.Throws<ArgumentException>(construct);
    }

    private static Task<int> Enqueue(object scheduler, Func<int> work, CancellationToken cancellationToken)
    {
        MethodInfo method = scheduler.GetType().GetMethod("EnqueueAsync")!.MakeGenericMethod(typeof(int));
        return (Task<int>)method.Invoke(scheduler, [work, cancellationToken])!;
    }

    private sealed class FakeSparse : ISparseEmbeddingProvider
    {
        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(string text, EmbeddingUse use, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, float>>(new Dictionary<string, float> { ["term"] = 1f });
    }
}
