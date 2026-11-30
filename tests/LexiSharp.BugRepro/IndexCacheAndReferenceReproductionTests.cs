using System.Reflection;
using LexiSharp.Benchmarking;
using LexiSharp.Eval;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.BugRepro;

public sealed class IndexCacheAndReferenceReproductionTests
{
    [Fact]
    public void P0_01_IndexCache_MustNotReuseAnotherCorpus()
    {
        using var temp = new TestTemp();
        string cache = temp.File("index.bin");
        BeirDataset dataset = BeirDataset.Resolve("nfcorpus");

        _ = IndexCache.LoadOrBuild(cache, dataset, Corpus("alpha beta"), Tokenizer.Default, "default");
        InMemoryTextIndex reloaded = IndexCache.LoadOrBuild(cache, dataset, Corpus("gamma delta"), Tokenizer.Default, "default");

        Assert.Equal(0, reloaded.DocumentFrequency("alpha"));
    }

    [Fact]
    public void P0_02_EmptyPinnedReference_MustFail()
    {
        using var temp = new TestTemp();
        string path = temp.File("pins.json");
        File.WriteAllText(path, """{"schemaVersion":1}""");

        Assert.Throws<InvalidOperationException>(() => PinnedReference.Load(path));
    }

    [Fact]
    public void P0_03_ExplicitZeroQrel_MustRemainNonRelevant()
    {
        using var temp = new TestTemp();
        string queriesPath = temp.File("queries.json");
        string qrelsPath = temp.File("qrels.tsv");
        File.WriteAllText(queriesPath, """{"q1":"alpha"}""");
        File.WriteAllText(qrelsPath, "q1\ta.txt\t0\n");

        MethodInfo load = typeof(LexiSharp.Cli.Program).GetMethod("LoadQueries", BindingFlags.NonPublic | BindingFlags.Static)!;
        var queries = (IReadOnlyList<BenchmarkQuery>)load.Invoke(null, [queriesPath, qrelsPath, null])!;

        Assert.Empty(queries[0].RelevantDocumentIds);
        Assert.Empty(queries[0].GradedRelevance);
    }

    private static BeirCorpus Corpus(string text) => new()
    {
        Name = "nfcorpus",
        Documents = [new BeirDocument("d1", "", text)],
        Queries = [new BeirQuery("q1", "alpha")],
        TestRelevance = new Dictionary<string, IReadOnlyDictionary<string, double>>
        {
            ["q1"] = new Dictionary<string, double> { ["d1"] = 1 },
        },
    };
}
