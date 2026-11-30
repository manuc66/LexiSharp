using LexiSharp.Core;
using LexiSharp.Hybrid;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public sealed class HybridAndRerankerRegressionTests
{
    [Fact]
    public void CORE_008_HybridIndexMaterializesASingleUseEnumerableOnce()
    {
        var firstIndex = new InMemoryTextIndex();
        var secondIndex = new InMemoryTextIndex();
        var hybrid = new HybridTextSearchEngine([
            new RankedTextSearchEngine(firstIndex, new Bm25Scorer()),
            new RankedTextSearchEngine(secondIndex, new TfIdfScorer()),
        ]);
        var documents = new SingleUseEnumerable([new SearchDocument("d", "alpha")]);

        hybrid.Index(documents);

        Assert.Equal(1, firstIndex.Count);
        Assert.Equal(1, secondIndex.Count);
    }

    [Fact]
    public void CORE_018_CrossEncodersRejectNanMinimumScore()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new CrossEncoderReranker(new ConstantCrossEncoder(), minimumScore: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new AsyncCrossEncoderReranker(new ConstantAsyncCrossEncoder(), minimumScore: double.NaN));
    }

    private sealed class SingleUseEnumerable(IReadOnlyList<SearchDocument> items) : IEnumerable<SearchDocument>
    {
        private bool _enumerated;

        public IEnumerator<SearchDocument> GetEnumerator()
        {
            if (_enumerated)
                throw new InvalidOperationException("enumerated twice");

            _enumerated = true;
            return ((IEnumerable<SearchDocument>)items).GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class ConstantCrossEncoder : ICrossEncoderScorer
    {
        public string Name => "constant";
        public double Score(string query, SearchDocument document) => 0.25;
    }

    private sealed class ConstantAsyncCrossEncoder : IAsyncCrossEncoderScorer
    {
        public string Name => "constant";
        public Task<double> ScoreAsync(string query, SearchDocument document, CancellationToken cancellationToken = default) =>
            Task.FromResult(0.25);
    }
}
