using LexiSharp.Core;
using LexiSharp.Eval;
using Xunit;

namespace LexiSharp.BugRepro;

public sealed class HarnessCorrectnessReproductionTests
{
    [Fact]
    public void CLI_012_RerankCacheMustRejectNonFiniteScores()
    {
        using var temp = new TestTemp();
        string path = temp.File("rerank-cache.tsv");
        File.WriteAllText(path, "query\tdoc\tNaN\nquery\tdoc2\tInfinity\n");
        using var cache = new CachedReranker(new PassthroughReranker(), path, readOnly: true);

        Assert.Equal(0, cache.Loaded);
        Assert.Equal(2, cache.Unreadable);
    }

    private sealed class PassthroughReranker : LexiSharp.Eval.IReranker
    {
        public IReadOnlyList<(string DocumentId, float Score)> Rerank(string query, IReadOnlyList<SearchDocument> candidates) =>
            candidates.Select(document => (document.Id, 0f)).ToArray();
    }
}
