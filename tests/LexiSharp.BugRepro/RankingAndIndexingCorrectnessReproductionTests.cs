using LexiSharp.Core;
using LexiSharp.Hybrid;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.BugRepro;

public sealed class RankingAndIndexingCorrectnessReproductionTests
{
    [Fact]
    public void CORE_007_QueryLikelihoodPlanMustMatchScoreForRepeatedTerms()
    {
        var index = new InMemoryTextIndex();
        index.Index([new SearchDocument("d1", "alpha"), new SearchDocument("d2", "alpha beta")]);
        var scorer = new QueryLikelihoodScorer();
        var engine = new RankedTextSearchEngine(index, scorer);
        string[] repeated = ["alpha", "alpha"];

        double direct = scorer.Score("d1", repeated, index);
        double searched = engine.Search("alpha alpha").Single(hit => hit.DocumentId == "d1").Score;

        Assert.Equal(direct, searched, 12);
    }

    [Fact]
    public void CORE_008_HybridIndexMustMaterializeSingleUseEnumerable()
    {
        var firstIndex = new InMemoryTextIndex();
        var secondIndex = new InMemoryTextIndex();
        var first = new RankedTextSearchEngine(firstIndex, new Bm25Scorer());
        var second = new RankedTextSearchEngine(secondIndex, new TfIdfScorer());
        var hybrid = new HybridTextSearchEngine([first, second]);
        var documents = new SingleUseEnumerable([new SearchDocument("d", "alpha")]);

        hybrid.Index(documents);

        Assert.Equal(1, firstIndex.Count);
        Assert.Equal(1, secondIndex.Count);
    }

    [Fact]
    public void CORE_009_SymbolTermsMustWorkInFlatSegmentation()
    {
        var tokenizer = new Tokenizer(new TokenizerOptions { SymbolTerms = "©", KeepSingleCharTerms = true });

        Assert.Equal(["a", "©", "b"], tokenizer.Tokenize("a©b"));
    }

    [Fact]
    public void CORE_010_CustomStopWordsMustBeCaseInsensitive()
    {
        var tokenizer = new Tokenizer(new TokenizerOptions
        {
            RemoveStopWords = true,
            StopWords = new HashSet<string>(StringComparer.Ordinal) { "THE" },
        });

        Assert.Equal(["cat"], tokenizer.Tokenize("THE cat"));
    }

    [Fact]
    public void CORE_011_EmptyNamedTextFieldMustBeRejected()
    {
        var index = new InMemoryTextIndex();
        var document = new SearchDocument("d", "body", TextFields: new Dictionary<string, string> { [""] = "title" });

        Assert.Throws<ArgumentException>(() => index.Add(document));
    }

    [Fact]
    public void CORE_012_CandidateEstimateMustHonorLiteralQueryMode()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("d", "alpha"));
        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());

        long estimate = engine.EstimateCandidateCount("-alpha", new SearchOptions(ParseQuerySyntax: false));

        Assert.Equal(1, estimate);
    }

    [Fact]
    public void CORE_013_TelemetryMustCountScoredDocuments()
    {
        var index = new InMemoryTextIndex();
        index.Index([
            new SearchDocument("d1", "alpha beta"),
            new SearchDocument("d2", "alpha"),
            new SearchDocument("d3", "beta"),
        ]);
        var metrics = new InMemoryRetrievalMetrics();
        var engine = new RankedTextSearchEngine(index, new BooleanScorer(BooleanMatch.AllTerms), telemetry: new RetrievalTelemetry(metrics: metrics));

        engine.Search("alpha beta");

        StageRetrievalMetrics candidates = metrics.Snapshot().Stages.Single(stage => stage.Stage == "candidates");
        Assert.Equal(3, candidates.LastItemCount);
    }

    [Fact]
    public void CORE_014_EceBootstrapIntervalMustMeasureEceNotMae()
    {
        var predictions = Enumerable.Repeat(0.5, 1000).ToArray();
        var outcomes = Enumerable.Repeat(1.0, 500).Concat(Enumerable.Repeat(0.0, 500)).ToArray();

        CalibrationReport report = CalibrationMetrics.Evaluate(predictions, outcomes, bins: 10, resamples: 200);

        Assert.Equal(0, report.ExpectedCalibrationError, 12);
        Assert.True(report.EceLower < 0.15, $"ECE lower bound was {report.EceLower:R}");
    }

    [Fact]
    public void CORE_015_NonFiniteScoresMustNotLookConfident()
    {
        Assert.Equal(0, ScoreConfidence.Compute([double.PositiveInfinity])[0]);
        Assert.Equal(0, ScoreConfidence.Compute([double.PositiveInfinity, 1], ScoreConfidenceMethod.ZScore)[0]);
    }

    [Fact]
    public void CORE_016_SumNormalizerMustNotOverflowFiniteScores()
    {
        SearchResult[] results = [new("a", double.MaxValue, new SearchDocument("a", "a")), new("b", double.MaxValue, new SearchDocument("b", "b"))];

        ScoreNormalization normalization = new SumScoreNormalizer().Measure(results);

        Assert.True(double.IsFinite(normalization.Scale));
        Assert.True(normalization.Apply(double.MaxValue) > 0);
    }

    [Fact]
    public void CORE_017_NdcgMustRemainFiniteForLargeFiniteRelevance()
    {
        double ndcg = RetrievalMetrics.NdcgAtK(["d"], new Dictionary<string, double> { ["d"] = 1024 }, 1);

        Assert.Equal(1, ndcg, 12);
    }

    [Fact]
    public void CORE_018_CrossEncodersMustRejectNanMinimumScore()
    {
        var scorer = new ConstantCrossEncoder();

        Assert.Throws<ArgumentOutOfRangeException>(() => new CrossEncoderReranker(scorer, minimumScore: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AsyncCrossEncoderReranker(new ConstantAsyncCrossEncoder(), minimumScore: double.NaN));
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
        public Task<double> ScoreAsync(string query, SearchDocument document, CancellationToken cancellationToken = default) => Task.FromResult(0.25);
    }
}
