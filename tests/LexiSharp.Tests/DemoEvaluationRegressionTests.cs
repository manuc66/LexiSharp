using LexiSharp.Core;
using LexiSharp.Demo;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>The demo evaluates the selected corpus and explains the lane the reader clicked.</summary>
public sealed class DemoEvaluationRegressionTests
{
    [Fact]
    public void ABeirCorpusIsCalibratedAndEvaluatedWithItsOwnQrels()
    {
        using var data = new RegressionTestSupport.TemporaryDirectory();
        string dataset = Path.Combine(data.Path, "scifact");
        Directory.CreateDirectory(Path.Combine(dataset, "qrels"));
        File.WriteAllText(Path.Combine(dataset, "corpus.jsonl"), """
            {"_id":"doc-1","title":"Bile salts","text":"bile salts emulsify dietary fat"}
            {"_id":"doc-2","title":"Neurons","text":"synaptic vesicles fuse with the membrane"}
            """);
        File.WriteAllText(Path.Combine(dataset, "queries.jsonl"), """
            {"_id":"q1","text":"bile salts"}
            {"_id":"q2","text":"synaptic vesicles"}
            """);
        File.WriteAllText(Path.Combine(dataset, "qrels", "test.tsv"), """
            query-id	corpus-id	score
            q1	doc-1	2
            q2	doc-2	1
            """);

        DemoCorpusSet corpus = DemoCorpusCatalog.Load("scifact", data.Path, "/nonexistent");
        Assert.Equal(2, corpus.EvaluationQueries!.Count);
        Assert.Equal(2, corpus.EvaluationQueries[0].Relevance["doc-1"]);

        using var service = new DemoSearchService(corpus, WordSegmentation.UnicodeWordBoundaries);
        double lexical = service.EvaluateSearch().Single(metric => metric.Lane == "lexical").NdcgAt5;

        // The built-in auth/IR qrels cannot retrieve either SciFact document. A perfect lexical
        // score here can only come from the selected corpus's own judgements.
        Assert.Equal(1.0, lexical, 12);
    }

    [Fact]
    public void AnUncalibratedBayesianLaneIsNamedAsAnRrfFallback()
    {
        using var service = new DemoSearchService(
            new DemoCorpusSet("test", "test", [new SearchDocument("doc", "body text")], ["body text"]),
            WordSegmentation.UnicodeWordBoundaries);

        LaneResult lane = service.Compare("body text", 1).Lanes.Single(entry => entry.Key == "bayesian");
        HitResult hit = Assert.Single(lane.Hits);
        ExplanationDto explanation = service.Explain("body text", "bayesian", hit.Id)!;

        Assert.Contains("RRF fallback", lane.Label, StringComparison.Ordinal);
        Assert.Contains("fallback", lane.Description, StringComparison.Ordinal);
        Assert.Equal("RRF fallback", explanation.Algorithm);
    }

    [Fact]
    public void LaneExplanationsUseTheClickedLanesFinalScoreAndMode()
    {
        DemoCorpusSet corpus = DemoCorpusCatalog.Load(DemoCorpusCatalog.BuiltIn, null, "/nonexistent");
        using var service = new DemoSearchService(corpus, WordSegmentation.UnicodeWordBoundaries);
        const string query = "refresh token";
        const string session = "explanation-test";

        service.Learn(query, "auth-refresh", session, global: true);
        service.Learn(query, "auth-refresh", session, global: false);
        CompareResponse comparison = service.Compare(query, 5, session);

        foreach (string key in new[]
                 {
                     "segment", "rerank", "mmr", "cascade", "bayesian",
                     "feedback-global", "feedback-session",
                 })
        {
            LaneResult lane = comparison.Lanes.Single(entry => entry.Key == key);
            Assert.NotEmpty(lane.Hits);
            HitResult hit = lane.Hits[0];
            ExplanationDto explanation = service.Explain(query, key, hit.Id, session)!;

            Assert.Equal(hit.Score, explanation.Total, 12);

            switch (key)
            {
                case "segment":
                    Assert.Equal("terms", explanation.Mode);
                    Assert.Contains(explanation.Stages, stage => stage.Stage == "score");
                    break;
                case "rerank" or "mmr" or "cascade":
                    Assert.Equal("rerank", explanation.Mode);
                    Assert.NotEmpty(explanation.Sources);
                    Assert.Contains(explanation.Stages, stage => stage.Stage == "rerank");
                    break;
                case "bayesian":
                    Assert.Equal("sources", explanation.Mode);
                    Assert.NotEmpty(explanation.Sources);
                    break;
                default:
                    Assert.Equal("boost", explanation.Mode);
                    Assert.Contains(explanation.Stages, stage => stage.Stage == "boost");
                    break;
            }
        }

        Assert.Null(service.Explain(query, "feedback-session", "auth-refresh"));
    }

    [Fact]
    public void ExplanationRendererDoesNotLabelEveryLaneAsRrfContributors()
    {
        string page = File.ReadAllText(Path.Combine(
            RegressionTestSupport.RepositoryRoot(), "samples", "LexiSharp.Demo", "wwwroot", "index.html"));

        Assert.DoesNotContain("mode <b>RRF contributors</b>", page, StringComparison.Ordinal);
        Assert.Contains("data.mode === \"rerank\"", page, StringComparison.Ordinal);
        Assert.Contains("feedback-boosted RRF", page, StringComparison.Ordinal);
    }

    [Fact]
    public void SearchPageWiresAutocompleteDropdownToTheSuggestEndpoint()
    {
        string page = File.ReadAllText(Path.Combine(
            RegressionTestSupport.RepositoryRoot(), "samples", "LexiSharp.Demo", "wwwroot", "index.html"));

        Assert.Contains("/api/suggest", page, StringComparison.Ordinal);
        Assert.Contains("id=\"suggestions\"", page, StringComparison.Ordinal);
        Assert.Contains("aria-autocomplete=\"list\"", page, StringComparison.Ordinal);
        Assert.Contains("role=\"listbox\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public void SearchPageWiresDidYouMeanToTheSuggestionEndpoint()
    {
        string page = File.ReadAllText(Path.Combine(
            RegressionTestSupport.RepositoryRoot(), "samples", "LexiSharp.Demo", "wwwroot", "index.html"));

        Assert.Contains("/api/did-you-mean", page, StringComparison.Ordinal);
        Assert.Contains("id=\"did-you-mean\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public void DisposingTheDemoRemovesItsPrivateSegmentStore()
    {
        DemoCorpusSet corpus = DemoCorpusCatalog.Load(DemoCorpusCatalog.BuiltIn, null, "/nonexistent");
        string directory;

        using (var service = new DemoSearchService(corpus, WordSegmentation.UnicodeWordBoundaries))
        {
            directory = service.SegmentDirectory;
            Assert.True(Directory.Exists(directory));
        }

        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void OnlineEvaluationDoesNotScoreItsWarmupDocuments()
    {
        DemoCorpusSet corpus = DemoCorpusCatalog.Load(DemoCorpusCatalog.BuiltIn, null, "/nonexistent");
        var service = new DemoClassificationService(corpus, WordSegmentation.UnicodeWordBoundaries);

        int evaluated = service.OnlineEvaluate().Documents;

        Assert.Equal(corpus.Documents.Count - 5, evaluated);
    }
}
