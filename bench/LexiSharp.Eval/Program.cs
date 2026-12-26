using System.Globalization;
using LexiSharp.Benchmarking;
using LexiSharp.Core;
using LexiSharp.Expansion;
using LexiSharp.Hybrid;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Postgres;
using LexiSharp.Ranking;
using LexiSharp.StaticEmbeddings;

namespace LexiSharp.Eval;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            return await MainCore(args);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
        catch (Exception exception) when (
            exception is ArgumentException or FormatException or OverflowException)
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            return 2;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or System.Text.Json.JsonException
                or NotSupportedException)
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            return 1;
        }
    }

    private static async Task<int> MainCore(string[] args)
    {
        var (exitCode, options, backendLane, sparseLane) = await PrepareRunAsync(args);
        if (exitCode != 0 || options is null)
            return exitCode;

        return await RunEvaluationAsync(options, backendLane, sparseLane);
    }

    private static async Task<(
        int ExitCode, EvalOptions? Options, BackendLane? BackendLane, SparseLane? SparseLane)> PrepareRunAsync(string[] args)
    {
        if (args.Length > 0)
        {
            int? commandExitCode = await RunStandaloneCommandAsync(args);
            if (commandExitCode is not null)
                return (commandExitCode.Value, null, null, null);
        }

        var (options, parseExitCode) = EvalOptions.Parse(args);
        if (options is null)
            return (parseExitCode, null, null, null);

        int? validationExitCode = options.Validate();
        if (validationExitCode is not null)
            return (validationExitCode.Value, null, null, null);

        var (laneExitCode, backendLane, sparseLane) = options.PrepareLanes();
        if (laneExitCode is not null)
            return (laneExitCode.Value, null, null, null);

        // The regression net runs before anything else: a caller who asked to verify wants an answer,
        // not a table plus an answer.
        if (options.VerifyAgainst is not null)
            return (await VerifyReferenceAsync(options), null, null, null);

        return (0, options, backendLane, sparseLane);
    }

    private static async Task<int> RunEvaluationAsync(
        EvalOptions options, BackendLane? backendLane, SparseLane? sparseLane)
    {
        // The one tokenizer every config shares, so the table is comparable within a run.
        (ITokenizer tokenizer, string analysisDescription, TokenizerOptions tokenizerOptions) =
            BuildAnalysis(options.Analyzer, options.Stem);

        IReadOnlyList<BeirDataset> datasets = options.DatasetArg == "all"
            ? BeirDataset.All.Where(dataset => dataset.InAll).ToList()
            : [BeirDataset.Resolve(options.DatasetArg)];

        IReranker? reranker = await CreateRerankerAsync(options);

        Console.WriteLine("LexiSharp evaluation harness — BEIR corpora");
        Console.WriteLine($"Data directory: {options.DataBaseDir}");
        Console.WriteLine($"Tokenization: {analysisDescription}");

        NdcgGain gain = ParseNdcgGain(options.NdcgGain);
        PrintRunDetails(options, gain);

        StaticEmbeddingModel? staticModel = null;

        if (options.StaticModelDir is not null)
        {
            staticModel = new StaticEmbeddingModel(options.StaticModelDir);
            Console.WriteLine(
                $"Static embedding model: {staticModel.Name}, {staticModel.Dimension} dimensions, "
                + $"signature {staticModel.EmbeddingSignature![..12]} — adding a dense and an RRF hybrid row.");
            Console.WriteLine();
        }

        await RunDatasetsAsync(
            options, datasets, tokenizer, tokenizerOptions, analysisDescription, gain,
            reranker, backendLane, sparseLane, staticModel);

        return 0;
    }

    private static async Task<int?> RunStandaloneCommandAsync(string[] args) => args[0] switch
    {
        "classification-centroid" => await CentroidClassificationCommand.RunAsync(args[1..]),
        "classification-online" => await OnlineClassificationCommand.RunAsync(args[1..]),
        "classification-knn" => await NearestNeighborClassificationCommand.RunAsync(args[1..]),
        "classification-new-class" => await NewClassClassificationCommand.RunAsync(args[1..]),
        "classification-tsetlin" => await TsetlinClassificationCommand.RunAsync(args[1..]),
        "classification-collaboration" => await CollaborationClassificationCommand.RunAsync(args[1..]),
        "classification-stacking" => await ClassificationStackingCommand.RunAsync(args[1..]),
        "classification-memory" => await ClassificationMemoryCommand.RunAsync(args[1..]),
        "classification-clauses" => await ClassificationClausesCommand.RunAsync(args[1..]),
        "classification-pair" => await ClassificationPairCommand.RunAsync(args[1..]),
        "classification-pair-meta" => await ClassificationPairMetaCommand.RunAsync(args[1..]),
        "classification-conditional-gate" => await ClassificationConditionalGateCommand.RunAsync(args[1..]),
        "classification-disagreement-gate" => await ClassificationDisagreementGateCommand.RunAsync(args[1..]),
        // The classification lane is a separate verb rather than a flag on the retrieval run: it
        // reads a different corpus format, reports different metrics, and has no query set.
        "classification" => await ClassificationCommand.RunAsync(args[1..]),
        "adaptive-cost" => AdaptiveCostCommand.Run(args[1..]),
        "routing-probe" => await RoutingProbeCommand.RunAsync(args[1..]),
        "fusion-optimize" => await FusionOptimizerCommand.RunAsync(args[1..]),
        _ => null,
    };

    private static async Task<int> VerifyReferenceAsync(EvalOptions options)
    {
        string pinnedPath = options.VerifyAgainst!.Length == 0
            ? LocatePinnedFile(options.DataBaseDir)
            : Path.GetFullPath(options.VerifyAgainst);

        try
        {
            return await ReferenceVerifier.RunAsync(
                PinnedReference.Load(pinnedPath), options.DataBaseDir, options.WritePins, CancellationToken.None);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            // The corpora are downloaded at run time. A dead mirror is not a drift, and the
            // unhandled exception it used to produce aborted the process with no explanation a
            // reader could act on.
            Console.Error.WriteLine(
                "--verify-reference could not download the corpora: " + exception.Message);
            Console.Error.WriteLine(
                "The pinned numbers were not re-checked. This is a network failure, not a drift.");
            return 1;
        }
    }

    private static async Task<IReranker?> CreateRerankerAsync(EvalOptions options)
    {
        if (!options.Rerank)
            return null;

        string rerankCache = Path.Combine(options.DataBaseDir, "models", "cross-encoder");
        await CrossEncoderModels.EnsureFilesAsync(rerankCache, CancellationToken.None);

        if (options.RerankPackage || Environment.GetEnvironmentVariable("LEXISHARP_EVAL_RERANK_PACKAGE") == "1")
        {
            var reranker = new PackageCrossEncoderReranker(
                Path.Combine(rerankCache, "onnx", "model.onnx"),
                Path.Combine(rerankCache, "vocab.txt"));

            Console.WriteLine(
                $"Cross-encoder reranker enabled through LexiSharp.Onnx ({CrossEncoderModels.ModelId}, {options.RerankCandidates} candidates/query).");
            return reranker;
        }

        var sessionOptions = new Microsoft.ML.OnnxRuntime.SessionOptions();
        sessionOptions.AppendExecutionProvider_CPU();
        sessionOptions.IntraOpNumThreads = 4;
        sessionOptions.InterOpNumThreads = 1;

        var session = new Microsoft.ML.OnnxRuntime.InferenceSession(
            Path.Combine(rerankCache, "onnx", "model.onnx"), sessionOptions);

        var directReranker = new CrossEncoderReranker(
            new BertTokenizer(Path.Combine(rerankCache, "vocab.txt")), session);

        Console.WriteLine(
            $"Cross-encoder reranker enabled ({CrossEncoderModels.ModelId}, {options.RerankCandidates} candidates/query).");
        Console.WriteLine();
        return directReranker;
    }

    private static void PrintRunDetails(EvalOptions options, NdcgGain gain)
    {
        Console.WriteLine(
            $"nDCG gains: {(gain == NdcgGain.Linear ? "linear (gain = rel, the convention the published figures use)" : "exponential (2^rel - 1, the library default)")}.");

        if (options.ExcludeQueryDocument)
        {
            Console.WriteLine(
                "Excluded: the document whose id equals the query id, which is the convention the " +
                "published ArguAna figure was produced under. Affects only corpora that number " +
                "their queries as documents (ArguAna: 1298 of 1406 test queries); a no-op elsewhere.");
        }

        if (options.ParseQuerySyntax)
        {
            Console.WriteLine(
                "Query syntax ON: \"a phrase\" requires adjacency, term* is a prefix, term~ is fuzzy. " +
                "The published baselines apply none of this to their queries, so a run with it on is " +
                "not comparable with them.");
        }
        else
        {
            Console.WriteLine(
                "Query syntax OFF: each query is literal text, as in the published baselines. A straight " +
                "double quote is a separator here, not a phrase delimiter — on ArguAna that is the " +
                "difference between 9.8% of queries collapsing and none of them doing so.");
        }

        if (options.TuneSearchOptions)
        {
            Console.WriteLine(
                "Tuning convention: candidate searches use this run's SearchOptions " +
                $"(query syntax {(options.ParseQuerySyntax ? "on" : "off")}), so the tuned rows are fitted " +
                "under the convention they are reported with.");
        }

        if (options.HeldOutFraction is { } heldOutShare)
        {
            Console.WriteLine(
                $"Held-out split: {heldOutShare.ToString("0.###", CultureInfo.InvariantCulture)} of the " +
                "scored validation queries are withheld from fitting. Rule: FNV-1a 64 of the query id " +
                "modulo 1,000,000; a bucket below the share is the score set, the rest is the fit set. " +
                "The tuned rows are fitted and scored on the fit set, and their score-set figures are " +
                "printed beside them.");
        }

        Console.WriteLine();
    }

    private static async Task RunDatasetsAsync(
        EvalOptions options,
        IReadOnlyList<BeirDataset> datasets,
        ITokenizer tokenizer,
        TokenizerOptions tokenizerOptions,
        string analysisDescription,
        NdcgGain gain,
        IReranker? reranker,
        BackendLane? backendLane,
        SparseLane? sparseLane,
        StaticEmbeddingModel? staticModel = null)
    {
        foreach (BeirDataset dataset in datasets)
        {
            await RunDatasetAsync(
                dataset, options.DataBaseDir, options.TopK, options.Limit, tokenizer, tokenizerOptions,
                analysisDescription, gain, options.ExcludeQueryDocument, options.FingerprintOnly,
                options.ReferenceBm25, options.QueryFrequency, options.ScoreRounding,
                options.SaturationConstant, options.SinglePrecision, options.Dense, options.DensePackage,
                options.DenseSeq, options.Tuned, reranker, options.RerankCandidates, options.RunPath,
                options.ScoreRunPath,
                options.Jobs, options.IndexCache, options.ParseQuerySyntax, options.QuerySyntaxReference,
                options.Segment, options.TuneBm25F, options.TuneSearchOptions, options.Bm25Va,
                options.TuneBm25Va, options.AnalyzePath, options.AnalyzeBaseline, options.AnalyzeCandidate,
                options.DisagreementLeft, options.DisagreementRight, options.ExpandDensities,
                options.ExpandRankings, options.ReweightStrengths, options.ReweightMode,
                options.ReweightMinTerms, options.QuerySaturations, options.HybridNormalizers,
                options.SpreadAlphas, options.SpreadWindow, options.AnnEfValues, options.AnnConnection,
                backendLane, options.RerankCacheDir, options.HeldOutFraction, sparseLane, options.Bootstrap,
                options.BootstrapResamples, options.BootstrapBaseline, options.BootstrapCorrection,
                options.DiagnoseDocument, options.DiagnoseQuery, options.DiagnoseDepth,
                options.AnalysisDiff, options.Stem, staticModel);
            Console.WriteLine();
        }
    }

    private sealed class EvalOptions
    {
        public string DataBaseDir = Path.Combine(AppContext.BaseDirectory, "../../../data");
        public string DatasetArg = "nfcorpus";
        public int TopK = 10;
        public int? Limit;
        public int DenseSeq = 256;
        public bool Dense;
        public bool DensePackage;
        public string? StaticModelDir;
        public bool RerankPackage;
        public bool Tuned = true;
        public bool Rerank;
        public int RerankCandidates = 100;
        public bool Stem;
        public string Analyzer = "default";
        public bool ExcludeQueryDocument;
        public string NdcgGain = "exponential";
        public bool FingerprintOnly;
        public Bm25Parameters? ReferenceBm25;
        public string? VerifyAgainst;
        public bool WritePins;
        public bool QueryFrequency;
        public bool ScoreRounding;
        public bool SaturationConstant = true;
        public bool SinglePrecision;
        public string? RunPath;
        public string? ScoreRunPath;
        public int Jobs = DefaultJobs();
        public string? IndexCache;

        // Per-query analysis is opt-in and writes a file rather than printing a table: it is one row
        // per query per configuration, which is tens of thousands of lines on ArguAna and has no
        // readable form on a terminal. The baseline defaults to the plain BM25 row because that is
        // the row every other row in this harness is read against.
        public string? AnalyzePath;
        public string AnalyzeBaseline = "BM25 (k1=1.5, b=0.75)";
        public string? AnalyzeCandidate;

        // Paired bootstrap over queries: opt-in because it captures every ranking and resamples it,
        // which a default table does not need.
        public bool Bootstrap;
        public int BootstrapResamples = 10_000;
        public string BootstrapBaseline = "BM25 (k1=1.5, b=0.75)";
        public BootstrapCorrection BootstrapCorrection = BootstrapCorrection.Holm;

        // The pair the disagreement columns are measured between — normally the lexical row and a
        // dense row, because the signal exists to explain what a third stage adds on top of two
        // retrievers that answer differently. Two flags and not one comma-separated value: the
        // default baseline is literally "BM25 (k1=1.5, b=0.75)", and a separator that a configuration
        // name can contain is a flag that cannot name that configuration.
        public string? DisagreementLeft;
        public string? DisagreementRight;

        // Query-side expansion sweep. Empty means off, so a default run learns nothing and pays
        // nothing: the expander's learning pass is the one genuinely expensive step in a run, at
        // seconds and hundreds of megabytes per learned model on SciFact.
        public List<double> ExpandDensities = new();
        public List<ExpansionRanking> ExpandRankings = new();

        // Query-term reweighting. Empty means off: the learning pass is the same one expansion
        // pays for, and a default run learns nothing.
        public List<double> ReweightStrengths = new();
        public QueryTermWeightingMode ReweightMode = QueryTermWeightingMode.Redundancy;
        public int ReweightMinTerms;

        // Query-side saturation (k3). Empty means off, and it costs nothing to leave off: the
        // weighter is one object per row and the rows only exist when asked for.
        public List<double> QuerySaturations = new();

        // Hybrid score normalizers. Empty means off: the default hybrid rows keep the max
        // normalizer they always had, and one row per requested normalizer is added beside them.
        public List<IScoreNormalizer> HybridNormalizers = new();

        // Spread-tf sweep. Empty means off: the scorer declines the fast paths, so a default run
        // pays neither the positions reads nor the slower per-document loop.
        public List<double> SpreadAlphas = new();
        public int SpreadWindow = 8;

        // The ANN curve is a separate lane from the metrics table: it reports a recall/latency curve
        // over the pgvector index, and it needs a live server, so it is opt-in on both counts.
        public List<int> AnnEfValues = new();
        public string? AnnConnection;

        // The backend row is the same kind of lane for the same reasons: a live server, and a ranking
        // function the in-memory table's scorer seam cannot express. Named separately from
        // --ann-connection because the two lanes connect to different places in general, and one
        // connection string standing for both would be a default nobody chose.
        public string? BackendKind;
        public string? BackendConnection;
        public string BackendConfig = "simple";
        public Bm25Parameters? BackendBm25;
        public List<int> BackendEfValues = new();
        public List<double> BackendThresholds = new();

        // The sparse row consumes vectors that were produced outside this harness — the library never
        // runs a model — so the lane takes a directory and nothing else: the model, the truncation
        // and the top-k are read from the producer's manifest, because a flag here could disagree
        // with the file the run actually read.
        public string? SparseVectorsDir;

        // The lexical and BM25 rows' tsquery rule: "all" (the historical AND) or "any" (a
        // disjunction of the query's lexemes). Parsed with the lane below, so a typo fails on a
        // message rather than an unhandled exception.
        public string? BackendMatch;

        // The BM25 row's re-rank pool. A flag because it is the one knob that trades recall for
        // cost, and a measurement of what the pool costs is what a reader needs to set it.
        public string? BackendPool;

        // The BM25 row's candidate gate: rare terms or the whole query, and the document-frequency
        // ceiling a term must stay under. Two flags because the second only means anything with
        // the first.
        public string? BackendGate;
        public string? BackendGateBudget;

        // The lexical row's tsv weighting, as "title=A[,summary=B]" — parsed after the pair check
        // below, so a malformed spec fails on a message rather than an unhandled exception.
        public string? BackendFieldWeights;

        // Where the rerank cache lives. Defaulted inside the dataset loop (one file per corpus), and a
        // directory rather than a file because --dataset all would otherwise share one file between
        // corpora whose document ids collide.
        public string? RerankCacheDir;

        // Document diagnosis: a different question from the table's — not « how does this corpus
        // score » but « why does no technique surface this document ». Off by default because it
        // replaces the metrics table rather than adding to it, and because it builds a second,
        // analysis-free control index to decide between the two no-overlap causes.
        public string? DiagnoseDocument;
        public string? DiagnoseQuery;
        public int? DiagnoseDepth;

        // The retrieval-level counterpart of the fingerprint: that one counts terms, this one says
        // which judged (query, document) pairs a second analysis would reach differently.
        public string? AnalysisDiff;

        // Off by default, because every query in a BEIR corpus is natural language and the published
        // figures apply no query language to it: the query string goes to the analyzer whole. Left on,
        // a straight double quote in an argument — 138 of ArguAna's 1,406 test queries, measured —
        // becomes a phrase delimiter and the query collapses. Stated in the output either way, since
        // which of the two ran is part of what a number means.
        public bool ParseQuerySyntax;
        public bool QuerySyntaxReference;
        // BM25F's own tuner is 29 evaluations where BM25's is 25 and the deltas' are 125; opt-in so a
        // default run and the pinned replay do not pay for a row that answers a narrower question.
        public bool TuneBm25F;
        // BM25VA's rows are opt-in for the same reason as the BM25F tuner's: they answer a narrower
        // question (does verboseness beat length as the normalization statistic?) and a default run
        // should keep the rows and the run time it had.
        public bool Bm25Va;
        // Fitting (k1, b) for BM25VA is 25 full search passes over the validation set; on ArguAna a
        // single pass is already the slowest row in the table, so the tuned row is opt-in on top of
        // the fixed points rather than implied by them.
        public bool TuneBm25Va;
        // Opt-in for the same reason: fitting the tuned rows under this run's query-reading convention
        // changes their parameters on a corpus whose queries carry syntax, and the tuned rows already
        // published were fitted through the tuners' defaults. A default run keeps that convention.
        public bool TuneSearchOptions;
        public bool Segment;

        // The held-out share: opt-in, because the published tuned rows are in-sample figures produced
        // on the whole query set and a fraction would re-fit them. Null is "no split".
        public double? HeldOutFraction;
        public int ParseExitCode;

        public static (EvalOptions? Options, int ExitCode) Parse(string[] args)
        {
            var options = new EvalOptions();

            for (int i = 0; i < args.Length; i++)
            {
                if (options.TryParseRetrievalArgument(args, ref i)
                    || options.TryParseQueryArgument(args, ref i)
                    || options.TryParseAnalysisArgument(args, ref i)
                    || options.TryParseBackendArgument(args, ref i))
                {
                    if (options.ParseExitCode != 0)
                        return (null, options.ParseExitCode);

                    continue;
                }

                if (args[i] is "--help" or "-h")
                {
                    PrintHelp();
                    return (null, 0);
                }

                Console.Error.WriteLine($"Unknown argument: {args[i]}");
                PrintHelp();
                return (null, 2);
            }

            return (options, 0);
        }

        private bool TryParseRetrievalArgument(string[] args, ref int i) =>
            TryParseDatasetArgument(args, ref i)
            || TryParseRetrievalModeArgument(args, ref i)
            || TryParseReferenceScoringArgument(args, ref i)
            || TryParseVerificationArgument(args, ref i);

        private bool TryParseDatasetArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--data" when i + 1 < args.Length:
                    DataBaseDir = args[++i];
                    return true;
                case "--dataset" when i + 1 < args.Length:
                    DatasetArg = args[++i];
                    return true;
                case "--top-k" when i + 1 < args.Length:
                    TopK = ParsePositive(args[++i], "--top-k");
                    return true;
                case "--limit" when i + 1 < args.Length:
                    Limit = ParsePositive(args[++i], "--limit");
                    return true;
                case "--dense-seq" when i + 1 < args.Length:
                    DenseSeq = ParsePositive(args[++i], "--dense-seq");
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseRetrievalModeArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--dense":
                    Dense = true;
                    return true;
                case "--dense-package":
                    DensePackage = true;
                    return true;
                case "--static-model" when i + 1 < args.Length:
                    StaticModelDir = args[++i];
                    return true;
                case "--rerank-package":
                    RerankPackage = true;
                    return true;
                case "--no-tuned":
                    Tuned = false;
                    return true;
                case "--rerank":
                    Rerank = true;
                    return true;
                case "--rerank-top" when i + 1 < args.Length:
                    RerankCandidates = ParsePositive(args[++i], "--rerank-top");
                    return true;
                case "--stem" when i + 1 < args.Length:
                    Stem = ParseStem(args[++i]);
                    return true;
                case "--analyzer" when i + 1 < args.Length:
                    Analyzer = args[++i];
                    return true;
                case "--exclude-query-doc":
                    ExcludeQueryDocument = true;
                    return true;
                case "--ndcg-gain" when i + 1 < args.Length:
                    NdcgGain = args[++i];
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseReferenceScoringArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--fingerprint":
                    FingerprintOnly = true;
                    return true;
                case "--query-term-frequency":
                    QueryFrequency = true;
                    return true;
                case "--reference-score-rounding":
                    ScoreRounding = true;
                    return true;
                case "--omit-saturation-constant":
                    SaturationConstant = false;
                    return true;
                case "--single-precision-bm25":
                    SinglePrecision = true;
                    return true;
                case "--reference-bm25" when i + 1 < args.Length:
                    ReferenceBm25 = ParseBm25Parameters(args[++i]);
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseVerificationArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                // The two-argument form has to be tested first: a bare --verify-reference would
                // otherwise consume the next flag as its path.
                case "--verify-reference" when i + 1 < args.Length && !args[i + 1].StartsWith("--"):
                    VerifyAgainst = args[++i];
                    return true;
                case "--verify-reference":
                    VerifyAgainst = string.Empty;
                    return true;
                case "--write":
                    WritePins = true;
                    return true;
                case "--run" when i + 1 < args.Length:
                    RunPath = args[++i];
                    return true;
                case "--score-run" when i + 1 < args.Length:
                    ScoreRunPath = args[++i];
                    return true;
                case "--jobs" when i + 1 < args.Length:
                    Jobs = ParsePositive(args[++i], "--jobs");
                    return true;
                case "--index-cache" when i + 1 < args.Length:
                    IndexCache = args[++i];
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseQueryArgument(string[] args, ref int i) =>
            TryParseIndexConventionArgument(args, ref i)
            || TryParseTuningArgument(args, ref i)
            || TryParseExpansionArgument(args, ref i)
            || TryParseScoreShapeArgument(args, ref i);

        private bool TryParseIndexConventionArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--query-syntax":
                    ParseQuerySyntax = true;
                    return true;
                case "--reference-index-statistics":
                    QuerySyntaxReference = true;
                    return true;
                case "--segment":
                    Segment = true;
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseTuningArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--tune-bm25f":
                    TuneBm25F = true;
                    return true;
                case "--bm25va":
                    Bm25Va = true;
                    return true;
                case "--tune-bm25va":
                    TuneBm25Va = true;
                    Bm25Va = true;
                    return true;
                case "--tune-search-options":
                    TuneSearchOptions = true;
                    return true;
                case "--heldout" when i + 1 < args.Length:
                    HeldOutFraction = ParseUnitFraction(args[++i], "--heldout");
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseExpansionArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--expand-density" when i + 1 < args.Length:
                    ExpandDensities.AddRange(ParseDensities(args[++i]));
                    return true;
                case "--expand-ranking" when i + 1 < args.Length:
                    ExpandRankings.AddRange(ParseRanking(args[++i]));
                    return true;
                case "--reweight" when i + 1 < args.Length:
                    ReweightStrengths.AddRange(ParseStrengths(args[++i]));
                    return true;
                case "--reweight-mode" when i + 1 < args.Length:
                    ReweightMode = ParseReweightMode(args[++i]);
                    return true;
                case "--reweight-min-terms" when i + 1 < args.Length:
                    ReweightMinTerms = ParseNonNegative(args[++i], "--reweight-min-terms");
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseScoreShapeArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--query-saturation" when i + 1 < args.Length:
                    QuerySaturations.AddRange(ParseStrengths(args[++i]));
                    return true;
                case "--hybrid-normalizer" when i + 1 < args.Length:
                    HybridNormalizers.AddRange(ParseNormalizers(args[++i]));
                    return true;
                case "--spread" when i + 1 < args.Length:
                    SpreadAlphas.AddRange(ParseAlphas(args[++i]));
                    return true;
                case "--spread-window" when i + 1 < args.Length:
                    SpreadWindow = ParsePositive(args[++i], "--spread-window");
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseAnalysisArgument(string[] args, ref int i) =>
            TryParseQueryAnalysisArgument(args, ref i)
            || TryParseBootstrapArgument(args, ref i)
            || TryParseDiagnosisArgument(args, ref i);

        private bool TryParseQueryAnalysisArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--analyze" when i + 1 < args.Length:
                    AnalyzePath = args[++i];
                    return true;
                case "--analyze-baseline" when i + 1 < args.Length:
                    AnalyzeBaseline = args[++i];
                    return true;
                case "--analyze-candidate" when i + 1 < args.Length:
                    AnalyzeCandidate = args[++i];
                    return true;
                case "--analyze-disagreement-left" when i + 1 < args.Length:
                    DisagreementLeft = args[++i];
                    return true;
                case "--analyze-disagreement-right" when i + 1 < args.Length:
                    DisagreementRight = args[++i];
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseBootstrapArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--bootstrap":
                    Bootstrap = true;
                    return true;
                case "--bootstrap-resamples" when i + 1 < args.Length:
                    BootstrapResamples = ParsePositive(args[++i], "--bootstrap-resamples");
                    return true;
                case "--bootstrap-baseline" when i + 1 < args.Length:
                    BootstrapBaseline = args[++i];
                    return true;
                case "--bootstrap-correction" when i + 1 < args.Length:
                    return TryParseBootstrapCorrection(args[++i]);
                default:
                    return false;
            }
        }

        private bool TryParseDiagnosisArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--diagnose-doc" when i + 1 < args.Length:
                    DiagnoseDocument = args[++i];
                    return true;
                case "--diagnose-query" when i + 1 < args.Length:
                    DiagnoseQuery = args[++i];
                    return true;
                case "--diagnose-depth" when i + 1 < args.Length:
                    DiagnoseDepth = ParsePositive(args[++i], "--diagnose-depth");
                    return true;
                case "--analysis-diff" when i + 1 < args.Length:
                    AnalysisDiff = args[++i];
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseBackendArgument(string[] args, ref int i) =>
            TryParseAnnArgument(args, ref i)
            || TryParseBackendConnectionArgument(args, ref i)
            || TryParseBackendRankingArgument(args, ref i)
            || TryParseBackendIndexArgument(args, ref i);

        private bool TryParseAnnArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--ann-ef" when i + 1 < args.Length:
                    AnnEfValues.AddRange(ParsePositiveInts(args[++i], "--ann-ef"));
                    return true;
                case "--ann-connection" when i + 1 < args.Length:
                    AnnConnection = args[++i];
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseBackendConnectionArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--backend" when i + 1 < args.Length:
                    BackendKind = args[++i];
                    return true;
                case "--backend-connection" when i + 1 < args.Length:
                    BackendConnection = args[++i];
                    return true;
                case "--backend-config" when i + 1 < args.Length:
                    BackendConfig = args[++i];
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseBackendRankingArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--backend-bm25" when i + 1 < args.Length:
                    BackendBm25 = ParseBm25Parameters(args[++i]);
                    return true;
                case "--backend-match" when i + 1 < args.Length:
                    BackendMatch = args[++i];
                    return true;
                case "--backend-pool" when i + 1 < args.Length:
                    BackendPool = args[++i];
                    return true;
                case "--backend-gate" when i + 1 < args.Length:
                    BackendGate = args[++i];
                    return true;
                case "--backend-gate-budget" when i + 1 < args.Length:
                    BackendGateBudget = args[++i];
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseBackendIndexArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--backend-ef" when i + 1 < args.Length:
                    BackendEfValues.AddRange(ParsePositiveInts(args[++i], "--backend-ef"));
                    return true;
                case "--backend-threshold" when i + 1 < args.Length:
                    BackendThresholds.AddRange(ParseThresholds(args[++i]));
                    return true;
                case "--backend-field-weights" when i + 1 < args.Length:
                    BackendFieldWeights = args[++i];
                    return true;
                case "--sparse" when i + 1 < args.Length:
                    SparseVectorsDir = args[++i];
                    return true;
                case "--rerank-cache" when i + 1 < args.Length:
                    RerankCacheDir = args[++i];
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseBootstrapCorrection(string value)
        {
            switch (value.ToLowerInvariant())
            {
                case "none":
                    BootstrapCorrection = BootstrapCorrection.None;
                    return true;
                case "holm":
                    BootstrapCorrection = BootstrapCorrection.Holm;
                    return true;
                case "bh":
                case "benjamini-hochberg":
                    BootstrapCorrection = BootstrapCorrection.BenjaminiHochberg;
                    return true;
                default:
                    Console.Error.WriteLine(
                        "--bootstrap-correction expects none, holm or bh.");
                    ParseExitCode = 2;
                    return true;
            }
        }

        public int? Validate() =>
            ValidateMetricDepth()
            ?? ValidateScoreRunMode()
            ?? ValidateAnalysisOptions()
            ?? ValidateDiagnosisOptions()
            ?? ValidateBackendOptions();

        private int? ValidateScoreRunMode()
        {
            if (ScoreRunPath is null)
                return null;

            if (DatasetArg == "all")
            {
                Console.Error.WriteLine(
                    "--score-run scores one corpus at a time: a run's query ids belong to one corpus's " +
                    "qrels, so name a single --dataset.");
                return 2;
            }

            var inert = new List<string>();
            CollectInertReportFlags(inert);
            CollectInertLaneFlags(inert);
            CollectInertTuningFlags(inert);
            if (Dense || DensePackage) inert.Add("--dense");
            if (Rerank || RerankPackage) inert.Add("--rerank");
            if (StaticModelDir is not null) inert.Add("--static-model");
            if (DiagnoseDocument is not null) inert.Add("--diagnose-doc");
            if (AnalysisDiff is not null) inert.Add("--analysis-diff");
            if (Segment) inert.Add("--segment");

            if (inert.Count == 0)
                return null;

            Console.Error.WriteLine(
                "--score-run scores a TREC run instead of building an index, so " +
                string.Join(", ", inert) + " would not be used. Drop " +
                (inert.Count == 1 ? "it" : "them") + ", or drop --score-run.");
            return 2;
        }

        private int? ValidateMetricDepth()
        {
            // The table's metric names are fixed at @10. Refuse a shallower retrieval instead of
            // publishing a truncated @1 measurement under an @10 heading.
            if (TopK >= MetricDepth.Cutoff)
                return null;

            Console.Error.WriteLine(
                $"--top-k must be at least {MetricDepth.Cutoff}: this harness reports metrics at @{MetricDepth.Cutoff}.");
            return 2;
        }

        private int? ValidateAnalysisOptions()
        {
            // A flag combination a store cannot honour, refused where a return code exists rather than
            // reported as a number under a configuration the run did not use.
            if (Segment && QuerySyntaxReference)
            {
                Console.Error.WriteLine(
                    "--segment cannot run with --reference-index-statistics: a segment stores exact document " +
                    "lengths and has no quantized form, so the index conventions that reproduction needs are not " +
                    "ones a store can hold.");
                return 2;
            }

            // Checked before the retrieval runs, not at write time: a mistyped pair would otherwise be
            // discovered after the whole table was scored, and the flag that half a pair names is the one
            // a caller is most likely to have forgotten.
            if ((DisagreementLeft is null) != (DisagreementRight is null))
            {
                Console.Error.WriteLine(
                    "--analyze-disagreement-left and --analyze-disagreement-right name a pair and must be given " +
                    "together: the columns measure how far apart two configurations' rankings are, and one name " +
                    "does not say what it is measured against.");
                return 2;
            }

            if (DisagreementLeft is not null && AnalyzePath is null)
            {
                Console.Error.WriteLine(
                    "--analyze-disagreement-left/right require --analyze: the distance is computed from the " +
                    "per-query rankings that --analyze is what captures.");
                return 2;
            }

            return ValidateHeldOutOptions();
        }

        private int? ValidateHeldOutOptions()
        {
            if (HeldOutFraction is null)
                return null;

            // The analysis file is one row per query per configuration, and a held-out run scores its tuned
            // rows on the fit set only. Writing the file would either skip those rows for some queries or
            // report a delta against a baseline covering a different set; both read as a complete table and
            // are not one.
            if (AnalyzePath is not null)
            {
                Console.Error.WriteLine(
                    "--heldout cannot run with --analyze: the analysis file expects every configuration to " +
                    "score every query, and a held-out run scores its tuned rows on the fit set only.");
                return 2;
            }

            // The bootstrap compares configurations on the same query set; a held-out run scores its
            // tuned rows on the fit set only, so there is no single paired set to resample.
            if (Bootstrap)
            {
                Console.Error.WriteLine(
                    "--heldout cannot run with --bootstrap: the bootstrap compares configurations on one " +
                    "query set, and a held-out run scores its tuned rows on the fit set only.");
                return 2;
            }

            // The pinned replay fits and scores the default table; a split would silently be ignored by it.
            if (VerifyAgainst is not null)
            {
                Console.Error.WriteLine(
                    "--heldout cannot run with --verify-reference: the replay compares the default in-sample " +
                    "table, so the split would not be measured.");
                return 2;
            }

            if (FingerprintOnly)
            {
                Console.Error.WriteLine(
                    "--heldout cannot run with --fingerprint: a fingerprint run stops before any query is " +
                    "scored, so there is nothing to split.");
                return 2;
            }

            return null;
        }

        private int? ValidateDiagnosisOptions() =>
            ValidateDiagnosisModeConflict()
            ?? ValidateSelectedDiagnosisMode();

        private int? ValidateDiagnosisModeConflict()
        {
            // Two modes replace the metrics table: the per-document diagnosis and the per-corpus
            // analysis diff. Both read the index and print, so a flag whose output lives only in the
            // table would vanish silently — the same rule --heldout and --sparse are already refused
            // under above.
            if (DiagnoseDocument is not null && AnalysisDiff is not null)
            {
                Console.Error.WriteLine(
                    "--diagnose-doc diagnoses one document and --analysis-diff compares two analyses over " +
                    "the corpus, and both replace the metrics table. Give one or the other.");
                return 2;
            }

            return null;
        }

        private int? ValidateSelectedDiagnosisMode()
        {
            if (DiagnoseDocument is null && AnalysisDiff is null)
                return ValidateDiagnosisQueryOptions();

            string mode = DiagnoseDocument is not null ? "--diagnose-doc" : "--analysis-diff";
            var inert = CollectInertTableFlags();

            if (inert.Count == 0)
                return null;

            Console.Error.WriteLine(
                mode + " replaces the metrics table, so " + string.Join(", ", inert) +
                " would produce nothing here. Drop " +
                (inert.Count == 1 ? "it" : "them") + ", or drop " + mode + ".");
            return 2;
        }

        private int? ValidateDiagnosisQueryOptions()
        {
            if (DiagnoseQuery is not null || DiagnoseDepth is not null)
            {
                Console.Error.WriteLine(
                    "--diagnose-query and --diagnose-depth are options of --diagnose-doc, which was not given.");
                return 2;
            }

            return null;
        }

        private List<string> CollectInertTableFlags()
        {
            var inert = new List<string>();

            CollectInertReportFlags(inert);
            CollectInertLaneFlags(inert);
            CollectInertTuningFlags(inert);
            CollectInertAnalysisDiffFlags(inert);

            return inert;
        }

        private void CollectInertReportFlags(List<string> inert)
        {
            if (AnalyzePath is not null) inert.Add("--analyze");
            if (Bootstrap) inert.Add("--bootstrap");
            if (HeldOutFraction is not null) inert.Add("--heldout");
            if (RunPath is not null) inert.Add("--run");
            if (FingerprintOnly) inert.Add("--fingerprint");
            if (VerifyAgainst is not null) inert.Add("--verify-reference");
        }

        private void CollectInertLaneFlags(List<string> inert)
        {
            if (BackendKind is not null || BackendConnection is not null) inert.Add("--backend");
            if (SparseVectorsDir is not null) inert.Add("--sparse");
        }

        private void CollectInertTuningFlags(List<string> inert)
        {
            if (TuneBm25F) inert.Add("--tune-bm25f");
            if (TuneBm25Va) inert.Add("--tune-bm25va");
            if (TuneSearchOptions) inert.Add("--tune-search-options");
        }

        private void CollectInertAnalysisDiffFlags(List<string> inert)
        {
            // The diff ranks nothing: it compares two tokenizations and prints verdicts, so the lanes
            // a table would carry are not merely unused but fetched and encoded for a report that
            // never reads them.
            if (AnalysisDiff is not null)
            {
                if (Dense) inert.Add("--dense");
                if (Rerank) inert.Add("--rerank");
            }
        }

        private int? ValidateBackendOptions() =>
            ValidateBackendPair()
            ?? ValidateBackendFieldWeights()
            ?? ValidateBackendThresholds()
            ?? ValidateBackendMatch();

        private int? ValidateBackendPair()
        {
            // One lane, two flags, and a half-pair is refused here rather than discovered as a table with
            // one fewer row than the caller asked for.
            if ((BackendKind is null) != (BackendConnection is null))
            {
                Console.Error.WriteLine(
                    "--backend and --backend-connection must be given together: the first names the engine, " +
                    "the second is the only thing that says which server it runs on.");
                return 2;
            }

            return null;
        }

        private int? ValidateBackendFieldWeights()
        {
            if (BackendFieldWeights is not null && BackendKind is null)
            {
                Console.Error.WriteLine(
                    "--backend-field-weights configures the lexical backend's tsv, so it needs " +
                    "--backend lexical with --backend-connection.");
                return 2;
            }

            return null;
        }

        private int? ValidateBackendThresholds()
        {
            if (BackendThresholds.Count > 0 && BackendKind is null)
            {
                Console.Error.WriteLine(
                    "--backend-threshold sets pg_trgm's similarity threshold, so it needs --backend fuzzy " +
                    "with --backend-connection.");
                return 2;
            }

            return null;
        }

        private int? ValidateBackendMatch()
        {
            if (BackendMatch is not null && BackendKind is null)
            {
                Console.Error.WriteLine(
                    "--backend-match selects the tsquery rule the lexical and BM25 engines match with, so it " +
                    "needs --backend lexical or --backend bm25 with --backend-connection.");
                return 2;
            }

            return null;
        }

        public (int? ExitCode, BackendLane? BackendLane, SparseLane? SparseLane) PrepareLanes()
        {
            var (backendExitCode, backendLane) = ParseBackendLane();
            if (backendExitCode is not null)
                return (backendExitCode, null, null);

            DataBaseDir = Path.GetFullPath(DataBaseDir);

            var (sparseExitCode, sparseLane) = ParseSparseLane();
            if (sparseExitCode is not null)
                return (sparseExitCode, backendLane, null);

            if (VerifyAgainst is not null && backendLane is not null)
            {
                Console.Error.WriteLine(
                    "--backend cannot run with --verify-reference: pinned.json has no shape for a backend " +
                    "row (its pins are keyed on the analyzer and the BM25 parameters), and the pinned job has " +
                    "no PostgreSQL service, so a pin there could only ever skip. Measure the row with " +
                    "--backend on its own and record what it read in prose.");
                return (2, backendLane, sparseLane);
            }

            return (null, backendLane, sparseLane);
        }

        private (int? ExitCode, BackendLane? Lane) ParseBackendLane()
        {
            if (BackendKind is null || BackendConnection is null)
                return (null, null);

            BackendLane lane;

            try
            {
                lane = CreateBackendLane(BackendKind, BackendConnection);
            }
            catch (ArgumentException error)
            {
                Console.Error.WriteLine(error.Message);
                return (2, null);
            }

            return ValidateBackendLane(lane);
        }

        private BackendLane CreateBackendLane(string kind, string connection) =>
            BackendLane.Parse(
                kind,
                connection,
                BackendConfig,
                BackendBm25,
                BackendEfValues,
                ParseOptionalBackendFieldWeights(),
                BackendThresholds,
                SparseVectorsDir,
                ParseOptionalBackendMatch(),
                ParseOptionalBackendPool(),
                ParseOptionalBackendGate(),
                ParseOptionalBackendGateBudget());

        private IReadOnlyDictionary<string, PostgresFieldWeight>? ParseOptionalBackendFieldWeights() =>
            BackendFieldWeights is null ? null : ParseFieldWeights(BackendFieldWeights);

        private PostgresMatchMode? ParseOptionalBackendMatch() =>
            BackendMatch is null ? null : ParseMatchMode(BackendMatch);

        private int? ParseOptionalBackendPool() =>
            BackendPool is null ? null : ParseNonNegative(BackendPool, "--backend-pool");

        private bool? ParseOptionalBackendGate() =>
            BackendGate is null ? null : ParseGate(BackendGate);

        private int? ParseOptionalBackendGateBudget() =>
            BackendGateBudget is null ? null : ParsePositive(BackendGateBudget, "--backend-gate-budget");

        private (int? ExitCode, BackendLane? Lane) ValidateBackendLane(BackendLane lane)
        {
            // A vector row is measured over the harness's cached embeddings, not over an embedding
            // call of its own: without --dense there is nothing to index, and encoding a corpus
            // silently inside a metrics lane would be a cost nobody asked for.
            if (lane.Kind == LexiSharp.Eval.BackendKind.Vector && !Dense)
            {
                Console.Error.WriteLine(
                    "--backend vector needs --dense: the row is measured over the cached " +
                    "multilingual-e5-small embeddings the dense lane builds, and it does not embed a " +
                    "corpus of its own.");
                return (2, lane);
            }

            return (null, lane);
        }

        private (int? ExitCode, SparseLane? Lane) ParseSparseLane()
        {
            // The sparse lane is a directory of precomputed vectors, and a path that is not there is a
            // misspelled argument rather than a corpus that cannot be measured: refused before the
            // corpora are read, so a run does not spend minutes to then produce no row.
            if (SparseVectorsDir is null)
                return (null, null);

            var lane = SparseLane.Parse(SparseVectorsDir);

            if (!Directory.Exists(lane.VectorsDirectory))
            {
                Console.Error.WriteLine(
                    $"--sparse '{lane.VectorsDirectory}' does not exist. The lane reads vectors " +
                    "produced outside this harness (the library never runs a model); generate them " +
                    "with bench/LexiSharp.Eval/sparse/encode_splade.py — see its README for the " +
                    "command — or drop --sparse.");
                return (2, null);
            }

            if (VerifyAgainst is not null)
            {
                Console.Error.WriteLine(
                    "--sparse cannot run with --verify-reference: pinned.json keys on the analyzer and " +
                    "the BM25 parameters and holds no sparse row, and the pinned job has no vectors, " +
                    "so a pin there could only ever skip. Measure the row with --sparse on its own " +
                    "and record what it read in prose.");
                return (2, lane);
            }

            if (FingerprintOnly)
            {
                Console.Error.WriteLine(
                    "--sparse cannot run with --fingerprint: a fingerprint run stops before any query " +
                    "is scored, so there would be no sparse row and the flag would be silently " +
                    "ignored.");
                return (2, lane);
            }

            return (null, lane);
        }
    }

    /// <summary>
    /// Queries in flight by default: enough to keep the machine busy, short of taking every core.
    /// </summary>
    /// <remarks>
    /// One core is left free so a sweep does not make the machine unusable, and the ceiling is 8
    /// because the work is memory-bound rather than compute-bound and more workers stop paying for
    /// themselves well before a large core count. <c>--jobs</c> overrides it, which the sweep script
    /// pins so a recorded run states what it was allowed to use.
    /// </remarks>
    private static int DefaultJobs() => Math.Clamp(Environment.ProcessorCount - 1, 1, 8);

    /// <summary>
    /// How deep <c>--diagnose-doc</c> probes each configuration when <c>--diagnose-depth</c> is not
    /// given: deep enough that « not returned » means « ranked below a thousand », not « ranked
    /// 101st », and shallow enough that twenty-odd rows over a handful of queries stay interactive.
    /// </summary>
    private const int DefaultDiagnoseDepth = 1000;

    /// <summary>
    /// Builds the shared tokenizer for a run, and the description of the analysis it applies.
    /// <c>english</c> is the analysis the published BM25 baselines were produced with — Porter
    /// stemming, a 33-word function-word list, and single-character terms kept — and it is the
    /// only setting under which a LexiSharp number is comparable with those published figures.
    /// </summary>
    internal static (ITokenizer Tokenizer, string Description, TokenizerOptions Options) BuildAnalysis(string analyzer, bool stem)
    {
        // The published baselines' word segmentation: the Unicode text-segmentation boundaries, which join
        // across eight characters the library's own tokenizer treats as separators, and no diacritic
        // folding. Opt-in and named for the rule it implements, because that rule is a published annex
        // rather than one implementation's choice. It is here to measure what the difference is worth,
        // not to become a second default.
        if (analyzer == "uax29")
        {
            TokenizerOptions boundaries = new()
            {
                Stemmer = new PorterStemmer(),
                RemoveStopWords = true,
                StopWords = StopWords.EnglishFunction,
                KeepSingleCharTerms = true,
                FoldDiacritics = false,
                WordSegmentation = WordSegmentation.UnicodeWordBoundaries,
                // Before the stop word list, not after: `it's` escapes a list tested on `it's` and only
                // then becomes `it`, which is how this index came to hold an `it` the reference does not.
                StripPossessives = true,
                // Symbol tokens: Lucene 10's EnglishAnalyzer emits these as terms where Lucene 4.8
                // dropped them, and that difference is 519 terms on NFCorpus and 44 on SciFact.
                SymbolTerms = "©®™↔",
                // The one code point .NET's invariant casing and the reference's disagree on, out of 505
                // positions whose lowercase differs. Their mapping is the Unicode *simple* one — U+0130 to
                // U+0069, one character — which is what their index holds: a five-character `celil`.
                FoldTurkishDottedI = true,
            };

            return (
                new Tokenizer(boundaries),
                "measured separator rules: comma and semicolon between digits, colon between letters, " +
                "full stop and apostrophes within one class, underscore and soft hyphen anywhere, " +
                "underscore also at the start of a token; lowercase, no diacritic folding, Porter stemming " +
                "(PorterStemmer), function-word stop list, single-char terms kept, possessives stripped " +
                "before the stop list, U+0130 folded by the simple mapping",
                boundaries);
        }

        TokenizerOptions options = analyzer switch
        {
            "default" when stem => new TokenizerOptions { Stemmer = new PorterStemmer() },
            "default" => TokenizerOptions.Default,
            "porter" => new TokenizerOptions
            {
                Stemmer = new PorterStemmer(),
                RemoveStopWords = true,
            },
            "english" => new TokenizerOptions
            {
                Stemmer = new PorterStemmer(),
                RemoveStopWords = true,
                StopWords = StopWords.EnglishFunction,
                // The reference analysis keeps single-character terms and its stop list keeps "i",
                // so dropping them here would make this index hold terms the reference does not.
                KeepSingleCharTerms = true,
            },
            "identifiers" => new TokenizerOptions
            {
                // Preserve serial numbers / references as single tokens: join the separators
                // most often found inside identifiers instead of splitting on them, keep every
                // character (no stop words, no stemming, no diacritic folding) so an exact
                // identifier matches itself and nothing else.
                WordJoiners = "-_.:/",
                RemoveStopWords = false,
                KeepSingleCharTerms = true,
                FoldDiacritics = false,
            },
            _ => throw new ArgumentException(
                $"--analyzer expects 'default', 'porter', 'english', 'uax29' or 'identifiers', got '{analyzer}'."),
        };

        // Tokenizer.Default is a shared instance built from TokenizerOptions.Default; naming its
        // configuration by value rather than by identity is what makes the printed line trustworthy.
        return (new Tokenizer(options), DescribeAnalysis(options), options);
    }

    /// <summary>Names the analysis in force, so a recorded number states what produced it.</summary>
    private static string DescribeAnalysis(TokenizerOptions options)
    {
        string stemming = options.Stemmer is null
            ? "no stemming"
            : $"Porter stemming ({options.Stemmer.GetType().Name})";

        string stopWords = options.RemoveStopWords
            ? options.StopWords is null || ReferenceEquals(options.StopWords, StopWords.English)
                ? "LexiSharp stop words"
                : "function-word stop list"
            : "stop words kept";

        string singleChar = options.KeepSingleCharTerms ? ", single-char terms kept" : string.Empty;

        return $"lowercase, diacritics stripped, {stemming}, {stopWords}{singleChar}";
    }

    private static async Task RunDatasetAsync(
        BeirDataset dataset, string dataBaseDir, int topK, int? limit, ITokenizer tokenizer, TokenizerOptions tokenizerOptions,
        string analysisDescription, NdcgGain gain, bool excludeQueryDocument, bool fingerprintOnly,
        Bm25Parameters? referenceBm25, bool queryFrequency, bool scoreRounding, bool saturationConstant,
        bool singlePrecision, bool dense, bool densePackage, int denseSeq, bool tuned,
        IReranker? reranker, int rerankCandidates, string? runPath, string? scoreRunPath, int jobs, string? indexCache,
        bool parseQuerySyntax, bool referenceIndexStatistics, bool segment, bool tuneBm25F,
        bool tuneSearchOptions, bool bm25Va, bool tuneBm25Va,
        string? analyzePath, string analyzeBaseline, string? analyzeCandidate,
        string? disagreementLeft, string? disagreementRight,
        IReadOnlyList<double> expandDensities, IReadOnlyList<ExpansionRanking> expandRankings,
        IReadOnlyList<double> reweightStrengths, QueryTermWeightingMode reweightMode, int reweightMinTerms,
        IReadOnlyList<double> querySaturations, IReadOnlyList<IScoreNormalizer> hybridNormalizers,
        IReadOnlyList<double> spreadAlphas, int spreadWindow,
        IReadOnlyList<int> annEfValues, string? annConnection, BackendLane? backendLane,
        string? rerankCacheDir, double? heldOutFraction, SparseLane? sparseLane,
        bool bootstrap, int bootstrapResamples, string bootstrapBaseline,
        BootstrapCorrection bootstrapCorrection,
        string? diagnoseDocument, string? diagnoseQuery, int? diagnoseDepth,
        string? analysisDiff, bool stem, StaticEmbeddingModel? staticModel = null)
    {
        Console.WriteLine($"== {dataset.Name} ==");

        var corpus = await BeirLoader.LoadOrDownloadAsync(dataBaseDir, dataset);

        int testQueries = corpus.TestRelevance.Count;

        Console.WriteLine($"Corpus: {corpus.Documents.Count} documents, {corpus.Queries.Count} queries, {testQueries} test queries with relevance; evaluating {(limit is null ? testQueries : Math.Min(testQueries, limit.Value))}.");

        if (scoreRunPath is not null)
        {
            ScoreExternalRun(corpus, scoreRunPath, limit, excludeQueryDocument, gain);
            return;
        }

        // The fingerprint comes first, and independently of every score below: it says whether this
        // run indexed the same thing as the reference, which is the question a percentage gap
        // against a published number cannot answer.
        //
        // One index, built once and then read by every config. Tokenizing the corpus was the largest
        // cost in a run before this, and it was being repeated once per row of the table for an
        // index that came out identical each time. With --index-cache the build is repeated once per
        // process instead of once per run, which is what a sweep of eighteen stages needs.
        // The conventions both indexes of a comparison are built with, held once: two sides that
        // disagreed about quantization or about the length divisor would differ for a reason no
        // token ever caused, and every length below would be a statement about that.
        IndexOptions? indexOptions = referenceIndexStatistics
            ? new IndexOptions(
                // The average is over the EXACT lengths: 969,528 / 8,673 = 111.786925. The reference
                // index stores 108.372651, the mean of its decoded one-byte lengths, and using that
                // instead moves every score by 6e-03 — a hundred times the residual being chased — so
                // its scorer averages the exact lengths while its index stores quantized ones.
                AverageLengthDivisor.NonEmptyDocuments, DocumentLengthQuantization.OneByte)
            : null;
        var index = IndexCache.LoadOrBuild(
            indexCache, dataset, corpus, tokenizer, analysisDescription, indexOptions);
        // Which conventions the run used, on the same footing as the analysis line: a score read
        // without them is not comparable with one read with them.
        Console.WriteLine(
            $"Index conventions — average length over {(index.DocumentLengthQuantization == DocumentLengthQuantization.OneByte ? "quantized lengths" : "exact lengths")}, " +
            $"{(index.LengthDivisor == AverageLengthDivisor.AllDocuments ? "all documents" : "non-empty documents")}, " +
            // Two more rules, because a score read without them is not comparable with one read with
            // them. Between them they were worth 486 of the 487 occurrences by which this index and the
            // reference index used to differ: a possessive removed after the stop word list is too late,
            // because the list is consulted on `it's` rather than on `it`.
            $"{(tokenizerOptions.StripPossessives ? "possessives stripped before the stop list" : "possessives kept")}, " +
            $"{(tokenizerOptions.FoldDiacritics ? "diacritics folded" : "diacritics kept")}, avgdl {index.AverageDocumentLength:F6}.");

        // Scoring from a committed segment. The corpus is the same documents, the same analysis and the
        // same scorer; what changes is where the bytes live. The page is bit-identical to the in-memory
        // index's by construction — asserted in the library's own tests — and this mode is what puts that
        // claim on the corpus the published figures come from rather than on a synthetic one.
        ITextIndex runIndex = index;

        if (segment)
        {
            var store = new SegmentedTextIndex(
                Path.Combine(Path.GetTempPath(), "lexisharp-eval-segment-" + Guid.NewGuid().ToString("N")),
                tokenizer);

            store.Index(Evaluation.BuildDocuments(corpus));
            runIndex = store.Commit();

            Console.WriteLine(
                $"Scoring from a committed segment: {runIndex.Count:N0} documents, "
                + $"{(runIndex as SegmentedTextIndex)!.SegmentCount} segment on disk, exact lengths.");
        }

        // Neither of the two modes that stop before the table prints a score, so the sentence about
        // whether "the scores below" are comparable would be about scores that do not exist.
        PrintFingerprint(
            dataset, runIndex, analysisDescription,
            scoresArePrinted: !fingerprintOnly && analysisDiff is null);

        if (fingerprintOnly)
            return;

        if (analysisDiff is not null)
        {
            Console.WriteLine(
                "Analysis-diff mode: the metrics table is not run — two tokenizations of the same corpus "
                + "are compared instead.");

            (ITokenizer otherTokenizer, string otherDescription, TokenizerOptions otherOptions) =
                BuildAnalysis(analysisDiff, stem);

            // Built fresh rather than through --index-cache: that file is keyed on one analysis, so a
            // second analyzer under the same path would either miss every time or — on a mismatch,
            // which it refuses by throwing — be the run's own index read as the other analysis.
            ITextIndex otherIndex = IndexCache.LoadOrBuild(
                path: null, dataset, corpus, otherTokenizer, otherDescription, indexOptions);

            AnalysisDiff.Write(Console.Out, AnalysisDiff.Compare(
                corpus,
                Evaluation.BuildQueries(corpus, limit, excludeQueryDocument),
                runIndex, tokenizer, tokenizerOptions, analysisDescription,
                otherIndex, otherTokenizer, otherOptions, otherDescription));
            return;
        }

        Console.WriteLine();

        DenseVectors? denseVectors = null;

        if (dense)
        {
            denseVectors = await DenseEmbedder.TryBuildAsync(
                corpus, Path.Combine(dataBaseDir, dataset.Name), Path.Combine(dataBaseDir, "models"), denseSeq, CancellationToken.None, densePackage);

            Console.WriteLine("Dense configs enabled (multilingual-e5-small, Xenova ONNX export — MIT, weights from intfloat/multilingual-e5-small).");
        }
        else
        {
            Console.WriteLine("Dense configs disabled — re-run with --dense to add multilingual-e5-small (CPU, first run downloads the model and encodes the corpus). Re-run with --rerank to add a cross-encoder second stage.");
        }

        // Reranking is the one lane that costs hours, so it is the one that remembers what it has
        // already scored. Wrapped per dataset, because the cache is keyed by document id and a file
        // shared between corpora would serve one corpus's scores to another's ids.
        CachedReranker? rerankCache = null;

        if (reranker is not null)
        {
            string cachePath = Path.Combine(
                rerankCacheDir ?? Path.Combine(dataBaseDir, "rerank-cache"),
                $"{dataset.Name}-{dataset.ExpectedMd5}-{CrossEncoderModels.ModelId.Split('/')[^1]}.tsv");

            rerankCache = new CachedReranker(reranker, cachePath);
            reranker = rerankCache;

            Console.WriteLine(
                $"Rerank cache: {rerankCache.CachePath} — {rerankCache.Loaded:N0} pairs loaded"
                + $"{(rerankCache.Unreadable > 0 ? $", {rerankCache.Unreadable:N0} unreadable line(s) skipped" : string.Empty)}"
                + $"{(rerankCache.Duplicates > 0 ? $", {rerankCache.Duplicates:N0} duplicate line(s) kept once" : string.Empty)}.");
        }

        if (annEfValues.Count > 0)
            await RunAnnCurveAsync(annEfValues, annConnection, denseVectors, corpus, dataset, dataBaseDir, topK, limit);

        var queryExpansions = new List<(string, ITermExpander)>();

        // Learned from the corpus text as the loader read it — title included in the indexed field
        // but not in the window counts, because PmiTermExpander reads SearchDocument.Text. Stated
        // because it is a real asymmetry between what the graph learns and what it is matched
        // against, not a rounding detail.
        var learningCorpus = Evaluation.BuildDocuments(corpus);

        foreach (double density in expandDensities.Distinct().OrderByDescending(value => value))
            foreach (var ranking in expandRankings.Distinct())
            {
                var options = new PmiTermExpanderOptions { MaxWindowDensity = density, Ranking = ranking };

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var learned = PmiTermExpander.LearnFrom(learningCorpus, tokenizer, options);
                sw.Stop();

                string name =
                    $"BM25 + query expansion (density<={density.ToString("0.####", CultureInfo.InvariantCulture)}, {ranking})";

                Console.WriteLine($"Learned {name} in {sw.Elapsed.TotalSeconds:0.0}s.");

                queryExpansions.Add((name, learned));
            }

        var queryReweights = new List<(string Name, IQueryTermWeighter Weighter)>();

        if (reweightStrengths.Count > 0)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var graph = PmiTermExpander.LearnFrom(learningCorpus, tokenizer);
            sw.Stop();

            Console.WriteLine($"Learned the query-reweighting graph in {sw.Elapsed.TotalSeconds:0.0}s.");

            foreach (double strength in reweightStrengths.Distinct().OrderBy(value => value))
            {
                string name =
                    $"BM25 + query reweight ({reweightMode.ToString().ToLowerInvariant()}, "
                    + $"strength={strength.ToString("0.####", CultureInfo.InvariantCulture)}"
                    + (reweightMinTerms > 0 ? $", floor={reweightMinTerms}" : string.Empty) + ")";

                queryReweights.Add((name, new CoOccurrenceQueryTermWeighter(graph, strength, reweightMode, reweightMinTerms)));
            }
        }

        foreach (double k3 in querySaturations.Distinct().OrderBy(value => value))
        {
            string name =
                $"BM25 + query saturation (k3={k3.ToString("0.####", CultureInfo.InvariantCulture)})";

            queryReweights.Add((name, new SaturatingQueryTermWeighter(k3)));
        }

        // Both exit paths flush the cache: a diagnosis probes the cross-encoder rows too, and the
        // pairs it pays for must land in the file exactly as a table run's would — otherwise the
        // next run recomputes what this one already spent.
        void CloseRerankCache()
        {
            if (rerankCache is null)
                return;

            rerankCache.Dispose();
            Console.WriteLine(
                $"Rerank cache: {rerankCache.Reused:N0} pairs reused, {rerankCache.Computed:N0} computed, "
                + $"{rerankCache.Loaded + rerankCache.Appended:N0} in the file — re-running this command resumes "
                + "from here rather than from the first query.");
        }

        // The diagnosis replaces the table rather than following it: it probes the same fixed rows,
        // at depth, for the handful of queries that judge one document, while the table's question —
        // every query under every configuration — costs minutes and answers a different one. The
        // flags that only feed the table are refused in Main, where a return code exists.
        if (diagnoseDocument is not null)
        {
            QueryTermWeighting weighting = Evaluation.QueryTermsFor(queryFrequency);

            ConfigurationSet configurations = Evaluation.BuildConfigurations(
                corpus, runIndex, tokenizer, weighting, referenceBm25, saturationConstant,
                singlePrecision, bm25Va, queryExpansions, queryReweights, hybridNormalizers,
                spreadAlphas, spreadWindow, denseVectors, reranker, rerankCandidates, staticModel);

            Console.WriteLine(
                "Diagnosis mode: the metrics table is not run — the fixed configurations are probed "
                + "for this document instead.");

            DocumentDiagnosisReport report = DocumentDiagnosis.Diagnose(
                diagnoseDocument, diagnoseQuery, corpus, runIndex, tokenizer, tokenizerOptions,
                configurations, weighting, diagnoseDepth ?? DefaultDiagnoseDepth, topK,
                parseQuerySyntax, excludeQueryDocument);

            DocumentDiagnosis.Write(Console.Out, report);
            CloseRerankCache();
            return;
        }

        var (results, tunedDescription, notes, heldOut) = Evaluation.Run(
            corpus, runIndex, topK, limit, tokenizer, excludeQueryDocument, gain, referenceBm25,
            queryFrequency, scoreRounding, saturationConstant, singlePrecision, denseVectors, tuned, reranker,
            rerankCandidates,
            jobs, parseQuerySyntax, captureOutcomes: analyzePath is not null || bootstrap, queryExpansions: queryExpansions,
            tuneBm25F: tuneBm25F,
            bm25Va: bm25Va,
            tuneBm25Va: tuneBm25Va,
            queryReweights: queryReweights,
            hybridNormalizers: hybridNormalizers,
            spreadAlphas: spreadAlphas,
            spreadWindow: spreadWindow,
            tuningSearchOptions: tuneSearchOptions
                ? new SearchOptions(ParseQuerySyntax: parseQuerySyntax)
                : null,
            heldOutFraction: heldOutFraction,
            staticEmbeddings: staticModel);

        foreach (string note in notes)
            Console.WriteLine($"Note: {note}");

        if (analyzePath is not null)
            WriteQueryAnalysis(analyzePath, analyzeBaseline, analyzeCandidate, corpus, runIndex, tokenizer, results, topK, limit,
                excludeQueryDocument, parseQuerySyntax, disagreementLeft, disagreementRight);

        if (runPath is not null)
        {
            WriteRun(runPath, corpus, runIndex, tokenizer, topK, limit, excludeQueryDocument, queryFrequency, scoreRounding,
                saturationConstant, singlePrecision,
                referenceBm25 ?? new Bm25Parameters(0.9, 0.4), parseQuerySyntax);
        }

        PrintTable(results, jobs);

        if (bootstrap)
            RetrievalBootstrap.Print(results, bootstrapBaseline, bootstrapResamples, bootstrapCorrection);

        PrintReference(dataset, analysisDescription, gain);

        Console.WriteLine(heldOut is null
            ? $"BM25 tuned in-sample on the same queries (oracle, not a fair baseline): {tunedDescription}"
            : tuned
                ? $"BM25 tuned in-sample on the fit set (oracle, not a fair baseline): {tunedDescription}"
                : $"BM25 tuned: {tunedDescription}");

        if (heldOut is not null)
            PrintHeldOut(heldOut);

        Console.WriteLine(
            "Note: absolute scores depend on the analysis, which is why the run states it. The " +
            "relative ordering of the configs above is meaningful within a run; the comparison to " +
            "the published reference is meaningful only under the analysis and conventions the " +
            "reference used: --analyzer uax29, --ndcg-gain linear, --reference-bm25 0.9,0.4, " +
            "--query-term-frequency, --reference-index-statistics, --reference-score-rounding, " +
            "--omit-saturation-constant, --single-precision-bm25 and --top-k 1000.");

        if (backendLane is not null)
        {
            RunBackendRow(backendLane, corpus, dataset, topK, limit, gain, excludeQueryDocument, jobs, denseVectors);
        }

        if (sparseLane is not null)
        {
            RunSparseRow(
                sparseLane, corpus, dataset, topK, limit, gain, excludeQueryDocument, jobs,
                results, bootstrap, bootstrapResamples, bootstrapBaseline, bootstrapCorrection);
        }

        CloseRerankCache();
    }

    /// <summary>
    /// Measures one backend row, or reports why there is none. A refused query is not a crash: the
    /// engine declines the syntax by design, and the useful output is which dataset lost its row and
    /// how many queries caused it.
    /// </summary>
    private static void RunBackendRow(
        BackendLane lane, BeirCorpus corpus, BeirDataset dataset, int topK, int? limit,
        NdcgGain gain, bool excludeQueryDocument, int jobs, DenseVectors? dense)
    {
        Console.WriteLine();

        try
        {
            // Measured outside Evaluation.Run: the engine owns its index and its ranking function, so
            // the only thing it shares with the table above is the query list, the qrels and the
            // metric code.
            BackendMeasurement measurement = PostgresBackendBenchmark.Measure(
                lane, corpus, dataset.Name, topK, limit, gain, excludeQueryDocument, jobs, dense);

            Console.Write(PostgresBackendBenchmark.Format(measurement, dataset.Name));

            foreach (string caveat in measurement.Caveats)
                Console.WriteLine($"Note: {caveat}");
        }
        catch (NotSupportedException refusal)
        {
            Console.WriteLine($"== {dataset.Name}, backend ==");
            Console.WriteLine($"Not measured: {refusal.Message}");
        }
        catch (SparseVectorsException refusal)
        {
            // A dataset whose vectors are not in the directory is refused the same way the in-memory
            // sparse row refuses it, not as an unhandled stack trace: with --dataset all, one corpus
            // without a vector file must not abort the others.
            Console.WriteLine($"== {dataset.Name}, backend ==");
            Console.WriteLine($"Not measured: {refusal.Message}");
        }
    }

    /// <summary>
    /// Measures the sparse row, or reports why there is none. A vector set that does not cover the
    /// corpus is a refusal: the alternative is a metric over the documents that happened to have a
    /// vector, which reads like a ranking result and is a different corpus.
    /// </summary>
    private static void RunSparseRow(
        SparseLane lane, BeirCorpus corpus, BeirDataset dataset, int topK, int? limit,
        NdcgGain gain, bool excludeQueryDocument, int jobs,
        IReadOnlyList<ConfigResult> results, bool bootstrap, int bootstrapResamples,
        string bootstrapBaseline, BootstrapCorrection bootstrapCorrection)
    {
        Console.WriteLine();

        try
        {
            // Measured outside Evaluation.Run for the same reason the backend rows are: the engine
            // owns its index and its ranking function, so what it shares with the table above is the
            // query list, the qrels and the metric code.
            SparseMeasurement measurement = SparseBenchmark.Measure(
                lane, corpus, dataset.Name, topK, limit, gain, excludeQueryDocument, jobs,
                captureOutcomes: bootstrap);

            Console.Write(SparseBenchmark.Format(measurement, dataset.Name));

            if (bootstrap && measurement.Result.Outcomes is not null)
            {
                ConfigResult? baseline = results.FirstOrDefault(result => result.Name == bootstrapBaseline);

                if (baseline?.Outcomes is not null)
                {
                    RetrievalBootstrap.Print(
                        [baseline, measurement.Result], bootstrapBaseline,
                        bootstrapResamples, bootstrapCorrection);
                }
                else
                {
                    Console.WriteLine(
                        $"Note: --bootstrap-baseline '{bootstrapBaseline}' has no per-query outcomes; "
                        + "the sparse row is omitted from the bootstrap.");
                }
            }

            foreach (string caveat in measurement.Caveats)
                Console.WriteLine($"Note: {caveat}");
        }
        catch (SparseVectorsException refusal)
        {
            Console.WriteLine($"== {dataset.Name}, sparse ==");
            Console.WriteLine($"Not measured: {refusal.Message}");
        }
    }

    /// <summary>
    /// Writes the BM25 run as a TREC run file, so a recorded number can be read back one query at a
    /// time instead of only in aggregate.
    /// </summary>
    /// <remarks>
    /// The point of the file is attribution: an aggregate says how far off a run is, and a run file
    /// says which queries and which documents. It is written from the index this run built and the
    /// query list the table scored, at <c>--top-k</c> depth, which is why depth is stated in the
    /// console line rather than left implicit. When no <c>--reference-bm25</c> was given, the
    /// retrieval stack's own defaults are used, since that is the operating point a published
    /// figure would have been produced at.
    /// </remarks>
    private static void WriteRun(
        string path, BeirCorpus corpus, ITextIndex index, ITokenizer tokenizer, int topK,
        int? limit, bool excludeQueryDocument, bool queryFrequency, bool scoreRounding, bool saturationConstant,
        bool singlePrecision, Bm25Parameters bm25, bool parseQuerySyntax)
    {
        List<EvaluatedQuery> queries = Evaluation.BuildQueries(corpus, limit, excludeQueryDocument);
        var engine = new RankedTextSearchEngine(
            index,
            new Bm25Scorer(
                bm25.K1, bm25.B,
                queryFrequency ? QueryTermWeighting.QueryFrequency : QueryTermWeighting.Distinct,
                saturationConstant,
                singlePrecision ? Bm25Arithmetic.SinglePrecision : Bm25Arithmetic.Double),
            tokenizer);

        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);

        using var writer = new StreamWriter(path);

        foreach (EvaluatedQuery evaluated in queries)
        {
            IReadOnlyList<SearchResult> results = engine.Search(
                evaluated.Query.Text,
                new SearchOptions(
                    topK,
                    ExcludedDocumentIds: evaluated.Excluded,
                    ParseQuerySyntax: parseQuerySyntax)
                    // The run file is what a recorded score is read back from, so the rounding the
                    // reference applies before writing one has to be applied here too, or the
                    // comparison is against a number the reference never wrote down.
                    .WithScoreRounding(scoreRounding
                        ? ScoreRounding.FourDecimals
                        : ScoreRounding.None));

            for (int rank = 0; rank < results.Count; rank++)
            {
                writer.WriteLine(
                    $"{evaluated.Query.Id} Q0 {results[rank].DocumentId} {rank + 1} "
                    + $"{results[rank].Score.ToString("R", CultureInfo.InvariantCulture)} LexiSharp");
            }
        }

        Console.WriteLine(
            $"Run file: {Path.GetFullPath(path)} — {queries.Count:N0} queries, BM25 "
            + $"(k1={bm25.K1.ToString("0.##", CultureInfo.InvariantCulture)}, "
            + $"b={bm25.B.ToString("0.##", CultureInfo.InvariantCulture)}), depth {topK}, "
            + $"{(queryFrequency ? "query-term-frequency" : "distinct")} weighting, "
            + $"{(parseQuerySyntax ? "query syntax on" : "query syntax off")}"
            // Stated on the run file itself and not only in the conventions line: when this is on, a
            // score read back from the file is not the scorer's score, and a reader comparing the two
            // has to know which of the two they are holding.
            + $", {(scoreRounding ? "four-decimal score rounding" : "raw scores")}.");
    }

    /// <summary>
    /// Writes the per-query analysis file and prints the mismatch-band summary.
    /// </summary>
    /// <remarks>
    /// The query list is rebuilt through <see cref="Evaluation.BuildQueries"/> rather than taken from
    /// the run, so it is the same list the metrics were computed over. Two copies of that list would
    /// look comparable and not be — the failure mode the reference corpus's own harness already
    /// documents, and the reason <c>--limit</c> and <c>--exclude-query-doc</c> have to travel with it.
    /// </remarks>
    private static void WriteQueryAnalysis(
        string path,
        string baseline,
        string? candidate,
        BeirCorpus corpus,
        ITextIndex index,
        ITokenizer tokenizer,
        IReadOnlyList<ConfigResult> results,
        int topK,
        int? limit,
        bool excludeQueryDocument,
        bool parseQuerySyntax,
        string? disagreementLeft = null,
        string? disagreementRight = null)
    {
        var analyzed = results.Where(result => result.Outcomes is not null).ToList();

        if (analyzed.Count != results.Count)
        {
            throw new InvalidOperationException(
                $"{results.Count - analyzed.Count} of {results.Count} configurations reported no per-query " +
                "detail, so the analysis would be missing rows rather than shorter.");
        }

        var queries = Evaluation.BuildQueries(corpus, limit, excludeQueryDocument);
        var coverage = QueryAnalysis.Describe(queries, index, corpus, tokenizer);

        var byConfig = analyzed.ToDictionary(result => result.Name, result => result.Outcomes!);

        var report = new QueryAnalysisReport(queries, coverage, byConfig);

        // The named configuration's name is validated before the file is written, so a typo fails on a
        // short console message rather than after producing a file with empty delta columns.
        report.OutcomesOf(baseline);

        // Both names are validated by DescribeDisagreement, which is why a typo here also fails before
        // the file is written rather than as a column of blanks.
        IReadOnlyList<TopKDisagreement>? disagreement =
            disagreementLeft is not null && disagreementRight is not null
                ? QueryAnalysis.DescribeDisagreement(report, disagreementLeft, disagreementRight)
                : null;

        QueryAnalysis.Write(path, report, baseline, disagreement);

        Console.WriteLine();
        Console.WriteLine($"Per-query analysis: {Path.GetFullPath(path)}");
        Console.WriteLine(
            $"  {queries.Count:N0} queries x {byConfig.Count} configurations, measured at depth {MetricDepth.Cutoff} " +
            $"(retrieval depth {topK}{(parseQuerySyntax ? ", query syntax on" : ", query syntax off")}).");
        Console.WriteLine($"  Delta columns are against '{baseline}'.");

        if (disagreement is not null)
        {
            Console.WriteLine(
                $"  Disagreement columns measure the top-{MetricDepth.Cutoff} id sets of " +
                $"'{disagreementLeft}' and '{disagreementRight}'.");
        }

        // A candidate is named separately because pairing the baseline with itself would print a table
        // of zeros, which reads as a result and is not one. With no candidate the file still carries
        // every per-query metric; the band table is the one summary that needs a pair.
        if (candidate is not null)
            QueryAnalysis.WriteBandSummary(Console.Out, report, candidate, baseline);
        else
            Console.WriteLine("  Pass --analyze-candidate with a configuration name for the mismatch-band summary.");

        // Reported separately from the mismatch bands because it answers a different question: not
        // "where does the candidate help" but "does disagreement between two retrievers predict where
        // it helps". It slices the same candidate-against-baseline delta, so it needs the same pair.
        if (disagreement is not null && candidate is not null)
            QueryAnalysis.WriteDisagreementSummary(Console.Out, report, disagreement, candidate, baseline);
        else if (disagreement is not null)
            Console.WriteLine(
                "  Pass --analyze-candidate for the disagreement-band table: the columns are per query, and " +
                "the table slices a delta that needs a candidate to name.");
    }

    /// <summary>
    /// Measures the pgvector ANN curve: recall of the index against an exact in-process top-k, and
    /// the latency each candidate-list size costs.
    /// </summary>
    /// <remarks>
    /// Needs a live server and the dense cache. The vectors are read from the same cache the
    /// in-memory dense lane uses, so the curve is a property of the index and not of the encoder.
    /// </remarks>
    private static async Task RunAnnCurveAsync(
        IReadOnlyList<int> efValues,
        string? connection,
        DenseVectors? dense,
        BeirCorpus corpus,
        BeirDataset dataset,
        string dataBaseDir,
        int topK,
        int? limit)
    {
        if (connection is null)
        {
            Console.Error.WriteLine("--ann-ef needs --ann-connection (Npgsql connection string).");
            return;
        }

        if (dense is null)
        {
            Console.Error.WriteLine("--ann-ef needs --dense: the curve is measured over the cached embeddings.");
            return;
        }

        var documents = Evaluation.BuildDocuments(corpus);
        var queries = corpus.Queries
            .Where(query => corpus.TestRelevance.ContainsKey(query.Id))
            .OrderBy(query => query.Id, StringComparer.Ordinal)
            .Select(query => (Text: query.Text, Vector: Lookup(dense, query.Text)))
            .ToList();

        // The dense lane keys its vectors by text; a query the cache never saw cannot be measured
        // and must not be measured as a zero.
        static float[] Lookup(DenseVectors vectors, string text)
        {
            if (vectors.QueryEmbeddings.TryGetValue(text, out float[]? vector))
                return vector;

            throw new InvalidOperationException(
                "A query has no cached embedding, so the ANN curve cannot be computed for it.");
        }

        Console.WriteLine();
        Console.WriteLine($"== pgvector ANN curve ({dataset.Name}, {documents.Count} documents, {queries.Count} queries) ==");

        var points = await VectorAnnBenchmark.Measure(
            connection, documents, dense.DocumentVectors, queries, efValues, topK);

        string heading = VectorAnnBenchmark.Heading(topK);

        Console.WriteLine(heading);
        Console.WriteLine(new string('-', heading.Length));

        foreach (var point in points)
            Console.WriteLine(point.ToString());
    }

    /// <summary>
    /// Parses a comma-separated list of window-density cuts.
    /// </summary>
    /// <remarks>
    /// The value is a share of the corpus's sliding windows, so 0 means no term is ever excluded as
    /// too common and 1 excludes nothing below the whole corpus. Accepting the bare list rather than
    /// a repeated flag keeps a sweep to one argument, and a bad value is refused here rather than
    /// silently becoming a run whose neighbour sets are not what the command line said.
    /// </remarks>
    private static IEnumerable<int> ParsePositiveInts(string value, string flag)
    {
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
                throw new ArgumentException($"{flag} expects a comma-separated list of positive integers, got '{part}'.");

            yield return parsed;
        }
    }

    /// <summary>
    /// The <c>--backend-threshold</c> list: <c>pg_trgm</c> requires a threshold in (0, 1], and the
    /// engine's own validation rejects anything outside it. Empty entries are refused rather than
    /// skipped, because <c>"0.3,,0.05"</c> is a typo and a silently shorter sweep is a different set of
    /// rows from the one the command names.
    /// </summary>
    private static IEnumerable<double> ParseThresholds(string value)
    {
        foreach (string part in value.Split(',', StringSplitOptions.TrimEntries))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold)
                || !double.IsFinite(threshold) || threshold is <= 0 or > 1)
            {
                throw new ArgumentException(
                    $"--backend-threshold expects a comma-separated list of similarities in (0, 1], "
                    + $"got '{part}'.");
            }

            yield return threshold;
        }
    }

    private static IEnumerable<double> ParseDensities(string value)
    {
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double density)
                || density is < 0 or > 1)
            {
                throw new ArgumentException(
                    $"--expand-density expects a comma-separated list of shares in [0, 1], got '{part}'.");
            }

            yield return density;
        }
    }

    private static IEnumerable<double> ParseAlphas(string value)
    {
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double alpha)
                || !double.IsFinite(alpha) || alpha is < 0 or > 1)
            {
                throw new ArgumentException(
                    $"--spread expects a comma-separated list of alphas in [0, 1], got '{part}'.");
            }

            yield return alpha;
        }
    }

    private static QueryTermWeightingMode ParseReweightMode(string value) => value switch
    {
        "redundancy" => QueryTermWeightingMode.Redundancy,
        "centrality" => QueryTermWeightingMode.Centrality,
        _ => throw new ArgumentException(
            $"--reweight-mode expects 'redundancy' or 'centrality', got '{value}'."),
    };

    private static IEnumerable<IScoreNormalizer> ParseNormalizers(string value)
    {
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return part.ToLowerInvariant() switch
            {
                "max" => new MaxScoreNormalizer(),
                "minmax" => new MinMaxScoreNormalizer(),
                "sum" => new SumScoreNormalizer(),
                "upper-bound" => new UpperBoundScoreNormalizer(),
                _ => throw new ArgumentException(
                    $"--hybrid-normalizer expects 'max', 'minmax', 'sum' or 'upper-bound', got '{part}'."),
            };
        }
    }

    private static IEnumerable<double> ParseStrengths(string value)
    {
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double strength)
                || !double.IsFinite(strength) || strength < 0)
            {
                throw new ArgumentException(
                    $"--reweight expects a comma-separated list of finite strengths >= 0, got '{part}'.");
            }

            yield return strength;
        }
    }

    private static IEnumerable<ExpansionRanking> ParseRanking(string value) => value switch
    {
        "count" => [ExpansionRanking.CoOccurrenceCount],
        "pmi" => [ExpansionRanking.PositiveMutualInformation],
        "both" => Enum.GetValues<ExpansionRanking>(),
        _ => throw new ArgumentException(
            $"--expand-ranking expects 'count', 'pmi' or 'both', got '{value}'."),
    };

    private static void PrintTable(IReadOnlyList<ConfigResult> results, int jobs)
    {
        // The header names the depth the metrics are measured at, not the depth the run retrieved.
        // --top-k 1000 still scores at rank 10 (MetricDepth.Cutoff), and printing "nDCG@1000" over an
        // nDCG@10 value is a label a reader has no way to catch: the parity command retrieves 1,000
        // documents to compare scores one by one and measures ten.
        int depth = MetricDepth.Cutoff;
        var header = new[] { "Config", $"nDCG@{depth}", $"MAP@{depth}", $"MRR@{depth}", $"R@{depth}", "Queries", "Wall" };
        var widths = new[] { 30, 9, 9, 9, 9, 8, 8 };

        Console.WriteLine();
        Console.WriteLine(string.Join(" | ", header.Select((cell, i) =>
            i == 0 ? cell.PadRight(widths[0]) : cell.PadLeft(widths[i]))));
        Console.WriteLine(new string('-', widths.Sum() + ((widths.Length - 1) * 3)));

        foreach (var result in results)
        {
            var cells = new[]
            {
                result.Name.PadRight(widths[0]),
                result.NdcgAt10.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(widths[1]),
                result.MapAt10.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(widths[2]),
                result.MrrAt10.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(widths[3]),
                result.RecallAt10.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(widths[4]),
                result.Queries.ToString(CultureInfo.InvariantCulture).PadLeft(widths[5]),
                // A scored TREC run carries no clock: zero is "not measured", not "free".
                result.Elapsed == TimeSpan.Zero
                    ? "—".PadLeft(widths[6])
                    : result.Elapsed.TotalSeconds.ToString("0.0s", CultureInfo.InvariantCulture).PadLeft(widths[6]),
            };

            Console.WriteLine(string.Join(" | ", cells));
        }

        if (results.All(result => result.Elapsed == TimeSpan.Zero))
        {
            Console.WriteLine("Wall is — for a recorded run: scoring a TREC file retrieves nothing, so it times nothing.");
            return;
        }

        // The column is a whole-configuration clock at the requested parallelism, and reading it as a
        // per-query latency is how a harness README came to attribute 83 ms/query to BM25 when BM25
        // copies the query over in well under 1 ms. Say which it is.
        Console.WriteLine(
            $"Wall is the whole configuration's clock at --jobs {jobs}, not a per-query latency: "
            + "divide by Queries for throughput, and run --jobs 1 for latency.");
    }

    /// <summary>
    /// Scores an external TREC run against the selected BEIR dataset's queries and qrels, without
    /// building an index: the run is the object measured.
    /// </summary>
    private static void ScoreExternalRun(
        BeirCorpus corpus,
        string runPath,
        int? limit,
        bool excludeQueryDocument,
        NdcgGain gain)
    {
        TrecRun run = TrecRun.Read(runPath);
        List<EvaluatedQuery> evaluated = Evaluation.BuildQueries(corpus, limit, excludeQueryDocument);
        var queries = evaluated
            .Select(query => new BenchmarkQuery(query.Query.Id, query.Query.Text, query.Graded))
            .ToList();
        var datasetQueryIds = queries.Select(query => query.Id).ToHashSet(StringComparer.Ordinal);
        int matching = run.QueryIds.Count(datasetQueryIds.Contains);

        if (matching == 0)
        {
            throw new ArgumentException(
                $"The run file '{runPath}' has no query id in common with {corpus.Name} " +
                $"({queries.Count} judged queries). Check --dataset and the run's qid column.");
        }

        // --exclude-query-doc is a retrieval convention ArguAna needs; applied to a recorded run it
        // removes the query's own document from the ranking before measuring, exactly as the
        // in-process run would have left it out.
        Dictionary<string, IReadOnlySet<string>> excluded = evaluated
            .Where(query => query.Excluded is { Count: > 0 })
            .ToDictionary(query => query.Query.Id, query => query.Excluded!, StringComparer.Ordinal);
        TrecRun effectiveRun = excluded.Count == 0
            ? run
            : new TrecRun(run.Entries.Where(entry =>
                !(excluded.TryGetValue(entry.QueryId, out IReadOnlySet<string>? excludedIds)
                    && excludedIds.Contains(entry.DocumentId))));

        Console.WriteLine(
            $"External run: {runPath} — {run.Entries.Count:N0} entries, {run.QueryIds.Count:N0} queries, " +
            $"{matching} matching this corpus.");

        BenchmarkConfigResult result = TrecRunEvaluator.Evaluate(
            effectiveRun, queries, MetricDepth.Cutoff, gain, Path.GetFileName(runPath));

        PrintTable(
            [
                new ConfigResult(
                    result.Name,
                    result.JudgedQueries,
                    result.Metrics.NdcgAtK,
                    result.Metrics.MapAtK,
                    result.Metrics.MrrAtK,
                    result.Metrics.RecallAtK,
                    TimeSpan.Zero),
            ],
            jobs: 1);

        if (result.TieAware is { } tie)
        {
            Console.WriteLine(
                $"Tie-aware nDCG@{MetricDepth.Cutoff}: point {tie.MeanNdcgOverMeasured.ToString("0.0000", CultureInfo.InvariantCulture)}, " +
                $"expected {tie.MeanExpectedNdcg.ToString("0.0000", CultureInfo.InvariantCulture)}, " +
                $"width {tie.MeanWidth.ToString("0.0000", CultureInfo.InvariantCulture)}, " +
                $"measured {tie.Measured}/{tie.Queries} — determined {tie.Determined}, " +
                $"tied-in-page {tie.TiedWithinPage}, tied-at-cut {tie.TiedAtCut}, " +
                $"cut-unknown {tie.CutUnobserved}, no-discrimination {tie.NoDiscrimination}.");
        }
    }

    /// <summary>
    /// Prints each tuned row's fit-set figures beside its score-set figures. The two labels carry the
    /// set they mean (<c>fit</c> chose the parameters, <c>score</c> was withheld), because a table where
    /// both are bare numbers is exactly the confusion this flag exists to remove.
    /// </summary>
    private static void PrintHeldOut(HeldOutReport report)
    {
        Console.WriteLine();
        Console.WriteLine(
            $"Held-out split: {report.FitQueries} fit / {report.ScoreQueries} score of " +
            $"{report.TotalQueries} validation queries " +
            $"(held-out share {report.Fraction.ToString("0.###", CultureInfo.InvariantCulture)}).");
        Console.WriteLine(
            "  Rule: FNV-1a 64 of the query id modulo 1,000,000; a bucket below the share is the score " +
            "set. Fit is the set the parameters were chosen on; score was withheld from every tuner.");

        if (report.NotRunReason is not null)
        {
            Console.WriteLine($"  Not run: {report.NotRunReason}");
            return;
        }

        string[] header =
        [
            "Config", "Fit nDCG@10 (in-sample)", "Score nDCG@10 (held out)", "Δ nDCG@10",
            "Fit MAP@10", "Score MAP@10", "Fit R@10", "Score R@10",
        ];

        int nameWidth = Math.Max(30, report.Rows.Max(row => row.Name.Length));
        int[] widths = [nameWidth, 22, 24, 10, 10, 12, 8, 10];

        Console.WriteLine();
        Console.WriteLine(string.Join(" | ", header.Select((cell, i) =>
            i == 0 ? cell.PadRight(widths[i]) : cell.PadLeft(widths[i]))));
        Console.WriteLine(new string('-', widths.Sum() + ((widths.Length - 1) * 3)));

        foreach (HeldOutComparison row in report.Rows)
        {
            var cells = new[]
            {
                row.Name.PadRight(widths[0]),
                row.Fit.NdcgAt10.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(widths[1]),
                row.Score.NdcgAt10.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(widths[2]),
                (row.Score.NdcgAt10 - row.Fit.NdcgAt10).ToString("+0.000;-0.000;0.000", CultureInfo.InvariantCulture).PadLeft(widths[3]),
                row.Fit.MapAt10.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(widths[4]),
                row.Score.MapAt10.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(widths[5]),
                row.Fit.RecallAt10.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(widths[6]),
                row.Score.RecallAt10.ToString("0.000", CultureInfo.InvariantCulture).PadLeft(widths[7]),
            };

            Console.WriteLine(string.Join(" | ", cells));
        }

        if (report.UntunedBaseline is { } baseline)
        {
            Console.WriteLine(
                $"  Fixed reference on the score set — {baseline.Name}: nDCG@10 " +
                $"{baseline.NdcgAt10.ToString("0.000", CultureInfo.InvariantCulture)}, MAP@10 " +
                $"{baseline.MapAt10.ToString("0.000", CultureInfo.InvariantCulture)}, R@10 " +
                $"{baseline.RecallAt10.ToString("0.000", CultureInfo.InvariantCulture)}. " +
                "It was not fitted, so it has no fit column.");
        }

        Console.WriteLine(
            "  The tuned rows in the table above are the fit column's rows. The score column is the " +
            "held-out measurement; a gap is what the fit bought on the queries that chose it.");
    }

    private static void PrintReference(BeirDataset dataset, string analysisDescription, NdcgGain gain)
    {
        Console.WriteLine();
        Console.WriteLine(
            $"Reference (BEIR paper, Thakur et al. 2021, Table 2): BM25 nDCG@10 = " +
            $"{dataset.Bm25Ndcg10Ref.ToString("0.000", CultureInfo.InvariantCulture)} on {dataset.Name}.");
        Console.WriteLine("  https://arxiv.org/abs/2104.08663");
        Console.WriteLine(
            $"Dataset: {dataset.Name} via the BEIR public mirror or its archived copy, md5 {dataset.ExpectedMd5}.");
        Console.WriteLine(dataset.Graded
            ? "  Relevance is graded (3 levels) in the qrels."
            : "  Relevance is binary (0/1) in the qrels.");

        if (dataset.PublishedNdcg10Ref is { } published)
        {
            Console.WriteLine(
                $"Reference (independent implementation, same flat index, current): BM25 nDCG@10 = " +
                $"{published.ToString("0.0000", CultureInfo.InvariantCulture)} on {dataset.Name}.");
            Console.WriteLine($"  {dataset.PublishedSource}");
        }

        Console.WriteLine($"This run's analysis: {analysisDescription}.");
        Console.WriteLine(
            "  A published BM25 number is only comparable with a run whose analysis, BM25 parameters" +
            " and task conventions match it; a percentage gap against a reference is otherwise a" +
            " statement about the analysis, not about the ranking engine.");

        if (gain == NdcgGain.Exponential && dataset.Graded)
        {
            Console.WriteLine(
                "  nDCG here uses 2^rel - 1. The published figures use gain = rel; pass" +
                " --ndcg-gain linear to compare like with like. On a binary corpus the two are" +
                " identical, so this only matters for a graded one.");
        }
    }

    /// <summary>
    /// Prints what this run's index holds, next to what an independent implementation's index of the
    /// same corpus holds. A run whose analysis differs is visible here, as integers, before any
    /// score is compared with anything.
    /// </summary>
    private static void PrintFingerprint(
        BeirDataset dataset, ITextIndex index, string analysisDescription, bool scoresArePrinted)
    {
        var fingerprint = IndexFingerprint.Of(index);

        Console.WriteLine();
        Console.WriteLine($"Index fingerprint — {analysisDescription}");
        Console.WriteLine($"  documents           : {fingerprint.Documents}");
        Console.WriteLine($"  documents (non-empty): {fingerprint.NonEmptyDocuments}");
        Console.WriteLine($"  total terms         : {fingerprint.TotalTerms}");

        if (dataset.PublishedTotalTerms is not { } expected || dataset.Documents is not { } documents)
            return;

        var reference = new IndexFingerprint(
            documents, dataset.NonEmptyDocuments ?? documents, expected);

        double difference = fingerprint.RelativeDifference(reference);

        Console.WriteLine(
            $"  reference          : {reference.Documents} / {reference.NonEmptyDocuments} / " +
            $"{reference.TotalTerms} terms — difference {difference:P1}");

        if (difference <= FingerprintTolerance)
        {
            Console.WriteLine(scoresArePrinted
                ? "  -> the two indexes agree to within the tolerance; scores below are comparable with that reference."
                : "  -> the two indexes agree to within the tolerance.");
        }
        else
        {
            Console.WriteLine(
                $"  -> the two indexes differ by more than the {FingerprintTolerance:P0} tolerance: " +
                (scoresArePrinted
                    ? "the scores below are NOT comparable with that reference, whatever they read."
                    : "this index is not the reference's index."));
        }
    }

    /// <summary>
    /// How far an index fingerprint may drift from the reference before the run says so. The
    /// measured gap is 1.1–2.8% on these three corpora, so a tighter band would report a
    /// disagreement where none exists.
    /// </summary>
    private const double FingerprintTolerance = 0.03;

    /// <summary>
    /// Finds the pinned reference file next to the harness's own output, whether it is run through
    /// <c>dotnet run</c> from the project directory or from the build output directory.
    /// </summary>
    private static string LocatePinnedFile(string dataBaseDir)
    {
        string relative = PinnedReference.RelativePath;

        foreach (string candidate in new[]
                 {
                     Path.Combine(AppContext.BaseDirectory, relative),
                     Path.Combine(AppContext.BaseDirectory, "../../../" + relative),
                     Path.Combine(Directory.GetCurrentDirectory(), relative),
                     Path.Combine(Directory.GetCurrentDirectory(), "bench/LexiSharp.Eval", relative),
                 })
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        throw new FileNotFoundException(
            $"Could not find the pinned reference file ({relative}). Pass its path after " +
            "--verify-reference, or run from bench/LexiSharp.Eval.");
    }

    private static Bm25Parameters ParseBm25Parameters(string value)
    {
        string[] parts = value.Split(',');

        if (parts.Length != 2
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double k1)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double b))
        {
            throw new ArgumentException($"--reference-bm25 expects 'k1,b', got '{value}'.");
        }

        return new Bm25Parameters(k1, b);
    }

    /// <summary>
    /// <c>--backend-match</c>: the tsquery rule the lexical and BM25 rows match with. Spelled
    /// <c>all</c> and <c>any</c> because those are the two English words <c>websearch_to_tsquery</c>
    /// and a disjunction of lexemes are — <c>ands</c>/<c>ors</c> would name an operator, not a rule.
    /// </summary>
    /// <summary><c>--backend-gate</c>: the BM25 candidate gate, spelled by what it selects.</summary>
    private static bool ParseGate(string value) =>
        value.ToLowerInvariant() switch
        {
            "rare" => true,
            "off" or "none" => false,
            _ => throw new ArgumentException($"--backend-gate expects 'rare' or 'off', got '{value}'."),
        };

    private static PostgresMatchMode ParseMatchMode(string value) =>
        value.ToLowerInvariant() switch
        {
            "all" => PostgresMatchMode.AllTerms,
            "any" => PostgresMatchMode.AnyTerm,
            _ => throw new ArgumentException(
                $"--backend-match expects 'all' or 'any', got '{value}'."),
        };

    /// <summary>
    /// Parses <c>title=A,summary=B</c> into the class map the lexical backend indexes with. The
    /// class names are PostgreSQL's own four; a value that is not one is refused by name rather
    /// than quantized to the nearest, because a silent approximation here would be a number
    /// measured under a weighting nobody asked for.
    /// </summary>
    private static IReadOnlyDictionary<string, PostgresFieldWeight> ParseFieldWeights(string value)    {
        var weights = new Dictionary<string, PostgresFieldWeight>(StringComparer.Ordinal);

        foreach (string pair in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int separator = pair.LastIndexOf('=');

            if (separator <= 0 || separator == pair.Length - 1)
            {
                throw new ArgumentException(
                    $"--backend-field-weights expects 'field=A[,field=B]', got '{pair}'. Field names are "
                    + "free text and the class is one of A, B, C, D.");
            }

            string field = pair[..separator].Trim();
            string className = pair[(separator + 1)..].Trim();

            PostgresFieldWeight? weight = className.ToUpperInvariant() switch
            {
                "A" => PostgresFieldWeight.A,
                "B" => PostgresFieldWeight.B,
                "C" => PostgresFieldWeight.C,
                "D" => PostgresFieldWeight.D,
                _ => null,
            };

            if (weight is null)
            {
                throw new ArgumentException(
                    $"--backend-field-weights got class '{className}' for field '{field}'; the classes are "
                    + "A, B, C, D.");
            }

            weights[field] = weight.Value;
        }

        if (weights.Count == 0)
        {
            throw new ArgumentException(
                "--backend-field-weights was given no pairs. Omit the flag for the unweighted tsv.");
        }

        return weights;
    }

    private static NdcgGain ParseNdcgGain(string value) => value switch
    {
        "exponential" => NdcgGain.Exponential,
        "linear" => NdcgGain.Linear,
        _ => throw new ArgumentException(
            $"--ndcg-gain must be 'exponential' or 'linear', got '{value}'."),
    };

    private static bool ParseStem(string value) => value switch
    {
        "porter" => true,
        "none" => false,
        _ => throw new ArgumentException($"--stem must be 'porter' or 'none', got '{value}'."),
    };

    private static int ParsePositive(string value, string option)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
            throw new ArgumentException($"{option} must be a positive integer, got '{value}'.");

        return parsed;
    }

    private static int ParseNonNegative(string value, string option)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
            throw new ArgumentException($"{option} must be a non-negative integer, got '{value}'.");

        return parsed;
    }

    /// <summary>
    /// A share strictly between 0 and 1. Both endpoints are refused: a score set of zero queries or a
    /// fit set of zero queries is not a split, and the error says which flag failed rather than the
    /// table silently falling back to the in-sample run.
    /// </summary>
    private static double ParseUnitFraction(string value, string option)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            || !double.IsFinite(parsed) || parsed <= 0 || parsed >= 1)
        {
            throw new ArgumentException(
                $"{option} must be a share greater than 0 and less than 1, got '{value}'.");
        }

        return parsed;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            Usage: LexiSharp.Eval [--data <dir>] [--dataset <name|all>] [--top-k <n>] [--limit <n>]
                     [--no-tuned] [--tune-bm25f] [--bm25va] [--tune-bm25va] [--reweight <list>] [--reweight-mode <mode>] [--reweight-min-terms <n>] [--spread <list>] [--spread-window <n>] [--tune-search-options] [--heldout <share>] [--stem porter] [--dense] [--dense-seq <n>] [--static-model <dir>] [--rerank] [--rerank-top <n>]
                     [--rerank-cache <dir>]
                     [--diagnose-doc <id>] [--diagnose-query <id>] [--diagnose-depth <n>]
                     [--analysis-diff <analyzer>]
                     [--backend <lexical|bm25|paradedb|vector|fuzzy|sparse> --backend-connection <s>]
                     [--backend-bm25 <k1,b>] [--backend-match <all|any>] [--backend-ef <list>]
                     [--backend-threshold <list>] [--backend-config <name>]
                     [--sparse <vectors-dir>]

              --data <dir>      Base directory for datasets (default: <project>/data).
                                Downloaded and checksum-verified on first run.
              --dataset <name>  Dataset to evaluate: nfcorpus, scifact or arguana (default: nfcorpus).
                                Use 'all' to run every registered dataset back-to-back.
              --top-k <n>       Retrieval depth, at least 10 (default: 10). Metrics are always @10.
              --limit <n>       Evaluate only the first n test queries (smoke runs).
              --no-tuned        Skip the in-sample k1/b oracle tuning (fast on heavy datasets
                                like arguana, where the 5×5 grid over long queries is the
                                dominant cost).
              --tune-bm25f      Add an in-sample BM25F row fitted by Bm25FParameterTuner: (k1, b)
                                first, then the weight of each text field against a neutral 1.0.
                                Opt-in because it is 29 evaluations over the whole validation set,
                                and because it answers one question the fixed weights cannot —
                                whether weighting beats leaving the fields neutral when both are
                                fitted. Reports WeightingHelped. Needs a corpus with titles and an
                                index that keeps per-field statistics; skipped with a note otherwise.
              --bm25va          Add three BM25VA rows (b = 1, 0.5, 0) plus a BM25 b = 1 control:
                                BM25 normalized by document verboseness (|d| / distinct terms)
                                instead of, or as well as, by length. b = 1 is the degeneration
                                control and must reproduce the b = 1 BM25 row to the bit; b = 0
                                removes length from the normalization. Opt-in, so the default
                                table is unchanged. The scorer cannot use the term-at-a-time fast
                                paths, so these rows score document by document and cost more per
                                candidate.
              --tune-bm25va     Fit BM25VA's (k1, b) on the same queries as the tuned BM25 row
                                (25 configurations, nDCG@10), and print the winner with the one
                                reading that matters: a winner at b = 1 is BM25, so the verboseness
                                component bought nothing. Implies --bm25va. On ArguAna a single
                                BM25VA pass is already the slowest row, so this is 25 of them.
              --reweight <list>  Add one BM25 row per strength in a comma-separated list (>= 0):
                                query terms are weighted from a windowed co-occurrence graph
                                learned from the corpus, normalized so the most important term
                                keeps weight 1. strength=0 is the no-op control. Opt-in because
                                the graph's learning pass is the same expensive step query
                                expansion pays for. Uses --reference-bm25 as its BM25 operating
                                point when that flag is given, so the reweighting can be measured
                                on top of the tuned corpus point.
              --reweight-mode <mode>
                                'redundancy' (default) down-weights a term tied to the rest of the
                                query; 'centrality' up-weights it. The same statistic read two
                                ways, and the two are measured separately.
              --reweight-min-terms <n>
                                Do nothing below n distinct query terms. The relation is an estimate
                                from the query itself, and the measurements show the short-query
                                corpora losing; a floor is the line between acting and declining.
              --query-saturation <list>
                                Add one BM25 row per query-side saturation constant k3 in a
                                comma-separated list (>= 0): a term written qtf times weighs
                                (k3 + 1) * qtf / (k3 + qtf) instead of qtf, normalized so the
                                heaviest term keeps weight 1. k3 = 0 is the no-op control, and 8 is
                                the default constant. This is the saturating alternative to
                                QueryTermWeighting.QueryFrequency, not an addition to it. Uses
                                --reference-bm25 as its BM25 operating point when that flag is given.
              --hybrid-normalizer <list>
                                Add one 'Hybrid BM25+QL weighted' row per score normalizer in a
                                comma-separated list: 'max' (the default the existing row uses),
                                'minmax', 'sum' or 'upper-bound'. With --dense, add one
                                'Hybrid BM25+Dense weighted' row per normalizer too; that is the
                                complementary lane the mapping is measurable on. The rows differ
                                only in how each engine's scores become comparable before they are
                                averaged, which is the one choice a score-blending hybrid makes
                                without seeing relevance. 'upper-bound' divides a lexical engine by
                                the query's theoretical maximum, and falls back to 'max' for a query
                                the engine rewrites or a scorer that cannot report one.
              --spread <list>    Add a spread-tf matrix: one BM25 spread row per alpha in the
                                comma-separated list (values in [0, 1]) crossed with b = 0, 0.5
                                and 1. alpha = 0 is the raw-count control and must reproduce BM25
                                at the same b; alpha = 1 replaces the count with the number of
                                distinct windows holding the term. The point is the interaction:
                                if spread makes length normalization redundant, the b = 0 rows
                                should approach the tuned BM25. Opt-in; the scorer cannot use the
                                term-at-a-time fast paths and reads positions per candidate.
              --spread-window <n>
                                Window width, in tokens, of the non-overlapping windows a spread
                                counts (default: 8).
              --tune-search-options
                                Fit every tuned row with the same SearchOptions this run reports
                                with, instead of the tuners' defaults. The convention that changes
                                the winner is query syntax: left on, a quoted phrase is adjacency
                                to the tuner and literal text to a run that reports with it off.
                                Off by default, because a tuned row fitted under another convention
                                is a different parameter choice and the published rows were fitted
                                through the defaults.
              --heldout <share>
                                Withhold this share (greater than 0, less than 1) of the run's
                                validation queries from every tuner, and print each tuned row's
                                fit-set (in-sample) nDCG@10 beside its score-set (held-out) figure.
                                The split is FNV-1a 64 of the query id modulo 1,000,000: a bucket
                                below the share is the score set, the rest is the fit set. The
                                tuned rows in the main table are fitted and scored on the fit set.
                                Off by default, so the published in-sample rows keep their numbers.
                                Costs a re-fit of every tuned row; on ArguAna the 125-point delta
                                grids over the fit set are the reason a run there takes hours, and
                                --no-tuned is the switch that reports the rows as not run instead.
                                Cannot be combined with --analyze, --verify-reference or
                                --fingerprint.
              --stem porter     Stem every term with LexiSharp.Linguistics.PorterStemmer (English,
                                opt-in; off by default, so the tables stay comparable).
              --analyzer <name> Analysis for the whole run: 'default' (lowercase, diacritics folded,
                                no stemming, stop words kept), 'porter' (stemming + LexiSharp stop
                                words), 'english' (Porter + the conventional 33-word stop list +
                                single-character terms kept), 'uax29' (the published separator rules)
                                or 'identifiers' (no stemming, no stop words, no diacritic folding,
                                lowercased like every other analyzer, and common identifier
                                separators joined so a serial number or reference stays one
                                token). 'english' is the analysis the published
                                BM25 baselines used, and the only one under which these numbers are
                                comparable with them.
              --exclude-query-doc
                                Exclude the document whose id equals the query id, which is what
                                published figures was produced under. Affects only corpora that number their
                                queries as documents (ArguAna: 1298 of 1406 test queries); a no-op
                                on the others.
              --ndcg-gain <name>
                                nDCG gain convention: 'exponential' (2^rel - 1, the library default)
                                or 'linear' (gain = rel, the convention the published figures were
                                computed with). Identical on binary relevance; pass 'linear' to
                                compare with a published number.
              --query-term-frequency
                                Score a repeated query term once per occurrence, as a reference
                                implementation does,
                                instead of once. Worth +0.052 where a query is a document: on
                                ArguAna (every test query is a whole argument) 0.219 -> 0.271 at
                                k1=0.9/b=0.4, 1406 queries, --analyzer english. On NFCorpus and
                                SciFact, whose queries are short, it changes nothing to four
                                decimals. The linear gain convention gives the same 0.271.
              --reference-bm25 <k1,b>
                                Add a BM25 row at these parameters, e.g. 0.9,0.4 — the defaults the
                                published BM25 baselines were produced with, which is neither of the
                                two rows above. Needed to measure a published operating point.
              --reference-score-rounding
                                Round each returned score onto a ten-thousandth grid and walk down
                                each run of near-equal scores by one millionth a step, which is what
                                the reference does to the scores it writes to a run file. Measured on
                                ArguAna against that run: 97.76% of 14,168 paired scores then match on
                                the raw bits, against 6.18% without it. The rest sit on a rounding
                                boundary, because its scores are single precision and this library's
                                are not. It changes no ranking, so the metric columns are unaffected.
              --omit-saturation-constant
                                Leave the k1+1 out of BM25's numerator, which is the same ranking
                                scaled by 1/(k1+1) but not the same score. The reference's BM25 does
                                not have it, and a score compared against one has to be on the same
                                scale or it is off by the factor before any rounding is discussed.
              --single-precision-bm25
                                Compute each term's contribution in single precision and round the
                                total once, with the length normalisation read from a single-precision
                                reciprocal table instead of evaluated per document. Same ranking, one
                                fewer significant figure, and it is the figure the reference has, so this
                                is what a raw-score comparison needs.
              --jobs <n>          Queries scored concurrently, so a run uses more than one core (default: one
                                fewer than the core count, capped at 8). The totals are summed in
                                query order either way, so the reported figures do not depend on it.
              --index-cache <file>
                                Keep the built index beside the corpus and reload it next time,
                                instead of tokenizing the corpus once per process. Refuses a cache
                                written under a different analysis; rebuilds when the corpus file has
                                changed since.
              --run <file>      Write the BM25 run as a TREC run file at --top-k depth, so a recorded
                                number can be read back one query at a time instead of only in
                                aggregate. Uses the retrieval stack's defaults (k1=0.9, b=0.4) when
                                --reference-bm25 is not given.
              --score-run <file>
                                Score an external TREC run (PyTerrier, Anserini, trec_eval, ...) against
                                this dataset's queries and qrels instead of building an index and
                                printing the table. Metrics are at @10, with the reader tie-break
                                (score descending, document id descending), the --ndcg-gain convention
                                and the same tie-aware nDCG as the benchmark. --exclude-query-doc removes
                                the query's own document from the run before measuring. Name a single
                                --dataset; --limit caps the queries evaluated.
              --verify-reference [<file>]
                                Replay every configuration in reference/pinned.json and report which
                                ones drifted. Exits 1 on any drift, so it can gate a build. The file
                                defaults to the one shipped with the harness.
              --write           Accepted alongside --verify-reference and deliberately does not
                                re-record: re-recording is a separate, reviewed act, not a flag that
                                accepts whatever the code now does.
              --segment         Build the corpus into a committed segment on disk and score every
                                configuration from it, instead of from the in-memory index. The
                                documents, analysis and scorer are unchanged; only where the bytes
                                live is. Refused with --reference-index-statistics, because a
                                segment stores exact lengths and cannot hold the quantized form that
                                reproduction needs.
              --fingerprint     Print the index fingerprint (documents, non-empty documents, total
                                terms) against the reference index, then stop. No scoring, no
                                network beyond the corpus itself. Answers "did this run index the
                                same thing?" without spending a retrieval.
              --static-model <dir>
                                Load a Model2Vec checkpoint directory with LexiSharp.StaticEmbeddings
                                and add 'Dense Model2Vec(...)' and 'Hybrid BM25+Model2Vec(...) RRF'
                                rows. In-process pure managed code, no download; the model is never
                                shipped with the harness, so the directory is required.
              --dense           Add dense retrieval configs using multilingual-e5-small (ONNX Runtime).
                                First run downloads the model and encodes corpus+queries on CPU
                                (threads capped at 4); embeddings are cached for later runs.
              --dense-seq <n>   Max tokens per sequence when embedding (default: 256). Lower = faster.
              --rerank          Add a second-stage cross-encoder reranker (ms-marco MiniLM-L-6-v2,
                                ONNX Runtime): re-scores the top-N lexical/dense candidates per query.
                                First run downloads ~90 MB into data/models/cross-encoder/.
              --rerank-top <n>  Number of candidates fed to the cross-encoder (default: 100).
              --rerank-cache <dir>
                                Directory for the rerank cache (default: <data>/rerank-cache). One
                                append-only file per corpus and model, one line per scored pair, so
                                an interrupted run resumes instead of starting from the first query:
                                a 1,406-query corpus at 100 candidates is tens of thousands of
                                forward passes and hours of CPU. The three reranked configurations
                                also share candidates, so the second and third reuse the first's work.
              --ann-ef <list>  Measure the pgvector HNSW candidate-list curve over these ef_search
                                values (comma-separated, e.g. 10,40,160,320): the recall of the
                                index against an exact in-process top-k, and the latency each size
                                costs. Needs --dense (it reads the cached embeddings) and
                                --ann-connection. One table is dropped and rebuilt per value.
              --ann-connection <s>
                                Npgsql connection string for --ann-ef, e.g.
                                "Host=localhost;Port=5432;Username=...;Password=...;Database=...".
                                The target database needs the vector extension.
              --backend <name>  Add a retrieval-quality row measured through a SQL backend on the same
                                corpus, queries and qrels: 'lexical' (tsvector + ts_rank_cd over stock
                                PostgreSQL), 'bm25' (BM25 over the same tsvector term frequencies,
                                computed by this library, over stock PostgreSQL — no extension beyond
                                unaccent), 'paradedb' (pg_search + pdb.score, Okapi BM25 computed
                                by Tantivy; needs the paradedb image), 'vector' (pgvector HNSW over
                                the cached dense embeddings, needs --dense), 'fuzzy' (pg_trgm
                                similarity, one row per similarity threshold) or 'sparse' (pgvector
                                sparsevec over the --sparse vectors, one row with the engine's HNSW
                                index and one after dropping it). Printed on its own, because the
                                engine owns its index and its ranking function and the in-memory
                                table is one index with many scorers. Needs --backend-connection.
              --backend-connection <s>
                                Npgsql connection string for --backend. The lane builds a table named
                                lexisharp_eval_<dataset> and drops it afterwards, so it never reads or
                                empties a table an application uses.
              --backend-config <name>
                                PostgreSQL text search configuration for the lexical and bm25 backends
                                (default: simple). This is the row's analysis: 'english' applies
                                PostgreSQL's own Snowball stemmer and stop list, which is close to —
                                and not identical with — the harness's --analyzer english. Not read by
                                ParadeDB, the vector, sparse or fuzzy engines.
              --backend-bm25 <k1,b>
                                k1 and b the ParadeDB backend is indexed with, e.g. 0.9,0.4 — the
                                parameters the published baselines were produced at. pg_search takes
                                them per field at index creation, so the row is built at these values
                                rather than re-weighted afterwards. Omitted, Tantivy's defaults
                                (k1=1.2, b=0.75) apply. For --backend bm25 the same flag sets the
                                engine's parameters, whose own defaults are 1.5,0.75. Refused with
                                --backend lexical, whose ts_rank_cd has no such parameter, and with
                                the vector, sparse and fuzzy backends, which have no k1/b.
              --backend-gate <rare|off>
                                How the bm25 backend generates candidates: 'rare' (default) gates on
                                the query's rarest terms until --backend-gate-budget rows are
                                read, then scores those with the whole query; 'off' scores every
                                match of the query. A rare-term gate is a recall bound:
                                a document holding none of the rare terms is not returned. Refused
                                with the other backends, which have no such gate.
              --backend-gate-budget <n>
                                How many candidate rows --backend-gate rare may read, by ascending
                                term document frequency (default 1000). If even the rarest term
                                exceeds it, the row falls back to the whole match set.
              --backend-pool <n>
                                How many matches the bm25 backend re-ranks, default 1000. The database
                                selects them by ts_rank_cd and the engine scores them with BM25, so the
                                pool bounds recall: a document outside it cannot be returned at any
                                page size. It is widened to the requested page and capped at 100,000.
                                0 removes the bound up to that ceiling — the exact ranking, at a cost
                                that grows with the match set. Refused with the other backends.
              --backend-match <all|any>
                                How the lexical and bm25 backends turn a multi-term query into a
                                tsquery: 'all' (default) requires every term, websearch_to_tsquery's
                                rule; 'any' ORs the query's lexemes, so a document holding one of them
                                is a candidate. The rule decides most of ts_rank_cd's distance from
                                BM25 on long queries. Refused with the other backends, which do not
                                match by tsquery.
              --backend-ef <list>
                                pgvector hnsw.ef_search values the vector backend is measured at,
                                comma-separated (e.g. 10,40,160). One row per value, over one index:
                                the index is the same at every value, only the candidate list the
                                search explores changes. Default 40, pgvector's own. Refused with the
                                other backends, which do not read it — including the sparse backend,
                                whose engine exposes no option that reaches hnsw.ef_search.
              --backend-threshold <list>
                                pg_trgm similarity thresholds the fuzzy backend is measured at,
                                comma-separated values in (0, 1] (e.g. 0.3,0.1,0.05,0.01). One row
                                per value, over one index: the threshold is the % operator's match
                                rule, and every surviving document is ranked by similarity. Default
                                0.3, pg_trgm's own. Refused with the other backends, which match
                                by term or by embedding and have no threshold.
              --backend-field-weights <field=class,...>
                                Weight each text field of the lexical backend's tsv with setweight,
                                e.g. title=A. Classes are PostgreSQL's four (A, B, C, D); A counts
                                1.0 and D 0.1 in ts_rank_cd's default mapping, and the content plus
                                every unnamed field takes D. Omitted, every field lands in one
                                unweighted vector. The row's name carries the weighting, so a
                                weighted and an unweighted run are distinguishable in the output.
                                Refused with the other backends.
              --sparse <dir>    Add a row for SparseTextSearchEngine over vectors produced outside
                                this harness: '<dir>/<dataset>.docs.tsv' and '<dir>/<dataset>.queries.tsv'
                                keyed by the SHA-256 of each text, beside '<dir>/<dataset>.meta.json'.
                                The model, truncation and top-k in the row's name are read from that
                                manifest, not from a flag, and the row's metrics contain no encoding
                                cost. Generate the vectors with bench/LexiSharp.Eval/sparse/
                                encode_splade.py; the run refuses a directory that is absent and a
                                corpus the vectors do not cover rather than scoring a subset. The
                                same directory is what --backend sparse needs to put the pgvector
                                sparsevec engine on the same vectors: with both flags the run prints
                                the in-memory row and the SQL rows, and the difference between them
                                is the index rather than the model.
              --bootstrap       Print paired-bootstrap 95 % CIs over queries for every configuration,
                                and the paired difference against --bootstrap-baseline. Captures
                                per-query outcomes, so it costs one extra array per query.
              --bootstrap-resamples <n>
                                Resamples for the percentile CI and the sign-flip test (default: 10000).
              --bootstrap-correction <none|holm|bh>
                                Multiple-comparison correction for the p-values (default: holm).
                                'bh' is Benjamini-Hochberg; 'none' leaves each p-value unadjusted.
              --bootstrap-baseline <name>
                                Configuration the paired difference is measured against
                                (default: "BM25 (k1=1.5, b=0.75)").
              --analyze <file>  Write one row per query per configuration: the query's lexical coverage
                                of its own judged documents, the metrics, and the per-query deltas
                                against --analyze-baseline. Off by default — capturing a ranking per
                                query per configuration is real memory on the larger corpora.
              --analyze-baseline <name>
                                Configuration the delta columns are measured against. Names are the
                                table's display names, in full, e.g. "BM25 (k1=1.5, b=0.75)". An
                                unknown name lists the ones the run has.
              --analyze-candidate <name>
                                Also print the mean deltas per mismatch band, this configuration
                                against the baseline. Omitted, no band table: pairing the baseline
                                with itself would print zeros that read as a result.
              --analyze-disagreement-left <name>
                                One side of the pair whose top-10 disagreement is measured, per query,
                                and written as extra columns by --analyze. Use with
                                --analyze-disagreement-right; both or neither. The usual pair is the
                                lexical row and a dense row, e.g. "BM25 (k1=1.5, b=0.75)" and
                                "Dense multilingual-e5-small": 0 means both returned the same ids,
                                1 means they shared none. Measurable only after both retrievers have
                                run, so it cannot gate a dense encoder.
              --analyze-disagreement-right <name>
                                The other side of that pair. With --analyze-candidate, also prints the
                                candidate-against-baseline delta sliced by disagreement band, plus a
                                Spearman correlation between the two — the "does disagreement predict
                                where the stage helps" question, as a description rather than a test.
              --diagnose-doc <id>
                                Diagnose why ONE document is or is not surfaced, instead of scoring the
                                metrics table. For every test query that judges it (or the one query
                                --diagnose-query names), the run prints: lexical reachability — analyzed
                                query terms, out-of-vocabulary count, shared terms, the raw surface
                                overlap the analysis may have removed, and the idf mass the document
                                carries (the per-document dual of --analyze's judged_idf_share); the
                                baseline BM25 explain with its length ratio and normalization; the rank
                                of every fixed configuration probed at --diagnose-depth, with cascade
                                rows (proximity, cross-encoder) probed at their shipped candidate pool;
                                two counterfactual probes — b=0 isolates length normalization, and an
                                analysis-free control index separates "the analyzer removed the match"
                                from "the words were never there"; then the verdict and the IR
                                capability the measurement says is missing. A lane the run never
                                enabled is reported as not measured, never counted as a failure.
                                Refused with the flags whose output lives only in the table
                                (--analyze, --bootstrap, --heldout, --run, --fingerprint,
                                --verify-reference, --backend, --sparse, the tuning flags).
              --diagnose-query <id>
                                Restrict the diagnosis to one query instead of every test query that
                                judges the document. The query need not judge it — say so in the
                                report — which is how you ask "why does MY query not return it".
                                Requires --diagnose-doc.
              --diagnose-depth <n>
                                Probe depth for each configuration (default: 1000), raised to the top-k
                                page and capped at the corpus size: "not returned" should mean "ranked
                                below a thousand", not "ranked 101st". Cascade rows are never probed
                                deeper than their candidate pool. Requires --diagnose-doc.
              --analysis-diff <analyzer>
                                Compare the run's analysis against a named one and print what would
                                change, instead of scoring the metrics table: both indexes' fingerprints,
                                the terms only one of the two indexes (top ten by document frequency),
                                the documents one analysis reduces to zero terms, and — over every judged
                                (query, document) pair — how many change reach verdict, listed up to
                                twenty with their ids. The verdicts come from the same code
                                --diagnose-doc reads, so an id listed here can be diagnosed with
                                --diagnose-doc; and they are reachability, not ranks: a pair that became
                                reachable is one some technique can score, not one that was retrieved.
                                The second index is built fresh (--index-cache covers the run's own
                                index only). Refused with the flags whose output lives in the table,
                                with --dense and --rerank, and with --diagnose-doc.
              --expand-density <shares>
                                Add a query-side expansion row per window-density cut, e.g. 0.05,0.1,
                                along with its --analyze rows if --analyze is set. The share is the
                                fraction of the corpus's sliding windows a term may appear in and
                                still be a neighbour; 0 keeps every term, 1 excludes only terms in
                                every window. The expander is learned from the corpus text of this
                                run, matching the tokenizer and analysis in effect.
              --expand-ranking <stat>
                                Which statistic orders an input term's candidate neighbours before
                                the budget is applied: 'count' (co-occurrence count, the classic
                                bias) or 'pmi' (positive mutual information). 'both' adds one row
                                per statistic.
              --help, -h        Show this help.
            """);
    }
}