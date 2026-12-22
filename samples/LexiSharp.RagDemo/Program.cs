using System.Globalization;
using LexiSharp.Compression;
using LexiSharp.Core;
using LexiSharp.Embeddings;
using LexiSharp.Hybrid;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using LexiSharp.Sources;
using LexiSharp.StaticEmbeddings;

// A complete RAG path over a folder of markdown notes:
//
//   load folder -> chunk -> index chunks -> search -> diversify -> pack under a budget
//
// Every stage is a LexiSharp seam with the shipped reference implementation wired in: swap
// SentenceTextChunker for your chunker, the embedder for IEmbeddingProvider, and the printed
// context for your generation model. Nothing here calls a network: the default embedder is
// deterministic hashing, and --model loads a local Model2Vec checkpoint instead.
// See README.md beside this file for the stage-by-stage reading.

// --dir points the loader at your own notes; without it the bundled notes/ folder is used.
// --query may be repeated; without it three demo queries run. Budgets are in characters
// unless a measure is supplied to the chunker/packer in code.
string notesDirectory = Path.Combine(AppContext.BaseDirectory, "notes");
int chunkBudget = 160;
int budget = 600;
string? modelDirectory = null;
string? mode = null;
var queries = new List<string>();

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--dir" when i + 1 < args.Length:
            notesDirectory = args[++i];
            break;
        case "--query" when i + 1 < args.Length:
            queries.Add(args[++i]);
            break;
        case "--model" when i + 1 < args.Length:
            modelDirectory = args[++i];
            break;
        case "--mode" when i + 1 < args.Length:
            mode = args[++i];
            break;
        case "--budget":
            if (i + 1 >= args.Length || !TryPositive(args[i + 1], out int parsedBudget))
            {
                await Console.Error.WriteLineAsync("--budget needs a positive integer (characters).");
                await Console.Error.WriteLineAsync();
                await Console.Error.WriteLineAsync(Usage());
                return 1;
            }

            budget = parsedBudget;
            i++;
            break;
        case "--chunk-budget":
            if (i + 1 >= args.Length || !TryPositive(args[i + 1], out int parsedChunkBudget))
            {
                await Console.Error.WriteLineAsync("--chunk-budget needs a positive integer (characters).");
                await Console.Error.WriteLineAsync();
                await Console.Error.WriteLineAsync(Usage());
                return 1;
            }

            chunkBudget = parsedChunkBudget;
            i++;
            break;
        case "--help" or "-h":
            Console.WriteLine(Usage());
            return 0;
        default:
            await Console.Error.WriteLineAsync($"Unknown or incomplete argument '{args[i]}'.");
            await Console.Error.WriteLineAsync();
            await Console.Error.WriteLineAsync(Usage());
            return 1;
    }
}

if (!Directory.Exists(notesDirectory))
{
    await Console.Error.WriteLineAsync($"No such directory: {notesDirectory}. Point --dir at your notes folder.");
    return 1;
}

// Same convention as `lexisharp search`: lexical by default without a model, hybrid when a
// model is supplied. Dense and hybrid need the model's vectors, so they require --model.
string retrievalMode = mode ?? (modelDirectory is null ? "lexical" : "hybrid");

if (retrievalMode is not ("lexical" or "dense" or "hybrid"))
{
    await Console.Error.WriteLineAsync($"Unknown --mode '{retrievalMode}'. Valid: lexical, dense, hybrid.");
    await Console.Error.WriteLineAsync();
    await Console.Error.WriteLineAsync(Usage());
    return 1;
}

if (retrievalMode != "lexical" && modelDirectory is null)
{
    await Console.Error.WriteLineAsync($"--mode {retrievalMode} requires --model <dir>.");
    await Console.Error.WriteLineAsync();
    await Console.Error.WriteLineAsync(Usage());
    return 1;
}

// Stage 1 — load. Front matter becomes fields; the body is the indexed text.
var documents = MarkdownLoader.LoadDirectory(notesDirectory);

if (documents.Count == 0)
{
    await Console.Error.WriteLineAsync($"No markdown documents (*.md, *.markdown, *.mdx) under {notesDirectory}.");
    return 1;
}

// Stage 2 — chunk. The ledger (source id -> full text) is kept for parent expansion below:
// the library chunks and packs, but the document store stays the caller's.
ITextChunker chunker = new SentenceTextChunker(budget: chunkBudget);
var chunks = DocumentChunking.ToSearchDocuments(documents, chunker);
var ledger = documents.ToDictionary(document => document.Id, document => document.Text, StringComparer.Ordinal);

// --model loads a Model2Vec checkpoint (pure managed code, no native library or network); the
// default hashing embedder stays the zero-setup baseline. Either one sits behind IEmbeddingProvider.
IEmbeddingProvider embedder;

try
{
    embedder = modelDirectory is null
        ? new HashingEmbeddingProvider()
        : new StaticEmbeddingModel(modelDirectory);
}
catch (Exception exception) when (
    exception is IOException
        or ArgumentException
        or UnauthorizedAccessException
        or NotSupportedException
        or System.Text.Json.JsonException)
{
    await Console.Error.WriteLineAsync($"Could not load the embedding model '{modelDirectory}': {exception.Message}");
    return 1;
}

// Stage 3 — index the chunks. BM25 sees chunks, so its statistics are chunk statistics. Dense
// and hybrid add a vector lane over the same chunks: cosine over the embedder's vectors, fused
// with BM25 by reciprocal rank fusion — the same three lanes `lexisharp search --mode` exposes.
ITextSearchEngine retrieval;
string lane;

if (retrievalMode == "lexical")
{
    var bm25 = new RankedTextSearchEngine(new InMemoryTextIndex(), new Bm25Scorer());
    bm25.Index(chunks);
    retrieval = bm25;
    lane = "lexical BM25";
}
else
{
    var dense = new InMemoryVectorSearchEngine(embedder);
    dense.Index(chunks);

    if (retrievalMode == "dense")
    {
        retrieval = dense;
        lane = $"dense {embedder.GetType().Name}";
    }
    else
    {
        var bm25 = new RankedTextSearchEngine(new InMemoryTextIndex(), new Bm25Scorer());
        bm25.Index(chunks);
        retrieval = new HybridTextSearchEngine(
            new ITextSearchEngine[] { bm25, dense },
            new ReciprocalRankFusionMerger(),
            sourceNames: new[] { "lexical", "semantic" });
        lane = $"hybrid BM25 + {embedder.GetType().Name} RRF";
    }
}

// Stage 4 — diversify with MMR over the chosen vectors. A real pipeline can swap the embedder
// for its own IEmbeddingProvider; the seam is the same.
var vectors = chunks.ToDictionary(
    chunk => chunk.Id,
    chunk => embedder.GetTextEmbeddingAsync(chunk.Text, EmbeddingUse.Passage).GetAwaiter().GetResult(),
    StringComparer.Ordinal);

ITextSearchEngine engine = new RerankedTextSearchEngine(
    retrieval,
    new MaximalMarginalRelevanceReranker(vectors, lambda: 0.7),
    maxCandidates: 20);

// Stage 5 — pack. The same hits, packed two ways so the trade is visible: chunk-precise
// citations with spans, or parent passages carrying their surroundings at document level.
IContextPacker chunkPacker = new ContextPacker();
IContextPacker parentPacker = new ParentExpandingContextPacker(
    new ContextPacker(),
    sourceId => ledger.GetValueOrDefault(sourceId));

Console.WriteLine($"Loaded {documents.Count} documents from {notesDirectory}");
Console.WriteLine($"Indexed {chunks.Count} chunks (chunk budget {chunkBudget} characters)");
Console.WriteLine($"Retrieval: {lane}");
Console.WriteLine($"Embeddings: {(embedder is StaticEmbeddingModel model ? model.Name + " " + model.EmbeddingSignature : embedder.GetType().Name)} ({embedder.Dimension} dimensions)");

if (queries.Count == 0)
{
    queries.Add("pump vibration cracked coupling");
    queries.Add("BM25 rare terms and document length");
    queries.Add("tomato watering and mulch");
}

foreach (string query in queries)
{
    var hits = engine.Search(query, new SearchOptions(Limit: 10));

    Console.WriteLine();
    Console.WriteLine($"Query: {query}");

    if (hits.Count == 0)
    {
        Console.WriteLine("  (no hits)");
        continue;
    }

    foreach (var hit in hits)
        Console.WriteLine($"  {hit.DocumentId,-14} score {hit.Score.ToString("0.0000", CultureInfo.InvariantCulture)}");

    PrintPack("Packed chunks", chunkPacker.Pack(hits, new ContextPackOptions(Budget: budget)));
    PrintPack("Packed parents (expanded)", parentPacker.Pack(hits, new ContextPackOptions(Budget: budget)));
}

return 0;

static bool TryPositive(string text, out int value) =>
    int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0;

static void PrintPack(string label, PackedContext pack)
{
    Console.WriteLine();
    Console.WriteLine($"  {label} — {pack.TotalCost}/{pack.Budget} characters:");

    if (pack.Items.Count == 0)
    {
        Console.WriteLine("    (nothing fits the budget)");
        return;
    }

    foreach (var item in pack.Items)
    {
        string span = item.Start is int start && item.Length is int length
            ? $"chars {start}..{start + length} of {item.SourceDocumentId}"
            : $"whole {item.SourceDocumentId}";

        Console.WriteLine($"    [{item.DocumentId} <- {span}]");
    }

    Console.WriteLine(pack.Text);
}

static string Usage() =>
    """
    Usage: dotnet run --project samples/LexiSharp.RagDemo [--dir <path>] [--query <text> ...]
           [--budget <characters>] [--chunk-budget <characters>] [--model <dir>]
           [--mode lexical|dense|hybrid]

      --dir <path>            Folder of markdown notes to load (default: the bundled notes/).
      --query <text>          Query to run; repeatable. Default: three demo queries.
      --budget <characters>   Context budget for packing (default: 600).
      --chunk-budget <chars>  Chunk budget for SentenceTextChunker (default: 160).
      --model <dir>           Model2Vec checkpoint folder for retrieval and MMR vectors
                              (default: hashing vectors for MMR; lexical retrieval only).
      --mode <mode>           Retrieval lane: lexical (BM25), dense (vectors), or hybrid
                              (BM25 + vectors by RRF, requires --model). Default: lexical
                              without --model, hybrid with it.

    Web requests: none. BM25/dense/hybrid retrieval, MMR, character budgets; no model download.
    """;
