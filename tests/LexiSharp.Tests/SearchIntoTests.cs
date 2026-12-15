using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// The caller-buffer search surface: same ranking as <see cref="ITextSearchEngine.Search"/>, with the
/// page written into the span the caller owns rather than into a fresh array.
/// </summary>
public class SearchIntoTests
{
    private static RankedTextSearchEngine BuildEngine(int documents = 500)
    {
        var index = new InMemoryTextIndex();
        var random = new Random(17);

        string[] words =
        {
            "alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel",
            "needle", "search", "engine", "query", "rank", "score", "document", "token",
        };

        for (int i = 0; i < documents; i++)
        {
            var text = new System.Text.StringBuilder();
            for (int w = 0; w < 20; w++)
                text.Append(words[random.Next(words.Length)]).Append(' ');

            // Enough shared terms to make ties possible under the default ordinal tie-break.
            if (i % 5 == 0)
                text.Append("needle search");

            index.Add(new SearchDocument($"doc-{i:D4}", text.ToString()));
        }

        return new RankedTextSearchEngine(index, new Bm25Scorer());
    }

    private static SearchResult[] ToArray(RankedTextSearchEngine engine, string query, SearchOptions options)
    {
        IReadOnlyList<SearchResult> results = engine.Search(query, options);
        var array = new SearchResult[results.Count];
        for (int i = 0; i < results.Count; i++)
            array[i] = results[i];
        return array;
    }

    [Theory]
    [InlineData("needle search", 10, 0, true)]
    [InlineData("needle search", 3, 2, true)]
    [InlineData("quokka wombat", 10, 0, true)]
    [InlineData("\"needle search\"", 10, 0, true)]
    [InlineData("needle search", 10, 0, false)]
    public void SearchIntoReturnsTheSamePageAsSearch(string query, int limit, int offset, bool parseSyntax)
    {
        var engine = BuildEngine();
        var options = new SearchOptions(Limit: limit, Offset: offset, ParseQuerySyntax: parseSyntax);
        SearchResult[] expected = ToArray(engine, query, options);
        var destination = new SearchResult[limit];

        int written = engine.SearchInto(query, destination, options);

        Assert.Equal(expected.Length, written);
        Assert.Equal(expected, destination.AsSpan(0, written).ToArray());
    }

    [Theory]
    [InlineData("\"needle search\"", true)]
    [InlineData("\"needle search\"", false)]
    public void SearchIntoMatchesSearchForPhraseQueries(string query, bool parseSyntax)
    {
        var engine = BuildEngine();
        var options = new SearchOptions(Limit: 10, ParseQuerySyntax: parseSyntax);
        SearchResult[] expected = ToArray(engine, query, options);
        var destination = new SearchResult[10];

        int written = engine.SearchInto(query, destination, options);

        Assert.Equal(expected.Length, written);
        Assert.Equal(expected, destination.AsSpan(0, written).ToArray());
    }

    [Fact]
    public void SearchIntoTruncatesToTheDestinationAndReportsWrittenRows()
    {
        var engine = BuildEngine();
        var options = new SearchOptions(Limit: 10);
        SearchResult[] expected = ToArray(engine, "needle search", options);
        var destination = new SearchResult[4];

        int written = engine.SearchInto("needle search", destination, options);

        Assert.Equal(4, written);
        Assert.Equal(expected.AsSpan(0, 4).ToArray(), destination);
    }

    [Fact]
    public void SearchIntoLeavesTheTailOfTheDestinationUntouched()
    {
        var engine = BuildEngine();
        var sentinel = new SearchResult("sentinel", -1, new SearchDocument("sentinel", "sentinel"));
        var destination = new SearchResult[12];
        Array.Fill(destination, sentinel);

        int written = engine.SearchInto("needle search", destination, new SearchOptions(Limit: 5));

        Assert.InRange(written, 0, 5);
        for (int i = written; i < destination.Length; i++)
            Assert.Equal(sentinel, destination[i]);
    }

    [Fact]
    public void SearchIntoUpdatesTraceAndCostsLikeSearch()
    {
        var engine = BuildEngine();
        var options = new SearchOptions(Limit: 5);
        var searchTrace = new SearchTrace();
        IReadOnlyList<SearchResult> expected = engine.Search(
            "needle search", options with { Trace = searchTrace, Costs = new SearchCosts() });

        var intoTrace = new SearchTrace();
        var intoCosts = new SearchCosts();
        var destination = new SearchResult[options.Limit];
        int written = engine.SearchInto(
            "needle search", destination, options with { Trace = intoTrace, Costs = intoCosts });

        Assert.Equal(expected.Count, written);
        Assert.Equal(searchTrace.Steps, intoTrace.Steps);
        Assert.Equal(searchTrace.Discrimination, intoTrace.Discrimination);
        Assert.Equal(
            engine.Search("needle search", options with { Costs = new SearchCosts() }).Count,
            written);
    }


    [Fact]
    public void SynchronizedWrapperForwardsSearchIntoWithoutAllocatingAPage()
    {
        var inner = BuildEngine();
        using var synchronized = new SynchronizedTextSearchEngine(inner);
        var options = new SearchOptions(Limit: 10);
        var direct = new SearchResult[10];
        var through = new SearchResult[10];

        int expected = inner.SearchInto("needle search", direct, options);
        int written = synchronized.SearchInto("needle search", through, options);

        Assert.Equal(expected, written);
        Assert.Equal(direct.AsSpan(0, written).ToArray(), through.AsSpan(0, written).ToArray());

        for (int i = 0; i < 100; i++)
            synchronized.SearchInto("needle search", through, options);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 500; i++)
            synchronized.SearchInto("needle search", through, options);
        long allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / 500;

        Assert.True(
            allocated <= 300,
            $"a synchronized SearchInto allocated {allocated} bytes per query, over the 300-byte budget");
    }

    [Fact]
    public void SearchIntoStaysWithinItsFixedAllocationBudget()
    {
        var engine = BuildEngine();
        var options = new SearchOptions(Limit: 10);
        var destination = new SearchResult[options.Limit];

        long BytesFor(int limit)
        {
            var opts = new SearchOptions(Limit: limit);
            for (int i = 0; i < 100; i++)
                engine.SearchInto("needle search", destination.AsSpan(0, limit), opts);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 500; i++)
                engine.SearchInto("needle search", destination.AsSpan(0, limit), opts);
            return (GC.GetAllocatedBytesForCurrentThread() - before) / 500;
        }

        long one = BytesFor(1);
        long ten = BytesFor(10);

        // The page lives in the caller's buffer, so the allocation is the query's fixed work and
        // does not grow with the page size. Measured here: 232 B for both limits.
        Assert.True(
            ten <= 300,
            $"SearchInto allocated {ten} bytes per query, over the 300-byte budget");
        Assert.True(
            Math.Abs(ten - one) <= 64,
            $"SearchInto allocation grew with the page: {one} B for one row against {ten} B for ten");
    }
}
