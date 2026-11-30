using LexiSharp.Core;
using LexiSharp.Classification;
using LexiSharp.Expansion;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.BugRepro;

public sealed class CoreCorrectnessReproductionTests
{
    [Fact]
    public void P1_01_SegmentOverlay_ReplacementMustKeepPostings()
    {
        using var temp = new TestTemp();
        var store = new SegmentedTextIndex(temp.Path);
        store.Add(new SearchDocument("a", "alpha"));
        for (int i = 0; i < 8; i++)
            store.Add(new SearchDocument("beta" + i, "beta"));
        store.Add(new SearchDocument("b", "alpha beta"));

        store.Add(new SearchDocument("b", "alpha beta"));

        Assert.Equal(2, store.DocumentFrequency("alpha"));
        Assert.Equal(9, store.DocumentFrequency("beta"));
        Assert.Contains("b", ((ICandidateIndex)store).GetCandidateDocuments(["alpha"]).Select(document => document.Id));

        Assert.True(store.Remove("b"));
        store.Add(new SearchDocument("c", "alpha beta"));
        Assert.Equal(2, store.DocumentFrequency("alpha"));
        Assert.Equal(9, store.DocumentFrequency("beta"));
        Assert.Contains("c", ((ICandidateIndex)store).GetCandidateDocuments(["alpha"]).Select(document => document.Id));
    }

    [Fact]
    public void P1_02_ExcludedDocumentIdsMustApplyOnIdOnlyPath()
    {
        using var temp = new TestTemp();
        var store = new SegmentedTextIndex(temp.Path);
        store.Index([new SearchDocument("d1", "alpha"), new SearchDocument("d2", "alpha"), new SearchDocument("d3", "beta")]);
        var engine = new RankedTextSearchEngine(store, new Bm25Scorer());

        IReadOnlyList<SearchResult> hits = engine.Search("alpha", new SearchOptions(Limit: 10, ExcludedDocumentIds: new HashSet<string> { "d1" }));

        Assert.DoesNotContain(hits, hit => hit.DocumentId == "d1");
    }

    [Fact]
    public void P1_03_FuzzyMustPreserveRequiredProhibitedAndFieldSyntax()
    {
        var index = new LexiSharpIndex<SearchDocument>(o =>
        {
            o.EnableFuzzy = true;
            o.Scorer = new Bm25FScorer();
        });
        index.AddRange([
            new SearchDocument("d1", "alpha", TextFields: new Dictionary<string, string> { ["title"] = "omega" }),
            new SearchDocument("d2", "omega"),
            new SearchDocument("d3", "alpha omega"),
            new SearchDocument("d4", "other"),
        ]);

        var expandingIndex = new InMemoryTextIndex();
        expandingIndex.Index([new SearchDocument("d1", "alpha"), new SearchDocument("d2", "beta")]);
        var expanding = new ExpandingTextSearchEngine(
            new RankedTextSearchEngine(expandingIndex, new Bm25Scorer()),
            new GammaExpander());

        Assert.Multiple(() =>
        {
            Assert.Equal(["d1"], index.Search("+title:omega").Select(hit => hit.DocumentId));
            Assert.Equal(["d4"], index.Search("-omega").Select(hit => hit.DocumentId));
            Assert.Equal(["d2"], expanding.Search("-alpha").Select(hit => hit.DocumentId));
        });
    }

    [Fact]
    public void P1_04_ReformulatingMustPaginateAfterFusion()
    {
        var index = new InMemoryTextIndex();
        index.Index([
            new SearchDocument("d1", "alpha gamma"),
            new SearchDocument("d2", "alpha"),
            new SearchDocument("d3", "gamma"),
            new SearchDocument("d4", "alpha gamma"),
        ]);
        var inner = new RankedTextSearchEngine(index, new Bm25Scorer());
        var engine = new ReformulatingTextSearchEngine(inner, new MapCorrector("alpha", "gamma"));

        IReadOnlyList<SearchResult> full = engine.Search("alpha", new SearchOptions(Limit: 10));
        IReadOnlyList<SearchResult> page0 = engine.Search("alpha", new SearchOptions(Limit: 1, Offset: 0));
        IReadOnlyList<SearchResult> page1 = engine.Search("alpha", new SearchOptions(Limit: 1, Offset: 1));

        Assert.Equal(full[0].DocumentId, Assert.Single(page0).DocumentId);
        Assert.Equal(full[1].DocumentId, Assert.Single(page1).DocumentId);
    }

    [Fact]
    public void P1_05a_LazyPositionsMustSurviveFlatPostingBuild()
    {
        var index = new InMemoryTextIndex(storePositions: false);
        index.Index(Enumerable.Range(0, 10).Select(i => new SearchDocument("d" + i, "alpha beta")));
        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());

        Assert.Equal(10, engine.Search("alpha beta").Count);
        _ = index.TryGetTermFrequencyBound("alpha", out _);
        Assert.Equal(10, engine.Search("\"alpha beta\"").Count);
    }

    [Fact]
    public void P1_05b_ClearMustInvalidateLazyPositionCache()
    {
        var index = new InMemoryTextIndex(storePositions: false);
        index.Add(new SearchDocument("d", "alpha beta"));
        Assert.Equal([0], index.GetTermPositions("d", "alpha"));

        index.Clear();
        index.Add(new SearchDocument("d", "gamma alpha"));

        Assert.Equal([1], index.GetTermPositions("d", "alpha"));
    }

    [Fact]
    public void P1_06_GetTermsMustNotExposeMutableIndexStorage()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("d", "alpha"));

        ((List<string>)index.GetTerms("d")).Clear();
        index.Remove("d");

        Assert.Equal(0, index.DocumentFrequency("alpha"));
        Assert.Equal(0, index.VocabularySize);
    }

    [Fact]
    public void P1_07_KnnMustSizePoolsByOrdinalSpace()
    {
        var classifier = new NearestNeighborClassifier();
        classifier.Train(Enumerable.Range(0, 20).Select(i => new SearchDocument(
            i.ToString(), i % 2 == 0 ? "alpha" : "beta", Category: i % 2 == 0 ? "A" : "B")));
        foreach (string id in new[] { "1", "3", "5", "7" })
            classifier.Unlearn(new SearchDocument(id, "beta", Category: "B"));

        IReadOnlyList<ClassificationResult> result = classifier.Predict("alpha");

        Assert.NotEmpty(result);
        Assert.All(result, item => Assert.InRange(item.Probability, 0, 1));
    }

    [Fact]
    public void P1_08_OnlineRetrainMustKeepIncrementalExamples()
    {
        var recorder = new RecordingIncrementalClassifier();
        _ = OnlineClassificationEvaluator.Evaluate(
            () => recorder,
            [new SearchDocument("warm", "warm", Category: "A")],
            [
                new OnlineEvaluationExample(new SearchDocument("d1", "one", Category: "C"), 0),
                new OnlineEvaluationExample(new SearchDocument("d2", "two", Category: "B"), 1),
                new OnlineEvaluationExample(new SearchDocument("d3", "three", Category: "C"), 2),
            ],
            new OnlineEvaluationOptions { RetrainWhen = n => n % 2 == 0, BootstrapResamples = 1 });

        Assert.Equal(["warm", "d1", "d2"], recorder.TrainCalls[^1].Split(','));
    }

    [Fact]
    public void P1_09_ConformalOutOfRangeQuantileMustBeInfinite()
    {
        var distributions = new Dictionary<string, IReadOnlyList<ClassificationResult>>
        {
            ["cal"] = [new("A", 0.6), new("B", 0.4)],
            ["test"] = [new("A", 0.5), new("B", 0.5)],
        };
        var conformal = new ConformalClassifier<DistributionClassifier>(
            new DistributionClassifier(distributions),
            [new SearchDocument("cal", "cal", Category: "A")],
            alpha: 0.1,
            minCalibrationSize: 0);

        Assert.True(double.IsPositiveInfinity(conformal.Quantile));
        Assert.Equal(2, conformal.PredictSet("test").Count);
    }

    [Fact]
    public void P1_10_NullIndexMustKeepContextualExpansionNeutral()
    {
        var index = new InMemoryTextIndex();
        var inner = new RankedTextSearchEngine(index, new Bm25Scorer());
        inner.Index([new SearchDocument("1", "hello world"), new SearchDocument("2", "goodbye world")]);
        var engine = new ContextualExpansionSearchEngine(inner, new ConstantEvidenceScorer(), index: null, additionalRounds: 1);

        IReadOnlyList<SearchResult> hits = engine.Search("hello", new SearchOptions(Limit: 10));

        Assert.Equal(["1", "2"], hits.Select(hit => hit.DocumentId));
    }

    private sealed class GammaExpander : ITermExpander
    {
        public IReadOnlyCollection<ExpandedTerm> Expand(IReadOnlyList<string> terms) => [new ExpandedTerm("gamma", 1)];
    }

    private sealed class MapCorrector(string from, string to) : ITermCorrector
    {
        public string Name => "map";
        public IReadOnlyList<(string Term, double Weight)> Correct(string term) =>
            term == from ? [(to, 1.0)] : [(term, 1.0)];
    }

    private sealed class RecordingIncrementalClassifier : ITextClassifier, IIncrementalTextClassifier
    {
        public List<string> TrainCalls { get; } = [];
        public void Train(IEnumerable<SearchDocument> documents) => TrainCalls.Add(string.Join(',', documents.Select(document => document.Id)));
        public void Learn(SearchDocument document) { }
        public void Unlearn(SearchDocument document) { }
        public IReadOnlyList<ClassificationResult> Predict(string text, int limit = 3, IReadOnlySet<string>? excludedCategories = null) => [new("A", 1)];
        public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null) => "A";
    }

    private sealed class DistributionClassifier(IReadOnlyDictionary<string, IReadOnlyList<ClassificationResult>> distributions) : ITextClassifier
    {
        public void Train(IEnumerable<SearchDocument> documents) { }
        public IReadOnlyList<ClassificationResult> Predict(string text, int limit = 3, IReadOnlySet<string>? excludedCategories = null) => distributions[text];
        public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null) => distributions[text][0].Category;
    }

    private sealed class ConstantEvidenceScorer : IContextualEvidenceScorer
    {
        public string Name => "constant";
        public double Score(string query, SearchDocument candidate, IReadOnlyList<SearchResult> context) => 1;
    }
}
