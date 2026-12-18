using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// What one query is allowed to allocate, component by component.
/// </summary>
/// <remarks>
/// <c>docs/benchmarks.md</c> takes a search apart into the bytes it spends — a two-term
/// tokenizer call at 264 B, a page of ten results at 64 B a row, an accumulation pass at zero —
/// and this test is the refusal to let those figures come back up. Every budget below sits well
/// above the measured value (the widest is about 40 % over) so that a real regression fails by a
/// margin rather than marginally, and so that the assertion survives a measurement detail this
/// suite does not control.
/// <para>
/// It counts with <see cref="GC.GetAllocatedBytesForCurrentThread"/> rather than a stopwatch,
/// which is the same instrument the rest of this file uses: a byte count is deterministic on a
/// single thread, so no threshold here is a guess about how busy the host is.
/// </para>
/// </remarks>
public class QueryAllocationBreakdownTests
{
    private const int Documents = 10_000;

    /// <summary>184 B for the list the tokenizer builds into, plus 40 B for each token it emits.</summary>
    private const long TokenizerBudget = 512;

    /// <summary>
    /// Originally measured at 672 B for a two-term query and 840 B for one matching nothing; after
    /// the window-pooling pass those read 496 B and 664 B. The budget is kept at 880 B as a loose
    /// ceiling: it still rejects a search that stops resolving its terms by span (1,168 B) and a
    /// page that returns to reference results, without becoming a host-sensitive pin.
    /// </summary>
    private const long SearchBudget = 880;

    /// <summary>
    /// Measured: 24 B after the window pooling — one slot in the result array for a value-type
    /// SearchResult; the window entry is rented. Before pooling this was 40 B per row.
    /// </summary>
    private const long PerRowBudget = 128;

    private static RankedTextSearchEngine BuildEngine()
    {
        var index = new InMemoryTextIndex();
        var builder = new System.Text.StringBuilder();

        for (int i = 0; i < Documents; i++)
        {
            builder.Clear();

            for (int w = 0; w < 50; w++)
                builder.Append("body").Append(w % 97).Append(' ');

            builder.Append("needleterm ");

            index.Add(new SearchDocument(
                "doc-" + i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture),
                builder.ToString()));
        }

        var engine = new RankedTextSearchEngine(index, new Bm25Scorer());
        return engine;
    }

    private static long BytesPerCall(Action call, int warmup = 100, int iterations = 500)
    {
        for (int i = 0; i < warmup; i++)
            call();

        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < iterations; i++)
            call();

        long after = GC.GetAllocatedBytesForCurrentThread();
        return (after - before) / iterations;
    }

    [Fact]
    public void TheTokenizerStaysWithinItsBudget()
    {
        // One term, then two: the difference is the per-token cost, and both are asserted against
        // the same budget because a fixed cost that grew would show up just as clearly.
        long oneTerm = BytesPerCall(() => Tokenizer.Default.Tokenize("needleterm"));
        long twoTerms = BytesPerCall(() => Tokenizer.Default.Tokenize("needleterm ranking"));

        Assert.True(
            oneTerm <= TokenizerBudget,
            $"tokenizing one term allocated {oneTerm} bytes, over the {TokenizerBudget}-byte budget");
        Assert.True(
            twoTerms <= TokenizerBudget,
            $"tokenizing two terms allocated {twoTerms} bytes, over the {TokenizerBudget}-byte budget");
    }

    [Fact]
    public void PhraseAndOperatorParsingStayWithinTheirBudgets()
    {
        const long ParseBudget = 420;

        long phrase = BytesPerCall(() => QueryParser.Parse("\"needleterm body42\"", Tokenizer.Default));
        long required = BytesPerCall(() => QueryParser.Parse("+needleterm", Tokenizer.Default));
        long prohibited = BytesPerCall(() => QueryParser.Parse("-needleterm", Tokenizer.Default));

        Assert.True(
            phrase <= ParseBudget,
            $"a quoted-phrase parse allocated {phrase} bytes, over the {ParseBudget}-byte budget");
        Assert.True(
            required <= ParseBudget,
            $"a required-operator parse allocated {required} bytes, over the {ParseBudget}-byte budget");
        Assert.True(
            prohibited <= ParseBudget,
            $"a prohibited-operator parse allocated {prohibited} bytes, over the {ParseBudget}-byte budget");
    }

    [Fact]
    public void AQueryStaysWithinItsBudget()
    {
        var engine = BuildEngine();
        var options = new SearchOptions(Limit: 10);

        long perSearch = BytesPerCall(() => engine.Search("needleterm body42", options));

        Assert.True(
            perSearch <= SearchBudget,
            $"a two-term search allocated {perSearch} bytes per query over {Documents} documents, " +
            $"over the {SearchBudget}-byte budget");
    }

    [Fact]
    public void AReturnedRowStaysWithinItsBudget()
    {
        var engine = BuildEngine();
        var smallPage = new SearchOptions(Limit: 1);
        var largePage = new SearchOptions(Limit: 100);

        // Two page sizes on the same query: the difference is what the returned page costs, and
        // nothing else changes with the limit. Measured: 24 B a row after the window pooling.
        long small = BytesPerCall(() => engine.Search("needleterm body42", smallPage));
        long large = BytesPerCall(() => engine.Search("needleterm body42", largePage));

        long perRow = (large - small) / 99;

        Assert.True(
            perRow <= PerRowBudget,
            $"a returned result row allocated {perRow} bytes, over the {PerRowBudget}-byte budget " +
            $"({large} bytes for 100 rows against {small} for one)");
    }


    /// <summary>
    /// The phrase gate used to box one <see cref="ArraySegment{T}"/> per candidate and term (about
    /// 475 KB on this corpus); the memory-slice lookup brings it to a fixed few kilobytes. The pin
    /// is deliberately well below the old figure and above the current one.
    /// </summary>
    [Fact]
    public void APhraseQueryStaysWithinItsBudget()
    {
        var engine = BuildEngine();
        var options = new SearchOptions(Limit: 10);

        long perSearch = BytesPerCall(() => engine.Search("\"body0 body1\"", options), warmup: 10, iterations: 50);

        Assert.True(
            perSearch <= 8 * 1024,
            $"a phrase query allocated {perSearch} bytes per query, over the 8 KB budget");
    }

    [Fact]
    public void ACallerBufferSearchAllocatesNothingInSteadyState()
    {
        var engine = BuildEngine();
        var options = new SearchOptions(Limit: 10);
        var destination = new SearchResult[10];

        // The window, the accumulator and the span plan are all returned to their pools, so a
        // search into a caller-owned buffer allocates nothing once the pools are warm. Measured:
        // 0 B, against 232 B before the three objects were pooled. The 64-byte budget leaves room
        // for a measurement detail and still refuses a return to per-query engine objects.
        const long CallerBufferBudget = 64;

        long perCall = BytesPerCall(() => engine.SearchInto("needleterm body42", destination, options));

        Assert.True(
            perCall <= CallerBufferBudget,
            $"a caller-buffer search allocated {perCall} bytes per query in steady state, over the {CallerBufferBudget}-byte budget");
    }

    [Fact]
    public void AQueryMatchingNothingStaysWithinItsBudget()
    {
        var engine = BuildEngine();
        var options = new SearchOptions(Limit: 10);

        // The span pass answers a query whose every term is absent from the vocabulary before the
        // string pipeline runs. Measured: 96 B — the window object and the empty page — against the
        // 664 B the parse, the materialized terms and the empty fold cost. The pin sits well below
        // that figure so a return to the string path on a miss fails it, and above the current one
        // so it does not become a host-sensitive pin.
        const long MissBudget = 160;

        long perSearch = BytesPerCall(() => engine.Search("quokka wombat", options));

        Assert.True(
            perSearch <= MissBudget,
            $"a query matching nothing allocated {perSearch} bytes per query, over the {MissBudget}-byte budget");
    }
}
