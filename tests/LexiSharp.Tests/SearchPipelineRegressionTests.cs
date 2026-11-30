using LexiSharp.Core;
using LexiSharp.Expansion;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public sealed class SearchPipelineRegressionTests
{
    [Fact]
    public void P1_02_ExcludedDocumentIdsAreHonoredOnTheIdOnlyPath()
    {
        using var temp = TempDirectory.Create();
        using var store = new SegmentedTextIndex(temp.Path);
        store.Index([
            new SearchDocument("d1", "alpha"),
            new SearchDocument("d2", "alpha"),
            new SearchDocument("d3", "beta"),
        ]);
        var engine = new RankedTextSearchEngine(store, new Bm25Scorer());

        IReadOnlyList<SearchResult> hits = engine.Search(
            "alpha",
            new SearchOptions(Limit: 10, ExcludedDocumentIds: new HashSet<string>(StringComparer.Ordinal) { "d1" }));

        Assert.Equal(["d2"], hits.Select(hit => hit.DocumentId));
    }

    [Fact]
    public void P1_03_FuzzyFacadePreservesQualifiersAndFieldScopes()
    {
        using var index = new LexiSharpIndex<SearchDocument>(options =>
        {
            options.EnableFuzzy = true;
            options.Scorer = new Bm25FScorer();
        });
        index.AddRange([
            new SearchDocument("d1", "alpha", TextFields: new Dictionary<string, string> { ["title"] = "omega" }),
            new SearchDocument("d2", "omega"),
            new SearchDocument("d3", "alpha omega"),
            new SearchDocument("d4", "other"),
        ]);

        Assert.Equal(["d1"], index.Search("+title:omega").Select(hit => hit.DocumentId));
        Assert.Equal(["d4"], index.Search("-omega").Select(hit => hit.DocumentId));
    }

    [Fact]
    public void P1_03_ExpansionDecoratorPreservesQualifiersAndFieldScopes()
    {
        var index = new InMemoryTextIndex();
        index.Index([
            new SearchDocument("d1", "alpha", TextFields: new Dictionary<string, string> { ["title"] = "omega" }),
            new SearchDocument("d2", "beta omega"),
        ]);
        var engine = new ExpandingTextSearchEngine(
            new RankedTextSearchEngine(index, new Bm25FScorer()),
            new GammaExpander());

        Assert.Equal(["d2"], engine.Search("-alpha").Select(hit => hit.DocumentId));
        Assert.Equal(["d1"], engine.Search("title:omega").Select(hit => hit.DocumentId));
    }

    [Fact]
    public void P1_04_ReformulatingCutsThePageAfterRrfFusion()
    {
        var index = new InMemoryTextIndex();
        index.Index([
            new SearchDocument("d1", "alpha gamma"),
            new SearchDocument("d2", "alpha"),
            new SearchDocument("d3", "gamma"),
            new SearchDocument("d4", "alpha gamma"),
        ]);
        var engine = new ReformulatingTextSearchEngine(
            new RankedTextSearchEngine(index, new Bm25Scorer()),
            new MapCorrector("alpha", "gamma"));

        IReadOnlyList<SearchResult> full = engine.Search("alpha", new SearchOptions(Limit: 10));
        IReadOnlyList<SearchResult> page0 = engine.Search("alpha", new SearchOptions(Limit: 1, Offset: 0));
        IReadOnlyList<SearchResult> page1 = engine.Search("alpha", new SearchOptions(Limit: 1, Offset: 1));

        Assert.Equal(4, full.Count);
        Assert.Equal(full.Take(2).Select(result => result.DocumentId), page0.Concat(page1).Select(result => result.DocumentId));
        Assert.Empty(engine.Search("alpha", new SearchOptions(Limit: 10, MinimumScore: 1)));
    }

    [Fact]
    public void P1_04_ReformulatingCutsThePageAfterBayesianFusion()
    {
        var index = new InMemoryTextIndex();
        index.Index([
            new SearchDocument("d1", "alpha gamma"),
            new SearchDocument("d2", "alpha"),
            new SearchDocument("d3", "gamma"),
            new SearchDocument("d4", "alpha gamma"),
        ]);
        var calibrator = CalibratedScoreConfidence.Fit(
            [(0.0, false), (10.0, true)],
            CalibrationMethod.PlattScaling);
        var engine = new ReformulatingTextSearchEngine(
            new RankedTextSearchEngine(index, new Bm25Scorer()),
            new MapCorrector("alpha", "gamma"),
            tokenizer: null,
            calibrator);

        IReadOnlyList<SearchResult> full = engine.Search("alpha", new SearchOptions(Limit: 10));
        IReadOnlyList<SearchResult> page = engine.Search("alpha", new SearchOptions(Limit: 1, Offset: 1));

        Assert.Equal(full[1].DocumentId, Assert.Single(page).DocumentId);
    }

    [Fact]
    public void P1_10_NullIndexKeepsContextualExpansionNeutral()
    {
        var index = new InMemoryTextIndex();
        var inner = new RankedTextSearchEngine(index, new Bm25Scorer());
        inner.Index([
            new SearchDocument("1", "hello world"),
            new SearchDocument("2", "goodbye world"),
        ]);
        var engine = new ContextualExpansionSearchEngine(
            inner,
            new ConstantEvidenceScorer(),
            index: null,
            additionalRounds: 1);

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

    private sealed class ConstantEvidenceScorer : IContextualEvidenceScorer
    {
        public string Name => "constant";
        public double Score(string query, SearchDocument candidate, IReadOnlyList<SearchResult> context) => 1;
    }
}
