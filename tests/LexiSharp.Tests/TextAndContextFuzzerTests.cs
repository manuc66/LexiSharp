using LexiSharp.Compression;
using LexiSharp.Core;
using LexiSharp.Highlighting;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.MessagePack;
using LexiSharp.Ranking;
using LexiSharp.Sources;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Differential/property fuzz for the text-facing helpers outside the ranked index: chunkers,
/// highlighters and context packing. Checks invariants an arbitrary input must never break.
/// </summary>
public sealed class TextAndContextFuzzerTests
{
    private static readonly string[] Fragments =
    {
        "alpha", "beta", "Café", "naïve", "Don't", "COVID-19", "x", "123",
        ".", "!", "?", ",", ";", ":", "\n", "\n\n", " ", "\t", "«»", "—", "😀", "\u0301",
    };

    private static string RandomText(Random rng, int maxFragments = 30)
    {
        int count = rng.Next(0, maxFragments);
        var parts = new string[count];
        for (int i = 0; i < count; i++)
            parts[i] = Fragments[rng.Next(Fragments.Length)];

        return string.Concat(parts);
    }

    [Fact]
    public void SentenceTextChunker_PreservesSlicesBudgetAndContent()
    {
        var rng = new Random(424242);

        for (int caseIndex = 0; caseIndex < 500; caseIndex++)
        {
            string text = RandomText(rng, 40);
            int budget = rng.Next(1, 40);
            int overlap = rng.Next(0, 3);

            var chunker = new SentenceTextChunker(budget: budget, overlapSentences: overlap);
            IReadOnlyList<TextChunk> chunks = chunker.Chunk("doc", text);

            for (int i = 0; i < chunks.Count; i++)
            {
                TextChunk chunk = chunks[i];
                Assert.Equal("doc", chunk.DocumentId);
                Assert.Equal(i, chunk.Index);
                Assert.True(chunk.Length > 0, $"case={caseIndex} chunk {i} is empty");
                Assert.True(
                    chunk.Start >= 0 && chunk.Start + chunk.Length <= text.Length,
                    $"case={caseIndex} chunk {i} out of bounds: {chunk.Start}+{chunk.Length} vs {text.Length}");
                Assert.Equal(text.Substring(chunk.Start, chunk.Length), chunk.Text);
                Assert.True(
                    chunk.Length <= budget,
                    $"case={caseIndex} budget={budget} chunk={chunk.Length} text='{text}' chunk='{chunk.Text}'");
            }

            if (overlap == 0)
            {
                for (int i = 1; i < chunks.Count; i++)
                {
                    Assert.True(
                        chunks[i].Start >= chunks[i - 1].Start + chunks[i - 1].Length,
                        $"case={caseIndex} overlapping chunks without overlap option: {chunks[i - 1].Start}+{chunks[i - 1].Length} then {chunks[i].Start}");
                }

                string sourceNonWhite = new(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
                string chunkedNonWhite = new(string.Concat(chunks.Select(c => c.Text)).Where(c => !char.IsWhiteSpace(c)).ToArray());
                Assert.True(
                    sourceNonWhite == chunkedNonWhite,
                    $"case={caseIndex} content lost/changed for text='{text}' chunks='{string.Join("|", chunks.Select(c => c.Text))}'");
            }
        }
    }

    [Fact]
    public void TextHighlighter_PreservesTextAndReturnsValidRanges()
    {
        var rng = new Random(777);
        var options = new HighlightOptions
        {
            PreTag = "[[H]]",
            PostTag = "[[/H]]",
            MaxSnippets = rng.Next(1, 5),
            Padding = rng.Next(-2, 15),
        };

        for (int caseIndex = 0; caseIndex < 500; caseIndex++)
        {
            string text = RandomText(rng, 35);
            string[] textTokens = Tokenizer.Default.Tokenize(text).ToArray();
            var terms = new List<string>();
            int termCount = rng.Next(0, 5);
            for (int i = 0; i < termCount; i++)
            {
                if (textTokens.Length > 0 && rng.NextDouble() < 0.7)
                    terms.Add(textTokens[rng.Next(textTokens.Length)]);
                else
                    terms.Add(Fragments[rng.Next(Fragments.Length)]);
            }

            IReadOnlyList<Range> ranges = TextHighlighter.MatchRanges(text, terms, Tokenizer.Default);
            for (int i = 0; i < ranges.Count; i++)
            {
                var range = ranges[i];
                Assert.True(range.Start.Value >= 0 && range.End.Value <= text.Length && range.Start.Value < range.End.Value,
                    $"case={caseIndex} invalid range {range.Start.Value}..{range.End.Value} text length {text.Length}");
                if (i > 0)
                {
                    Assert.True(ranges[i - 1].End.Value <= range.Start.Value,
                        $"case={caseIndex} ranges unsorted/overlapping");
                }
            }

            string full = TextHighlighter.HighlightFull(text, terms, Tokenizer.Default, options);
            string stripped = full.Replace(options.PreTag, string.Empty, StringComparison.Ordinal)
                .Replace(options.PostTag, string.Empty, StringComparison.Ordinal);
            Assert.True(
                stripped == text,
                $"case={caseIndex} HighlightFull changed text for text='{text}' terms='{string.Join(",", terms)}' result='{full}'");

            IReadOnlyList<HighlightSnippet> snippets = TextHighlighter.Highlight(text, terms, Tokenizer.Default, options);
            Assert.True(snippets.Count <= Math.Max(0, options.MaxSnippets));
            foreach (HighlightSnippet snippet in snippets)
            {
                Assert.True(
                    snippet.Start >= 0 && snippet.Start + snippet.Length <= text.Length,
                    $"case={caseIndex} snippet out of bounds {snippet.Start}+{snippet.Length} vs {text.Length}");
                string snippetStripped = snippet.Text
                    .Replace(options.PreTag, string.Empty, StringComparison.Ordinal)
                    .Replace(options.PostTag, string.Empty, StringComparison.Ordinal);
                Assert.Equal(text.Substring(snippet.Start, snippet.Length), snippetStripped);
            }
        }
    }

    [Fact]
    public void MessagePackTextIndexPersistence_RoundTripsRandomIndexes()
    {
        var rng = new Random(271828);

        for (int caseIndex = 0; caseIndex < 60; caseIndex++)
        {
            var index = new InMemoryTextIndex();
            int documentCount = rng.Next(0, 10);

            for (int i = 0; i < documentCount; i++)
            {
                string id = rng.Next(4) == 0 ? $"doc-{i}-😀" : $"doc-{i}";
                string text = RandomText(rng, 15);
                Dictionary<string, string>? fields = rng.Next(2) == 0
                    ? new Dictionary<string, string>
                    {
                        ["category"] = rng.Next(2) == 0 ? "ümlaut" : string.Empty,
                        ["note"] = RandomText(rng, 4),
                    }
                    : null;
                Dictionary<string, string>? textFields = rng.Next(2) == 0
                    ? new Dictionary<string, string>
                    {
                        ["title"] = RandomText(rng, 5),
                    }
                    : null;
                string? category = rng.Next(3) == 0 ? "catégorie" : null;
                index.Add(new SearchDocument(id, text, fields, category, textFields));
            }

            using var stream = new MemoryStream();
            MessagePackTextIndexPersistence.Save(index, stream);
            stream.Position = 0;
            InMemoryTextIndex restored = MessagePackTextIndexPersistence.Load(stream);

            Assert.Equal(index.Count, restored.Count);
            Assert.Equal(index.VocabularySize, restored.VocabularySize);
            Assert.Equal(index.CorpusTokenCount, restored.CorpusTokenCount);
            Assert.Equal(index.AverageDocumentLength, restored.AverageDocumentLength);
            Assert.Equal(index.GetStatistics(), restored.GetStatistics());

            foreach (var before in index.Documents)
            {
                Assert.True(restored.TryGetDocument(before.Id, out var after));
                Assert.Equal(before.Text, after!.Text);
                Assert.Equal(before.Category, after.Category);
                Assert.Equal(
                    before.Fields is null ? null : new Dictionary<string, string>(before.Fields),
                    after.Fields is null ? null : new Dictionary<string, string>(after.Fields));
                Assert.Equal(
                    before.TextFields is null ? null : new Dictionary<string, string>(before.TextFields),
                    after.TextFields is null ? null : new Dictionary<string, string>(after.TextFields));
            }

            foreach (string query in new[] { "alpha", "alpha beta", "Café", "doc" })
            {
                foreach (int scorerKind in new[] { 0, 3, 4, 5 })
                {
                    var originalEngine = new RankedTextSearchEngine(index, BuildScorerForFuzz(scorerKind));
                    var restoredEngine = new RankedTextSearchEngine(restored, BuildScorerForFuzz(scorerKind));
                    AssertSamePageFuzz(
                        originalEngine.Search(query, new SearchOptions(Limit: 20)),
                        restoredEngine.Search(query, new SearchOptions(Limit: 20)),
                        $"case={caseIndex} query='{query}' scorer={scorerKind}");
                }
            }
        }
    }

    private static ITextScorer BuildScorerForFuzz(int kind) => kind switch
    {
        0 => new Bm25Scorer(),
        3 => new TfIdfScorer(),
        4 => new Bm25PlusScorer(),
        5 => new Bm25LScorer(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static void AssertSamePageFuzz(
        IReadOnlyList<SearchResult> expected,
        IReadOnlyList<SearchResult> actual,
        string context)
    {
        Assert.True(expected.Count == actual.Count, $"{context}: count {expected.Count} != {actual.Count}");
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.True(
                expected[i].DocumentId == actual[i].DocumentId,
                $"{context}: at {i} expected '{expected[i].DocumentId}' got '{actual[i].DocumentId}'");
            Assert.True(
                BitConverter.DoubleToInt64Bits(expected[i].Score) == BitConverter.DoubleToInt64Bits(actual[i].Score),
                $"{context}: at {i} score {expected[i].Score:R} != {actual[i].Score:R}");
        }
    }

    [Fact]
    public void ContextPacker_ObeysBudgetDuplicatesAndOrder()
    {
        var rng = new Random(314159);
        var packer = new ContextPacker();

        for (int caseIndex = 0; caseIndex < 500; caseIndex++)
        {
            int hitCount = rng.Next(0, 10);
            var hits = new List<SearchResult>(hitCount);

            for (int i = 0; i < hitCount; i++)
            {
                string id = $"d{rng.Next(0, 6)}";
                string text = rng.Next(4) == 0
                    ? "   "
                    : RandomText(rng, 8);
                double score = rng.Next(5) switch
                {
                    0 => 0,
                    1 => double.NaN,
                    2 => double.PositiveInfinity,
                    3 => -1,
                    _ => rng.Next(1, 10),
                };
                hits.Add(new SearchResult(id, score, new SearchDocument(id, text)));
            }

            int budget = rng.Next(0, 60);
            string separator = rng.Next(3) == 0 ? " | " : "\n\n";
            var options = new ContextPackOptions(Budget: budget, Separator: separator);
            PackedContext pack = packer.Pack(hits, options);

            Assert.Equal(budget, pack.Budget);
            Assert.True(pack.TotalCost >= 0 && pack.TotalCost <= budget, $"case={caseIndex} cost {pack.TotalCost} budget {budget}");
            Assert.Equal(pack.Items.Sum(item => item.Text.Length), pack.TotalCost);
            Assert.Equal(string.Join(separator, pack.Items.Select(item => item.Text)), pack.Text);

            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var seenTexts = new HashSet<string>(StringComparer.Ordinal);
            int lastInputIndex = -1;

            foreach (PackedContextItem item in pack.Items)
            {
                Assert.True(double.IsFinite(item.Score) && item.Score != 0);
                Assert.False(string.IsNullOrWhiteSpace(item.Text));
                Assert.True(seenIds.Add(item.DocumentId), $"case={caseIndex} duplicate id {item.DocumentId}");
                Assert.True(seenTexts.Add(item.Text), $"case={caseIndex} duplicate text");

                int inputIndex = hits.FindIndex(hit =>
                    hit.Score == item.Score && hit.Document.Text == item.Text && hit.DocumentId == item.DocumentId);
                Assert.True(inputIndex > lastInputIndex, $"case={caseIndex} input order not preserved");
                lastInputIndex = inputIndex;
            }
        }
    }
}
