using FsCheck;
using FsCheck.Xunit;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Properties, not examples: invariants the API promises for every input, which FsCheck then tries
/// to break. The rest of the suite pins the cases a reader can hold in their head; this file covers
/// the ones nobody types by hand.
/// </summary>
public class QueryAndSearchPropertiesTests
{
    /// <summary>
    /// The query language is documented never to reject a query: quoting, operators and field
    /// scopes are interpreted, and everything else is text. Any exception is therefore a defect,
    /// and arbitrary Unicode (including lone surrogates) is the input that finds it.
    /// </summary>
    [Property(MaxTest = 500)]
    public void QueryParser_never_throws_on_arbitrary_text(NonNull<string> query) =>
        _ = QueryParser.Parse(query.Get, Tokenizer.Default);

    /// <summary>Tokenization is total, and an empty term would be a key the index cannot hold.</summary>
    [Property(MaxTest = 500)]
    public void Tokenizer_never_throws_and_emits_no_empty_term(string text) =>
        Assert.All(Tokenizer.Default.Tokenize(text), term => Assert.NotEmpty(term));

    /// <summary>
    /// What a page promises: at most k results, no document twice, and scores that never rise as
    /// the ranking goes down. A tie-break that reorders equal scores is allowed - equality keeps
    /// the comparison true - but a page that comes back longer than asked for, or with a repeated
    /// id, is the torn read the synchronized engine test guards at the other end.
    /// </summary>
    [Property(MaxTest = 200)]
    public void Search_returns_at_most_k_distinct_results_in_descending_score(NonNegativeInt requested)
    {
        var index = new InMemoryTextIndex();
        index.Index(new[]
        {
            new SearchDocument("1", "the search engine uses bm25 to rank the results"),
            new SearchDocument("2", "italian cuisine pasta"),
            new SearchDocument("3", "bm25 ranks the results"),
        });

        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());
        int k = 1 + (requested.Get % 4);

        var results = engine.Search("bm25 results", new SearchOptions(k));

        Assert.True(results.Count <= k, $"asked for {k} results, got {results.Count}");
        Assert.Equal(results.Count, results.Select(result => result.DocumentId).Distinct().Count());
        Assert.True(
            results.Zip(results.Skip(1), (higher, lower) => higher.Score >= lower.Score).All(ordered => ordered),
            "scores must not rise down the page");
    }
}
