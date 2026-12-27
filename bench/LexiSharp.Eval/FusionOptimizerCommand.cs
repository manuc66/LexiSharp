using System.Diagnostics;
using System.Globalization;

using LexiSharp.Benchmarking;
using LexiSharp.Core;
using LexiSharp.Hybrid;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;

namespace LexiSharp.Eval;

/// <summary>
/// Tunes the whole fusion configuration — score normalizer, combiner and blend weight — on a
/// lexical + dense hybrid, with the weight fitted out of fold and compared with the default
/// weighted blend and RRF.
/// </summary>
/// <remarks>
/// <para>
/// This is the bench-side answer to OpenSearch's hybrid search optimizer (FOSDEM 2026): normalizer
/// × combiner × weight space enumerated against judgments. It adds no public surface: the
/// configuration families that are not in the library yet (geometric and harmonic means, z-score)
/// live here until a measurement says one of them should ship.
/// </para>
/// <para>
/// Every configuration fits only the dense-engine weight, by grid search on four of five folds;
/// the score on the held-out fold is what enters the table. The baseline
/// (<c>WeightedScoreResultMerger(MaxScoreNormalizer, 1, 1)</c>) and RRF have no fitted parameter
/// and are scored on every query. The bootstrap compares each configuration's out-of-fold per-query
/// nDCG@10 with the baseline's, with a Holm correction across the family.
/// </para>
/// </remarks>
internal static class FusionOptimizerCommand
{
    private const int Limit = 10;
    private const int CandidatePool = 50;
    private const string BaselineName = "baseline weighted max (1,1)";
    private const string RrfName = "RRF (k=60)";

    public static async Task<int> RunAsync(string[] args)
    {
        string dataBaseDir = Path.Combine(AppContext.BaseDirectory, "../../../data");
        string datasetName = "nfcorpus";
        int? limit = null;
        int folds = 5;
        int resamples = RetrievalBootstrap.DefaultResamples;
        double[]? weights = null;
        bool excludeQueryDocument = false;
        double gateAlpha = 0.05;
        double maxLatencyRatio = 1.10;
        string? gateJsonPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--data" when i + 1 < args.Length:
                    dataBaseDir = args[++i];
                    break;
                case "--dataset" when i + 1 < args.Length:
                    datasetName = args[++i];
                    break;
                case "--limit" when i + 1 < args.Length:
                    limit = ParsePositive(args[++i], "--limit");
                    break;
                case "--folds" when i + 1 < args.Length:
                    folds = ParsePositive(args[++i], "--folds");
                    break;
                case "--resamples" when i + 1 < args.Length:
                    resamples = ParsePositive(args[++i], "--resamples");
                    break;
                case "--weights" when i + 1 < args.Length:
                    weights = ParseWeights(args[++i]);
                    break;
                case "--exclude-query-doc":
                    excludeQueryDocument = true;
                    break;
                case "--gate-alpha" when i + 1 < args.Length:
                    gateAlpha = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--max-latency-ratio" when i + 1 < args.Length:
                    maxLatencyRatio = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--gate-json" when i + 1 < args.Length:
                    gateJsonPath = args[++i];
                    break;
                case "--help":
                case "-h":
                    Console.WriteLine(
                        "usage: fusion-optimize [--dataset nfcorpus|scifact|arguana|fiqa] [--data DIR]\n"
                        + "                       [--limit N] [--folds N] [--weights w1,w2,...]\n"
                        + "                       [--resamples N] [--exclude-query-doc]\n"
                        + "                       [--gate-alpha A] [--max-latency-ratio R] [--gate-json PATH]");
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown argument '{args[i]}'.");
                    return 2;
            }
        }

        if (folds < 2)
        {
            Console.Error.WriteLine("--folds must be at least 2.");
            return 2;
        }

        dataBaseDir = Path.GetFullPath(dataBaseDir);
        weights ??= FusionWeightTuner.DefaultWeightGrid;

        BeirCorpus corpus = await BeirLoader.LoadOrDownloadAsync(dataBaseDir, BeirDataset.Resolve(datasetName));
        (ITokenizer tokenizer, string analysis, _) = Program.BuildAnalysis("default", stem: false);
        IReadOnlyList<SearchDocument> documents = Evaluation.BuildDocuments(corpus);
        var index = new InMemoryTextIndex(tokenizer);
        index.Index(documents);

        DenseVectors? dense = await DenseEmbedder.TryBuildAsync(
            corpus,
            Path.Combine(dataBaseDir, datasetName),
            Path.Combine(dataBaseDir, "models"),
            256,
            CancellationToken.None);

        if (dense is null)
        {
            Console.Error.WriteLine("Dense embeddings are unavailable; fusion-optimize needs the lexical + dense pair.");
            return 1;
        }

        List<EvaluatedQuery> queries = Evaluation.BuildQueries(corpus, limit, excludeQueryDocument);

        if (queries.Count < folds)
        {
            Console.Error.WriteLine($"Only {queries.Count} judged queries; cannot make {folds} folds.");
            return 2;
        }

        ITextSearchEngine bm25 = new RankedTextSearchEngine(index, new Bm25Scorer(1.5, 0.75), tokenizer);
        ITextSearchEngine denseEngine = new DenseTextSearchEngine(corpus, dense);
        ITextSearchEngine[] engines = [bm25, denseEngine];

        var cases = new List<QueryCase>(queries.Count);
        var capture = Stopwatch.StartNew();

        foreach (EvaluatedQuery query in queries)
        {
            var perEngine = new IReadOnlyList<SearchResult>[engines.Length];

            for (int e = 0; e < engines.Length; e++)
            {
                perEngine[e] = engines[e].Search(
                    query.Query.Text,
                    new SearchOptions(
                        CandidatePool,
                        ExcludedDocumentIds: query.Excluded,
                        ParseQuerySyntax: false));
            }

            cases.Add(new QueryCase(
                query.Query.Id,
                query.Query.Text,
                query.Graded,
                [.. query.Graded.Keys],
                perEngine));
        }

        capture.Stop();

        IScoreNormalizer[] normalizers =
        [
            new MaxScoreNormalizer(),
            new MinMaxScoreNormalizer(),
            new SumScoreNormalizer(),
            new ZScoreNormalizer(),
        ];

        // Arithmetic works for every normalizer; geometric and harmonic need strictly positive
        // normalized scores, which z-score does not guarantee (values below the mean are negative).
        var configs = new List<FusionConfig>();

        foreach (IScoreNormalizer normalizer in normalizers)
        {
            configs.Add(new FusionConfig($"{normalizer.Name} / arithmetic", normalizer, Combiner.Arithmetic));
        }

        foreach (IScoreNormalizer normalizer in normalizers.Where(n => n is not ZScoreNormalizer))
        {
            configs.Add(new FusionConfig($"{normalizer.Name} / geometric", normalizer, Combiner.Geometric));
            configs.Add(new FusionConfig($"{normalizer.Name} / harmonic", normalizer, Combiner.Harmonic));
        }

        var normalized = PrecomputeNormalized(cases, normalizers);
        int[] foldOf = AssignFolds(cases, folds);
        Console.WriteLine(
            $"Fusion optimizer — {corpus.Name} ({documents.Count:N0} documents, {cases.Count:N0} judged queries, " +
            $"candidate pool {CandidatePool}, analysis {analysis}, nDCG@{Limit} exponential)");
        Console.WriteLine(
            $"Engines: BM25 (1.5, 0.75) + multilingual-e5-small dense; {folds}-fold CV by query id, " +
            $"dense weight fitted on {folds - 1} folds, scored on the held-out fold; capture {capture.Elapsed.TotalSeconds:0.0}s");
        Console.WriteLine($"Weight grid: {string.Join(", ", weights.Select(FormatWeight))} (BM25 weight fixed at 1)");
        Console.WriteLine();

        var results = new List<ConfigResult>();
        var overlapDistances = new Dictionary<string, double>(StringComparer.Ordinal);
        var fittedWeights = new Dictionary<string, string>(StringComparer.Ordinal);

        // Baseline and RRF go through the shipped mergers, so the reference rows are the library's
        // actual rankings rather than this command's reimplementation of them.
        var baselineMerger = new WeightedScoreResultMerger(new MaxScoreNormalizer(), 1.0, 1.0);
        var rrfMerger = new ReciprocalRankFusionMerger();
        QueryOutcome[] baselineOutcomes = ScoreWithMerger(cases, baselineMerger);
        QueryOutcome[] rrfOutcomes = ScoreWithMerger(cases, rrfMerger);
        string[][] baselinePages = baselineOutcomes.Select(outcome => outcome.Retrieved).ToArray();

        results.Add(ToConfigResult(BaselineName, baselineOutcomes));
        overlapDistances[BaselineName] = 0;
        fittedWeights[BaselineName] = "—";

        results.Add(ToConfigResult(RrfName, rrfOutcomes));
        overlapDistances[RrfName] = MeanJaccardDistance(
            baselinePages,
            rrfOutcomes.Select(o => o.Retrieved).ToArray(),
            MetricDepth.Cutoff);
        fittedWeights[RrfName] = "—";

        foreach (FusionConfig config in configs)
        {
            var outcomesByWeight = new QueryOutcome[weights.Length][];
            var pagesByWeight = new string[weights.Length][][];

            for (int w = 0; w < weights.Length; w++)
            {
                var outcomes = new QueryOutcome[cases.Count];
                var pages = new string[cases.Count][];

                for (int q = 0; q < cases.Count; q++)
                {
                    long started = Stopwatch.GetTimestamp();
                    string[] ids = MergeIds(normalized[q], config, normalizers, [1.0, weights[w]]);
                    double latency = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    outcomes[q] = BuildOutcome(cases[q], ids, latency);
                    pages[q] = outcomes[q].Retrieved;
                }

                outcomesByWeight[w] = outcomes;
                pagesByWeight[w] = pages;
            }

            var cvOutcomes = new QueryOutcome[cases.Count];
            var cvPages = new string[cases.Count][];
            var chosen = new double[folds];
            double totalOverlap = 0;

            for (int fold = 0; fold < folds; fold++)
            {
                var train = Enumerable.Range(0, cases.Count).Where(q => foldOf[q] != fold).ToArray();
                var test = Enumerable.Range(0, cases.Count).Where(q => foldOf[q] == fold).ToArray();

                if (test.Length == 0)
                    continue;

                int best = BestWeight(outcomesByWeight, train, weights);
                chosen[fold] = weights[best];

                foreach (int q in test)
                {
                    cvOutcomes[q] = outcomesByWeight[best][q];
                    cvPages[q] = pagesByWeight[best][q];
                }
            }

            var cvList = cvOutcomes.ToList();
            totalOverlap = MeanJaccardDistance(baselinePages, cvPages, MetricDepth.Cutoff);
            results.Add(ToConfigResult(config.Name, cvList));
            overlapDistances[config.Name] = totalOverlap;
            fittedWeights[config.Name] = string.Join(
                ", ",
                chosen.Select(weight => FormatWeight(weight)));
        }

        // Sort the tuned configurations by their out-of-fold score; the baseline stays first so the
        // paired bootstrap has its reference row at the top.
        List<ConfigResult> ordered =
        [
            results[0],
            .. results.Skip(1).OrderByDescending(result => result.NdcgAt10),
        ];

        IReadOnlyList<BootstrapRow> rows = RetrievalBootstrap.Compare(
            ordered,
            BaselineName,
            resamples,
            correction: BootstrapCorrection.Holm);
        var byName = rows.ToDictionary(row => row.Name, StringComparer.Ordinal);
        double baselineNdcg = ordered[0].NdcgAt10;

        Console.WriteLine(
            $"{"config",-31} {"CV nDCG@10",10} {"Δ vs base",10} {"95% CI Δ",21} {"p adj",7} {"overlap",8}  fitted dense weights");
        Console.WriteLine(new string('-', 31 + 1 + 10 + 1 + 10 + 1 + 21 + 1 + 7 + 1 + 8 + 2 + 20));

        foreach (ConfigResult result in ordered)
        {
            BootstrapRow row = byName[result.Name];
            string delta = result.Name == BaselineName
                ? "—"
                : row.Delta.ToString("+0.0000;-0.0000;0.0000", CultureInfo.InvariantCulture);
            string ci = result.Name == BaselineName
                ? "—"
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{row.DeltaLower:+0.0000;-0.0000;0.0000}, {row.DeltaUpper:+0.0000;-0.0000;0.0000}]");
            string p = result.Name == BaselineName
                ? "—"
                : row.AdjustedPValue.ToString("0.0000", CultureInfo.InvariantCulture);

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{result.Name,-31} {result.NdcgAt10,10:0.0000} {delta,10} {ci,21} {p,7} {overlapDistances[result.Name],8:0.000}  {fittedWeights[result.Name]}"));
        }

        Console.WriteLine();
        Console.WriteLine(
            $"Paired bootstrap over queries ({resamples:N0} resamples, 95 % percentile CI, p adj = Holm; " +
            $"baseline nDCG@10 {baselineNdcg:0.0000}). Overlap = mean top-{Limit} Jaccard distance from the baseline.");
        Console.WriteLine(
            "CV nDCG@10 is the out-of-fold mean: each query is scored by the weight chosen on the other folds. " +
            "A configuration beating the baseline has to survive both the interval and the multiple-comparison correction.");
        Console.WriteLine();

        double baseLatency = MeanLatency(ordered[0]);
        var gate = rows.ToDictionary(
            row => row.Name,
            row => row.Name == BaselineName
                ? PairedGate.Decide(row)
                : PairedGate.DecideWithLatency(
                    row,
                    MeanLatency(ordered.First(result => result.Name == row.Name)),
                    baseLatency,
                    gateAlpha,
                    0.0,
                    maxLatencyRatio),
            StringComparer.Ordinal);
        string[] accepted = [.. gate.Where(pair => pair.Key != BaselineName && pair.Value == GateDecision.Accept).Select(pair => pair.Key)];
        string[] rejected = [.. gate.Where(pair => pair.Key != BaselineName && pair.Value == GateDecision.Reject).Select(pair => pair.Key)];
        Console.WriteLine(
            $"Paired gate (Holm, alpha 0.05): accepted [{string.Join(", ", accepted)}], " +
            $"rejected [{string.Join(", ", rejected)}], rest inconclusive.");

        if (gateJsonPath is not null)
        {
            LexiSharp.PathSafety.ThrowIfUnsafe(gateJsonPath, nameof(gateJsonPath));

            var latencies = ordered
                .Where(result => result.Name != BaselineName)
                .ToDictionary(result => result.Name, MeanLatency, StringComparer.Ordinal);
            File.WriteAllText(
                gateJsonPath,
                PairedGate.ToJson(rows, gateAlpha, 0.0, baseLatency, latencies, maxLatencyRatio));
        }

        return 0;
    }

    private static double MeanLatency(ConfigResult result)
    {
        double total = 0;
        int count = 0;

        foreach (QueryOutcome outcome in result.Outcomes ?? [])
        {
            if (outcome.LatencyMilliseconds is { } latency)
            {
                total += latency;
                count++;
            }
        }

        return count == 0 ? 0 : total / count;
    }

    private static Dictionary<string, double>[][][] PrecomputeNormalized(List<QueryCase> cases, IScoreNormalizer[] normalizers)
    {
        // normalized[query][normalizer][engine]: document id -> finite normalized score; negative
        // z-scores are kept for arithmetic and filtered out by the combiner, as a merge's
        // positive-total rule does.
        var result = new Dictionary<string, double>[cases.Count][][];

        for (int q = 0; q < cases.Count; q++)
        {
            result[q] = new Dictionary<string, double>[normalizers.Length][];

            for (int n = 0; n < normalizers.Length; n++)
            {
                result[q][n] = new Dictionary<string, double>[cases[q].PerEngine.Length];

                for (int e = 0; e < cases[q].PerEngine.Length; e++)
                {
                    IReadOnlyList<SearchResult> list = cases[q].PerEngine[e];
                    ScoreNormalization mapping = normalizers[n].Measure(list);
                    var map = new Dictionary<string, double>(StringComparer.Ordinal);

                    foreach (SearchResult hit in list)
                    {
                        if (!double.IsFinite(hit.Score))
                            continue;

                        double value = mapping.Apply(hit.Score);

                        if (double.IsFinite(value) && value != 0)
                            map[hit.DocumentId] = value;
                    }

                    result[q][n][e] = map;
                }
            }
        }

        return result;
    }

    private static string[] MergeIds(
        Dictionary<string, double>[][] normalized,
        FusionConfig config,
        IScoreNormalizer[] normalizers,
        double[] weights)
    {
        int normalizer = Array.FindIndex(normalizers, n => ReferenceEquals(n, config.Normalizer));

        if (normalizer < 0)
            throw new InvalidOperationException("Normalizer is not in the normalizer list.");

        var maps = normalized[normalizer];
        var active = Enumerable.Range(0, weights.Length).Where(e => weights[e] > 0).ToArray();

        if (active.Length == 0)
            return Array.Empty<string>();

        var scores = new Dictionary<string, double>(StringComparer.Ordinal);

        switch (config.Combiner)
        {
            case Combiner.Arithmetic:
                for (int e = 0; e < active.Length; e++)
                {
                    int engine = active[e];
                    double weight = weights[engine];

                    foreach ((string id, double value) in maps[engine])
                    {
                        double contribution = weight * value;

                        if (scores.TryGetValue(id, out double existing))
                            scores[id] = existing + contribution;
                        else
                            scores[id] = contribution;
                    }
                }
                break;

            case Combiner.Geometric:
            case Combiner.Harmonic:
                int first = active[0];

                foreach ((string id, double firstValue) in maps[first])
                {
                    double numerator = 0;
                    double denominator = 0;
                    bool everOne = false;

                    for (int e = 0; e < active.Length; e++)
                    {
                        int engine = active[e];

                        if (!maps[engine].TryGetValue(id, out double value) || value <= 0)
                        {
                            everOne = true;
                            break;
                        }

                        double weight = weights[engine];
                        numerator += config.Combiner == Combiner.Geometric ? weight * Math.Log(value) : weight;
                        denominator += config.Combiner == Combiner.Geometric ? weight : weight / value;
                    }

                    if (everOne || denominator <= 0)
                        continue;

                    double score = config.Combiner == Combiner.Geometric
                        ? Math.Exp(numerator / active.Sum(engine => weights[engine]))
                        : numerator / denominator;

                    if (double.IsFinite(score) && score > 0)
                        scores[id] = score;
                }
                break;
        }

        // Descending score with the dictionary's insertion order as the tie-break, which is what
        // WeightedScoreResultMerger's OrderByDescending sees: engine order, then result order.
        return scores
            .Where(pair => double.IsFinite(pair.Value) && pair.Value > 0)
            .OrderByDescending(pair => pair.Value)
            .Take(Limit)
            .Select(pair => pair.Key)
            .ToArray();
    }

    private static QueryOutcome[] ScoreWithMerger(List<QueryCase> cases, IResultMerger merger)
    {
        var outcomes = new QueryOutcome[cases.Count];

        for (int q = 0; q < cases.Count; q++)
        {
            long started = Stopwatch.GetTimestamp();
            IReadOnlyList<SearchResult> merged = merger.Merge(cases[q].PerEngine, cases[q].QueryText);
            double latency = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            outcomes[q] = BuildOutcome(cases[q], merged.Select(hit => hit.DocumentId).ToArray(), latency);
        }

        return outcomes;
    }

    private static QueryOutcome BuildOutcome(QueryCase query, IReadOnlyList<string> ids, double? latencyMilliseconds = null)
    {
        string[] retrieved = ids.Take(MetricDepth.Cutoff).ToArray();
        int relevantRetrieved = 0;

        foreach (string id in retrieved)
            if (query.Graded.ContainsKey(id))
                relevantRetrieved++;

        return new QueryOutcome(
            query.Id,
            retrieved,
            relevantRetrieved,
            query.Relevant.Count,
            RetrievalMetrics.RecallAtK(retrieved, query.Relevant, MetricDepth.Cutoff),
            RetrievalMetrics.NdcgAtK(retrieved, query.Graded, MetricDepth.Cutoff, NdcgGain.Exponential))
        {
            LatencyMilliseconds = latencyMilliseconds,
        };
    }

    private static ConfigResult ToConfigResult(string name, IReadOnlyList<QueryOutcome> outcomes)
    {
        int count = outcomes.Count;
        double ndcg = outcomes.Average(outcome => outcome.NdcgAt10);
        double recall = outcomes.Average(outcome => outcome.RecallAt10);
        return new ConfigResult(name, count, ndcg, 0, 0, recall, TimeSpan.Zero, outcomes);
    }

    private static int BestWeight(QueryOutcome[][] outcomesByWeight, int[] train, double[] weights)
    {
        int best = 0;
        double bestMean = double.NegativeInfinity;

        for (int w = 0; w < weights.Length; w++)
        {
            double mean = train.Length == 0
                ? 0
                : train.Average(q => outcomesByWeight[w][q].NdcgAt10);

            if (mean > bestMean + 1e-12
                || (Math.Abs(mean - bestMean) <= 1e-12 && Math.Abs(weights[w] - 1.0) < Math.Abs(weights[best] - 1.0)))
            {
                best = w;
                bestMean = mean;
            }
        }

        return best;
    }

    private static int[] AssignFolds(List<QueryCase> cases, int folds)
    {
        var result = new int[cases.Count];

        for (int q = 0; q < cases.Count; q++)
            result[q] = (int)(Fnv1a(cases[q].Id) % (uint)folds);

        return result;
    }

    private static double MeanJaccardDistance(string[][] left, string[][] right, int k)
    {
        if (left.Length == 0)
            return 0;

        double total = 0;

        for (int q = 0; q < left.Length; q++)
            total += RankingOverlap.JaccardDistanceAtK(left[q], right[q], k);

        return total / left.Length;
    }

    private static double[] ParseWeights(string value)
    {
        var weights = new List<double>();

        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double weight)
                || !double.IsFinite(weight) || weight < 0)
            {
                throw new ArgumentException($"--weights expects non-negative numbers, got '{part}'.");
            }

            weights.Add(weight);
        }

        if (weights.Count == 0)
            throw new ArgumentException("--weights got an empty list.");

        return [.. weights];
    }

    private static int ParsePositive(string value, string name)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
            throw new ArgumentException($"{name} expects a positive integer, got '{value}'.");

        return parsed;
    }

    private static string FormatWeight(double weight) =>
        weight.ToString("0.##", CultureInfo.InvariantCulture);

    private static uint Fnv1a(string text)
    {
        uint hash = 2166136261;

        foreach (char c in text)
        {
            hash ^= c;
            hash *= 16777619;
        }

        return hash;
    }

    private enum Combiner
    {
        Arithmetic,
        Geometric,
        Harmonic,
    }

    private sealed record FusionConfig(string Name, IScoreNormalizer Normalizer, Combiner Combiner);

    private sealed record QueryCase(
        string Id,
        string QueryText,
        IReadOnlyDictionary<string, double> Graded,
        IReadOnlyList<string> Relevant,
        IReadOnlyList<SearchResult>[] PerEngine);

    /// <summary>
    /// (s − mean) / population standard deviation over the engine's finite scores. Negative
    /// values are kept and summed by arithmetic; the combined positive-total rule then drops a
    /// document only when its blend is not positive. Degenerate lists fall back to max
    /// normalization when they hold a positive score.
    /// </summary>
    private sealed class ZScoreNormalizer : IScoreNormalizer
    {
        public string Name => "zscore";

        public ScoreNormalization Measure(IReadOnlyList<SearchResult> results)
        {
            int count = 0;
            double sum = 0;
            double sumSquares = 0;
            double max = 0;

            foreach (SearchResult result in results)
            {
                double score = result.Score;

                if (!double.IsFinite(score))
                    continue;

                count++;
                sum += score;
                sumSquares += score * score;

                if (score > max)
                    max = score;
            }

            if (count == 0 || max <= 0)
                return ScoreNormalization.None;

            double mean = sum / count;
            double variance = Math.Max(0, (sumSquares / count) - (mean * mean));
            double std = Math.Sqrt(variance);

            return std <= 1e-12
                ? new ScoreNormalization(0, max)
                : new ScoreNormalization(mean, std);
        }
    }
}
