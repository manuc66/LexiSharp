using BenchmarkDotNet.Attributes;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;

namespace LexiSharp.Benchmarks;

/// <summary>
/// The caller-provided result buffer from the "OnlySpans" playbook, measured against the
/// list-returning API on the same engine and corpus.
/// </summary>
/// <remarks>
/// Read the <c>Allocated</c> column: it is deterministic on one thread and does not depend on host
/// contention. The latency columns are reported for completeness, with the same caveat as the rest
/// of this page.
/// </remarks>
[MemoryDiagnoser]
public class OutputBufferBenchmarks
{
    private const int DocumentCount = 10_000;
    private const int WordsPerDocument = 50;

    private const string Hit = "search engine";
    private const string Miss = "quokka wombat";
    private const string Phrase = "\"search engine\"";

    private RankedTextSearchEngine _bm25 = null!;
    private RankedTextSearchEngine _bm25WithStopWords = null!;
    private SearchOptions _limit1 = null!;
    private SearchOptions _limit10 = null!;
    private SearchOptions _limit100 = null!;
    private SearchOptions _literalLimit10 = null!;
    private SearchResult[] _destination = null!;

    [GlobalSetup]
    public void Setup()
    {
        var documents = CorpusFactory.CreateDocuments(DocumentCount, WordsPerDocument);
        _bm25 = new RankedTextSearchEngine(new InMemoryTextIndex(), new Bm25Scorer());
        _bm25.Index(documents);

        _limit1 = new SearchOptions(Limit: 1);
        _limit10 = new SearchOptions(Limit: 10);
        _limit100 = new SearchOptions(Limit: 100);
        _literalLimit10 = new SearchOptions(Limit: 10, ParseQuerySyntax: false);
        _destination = new SearchResult[100];

        var stopWordTokenizer = new Tokenizer(new TokenizerOptions { RemoveStopWords = true });
        _bm25WithStopWords = new RankedTextSearchEngine(
            new InMemoryTextIndex(stopWordTokenizer), new Bm25Scorer(), stopWordTokenizer);
        _bm25WithStopWords.Index(documents);

        // Warm the pooled accumulator, window buffers and derived posting copies so every row below
        // is the steady state rather than the first touch.
        for (int i = 0; i < 100; i++)
        {
            _bm25.Search(Hit, _limit10);
            _bm25.SearchInto(Hit, _destination.AsSpan(0, 1), _limit1);
            _bm25.SearchInto(Hit, _destination.AsSpan(0, 10), _limit10);
            _bm25.SearchInto(Hit, _destination.AsSpan(0, 100), _limit100);
            _bm25.SearchInto(Miss, _destination.AsSpan(0, 10), _limit10);
            _bm25.SearchInto(Phrase, _destination.AsSpan(0, 10), _limit10);
            _bm25WithStopWords.SearchInto("the " + Hit, _destination.AsSpan(0, 10), _limit10);
        }
    }

    /// <summary>The list-returning baseline, with the pooled window now in place.</summary>
    [Benchmark]
    public IReadOnlyList<SearchResult> SearchHitLimit10() => _bm25.Search(Hit, _limit10);

    /// <summary>Caller-provided buffer, page of ten: the headline row.</summary>
    [Benchmark]
    public int SearchIntoHitLimit10() => _bm25.SearchInto(Hit, _destination.AsSpan(0, 10), _limit10);

    /// <summary>Page of one: fixed query cost, with no page allocation.</summary>
    [Benchmark]
    public int SearchIntoHitLimit1() => _bm25.SearchInto(Hit, _destination.AsSpan(0, 1), _limit1);

    /// <summary>Page of one hundred: proves the allocation does not scale with the page.</summary>
    [Benchmark]
    public int SearchIntoHitLimit100() => _bm25.SearchInto(Hit, _destination.AsSpan(0, 100), _limit100);

    /// <summary>
    /// A miss costs the window object and nothing else: the span pass answers a query whose every
    /// term is absent from the vocabulary before the parser, the plan or the fold run.
    /// </summary>
    [Benchmark]
    public int SearchIntoMissLimit10() => _bm25.SearchInto(Miss, _destination.AsSpan(0, 10), _limit10);

    /// <summary>The literal mode, which bypasses the query parser.</summary>
    [Benchmark]
    public int SearchIntoLiteralLimit10() => _bm25.SearchInto(Hit, _destination.AsSpan(0, 10), _literalLimit10);

    /// <summary>The phrase gate reads positions from the index's flat arrays, with no box per candidate.</summary>
    [Benchmark]
    public IReadOnlyList<SearchResult> SearchPhraseLimit10() => _bm25.Search(Phrase, _limit10);

    /// <summary>The same phrase query with a caller-provided result buffer.</summary>
    [Benchmark]
    public int SearchIntoPhraseLimit10() => _bm25.SearchInto(Phrase, _destination.AsSpan(0, 10), _limit10);

    /// <summary>Stop-word removal now stays on the span query path: a realistic analysis configuration.</summary>
    [Benchmark]
    public int SearchIntoWithStopWordsLimit10() =>
        _bm25WithStopWords.SearchInto("the " + Hit, _destination.AsSpan(0, 10), _limit10);

    /// <summary>The same stop-word engine through the list-returning API.</summary>
    [Benchmark]
    public IReadOnlyList<SearchResult> SearchWithStopWordsLimit10() =>
        _bm25WithStopWords.Search("the " + Hit, _limit10);
}
