using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Covers the standalone <see cref="Bm25Reranker"/> and the corpus statistics it can reuse:
/// BM25 over an arbitrary shortlist whose documents never had to pass through an index, with
/// the same arithmetic as <see cref="Bm25Scorer"/> when the statistics describe the same corpus.
/// </summary>
public class Bm25RerankerTests
{
    private static SearchResult R(string id, string text, double score = 1.0) =>
        new(id, score, new SearchDocument(id, text));

    private static readonly string[] QueryTerms = Tokenizer.Default.Tokenize("alpha beta").ToArray();

    [Fact]
    public void Rerank_RanksByBm25_AndReplacesScores()
    {
        var candidates = new[]
        {
            R("no-match", "gamma delta", 10),
            R("long", "alpha alpha alpha beta gamma delta", 2),
            R("short", "alpha beta", 1),
        };

        var reranker = new Bm25Reranker();
        var results = reranker.Rerank("alpha beta", candidates);

        Assert.Equal(["short", "long"], results.Select(r => r.DocumentId).ToArray());
        Assert.All(results, r => Assert.True(r.Score > 0));
        Assert.True(results[0].Score > results[1].Score);

        // The same documents in an index, scored by the library's BM25, produce the same numbers
        // to double precision: the reranker is the verified formula, not a second approximation.
        var index = new InMemoryTextIndex();
        index.Index(candidates.Select(candidate => candidate.Document));
        var scorer = new Bm25Scorer();

        foreach (var result in results)
        {
            Assert.Equal(
                scorer.Score(result.DocumentId, QueryTerms, index),
                result.Score,
                12);
        }
    }

    [Fact]
    public void Rerank_DropsCandidatesWithoutQueryTerms()
    {
        var reranker = new Bm25Reranker();

        Assert.Empty(reranker.Rerank("missing", new[] { R("a", "alpha beta"), R("b", "gamma") }));
        Assert.Empty(reranker.Rerank("alpha", Array.Empty<SearchResult>()));
    }

    [Fact]
    public void Rerank_PartialQueryMatchStillGetsAPositiveScore()
    {
        var reranker = new Bm25Reranker();

        var results = reranker.Rerank("alpha beta", new[] { R("a", "alpha gamma") });

        Assert.Single(results);
        Assert.True(results[0].Score > 0);
    }

    [Fact]
    public void Rerank_EmptyOrTokenlessQueryYieldsEmpty()
    {
        var reranker = new Bm25Reranker();
        var candidates = new[] { R("a", "alpha beta") };

        Assert.Empty(reranker.Rerank("", candidates));
        Assert.Empty(reranker.Rerank("   !!! ", candidates));
    }

    [Fact]
    public void Rerank_RepeatedQueryTermIsCountedOnce()
    {
        var reranker = new Bm25Reranker();
        var candidates = new[] { R("a", "alpha beta"), R("b", "beta") };

        var once = reranker.Rerank("alpha beta", candidates);
        var repeated = reranker.Rerank("alpha alpha beta alpha", candidates);

        Assert.Equal(once.Select(r => r.DocumentId), repeated.Select(r => r.DocumentId));

        for (int i = 0; i < once.Count; i++)
            Assert.Equal(once[i].Score, repeated[i].Score, 12);
    }

    [Fact]
    public void Rerank_LimitTrimsAfterSorting()
    {
        var reranker = new Bm25Reranker(limit: 1);
        var candidates = new[]
        {
            R("long", "alpha alpha alpha beta gamma delta"),
            R("short", "alpha beta"),
        };

        var all = new Bm25Reranker().Rerank("alpha beta", candidates);
        var limited = reranker.Rerank("alpha beta", candidates);

        Assert.Single(limited);
        Assert.Equal(all[0].DocumentId, limited[0].DocumentId);
    }

    [Fact]
    public void Rerank_MinimumScoreDropsWeakHits()
    {
        var candidates = new[]
        {
            R("strong", "alpha beta"),
            R("weak", "alpha gamma delta epsilon zeta eta"),
        };
        var all = new Bm25Reranker().Rerank("alpha beta", candidates);
        Assert.Equal(2, all.Count);

        double threshold = (all[0].Score + all[1].Score) / 2;
        var filtered = new Bm25Reranker(minimumScore: threshold).Rerank("alpha beta", candidates);

        Assert.Single(filtered);
        Assert.Equal("strong", filtered[0].DocumentId);
    }

    [Fact]
    public void Rerank_TiesKeepIncomingOrder()
    {
        var reranker = new Bm25Reranker();
        var candidates = new[]
        {
            R("a", "alpha alpha"),
            R("b", "alpha alpha"),
            R("c", "alpha alpha"),
        };

        var results = reranker.Rerank("alpha", candidates);

        Assert.Equal(["a", "b", "c"], results.Select(r => r.DocumentId).ToArray());
    }

    [Fact]
    public void Rerank_DoesNotMutateInput()
    {
        var candidates = new List<SearchResult>
        {
            R("a", "alpha beta", 9.5),
            R("b", "gamma", 3.25),
        };
        var reranker = new Bm25Reranker();

        var results = reranker.Rerank("alpha", candidates);

        Assert.Equal(9.5, candidates[0].Score);
        Assert.Equal(3.25, candidates[1].Score);
        Assert.Equal("a", candidates[0].DocumentId);
        Assert.Equal("b", candidates[1].DocumentId);
        Assert.NotSame(candidates, results);
    }

    [Fact]
    public void Rerank_UsesSuppliedCorpusStatistics()
    {
        var documents = new[]
        {
            ("a", "alpha beta"),
            ("b", "alpha"),
            ("c", "gamma"),
            ("d", "delta"),
            ("e", "epsilon"),
        };

        var index = new InMemoryTextIndex();
        index.Index(documents.Select(d => new SearchDocument(d.Item1, d.Item2)));

        var statistics = Bm25CorpusStatistics.Create(documents.Select(d => d.Item2));
        var reranker = new Bm25Reranker(statistics: statistics);
        var results = reranker.Rerank(
            "alpha",
            new[] { R("b", "alpha", 2), R("a", "alpha beta", 1) });

        var scorer = new Bm25Scorer();
        var queryTerms = Tokenizer.Default.Tokenize("alpha").ToArray();

        foreach (var result in results)
        {
            Assert.Equal(
                scorer.Score(result.DocumentId, queryTerms, index),
                result.Score,
                12);
        }
    }

    [Fact]
    public void Rerank_TokenizesEachQueryAndCandidateOnce()
    {
        var tokenizer = new CountingTokenizer(new Tokenizer());
        var reranker = new Bm25Reranker(tokenizer: tokenizer);
        var candidates = new[]
        {
            R("a", "alpha beta"),
            R("b", "alpha"),
            R("c", "beta"),
        };

        reranker.Rerank("alpha beta", candidates);

        Assert.Equal(candidates.Length + 1, tokenizer.Calls);
    }

    [Fact]
    public void Rerank_HonorsSuppliedTokenizer()
    {
        var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "the" };
        var tokenizer = new Tokenizer(new TokenizerOptions
        {
            RemoveStopWords = true,
            StopWords = stopWords,
        });
        var reranker = new Bm25Reranker(tokenizer: tokenizer);

        var results = reranker.Rerank(
            "the alpha",
            new[] { R("only-stop", "the"), R("match", "the alpha") });

        Assert.Single(results);
        Assert.Equal("match", results[0].DocumentId);
    }

    [Fact]
    public void Rerank_EmptyStatisticsYieldEmpty()
    {
        var reranker = new Bm25Reranker(statistics: Bm25CorpusStatistics.Empty);

        Assert.Empty(reranker.Rerank("alpha", new[] { R("a", "alpha") }));
    }

    [Fact]
    public void Ctor_ValidatesArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Reranker(k1: -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Reranker(k1: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Reranker(k1: double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Reranker(b: -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Reranker(b: 1.1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Reranker(b: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Reranker(limit: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Reranker(limit: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Reranker(minimumScore: double.NaN));
        Assert.Throws<ArgumentNullException>(() => new Bm25Reranker((Bm25Parameters)null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Reranker(new Bm25Parameters(-1, 0.5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Bm25Reranker(new Bm25Parameters(1.5, 2)));
    }

    [Fact]
    public void Rerank_ValidatesInputs()
    {
        var reranker = new Bm25Reranker();
        var candidates = new[] { R("a", "alpha") };

        Assert.Throws<ArgumentNullException>(() => reranker.Rerank(null!, candidates));
        Assert.Throws<ArgumentNullException>(() => reranker.Rerank("alpha", null!));
        Assert.Throws<ArgumentNullException>(() => reranker.ExplainRerank(null!, candidates, "a"));
        Assert.Throws<ArgumentNullException>(() => reranker.ExplainRerank("alpha", null!, "a"));
    }

    [Fact]
    public void RankTopK_ReturnsOriginalIndicesTextsAndScores()
    {
        var documents = new[] { "none", "alpha", "alpha alpha" };
        var reranker = new Bm25Reranker();

        var top = reranker.RankTopK("alpha", documents, topK: 5);

        Assert.Equal([2, 1], top.Select(result => result.Index).ToArray());
        Assert.Equal("alpha alpha", top[0].Text);
        Assert.Equal("alpha", top[1].Text);
        Assert.True(top[0].Score > top[1].Score);
        Assert.All(top, result => Assert.Equal(documents[result.Index], result.Text));
    }

    [Fact]
    public void RankTopK_TrimsToTopKAndDropsUnmatched()
    {
        var documents = new[] { "none", "alpha", "alpha alpha" };
        var reranker = new Bm25Reranker();

        var top = reranker.RankTopK("alpha", documents, topK: 1);

        Assert.Single(top);
        Assert.Equal(2, top[0].Index);
        Assert.Empty(reranker.RankTopK("missing", documents, topK: 5));
    }

    [Fact]
    public void RankTopK_RespectsConfiguredLimitAndMinimumScore()
    {
        var documents = new[] { "alpha", "alpha alpha" };
        var unlimited = new Bm25Reranker().RankTopK("alpha", documents, topK: 5);
        Assert.Equal(2, unlimited.Count);

        var limited = new Bm25Reranker(limit: 1).RankTopK("alpha", documents, topK: 5);
        Assert.Single(limited);
        Assert.Equal(unlimited[0].Index, limited[0].Index);

        double threshold = (unlimited[0].Score + unlimited[1].Score) / 2;
        var filtered = new Bm25Reranker(minimumScore: threshold).RankTopK("alpha", documents, topK: 5);
        Assert.Single(filtered);
        Assert.Equal(unlimited[0].Index, filtered[0].Index);
    }

    [Fact]
    public void RankTopK_WithStatistics_MatchesRerankOnSearchResults()
    {
        var corpus = new[] { "alpha beta", "alpha", "gamma delta" };
        var statistics = Bm25CorpusStatistics.Create(corpus);
        var reranker = new Bm25Reranker(statistics: statistics);

        var texts = reranker.RankTopK("alpha", corpus, topK: 5);
        var results = reranker.Rerank(
            "alpha",
            corpus.Select((text, index) => R(index.ToString(), text)).ToArray());

        Assert.Equal(
            results.Select(r => (int.Parse(r.DocumentId), r.Score)),
            texts.Select(t => (t.Index, t.Score)));
    }

    [Fact]
    public void RankTopK_TokenizesEachDocumentOnce()
    {
        var tokenizer = new CountingTokenizer(new Tokenizer());
        var reranker = new Bm25Reranker(tokenizer: tokenizer);

        reranker.RankTopK("alpha beta", new[] { "alpha beta", "alpha", "beta" }, topK: 3);

        Assert.Equal(4, tokenizer.Calls);
    }

    [Fact]
    public void RankTopK_ValidatesArguments()
    {
        var reranker = new Bm25Reranker();

        Assert.Throws<ArgumentNullException>(() => reranker.RankTopK(null!, ["alpha"], 1));
        Assert.Throws<ArgumentNullException>(() => reranker.RankTopK("alpha", null!, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => reranker.RankTopK("alpha", ["alpha"], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => reranker.RankTopK("alpha", ["alpha"], -1));
        Assert.Throws<ArgumentException>(() => reranker.RankTopK("alpha", ["alpha", null!], 1));
    }

    [Fact]
    public async Task RankTopKAsync_MatchesSyncAndPreservesIndices()
    {
        var documents = new[] { "none", "alpha", "alpha alpha" };
        var reranker = new Bm25Reranker();

        var sync = reranker.RankTopK("alpha", documents, topK: 5);
        var asynchronous = await reranker.RankTopKAsync("alpha", ToAsync(documents), topK: 5);

        Assert.Equal(sync, asynchronous);
    }

    [Fact]
    public async Task RankTopKAsync_ValidatesAndHonorsCancellation()
    {
        var reranker = new Bm25Reranker();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => reranker.RankTopKAsync("alpha", null!, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => reranker.RankTopKAsync("alpha", ToAsync(["alpha"]), 0));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => reranker.RankTopKAsync("alpha", ToAsync(["alpha"]), 1, cancellation.Token));
    }

    [Fact]
    public void CorpusStatistics_CountsDocumentsTokensAndFrequencies()
    {
        var statistics = Bm25CorpusStatistics.Create(new[] { "alpha beta beta", "beta gamma", "" });

        Assert.Equal(3, statistics.DocumentCount);
        Assert.Equal(5, statistics.CorpusTokenCount);
        Assert.Equal(5.0 / 3.0, statistics.AverageDocumentLength, 12);
        Assert.Equal(3, statistics.VocabularySize);
        Assert.Equal(1, statistics.DocumentFrequency("alpha"));
        Assert.Equal(2, statistics.DocumentFrequency("beta"));
        Assert.Equal(1, statistics.DocumentFrequency("gamma"));
        Assert.Equal(0, statistics.DocumentFrequency("missing"));
    }

    [Fact]
    public void CorpusStatistics_EmptyCorpusHasZeroFigures()
    {
        var created = Bm25CorpusStatistics.Create(Array.Empty<string>());
        var empty = Bm25CorpusStatistics.Empty;

        foreach (var statistics in new[] { created, empty })
        {
            Assert.Equal(0, statistics.DocumentCount);
            Assert.Equal(0, statistics.CorpusTokenCount);
            Assert.Equal(0, statistics.AverageDocumentLength);
            Assert.Equal(0, statistics.VocabularySize);
            Assert.Equal(0, statistics.DocumentFrequency("alpha"));
        }
    }

    [Fact]
    public void CorpusStatistics_TokenizesWithSuppliedTokenizerAndCountsEachDocOnce()
    {
        var tokenizer = new CountingTokenizer(new Tokenizer());
        var statistics = Bm25CorpusStatistics.Create(
            new[] { "alpha alpha", "alpha beta" },
            tokenizer);

        Assert.Equal(2, tokenizer.Calls);
        Assert.Equal(2, statistics.DocumentFrequency("alpha"));
        Assert.Equal(1, statistics.DocumentFrequency("beta"));
        Assert.Equal(4, statistics.CorpusTokenCount);
    }

    [Fact]
    public void CorpusStatistics_ValidatesInputs()
    {
        Assert.Throws<ArgumentNullException>(() => Bm25CorpusStatistics.Create(null!));
        Assert.Throws<ArgumentException>(() => Bm25CorpusStatistics.Create(["alpha", null!]));
    }

    [Fact]
    public void CorpusStatistics_DocumentFrequencyValidatesTerm()
    {
        var statistics = Bm25CorpusStatistics.Create(["alpha"]);

        Assert.Throws<ArgumentNullException>(() => statistics.DocumentFrequency(null!));
    }

    [Fact]
    public async Task CorpusStatistics_CreateAsyncMatchesSync()
    {
        var documents = new[] { "alpha beta", "beta gamma", "" };

        var sync = Bm25CorpusStatistics.Create(documents);
        var asynchronous = await Bm25CorpusStatistics.CreateAsync(ToAsync(documents));

        Assert.Equal(sync.DocumentCount, asynchronous.DocumentCount);
        Assert.Equal(sync.CorpusTokenCount, asynchronous.CorpusTokenCount);
        Assert.Equal(sync.AverageDocumentLength, asynchronous.AverageDocumentLength, 12);
        Assert.Equal(sync.VocabularySize, asynchronous.VocabularySize);
        Assert.Equal(sync.DocumentFrequency("beta"), asynchronous.DocumentFrequency("beta"));
    }

    [Fact]
    public async Task CorpusStatistics_CreateAsyncValidatesAndHonorsCancellation()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => Bm25CorpusStatistics.CreateAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(
            () => Bm25CorpusStatistics.CreateAsync(ToAsync(["alpha", null!])));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Bm25CorpusStatistics.CreateAsync(ToAsync(["alpha"]), cancellationToken: cancellation.Token));
    }

    [Fact]
    public void ExplainRerank_ReturnsPerTermContributionsAndRankChange()
    {
        var candidates = new[]
        {
            R("both", "alpha beta"),
            R("alpha", "alpha gamma delta epsilon"),
            R("beta", "beta gamma delta epsilon"),
        };
        var reranker = new Bm25Reranker();

        var results = reranker.Rerank("alpha beta", candidates);
        var explanation = reranker.ExplainRerank("alpha beta", candidates, "both");

        Assert.NotNull(explanation);
        Assert.Equal("both", explanation!.DocumentId);
        Assert.Equal(results.Single(r => r.DocumentId == "both").Score, explanation.FinalScore, 12);
        Assert.Equal(["bm25:alpha", "bm25:beta"], explanation.Signals.Select(s => s.Name).ToArray());
        Assert.All(explanation.Signals, signal =>
        {
            Assert.Equal(1.0, signal.Weight);
            Assert.Equal(signal.Value, signal.Contribution, 12);
            Assert.True(signal.Contribution > 0);
        });
        Assert.Equal(
            explanation.FinalScore,
            explanation.Signals.Sum(signal => signal.Contribution),
            12);

        int rankBefore = candidates.ToList().FindIndex(c => c.DocumentId == "both") + 1;
        int rankAfter = results.ToList().FindIndex(r => r.DocumentId == "both") + 1;
        Assert.Contains($"rank {rankBefore} → {rankAfter}", explanation.Summary);
    }

    [Fact]
    public void ExplainRerank_ReturnsNullForAbsentOrUnmatchedCandidate()
    {
        var reranker = new Bm25Reranker();
        var candidates = new[] { R("a", "alpha"), R("b", "gamma") };

        Assert.Null(reranker.ExplainRerank("alpha", candidates, "missing"));
        Assert.Null(reranker.ExplainRerank("alpha", candidates, "b"));
    }

    [Fact]
    public void ExplainRerank_ReturnsNullWhenMinimumScoreExcludesCandidate()
    {
        var candidates = new[] { R("a", "alpha beta"), R("b", "alpha gamma delta epsilon") };
        var all = new Bm25Reranker().Rerank("alpha beta", candidates);
        double threshold = (all[0].Score + all[1].Score) / 2;
        var reranker = new Bm25Reranker(minimumScore: threshold);

        Assert.Null(reranker.ExplainRerank("alpha beta", candidates, "b"));
        Assert.NotNull(reranker.ExplainRerank("alpha beta", candidates, "a"));
    }

    [Fact]
    public void ExplainRerank_StillExplainsCandidateTrimmedByLimit()
    {
        var candidates = new[] { R("a", "alpha alpha"), R("b", "alpha") };
        var reranker = new Bm25Reranker(limit: 1);

        var results = reranker.Rerank("alpha", candidates);
        var explanation = reranker.ExplainRerank("alpha", candidates, "b");

        Assert.Single(results);
        Assert.NotNull(explanation);
        Assert.True(explanation!.FinalScore > 0);
        Assert.Equal(1.0, candidates[1].Score);
        Assert.Contains("rank 2 → 0", explanation.Summary);
    }

    private static async IAsyncEnumerable<string> ToAsync(IEnumerable<string> values)
    {
        foreach (string value in values)
        {
            await Task.Yield();
            yield return value;
        }
    }

    private sealed class CountingTokenizer(ITokenizer inner) : ITokenizer
    {
        public int Calls { get; private set; }

        public IReadOnlyList<string> Tokenize(string text)
        {
            Calls++;
            return inner.Tokenize(text);
        }

        public void TokenizeInto(ReadOnlySpan<char> text, List<string> destination)
        {
            Calls++;
            inner.TokenizeInto(text, destination);
        }
    }
}
