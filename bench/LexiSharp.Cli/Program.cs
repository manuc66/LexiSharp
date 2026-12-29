using System.Globalization;
using System.Text;
using System.Text.Json;
using LexiSharp.Benchmarking;
using LexiSharp.Core;
using LexiSharp.Hybrid;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Onnx;
using LexiSharp.Ranking;
using LexiSharp.Sources;
using LexiSharp.StaticEmbeddings;

namespace LexiSharp.Cli;

public static class Program
{
    private const string SearchUsage =
        "Usage: lexisharp search [<dir>] --query <text> [--model <dir>] [--mode lexical|dense|hybrid] [--analyzer default|english] [--top-k <n>] [--exclude <dir>]... [--no-default-excludes] [--documents]\n"
        + "  Search a folder, or the store built in it: <dir> itself when it holds a store, else\n"
        + "  <dir>/.lexisharp, else <dir> is scanned in memory (markdown, text and source files,\n"
        + "  skipping build/dependency directories, chunked for citation). <dir> defaults to '.'.\n"
        + "  --documents          Also extract PDF, Word, Excel, PowerPoint, OpenDocument, ebook,\n"
        + "                       email, HTML, CSV and other document formats (OfficeIMO.Reader).\n"
        + "                       A store must be built with 'segment build --documents' instead.\n"
        + "  --exclude <dir>      Skip a directory name anywhere (e.g. 'data') or a relative path\n"
        + "                       (e.g. 'bench/data'); repeatable. Default skips: bin, obj, node_modules,\n"
        + "                       TestResults, BenchmarkDotNet.Artifacts, __pycache__.\n"
        + "  --no-default-excludes  Do not apply the default skip list; only --exclude entries apply.\n"
        + "  --test-boost <factor>  Multiply scores of documents with is_test=true (workspace default 0.75; 1.0 = off).\n"
        + "  --model loads a Model2Vec checkpoint directory; --mode selects the lane: 'lexical' (BM25),\n"
        + "  'dense' (static embeddings only) or 'hybrid' (both by reciprocal rank fusion, the default\n"
        + "  with --model). Without --model only 'lexical' is available.\n";

    private const string McpUsage =
        "Usage: lexisharp mcp [<dir>] [--model <dir>] [--analyzer default|english] [--top-k <n>] [--exclude <dir>]... [--no-default-excludes] [--documents] [--watch]\n"
        + "  Serve the corpus in <dir> over the Model Context Protocol on stdin/stdout (JSON-RPC 2.0,\n"
        + "  one message per line). <dir> indexes markdown, text and common source files, skipping\n"
        + "  build/dependency directories and chunking documents for cited context. Defaults to '.'.\n"
        + "  --documents          Also extract PDF, Word, Excel, PowerPoint, OpenDocument, ebook,\n"
        + "                       email, HTML, CSV and other document formats (OfficeIMO.Reader).\n"
        + "                       A store must be built with 'segment build --documents' instead.\n"
        + "  --exclude <dir>      Skip a directory name anywhere or a relative path; repeatable.\n"
        + "  --no-default-excludes  Do not apply the default skip list; only --exclude entries apply.\n"
        + "  --log <path>         Append one JSON line per tool call (tool, args, duration, count, error).\n"
        + "  --test-boost <factor>  Multiply scores of documents with is_test=true (workspace default 0.75; 1.0 = off).\n"
        + "  --watch            Reload the index when the corpus folder or a persistent store changes.\n"
        + "                     Use 'lexisharp segment watch <store> --corpus <dir>' to keep a store current.\n"
        + "  --model loads a Model2Vec checkpoint\n"
        + "  directory and adds a semantic lane to search plus the 'similar' tool; without it the\n"
        + "  server is lexical only. --top-k sets the default result count (1-100, default 10).\n"
        + "  Tools: search, context (cited passages packed under a character budget), fetch, explain,\n"
        + "  facets, stats, and similar with a model.\n"
        + "  Protocol frames are the only thing written to stdout; diagnostics go to stderr.\n";

    private const string ScoreRunUsage =
        "Usage: lexisharp score-run <run-file> --queries <file> --qrels <file> [options]\n"
        + "  Scores a TREC run file — written by PyTerrier, Anserini, trec_eval or this tool — with the\n"
        + "  same metrics, reader tie-break (score descending, document id descending) and tie-aware\n"
        + "  nDCG the benchmark uses. The run file's rank column is ignored.\n"
        + "  --queries <file>     Labeled queries: a JSON object {\"id\": \"text\", ...} or a TSV 'id\\ttext'\n"
        + "  --qrels <file>       Relevance judgments: TSV 'qid\\tdocid[\\tgrade]' or TREC 'qid iter docid grade'\n"
        + "                       (iteration ignored; negative grades count as non-relevant; '#' comments)\n"
        + "  --top-k <n>          Retrieval depth for every metric (default: 10)\n"
        + "  --limit <n>          Cap the number of queries evaluated (default: all)\n"
        + "  --ndcg-gain <mode>   nDCG gain convention for graded judgments: exponential (default) or linear\n"
        + "  --name <label>       Display name for the scored run (default: the run file's name)\n"
        + "  --tie-detail         List every query whose ordering the scores did not decide\n"
        + "  --json <path>        Write the result as JSON to this file\n"
        + "  --help, -h           Show this help\n";

    private const string Usage =
        "Usage: lexisharp benchmark <corpus-dir> --queries <file> --qrels <file> [options]\n"
        + "  --queries <file>    Labeled queries: a JSON object {\"id\": \"text\", ...} or a TSV 'id\\ttext'\n"
        + "  --qrels <file>       Relevance judgments: TSV 'qid\\tdocid[\\tgrade]' or TREC 'qid iter docid grade'\n"
        + "                       (iteration ignored; negative grades count as non-relevant; '#' comments)\n"
        + "  --top-k <n>          Retrieval depth for every metric (default: 10)\n"
        + "  --limit <n>          Cap the number of queries evaluated (default: all)\n"
        + "  --configs <list>     Comma-separated: bm25, bm25-tuned, tfidf, ql, hybrid, bm25-semantic, bm25f, bm25f-title, bm25f-tuned, bm25-proximity, bm25-proximity-full, bm25-proximity-boost, bm25+, bm25+-tuned, bm25l, bm25l-tuned, static, hybrid-static, onnx-dense, hybrid-onnx, bm25-rerank, bm25+-rerank, hybrid-onnx-rerank (default: bm25,tfidf,ql,hybrid,bm25-tuned)\n"
        + "  --model <dir>        Model2Vec checkpoint directory; required by the static and hybrid-static configs\n"
        + "  --onnx-model <dir>   ONNX E5 directory (onnx/model.onnx + sentencepiece.bpe.model); required by onnx-dense and hybrid-onnx configs\n"
        + "  --cross-encoder <dir> ONNX cross-encoder directory (onnx/model.onnx + vocab.txt); required by *-rerank configs\n"
        + "  --onnx-seq <n>       Max sequence length for the ONNX encoder (default: 256)\n"
        + "  --rerank-top <n>     Candidate pool sent to the reranker (default: 100)\n"
        + "  --workspace          Index the folder as a developer workspace (markdown, text and source files,\n"
        + "                       file-level ids for qrels), skipping build/dependency directories\n"
        + "  --exclude <dir>      Workspace mode: skip a directory name or relative path; repeatable\n"
        + "  --no-default-excludes  Workspace mode: disable the default skip list\n"
        + "  --chunked            Workspace mode: index chunks and collapse results back to source files for file-level qrels\n"
        + "  --test-boost <factor> Multiply scores of documents with is_test=true (default 1.0 = off)\n"
        + "  --metric <name>      Objective the *-tuned configs maximize: precision, recall, f1, ndcg (default: f1)\n"
        + "  --run <path>         Write the TREC run file for the single configuration selected by --configs\n"
        + "  --json <path>        Write the results as JSON to this file\n"
        + "  --tie-detail         List every query whose ordering the scores did not decide\n"
        + "  --help, -h           Show this help\n"
        + "\n"
        + "Usage: lexisharp diff <corpus-dir> --queries <file> --qrels <file> --baseline <cfg> --candidate <cfg>\n"
        + "  Compares two configurations query by query: which ones the candidate rescued, which it\n"
        + "  lost, and where the first judged document moved. A pair of means cannot show that.\n"
        + "  --baseline <cfg>     The reference configuration (same names as --configs)\n"
        + "  --candidate <cfg>    The configuration being evaluated\n"
        + "  --epsilon <n>        Score difference ignored when calling a query moved (default: 1e-9)\n"
        + "  Other options: --queries, --qrels, --top-k, --limit\n"
        + "\n"
        + "Usage: lexisharp baseline <corpus-dir> --queries <file> --qrels <file> --out <file>\n"
        + "  Records what every configuration returns, per query, as a reviewable diff. Writing the\n"
        + "  baseline is a separate command on purpose: re-recording it must be a deliberate, visible\n"
        + "  act and review, not a flag that quietly accepts whatever the code now does.\n"
        + "  --out <file>         Where to write the baseline\n"
        + "  Other options: --queries, --qrels, --top-k, --limit, --configs\n"
        + "\n"
        + "Usage: lexisharp verify <corpus-dir> --queries <file> --qrels <file> --against <file>\n"
        + "  Replays the run and checks it against a recorded baseline. Exits 1 on any real change or\n"
        + "  on a desync, so it can gate a build. Documents that merely swapped places among equal\n"
        + "  scores are reported as ties, not failures.\n"
        + "  --against <file>     The baseline to check against\n"
        + "  Other options: --queries, --qrels, --top-k, --limit, --configs\n"
        + "  --help, -h           Show this help\n"
        + "\n"
        + ScoreRunUsage
        + "\n"
        + SearchUsage
        + "\n"
        + McpUsage
        + "\n"
        + "Usage: lexisharp segment <build|add|remove|commit|search|info> ...\n"
        + "  Build a corpus into a persistent store on disk, change it, and search it. Every\n"
        + "  subcommand is durable on its own. Run 'lexisharp segment --help' for the options.";

    public static int Main(string[] args)
    {
        try
        {
            return MainCore(args);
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
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            return 1;
        }
    }

    private static int MainCore(string[] args)
    {
        (string command, string[] commandArgs) = SplitCommand(args);

        return command switch
        {
            // The segment command has its own arguments and its own required set, so it parses them
            // itself rather than sharing the corpus/query/qrels contract the four evaluation commands do.
            "segment" => SegmentCommands.Run(commandArgs),
            "search" => RunSearch(commandArgs),
            "mcp" => RunMcp(commandArgs),
            "score-run" => RunScoreRun(commandArgs),
            _ => RunBenchmark(command, commandArgs),
        };
    }

    private static (string Command, string[] Args) SplitCommand(string[] args)
    {
        // Four subcommands over the same corpus/query plumbing. 'baseline' and 'verify' are separate
        // commands rather than flags on purpose: re-recording a baseline has to be a deliberate act
        // someone reviews, never a button that accepts whatever the code now does.
        string command = "benchmark";

        if (args.Length > 0 && args[0] is "benchmark" or "diff" or "baseline" or "verify" or "segment" or "search" or "mcp" or "score-run")
        {
            command = args[0];
            args = args[1..];
        }

        return (command, args);
    }

    private static int RunBenchmark(string command, string[] args)
    {
        var (options, parseExitCode) = BenchmarkArguments.Parse(args);
        if (options is null)
            return parseExitCode;

        int? validationExitCode = options.Validate(command);
        if (validationExitCode is not null)
            return validationExitCode.Value;

        try
        {
            foreach (var candidate in new[]
                     {
                         options.CorpusDir, options.QueriesPath, options.QrelsPath, options.JsonPath,
                         options.OutPath, options.AgainstPath, options.ModelDir, options.RunPath,
                         options.OnnxModelDir, options.CrossEncoderDir,
                     })
            {
                if (candidate is not null)
                    LexiSharp.PathSafety.ThrowIfUnsafe(candidate, "path");
            }

            return ExecuteBenchmark(command, options);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
        // FormatException matters here: a malformed or wrong-version baseline used to escape this
        // filter and crash the process, which is the worst possible outcome for a build gate -
        // the caller sees a stack trace instead of a diagnosis, and a wrapper script may read a
        // crashed run as anything but a failure.
        catch (Exception exception) when (IsExpectedBenchmarkError(exception))
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            return BenchmarkErrorExitCode(exception);
        }
    }

    private static int RunScoreRun(string[] args)
    {
        string? runPath = null, queriesPath = null, qrelsPath = null, jsonPath = null, name = null;
        int topK = 10;
        int? limit = null;
        bool tieDetail = false;
        NdcgGain gain = NdcgGain.Exponential;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help":
                case "-h":
                    Console.WriteLine(ScoreRunUsage);
                    return 0;
                case "--queries" when i + 1 < args.Length:
                    queriesPath = args[++i];
                    break;
                case "--qrels" when i + 1 < args.Length:
                    qrelsPath = args[++i];
                    break;
                case "--top-k" when i + 1 < args.Length:
                    topK = ParsePositive(args[++i], "--top-k");
                    break;
                case "--limit" when i + 1 < args.Length:
                    limit = ParsePositive(args[++i], "--limit");
                    break;
                case "--ndcg-gain" when i + 1 < args.Length:
                    gain = args[++i].ToLowerInvariant() switch
                    {
                        "exponential" => NdcgGain.Exponential,
                        "linear" => NdcgGain.Linear,
                        string value => throw new ArgumentException(
                            $"--ndcg-gain expects exponential or linear, got '{value}'."),
                    };
                    break;
                case "--name" when i + 1 < args.Length:
                    name = args[++i];
                    break;
                case "--tie-detail":
                    tieDetail = true;
                    break;
                case "--json" when i + 1 < args.Length:
                    jsonPath = args[++i];
                    break;
                default:
                    if (args[i].StartsWith('-'))
                    {
                        Console.Error.WriteLine($"Unknown argument: {args[i]}");
                        Console.Error.WriteLine(ScoreRunUsage);
                        return 2;
                    }

                    if (runPath is not null)
                    {
                        Console.Error.WriteLine($"Unexpected argument: {args[i]}");
                        Console.Error.WriteLine(ScoreRunUsage);
                        return 2;
                    }

                    runPath = args[i];
                    break;
            }
        }

        if (runPath is null || queriesPath is null || qrelsPath is null)
        {
            Console.Error.WriteLine("run-file, --queries and --qrels are required.");
            Console.Error.WriteLine(ScoreRunUsage);
            return 2;
        }

        foreach (string? candidate in new[] { runPath, queriesPath, qrelsPath, jsonPath })
        {
            if (candidate is not null)
                LexiSharp.PathSafety.ThrowIfUnsafe(candidate, "path");
        }

        var queries = LoadQueries(queriesPath, qrelsPath, limit);
        TrecRun run = TrecRun.Read(runPath);
        string displayName = name ?? Path.GetFileName(runPath);
        var result = TrecRunEvaluator.Evaluate(run, queries, topK, gain, displayName);

        Console.WriteLine("LexiSharp score-run");
        Console.WriteLine($"Run:          {runPath}");
        Console.WriteLine($"Queries:      {queries.Count} ({queries.Count(query => query.RelevantDocumentIds.Count > 0)} judged)");
        Console.WriteLine($"Top-k:        {topK}");
        Console.WriteLine($"nDCG gain:    {(gain == NdcgGain.Linear ? "linear" : "exponential")}");
        Console.WriteLine();

        PrintTable([result], topK, tieDetail);

        if (jsonPath is not null)
        {
            WriteScoreRunJson(jsonPath, runPath, result, topK);
            Console.WriteLine();
            Console.WriteLine($"Result written to {jsonPath}");
        }

        return 0;
    }

    private static void WriteScoreRunJson(
        string jsonPath,
        string runPath,
        BenchmarkConfigResult result,
        int topK)
    {
        var payload = new
        {
            run = runPath,
            name = result.Name,
            topK,
            judgedQueries = result.JudgedQueries,
            result.Metrics.NdcgAtK,
            result.Metrics.MapAtK,
            result.Metrics.MrrAtK,
            result.Metrics.RecallAtK,
            result.Metrics.PrecisionAtK,
            result.Metrics.F1AtK,
            tieAware = result.TieAware,
            perQuery = result.PerQuery.Select(query => new
            {
                queryId = query.QueryId,
                query.Metrics.NdcgAtK,
                query.Metrics.MapAtK,
                query.Metrics.MrrAtK,
                query.Metrics.RecallAtK,
                query.Metrics.PrecisionAtK,
                query.Metrics.F1AtK,
                query.RetrievedIds,
                query.RetrievedScores,
                query.FirstRelevantRank,
                query.TieAwareNdcg,
            }),
        };

        string json = JsonSerializer.Serialize(
            payload,
            new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        File.WriteAllText(jsonPath, json);
    }

    private static bool IsExpectedBenchmarkError(Exception exception) =>
        exception is IOException
            or ArgumentException
            or UnauthorizedAccessException
            or JsonException
            or FormatException
            or OverflowException
            or NotSupportedException;

    private static int BenchmarkErrorExitCode(Exception exception) =>
        exception is ArgumentException or FormatException or OverflowException ? 2 : 1;

    private static int ExecuteBenchmark(string command, BenchmarkArguments options) => command switch
    {
        "diff" => RunDiff(
            options.CorpusDir!, options.QueriesPath!, options.QrelsPath!, options.TopK, options.Limit,
            options.BaselineName!, options.CandidateName!, options.Epsilon, options.TuningMetric,
            options.ModelDir, options.Workspace, options.ExcludedDirectories, !options.NoDefaultExcludes,
            options.OnnxModelDir, options.CrossEncoderDir, options.OnnxSeq, options.RerankCandidates,
            options.Chunked, options.TestBoost),
        "baseline" => RunBaseline(
            options.CorpusDir!, options.QueriesPath!, options.QrelsPath!, options.TopK, options.Limit,
            options.ConfigNames, options.OutPath!, options.TuningMetric, options.ModelDir,
            options.Workspace, options.ExcludedDirectories, !options.NoDefaultExcludes,
            options.OnnxModelDir, options.CrossEncoderDir, options.OnnxSeq, options.RerankCandidates,
            options.Chunked, options.TestBoost),
        "verify" => RunVerify(
            options.CorpusDir!, options.QueriesPath!, options.QrelsPath!, options.TopK, options.Limit,
            options.ConfigNames, options.AgainstPath!, options.TuningMetric, options.ModelDir,
            options.Workspace, options.ExcludedDirectories, !options.NoDefaultExcludes,
            options.OnnxModelDir, options.CrossEncoderDir, options.OnnxSeq, options.RerankCandidates,
            options.Chunked, options.TestBoost),
        _ => Run(
            options.CorpusDir!, options.QueriesPath!, options.QrelsPath!, options.TopK, options.Limit,
            options.ConfigNames, options.JsonPath, options.TuningMetric, options.TieDetail,
            options.ModelDir, options.RunPath, options.Workspace, options.ExcludedDirectories,
            !options.NoDefaultExcludes, options.OnnxModelDir, options.CrossEncoderDir,
            options.OnnxSeq, options.RerankCandidates, options.Chunked, options.TestBoost),
    };

    private sealed class BenchmarkArguments
    {
        public string? CorpusDir;
        public string? QueriesPath;
        public string? QrelsPath;
        public string? JsonPath;
        public string? BaselineName;
        public string? CandidateName;
        public string? OutPath;
        public string? AgainstPath;
        public string? ModelDir;
        public string? RunPath;
        public double Epsilon = 1e-9;
        public int TopK = 10;
        public int? Limit;
        public bool TieDetail;
        // What the *-tuned configurations maximize. Explicit rather than buried in a default,
        // because a tuned row is only as meaningful as its objective: on a corpus where the
        // default (F1) is flat across the grid, the tuner has nothing to discriminate on and its
        // "winner" is just the first grid point the tie-break reached.
        public TuningMetric TuningMetric = TuningMetric.F1;
        public string[] ConfigNames = ["bm25", "tfidf", "ql", "hybrid", "bm25-tuned"];
        public bool Workspace;
        public List<string> ExcludedDirectories = new();
        public bool NoDefaultExcludes;
        public string? OnnxModelDir;
        public string? CrossEncoderDir;
        public int OnnxSeq = 256;
        public int RerankCandidates = 100;
        public bool Chunked;
        public double TestBoost = 1.0;

        public static (BenchmarkArguments? Options, int ExitCode) Parse(string[] args)
        {
            var options = new BenchmarkArguments();

            for (int i = 0; i < args.Length; i++)
            {
                if (options.TryParseEvaluationArgument(args, ref i)
                    || options.TryParseResultArgument(args, ref i))
                {
                    continue;
                }

                if (options.TryParseHelpArgument(args[i]))
                    return (null, 0);

                if (options.CorpusDir is null)
                {
                    options.CorpusDir = args[i];
                }
                else
                {
                    Console.Error.WriteLine($"Unknown argument: {args[i]}");
                    Console.Error.WriteLine(Usage);
                    return (null, 2);
                }
            }

            return (options, 0);
        }

        private bool TryParseEvaluationArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--queries" when i + 1 < args.Length:
                    QueriesPath = args[++i];
                    return true;
                case "--qrels" when i + 1 < args.Length:
                    QrelsPath = args[++i];
                    return true;
                case "--top-k" when i + 1 < args.Length:
                    TopK = ParsePositive(args[++i], "--top-k");
                    return true;
                case "--limit" when i + 1 < args.Length:
                    Limit = ParsePositive(args[++i], "--limit");
                    return true;
                case "--tie-detail":
                    TieDetail = true;
                    return true;
                case "--configs" when i + 1 < args.Length:
                    ConfigNames = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    return true;
                case "--model" when i + 1 < args.Length:
                    ModelDir = args[++i];
                    return true;
                case "--workspace":
                    Workspace = true;
                    return true;
                case "--exclude" when i + 1 < args.Length:
                    ExcludedDirectories.Add(args[++i]);
                    return true;
                case "--no-default-excludes":
                    NoDefaultExcludes = true;
                    return true;
                case "--onnx-model" when i + 1 < args.Length:
                    OnnxModelDir = args[++i];
                    return true;
                case "--cross-encoder" when i + 1 < args.Length:
                    CrossEncoderDir = args[++i];
                    return true;
                case "--onnx-seq" when i + 1 < args.Length:
                    OnnxSeq = ParsePositive(args[++i], "--onnx-seq");
                    return true;
                case "--rerank-top" when i + 1 < args.Length:
                    RerankCandidates = ParsePositive(args[++i], "--rerank-top");
                    return true;
                case "--chunked":
                    Chunked = true;
                    return true;
                case "--test-boost" when i + 1 < args.Length:
                    TestBoost = ParseBoost(args[++i]);
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseResultArgument(string[] args, ref int i)
        {
            switch (args[i])
            {
                case "--metric" when i + 1 < args.Length:
                    TuningMetric = ParseMetric(args[++i]);
                    return true;
                case "--json" when i + 1 < args.Length:
                    JsonPath = args[++i];
                    return true;
                case "--baseline" when i + 1 < args.Length:
                    BaselineName = args[++i];
                    return true;
                case "--candidate" when i + 1 < args.Length:
                    CandidateName = args[++i];
                    return true;
                case "--epsilon" when i + 1 < args.Length:
                    Epsilon = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    return true;
                case "--out" when i + 1 < args.Length:
                    OutPath = args[++i];
                    return true;
                case "--against" when i + 1 < args.Length:
                    AgainstPath = args[++i];
                    return true;
                case "--run" when i + 1 < args.Length:
                    RunPath = args[++i];
                    return true;
                default:
                    return false;
            }
        }

        private bool TryParseHelpArgument(string argument)
        {
            switch (argument)
            {
                case "--help":
                case "-h":
                    Console.WriteLine(Usage);
                    return true;
                default:
                    return false;
            }
        }

        public int? Validate(string command) =>
            ValidateRequiredPaths()
            ?? ValidateDiff(command)
            ?? ValidateBaseline(command)
            ?? ValidateVerify(command)
            ?? ValidateWorkspace();

        private int? ValidateRequiredPaths()
        {
            if (CorpusDir is null || QueriesPath is null || QrelsPath is null)
            {
                Console.Error.WriteLine("corpus-dir, --queries and --qrels are required.");
                Console.Error.WriteLine(Usage);
                return 2;
            }

            return null;
        }

        private int? ValidateDiff(string command)
        {
            if (command == "diff" && (BaselineName is null || CandidateName is null))
            {
                Console.Error.WriteLine("diff requires --baseline and --candidate.");
                Console.Error.WriteLine(Usage);
                return 2;
            }

            return null;
        }

        private int? ValidateBaseline(string command)
        {
            if (command == "baseline" && OutPath is null)
            {
                Console.Error.WriteLine("baseline requires --out.");
                Console.Error.WriteLine(Usage);
                return 2;
            }

            return null;
        }

        private int? ValidateVerify(string command)
        {
            if (command == "verify" && AgainstPath is null)
            {
                Console.Error.WriteLine("verify requires --against.");
                Console.Error.WriteLine(Usage);
                return 2;
            }

            return null;
        }

        private int? ValidateWorkspace()
        {
            if (!Workspace && (ExcludedDirectories.Count > 0 || NoDefaultExcludes || Chunked))
            {
                Console.Error.WriteLine("--exclude, --no-default-excludes and --chunked require --workspace on evaluation commands.");
                Console.Error.WriteLine(Usage);
                return 2;
            }

            return null;
        }
    }

    private static int RunDiff(
        string corpusDir,
        string queriesPath,
        string qrelsPath,
        int topK,
        int? limit,
        string baselineName,
        string candidateName,
        double epsilon,
        TuningMetric tuningMetric,
        string? modelDir = null,
        bool workspace = false,
        IReadOnlyCollection<string>? excludedDirectories = null,
        bool useDefaultExcludes = true,
        string? onnxModelDir = null,
        string? crossEncoderDir = null,
        int onnxSeq = 256,
        int rerankCandidates = 100,
        bool chunked = false,
        double testBoost = 1.0)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };

        var configs = ResolveConfigs(
            [baselineName, candidateName],
            modelDir: modelDir,
            onnxModelDir: onnxModelDir,
            crossEncoderDir: crossEncoderDir,
            onnxSeq: onnxSeq,
            rerankCandidates: rerankCandidates,
            chunked: chunked,
            testBoost: testBoost);

        var documents = LoadEvaluationCorpus(corpusDir, workspace, excludedDirectories, useDefaultExcludes, chunked);
        var queries = LoadQueries(queriesPath, qrelsPath, limit);

        Console.WriteLine($"LexiSharp diff: {configs[0].Name} -> {configs[1].Name}");
        Console.WriteLine($"Corpus:       {corpusDir} ({documents.Count} documents, {queries.Count} queries)");
        Console.WriteLine($"Top-k:        {topK}");
        Console.WriteLine();

        // Both configurations run over the same shared index inside one call, so the comparison
        // cannot be confounded by a corpus built twice.
        var results = CorpusBenchmark.Run(documents, queries, configs, new BenchmarkOptions { TopK = topK }, cts.Token);
        var comparison = BenchmarkComparer.Compare(results[0], results[1], epsilon);

        Console.WriteLine($"mean nDCG@{topK}: {results[0].Metrics.NdcgAtK:0.0000} -> {results[1].Metrics.NdcgAtK:0.0000} "
            + $"({comparison.MeanDelta:+0.0000;-0.0000;+0.0000} per query)");
        Console.WriteLine($"queries: {comparison.ImprovedCount} improved, {comparison.DegradedCount} degraded, "
            + $"{comparison.UnchangedCount} unchanged (net {comparison.Net:+0;-0;+0})");
        Console.WriteLine();

        PrintDeltas("DEGRADED by " + comparison.CandidateName, comparison.Degraded, topK);
        PrintDeltas("IMPROVED by " + comparison.CandidateName, comparison.Improved, topK);

        if (comparison.Degraded.Count == 0 && comparison.Improved.Count == 0)
        {
            Console.WriteLine("No query moved beyond the tolerance.");
            return 0;
        }

        if (comparison.Degraded.Count > comparison.Improved.Count)
        {
            Console.WriteLine($"Read: the candidate loses more queries than it gains ({comparison.DegradedCount} vs "
                + $"{comparison.ImprovedCount}). A mean can improve while this is true.");
        }

        return 0;
    }

    private static void PrintDeltas(string title, IReadOnlyList<BenchmarkQueryDelta> deltas, int topK)
    {
        if (deltas.Count == 0)
            return;

        Console.WriteLine(title);
        Console.WriteLine(new string('-', Math.Min(100, 40 + title.Length)));

        foreach (var delta in deltas)
        {
            Console.WriteLine($"  {ConsoleText.Line(delta.QueryId, 24),-24} {delta.BaselineNdcg:0.000} -> {delta.CandidateNdcg:0.000} "
                + $"({delta.Delta:+0.000;-0.000;+0.000})  {delta.Reading}");

            // The query comes from a queries file, which is corpus data like any other.
            Console.WriteLine($"    \"{ConsoleText.Line(delta.QueryText, 70)}\"");
        }

        Console.WriteLine();
    }

    private static int RunBaseline(
        string corpusDir,
        string queriesPath,
        string qrelsPath,
        int topK,
        int? limit,
        string[] configNames,
        string outPath,
        TuningMetric tuningMetric,
        string? modelDir = null,
        bool workspace = false,
        IReadOnlyCollection<string>? excludedDirectories = null,
        bool useDefaultExcludes = true,
        string? onnxModelDir = null,
        string? crossEncoderDir = null,
        int onnxSeq = 256,
        int rerankCandidates = 100,
        bool chunked = false,
        double testBoost = 1.0)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var configs = ResolveConfigs(
            configNames, tuningMetric, modelDir, onnxModelDir, crossEncoderDir, onnxSeq, rerankCandidates, chunked, testBoost);
        var documents = LoadEvaluationCorpus(corpusDir, workspace, excludedDirectories, useDefaultExcludes, chunked);
        var queries = LoadQueries(queriesPath, qrelsPath, limit);

        Console.WriteLine($"Recording baseline from {corpusDir} ({documents.Count} documents, {queries.Count} queries, top-k {topK}).");

        var results = CorpusBenchmark.Run(documents, queries, configs, new BenchmarkOptions { TopK = topK }, cts.Token);

        var entries = new List<GoldenBaseline.Entry>();

        foreach (var result in results)
        {
            foreach (var query in result.PerQuery)
            {
                // The score fingerprint goes in because the file is committed and read on other
                // machines: it is the only place a run's floating-point output is preserved exactly,
                // and so the only place a difference of one unit in the last place could be seen.
                // Skipping it would write a version-2 file that checks nothing, which is worse than
                // not having changed the format at all.
                entries.Add(new GoldenBaseline.Entry(
                    result.Name, query.QueryId, query.RetrievedIds, query.Metrics,
                    GoldenBaseline.FoldScores(query.RetrievedIds, query.RetrievedScores)));
            }
        }

        var baseline = new GoldenBaseline
        {
            TopK = topK,
            CorpusDocuments = documents.Count,
            Entries = entries,
        };

        string? directory = Path.GetDirectoryName(Path.GetFullPath(outPath));

        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        File.WriteAllText(outPath, baseline.ToText());

        Console.WriteLine($"Wrote {entries.Count} entries to {outPath}.");
        Console.WriteLine("Review the diff of that file before committing it: re-recording is how a baseline stops catching anything.");

        return 0;
    }

    private static int RunVerify(
        string corpusDir,
        string queriesPath,
        string qrelsPath,
        int topK,
        int? limit,
        string[] configNames,
        string againstPath,
        TuningMetric tuningMetric,
        string? modelDir = null,
        bool workspace = false,
        IReadOnlyCollection<string>? excludedDirectories = null,
        bool useDefaultExcludes = true,
        string? onnxModelDir = null,
        string? crossEncoderDir = null,
        int onnxSeq = 256,
        int rerankCandidates = 100,
        bool chunked = false,
        double testBoost = 1.0)
    {
        if (!File.Exists(againstPath))
        {
            Console.Error.WriteLine($"No baseline at {againstPath}. Record one with: lexisharp baseline ... --out {againstPath}");
            return 2;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var recorded = GoldenBaseline.Parse(File.ReadAllText(againstPath), againstPath);

        if (recorded.TopK != topK)
        {
            Console.Error.WriteLine(
                $"The baseline was recorded at top-k {recorded.TopK}, this run uses {topK}. " +
                "Every metric depends on the depth, so the comparison would be meaningless.");
            return 2;
        }

        var configs = ResolveConfigs(
            configNames, tuningMetric, modelDir, onnxModelDir, crossEncoderDir, onnxSeq, rerankCandidates, chunked, testBoost);
        var documents = LoadEvaluationCorpus(corpusDir, workspace, excludedDirectories, useDefaultExcludes, chunked);
        var queries = LoadQueries(queriesPath, qrelsPath, limit);

        if (recorded.CorpusDocuments != documents.Count)
        {
            Console.Error.WriteLine(
                $"The baseline was recorded over {recorded.CorpusDocuments} documents, this run has {documents.Count}. " +
                "Re-record the baseline rather than comparing different corpora.");
            return 2;
        }

        var results = CorpusBenchmark.Run(documents, queries, configs, new BenchmarkOptions { TopK = topK }, cts.Token);
        var comparison = recorded.Compare(results);

        Console.WriteLine($"Verifying against {againstPath}");
        Console.WriteLine($"Corpus:       {corpusDir} ({documents.Count} documents, {queries.Count} queries)");
        Console.WriteLine($"Top-k:        {topK}");
        Console.WriteLine();

        foreach (var verdict in comparison.Report)
        {
            string label = verdict.Verdict == GoldenVerdict.TieReordered ? "tie" : "CHANGE";

            Console.WriteLine($"{label}  {verdict.Configuration} / {verdict.QueryId}  {verdict.Detail}");

            if (verdict.Verdict != GoldenVerdict.TieReordered && (verdict.Expected.Count > 0 || verdict.Actual.Count > 0))
            {
                Console.WriteLine($"  expected {string.Join(" ", verdict.Expected)}");
                Console.WriteLine($"  actual   {string.Join(" ", verdict.Actual)}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{comparison.Matches.Count} unchanged, {comparison.TieReorders.Count} tie reorderings, "
            + $"{comparison.Changes.Count} changed, {comparison.Missing.Count} not in the baseline, "
            + $"{comparison.Extra.Count} not in this run");

        if (comparison.IsClean)
        {
            Console.WriteLine("OK: the run matches the baseline.");
            return 0;
        }

        Console.WriteLine("FAILED: the run no longer matches the baseline. If the change was intended, re-record it and review the diff.");
        return 1;
    }

    private static int RunSearch(string[] args)
    {
        string? target = null;
        string? query = null;
        string? analyzer = null;
        string? modelDir = null;
        string? mode = null;
        int topK = 10;
        double testBoost = WorkspaceDefaultTestBoost;
        var excludes = new List<string>();
        bool noDefaultExcludes = false;
        bool includeDocuments = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--query" when i + 1 < args.Length:
                    query = args[++i];
                    break;
                case "--analyzer" when i + 1 < args.Length:
                    analyzer = args[++i];
                    break;
                case "--model" when i + 1 < args.Length:
                    modelDir = args[++i];
                    break;
                case "--mode" when i + 1 < args.Length:
                    mode = args[++i];
                    break;
                case "--top-k" when i + 1 < args.Length:
                    topK = ParsePositive(args[++i], "--top-k");
                    break;
                case "--exclude" when i + 1 < args.Length:
                    excludes.Add(args[++i]);
                    break;
                case "--no-default-excludes":
                    noDefaultExcludes = true;
                    break;
                case "--documents":
                    includeDocuments = true;
                    break;
                case "--test-boost" when i + 1 < args.Length:
                    testBoost = ParseBoost(args[++i]);
                    break;
                case "--help":
                case "-h":
                    Console.WriteLine(SearchUsage);
                    return 0;
                default:
                    if (target is null)
                        target = args[i];
                    else
                    {
                        Console.Error.WriteLine($"Unknown argument: {args[i]}");
                        Console.Error.WriteLine(SearchUsage);
                        return 2;
                    }
                    break;
            }
        }

        // The folder is the default target: the case this is for is a store built in the folder the
        // shell is already in, where naming the directory twice is the only thing to get wrong.
        target ??= ".";

        LexiSharp.PathSafety.ThrowIfUnsafe(target, nameof(target));

        if (modelDir is not null)
            LexiSharp.PathSafety.ThrowIfUnsafe(modelDir, nameof(modelDir));

        if (query is null)
        {
            Console.Error.WriteLine("search requires --query <text>.");
            Console.Error.WriteLine(SearchUsage);
            return 2;
        }

        string searchMode = mode ?? (modelDir is null ? "lexical" : "hybrid");

        if (searchMode is not ("lexical" or "dense" or "hybrid"))
        {
            Console.Error.WriteLine($"Unknown --mode '{searchMode}'. Valid: lexical, dense, hybrid.");
            Console.Error.WriteLine(SearchUsage);
            return 2;
        }

        if (searchMode != "lexical" && modelDir is null)
        {
            Console.Error.WriteLine($"--mode {searchMode} requires --model <dir>.");
            Console.Error.WriteLine(SearchUsage);
            return 2;
        }

        // A store in the folder wins over a scan of it: a store directory read as a corpus would
        // index its own segments, and `build` followed by `search` is the ordinary sequence.
        if (SegmentCommands.TryResolveStore(target, out string store))
        {
            if (analyzer is not null)
            {
                Console.Error.WriteLine(
                    "--analyzer is not accepted when the target is a store: the store records the "
                    + "analyzer it was built with, and searching it under another one reads a different index.");
                return 2;
            }

            if (modelDir is not null)
            {
                Console.Error.WriteLine(
                    "--model is not accepted when the target is a store: the segment store holds no "
                    + "document text to embed. Point --model at a folder scan instead.");
                return 2;
            }

            if (includeDocuments)
            {
                Console.Error.WriteLine(
                    "--documents is not accepted when the target is a store: rebuild the store with "
                    + "'lexisharp segment build --documents'.");
                return 2;
            }

            return SegmentCommands.Run(
            [
                "search",
                store,
                "--query",
                query,
                "--top-k",
                topK.ToString(CultureInfo.InvariantCulture),
                "--test-boost",
                testBoost.ToString(CultureInfo.InvariantCulture),
            ]);
        }

        string corpusDir = target;
        string analyzerName = analyzer ?? "default";

        try
        {
            var documents = LoadWorkspaceCorpus(corpusDir, excludes, !noDefaultExcludes, chunkDocuments: false, includeDocuments: includeDocuments);
            var tokenizer = ResolveTokenizer(analyzerName);

            ITextSearchEngine engine;
            string lane;

            if (searchMode == "lexical")
            {
                var index = new InMemoryTextIndex(tokenizer);
                index.Index(documents);
                engine = new RankedTextSearchEngine(index, new Bm25PlusScorer(), tokenizer);
                lane = "lexical only (BM25+ workspace, test boost " + testBoost.ToString("0.##", CultureInfo.InvariantCulture) + ")";
            }
            else
            {
                var model = new StaticEmbeddingModel(modelDir!);
                var dense = new InMemoryVectorSearchEngine(model);
                dense.Index(documents);

                if (searchMode == "dense")
                {
                    engine = dense;
                    lane = $"dense {model.Name} ({model.EmbeddingSignature![..12]})";
                }
                else
                {
                    // Hybrid needs the lexical lane too; dense-only above skips tokenizing the corpus.
                    var index = new InMemoryTextIndex(tokenizer);
                    index.Index(documents);
                    var lexical = new RankedTextSearchEngine(index, new Bm25PlusScorer(), tokenizer);
                    engine = new HybridTextSearchEngine(
                        new ITextSearchEngine[] { lexical, dense },
                        new ReciprocalRankFusionMerger(),
                        sourceNames: new[] { "lexical", "semantic" });
                    lane = $"hybrid BM25 + {model.Name} ({model.EmbeddingSignature![..12]})";
                }
            }

            if (testBoost != 1.0)
            {
                engine = new BoostedTextSearchEngine(
                    engine,
                    result => WorkspaceBoost.Apply(result, testBoost),
                    maxCandidates: 200);
            }

            var results = engine.Search(query, new SearchOptions(topK));

            Console.WriteLine($"Corpus: {corpusDir} ({documents.Count} documents, analyzer {analyzerName}, {lane})");
            Console.WriteLine($"Query:  {ConsoleText.Line(query, 200)}");
            Console.WriteLine();

            for (int i = 0; i < results.Count; i++)
            {
                var result = results[i];

                // The id and the text come from the corpus, so neither reaches the terminal with a
                // control or format character intact: a terminal is an interpreter, and a document is
                // not its author. See ConsoleText.
                Console.WriteLine($"{(i + 1),3}. {result.Score,10:0.0000}  {ConsoleText.Line(result.DocumentId, 200)}");
                Console.WriteLine($"     {ConsoleText.Line(result.Document.Text, 96)}");
            }

            if (results.Count == 0) Console.WriteLine("(no matches)");
            return 0;
        }
        catch (Exception exception) when (
            exception is IOException
                or ArgumentException
                or UnauthorizedAccessException
                or NotSupportedException
                or JsonException)
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            return exception is ArgumentException ? 2 : 1;
        }
    }

    internal static McpServer CreateServer(
        IReadOnlyList<SearchDocument> documents,
        Tokenizer tokenizer,
        string analyzerName,
        LexiSharp.StaticEmbeddings.StaticEmbeddingModel? model,
        int topK,
        TextWriter? requestLog,
        double testBoost,
        IReadOnlyList<SearchDocument>? passages,
        VectorIndexSnapshot? vectorSnapshot = null,
        long cachedVectorVersion = 0,
        long currentStoreVersion = 0)
    {
        var server = new McpServer(
            documents,
            tokenizer,
            analyzerName,
            model,
            topK,
            requestLog,
            testBoost,
            passages,
            new Bm25PlusScorer(),
            deferDenseIndexing: vectorSnapshot is not null && cachedVectorVersion >= currentStoreVersion);

        if (vectorSnapshot is not null && cachedVectorVersion >= currentStoreVersion)
        {
            try
            {
                server.ImportVectorSnapshot(vectorSnapshot);

                if (model is not null
                    && (server.ExportVectorSnapshot()?.Entries.Count ?? 0) < documents.Count)
                    server.IndexDenseCorpus();
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
            {
                // A different embedding model or preprocessing: embed the corpus instead.
                Console.Error.WriteLine($"lexisharp mcp: vector cache ignored ({exception.Message})");
                server.IndexDenseCorpus();
            }
        }
        string lane = model is null
            ? $"workspace lexical BM25+ (test boost {testBoost.ToString("0.##", CultureInfo.InvariantCulture)})"
            : $"semantic model {model.Name} ({model.EmbeddingSignature![..12]})";
        Console.Error.WriteLine(
            $"lexisharp mcp: {documents.Count} document(s), analyzer {analyzerName}, {lane}");
        return server;
    }

    private static int RunMcp(string[] args)
    {
        string? target = null;
        string? modelDir = null;
        string? analyzer = null;
        string? logPath = null;
        int topK = 10;
        double testBoost = WorkspaceDefaultTestBoost;
        var excludes = new List<string>();
        bool noDefaultExcludes = false;
        bool includeDocuments = false;
        bool watch = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--watch":
                    watch = true;
                    break;
                case "--model" when i + 1 < args.Length:
                    modelDir = args[++i];
                    break;
                case "--analyzer" when i + 1 < args.Length:
                    analyzer = args[++i];
                    break;
                case "--top-k" when i + 1 < args.Length:
                    topK = ParsePositive(args[++i], "--top-k");
                    break;
                case "--exclude" when i + 1 < args.Length:
                    excludes.Add(args[++i]);
                    break;
                case "--no-default-excludes":
                    noDefaultExcludes = true;
                    break;
                case "--documents":
                    includeDocuments = true;
                    break;
                case "--log" when i + 1 < args.Length:
                    logPath = args[++i];
                    break;
                case "--test-boost" when i + 1 < args.Length:
                    testBoost = ParseBoost(args[++i]);
                    break;
                case "--help":
                case "-h":
                    Console.WriteLine(McpUsage);
                    return 0;
                default:
                    if (target is null)
                        target = args[i];
                    else
                    {
                        Console.Error.WriteLine($"Unknown argument: {args[i]}");
                        Console.Error.WriteLine(McpUsage);
                        return 2;
                    }
                    break;
            }
        }

        target ??= ".";
        LexiSharp.PathSafety.ThrowIfUnsafe(target, nameof(target));

        if (logPath is not null)
            LexiSharp.PathSafety.ThrowIfUnsafe(logPath, nameof(logPath));

        if (topK > 100)
        {
            Console.Error.WriteLine("--top-k must be between 1 and 100.");
            return 2;
        }

        string analyzerName = analyzer ?? "default";

        try
        {
            LexiSharp.StaticEmbeddings.StaticEmbeddingModel? model = null;

            if (modelDir is not null)
            {
                LexiSharp.PathSafety.ThrowIfUnsafe(modelDir, nameof(modelDir));
                model = new LexiSharp.StaticEmbeddings.StaticEmbeddingModel(modelDir);
            }

            using StreamWriter? requestLog = logPath is null
                ? null
                : new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    AutoFlush = true,
                };

            bool preExistingStore = SegmentCommands.TryResolveStore(target, out string resolvedStore);
            bool autoStore = false;
            string storeDirForCache = preExistingStore
                ? resolvedStore
                : Path.Combine(Path.GetFullPath(target), SegmentCommands.NestedStoreDirectory);
            string? vectorCachePath = model is null || !watch
                ? null
                : Path.Combine(storeDirForCache, "embeddings.bin");
            long cachedVectorVersion = 0;
            VectorIndexSnapshot? vectorSnapshot = vectorCachePath is null
                ? null
                : VectorSnapshotFile.TryLoad(vectorCachePath, out cachedVectorVersion);
            long currentStoreVersion = vectorCachePath is null
                ? 0
                : SegmentCommands.CurrentDeltaVersion(storeDirForCache);
            Action? saveVectors = null;

            // Builds the initial server; later changes are applied incrementally to it.
            McpServer? BuildServer()
            {
                if (SegmentCommands.TryReadStore(target, out Tokenizer storeTokenizer, out string storeAnalyzer, out IReadOnlyList<SearchDocument> storeDocuments))
                {
                    if (!autoStore)
                    {
                        if (analyzer is not null)
                        {
                            Console.Error.WriteLine(
                                "--analyzer is not accepted when the target holds a store: the store records the "
                                + "analyzer it was built with.");
                            return null;
                        }

                        if (includeDocuments)
                        {
                            Console.Error.WriteLine(
                                "--documents is not accepted when the target holds a store: rebuild the store with "
                                + "'lexisharp segment build --documents'.");
                            return null;
                        }
                    }

                    IReadOnlyList<SearchDocument>? storePassages;
                    IReadOnlyList<SearchDocument> storeFiles;

                    if (storeDocuments.Any(IsChunkDocument))
                    {
                        storePassages = storeDocuments;
                        storeFiles = CollapseChunksToFiles(storeDocuments);
                    }
                    else
                    {
                        storePassages = null;
                        storeFiles = storeDocuments;
                    }

                    return CreateServer(
                        storeFiles,
                        storeTokenizer,
                        storeAnalyzer,
                        model,
                        topK,
                        requestLog,
                        testBoost,
                        storePassages,
                        vectorSnapshot,
                        cachedVectorVersion,
                        currentStoreVersion);
                }

                Tokenizer tokenizer = ResolveTokenizer(analyzerName);
                (IReadOnlyList<SearchDocument> documents, IReadOnlyList<SearchDocument>? passages) =
                    LoadWorkspaceCorpusDual(target, excludes, !noDefaultExcludes, includeDocuments);

                return CreateServer(
                    documents,
                    tokenizer,
                    analyzerName,
                    model,
                    topK,
                    requestLog,
                    testBoost,
                    passages,
                    vectorSnapshot,
                    cachedVectorVersion,
                    currentStoreVersion);
            }

            if (watch && !preExistingStore)
            {
                // A watched folder keeps a persistent segment store in its .lexisharp directory
                // so later changes are diffed against stored document texts rather than rebuilt.
                autoStore = true;
                SegmentCommands.Build(
                    target,
                    Path.Combine(Path.GetFullPath(target), SegmentCommands.NestedStoreDirectory),
                    analyzerName,
                    workspace: true,
                    includeDocuments,
                    excludes,
                    !noDefaultExcludes,
                    Console.Error,
                    Path.Combine(Path.GetFullPath(target), SegmentCommands.NestedStoreDirectory, "files.json"),
                    skipIfExists: true);
            }

            McpServer current = BuildServer() ?? throw new ArgumentException("Invalid MCP options.");

            if (vectorCachePath is not null)
            {
                saveVectors = () =>
                {
                    try
                    {
                        VectorIndexSnapshot? snapshot = current.ExportVectorSnapshot();

                        if (snapshot is not null)
                            VectorSnapshotFile.Save(
                                vectorCachePath,
                                snapshot,
                                SegmentCommands.CurrentDeltaVersion(storeDirForCache));
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        Console.Error.WriteLine($"lexisharp mcp: vector cache save failed: {exception.Message}");
                    }
                };
            }

            if (watch)
            {
                string watchPath = preExistingStore ? resolvedStore : Path.GetFullPath(target);
                McpCorpusReloader reloader = preExistingStore
                    ? McpCorpusReloader.ForStore(resolvedStore, current, saveVectors)
                    : McpCorpusReloader.ForDirectory(
                        Path.GetFullPath(target),
                        storeDirForCache,
                        current,
                        excludes,
                        !noDefaultExcludes,
                        includeDocuments,
                        saveVectors);

                using (reloader)
                {
                    Console.Error.WriteLine(
                        $"lexisharp mcp: watching {watchPath} for changes");
                    current.Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
                }
            }
            else
            {
                current.Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
            }

            return 0;
        }
        catch (Exception exception) when (
            exception is IOException
                or InvalidDataException
                or ArgumentException
                or UnauthorizedAccessException
                or NotSupportedException
                or JsonException)
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            return exception is ArgumentException ? 2 : 1;
        }
    }

    private static Tokenizer ResolveTokenizer(string analyzerName) => analyzerName switch
    {
        "default" => Tokenizer.Default,
        "english" => new Tokenizer(new TokenizerOptions
        {
            Stemmer = new PorterStemmer(),
            RemoveStopWords = true,
            StopWords = StopWords.EnglishFunction,
            KeepSingleCharTerms = true,
        }),
        _ => throw new ArgumentException($"Unknown analyzer '{analyzerName}'. Expected 'default' or 'english'."),
    };

    private static int Run(
        string corpusDir,
        string queriesPath,
        string qrelsPath,
        int topK,
        int? limit,
        string[] configNames,
        string? jsonPath,
        TuningMetric tuningMetric,
        bool tieDetail,
        string? modelDir = null,
        string? runPath = null,
        bool workspace = false,
        IReadOnlyCollection<string>? excludedDirectories = null,
        bool useDefaultExcludes = true,
        string? onnxModelDir = null,
        string? crossEncoderDir = null,
        int onnxSeq = 256,
        int rerankCandidates = 100,
        bool chunked = false,
        double testBoost = 1.0)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };

        var configs = ResolveConfigs(
            configNames, tuningMetric, modelDir, onnxModelDir, crossEncoderDir, onnxSeq, rerankCandidates, chunked, testBoost);

        if (runPath is not null && configs.Count != 1)
        {
            throw new ArgumentException(
                $"--run writes one configuration's TREC run, but --configs selected {configs.Count}. "
                + "Name exactly one configuration, e.g. --configs bm25.");
        }

        var documents = LoadEvaluationCorpus(corpusDir, workspace, excludedDirectories, useDefaultExcludes, chunked);
        var queries = LoadQueries(queriesPath, qrelsPath, limit);

        Console.WriteLine("LexiSharp benchmark");
        Console.WriteLine($"Corpus:       {corpusDir}");
        Console.WriteLine($"Documents:    {documents.Count}");
        Console.WriteLine($"Queries:      {queries.Count} ({queries.Count(q => q.RelevantDocumentIds.Count > 0)} judged)");
        Console.WriteLine($"Top-k:        {topK}");
        if (configNames.Any(name => name.EndsWith("-tuned", StringComparison.Ordinal)))
        {
            Console.WriteLine($"Tuned on:     {tuningMetric} (in-sample, over the same queries — an upper bound)");
        }
        Console.WriteLine();

        var results = CorpusBenchmark.Run(documents, queries, configs, new BenchmarkOptions { TopK = topK }, cts.Token);

        PrintTable(results, topK, tieDetail);

        if (runPath is not null)
        {
            WriteRun(runPath, results[0], topK);
            Console.WriteLine();
            Console.WriteLine($"Run file written to {runPath}");
        }

        if (jsonPath is not null)
        {
            WriteJson(jsonPath, corpusDir, documents.Count, queries, topK, results);
            Console.WriteLine();
            Console.WriteLine($"Results written to {jsonPath}");
        }

        return 0;
    }

    private static void WriteRun(string path, BenchmarkConfigResult result, int topK)
    {
        // A TREC tag is one whitespace-delimited column: a configuration name with spaces
        // ("BM25 + proximity (damp, s=1)") would split the line and stop being a run file.
        string tag = new(result.Name.Where(character => !char.IsWhiteSpace(character)).ToArray());

        if (tag.Length == 0)
            tag = "LexiSharp";

        var entries = new List<TrecRunEntry>();

        foreach (var query in result.PerQuery)
        {
            for (int i = 0; i < query.RetrievedIds.Count; i++)
            {
                double score = query.RetrievedScores is not null && i < query.RetrievedScores.Count
                    ? query.RetrievedScores[i]
                    : 0;

                entries.Add(new TrecRunEntry(query.QueryId, query.RetrievedIds[i], i + 1, score, tag));
            }
        }

        new TrecRun(entries).Write(path);

        Console.WriteLine(
            $"Run: {result.Name} — {result.PerQuery.Count:N0} judged queries, " +
            $"{entries.Count:N0} lines, depth {topK}.");
    }

    // A workspace is a developer folder, not a judged IR corpus: it mixes documentation and source
    // code, and it carries build output under bin/obj/node_modules that must not be indexed.
    private static readonly string[] WorkspaceExtensions =
    {
        ".txt", ".cs", ".csproj", ".props", ".targets", ".sln", ".slnx",
        ".json", ".jsonc", ".yml", ".yaml", ".xml", ".sql",
        ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs",
        ".sh", ".ps1", ".py", ".css", ".html", ".razor", ".cshtml",
    };

    private static readonly string[] DefaultWorkspaceExcludedDirectories =
    {
        "bin", "obj", "node_modules", "TestResults", "BenchmarkDotNet.Artifacts", "__pycache__",
    };

    // Document formats owned by the text/markdown loaders are not extracted a second time.
    private static readonly string[] CliDocumentExtensions = DocumentLoader.DefaultExtensions
        .Where(extension => !WorkspaceExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
        .ToArray();

    private const int WorkspaceChunkBudget = 1200;

    // Workspace code profile measured on the 55-query dogfooding set: BM25+ and a 0.75 damping of
    // test files beat stock BM25 on the same corpus (+ test-boost 0.75 significant).
    private const double WorkspaceDefaultTestBoost = 0.75;

    internal static IReadOnlyList<SearchDocument> LoadCorpus(string corpusDir)
    {
        LexiSharp.PathSafety.ThrowIfUnsafe(corpusDir, nameof(corpusDir));

        var root = Path.GetFullPath(corpusDir);

        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Corpus directory not found: {root}");

        var documents = new List<SearchDocument>();

        // Promote the front-matter title to a text field: the reference corpus gives every document
        // one, and a field-weighted configuration is only measurable where fields actually exist.
        // Note this changes what the index holds, so the committed golden master is recorded against
        // a different index than before — hence a re-recorded baseline in the same change.
        documents.AddRange(MarkdownLoader
            .LoadDirectory(root, new MarkdownLoadOptions { TextFieldNames = ["title"] })
            .Select(document => document.ToSearchDocument()));
        documents.AddRange(TextFileLoader
            .ScanDirectory(root, new TextFileLoadOptions { Extensions = new[] { ".txt" } })
            .Select(document => document.ToSearchDocument()));

        if (documents.Count == 0)
            throw new ArgumentException($"No markdown or text documents found under {root}.", nameof(corpusDir));

        return documents;
    }

    /// <summary>
    /// Loads a developer workspace for `search`/`mcp`: markdown, plain text and common source
    /// files, skipping build/dependency directories, then chunks every document so the budgeted
    /// `context` tool can cite passages instead of skipping oversized files.
    /// </summary>
    private static IReadOnlyList<SearchDocument> LoadEvaluationCorpus(
        string corpusDir,
        bool workspace,
        IReadOnlyCollection<string>? excludedDirectories,
        bool useDefaultExcludes,
        bool chunked = false) =>
        workspace
            ? LoadWorkspaceCorpus(corpusDir, excludedDirectories, useDefaultExcludes, chunkDocuments: chunked)
            : LoadCorpus(corpusDir);

    internal static IReadOnlyList<SearchDocument> LoadWorkspaceCorpus(
        string corpusDir,
        IReadOnlyCollection<string>? extraExcludedDirectories = null,
        bool useDefaultExcludes = true,
        bool chunkDocuments = true,
        bool includeDocuments = false,
        Func<string, bool>? includeFile = null)
    {
        (IReadOnlyList<LoadedDocument> markdown, IReadOnlyList<LoadedDocument> code, IReadOnlyList<SearchDocument> documentChunks) =
            LoadWorkspaceSources(corpusDir, extraExcludedDirectories, useDefaultExcludes, includeDocuments, includeFile);
        IReadOnlyList<SearchDocument> documents = WithDocumentMetadata(documentChunks);

        if (chunkDocuments)
        {
            if (documents.Count == 0)
                return BuildWorkspaceChunks(markdown, code);

            var chunks = new List<SearchDocument>(BuildWorkspaceChunks(markdown, code));
            chunks.AddRange(documents);
            return chunks;
        }

        IReadOnlyList<SearchDocument> files = BuildWorkspaceFiles(markdown, code);

        if (documents.Count == 0)
            return files;

        var allFiles = new List<SearchDocument>(files);
        allFiles.AddRange(CollapseChunksToFiles(documents));
        return allFiles;
    }

    /// <summary>
    /// Loads the workspace once and returns both file-level documents (for ranking) and chunk
    /// documents (for cited context/passages), sharing one filesystem scan.
    /// </summary>
    internal static (IReadOnlyList<SearchDocument> Files, IReadOnlyList<SearchDocument> Passages) LoadWorkspaceCorpusDual(
        string corpusDir,
        IReadOnlyCollection<string>? extraExcludedDirectories = null,
        bool useDefaultExcludes = true,
        bool includeDocuments = false)
    {
        (IReadOnlyList<LoadedDocument> markdown, IReadOnlyList<LoadedDocument> code, IReadOnlyList<SearchDocument> documentChunks) =
            LoadWorkspaceSources(corpusDir, extraExcludedDirectories, useDefaultExcludes, includeDocuments);
        IReadOnlyList<SearchDocument> documents = WithDocumentMetadata(documentChunks);
        IReadOnlyList<SearchDocument> files = BuildWorkspaceFiles(markdown, code);
        IReadOnlyList<SearchDocument> passages = BuildWorkspaceChunks(markdown, code);

        if (documents.Count == 0)
            return (files, passages);

        var allFiles = new List<SearchDocument>(files);
        allFiles.AddRange(CollapseChunksToFiles(documents));
        var allPassages = new List<SearchDocument>(passages);
        allPassages.AddRange(documents);

        return (allFiles, allPassages);
    }

    /// <summary>
    /// File mtime, length and optional content hash. The hash is only computed during a periodic
    /// full verification, to catch same-length writes inside one filesystem timestamp tick.
    /// </summary>
    internal sealed record FileSignature
    {
        public long Ticks { get; init; }
        public long Length { get; init; }
        public string? Hash { get; init; }
    }

    /// <summary>Result of comparing current file signatures with the last incremental sync.</summary>
    internal sealed record FileScanDelta(
        HashSet<string> ChangedPaths,
        HashSet<string> ChangedRelativeIds,
        HashSet<string> RemovedRelativeIds,
        Dictionary<string, FileSignature> Current);

    /// <summary>
    /// Compares file signatures against the last incremental sync without reading any file bytes,
    /// returning the paths whose contents must be reloaded and the relative ids that disappeared.
    /// </summary>
    internal static FileScanDelta ResolveChangedFiles(
        string corpusDir,
        IReadOnlyCollection<string> excludedDirectories,
        bool useDefaultExcludes,
        bool includeDocuments,
        IReadOnlyDictionary<string, FileSignature> cached,
        bool verifyHashes = false)
    {
        string root = Path.GetFullPath(corpusDir);
        var excluded = new List<string>();

        if (useDefaultExcludes)
            excluded.AddRange(DefaultWorkspaceExcludedDirectories);

        excluded.AddRange(excludedDirectories);

        IReadOnlyList<string> patterns = LoadWorkspaceIgnorePatterns(root);
        var extensions = new List<string>(new MarkdownLoadOptions().Extensions);
        extensions.AddRange(WorkspaceExtensions);

        if (includeDocuments)
            extensions.AddRange(CliDocumentExtensions);

        var changedPaths = new HashSet<string>(StringComparer.Ordinal);
        var changedRelativeIds = new HashSet<string>(StringComparer.Ordinal);
        var current = new Dictionary<string, FileSignature>(StringComparer.Ordinal);

        foreach (string file in FileSystemScan.Enumerate(root, extensions, recursive: true, excluded, patterns))
        {
            string relative = FileSystemScan.RelativeId(root, file);
            var info = new FileInfo(file);
            cached.TryGetValue(relative, out FileSignature? cachedSignature);
            var signature = new FileSignature
            {
                Ticks = info.LastWriteTimeUtc.Ticks,
                Length = info.Length,
                Hash = verifyHashes
                    ? ComputeFileHash(file)
                    : cachedSignature?.Hash,
            };
            current[relative] = signature;

            bool changed = cachedSignature is null
                || cachedSignature.Ticks != signature.Ticks
                || cachedSignature.Length != signature.Length
                || (verifyHashes && cachedSignature.Hash is not null
                    && !string.Equals(cachedSignature.Hash, signature.Hash, StringComparison.Ordinal));

            if (changed)
            {
                changedPaths.Add(file);
                changedRelativeIds.Add(relative);
            }
        }

        var removed = new HashSet<string>(StringComparer.Ordinal);

        foreach (string relative in cached.Keys)
            if (!current.ContainsKey(relative))
                removed.Add(relative);

        return new FileScanDelta(changedPaths, changedRelativeIds, removed, current);
    }

    /// <summary>Fast FNV-1a 64-bit content fingerprint over a file's bytes.</summary>
    private static string ComputeFileHash(string path)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offsetBasis;
        var buffer = new byte[8192];

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int read;

        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (int i = 0; i < read; i++)
            {
                hash ^= buffer[i];
                hash *= prime;
            }
        }

        return hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static (IReadOnlyList<LoadedDocument> Markdown, IReadOnlyList<LoadedDocument> Code, IReadOnlyList<SearchDocument> DocumentChunks) LoadWorkspaceSources(
        string corpusDir,
        IReadOnlyCollection<string>? extraExcludedDirectories,
        bool useDefaultExcludes,
        bool includeDocuments,
        Func<string, bool>? includeFile = null)
    {
        LexiSharp.PathSafety.ThrowIfUnsafe(corpusDir, nameof(corpusDir));

        var root = Path.GetFullPath(corpusDir);

        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Corpus directory not found: {root}");

        var excluded = new List<string>();

        if (useDefaultExcludes)
            excluded.AddRange(DefaultWorkspaceExcludedDirectories);

        if (extraExcludedDirectories is not null)
            excluded.AddRange(extraExcludedDirectories);

        IReadOnlyList<string> patterns = LoadWorkspaceIgnorePatterns(root);

        IReadOnlyList<LoadedDocument> markdown = MarkdownLoader.LoadDirectory(
            root,
            new MarkdownLoadOptions
            {
                TextFieldNames = ["title"],
                ExcludedDirectories = excluded,
                ExcludedPatterns = patterns,
                IncludeFile = includeFile,
            });
        IReadOnlyList<LoadedDocument> code = TextFileLoader.ScanDirectory(
            root,
            new TextFileLoadOptions
            {
                Extensions = WorkspaceExtensions,
                ExcludedDirectories = excluded,
                ExcludedPatterns = patterns,
                IncludeFile = includeFile,
            });
        IReadOnlyList<SearchDocument> documentChunks = includeDocuments
            ? LoadDocumentChunks(root, excluded, patterns, includeFile)
            : Array.Empty<SearchDocument>();

        if (markdown.Count == 0 && code.Count == 0 && documentChunks.Count == 0)
        {
            string kinds = includeDocuments ? "markdown, text, source or document" : "markdown, text or source";
            throw new ArgumentException($"No {kinds} documents found under {root}.", nameof(corpusDir));
        }

        return (markdown, code, documentChunks);
    }

    private static IReadOnlyList<SearchDocument> LoadDocumentChunks(
        string root,
        IReadOnlyCollection<string> excludedDirectories,
        IReadOnlyCollection<string> excludedPatterns,
        Func<string, bool>? includeFile = null)
    {
        DocumentLoadResult result = DocumentLoader.LoadDirectory(
            root,
            new DocumentLoadOptions
            {
                Extensions = CliDocumentExtensions,
                ExcludedDirectories = excludedDirectories,
                ExcludedPatterns = excludedPatterns,
                IncludeFile = includeFile,
            });

        foreach (DocumentReadFailure failure in result.Failures)
            Console.Error.WriteLine($"lexisharp: skipped {failure.Path}: {failure.Message}");

        return result.Documents;
    }

    private static IReadOnlyList<SearchDocument> WithDocumentMetadata(IReadOnlyList<SearchDocument> documents)
    {
        if (documents.Count == 0)
            return documents;

        var result = new List<SearchDocument>(documents.Count);

        foreach (SearchDocument document in documents)
        {
            string path = document.Fields is { } sourceFields && sourceFields.TryGetValue("path", out string? value)
                ? value
                : document.Id.Split('#')[0];
            var fields = document.Fields is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(document.Fields, StringComparer.Ordinal);

            fields["path"] = path;
            fields["language"] = WorkspaceLanguage(path);
            fields["is_test"] = WorkspaceIsTestPath(path) ? "true" : "false";
            result.Add(document with { Fields = fields });
        }

        return result;
    }

    private static IReadOnlyList<SearchDocument> BuildWorkspaceFiles(
        IReadOnlyList<LoadedDocument> markdown,
        IReadOnlyList<LoadedDocument> code)
    {
        var files = new List<SearchDocument>(markdown.Count + code.Count);

        foreach (LoadedDocument document in markdown)
            files.AddRange(WithWorkspaceMetadata(document, [document.ToSearchDocument()]));

        foreach (LoadedDocument document in code)
            files.AddRange(WithWorkspaceMetadata(document, [document.ToSearchDocument()]));

        return files;
    }

    private static IReadOnlyList<SearchDocument> BuildWorkspaceChunks(
        IReadOnlyList<LoadedDocument> markdown,
        IReadOnlyList<LoadedDocument> code)
    {
        var markdownChunker = new MarkdownTextChunker(new SentenceTextChunker(budget: WorkspaceChunkBudget));
        var codeChunker = new CodeTextChunker(budget: WorkspaceChunkBudget);
        var documents = new List<SearchDocument>();

        foreach (LoadedDocument document in markdown)
            documents.AddRange(WithWorkspaceMetadata(document, DocumentChunking.ToSearchDocuments(document, markdownChunker)));

        foreach (LoadedDocument document in code)
            documents.AddRange(WithWorkspaceMetadata(document, DocumentChunking.ToSearchDocuments(document, codeChunker)));

        return documents;
    }

    /// <summary>
    /// Stamps workspace metadata on each chunk/document: <c>path</c>, <c>language</c>,
    /// <c>is_test</c>, <c>line_start</c> and <c>line_end</c> (1-based source lines), on top of the
    /// chunk provenance fields. These are ordinary filterable/facetable fields.
    /// </summary>
    private static IReadOnlyList<SearchDocument> WithWorkspaceMetadata(
        LoadedDocument source,
        IReadOnlyList<SearchDocument> documents)
    {
        string language = WorkspaceLanguage(source.Id);
        string isTest = WorkspaceIsTestPath(source.Id) ? "true" : "false";
        var result = new List<SearchDocument>(documents.Count);

        foreach (SearchDocument document in documents)
        {
            var fields = document.Fields is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(document.Fields, StringComparer.Ordinal);

            fields["path"] = source.Id;
            fields["language"] = language;
            fields["is_test"] = isTest;

            int start = 0;
            int length = source.Text.Length;

            if (fields.TryGetValue(TextChunk.ChunkStartField, out string? startText)
                && fields.TryGetValue(TextChunk.ChunkLengthField, out string? lengthText)
                && int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedStart)
                && int.TryParse(lengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLength)
                && parsedStart >= 0)
            {
                start = Math.Min(parsedStart, source.Text.Length);
                length = Math.Max(0, parsedLength);
            }

            int lastOffset = length > 0
                ? Math.Min(source.Text.Length - 1, start + length - 1)
                : start;
            fields["line_start"] = LineNumberAt(source.Text, start).ToString(CultureInfo.InvariantCulture);
            fields["line_end"] = LineNumberAt(source.Text, lastOffset).ToString(CultureInfo.InvariantCulture);

            result.Add(document with { Fields = fields });
        }

        return result;
    }

    private static int LineNumberAt(string text, int offset)
    {
        if (offset <= 0)
            return 1;

        offset = Math.Min(offset, text.Length);
        int line = 1;

        for (int i = 0; i < offset; i++)
        {
            if (text[i] == '\n')
                line++;
        }

        return line;
    }

    private static string WorkspaceLanguage(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();

        return extension switch
        {
            ".cs" => "csharp",
            ".csproj" or ".props" or ".targets" or ".sln" or ".slnx" or ".xml" => "xml",
            ".json" or ".jsonc" => "json",
            ".yml" or ".yaml" => "yaml",
            ".ts" or ".tsx" => "typescript",
            ".js" or ".jsx" or ".mjs" or ".cjs" => "javascript",
            ".py" => "python",
            ".md" or ".markdown" or ".mdx" => "markdown",
            ".txt" => "text",
            ".sh" => "shell",
            ".ps1" => "powershell",
            ".sql" => "sql",
            ".html" => "html",
            ".css" => "css",
            ".razor" or ".cshtml" => "razor",
            ".toml" => "toml",
            _ => extension.TrimStart('.') is { Length: > 0 } name ? name : "text",
        };
    }

    private static bool WorkspaceIsTestPath(string path)
    {
        string normalized = path.Replace('\\', '/').ToLowerInvariant();

        foreach (string segment in normalized.Split('/'))
        {
            if (segment is "test" or "tests" or "__tests__" or "spec" or "specs" or "testdata"
                || segment.EndsWith(".tests", StringComparison.Ordinal))
                return true;
        }

        string fileName = Path.GetFileName(normalized);

        return fileName.EndsWith("test.cs", StringComparison.Ordinal)
            || fileName.EndsWith("tests.cs", StringComparison.Ordinal)
            || fileName.EndsWith(".test.ts", StringComparison.Ordinal)
            || fileName.EndsWith(".spec.ts", StringComparison.Ordinal)
            || fileName.EndsWith(".test.js", StringComparison.Ordinal)
            || fileName.EndsWith(".spec.js", StringComparison.Ordinal)
            || fileName.StartsWith("test_", StringComparison.Ordinal)
            || fileName.EndsWith("_test.py", StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads the workspace's root <c>.gitignore</c> and <c>.git/info/exclude</c> as gitignore-style
    /// patterns. Nested <c>.gitignore</c> files are not read yet; the root files cover the common
    /// build-output and local-file exclusions.
    /// </summary>
    internal static bool IsChunkDocument(SearchDocument document) =>
        document.Fields is { } fields && fields.ContainsKey(TextChunk.ChunkIndexField);

    /// <summary>
    /// Reconstructs file-level documents from a chunked store's passages (used when `mcp` serves a
    /// workspace store): orders chunks by source offset, concatenates their verbatim text and keeps
    /// the shared path/language/is_test metadata.
    /// </summary>
    internal static IReadOnlyList<SearchDocument> CollapseChunksToFiles(IReadOnlyList<SearchDocument> chunks)
    {
        var files = new List<SearchDocument>();
        var groups = new Dictionary<string, List<SearchDocument>>(StringComparer.Ordinal);

        foreach (SearchDocument chunk in chunks)
        {
            string source = chunk.Fields is { } fields
                && fields.TryGetValue(TextChunk.SourceField, out string? value)
                && !string.IsNullOrEmpty(value)
                ? value
                : chunk.Id.Split('#')[0];

            if (!groups.TryGetValue(source, out List<SearchDocument>? list))
            {
                list = new List<SearchDocument>();
                groups[source] = list;
            }

            list.Add(chunk);
        }

        foreach ((string source, List<SearchDocument> sourceChunks) in groups)
            files.Add(CollapseChunkGroup(source, sourceChunks));

        return files;
    }

    /// <summary>Reconstructs one file-level document from the chunks of a single source, ordered by offset.</summary>
    internal static SearchDocument CollapseChunkGroup(string source, List<SearchDocument> sourceChunks)
    {
        sourceChunks.Sort((left, right) =>
        {
            int leftStart = ChunkStart(left);
            int rightStart = ChunkStart(right);
            int byStart = leftStart.CompareTo(rightStart);
            return byStart != 0 ? byStart : string.CompareOrdinal(left.Id, right.Id);
        });

        var text = new StringBuilder();
        foreach (SearchDocument chunk in sourceChunks)
            text.Append(chunk.Text);

        IReadOnlyDictionary<string, string>? sourceFields = sourceChunks[0].Fields;
        var fields = sourceFields is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(sourceFields, StringComparer.Ordinal);
        fields.Remove(TextChunk.ChunkIndexField);
        fields.Remove(TextChunk.ChunkStartField);
        fields.Remove(TextChunk.ChunkLengthField);
        fields.Remove("page");
        fields.Remove("sheet");
        fields.Remove("range");
        fields.Remove("slide");
        fields.Remove("heading");
        fields["path"] = source;
        fields["line_start"] = "1";
        fields["line_end"] = LineNumberAt(text.ToString(), Math.Max(0, text.Length - 1)).ToString(CultureInfo.InvariantCulture);

        return new SearchDocument(source, text.ToString(), fields, sourceChunks[0].Category, sourceChunks[0].TextFields);
    }

    private static int ChunkStart(SearchDocument chunk)
    {
        if (chunk.Fields is { } fields
            && fields.TryGetValue(TextChunk.ChunkStartField, out string? startText)
            && int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int start)
            && start >= 0)
            return start;

        return int.MaxValue;
    }

    private static IReadOnlyList<string> LoadWorkspaceIgnorePatterns(string root)
    {
        var patterns = new List<string>();

        foreach (string path in new[]
                 {
                     Path.Combine(root, ".gitignore"),
                     Path.Combine(root, ".git", "info", "exclude"),
                 })
        {
            if (File.Exists(path))
                patterns.AddRange(File.ReadLines(path));
        }

        return patterns;
    }

    private static IReadOnlyList<BenchmarkQuery> LoadQueries(string queriesPath, string qrelsPath, int? limit)
    {
        var rawQueries = ReadQueries(queriesPath);
        var qrels = ReadQrels(qrelsPath);

        var queries = rawQueries
            .Select(item => qrels.TryGetValue(item.Id, out var judged)
                // Zero-grade judgments are explicit non-relevance, not relevant documents. Keep
                // only positive gains for both the graded and binary metric views.
                ? new BenchmarkQuery(item.Id, item.Text, judged
                    .Where(pair => pair.Value > 0)
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal))
                : new BenchmarkQuery(item.Id, item.Text, Array.Empty<string>()))
            .ToList();

        if (queries.Count == 0)
            throw new ArgumentException($"No queries found in {queriesPath}.", nameof(queriesPath));

        if (limit is not null && limit < queries.Count)
            queries = queries.GetRange(0, limit.Value);

        return queries;
    }

    private static IReadOnlyList<(string Id, string Text)> ReadQueries(string path)
    {
        LexiSharp.PathSafety.ThrowIfUnsafe(path, nameof(path));

        string? firstLine = File.ReadLines(path).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));

        if (firstLine is not null && firstLine.AsSpan().TrimStart().StartsWith('{'))
            return ReadQueriesJson(path);

        return File.ReadLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith('#'))
            .Select(line => line.Split('\t', 2) is [string id, string text] && string.IsNullOrWhiteSpace(id) is false
                ? (id, text)
                : throw new FormatException($"Expected 'id\\ttext' but got: {line}"))
            .ToList();
    }

    private static IReadOnlyList<(string Id, string Text)> ReadQueriesJson(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));

        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new FormatException($"Query file {path} must be a JSON object of id -> query text.");

        var queries = new List<(string Id, string Text)>();

        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new FormatException($"Query {property.Name} must map to a string.");

            queries.Add((property.Name, property.Value.GetString()!));
        }

        return queries;
    }

    private static Dictionary<string, IReadOnlyDictionary<string, double>> ReadQrels(string path)
    {
        LexiSharp.PathSafety.ThrowIfUnsafe(path, nameof(path));

        var qrels = new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);

        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;

            (string queryId, string documentId, double grade) = ParseQrelLine(line);

            if (!qrels.TryGetValue(queryId, out var byDocument))
            {
                byDocument = new Dictionary<string, double>(StringComparer.Ordinal);
                qrels[queryId] = byDocument;
            }

            byDocument[documentId] = Math.Max(byDocument.GetValueOrDefault(documentId), grade);
        }

        return qrels.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyDictionary<string, double>)pair.Value,
            StringComparer.Ordinal);
    }

    /// <summary>
    /// Reads one line of either the CLI's TSV qrels format (<c>qid&lt;TAB&gt;docid[&lt;TAB&gt;grade]</c>)
    /// or the standard four-column TREC qrels format (<c>qid iteration docid grade</c>, whitespace
    /// separated). The iteration column is bookkeeping and ignored, as in <c>trec_eval</c>; a negative
    /// judgment (TREC-COVID ships a few <c>-1</c> rows) is non-relevant, not an error.
    /// </summary>
    private static (string QueryId, string DocumentId, double Grade) ParseQrelLine(string line)
    {
        // Tabs win when present: a TSV docid may contain spaces, so splitting a TSV line on
        // whitespace would silently turn one column into several. Standard TREC qrels use spaces
        // (sometimes runs of them) and no tabs; four tab-separated columns are accepted too.
        bool tabSeparated = line.Contains('\t');
        string[] columns = tabSeparated
            ? line.Split('\t')
            : line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        if (tabSeparated && columns.Length is 2 or 3)
        {
            if (columns[0].Length == 0 || columns[1].Length == 0)
                throw new FormatException($"Expected 'qid\\tdocid[\\tgrade]' but got: {line}");

            // The grade column is optional: absent or unparsable means "relevant", the binary
            // convention every qrels file starts from. A parsed zero is an explicit non-relevant
            // judgment and must not fall back to the default grade of one.
            double grade = 1;

            if (columns.Length == 3
                && double.TryParse(columns[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            {
                grade = NormalizeGrade(parsed, columns[2]);
            }

            return (columns[0], columns[1], grade);
        }

        if (columns.Length == 4)
        {
            if (columns[0].Length == 0 || columns[2].Length == 0)
                throw new FormatException($"Expected 'qid iteration docid grade' but got: {line}");

            if (!double.TryParse(columns[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                throw new FormatException($"Qrel grade must be a finite number: {columns[3]}");

            return (columns[0], columns[2], NormalizeGrade(parsed, columns[3]));
        }

        if (!tabSeparated && columns.Length == 3)
        {
            double grade = double.TryParse(columns[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                ? NormalizeGrade(parsed, columns[2])
                : 1;

            return (columns[0], columns[1], grade);
        }

        if (!tabSeparated && columns.Length == 2)
            return (columns[0], columns[1], 1);

        throw new FormatException(
            $"Expected 'qid\\tdocid[\\tgrade]' or TREC 'qid iteration docid grade' but got: {line}");
    }

    private static double NormalizeGrade(double parsed, string text)
    {
        if (!double.IsFinite(parsed))
            throw new FormatException($"Qrel grade must be finite: {text}");

        // trec_eval treats a non-positive judgment as not relevant. TREC-COVID's qrels carry two
        // -1 rows; normalizing to zero keeps them explicit judgments without refusing the file.
        return parsed < 0 ? 0 : parsed;
    }

    private static IReadOnlyList<BenchmarkConfig> ResolveConfigs(
        string[] names,
        TuningMetric metric = TuningMetric.F1,
        string? modelDir = null,
        string? onnxModelDir = null,
        string? crossEncoderDir = null,
        int onnxSeq = 256,
        int rerankCandidates = 100,
        bool chunked = false,
        double testBoost = 1.0)
    {
        var configs = new List<BenchmarkConfig>(names.Length);

        StaticEmbeddingModel? staticModel = null;

        if (names.Any(name => name is "static" or "hybrid-static"))
        {
            if (modelDir is null)
                throw new ArgumentException("The 'static' and 'hybrid-static' configurations require --model <dir>.");

            staticModel = new StaticEmbeddingModel(modelDir);
        }

        OnnxTextEncoder? onnxEncoder = null;

        if (names.Any(name => name is "onnx-dense" or "hybrid-onnx" or "hybrid-onnx-rerank"))
        {
            if (onnxModelDir is null)
                throw new ArgumentException("The ONNX configurations require --onnx-model <dir>.");

            onnxEncoder = OnnxBenchmarkAdapters.CreateE5Encoder(onnxModelDir, onnxSeq);
        }

        IReranker? reranker = null;

        if (names.Any(name => name.EndsWith("-rerank", StringComparison.Ordinal)))
        {
            if (crossEncoderDir is null)
                throw new ArgumentException("The *-rerank configurations require --cross-encoder <dir>.");

            reranker = OnnxBenchmarkAdapters.CreateCrossEncoderReranker(crossEncoderDir);
        }

        foreach (string name in names)
        {
            configs.Add(name switch
            {
                "static" => BenchmarkConfig.Dense(staticModel!),
                "hybrid-static" => BenchmarkConfig.HybridDense(staticModel!),
                "onnx-dense" => BenchmarkConfig.Dense(onnxEncoder!, name: "Dense E5 ONNX"),
                "hybrid-onnx" => BenchmarkConfig.HybridDense(onnxEncoder!, name: "Hybrid BM25+E5 ONNX RRF"),
                "bm25-rerank" => new BenchmarkConfig("BM25 + cross-encoder rerank", (index, tokenizer, _, _) =>
                    new RerankedTextSearchEngine(
                        new RankedTextSearchEngine(index, new Bm25Scorer(), tokenizer),
                        reranker!,
                        rerankCandidates)),
                "bm25+-rerank" => new BenchmarkConfig("BM25+ + cross-encoder rerank", (index, tokenizer, _, _) =>
                    new RerankedTextSearchEngine(
                        new RankedTextSearchEngine(index, new Bm25PlusScorer(), tokenizer),
                        reranker!,
                        rerankCandidates)),
                "hybrid-onnx-rerank" => new BenchmarkConfig("Hybrid BM25+E5 ONNX RRF + rerank", (index, tokenizer, _, k) =>
                {
                    var bm25 = new RankedTextSearchEngine(index, new Bm25Scorer(), tokenizer);
                    var dense = new InMemoryVectorSearchEngine(onnxEncoder!);
                    dense.Index(index.Documents);
                    var hybrid = new HybridTextSearchEngine(
                        new ITextSearchEngine[] { bm25, dense },
                        new ReciprocalRankFusionMerger(),
                        minCandidatesPerEngine: Math.Max(50, k),
                        sourceNames: new[] { "bm25", "dense" });

                    return new RerankedTextSearchEngine(hybrid, reranker!, rerankCandidates);
                }),
                "bm25" => BenchmarkConfig.Bm25(),
                "bm25-tuned" => BenchmarkConfig.Bm25Tuned(metric: metric),
                "tfidf" => BenchmarkConfig.TfIdf(),
                "ql" => BenchmarkConfig.QueryLikelihood(),
                "hybrid" => BenchmarkConfig.HybridRrf(new Bm25Scorer(), new TfIdfScorer()),
                "bm25-semantic" => BenchmarkConfig.Bm25Semantic(),
                "bm25f" => BenchmarkConfig.Bm25F(),
                // A realistic title-over-body weighting, to see whether weighting moves the needle
                // on a corpus that actually has a title field.
                "bm25f-title" => BenchmarkConfig.Bm25F(new Dictionary<string, double> { ["title"] = 2.0 }),
                // Grid-searches k1, b and the title weight on the labeled queries. Fitted in-sample,
                // so it is an upper bound, not a fair baseline.
                "bm25f-tuned" => BenchmarkConfig.Bm25FTuned(metric: metric),
                // First stage unchanged, so the difference from bm25 is attributable to proximity
                // alone. Both shapes, because they are not interchangeable.
                "bm25-proximity" => BenchmarkConfig.Bm25Proximity(0.25),
                "bm25-proximity-full" => BenchmarkConfig.Bm25Proximity(1.0),
                "bm25-proximity-boost" => BenchmarkConfig.Bm25Proximity(1.0, ProximityMode.Boost),
                "bm25+" => BenchmarkConfig.Bm25Plus(),
                "bm25l" => BenchmarkConfig.Bm25L(),
                // Grid-searches delta on top of k1 and b, so the variant row and the bm25-tuned row
                // are fitted the same way. In-sample on both sides, which is what makes them
                // comparable — neither is a held-out number.
                "bm25+-tuned" => BenchmarkConfig.Bm25PlusTuned(metric: metric),
                "bm25l-tuned" => BenchmarkConfig.Bm25LTuned(metric: metric),
                _ => throw new ArgumentException($"Unknown configuration '{name}'. Valid: bm25, bm25-tuned, tfidf, ql, hybrid, bm25-semantic, bm25f, bm25f-title, bm25f-tuned, bm25-proximity, bm25-proximity-full, bm25-proximity-boost, bm25+, bm25+-tuned, bm25l, bm25l-tuned, static, hybrid-static, onnx-dense, hybrid-onnx, bm25-rerank, bm25+-rerank, hybrid-onnx-rerank.", nameof(names)),
            });
        }

        if (!chunked && testBoost == 1.0)
            return configs;

        return configs
            .Select(config => new BenchmarkConfig(config.Name, (index, tokenizer, queries, k) =>
            {
                ITextSearchEngine engine = config.Build(index, tokenizer, queries, k);

                if (testBoost != 1.0)
                {
                    engine = new BoostedTextSearchEngine(
                        engine,
                        result => WorkspaceBoost.Apply(result, testBoost),
                        maxCandidates: Math.Max(200, k * 4));
                }

                if (chunked)
                    engine = new SourceCollapsingSearchEngine(engine);

                return engine;
            }))
            .ToList();
    }

    private static void PrintTable(IReadOnlyList<BenchmarkConfigResult> results, int topK, bool tieDetail)
    {
        string header = $"{"Config",-22} {"nDCG@" + topK,10} {"MAP@" + topK,10} {"MRR@" + topK,10} {"R@" + topK,10} {"P@" + topK,10} {"F1@" + topK,10} {"ms/q",8}";

        Console.WriteLine(header);
        Console.WriteLine(new string('-', header.Length));

        foreach (var result in results)
        {
            var metrics = result.Metrics;
            // A scored TREC run carries no timing: zero is "not measured", not "free", so the cell
            // reads as a dash exactly as it does for a panel with no judged query.
            string judged = result.JudgedQueries == 0 || result.TotalMilliseconds == 0
                ? "—"
                : string.Format(CultureInfo.InvariantCulture, "{0,8:0.00}", result.MillisecondsPerQuery);
            Console.WriteLine(
                $"{result.Name,-22} " +
                $"{Format(metrics.NdcgAtK),-10} " +
                $"{Format(metrics.MapAtK),-10} " +
                $"{Format(metrics.MrrAtK),-10} " +
                $"{Format(metrics.RecallAtK),-10} " +
                $"{Format(metrics.PrecisionAtK),-10} " +
                $"{Format(metrics.F1AtK),-10} " +
                judged);
        }

        static string Format(double value) => value.ToString("0.0000", CultureInfo.InvariantCulture);

        // Below the table rather than in it: the nDCG above is one point on an interval, and the
        // width is what says whether that point was a measurement or a choice.
        if (results.Any(result => result.TieAware is not null))
        {
            Console.WriteLine();
            Console.WriteLine($"Tie-aware nDCG@{topK} — uniform tie-breaking (Ma & Cheng, RecSys 2026)");
            Console.WriteLine($"{"Config",-22} {"point",10} {"expected",10} {"width",8} {"worst",8} {"measured",10}  verdicts");

            foreach (var result in results)
            {
                if (result.TieAware is not { } tie)
                {
                    Console.WriteLine($"{result.Name,-22} {"—",10}");
                    continue;
                }

                string verdicts =
                    $"determined {tie.Determined}" +
                    $" · tied-in-page {tie.TiedWithinPage}" +
                    $" · tied-at-cut {tie.TiedAtCut}" +
                    $" · cut-unknown {tie.CutUnobserved}" +
                    $" · no-discrimination {tie.NoDiscrimination}";

                Console.WriteLine(
                    $"{result.Name,-22} " +
                    $"{Format(tie.MeanNdcgOverMeasured),-10} " +
                    $"{Format(tie.MeanExpectedNdcg),-10} " +
                    $"{Format(tie.MeanWidth),-8} " +
                    $"{Format(tie.MaxWidth),-8} " +
                    $"{tie.Measured + "/" + tie.Queries,-10}  {verdicts}");

                if (!tieDetail)
                    continue;

                foreach (var query in result.PerQuery)
                {
                    if (query.Discrimination is not { } profile
                        || profile.Verdict is DiscriminationVerdict.Determined
                            or DiscriminationVerdict.SingleResult
                            or DiscriminationVerdict.NoResults)
                    {
                        continue;
                    }

                    string value = query.TieAwareNdcg is { } metric
                        ? $"point {Format(query.Metrics.NdcgAtK)}  expected {Format(metric.Expected)}  [{Format(metric.Minimum)}..{Format(metric.Maximum)}]"
                        : "not computable: a tie reaches past the cut";

                    Console.WriteLine($"    {query.QueryId,-20} {profile.Verdict,-16} {value}");
                }
            }
        }
    }

    private static void WriteJson(
        string jsonPath,
        string corpusDir,
        int documentCount,
        IReadOnlyList<BenchmarkQuery> queries,
        int topK,
        IReadOnlyList<BenchmarkConfigResult> results)
    {
        var payload = new
        {
            corpus = corpusDir,
            documents = documentCount,
            queries = queries.Count,
            judgedQueries = queries.Count(query => query.RelevantDocumentIds.Count > 0),
            topK,
            configs = results.Select(result => new
            {
                result.Name,
                result.Metrics.NdcgAtK,
                result.Metrics.MapAtK,
                result.Metrics.MrrAtK,
                result.Metrics.RecallAtK,
                result.Metrics.PrecisionAtK,
                result.Metrics.F1AtK,
                result.TotalMilliseconds,
                result.MillisecondsPerQuery,
                result.JudgedQueries,
                tieAware = result.TieAware,
            }),
        };

        string json = JsonSerializer.Serialize(
            payload,
            new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        File.WriteAllText(jsonPath, json);
    }

    private static TuningMetric ParseMetric(string value) => value.ToLowerInvariant() switch
    {
        "precision" => TuningMetric.Precision,
        "recall" => TuningMetric.Recall,
        "f1" => TuningMetric.F1,
        "ndcg" => TuningMetric.Ndcg,
        _ => throw new ArgumentException($"--metric expects precision, recall, f1 or ndcg, got '{value}'."),
    };

    private static int ParsePositive(string value, string argument)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
            throw new ArgumentException($"{argument} expects a positive integer, got '{value}'.", argument);

        return parsed;
    }

    private static double ParseBoost(string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            || double.IsNaN(parsed)
            || double.IsInfinity(parsed)
            || parsed < 0)
            throw new ArgumentException($"--test-boost expects a non-negative finite number, got '{value}'.", nameof(value));

        return parsed;
    }
}