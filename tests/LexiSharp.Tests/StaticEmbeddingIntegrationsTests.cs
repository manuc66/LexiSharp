using LexiSharp.Benchmarking;
using LexiSharp.Core;
using LexiSharp.Demo;
using LexiSharp.Eval;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.StaticEmbeddings;
using Xunit;
using CliProgram = LexiSharp.Cli.Program;
using EvalProgram = LexiSharp.Eval.Program;

namespace LexiSharp.Tests;

/// <summary>
/// Model2Vec is wired into the repository's existing seams — CLI search and benchmark, the demos,
/// the evaluation harness — and not only into the MCP server. These tests pin the wiring through
/// the public entry points, using the tiny fixture model so no real checkpoint is required.
/// </summary>
[Collection("segment-cli")]
public sealed class StaticEmbeddingIntegrationsTests
{
    private static string TinyFixtureDirectory =>
        Path.Combine(AppContext.BaseDirectory, "TestData", "static-embeddings", "tiny");

    [Fact]
    public void CliSearchAddsAHybridLaneWhenGivenAModel()
    {
        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);
        File.WriteAllText(Path.Combine(temp.Path, "auth.md"), "# Auth\n\nrefresh token credentials\n");
        File.WriteAllText(Path.Combine(temp.Path, "greeting.md"), "# Greeting\n\nhello world\n");

        (int exit, string output) = RegressionTestSupport.Capture(() =>
            CliProgram.Main(["search", temp.Path, "--query", "refresh token", "--model", TinyFixtureDirectory]));

        Assert.Equal(0, exit);
        Assert.Contains("hybrid BM25 + Model2Vec(4)", output, StringComparison.Ordinal);
        Assert.DoesNotContain("(no matches)", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() =>
            CliProgram.Main(["search", temp.Path, "--query", "refresh token"]));
        Assert.Equal(0, exit);
        Assert.Contains("lexical only", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() =>
            CliProgram.Main(["search", temp.Path, "--query", "x", "--model", "../escape"]));
        Assert.Equal(2, exit);
        Assert.Contains("Path must not contain", output, StringComparison.Ordinal);
    }

    [Fact]
    public void CliSearchCanRunTheDenseLaneAloneFromAModel()
    {
        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);
        File.WriteAllText(Path.Combine(temp.Path, "auth.md"), "# Auth\n\nrefresh token credentials\n");
        File.WriteAllText(Path.Combine(temp.Path, "greeting.md"), "# Greeting\n\nhello world\n");

        (int exit, string output) = RegressionTestSupport.Capture(() => CliProgram.Main(
            ["search", temp.Path, "--query", "refresh token", "--model", TinyFixtureDirectory, "--mode", "dense"]));

        Assert.Equal(0, exit);
        Assert.Contains("dense Model2Vec(4)", output, StringComparison.Ordinal);
        Assert.Contains("auth.md", output, StringComparison.Ordinal);
        Assert.Contains("1.", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() => CliProgram.Main(
            ["search", temp.Path, "--query", "refresh token", "--model", TinyFixtureDirectory, "--mode", "lexical"]));
        Assert.Equal(0, exit);
        Assert.Contains("lexical only", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() => CliProgram.Main(
            ["search", temp.Path, "--query", "refresh token", "--mode", "dense"]));
        Assert.Equal(2, exit);
        Assert.Contains("requires --model", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() => CliProgram.Main(
            ["search", temp.Path, "--query", "refresh token", "--model", TinyFixtureDirectory, "--mode", "bogus"]));
        Assert.Equal(2, exit);
        Assert.Contains("Unknown --mode", output, StringComparison.Ordinal);
    }

    [Fact]
    public void CliBenchmarkRunsStaticAndHybridStaticConfigsWithAModel()
    {
        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);
        string corpus = Path.Combine(temp.Path, "corpus");
        Directory.CreateDirectory(corpus);
        File.WriteAllText(Path.Combine(corpus, "d1.txt"), "refresh token credentials");
        File.WriteAllText(Path.Combine(corpus, "d2.txt"), "hello world");
        string queries = Path.Combine(temp.Path, "queries.tsv");
        File.WriteAllText(queries, "q1\trefresh token\n");
        string qrels = Path.Combine(temp.Path, "qrels.tsv");
        File.WriteAllText(qrels, "q1\td1\t1\n");

        (int exit, string output) = RegressionTestSupport.Capture(() => CliProgram.Main(
        [
            "benchmark", corpus, "--queries", queries, "--qrels", qrels,
            "--configs", "static,hybrid-static", "--model", TinyFixtureDirectory,
        ]));

        Assert.Equal(0, exit);
        Assert.Contains("Dense Model2Vec(4)", output, StringComparison.Ordinal);
        Assert.Contains("Hybrid BM25+Model2Vec(4) RRF", output, StringComparison.Ordinal);

        (exit, output) = RegressionTestSupport.Capture(() => CliProgram.Main(
            ["benchmark", corpus, "--queries", queries, "--qrels", qrels, "--configs", "static"]));
        Assert.Equal(2, exit);
        Assert.Contains("require --model", output, StringComparison.Ordinal);
    }

    [Fact]
    public void BenchmarkConfigDenseAndHybridDenseAcceptAnyEmbeddingProvider()
    {
        var model = new StaticEmbeddingModel(TinyFixtureDirectory);
        IReadOnlyList<SearchDocument> corpus =
        [
            new SearchDocument("d1", "refresh token credentials"),
            new SearchDocument("d2", "hello world"),
        ];
        IReadOnlyList<BenchmarkQuery> queries =
        [
            new BenchmarkQuery("q1", "refresh token", ["d1"]),
            new BenchmarkQuery("q2", "hello world", ["d2"]),
        ];

        var results = CorpusBenchmark.Run(
            corpus,
            queries,
            [BenchmarkConfig.Dense(model), BenchmarkConfig.HybridDense(model)]);

        Assert.Equal(["Dense Model2Vec(4)", "Hybrid BM25+Model2Vec(4) RRF"], results.Select(result => result.Name));
        Assert.All(results, result =>
        {
            Assert.Equal(2, result.JudgedQueries);
            Assert.InRange(result.Metrics.RecallAtK, 0, 1);
        });

        Assert.Throws<ArgumentNullException>(() => BenchmarkConfig.Dense(null!));
        Assert.Throws<ArgumentNullException>(() => BenchmarkConfig.HybridDense(null!));
    }

    [Fact]
    public void DemoUsesTheSuppliedModelForDenseMmrAndClassificationLanes()
    {
        var corpus = DemoCorpusCatalog.Load(DemoCorpusCatalog.BuiltIn, null, "/nonexistent");
        var model = new StaticEmbeddingModel(TinyFixtureDirectory);

        using var defaultService = new DemoSearchService(corpus, WordSegmentation.UnicodeWordBoundaries);
        LaneResult defaultDense = defaultService.Compare("refresh token", 5).Lanes.Single(lane => lane.Key == "dense");
        Assert.Equal("Dense · hashing embedding", defaultDense.Label);
        Assert.Null(defaultService.EmbeddingSignature);
        Assert.Equal("Hashing(512)", defaultService.EmbeddingProviderName);

        using var service = new DemoSearchService(corpus, WordSegmentation.UnicodeWordBoundaries, model);
        CompareResponse comparison = service.Compare("refresh token", 5);
        LaneResult dense = comparison.Lanes.Single(lane => lane.Key == "dense");
        LaneResult mmr = comparison.Lanes.Single(lane => lane.Key == "mmr");

        Assert.Contains("Model2Vec(4)", dense.Label, StringComparison.Ordinal);
        Assert.Contains("Model2Vec(4)", dense.Description, StringComparison.Ordinal);
        Assert.Contains("Model2Vec(4)", mmr.Description, StringComparison.Ordinal);
        Assert.NotEmpty(dense.Hits);
        Assert.Equal("Model2Vec(4)", service.EmbeddingProviderName);
        Assert.Equal(4, service.EmbeddingDimension);
        Assert.Equal(model.EmbeddingSignature, service.EmbeddingSignature);

        var classification = new DemoClassificationService(corpus, WordSegmentation.UnicodeWordBoundaries, model);
        ClassificationResponse classified = classification.Classify("refresh token");
        Assert.NotEmpty(classified.Centroid);
        Assert.NotEmpty(classified.NearestNeighbor);
    }

    [Fact]
    public void EvaluationAddsStaticRowsWhenAModelIsSupplied()
    {
        var corpus = new BeirCorpus
        {
            Name = "test",
            Documents =
            [
                new BeirDocument("d1", "Auth", "refresh token credentials"),
                new BeirDocument("d2", "Greeting", "hello world"),
            ],
            Queries =
            [
                new BeirQuery("q1", "refresh token"),
                new BeirQuery("q2", "hello world"),
            ],
            TestRelevance = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.Ordinal)
            {
                ["q1"] = new Dictionary<string, double>(StringComparer.Ordinal) { ["d1"] = 1 },
                ["q2"] = new Dictionary<string, double>(StringComparer.Ordinal) { ["d2"] = 1 },
            },
        };
        var index = new InMemoryTextIndex();
        index.Index(Evaluation.BuildDocuments(corpus));

        var model = new StaticEmbeddingModel(TinyFixtureDirectory);
        var (results, _, _, _) = Evaluation.Run(
            corpus, index, topK: 10, limit: null, Tokenizer.Default,
            tuned: false, jobs: 4, staticEmbeddings: model);

        string[] names = results.Select(result => result.Name).ToArray();
        Assert.Contains("Dense Model2Vec(4)", names);
        Assert.Contains("Hybrid BM25+Model2Vec(4) RRF", names);
        Assert.All(
            results.Where(result => result.Name.Contains("Model2Vec(4)", StringComparison.Ordinal)),
            result =>
            {
                Assert.Equal(2, result.Queries);
                Assert.InRange(result.NdcgAt10, 0, 1);
            });
    }

    [Fact]
    public async Task EvalFailsOnAMissingStaticModelBeforeTouchingADataset()
    {
        using var temp = new RegressionTestSupport.TemporaryDirectory();
        string missing = Path.Combine(temp.Path, "missing-model");

        (int exit, string output) = await RegressionTestSupport.CaptureAsync(() =>
            EvalProgram.Main(["--dataset", "scifact", "--data", temp.Path, "--static-model", missing]));

        Assert.Equal(1, exit);
        Assert.Contains("Model directory not found", output, StringComparison.Ordinal);
    }
}
