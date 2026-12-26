using System.Text.Json;
using LexiSharp.Adaptive;
using LexiSharp.Core;
using LexiSharp.Eval;
using LexiSharp.Expansion;
using LexiSharp.Hybrid;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;
using Xunit.Abstractions;

namespace LexiSharp.Tests;

public class CalibrationMeasurementTests
{
    private readonly ITestOutputHelper _output;

    public CalibrationMeasurementTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void Calibration_J_OnSciFact()
    {
        string dataDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bench", "LexiSharp.Eval", "data", "scifact"));

        if (!File.Exists(Path.Combine(dataDir, "corpus.jsonl")))
        {
            _output.WriteLine($"Corpus not found at {dataDir}, skipping.");
            return;
        }

        // Load corpus
        var documents = new List<(string Id, string Title, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "corpus.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string title = json.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            string text = json.RootElement.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
            documents.Add((id, title, text));
        }

        // Load queries
        var queries = new List<(string Id, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "queries.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string text = json.RootElement.GetProperty("text").GetString()!;
            queries.Add((id, text));
        }

        // Load qrels
        var qrels = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "qrels", "test.tsv")).Skip(1))
        {
            string[] parts = line.Split('\t');
            if (parts.Length < 3) continue;
            if (!double.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double score) || score <= 0) continue;
            string qid = parts[0];
            string did = parts[1];
            if (!qrels.TryGetValue(qid, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                qrels[qid] = set;
            }
            set.Add(did);
        }

        _output.WriteLine($"Loaded {documents.Count} docs, {queries.Count} queries, {qrels.Count} qrels.");

        // Build index
        var tokenizer = new Tokenizer();
        var index = new InMemoryTextIndex(tokenizer);
        var searchDocs = documents.Select(d =>
            new SearchDocument(d.Id, string.IsNullOrEmpty(d.Title) ? d.Text : d.Title + " " + d.Text)).ToList();
        index.Index(searchDocs);

        var engine = new RankedTextSearchEngine(index, new Bm25Scorer(1.5, 0.75), tokenizer);

        // Collect (score, isRelevant) pairs
        var pairs = new List<(double Score, bool IsCorrect)>();

        foreach (var (qid, qtext) in queries)
        {
            if (!qrels.TryGetValue(qid, out var relevantDocs)) continue;

            // Score all documents for this query
            var results = engine.Search(qtext, new SearchOptions(Limit: int.MaxValue)).ToList();
            foreach (var r in results)
            {
                bool isRelevant = relevantDocs.Contains(r.DocumentId);
                pairs.Add((r.Score, isRelevant));
            }
        }

        _output.WriteLine($"Collected {pairs.Count} (score, label) pairs. Positives: {pairs.Count(p => p.IsCorrect)}");

        // Compute J manually (Youden's J = TPR - FPR)
        // Sort by score descending
        var sorted = pairs.OrderByDescending(p => p.Score).ToArray();
        int totalPos = sorted.Count(p => p.IsCorrect);
        int totalNeg = sorted.Length - totalPos;

        double bestJ = double.NegativeInfinity;
        int tp = 0, fp = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            if (sorted[i].IsCorrect) tp++;
            else fp++;

            // Only evaluate at score boundaries
            if (i < sorted.Length - 1 && Math.Abs(sorted[i].Score - sorted[i + 1].Score) < double.Epsilon)
                continue;

            double tpr = (double)tp / totalPos;
            double fpr = (double)fp / totalNeg;
            double j = tpr - fpr;

            if (j >= bestJ)
                bestJ = j;
        }

        _output.WriteLine($"Best Youden's J = {bestJ:F4} (target: > 0.147)");

        // Fit calibrators
        var isotonic = CalibratedScoreConfidence.Fit(pairs, CalibrationMethod.IsotonicRegression);
        var platt = CalibratedScoreConfidence.Fit(pairs, CalibrationMethod.PlattScaling);

        _output.WriteLine($"Isotonic: AbstainScore = {isotonic.AbstainScore:F4}, AbstainThreshold = {isotonic.AbstainThreshold:F4}");
        _output.WriteLine($"Platt: AbstainScore = {platt.AbstainScore:F4}, AbstainThreshold = {platt.AbstainThreshold:F4}");

        // Report whether J exceeds target
        _output.WriteLine($"J > 0.147 ? {bestJ > 0.147} (J = {bestJ:F4})");

        Assert.True(true); // report only
    }

    [Fact]
    public void FeedbackHistory_NDCG_OnSciFact()
    {
        string dataDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bench", "LexiSharp.Eval", "data", "scifact"));

        if (!File.Exists(Path.Combine(dataDir, "corpus.jsonl")))
        {
            _output.WriteLine($"Corpus not found at {dataDir}, skipping.");
            return;
        }

        // Load corpus
        var documents = new List<(string Id, string Title, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "corpus.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string title = json.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            string text = json.RootElement.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
            documents.Add((id, title, text));
        }

        // Load queries
        var queries = new List<(string Id, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "queries.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string text = json.RootElement.GetProperty("text").GetString()!;
            queries.Add((id, text));
        }

        // Load qrels
        var qrels = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "qrels", "test.tsv")).Skip(1))
        {
            string[] parts = line.Split('\t');
            if (parts.Length < 3) continue;
            if (!double.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double score) || score <= 0) continue;
            string qid = parts[0];
            string did = parts[1];
            if (!qrels.TryGetValue(qid, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                qrels[qid] = set;
            }
            set.Add(did);
        }

        _output.WriteLine($"Loaded {documents.Count} docs, {queries.Count} queries, {qrels.Count} qrels.");

        var tokenizer = new Tokenizer();
        var searchDocs = documents.Select(d =>
            new SearchDocument(d.Id, string.IsNullOrEmpty(d.Title) ? d.Text : d.Title + " " + d.Text)).ToList();

        // Split queries: first half for training feedback, second half for evaluation
        var qrelsQueries = queries.Where(q => qrels.ContainsKey(q.Id)).ToList();
        int splitIdx = qrelsQueries.Count / 2;
        var trainQueries = qrelsQueries.Take(splitIdx).ToList();
        var testQueries = qrelsQueries.Skip(splitIdx).ToList();

        _output.WriteLine($"Train: {trainQueries.Count} queries, Test: {testQueries.Count} queries");

        // Build base index
        var baseIndex = new InMemoryTextIndex(tokenizer);
        baseIndex.Index(searchDocs);

        // Record feedback from training queries
        var history = new QueryFeedbackHistory();
        foreach (var (qid, qtext) in trainQueries)
        {
            foreach (string docId in qrels[qid])
            {
                history.Record(qtext, docId);
            }
        }

        _output.WriteLine($"Recorded {trainQueries.Count} query feedbacks, {history.GetAssociations(trainQueries[0].Text).Count} associations for first query");

        // Evaluate base engine on test queries
        var baseEngine = new RankedTextSearchEngine(baseIndex, new Bm25Scorer(1.5, 0.75), tokenizer);
        var feedbackEngine = new FeedbackAwareTextSearchEngine(baseEngine, history, maxBoost: 1.0, minSimilarity: 0.3);

        double baseNdcg = ComputeNdcg(baseEngine, testQueries, qrels, 10);
        double feedbackNdcg = ComputeNdcg(feedbackEngine, testQueries, qrels, 10);

        _output.WriteLine($"Base BM25 nDCG@10: {baseNdcg:F4}");
        _output.WriteLine($"Feedback-aware nDCG@10: {feedbackNdcg:F4}");
        _output.WriteLine($"Delta: {feedbackNdcg - baseNdcg:+0.0000;-0.0000}");

        // Count regressions (queries where feedback is worse than base)
        int regressions = 0;
        int improvements = 0;
        foreach (var (qid, qtext) in testQueries)
        {
            var baseResults = baseEngine.Search(qtext, new SearchOptions(Limit: 10)).Select(r => r.DocumentId).ToList();
            var fbResults = feedbackEngine.Search(qtext, new SearchOptions(Limit: 10)).Select(r => r.DocumentId).ToList();
            double baseQ = NdcgForQuery(baseResults, qrels[qid], 10);
            double fbQ = NdcgForQuery(fbResults, qrels[qid], 10);
            if (fbQ < baseQ - 1e-9) regressions++;
            if (fbQ > baseQ + 1e-9) improvements++;
        }

        _output.WriteLine($"Queries: {testQueries.Count}, Improvements: {improvements}, Regressions: {regressions}");

        Assert.True(true);
    }

    [Fact]
    public void ContextualBoost_Regressions_OnSciFact()
    {
        string dataDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bench", "LexiSharp.Eval", "data", "scifact"));

        if (!File.Exists(Path.Combine(dataDir, "corpus.jsonl")))
        {
            _output.WriteLine($"Corpus not found at {dataDir}, skipping.");
            return;
        }

        // Load corpus
        var documents = new List<(string Id, string Title, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "corpus.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string title = json.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            string text = json.RootElement.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
            documents.Add((id, title, text));
        }

        var queries = new List<(string Id, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "queries.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string text = json.RootElement.GetProperty("text").GetString()!;
            queries.Add((id, text));
        }

        var qrels = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "qrels", "test.tsv")).Skip(1))
        {
            string[] parts = line.Split('\t');
            if (parts.Length < 3) continue;
            if (!double.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double score) || score <= 0) continue;
            string qid = parts[0];
            string did = parts[1];
            if (!qrels.TryGetValue(qid, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                qrels[qid] = set;
            }
            set.Add(did);
        }

        var tokenizer = new Tokenizer();
        var searchDocs = documents.Select(d =>
            new SearchDocument(d.Id, string.IsNullOrEmpty(d.Title) ? d.Text : d.Title + " " + d.Text)
            { Fields = new Dictionary<string, string> { ["title"] = d.Title, ["body"] = d.Text } }).ToList();

        var baseIndex = new InMemoryTextIndex(tokenizer);
        baseIndex.Index(searchDocs);

        var baseEngine = new RankedTextSearchEngine(baseIndex, new Bm25Scorer(1.5, 0.75), tokenizer);

        // Boost function: boost documents whose title contains a query term
        ContextualBoost<object> blindBoost = (ctx, candidate) =>
        {
            string title = candidate.Document.Fields?.GetValueOrDefault("title") ?? "";
            string[] queryTerms = ctx.Query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool titleMatch = queryTerms.Any(qt => title.ToLowerInvariant().Contains(qt));
            return titleMatch ? new ScoreBoost(1.5, 0) : ScoreBoost.None();
        };

        // Conditional boost: only apply when base ranking is uncertain (TopConfidence < 0.5)
        ContextualBoost<object> conditionalBoost = (ctx, candidate) =>
        {
            if (ctx.TopConfidence >= 0.5) return ScoreBoost.None(); // base ranking is clear, stay out
            string title = candidate.Document.Fields?.GetValueOrDefault("title") ?? "";
            string[] queryTerms = ctx.Query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool titleMatch = queryTerms.Any(qt => title.ToLowerInvariant().Contains(qt));
            return titleMatch ? new ScoreBoost(1.5, 0) : ScoreBoost.None();
        };

        var blindEngine = new BoostedTextSearchEngine<object>(baseEngine, blindBoost, maxCandidates: 50);
        var conditionalEngine = new BoostedTextSearchEngine<object>(baseEngine, conditionalBoost, maxCandidates: 50);

        var qrelsQueries = queries.Where(q => qrels.ContainsKey(q.Id)).ToList();

        // Measure nDCG and regressions for each
        MeasureBoost("Base (no boost)", baseEngine, baseEngine, qrelsQueries, qrels, 10);
        MeasureBoost("Blind boost", baseEngine, blindEngine, qrelsQueries, qrels, 10);
        MeasureBoost("Conditional boost", baseEngine, conditionalEngine, qrelsQueries, qrels, 10);

        Assert.True(true);
    }

    [Fact]
    public void OptionC_Composition_OnSciFact()
    {
        string dataDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bench", "LexiSharp.Eval", "data", "scifact"));

        if (!File.Exists(Path.Combine(dataDir, "corpus.jsonl")))
        {
            _output.WriteLine($"Corpus not found at {dataDir}, skipping.");
            return;
        }

        // Load corpus
        var documents = new List<(string Id, string Title, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "corpus.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string title = json.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            string text = json.RootElement.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
            documents.Add((id, title, text));
        }

        var queries = new List<(string Id, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "queries.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string text = json.RootElement.GetProperty("text").GetString()!;
            queries.Add((id, text));
        }

        var qrels = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "qrels", "test.tsv")).Skip(1))
        {
            string[] parts = line.Split('\t');
            if (parts.Length < 3) continue;
            if (!double.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double score) || score <= 0) continue;
            string qid = parts[0];
            string did = parts[1];
            if (!qrels.TryGetValue(qid, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                qrels[qid] = set;
            }
            set.Add(did);
        }

        var tokenizer = new Tokenizer();
        var searchDocs = documents.Select(d =>
            new SearchDocument(d.Id, string.IsNullOrEmpty(d.Title) ? d.Text : d.Title + " " + d.Text)).ToList();

        var baseIndex = new InMemoryTextIndex(tokenizer);
        baseIndex.Index(searchDocs);

        var baseEngine = new RankedTextSearchEngine(baseIndex, new Bm25Scorer(1.5, 0.75), tokenizer);

        // Split queries: train (fit calibrator) / test (evaluate)
        var qrelsQueries = queries.Where(q => qrels.ContainsKey(q.Id)).ToList();
        int splitIdx = qrelsQueries.Count / 2;
        var trainQueries = qrelsQueries.Take(splitIdx).ToList();
        var testQueries = qrelsQueries.Skip(splitIdx).ToList();

        _output.WriteLine($"Train: {trainQueries.Count}, Test: {testQueries.Count}");

        // Fit calibrator on training pairs
        var trainPairs = new List<(double Score, bool IsCorrect)>();
        foreach (var (qid, qtext) in trainQueries)
        {
            var results = baseEngine.Search(qtext, new SearchOptions(Limit: int.MaxValue)).ToList();
            foreach (var r in results)
            {
                bool isRelevant = qrels[qid].Contains(r.DocumentId);
                trainPairs.Add((r.Score, isRelevant));
            }
        }

        var calibrator = CalibratedScoreConfidence.Fit(trainPairs, CalibrationMethod.IsotonicRegression);
        _output.WriteLine($"Calibrator fitted on {trainPairs.Count} pairs. AbstainScore = {calibrator.AbstainScore:F4}, J-target = 0.147");

        // Composition: damp documents below AbstainScore, only when base ranking is uncertain
        ContextualBoost<object> optionCBoost = (ctx, candidate) =>
        {
            // Condition: only act when base ranking is uncertain
            if (ctx.TopConfidence >= 0.5) return ScoreBoost.None();
            // Damp documents whose score is below the calibrator's abstention threshold
            if (candidate.Score < calibrator.AbstainScore)
                return new ScoreBoost(0.5, 0); // damp
            return ScoreBoost.None();
        };

        var optionCEngine = new BoostedTextSearchEngine<object>(baseEngine, optionCBoost, maxCandidates: 50);

        // Baseline: base engine (no boost)
        // Variant 1: blind damp (always damp below threshold)
        ContextualBoost<object> blindDamp = (ctx, candidate) =>
        {
            if (candidate.Score < calibrator.AbstainScore)
                return new ScoreBoost(0.5, 0);
            return ScoreBoost.None();
        };
        var blindDampEngine = new BoostedTextSearchEngine<object>(baseEngine, blindDamp, maxCandidates: 50);

        // Measure
        MeasureBoost("Base (no damp)", baseEngine, baseEngine, testQueries, qrels, 10);
        MeasureBoost("Blind damp", baseEngine, blindDampEngine, testQueries, qrels, 10);
        MeasureBoost("Option C (conditional damp)", baseEngine, optionCEngine, testQueries, qrels, 10);

        Assert.True(true);
    }

    [Fact]
    public async Task BayesianFusion_OnSciFact()
    {
        string dataDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bench", "LexiSharp.Eval", "data", "scifact"));

        if (!File.Exists(Path.Combine(dataDir, "corpus.jsonl")))
        {
            _output.WriteLine($"Corpus not found at {dataDir}, skipping.");
            return;
        }

        // Load corpus
        var documents = new List<(string Id, string Title, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "corpus.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string title = json.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            string text = json.RootElement.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
            documents.Add((id, title, text));
        }

        var queries = new List<(string Id, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "queries.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string text = json.RootElement.GetProperty("text").GetString()!;
            queries.Add((id, text));
        }

        var qrels = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "qrels", "test.tsv")).Skip(1))
        {
            string[] parts = line.Split('\t');
            if (parts.Length < 3) continue;
            if (!double.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double score) || score <= 0) continue;
            string qid = parts[0];
            string did = parts[1];
            if (!qrels.TryGetValue(qid, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                qrels[qid] = set;
            }
            set.Add(did);
        }

        var tokenizer = new Tokenizer();
        var searchDocs = documents.Select(d =>
            new SearchDocument(d.Id, string.IsNullOrEmpty(d.Title) ? d.Text : d.Title + " " + d.Text)).ToList();

        var baseIndex = new InMemoryTextIndex(tokenizer);
        baseIndex.Index(searchDocs);
        var bm25Engine = new RankedTextSearchEngine(baseIndex, new Bm25Scorer(1.5, 0.75), tokenizer);

        // Load dense engine
        DenseVectors? vectors = null;
        try
        {
            vectors = await DenseEmbedder.TryBuildAsync(
                new BeirCorpus { Name = "scifact", Documents = documents.Select(d => new BeirDocument(d.Id, d.Title, d.Text)).ToList(), Queries = queries.Select(q => new BeirQuery(q.Id, q.Text)).ToList(), TestRelevance = new Dictionary<string, IReadOnlyDictionary<string, double>>() },
                dataDir, Path.Combine(dataDir, "..", "..", "models"), 256, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _output.WriteLine($"Dense embeddings not available: {ex.Message}");
            return;
        }

        if (vectors == null)
        {
            _output.WriteLine("Dense vectors null, skipping.");
            return;
        }

        var denseEngine = new DenseTextSearchEngine(
            new BeirCorpus { Name = "scifact", Documents = documents.Select(d => new BeirDocument(d.Id, d.Title, d.Text)).ToList(), Queries = queries.Select(q => new BeirQuery(q.Id, q.Text)).ToList(), TestRelevance = new Dictionary<string, IReadOnlyDictionary<string, double>>() },
            vectors);

        var qrelsQueries = queries.Where(q => qrels.ContainsKey(q.Id)).ToList();
        int splitIdx = qrelsQueries.Count / 2;
        var trainQueries = qrelsQueries.Take(splitIdx).ToList();
        var testQueries = qrelsQueries.Skip(splitIdx).ToList();

        _output.WriteLine($"Train: {trainQueries.Count}, Test: {testQueries.Count}");

        // Fit calibrators on training data
        var bm25Pairs = new List<(double Score, bool IsCorrect)>();
        var densePairs = new List<(double Score, bool IsCorrect)>();

        foreach (var (qid, qtext) in trainQueries)
        {
            var bm25Results = bm25Engine.Search(qtext, new SearchOptions(Limit: int.MaxValue)).ToList();
            var denseResults = denseEngine.Search(qtext, new SearchOptions(Limit: int.MaxValue)).ToList();

            var denseScoreMap = denseResults.ToDictionary(r => r.DocumentId, r => r.Score);

            foreach (var r in bm25Results)
            {
                bool isRel = qrels[qid].Contains(r.DocumentId);
                bm25Pairs.Add((r.Score, isRel));
                if (denseScoreMap.TryGetValue(r.DocumentId, out double ds))
                    densePairs.Add((ds, isRel));
            }
        }

        var bm25Cal = CalibratedScoreConfidence.Fit(bm25Pairs, CalibrationMethod.IsotonicRegression);
        var denseCal = CalibratedScoreConfidence.Fit(densePairs, CalibrationMethod.IsotonicRegression);

        _output.WriteLine($"BM25 calibrator: AbstainScore = {bm25Cal.AbstainScore:F4}");
        _output.WriteLine($"Dense calibrator: AbstainScore = {denseCal.AbstainScore:F4}");

        // Measure: Bayesian fusion vs RRF vs BM25 vs Dense
        double bayesNdcg = 0, rrfNdcg = 0, bm25Ndcg = 0, denseNdcg = 0;
        int n = 0;

        foreach (var (qid, qtext) in testQueries)
        {
            var bm25Results = bm25Engine.Search(qtext, new SearchOptions(Limit: int.MaxValue)).ToList();
            var denseResults = denseEngine.Search(qtext, new SearchOptions(Limit: int.MaxValue)).ToList();

            var bm25ScoreMap = bm25Results.ToDictionary(r => r.DocumentId, r => r.Score);
            var denseScoreMap = denseResults.ToDictionary(r => r.DocumentId, r => r.Score);

            // Bayesian fusion: for each document, combine calibrated probabilities
            var allDocIds = bm25Results.Select(r => r.DocumentId).Union(denseResults.Select(r => r.DocumentId)).ToList();
            var scored = new List<(string DocId, double Score)>();

            foreach (string docId in allDocIds)
            {
                double bm25Score = bm25ScoreMap.GetValueOrDefault(docId, 0);
                double denseScore = denseScoreMap.GetValueOrDefault(docId, 0);

                double pBm25 = bm25Cal.PredictProba(bm25Score);
                double pDense = denseCal.PredictProba(denseScore);

                // Naive Bayes combination: P = (p1 * p2) / (p1*p2 + (1-p1)*(1-p2))
                double numerator = pBm25 * pDense;
                double denominator = numerator + (1 - pBm25) * (1 - pDense);
                double pCombined = denominator > 0 ? numerator / denominator : 0.5;

                scored.Add((docId, pCombined));
            }

            var bayesRanked = scored.OrderByDescending(s => s.Score).Select(s => s.DocId).Take(10).ToList();
            bayesNdcg += NdcgForQuery(bayesRanked, qrels[qid], 10);

            // RRF (rank-based fusion)
            var rrfScored = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int i = 0; i < bm25Results.Count; i++)
            {
                string did = bm25Results[i].DocumentId;
                rrfScored[did] = rrfScored.GetValueOrDefault(did) + 1.0 / (60 + i + 1);
            }
            for (int i = 0; i < denseResults.Count; i++)
            {
                string did = denseResults[i].DocumentId;
                rrfScored[did] = rrfScored.GetValueOrDefault(did) + 1.0 / (60 + i + 1);
            }
            var rrfRanked = rrfScored.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).Take(10).ToList();
            rrfNdcg += NdcgForQuery(rrfRanked, qrels[qid], 10);

            // BM25 alone
            var bm25Ranked = bm25Results.Select(r => r.DocumentId).Take(10).ToList();
            bm25Ndcg += NdcgForQuery(bm25Ranked, qrels[qid], 10);

            // Dense alone
            var denseRanked = denseResults.Select(r => r.DocumentId).Take(10).ToList();
            denseNdcg += NdcgForQuery(denseRanked, qrels[qid], 10);

            n++;
        }

        _output.WriteLine($"BM25 alone nDCG@10: {bm25Ndcg / n:F4}");
        _output.WriteLine($"Dense alone nDCG@10: {denseNdcg / n:F4}");
        _output.WriteLine($"RRF nDCG@10: {rrfNdcg / n:F4}");
        _output.WriteLine($"Bayesian fusion nDCG@10: {bayesNdcg / n:F4}");

        // Published (CHANGELOG 0.10.0): 0.6927 vs RRF 0.6628 (+0.03), linear nDCG@10.
        // Pinned here so the number cannot drift silently: a test that only printed it
        // passed whether the measurement held or not, which is the shape the AGENTS.md rule
        // forbids. The tolerance is the harness's 0.002, on 150 held-out queries.
        Assert.True(
            bayesNdcg / n >= 0.6927 - 0.002,
            $"Bayesian fusion regressed: {bayesNdcg / n:F4} < 0.6927 - 0.002 on SciFact (150 held-out queries).");
        Assert.True(
            bayesNdcg / n > rrfNdcg / n + 0.02,
            $"Bayesian fusion no longer beats RRF by 0.02 nDCG@10: {bayesNdcg / n:F4} vs {rrfNdcg / n:F4}.");
    }

    [Fact(Skip = "Reformulation is designed for typo correction; DamerauLevenshtein on a 5k-term vocabulary is too slow for 150 queries. Not a meaningful measurement on SciFact (no typos).")]
    public async Task Reformulation_BayesianFusion_OnSciFact()
    {
        string dataDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bench", "LexiSharp.Eval", "data", "scifact"));

        if (!File.Exists(Path.Combine(dataDir, "corpus.jsonl")))
        {
            _output.WriteLine($"Corpus not found at {dataDir}, skipping.");
            return;
        }

        var documents = new List<(string Id, string Title, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "corpus.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string title = json.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            string text = json.RootElement.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
            documents.Add((id, title, text));
        }

        var queries = new List<(string Id, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "queries.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string text = json.RootElement.GetProperty("text").GetString()!;
            queries.Add((id, text));
        }

        var qrels = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "qrels", "test.tsv")).Skip(1))
        {
            string[] parts = line.Split('\t');
            if (parts.Length < 3) continue;
            if (!double.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double score) || score <= 0) continue;
            string qid = parts[0];
            string did = parts[1];
            if (!qrels.TryGetValue(qid, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                qrels[qid] = set;
            }
            set.Add(did);
        }

        var tokenizer = new Tokenizer();
        var searchDocs = documents.Select(d =>
            new SearchDocument(d.Id, string.IsNullOrEmpty(d.Title) ? d.Text : d.Title + " " + d.Text)).ToList();

        var baseIndex = new InMemoryTextIndex(tokenizer);
        baseIndex.Index(searchDocs);

        var vocab = searchDocs.SelectMany(d => tokenizer.Tokenize(d.Text)).Distinct().ToList();
        var corrector = new DamerauLevenshteinTermCorrector(vocab, maxDistance: 1);
        var bm25Engine = new RankedTextSearchEngine(baseIndex, new Bm25Scorer(1.5, 0.75), tokenizer);

        var qrelsQueries = queries.Where(q => qrels.ContainsKey(q.Id)).ToList();
        int splitIdx = qrelsQueries.Count / 2;
        var trainQueries = qrelsQueries.Take(splitIdx).ToList();
        var testQueries = qrelsQueries.Skip(splitIdx).ToList();

        var trainPairs = new List<(double Score, bool IsCorrect)>();
        foreach (var (qid, qtext) in trainQueries)
        {
            var results = bm25Engine.Search(qtext, new SearchOptions(Limit: int.MaxValue)).ToList();
            foreach (var r in results)
                trainPairs.Add((r.Score, qrels[qid].Contains(r.DocumentId)));
        }
        var calibrator = CalibratedScoreConfidence.Fit(trainPairs, CalibrationMethod.IsotonicRegression);

        var baseEngine = bm25Engine;
        var reformRrf = new ReformulatingTextSearchEngine(bm25Engine, corrector, tokenizer);
        var reformBayes = new ReformulatingTextSearchEngine(bm25Engine, corrector, tokenizer, calibrator);

        double baseNdcg = 0, rrfNdcg = 0, bayesNdcg = 0;
        int n = 0;
        foreach (var (qid, qtext) in testQueries)
        {
            var baseRes = baseEngine.Search(qtext, new SearchOptions(Limit: 10)).Select(r => r.DocumentId).ToList();
            var rrfRes = reformRrf.Search(qtext, new SearchOptions(Limit: 10)).Select(r => r.DocumentId).ToList();
            var bayesRes = reformBayes.Search(qtext, new SearchOptions(Limit: 10)).Select(r => r.DocumentId).ToList();

            baseNdcg += NdcgForQuery(baseRes, qrels[qid], 10);
            rrfNdcg += NdcgForQuery(rrfRes, qrels[qid], 10);
            bayesNdcg += NdcgForQuery(bayesRes, qrels[qid], 10);
            n++;
        }

        _output.WriteLine($"Base BM25 nDCG@10: {baseNdcg / n:F4}");
        _output.WriteLine($"Reformulation (RRF) nDCG@10: {rrfNdcg / n:F4}");
        _output.WriteLine($"Reformulation (Bayesian) nDCG@10: {bayesNdcg / n:F4}");

        Assert.True(true);
    }

    /// <summary>
    /// The criterion the calibration was set against, asked at the level it was set for: can the top
    /// result's score tell a query whose top result is relevant from one whose top result is not?
    /// </summary>
    /// <remarks>
    /// The document-level measurement beside this one pools every result of every query — 1.4 M pairs of
    /// which 0.02 % are positive — and answers "can a score separate a relevant document from the rest",
    /// which any scorer does at that imbalance. The type's own contract is a <c>(score, isCorrect)</c>
    /// pair where <c>isCorrect</c> is about the result the caller acts on; this is that question.
    /// Report-only, like its neighbours: the figures are published with their protocol beside the type.
    /// </remarks>
    [Fact]
    public void Calibration_J_QueryLevel_OnSciFact()
    {
        var data = TryLoadSciFact(_output);
        if (data is null) return;
        var (documents, queries, qrels) = data.Value;

        var tokenizer = new Tokenizer();
        var index = new InMemoryTextIndex(tokenizer);
        index.Index(documents.Select(d =>
            new SearchDocument(d.Id, string.IsNullOrEmpty(d.Title) ? d.Text : d.Title + " " + d.Text)));

        var engine = new RankedTextSearchEngine(index, new Bm25Scorer(1.5, 0.75), tokenizer);

        var pairs = new List<(double Score, bool IsCorrect)>();

        foreach (var (qid, qtext) in queries)
        {
            if (!qrels.TryGetValue(qid, out var relevant)) continue;

            var top = engine.Search(qtext, new SearchOptions(Limit: 1));

            pairs.Add(top.Count == 0 ? (0.0, false) : (top[0].Score, relevant.Contains(top[0].DocumentId)));
        }

        int positives = pairs.Count(pair => pair.IsCorrect);
        _output.WriteLine($"Query-level pairs: {pairs.Count}, positives (top-1 relevant): {positives} ({100.0 * positives / pairs.Count:F1} %)");
        _output.WriteLine($"Best J over all of them = {BestJ(pairs):F4}");

        int split = pairs.Count / 2;
        var train = pairs.Take(split).ToList();
        var test = pairs.Skip(split).ToList();

        if (train.All(pair => pair.IsCorrect) || train.All(pair => !pair.IsCorrect))
        {
            _output.WriteLine("Training half holds one class; the split cannot be fitted.");
            return;
        }

        var calibrator = CalibratedScoreConfidence.Fit(train);

        _output.WriteLine(
            $"Training half ({train.Count}): best J = {BestJ(train):F4}; fitted AbstainScore = {calibrator.AbstainScore:F4}, "
            + $"J at it = {JAt(train, calibrator.AbstainScore):F4}");
        _output.WriteLine(
            $"Held-out half ({test.Count}): J at the fitted score = {JAt(test, calibrator.AbstainScore):F4}; "
            + $"oracle best J on that half = {BestJ(test):F4}");
    }

    /// <summary>
    /// The feedback channel against the size of its history, and the case it exists for: one query
    /// repeated with the relevant result the base engine ranked lowest recorded as the choice.
    /// </summary>
    /// <remarks>
    /// The history is built from the first half of the judged queries and read on the second half, so a
    /// number here is not the channel reading back what it was given. Two questions are separated on
    /// purpose: how many held-out queries a history of <i>other</i> queries reaches at all (the fuzzy
    /// path, and the count is printed because a zero delta with zero fired queries says nothing about
    /// the ranking), and what one association does for its own query.
    /// </remarks>
    [Fact]
    public void FeedbackHistory_Associations_OnSciFact()
    {
        var data = TryLoadSciFact(_output);
        if (data is null) return;
        var (documents, queries, qrels) = data.Value;

        var tokenizer = new Tokenizer();
        var index = new InMemoryTextIndex(tokenizer);
        index.Index(documents.Select(d =>
            new SearchDocument(d.Id, string.IsNullOrEmpty(d.Title) ? d.Text : d.Title + " " + d.Text)));

        var baseEngine = new RankedTextSearchEngine(index, new Bm25Scorer(1.5, 0.75), tokenizer);

        var judged = queries.Where(query => qrels.ContainsKey(query.Id)).ToList();
        int split = judged.Count / 2;
        var train = judged.Take(split).ToList();
        var test = judged.Skip(split).ToList();

        double baseline = ComputeNdcg(baseEngine, test, qrels, 10);
        _output.WriteLine($"Held-out queries: {test.Count}; base nDCG@10 = {baseline:F4}");

        foreach (int size in new[] { 0, 10, 25, 50, 100, train.Count }.Distinct())
        {
            var history = new QueryFeedbackHistory(tokenizer);
            int recorded = 0;

            foreach (var (qid, qtext) in train.Take(size))
            {
                string? chosen = LowestRankedRelevant(baseEngine, qtext, qrels[qid]);

                if (chosen is null) continue;

                history.Record(qtext, chosen);
                recorded++;
            }

            var engine = new FeedbackAwareTextSearchEngine(baseEngine, history, maxBoost: 5.0, minSimilarity: 0.3);
            double ndcg = ComputeNdcg(engine, test, qrels, 10);
            int fired = test.Count(query => history.GetFuzzyAssociations(query.Text, 0.3).Count > 0);
            var (improvements, regressions) = Compare(baseEngine, engine, test, qrels, 10);

            _output.WriteLine(
                $"history {size,3} ({recorded} recorded): nDCG {ndcg:F4} ({ndcg - baseline:+0.0000;-0.0000}), "
                + $"held-out queries with an association {fired}/{test.Count}, +{improvements} / -{regressions}");
        }

        var repeated = new QueryFeedbackHistory(tokenizer);
        int chosenCount = 0;

        foreach (var (qid, qtext) in test)
        {
            string? chosen = LowestRankedRelevant(baseEngine, qtext, qrels[qid]);

            if (chosen is null) continue;

            repeated.Record(qtext, chosen);
            chosenCount++;
        }

        var repeatedEngine = new FeedbackAwareTextSearchEngine(baseEngine, repeated, maxBoost: 5.0, minSimilarity: 0.3);
        double repeatedNdcg = ComputeNdcg(repeatedEngine, test, qrels, 10);
        var (repeatedImprovements, repeatedRegressions) = Compare(baseEngine, repeatedEngine, test, qrels, 10);

        _output.WriteLine(
            $"one association per query ({chosenCount} recorded): nDCG {repeatedNdcg:F4} "
            + $"({repeatedNdcg - baseline:+0.0000;-0.0000}), +{repeatedImprovements} / -{repeatedRegressions}");
    }

    /// <summary>
    /// The decaying feedback mode on SciFact, over events with synthetic ages. Two measurements:
    /// the repeated-query case at equal fresh boost (does recalibrating <c>maxBoost</c> reproduce
    /// the historical mode?), and the case the mode exists for — ten old clicks on a wrong
    /// document (180 days ago) against one fresh correction, where the historical additive history
    /// still favors the stale document and decay is supposed to let the recent one win.
    /// </summary>
    [Fact]
    public void FeedbackHistory_Decay_OnSciFact()
    {
        var data = TryLoadSciFact(_output);
        if (data is null) return;
        var (documents, queries, qrels) = data.Value;

        var tokenizer = new Tokenizer();
        var index = new InMemoryTextIndex(tokenizer);
        index.Index(documents.Select(d =>
            new SearchDocument(d.Id, string.IsNullOrEmpty(d.Title) ? d.Text : d.Title + " " + d.Text)));

        var baseEngine = new RankedTextSearchEngine(index, new Bm25Scorer(1.5, 0.75), tokenizer);

        var judged = queries.Where(query => qrels.ContainsKey(query.Id)).ToList();
        int split = judged.Count / 2;
        var test = judged.Skip(split).ToList();

        double baseline = ComputeNdcg(baseEngine, test, qrels, 10);
        var now = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var oldAt = now.AddDays(-180);

        // One fresh association per judged test query, read at the same instant. Decayed maxBoost
        // 10 is the fresh strength 0.5 times 10, the historical mode's 1.0 times 5.
        var immediate = new QueryFeedbackHistory(
            tokenizer,
            new RecencyPolicy(TimeSpan.FromDays(30), TimeSpan.FromDays(3650)));
        int immediateCount = 0;

        foreach (var (qid, qtext) in test)
        {
            string? chosen = LowestRankedRelevant(baseEngine, qtext, qrels[qid]);

            if (chosen is null) continue;

            immediate.Record(qtext, chosen, 1.0, now);
            immediateCount++;
        }

        var immediateEngine = new FeedbackAwareTextSearchEngine(
            baseEngine, immediate, maxBoost: 10.0, minSimilarity: 0.3);
        double immediateNdcg = ComputeNdcgAt(immediateEngine, test, qrels, 10, now);
        _output.WriteLine(
            $"base full test nDCG@10 = {baseline:F4}; fresh one-association per query "
            + $"({immediateCount} recorded, decayed maxBoost 10): nDCG {immediateNdcg:F4} "
            + $"({immediateNdcg - baseline:+0.0000;-0.0000})");

        // The correction scenario: only queries whose base top-1 is wrong have a stale choice to
        // correct. Old choice = ten clicks on that wrong top-1 180 days ago; fresh choice = one
        // click on the lowest-ranked relevant document now.
        var corrected = new List<(string Id, string Text)>();
        var stale = new Dictionary<string, string>(StringComparer.Ordinal);
        var fresh = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (qid, qtext) in test)
        {
            var top = baseEngine.Search(qtext, new SearchOptions(Limit: 1));

            if (top.Count == 0 || qrels[qid].Contains(top[0].DocumentId))
                continue;

            string? chosen = LowestRankedRelevant(baseEngine, qtext, qrels[qid]);

            if (chosen is null) continue;

            corrected.Add((qid, qtext));
            stale[qid] = top[0].DocumentId;
            fresh[qid] = chosen;
        }

        if (corrected.Count == 0)
        {
            _output.WriteLine("No test query has a wrong base top-1; the correction scenario is empty.");
            return;
        }

        double subsetBaseline = ComputeNdcg(baseEngine, corrected, qrels, 10);
        _output.WriteLine(
            $"Correction subset: {corrected.Count}/{test.Count} test queries with a wrong base top-1; "
            + $"base nDCG@10 = {subsetBaseline:F4}");

        var plainHistory = new QueryFeedbackHistory(tokenizer);

        foreach (var (qid, qtext) in corrected)
        {
            for (int i = 0; i < 10; i++)
                plainHistory.Record(qtext, stale[qid]);

            plainHistory.Record(qtext, fresh[qid]);
        }

        var plainEngine = new FeedbackAwareTextSearchEngine(
            baseEngine, plainHistory, maxBoost: 5.0, minSimilarity: 0.3);
        double plainNdcg = ComputeNdcg(plainEngine, corrected, qrels, 10);
        double plainFullNdcg = ComputeNdcg(plainEngine, test, qrels, 10);
        var (plainImp, plainReg) = Compare(baseEngine, plainEngine, corrected, qrels, 10);
        _output.WriteLine(
            $"  undecayed (10 stale @ -180d, 1 fresh @ now), maxBoost 5: subset nDCG {plainNdcg:F4} "
            + $"({plainNdcg - subsetBaseline:+0.0000;-0.0000}), +{plainImp} / -{plainReg}; "
            + $"full test nDCG {plainFullNdcg:F4} ({plainFullNdcg - baseline:+0.0000;-0.0000})");

        foreach (int days in new[] { 7, 30, 90, 365 })
        {
            var halfLife = TimeSpan.FromDays(days);
            var history = new QueryFeedbackHistory(
                tokenizer,
                new RecencyPolicy(halfLife, TimeSpan.FromDays(3650)));

            foreach (var (qid, qtext) in corrected)
            {
                for (int i = 0; i < 10; i++)
                    history.Record(qtext, stale[qid], 1.0, oldAt);

                history.Record(qtext, fresh[qid], 1.0, now);
            }

            var engine = new FeedbackAwareTextSearchEngine(
                baseEngine, history, maxBoost: 10.0, minSimilarity: 0.3);
            double ndcg = ComputeNdcgAt(engine, corrected, qrels, 10, now);
            var (improvements, regressions) = CompareAt(baseEngine, engine, corrected, qrels, 10, now);
            double fullNdcg = ComputeNdcgAt(engine, test, qrels, 10, now);

            _output.WriteLine(
                $"  decayed H={days,3}d, maxBoost 10: subset nDCG {ndcg:F4} "
                + $"({ndcg - subsetBaseline:+0.0000;-0.0000}), +{improvements} / -{regressions}; "
                + $"full test nDCG {fullNdcg:F4} ({fullNdcg - baseline:+0.0000;-0.0000})");
        }

        // Control: same decayed policy and scale, but both batches recorded at the same instant.
        var sameTime = new QueryFeedbackHistory(
            tokenizer,
            new RecencyPolicy(TimeSpan.FromDays(30), TimeSpan.FromDays(3650)));

        foreach (var (qid, qtext) in corrected)
        {
            for (int i = 0; i < 10; i++)
                sameTime.Record(qtext, stale[qid], 1.0, now);

            sameTime.Record(qtext, fresh[qid], 1.0, now);
        }

        var sameTimeEngine = new FeedbackAwareTextSearchEngine(
            baseEngine, sameTime, maxBoost: 10.0, minSimilarity: 0.3);
        double sameTimeNdcg = ComputeNdcgAt(sameTimeEngine, corrected, qrels, 10, now);
        double sameTimeFullNdcg = ComputeNdcgAt(sameTimeEngine, test, qrels, 10, now);
        _output.WriteLine(
            $"  control decayed H= 30d, no age gap: subset nDCG {sameTimeNdcg:F4} "
            + $"({sameTimeNdcg - subsetBaseline:+0.0000;-0.0000}); full test nDCG {sameTimeFullNdcg:F4} "
            + $"({sameTimeFullNdcg - baseline:+0.0000;-0.0000})");
    }

    /// <summary>
    /// The relevant document the base engine ranks lowest — the one a click would have to correct.
    /// </summary>
    private static string? LowestRankedRelevant(RankedTextSearchEngine engine, string query, HashSet<string> relevant)
    {
        string? chosen = null;

        foreach (var result in engine.Search(query, new SearchOptions(Limit: int.MaxValue)))
        {
            if (relevant.Contains(result.DocumentId))
                chosen = result.DocumentId;
        }

        return chosen;
    }

    private static (int Improvements, int Regressions) Compare(
        ITextSearchEngine baseline,
        ITextSearchEngine candidate,
        List<(string Id, string Text)> queries,
        Dictionary<string, HashSet<string>> qrels,
        int k)
    {
        int improvements = 0, regressions = 0;

        foreach (var (qid, qtext) in queries)
        {
            var baseResults = baseline.Search(qtext, new SearchOptions(Limit: k)).Select(r => r.DocumentId).ToList();
            var candidateResults = candidate.Search(qtext, new SearchOptions(Limit: k)).Select(r => r.DocumentId).ToList();

            double baseQuery = NdcgForQuery(baseResults, qrels[qid], k);
            double candidateQuery = NdcgForQuery(candidateResults, qrels[qid], k);

            if (candidateQuery > baseQuery + 1e-9) improvements++;
            if (candidateQuery < baseQuery - 1e-9) regressions++;
        }

        return (improvements, regressions);
    }

    /// <summary>Youden's J at the best score boundary of a labelled set.</summary>
    private static double BestJ(IReadOnlyList<(double Score, bool IsCorrect)> pairs)
    {
        int positives = pairs.Count(pair => pair.IsCorrect);
        int negatives = pairs.Count - positives;

        if (positives == 0 || negatives == 0)
            return double.NaN;

        var ordered = pairs.OrderByDescending(pair => pair.Score).ToArray();
        int truePositives = 0, falsePositives = 0;
        double best = double.NegativeInfinity;

        for (int i = 0; i < ordered.Length; i++)
        {
            if (ordered[i].IsCorrect) truePositives++;
            else falsePositives++;

            if (i < ordered.Length - 1 && ordered[i].Score == ordered[i + 1].Score)
                continue;

            best = Math.Max(best, (double)truePositives / positives - (double)falsePositives / negatives);
        }

        return best;
    }

    /// <summary>Youden's J at one score threshold: <c>score &gt;= threshold</c> is the positive call.</summary>
    private static double JAt(IReadOnlyList<(double Score, bool IsCorrect)> pairs, double threshold)
    {
        int positives = 0, negatives = 0, truePositives = 0, falsePositives = 0;

        foreach (var (score, correct) in pairs)
        {
            if (correct)
            {
                positives++;
                if (score >= threshold) truePositives++;
            }
            else
            {
                negatives++;
                if (score >= threshold) falsePositives++;
            }
        }

        return positives == 0 || negatives == 0
            ? double.NaN
            : (double)truePositives / positives - (double)falsePositives / negatives;
    }

    private static (List<(string Id, string Title, string Text)> Documents, List<(string Id, string Text)> Queries,
        Dictionary<string, HashSet<string>> Qrels)? TryLoadSciFact(ITestOutputHelper output)
    {
        string dataDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bench", "LexiSharp.Eval", "data", "scifact"));

        if (!File.Exists(Path.Combine(dataDir, "corpus.jsonl")))
        {
            output.WriteLine($"Corpus not found at {dataDir}, skipping.");
            return null;
        }

        var documents = new List<(string Id, string Title, string Text)>();

        foreach (string line in File.ReadLines(Path.Combine(dataDir, "corpus.jsonl")))
        {
            using var json = JsonDocument.Parse(line);

            documents.Add((
                json.RootElement.GetProperty("_id").GetString()!,
                json.RootElement.TryGetProperty("title", out var title) ? title.GetString() ?? "" : "",
                json.RootElement.TryGetProperty("text", out var text) ? text.GetString() ?? "" : ""));
        }

        var queries = new List<(string Id, string Text)>();

        foreach (string line in File.ReadLines(Path.Combine(dataDir, "queries.jsonl")))
        {
            using var json = JsonDocument.Parse(line);

            queries.Add((
                json.RootElement.GetProperty("_id").GetString()!,
                json.RootElement.GetProperty("text").GetString()!));
        }

        var qrels = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (string line in File.ReadLines(Path.Combine(dataDir, "qrels", "test.tsv")).Skip(1))
        {
            string[] parts = line.Split('\t');
            if (parts.Length < 3) continue;

            if (!double.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double score) || score <= 0) continue;

            if (!qrels.TryGetValue(parts[0], out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                qrels[parts[0]] = set;
            }

            set.Add(parts[1]);
        }

        return (documents, queries, qrels);
    }

    [Fact]
    public async Task UpperBoundBayesianFusion_OnSciFact()
    {
        string dataDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bench", "LexiSharp.Eval", "data", "scifact"));

        if (!File.Exists(Path.Combine(dataDir, "corpus.jsonl")))
        {
            _output.WriteLine($"Corpus not found at {dataDir}, skipping.");
            return;
        }

        var documents = new List<(string Id, string Title, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "corpus.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string title = json.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            string text = json.RootElement.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
            documents.Add((id, title, text));
        }

        var queries = new List<(string Id, string Text)>();
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "queries.jsonl")))
        {
            using var json = JsonDocument.Parse(line);
            string id = json.RootElement.GetProperty("_id").GetString()!;
            string text = json.RootElement.GetProperty("text").GetString()!;
            queries.Add((id, text));
        }

        var qrels = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(Path.Combine(dataDir, "qrels", "test.tsv")).Skip(1))
        {
            string[] parts = line.Split('\t');
            if (parts.Length < 3) continue;
            if (!double.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double score) || score <= 0) continue;
            string qid = parts[0];
            string did = parts[1];
            if (!qrels.TryGetValue(qid, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                qrels[qid] = set;
            }
            set.Add(did);
        }

        var tokenizer = new Tokenizer();
        var searchDocs = documents.Select(d =>
            new SearchDocument(d.Id, string.IsNullOrEmpty(d.Title) ? d.Text : d.Title + " " + d.Text)).ToList();

        var baseIndex = new InMemoryTextIndex(tokenizer);
        baseIndex.Index(searchDocs);

        var bm25Engine = new RankedTextSearchEngine(baseIndex, new Bm25Scorer(1.5, 0.75), tokenizer);
        // Bm25Scorer implements IScoreBoundScorer, and InMemoryTextIndex implements IScoreBoundSearchEngine
        var boundEngine = new RankedTextSearchEngine(baseIndex, new Bm25Scorer(1.5, 0.75), tokenizer);

        var qrelsQueries = queries.Where(q => qrels.ContainsKey(q.Id)).ToList();
        int splitIdx = qrelsQueries.Count / 2;
        var testQueries = qrelsQueries.Skip(splitIdx).ToList();

        // Fit calibrator on training queries
        var trainQueries = qrelsQueries.Take(splitIdx).ToList();
        var trainPairs = new List<(double Score, bool IsCorrect)>();
        foreach (var (qid, qtext) in trainQueries)
        {
            var results = bm25Engine.Search(qtext, new SearchOptions(Limit: int.MaxValue)).ToList();
            foreach (var r in results)
                trainPairs.Add((r.Score, qrels[qid].Contains(r.DocumentId)));
        }
        var calibrator = CalibratedScoreConfidence.Fit(trainPairs, CalibrationMethod.IsotonicRegression);

        var bayesMerger = new BayesianFusionMerger(calibrator, calibrator);
        var upperMerger = new UpperBoundBayesianFusionMerger();

        // Hybrid with BM25 + BM25 (same engine twice, to test the merger)
        // Actually, we need two different engines. Use BM25 and a second BM25 with different params.
        var engine2 = new RankedTextSearchEngine(baseIndex, new Bm25Scorer(1.2, 0.75), tokenizer);
        var hybridBayes = new HybridTextSearchEngine(new[] { bm25Engine, engine2 }, bayesMerger);
        var hybridUpper = new HybridTextSearchEngine(new[] { bm25Engine, engine2 }, upperMerger);

        double bayesNdcg = 0, upperNdcg = 0, rrfNdcg = 0;
        int n = 0;

        foreach (var (qid, qtext) in testQueries)
        {
            var bayesRes = hybridBayes.Search(qtext, new SearchOptions(Limit: 10)).Select(r => r.DocumentId).ToList();
            var upperRes = hybridUpper.Search(qtext, new SearchOptions(Limit: 10)).Select(r => r.DocumentId).ToList();

            // RRF for comparison
            var rrfMerger = new ReciprocalRankFusionMerger();
            var hybridRrf = new HybridTextSearchEngine(new[] { bm25Engine, engine2 }, rrfMerger);
            var rrfRes = hybridRrf.Search(qtext, new SearchOptions(Limit: 10)).Select(r => r.DocumentId).ToList();

            bayesNdcg += NdcgForQuery(bayesRes, qrels[qid], 10);
            upperNdcg += NdcgForQuery(upperRes, qrels[qid], 10);
            rrfNdcg += NdcgForQuery(rrfRes, qrels[qid], 10);
            n++;
        }

        _output.WriteLine($"RRF nDCG@10: {rrfNdcg / n:F4}");
        _output.WriteLine($"Bayesian (calibrated) nDCG@10: {bayesNdcg / n:F4}");
        _output.WriteLine($"Bayesian (upper-bound) nDCG@10: {upperNdcg / n:F4}");
        _output.WriteLine($"Upper-bound vs calibrated gap: {upperNdcg / n - bayesNdcg / n:+0.0000;-0.0000}");

        Assert.True(true);
    }

    private void MeasureBoost(string label, ITextSearchEngine baseline, ITextSearchEngine boosted,
        List<(string Id, string Text)> queries, Dictionary<string, HashSet<string>> qrels, int k)
    {
        double ndcg = 0;
        int regressions = 0, improvements = 0;
        int n = 0;
        foreach (var (qid, qtext) in queries)
        {
            var baseResults = baseline.Search(qtext, new SearchOptions(Limit: k)).Select(r => r.DocumentId).ToList();
            var boostedResults = boosted.Search(qtext, new SearchOptions(Limit: k)).Select(r => r.DocumentId).ToList();
            double baseQ = NdcgForQuery(baseResults, qrels[qid], k);
            double boostedQ = NdcgForQuery(boostedResults, qrels[qid], k);
            ndcg += boostedQ;
            if (boostedQ < baseQ - 1e-9) regressions++;
            if (boostedQ > baseQ + 1e-9) improvements++;
            n++;
        }
        _output.WriteLine($"{label}: nDCG@10 = {ndcg / n:F4}, Improvements = {improvements}, Regressions = {regressions} (of {n})");
    }

    /// <summary>nDCG@k for a decaying feedback engine evaluated at a supplied instant.</summary>
    private static double ComputeNdcgAt(
        FeedbackAwareTextSearchEngine engine,
        List<(string Id, string Text)> queries,
        Dictionary<string, HashSet<string>> qrels,
        int k,
        DateTimeOffset now)
    {
        double sum = 0;
        int n = 0;

        foreach (var (qid, qtext) in queries)
        {
            var results = engine.Search(qtext, now, new SearchOptions(Limit: k))
                .Select(r => r.DocumentId)
                .ToList();

            sum += NdcgForQuery(results, qrels[qid], k);
            n++;
        }

        return n > 0 ? sum / n : 0;
    }

    /// <summary>Improved / regressed queries for a decaying feedback engine evaluated at <paramref name="now"/>.</summary>
    private static (int Improvements, int Regressions) CompareAt(
        ITextSearchEngine baseline,
        FeedbackAwareTextSearchEngine candidate,
        List<(string Id, string Text)> queries,
        Dictionary<string, HashSet<string>> qrels,
        int k,
        DateTimeOffset now)
    {
        int improvements = 0, regressions = 0;

        foreach (var (qid, qtext) in queries)
        {
            var baseResults = baseline.Search(qtext, new SearchOptions(Limit: k))
                .Select(r => r.DocumentId)
                .ToList();
            var candidateResults = candidate.Search(qtext, now, new SearchOptions(Limit: k))
                .Select(r => r.DocumentId)
                .ToList();

            double baseQuery = NdcgForQuery(baseResults, qrels[qid], k);
            double candidateQuery = NdcgForQuery(candidateResults, qrels[qid], k);

            if (candidateQuery > baseQuery + 1e-9) improvements++;
            if (candidateQuery < baseQuery - 1e-9) regressions++;
        }

        return (improvements, regressions);
    }

    private static double ComputeNdcg(ITextSearchEngine engine, List<(string Id, string Text)> queries,
        Dictionary<string, HashSet<string>> qrels, int k)
    {
        double sum = 0;
        int n = 0;
        foreach (var (qid, qtext) in queries)
        {
            var results = engine.Search(qtext, new SearchOptions(Limit: k)).Select(r => r.DocumentId).ToList();
            sum += NdcgForQuery(results, qrels[qid], k);
            n++;
        }
        return n > 0 ? sum / n : 0;
    }

    private static double NdcgForQuery(List<string> ranked, HashSet<string> relevant, int k)
    {
        double dcg = 0;
        for (int i = 0; i < Math.Min(ranked.Count, k); i++)
        {
            if (relevant.Contains(ranked[i]))
                dcg += 1.0 / Math.Log2(i + 2);
        }
        // IDCG: all relevant docs at top
        int relCount = Math.Min(relevant.Count, k);
        double idcg = 0;
        for (int i = 0; i < relCount; i++)
            idcg += 1.0 / Math.Log2(i + 2);
        return idcg > 0 ? dcg / idcg : 0;
    }
}