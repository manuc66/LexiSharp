using System.Diagnostics;
using System.Globalization;
using LexiSharp.Demo;
using LexiSharp.Linguistics;
using LexiSharp.Classification;
using LexiSharp.StaticEmbeddings;

var builder = WebApplication.CreateBuilder(args);

// --corpus selects what gets indexed; the built-in corpus is the default so a fresh clone runs with
// no options and no download. --segmentation selects how separators inside a word are treated.
// Both are read here rather than through the configuration builder, because an unknown value has to
// fail before anything is indexed, with a message that says which values exist.
string corpusKey = DemoCorpusCatalog.BuiltIn;
string segmentationName = DemoAnalysis.DefaultName;
string? dataDirectory = null;
string? modelDirectory = null;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--corpus" when i + 1 < args.Length:
            corpusKey = args[++i];
            break;
        case "--segmentation" when i + 1 < args.Length:
            segmentationName = args[++i];
            break;
        case "--data-dir" when i + 1 < args.Length:
            dataDirectory = args[++i];
            break;
        case "--model" when i + 1 < args.Length:
            modelDirectory = args[++i];
            break;
        case "--help" or "-h":
            Console.WriteLine(Usage());
            return 0;
    }
}

DemoCorpusSet corpus;
WordSegmentation segmentation;

try
{
    corpus = DemoCorpusCatalog.Load(corpusKey, dataDirectory, builder.Environment.ContentRootPath);
    segmentation = DemoAnalysis.Resolve(segmentationName);
}
catch (DemoOptionException ex)
{
    await Console.Error.WriteLineAsync(ex.Message);
    await Console.Error.WriteLineAsync();
    await Console.Error.WriteLineAsync(Usage());
    return 1;
}

// Built here rather than left to the container: the five lanes are built in the constructor, and a
// singleton resolved on first use would put the whole indexing cost inside whichever request
// happened to arrive first — a 26-document corpus hides that, a BEIR one does not.
var stopwatch = Stopwatch.StartNew();
DemoSearchService? service = null;
DemoClassificationService classificationService;
StaticEmbeddingModel? embeddingModel = null;

try
{
    if (modelDirectory is not null)
        embeddingModel = new StaticEmbeddingModel(modelDirectory);

    service = new DemoSearchService(corpus, segmentation, embeddingModel);
    classificationService = new DemoClassificationService(corpus, segmentation, embeddingModel);
}
catch (Exception ex)
{
    service?.Dispose();
    await Console.Error.WriteLineAsync($"Failed to index {corpus.Label}: {ex.Message}");
    return 1;
}

// The host disposes services it created, not an instance registered with AddSingleton(instance).
// Own the demo service explicitly as well, so every exit after indexing releases its segment store.
using var serviceOwnership = service!;

stopwatch.Stop();

Console.WriteLine(
    $"Indexed {corpus.Documents.Count} documents of {corpus.Label} "
    + $"[{DemoAnalysis.Name(segmentation)}] in "
    + $"{stopwatch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s.");

builder.Services.AddSingleton(corpus);
builder.Services.AddSingleton(service!);
builder.Services.AddSingleton(classificationService);

// WebApplication owns the service provider: disposing it disposes DemoSearchService, which closes
// the segment mappings and removes its temporary directory.
await using var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/suggest", (DemoSearchService service, string? q, int? limit) =>
    Results.Ok(service.SuggestTerms(q ?? string.Empty, Math.Clamp(limit ?? 8, 1, 25))));

app.MapGet("/api/did-you-mean", (DemoSearchService service, string? q, int? limit) =>
    Results.Ok(service.SuggestQueries(q ?? string.Empty, Math.Clamp(limit ?? 3, 1, 5))));

app.MapGet("/api/compare", (DemoSearchService service, string? q, int? limit, string? sessionId) =>
    string.IsNullOrWhiteSpace(q)
        ? Results.BadRequest(new { error = "The 'q' query parameter is required." })
        : Results.Ok(service.Compare(q, Math.Clamp(limit ?? 6, 1, 25), sessionId)));

app.MapPost("/api/learn", (DemoSearchService service, LearnRequest request) =>
{
    if (string.IsNullOrWhiteSpace(request.Query) || string.IsNullOrWhiteSpace(request.DocumentId))
        return Results.BadRequest(new { error = "The 'query' and 'documentId' fields are required." });

    service.Learn(request.Query, request.DocumentId, request.SessionId, request.Global);
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/explain", (DemoSearchService service, string? q, string? lane, string? id, string? sessionId) =>
{
    if (string.IsNullOrWhiteSpace(q) || string.IsNullOrWhiteSpace(lane) || string.IsNullOrWhiteSpace(id))
        return Results.BadRequest(new { error = "The 'q', 'lane' and 'id' query parameters are required." });

    var explanation = service.Explain(q, lane, id, sessionId);
    return explanation is null ? Results.NotFound() : Results.Ok(explanation);
});

app.MapGet("/api/classify", (DemoClassificationService service, string? text) =>
    string.IsNullOrWhiteSpace(text)
        ? Results.BadRequest(new { error = "The 'text' query parameter is required." })
        : Results.Ok(service.Classify(text)));

app.MapGet("/api/classifier", (DemoClassificationService service) =>
    Results.Ok(service.Info()));

app.MapPost("/api/reinforce", (DemoClassificationService service, ReinforceRequest request) =>
{
    if (string.IsNullOrWhiteSpace(request.Text) || string.IsNullOrWhiteSpace(request.Category))
        return Results.BadRequest(new { error = "text and category are required." });

    service.Reinforce(request.Text, request.Category);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/forget", (DemoClassificationService service) =>
{
    service.ForgetReinforcement();
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/classify-context", (DemoClassificationService service, string? text, string? prior, double? weight, string? candidate, double? candidateWeight) =>
    string.IsNullOrWhiteSpace(text)
        ? Results.BadRequest(new { error = "text is required." })
        : Results.Ok(service.ClassifyWithContext(text, prior ?? string.Empty, weight ?? 1.0, candidate, candidateWeight ?? 1.0)));

app.MapGet("/api/divide", (DemoClassificationService service) =>
    Results.Ok(service.Divide()));

app.MapGet("/api/divide-tree", (DemoClassificationService service) =>
    Results.Ok(new { tree = service.DivideTree() }));

app.MapGet("/api/online-eval", (DemoClassificationService service) =>
    Results.Ok(service.OnlineEvaluate()));

app.MapGet("/api/evaluate", (DemoClassificationService service, DemoCorpusSet corpus) =>
    Results.Ok(service.Evaluate(corpus.Documents)));

app.MapGet("/api/eval-search", (DemoSearchService service) =>
    Results.Ok(service.EvaluateSearch()));

app.MapGet("/api/persist", (DemoClassificationService service) =>
{
    var (bytes, roundTrip) = service.TestPersistence();
    return Results.Ok(new { bytes, roundTrip });
});

app.MapGet("/api/meta", (DemoSearchService service, DemoCorpusSet active) => Results.Ok(new
{
    corpus = new
    {
        active.Key,
        active.Label,
        documents = active.Documents.Count,
    },
    // The analysis is reported because it decides which tokens exist: under flat, "1,000" is the
    // term "000". A page that shows scores without saying how they were produced invites the reader
    // to attribute a difference to the ranking strategy that the tokenizer caused.
    analysis = new
    {
        name = DemoAnalysis.Name(segmentation),
        segmentation = DemoAnalysis.Describe(segmentation),
    },
    // Probed per request rather than captured at startup: which corpora are on disk is a property of
    // the machine, and the page loads this once anyway.
    availableCorpora = DemoCorpusCatalog.Describe(dataDirectory, app.Environment.ContentRootPath),
    // What the segment lane cost: writing the corpus into the store, committing it to one segment, and
    // reopening it from disk the way a restart would. Reported because a reader comparing the segment
    // lane's latency with the lexical lane's has no way to judge the trade without knowing what the
    // store cost to get there.
    segment = new
    {
        indexMs = service.SegmentCost.IndexMs,
        commitMs = service.SegmentCost.CommitMs,
        openMs = service.SegmentCost.OpenMs,
        documents = service.SegmentCost.Documents,
        segments = service.SegmentCost.Segments,
    },
    embeddings = new
    {
        name = service.EmbeddingProviderName,
        dimension = service.EmbeddingDimension,
        signature = service.EmbeddingSignature,
    },
    documentCount = service.DocumentCount,
    queries = active.SampleQueries,
}));

// The awaited host returns when it shuts down, and the value-returning entry point exits with it.
await app.RunAsync();

return 0;

static string Usage() =>
    $"""
     Usage: dotnet run --project samples/LexiSharp.Demo [--corpus <name>] [--segmentation <name>] [--data-dir <path>] [--model <dir>]

       --corpus <name>         {DemoCorpusCatalog.BuiltIn} (default), nfcorpus, scifact or arguana.
                               A BEIR corpus is read from the evaluation harness's data directory;
                               the demo does not download it.
       --segmentation <name>   {DemoAnalysis.DefaultName} (default) or flat. {DemoAnalysis.Describe(WordSegmentation.UnicodeWordBoundaries)}.
       --data-dir <path>       Where to look for corpus files instead of searching for them.
       --model <dir>           Model2Vec checkpoint folder. Replaces the hashing embeddings in the
                               dense, hybrid, MMR and cascade lanes and in the dense classifiers.
                               Without it the demo runs entirely model-free.

     The demo serves on http://localhost:5000 unless ASPNETCORE_URLS says otherwise.
     """;
