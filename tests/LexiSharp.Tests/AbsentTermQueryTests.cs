using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// A query whose every term the vocabulary does not hold matches nothing, and the span pass answers
/// that without building the string pipeline. These pin both halves of the shortcut: the answer is
/// still the empty page, with the same cost sheet, and one known term is enough to rank.
/// </summary>
/// <remarks>
/// The corpus is the accumulating one — nineteen of twenty documents carry <c>zebra</c> — so the
/// query below that does have a known term reaches enough postings that the span pass runs rather
/// than declining to the per-document loop. Without that, a ranking assertion here would pass on a
/// path the shortcut never touches.
/// </remarks>
public class AbsentTermQueryTests
{
    private const string Known = "zebra";

    private static InMemoryTextIndex Corpus()
    {
        var index = new InMemoryTextIndex();

        for (int i = 0; i < 19; i++)
            index.Add(new SearchDocument($"match-{i:D2}", $"{Known} crosses the plain"));

        index.Add(new SearchDocument("absent-00", "marmot watches the plain"));

        return index;
    }

    private static RankedTextSearchEngine Engine() => new(Corpus(), new Bm25Scorer());

    [Fact]
    public void AQueryNoTermOfWhichIsKnownReturnsAnEmptyPage()
    {
        Assert.Empty(Engine().Search("quokka wombat", new SearchOptions(Limit: 10)));
    }

    [Fact]
    public void SearchIntoWritesNoRowForAQueryNoTermOfWhichIsKnown()
    {
        var destination = new SearchResult[10];

        int written = Engine().SearchInto("quokka wombat", destination, new SearchOptions(Limit: 10));

        Assert.Equal(0, written);
    }

    /// <summary>
    /// The cost sheet is the observable that would tell the shortcut from a silent bail-out: a
    /// query that is answered must still say which terms it was made of, and that a score stage ran
    /// and scored nothing.
    /// </summary>
    [Fact]
    public void AQueryNoTermOfWhichIsKnownStillReportsItsCost()
    {
        var costs = new SearchCosts();

        Engine().Search("quokka wombat", new SearchOptions(Limit: 10, Costs: costs));

        Assert.Equal(2, costs.Tokens);
        SearchCostStage score = Assert.Single(costs.Stages);
        Assert.Equal("score", score.Stage);
        Assert.Equal(0, score.ItemCount);
    }

    [Theory]
    [InlineData("zebra quokka")]
    [InlineData("quokka zebra")]
    [InlineData("zebra quokka wombat")]
    public void OneKnownTermIsEnoughToRank(string query)
    {
        IReadOnlyList<SearchResult> results = Engine().Search(query, new SearchOptions(Limit: 10));

        Assert.Equal(10, results.Count);
        Assert.All(results, result => Assert.StartsWith("match-", result.DocumentId));
    }

    /// <summary>
    /// The two modes tokenize the same text, so a query no term of which is known misses in both.
    /// </summary>
    [Fact]
    public void TheShortcutAgreesWithTheLiteralMode()
    {
        var engine = Engine();

        Assert.Empty(engine.Search("quokka wombat", new SearchOptions(Limit: 10)));
        Assert.Empty(engine.Search("quokka wombat", new SearchOptions(Limit: 10, ParseQuerySyntax: false)));
    }
}
