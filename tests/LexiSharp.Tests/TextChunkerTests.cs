using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using LexiSharp.Sources;
using Xunit;

namespace LexiSharp.Tests;

public class TextChunkerTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = Directory.CreateTempSubdirectory("lexisharp-chunks-").FullName;
        }

        public string Path { get; }

        public string Write(string relativePath, string content)
        {
            string fullPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(Path, relativePath));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content);
            return fullPath;
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    /// <summary>A caller-owned chunker: paragraphs separated by a blank line, offsets kept.</summary>
    private sealed class ParagraphChunker : ITextChunker
    {
        public string Name => "test-paragraphs";

        public IReadOnlyList<TextChunk> Chunk(string documentId, string text)
        {
            var chunks = new List<TextChunk>();
            int index = 0;
            int start = 0;

            while (start < text.Length)
            {
                int split = text.IndexOf("\n\n", start, StringComparison.Ordinal);
                int end = split < 0 ? text.Length : split;

                if (end > start)
                    chunks.Add(new TextChunk(documentId, index++, text[start..end], start, end - start));

                if (split < 0)
                    break;

                start = split + 2;
            }

            return chunks;
        }
    }

    private sealed class BrokenChunker(IReadOnlyList<TextChunk>? chunks) : ITextChunker
    {
        public string Name => "broken";

        public IReadOnlyList<TextChunk> Chunk(string id, string text) => chunks!;
    }

    [Fact]
    public void SentenceTextChunker_GroupsConsecutiveSentencesUntilTheBudget()
    {
        const string text = "One two. Three four. Five six.";
        var chunker = new SentenceTextChunker(budget: 20);

        var chunks = chunker.Chunk("doc", text);

        Assert.Equal(2, chunks.Count);
        Assert.Equal("One two. Three four.", chunks[0].Text);
        Assert.Equal("Five six.", chunks[1].Text);
        Assert.Equal(0, chunks[0].Index);
        Assert.Equal(1, chunks[1].Index);
        Assert.Equal("doc", chunks[0].DocumentId);
        Assert.Equal("doc#0", chunks[0].Id);
        Assert.Equal("doc#1", chunks[1].Id);
    }

    [Fact]
    public void EveryChunk_IsAVerbatimSliceOfItsSource()
    {
        const string text = "Dr. Smith went home early.\n\nThe pumps failed twice. Repairs took a week!";
        var chunker = new SentenceTextChunker(budget: 30);

        foreach (var chunk in chunker.Chunk("doc", text))
            Assert.Equal(text.Substring(chunk.Start, chunk.Length), chunk.Text);
    }

    [Fact]
    public void ASentenceLongerThanTheBudget_FallsBackToClausesThenWords()
    {
        // No clause punctuation: the fallback reaches words, still as verbatim source slices.
        const string text = "aaaa bbbb cccc dddd eeee ffff";
        var chunker = new SentenceTextChunker(budget: 14);

        var chunks = chunker.Chunk("doc", text);

        Assert.Equal(["aaaa bbbb cccc", "dddd eeee ffff"], chunks.Select(c => c.Text).ToArray());
        foreach (var chunk in chunks)
            Assert.Equal(text.Substring(chunk.Start, chunk.Length), chunk.Text);
    }

    [Fact]
    public void ASentenceWithClauses_SplitsAtClauseBoundariesFirst()
    {
        const string text = "Alpha, beta, gamma, delta, epsilon, zeta.";
        var chunker = new SentenceTextChunker(budget: 15);

        var chunks = chunker.Chunk("doc", text);

        Assert.All(chunks, chunk => Assert.True(chunk.Length <= 15, chunk.Text));
        Assert.Equal("Alpha, beta,", chunks[0].Text);
        Assert.Equal(text.Substring(chunks[^1].Start), chunks[^1].Text);
        foreach (var chunk in chunks)
            Assert.Equal(text.Substring(chunk.Start, chunk.Length), chunk.Text);
    }

    [Fact]
    public void AWordLongerThanTheBudget_IsHardSplitLastResort()
    {
        const string text = "antidisestablishmentarianism is long";
        var chunker = new SentenceTextChunker(budget: 10);

        var chunks = chunker.Chunk("doc", text);

        Assert.All(chunks, chunk => Assert.True(chunk.Length <= 10, chunk.Text));
        Assert.Equal(text.Replace(" ", ""), string.Concat(chunks.Select(c => c.Text)).Replace(" ", ""));
        foreach (var chunk in chunks)
            Assert.Equal(text.Substring(chunk.Start, chunk.Length), chunk.Text);
    }

    [Fact]
    public void ParagraphsAreNeverStraddled()
    {
        const string text = "First para here.\n\nSecond para here.";
        var chunker = new SentenceTextChunker(budget: 1000);

        var chunks = chunker.Chunk("doc", text);

        Assert.Equal(["First para here.", "Second para here."], chunks.Select(c => c.Text).ToArray());
    }

    [Fact]
    public void OverlapSentences_SeedTheNextChunk()
    {
        const string text = "One two. Three four. Five six. Seven eight.";
        var chunker = new SentenceTextChunker(budget: 22, overlapSentences: 1);

        var chunks = chunker.Chunk("doc", text);

        Assert.Equal(
            ["One two. Three four.", "Three four. Five six.", "Five six. Seven eight."],
            chunks.Select(c => c.Text).ToArray());
        Assert.Equal([0, 1, 2], chunks.Select(c => c.Index).ToArray());
    }

    [Fact]
    public void OverlapSentences_IsValidatedAndNamed()
    {
        Assert.Equal("sentence-chunks(100,overlap=2)", new SentenceTextChunker(budget: 100, overlapSentences: 2).Name);
        Assert.Equal("sentence-chunks(100)", new SentenceTextChunker(budget: 100).Name);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SentenceTextChunker(overlapSentences: -1));
    }

    [Fact]
    public void AnAbbreviation_DoesNotEndAChunk()
    {
        // The chunker groups the sentences SentenceSplitter reports, so "Dr." is not a boundary.
        const string text = "Dr. Smith went home. He rested there.";
        var chunker = new SentenceTextChunker(budget: 20);

        var chunks = chunker.Chunk("doc", text);

        Assert.Equal("Dr. Smith went home.", chunks[0].Text);
        Assert.Equal(2, chunks.Count);
    }

    [Fact]
    public void BlankText_ProducesNoChunks()
    {
        var chunker = new SentenceTextChunker();

        Assert.Empty(chunker.Chunk("doc", ""));
        Assert.Empty(chunker.Chunk("doc", "   \n\t  "));
    }

    [Fact]
    public void SentenceTextChunker_ValidatesItsBudgetAndNamesIt()
    {
        Assert.Equal("sentence-chunks(42)", new SentenceTextChunker(budget: 42).Name);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SentenceTextChunker(budget: 0));
        Assert.Throws<ArgumentNullException>(() => new SentenceTextChunker().Chunk(null!, "text"));
        Assert.Throws<ArgumentNullException>(() => new SentenceTextChunker().Chunk("doc", null!));
    }

    [Fact]
    public void ToSearchDocuments_CarriesTheSourceMetadataAndTheChunkProvenance()
    {
        const string text = "One two. Three four. Five six.";
        var document = new LoadedDocument(
            "doc",
            text,
            Fields: new Dictionary<string, string> { ["title"] = "Notes", ["source"] = "elsewhere" },
            Category: "docs",
            TextFields: new Dictionary<string, string> { ["title"] = "Notes" });

        var chunks = DocumentChunking.ToSearchDocuments(document, new SentenceTextChunker(budget: 20));

        Assert.Equal(2, chunks.Count);
        Assert.Equal("doc#0", chunks[0].Id);
        Assert.Equal("doc#1", chunks[1].Id);
        Assert.Equal("Notes", chunks[0].Fields!["title"]);
        Assert.Equal("doc", chunks[0].Fields!["source"]);
        Assert.Equal("0", chunks[0].Fields![TextChunk.ChunkIndexField]);
        Assert.Equal("0", chunks[0].Fields![TextChunk.ChunkStartField]);
        Assert.Equal("20", chunks[0].Fields![TextChunk.ChunkLengthField]);
        Assert.Equal("21", chunks[1].Fields![TextChunk.ChunkStartField]);
        Assert.Equal("docs", chunks[0].Category);
        Assert.Equal("Notes", chunks[0].TextFields!["title"]);
    }

    [Fact]
    public void AFolderScan_ChunksIntoSearchableDocuments()
    {
        using var dir = new TempDir();
        dir.Write("a.md", "---\ntitle: A\n---\nAlpha pumps spin fast. Beta valves close slowly.");
        dir.Write("b.md", "---\ntitle: B\n---\nGamma turbines hum loudly.");

        var documents = MarkdownLoader.LoadDirectory(dir.Path);
        var chunks = DocumentChunking.ToSearchDocuments(documents, new SentenceTextChunker(budget: 24));

        Assert.Equal(["a.md#0", "a.md#1", "a.md#2", "b.md#0", "b.md#1"], chunks.Select(c => c.Id).ToArray());

        var engine = new RankedTextSearchEngine(new InMemoryTextIndex(), new Bm25Scorer());
        engine.Index(chunks);

        var hit = Assert.Single(engine.Search("valves"));
        Assert.Equal("a.md#1", hit.DocumentId);
        Assert.Equal("a.md", hit.Document.Fields!["source"]);
    }

    [Fact]
    public void ACallerChunker_IsHonoredAsIs()
    {
        var document = new LoadedDocument("doc", "first para\n\nsecond para");

        var chunks = DocumentChunking.ToSearchDocuments(document, new ParagraphChunker());

        Assert.Equal(["first para", "second para"], chunks.Select(c => c.Text).ToArray());
        Assert.Equal(["doc#0", "doc#1"], chunks.Select(c => c.Id).ToArray());
        Assert.Equal("12", chunks[1].Fields![TextChunk.ChunkStartField]);
    }

    [Fact]
    public void AChunkerThatChangesTheDocumentId_IsRejectedByName()
    {
        var document = new LoadedDocument("doc", "some text here");

        var exception = Assert.Throws<InvalidOperationException>(() =>
            DocumentChunking.ToSearchDocuments(document, new BrokenChunker([new TextChunk("other", 0, "some", 0, 4)])));

        Assert.Contains("broken", exception.Message);
        Assert.Contains("other", exception.Message);
    }

    [Fact]
    public void AChunkerReturningNull_OrDuplicateIndexes_IsRejected()
    {
        var document = new LoadedDocument("doc", "some text here");

        Assert.Throws<InvalidOperationException>(() =>
            DocumentChunking.ToSearchDocuments(document, new BrokenChunker(null)));

        Assert.Throws<InvalidOperationException>(() =>
            DocumentChunking.ToSearchDocuments(
                document,
                new BrokenChunker([new TextChunk("doc", 0, "some", 0, 4), new TextChunk("doc", 0, "text", 5, 4)])));
    }

    [Fact]
    public void Chunk_ReturnsSpansWithoutRewritingTheDocument()
    {
        var document = LoadedDocumentFixture();

        var chunks = DocumentChunking.Chunk(document, new ParagraphChunker());

        Assert.Equal(2, chunks.Count);
        Assert.Equal("doc", chunks[1].DocumentId);
        Assert.Equal(document.Text.Substring(chunks[1].Start, chunks[1].Length), chunks[1].Text);
    }

    [Fact]
    public void ABudgetMeasure_CountsInTheCallersUnit()
    {
        // The default budget unit is characters; a caller with a token budget passes its own
        // counter (here, words) and the budget is read in that unit.
        const string text = "One two three. Four five six. Seven eight.";
        var chunker = new SentenceTextChunker(
            budget: 4,
            measure: t => t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);

        var chunks = chunker.Chunk("doc", text);

        Assert.Equal(
            ["One two three.", "Four five six.", "Seven eight."],
            chunks.Select(c => c.Text).ToArray());
    }

    [Fact]
    public void ABudgetMeasure_SeesTheWholeCandidateSlice()
    {
        // A measure need not be additive (a tokenizer is not): it receives the candidate chunk.
        const string text = "One two. Three four. Five six.";
        var seen = new List<string>();
        var chunker = new SentenceTextChunker(budget: 4, measure: t =>
        {
            seen.Add(t);
            return t.Length > 10 ? 5 : 1;
        });

        var chunks = chunker.Chunk("doc", text);

        Assert.True(chunks.Count >= 3);
        Assert.Contains("One two. Three four.", seen);
    }

    [Fact]
    public void ABudgetMeasureReturningANegativeCost_IsRejected()
    {
        var chunker = new SentenceTextChunker(budget: 10, measure: _ => -1);

        var exception = Assert.Throws<InvalidOperationException>(() => chunker.Chunk("doc", "One two. Three four."));

        Assert.Contains("negative", exception.Message);
    }

    [Fact]
    public void DocumentChunking_RejectsNullArguments()
    {
        var chunker = new SentenceTextChunker();

        Assert.Throws<ArgumentNullException>(() => DocumentChunking.Chunk(null!, chunker));
        Assert.Throws<ArgumentNullException>(() => DocumentChunking.ToSearchDocuments(LoadedDocumentFixture(), null!));
        Assert.Throws<ArgumentNullException>(() => DocumentChunking.ToSearchDocuments((IEnumerable<LoadedDocument>)null!, chunker));
    }

    private static LoadedDocument LoadedDocumentFixture() =>
        new("doc", "first para\n\nsecond para");
}
