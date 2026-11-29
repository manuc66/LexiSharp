using System.Text.RegularExpressions;
using LexiSharp.Eval;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public sealed class IndexCacheTests
{
    [Fact]
    public void CacheRebuildsWhenCorpusContentChangesAtSameShape()
    {
        using var temp = TempDirectory.Create();
        string cache = Path.Combine(temp.Path, "index.bin");
        BeirDataset dataset = BeirDataset.Resolve("nfcorpus");

        _ = IndexCache.LoadOrBuild(cache, dataset, Corpus("alpha beta"), Tokenizer.Default, "default");
        InMemoryTextIndex reloaded = IndexCache.LoadOrBuild(cache, dataset, Corpus("gamma delta"), Tokenizer.Default, "default");

        Assert.Equal(0, reloaded.DocumentFrequency("alpha"));
        Assert.Equal(1, reloaded.DocumentFrequency("gamma"));
    }

    [Fact]
    public void CacheRebuildsWhenStampVersionChanges()
    {
        using var temp = TempDirectory.Create();
        string cache = Path.Combine(temp.Path, "index.bin");
        BeirDataset dataset = BeirDataset.Resolve("nfcorpus");

        _ = IndexCache.LoadOrBuild(cache, dataset, Corpus("alpha beta"), Tokenizer.Default, "default");
        string stamp = Regex.Replace(File.ReadAllText(cache + ".stamp"), @"version=\d+", "version=0", RegexOptions.CultureInvariant);
        File.WriteAllText(cache + ".stamp", stamp);

        InMemoryTextIndex reloaded = IndexCache.LoadOrBuild(cache, dataset, Corpus("alpha beta"), Tokenizer.Default, "default");

        Assert.Equal(1, reloaded.DocumentFrequency("alpha"));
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
