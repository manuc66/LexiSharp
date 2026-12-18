using System.Globalization;
using System.Text;
using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Allocation pins for the recent indexing, classification, query-parsing, sparse and store passes.
/// </summary>
/// <remarks>
/// <para>
/// These are the deterministic bytes of <see cref="GC.GetAllocatedBytesForCurrentThread"/>, not a
/// stopwatch. Every budget sits roughly 20-40 % above the measured value and well below the shape
/// before the pass it guards, so a regression fails by a clear margin and a host or runtime detail
/// does not trip it. The corpora are synthetic, seeded and small enough to keep the suite fast.
/// </para>
/// <para>
/// The <c>docs/benchmarks.md</c> tables are the before/after record these pins defend; see the
/// classification and store sections there. The tokenizer, quoted-phrase/operator parser rows and
/// search path are already pinned by <see cref="QueryAllocationBreakdownTests"/>; this file adds
/// the parser shapes that were not.
/// </para>
/// </remarks>
public class PerformanceRegressionPinsTests
{
    private static readonly string[] ClassificationWords =
        Enumerable.Range(0, 38).Select(i => "word" + i.ToString(CultureInfo.InvariantCulture)).ToArray();

    private static readonly string[] Categories =
        Enumerable.Range(0, 5).Select(i => "category-" + i.ToString(CultureInfo.InvariantCulture)).ToArray();

    private static readonly SearchDocument[] ClassificationCorpus = BuildClassificationCorpus(2_000, 30);
    private static readonly SearchDocument[] IndexCorpus = BuildIndexCorpus(2_000, 40, 5_000);
    private static readonly SearchDocument[] StoreCorpus = BuildIndexCorpus(1_000, 30, 2_000);

    private static long BytesPerCall(Action call, int warmup, int iterations)
    {
        for (int i = 0; i < warmup; i++)
            call();

        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < iterations; i++)
            call();

        return (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
    }

    private static long BytesPerCall(Action call) => BytesPerCall(call, warmup: 100, iterations: 500);

    /// <summary>
    /// Measured 13.47 MB on this 2,000 x 40 corpus with a 5,000-term vocabulary. The indexing
    /// series took the 10,000 x 50 benchmark from 111.6 MB to 41.0 MB (term identity per token,
    /// one token list per document, pooled term buffer, named-field stat shortcut), so the old
    /// shape is more than twice this budget.
    /// </summary>
    [Fact]
    public void InMemoryIndexBuildStaysWithinItsBudget()
    {
        const long Budget = 18_000_000;

        long allocated = BytesPerCall(() =>
        {
            var index = new InMemoryTextIndex();
            index.Index(IndexCorpus);
        }, warmup: 1, iterations: 3);

        Assert.True(
            allocated <= Budget,
            $"building a 2,000-document in-memory index allocated {allocated} bytes, over the {Budget}-byte budget");
    }

    /// <summary>
    /// Measured 526 B/doc binary and 1,029 B/doc with counts. The canonical term cache and span
    /// path took the 10,000-document figures from 12.70 MB to 5.31 MB binary and 17.74 MB to
    /// 10.34 MB counts, so the pre-optimization shapes are clearly over these budgets.
    /// </summary>
    [Fact]
    public void TextFeatureSourceStaysWithinItsBudgets()
    {
        const long BinaryBudgetPerDocument = 720;
        const long CountsBudgetPerDocument = 1_420;

        var binary = new TextFeatureSource();
        var counts = new TextFeatureSource(emitTermFrequency: true);

        long binaryBytes = BytesPerCall(() =>
        {
            int total = 0;
            foreach (SearchDocument document in ClassificationCorpus)
                total += binary.FeaturesOf(document).Features.Count;
        }, warmup: 1, iterations: 3);

        long countBytes = BytesPerCall(() =>
        {
            int total = 0;
            foreach (SearchDocument document in ClassificationCorpus)
                total += counts.FeaturesOf(document).Features.Count;
        }, warmup: 1, iterations: 3);

        long binaryPerDocument = binaryBytes / ClassificationCorpus.Length;
        long countsPerDocument = countBytes / ClassificationCorpus.Length;

        Assert.True(
            binaryPerDocument <= BinaryBudgetPerDocument,
            $"binary FeaturesOf allocated {binaryPerDocument} B/document, over the {BinaryBudgetPerDocument}-byte budget");
        Assert.True(
            countsPerDocument <= CountsBudgetPerDocument,
            $"count FeaturesOf allocated {countsPerDocument} B/document, over the {CountsBudgetPerDocument}-byte budget");
    }

    /// <summary>
    /// Measured 1.21 MB for a depth-6 tree on the 2,000-document corpus. The 10,000-document
    /// measurement moved from 13.12 MB before the FeatureSet/cache series to 5.72 MB after it,
    /// and the pooled training buffers also keep the per-tree cost bounded.
    /// </summary>
    [Fact]
    public void DecisionTreeTrainingStaysWithinItsBudget()
    {
        const long Budget = 1_700_000;
        var options = new DecisionTreeOptions { MaxDepth = 6, MinDocumentsPerLeaf = 2, MinDocumentFrequency = 2 };

        long allocated = BytesPerCall(() =>
        {
            var classifier = new DecisionTreeClassifier(options: options);
            classifier.Train(ClassificationCorpus);
        }, warmup: 2, iterations: 3);

        Assert.True(
            allocated <= Budget,
            $"training a decision tree allocated {allocated} bytes, over the {Budget}-byte budget");
    }

    /// <summary>
    /// Measured 1.96 MB for five epochs on the 2,000-document corpus. The 10,000-document
    /// five-epoch training fell from 16.99 MB to 9.59 MB across the linear-model and feature-cache
    /// passes, so the previous shape fails this budget.
    /// </summary>
    [Fact]
    public void LinearClassifierTrainingStaysWithinItsBudget()
    {
        const long Budget = 2_700_000;
        var options = new LinearClassifierOptions { Epochs = 5 };

        long allocated = BytesPerCall(() =>
        {
            var classifier = new LinearClassifier(options: options);
            classifier.Train(ClassificationCorpus);
        }, warmup: 2, iterations: 3);

        Assert.True(
            allocated <= Budget,
            $"training a linear classifier allocated {allocated} bytes, over the {Budget}-byte budget");
    }

    /// <summary>
    /// The parser rows not already covered by
    /// <see cref="QueryAllocationBreakdownTests.PhraseAndOperatorParsingStayWithinTheirBudgets"/>.
    /// Measured: plain 248 B, phrase+free 400 B, two phrases 480 B, mixed operators 448 B, prefix
    /// 368 B. Before the span-tokenizer parse these were 392, 848, 1,000, 1,232 and 968 B on the
    /// documented benchmark corpus, and the budgets stay below those old shapes.
    /// </summary>
    [Fact]
    public void RemainingQueryParseShapesStayWithinTheirBudgets()
    {
        const long PlainBudget = 350;
        const long PhraseAndFreeBudget = 540;
        const long TwoPhrasesBudget = 640;
        const long MixedOperatorBudget = 600;
        const long PrefixBudget = 500;

        long plain = BytesPerCall(() => QueryParser.Parse("search engine", Tokenizer.Default));
        long phraseAndFree = BytesPerCall(() => QueryParser.Parse("\"search engine\" ranking", Tokenizer.Default));
        long twoPhrases = BytesPerCall(() => QueryParser.Parse("\"search engine\" \"index query\"", Tokenizer.Default));
        long mixed = BytesPerCall(() => QueryParser.Parse("+search -engine", Tokenizer.Default));
        long prefix = BytesPerCall(() => QueryParser.Parse("needle*", Tokenizer.Default));

        Assert.True(plain <= PlainBudget, $"a plain parse allocated {plain} bytes, over the {PlainBudget}-byte budget");
        Assert.True(
            phraseAndFree <= PhraseAndFreeBudget,
            $"a phrase-plus-free parse allocated {phraseAndFree} bytes, over the {PhraseAndFreeBudget}-byte budget");
        Assert.True(
            twoPhrases <= TwoPhrasesBudget,
            $"a two-phrase parse allocated {twoPhrases} bytes, over the {TwoPhrasesBudget}-byte budget");
        Assert.True(
            mixed <= MixedOperatorBudget,
            $"a mixed required/prohibited parse allocated {mixed} bytes, over the {MixedOperatorBudget}-byte budget");
        Assert.True(prefix <= PrefixBudget, $"a prefix parse allocated {prefix} bytes, over the {PrefixBudget}-byte budget");
    }

    /// <summary>
    /// Measured 1,348,128 B for 500 documents x 20 terms over a 100,000-term vocabulary. Import
    /// resolving terms once into dense ids removed the second string hash per posting and the
    /// per-term count dictionary; the previous shape sits above this 30 %-headroom budget.
    /// </summary>
    [Fact]
    public void SparseImportStaysWithinItsBudget()
    {
        const long Budget = 1_750_000;
        const int Documents = 500;
        const int TermsPerDocument = 20;
        const int Vocabulary = 100_000;

        var random = new Random(11);
        var entries = new SparseIndexEntry[Documents];

        for (int d = 0; d < Documents; d++)
        {
            var weights = new Dictionary<string, float>(TermsPerDocument, StringComparer.Ordinal);

            for (int t = 0; t < TermsPerDocument; t++)
                weights["term" + random.Next(Vocabulary).ToString(CultureInfo.InvariantCulture)] = 0.5f + (t % 5);

            entries[d] = new SparseIndexEntry(
                new SearchDocument("doc-" + d.ToString(CultureInfo.InvariantCulture), "text"),
                weights);
        }

        var engine = new SparseTextSearchEngine(new EmptySparseProvider());
        long allocated = BytesPerCall(() => engine.Import(entries), warmup: 2, iterations: 5);

        Assert.True(
            allocated <= Budget,
            $"importing 500 sparse vectors allocated {allocated} bytes, over the {Budget}-byte budget");
    }

    /// <summary>
    /// Measured on a 1,000-document store: <c>Index</c> 2,017,560 B and <c>Commit</c> 758,968 B.
    /// The write-path passes cut the documented 20,000-document build from 170.13 MB to 133.2 MB
    /// and commit from 136.20 MB to 62.82 MB; the commit budget in particular is far below the
    /// old shape, and the build budget leaves ~21 % headroom.
    /// </summary>
    [Fact]
    public void StoreWritePathStaysWithinItsBudgets()
    {
        const long IndexBudget = 2_450_000;
        const long CommitBudget = 1_020_000;

        string root = Path.Combine(Path.GetTempPath(), "lexisharp-pin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            // Warm the ArrayPool and the segment writer before the measured attempt.
            string warmDirectory = Path.Combine(root, "warm");
            var warm = new SegmentedTextIndex(warmDirectory);
            warm.Index(StoreCorpus);
            using var warmCommitted = warm.Commit();

            string directory = Path.Combine(root, "measured");
            var store = new SegmentedTextIndex(directory);

            long before = GC.GetAllocatedBytesForCurrentThread();
            store.Index(StoreCorpus);
            long indexBytes = GC.GetAllocatedBytesForCurrentThread() - before;

            before = GC.GetAllocatedBytesForCurrentThread();
            using var committed = store.Commit();
            long commitBytes = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(
                indexBytes <= IndexBudget,
                $"indexing 1,000 store documents allocated {indexBytes} bytes, over the {IndexBudget}-byte budget");
            Assert.True(
                commitBytes <= CommitBudget,
                $"committing 1,000 store documents allocated {commitBytes} bytes, over the {CommitBudget}-byte budget");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static SearchDocument[] BuildClassificationCorpus(int documents, int tokens)
    {
        var random = new Random(7);
        var corpus = new SearchDocument[documents];

        for (int i = 0; i < documents; i++)
        {
            var builder = new StringBuilder(tokens * 8);

            for (int t = 0; t < tokens; t++)
                builder.Append(ClassificationWords[random.Next(ClassificationWords.Length)]).Append(' ');

            corpus[i] = new SearchDocument(
                "doc-" + i.ToString(CultureInfo.InvariantCulture),
                builder.ToString(),
                Category: Categories[random.Next(Categories.Length)]);
        }

        return corpus;
    }

    private static SearchDocument[] BuildIndexCorpus(int documents, int tokens, int vocabulary)
    {
        var random = new Random(42);
        var words = Enumerable.Range(0, vocabulary).Select(i => "term" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
        var corpus = new SearchDocument[documents];

        for (int i = 0; i < documents; i++)
        {
            var builder = new StringBuilder(tokens * 8);

            for (int t = 0; t < tokens; t++)
                builder.Append(words[random.Next(words.Length)]).Append(' ');

            corpus[i] = new SearchDocument(
                "doc-" + i.ToString(CultureInfo.InvariantCulture),
                builder.ToString());
        }

        return corpus;
    }

    private sealed class EmptySparseProvider : ISparseEmbeddingProvider
    {
        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(
            string text, EmbeddingUse use, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<string, float>>(new Dictionary<string, float>());
    }
}
