using LexiSharp.Core;
using LexiSharp.Expansion;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// The query-rewriting decorators write the caller's page through their inner engine's
/// caller-buffer search, with the rewritten query built exactly as their <c>Search</c> builds
/// it. These cases pin that the page — documents, order and score bits — is the page
/// <c>Search</c> returns, truncated to the destination the caller gave.
/// </summary>
public class DecoratorSearchIntoTests
{
    private static RankedTextSearchEngine Inner(params (string Id, string Text)[] documents)
    {
        var index = new InMemoryTextIndex();
        index.Index(documents.Select(document => new SearchDocument(document.Id, document.Text)));
        return new RankedTextSearchEngine(index, new Bm25Scorer());
    }

    private static void AssertSamePage(ITextSearchEngine engine, string query, int destinationLength)
    {
        var options = new SearchOptions(Limit: 10);
        var expected = engine.Search(query, options);
        var destination = new SearchResult[destinationLength];

        int written = ((ITextSearchEngine)engine).SearchInto(query, destination, options);

        int count = Math.Min(expected.Count, destinationLength);
        Assert.Equal(count, written);

        for (int i = 0; i < count; i++)
        {
            Assert.Equal(expected[i].DocumentId, destination[i].DocumentId);
            Assert.Equal(expected[i].Score, destination[i].Score);
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(1)]
    [InlineData(0)]
    public void FuzzySearchIntoMatchesSearch(int destinationLength)
    {
        var fuzzy = new FuzzyTextSearchEngine(
            Inner(("1", "hello world"), ("2", "hello there"), ("3", "world peace")),
            ["hello", "world", "there", "peace"]);

        AssertSamePage(fuzzy, "helo", destinationLength);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(1)]
    [InlineData(0)]
    public void CorrectingSearchIntoMatchesSearch(int destinationLength)
    {
        var correcting = new CorrectingTextSearchEngine(
            Inner(("1", "hello world"), ("2", "hello there"), ("3", "world peace")),
            new DamerauLevenshteinTermCorrector(["hello", "world", "there", "peace"]));

        AssertSamePage(correcting, "helo", destinationLength);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(1)]
    [InlineData(0)]
    public void ReweightingSearchIntoMatchesSearch(int destinationLength)
    {
        var index = new InMemoryTextIndex();
        index.Index(
        [
            new SearchDocument("1", "hub alpha filler one two three"),
            new SearchDocument("2", "hub alpha filler one two three"),
            new SearchDocument("3", "hub beta filler one two three"),
            new SearchDocument("4", "hub beta filler one two three"),
            new SearchDocument("5", "zebra lonely filler one two three"),
        ]);

        var graph = PmiTermExpander.LearnFrom(index.Documents);
        var reweighting = new ReweightingTextSearchEngine(
            index, new Bm25Scorer(1.5, 0.75), new CoOccurrenceQueryTermWeighter(graph), index.Tokenizer);

        AssertSamePage(reweighting, "hub alpha zebra", destinationLength);
    }
}
