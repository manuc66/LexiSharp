using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LexiSharp.Classification;
using LexiSharp.Core;

namespace LexiSharp.Eval;

/// <summary>The outcome of one classifier on one labelled split.</summary>
internal sealed record ClassificationMetrics(
    string Method,
    int Documents,
    double Accuracy,
    double MacroF1,
    ConfidenceInterval Accuracy95,
    ConfidenceInterval MacroF195,
    double AverageQuestions,
    TimeSpan TrainTime,
    TimeSpan PredictTime,
    IReadOnlyDictionary<string, double> PerClassF1,
    string PredictionHash,
    IReadOnlyList<string?> Predictions);

/// <summary>McNemar's paired comparison of two classifiers on the same test split.</summary>
internal sealed record McNemarResult(
    string Baseline,
    string Candidate,
    int BaselineOnly,
    int CandidateOnly,
    double PValue);

/// <summary>Stratified k-fold estimates on the training split.</summary>
internal sealed record CrossValidationMetrics(
    string Method,
    int Folds,
    double AccuracyMean,
    double AccuracyStd,
    double MacroF1Mean,
    double MacroF1Std);

/// <summary>One winning-probability threshold: what it covers and how precise it is there.</summary>
internal sealed record CoveragePoint(
    double Threshold,
    int Covered,
    int Total,
    double Coverage,
    double Precision);

/// <summary>A precision-at-coverage curve and the threshold recommended for a coverage target.</summary>
internal sealed record CoverageReport(
    string Method,
    IReadOnlyList<CoveragePoint> Points,
    CoveragePoint Recommended);

/// <summary>A stratified fit/validation split of a labelled corpus.</summary>
internal sealed record ClassificationSplit(
    IReadOnlyList<ClassificationDocument> Fit,
    IReadOnlyList<ClassificationDocument> Validation);

/// <summary>The calibration lane's figures for the linear model.</summary>
internal sealed record CalibrationMetrics(
    string Method,
    double Temperature,
    double LogLoss,
    double CalibratedLogLoss,
    double Brier,
    double CalibratedBrier);

/// <summary>One point of the forest's tuning grid.</summary>
internal sealed record ForestCandidate(int MaxDepth, double FeatureSubset, int MinDocumentsPerLeaf);

/// <summary>The grid point the validation split chose, and the score it won with.</summary>
internal sealed record TunedForest(
    ForestCandidate Candidate,
    double ValidationAccuracy,
    double ValidationMacroF1);

/// <summary>One point of the linear model's tuning grid.</summary>
internal sealed record LinearCandidate(int Epochs, double LearningRate, double L2);

/// <summary>The linear grid point the validation split chose, and the score it won with.</summary>
internal sealed record TunedLinear(
    LinearCandidate Candidate,
    double ValidationAccuracy,
    double ValidationMacroF1);

/// <summary>
/// Trains and scores the two classifiers on a labelled corpus. The measurement is deliberately
/// the same for both: accuracy and macro-F1 over the test split, with training and prediction time
/// kept apart. The tree also reports how many questions a test document answered on average.
/// </summary>
internal static class ClassificationEvaluation
{
    /// <summary>
    /// Splits a labelled corpus into fit and validation, stratified by category and deterministic
    /// for a seed. The test split is never an argument here: a tuner that can see it is not a
    /// held-out measurement.
    /// </summary>
    /// <param name="documents">The training corpus to split.</param>
    /// <param name="validationFraction">Share of each category kept for validation, in (0, 1).</param>
    /// <param name="seed">Fixed seed for the shuffle.</param>
    public static ClassificationSplit HoldOut(
        IReadOnlyList<ClassificationDocument> documents,
        double validationFraction,
        int seed = 7)
    {
        ArgumentNullException.ThrowIfNull(documents);

        if (validationFraction <= 0 || validationFraction >= 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(validationFraction),
                "The validation fraction must be in (0, 1).");
        }

        var fit = new List<ClassificationDocument>(documents.Count);
        var validation = new List<ClassificationDocument>();
        var random = new Random(seed); // NOSONAR:S2245 (fixed seed: the split is part of the reproduction)

        foreach (var group in documents
                     .GroupBy(document => document.Category, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var ordered = group.OrderBy(document => document.Id, StringComparer.Ordinal).ToList();

            for (int i = ordered.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (ordered[i], ordered[j]) = (ordered[j], ordered[i]);
            }

            int validationCount = (int)Math.Round(
                ordered.Count * validationFraction,
                MidpointRounding.AwayFromZero);

            // A category with one document cannot be on both sides; it stays in fit rather than
            // making the validation split lie about a class it never saw.
            validationCount = ordered.Count >= 2
                ? Math.Clamp(validationCount, 1, ordered.Count - 1)
                : 0;

            for (int i = 0; i < ordered.Count; i++)
                (i < validationCount ? validation : fit).Add(ordered[i]);
        }

        return new ClassificationSplit(fit, validation);
    }

    /// <summary>
    /// Splits a labelled corpus into a chronological fit prefix and validation suffix, stratified
    /// by category. Within each category, documents are ordered by <see cref="ClassificationDocument.Timestamp"/>
    /// (oldest first), then by ordinal <see cref="ClassificationDocument.Id"/>; the latest
    /// <paramref name="validationFraction"/> documents are held out. Every document must carry a
    /// parsed timestamp: the prepared 20 Newsgroups archive strips the <c>Date</c> header, so a
    /// caller that sees missing timestamps must not mistake an ordinal fallback for chronology.
    /// </summary>
    /// <param name="documents">The training corpus to split.</param>
    /// <param name="validationFraction">Share of each category kept for validation, in (0, 1).</param>
    public static ClassificationSplit ChronologicalHoldOut(
        IReadOnlyList<ClassificationDocument> documents,
        double validationFraction)
    {
        ArgumentNullException.ThrowIfNull(documents);

        if (validationFraction <= 0 || validationFraction >= 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(validationFraction),
                "The validation fraction must be in (0, 1).");
        }

        int missing = documents.Count(document => document.Timestamp is null);
        if (missing > 0)
        {
            throw new InvalidOperationException(
                $"Chronological split needs a parsed Date header on every document; {missing}/{documents.Count} are missing.");
        }

        return SplitByKey(
            documents,
            validationFraction,
            document => document.Timestamp!.Value,
            document => document.Id);
    }

    /// <summary>
    /// Splits a labelled corpus by the numeric article id at the end of <see cref="ClassificationDocument.Id"/>,
    /// stratified by category. This is an explicit proxy for time when the corpus artifact has no
    /// <c>Date</c> headers: later article numbers in a newsgroup's local sequence are treated as
    /// later, and the split is named article-order rather than chronological everywhere it is reported.
    /// </summary>
    /// <param name="documents">The training corpus to split.</param>
    /// <param name="validationFraction">Share of each category kept for validation, in (0, 1).</param>
    public static ClassificationSplit ArticleOrderHoldOut(
        IReadOnlyList<ClassificationDocument> documents,
        double validationFraction)
    {
        ArgumentNullException.ThrowIfNull(documents);

        if (validationFraction <= 0 || validationFraction >= 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(validationFraction),
                "The validation fraction must be in (0, 1).");
        }

        return SplitByKey(
            documents,
            validationFraction,
            document => ArticleNumber(document.Id),
            document => document.Id);
    }

    private static int ArticleNumber(string id)
    {
        int slash = id.LastIndexOf('/');
        string name = slash >= 0 ? id[(slash + 1)..] : id;

        return int.TryParse(
            name,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out int number)
            ? number
            : int.MaxValue;
    }

    private static ClassificationSplit SplitByKey<TKey>(
        IReadOnlyList<ClassificationDocument> documents,
        double validationFraction,
        Func<ClassificationDocument, TKey> key,
        Func<ClassificationDocument, string> tieBreak)
        where TKey : IComparable<TKey>
    {
        var fit = new List<ClassificationDocument>(documents.Count);
        var validation = new List<ClassificationDocument>();

        foreach (var group in documents
                     .GroupBy(document => document.Category, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var ordered = group
                .OrderBy(key)
                .ThenBy(tieBreak, StringComparer.Ordinal)
                .ToList();

            int validationCount = (int)Math.Round(
                ordered.Count * validationFraction,
                MidpointRounding.AwayFromZero);

            validationCount = ordered.Count >= 2
                ? Math.Clamp(validationCount, 1, ordered.Count - 1)
                : 0;

            for (int i = 0; i < ordered.Count; i++)
            {
                if (i < ordered.Count - validationCount)
                    fit.Add(ordered[i]);
                else
                    validation.Add(ordered[i]);
            }
        }

        return new ClassificationSplit(fit, validation);
    }

    /// <summary>
    /// Picks the candidate with the highest score; ties are broken by the ordinal key so the
    /// selection is deterministic. The score is the caller's validation metric, never a test one.
    /// </summary>
    public static T SelectBest<T>(
        IReadOnlyList<(T Candidate, double Score)> candidates,
        Func<T, string> key)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(key);

        if (candidates.Count == 0)
            throw new ArgumentException("At least one candidate is required.", nameof(candidates));

        var best = candidates[0];

        for (int i = 1; i < candidates.Count; i++)
        {
            var candidate = candidates[i];

            bool better = candidate.Score > best.Score + 1e-12
                || (Math.Abs(candidate.Score - best.Score) <= 1e-12
                    && string.CompareOrdinal(key(candidate.Candidate), key(best.Candidate)) < 0);

            if (better)
                best = candidate;
        }

        return best.Candidate;
    }

    /// <summary>
    /// Trains the forest on the fit split and scores every candidate on the validation split, then
    /// returns the best one. The test split is deliberately absent from the signature.
    /// </summary>
    public static TunedForest TuneForest(
        IReadOnlyList<ClassificationDocument> fit,
        IReadOnlyList<ClassificationDocument> validation,
        IReadOnlyList<ForestCandidate> candidates,
        RandomForestOptions baseOptions)
    {
        ArgumentNullException.ThrowIfNull(fit);
        ArgumentNullException.ThrowIfNull(validation);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(baseOptions);

        if (candidates.Count == 0)
            throw new ArgumentException("At least one candidate is required.", nameof(candidates));

        var scored = new List<(ForestCandidate Candidate, double Score)>(candidates.Count);
        var measured = new Dictionary<ForestCandidate, ClassificationMetrics>(candidates.Count);

        foreach (var candidate in candidates)
        {
            var options = baseOptions with
            {
                MaxDepth = candidate.MaxDepth,
                FeatureSubsetFraction = candidate.FeatureSubset,
                MinDocumentsPerLeaf = candidate.MinDocumentsPerLeaf,
            };

            var metrics = MeasureRandomForest(fit, validation, options);
            scored.Add((candidate, metrics.Accuracy));
            measured[candidate] = metrics;
        }

        ForestCandidate best = SelectBest(scored, CandidateKey);
        ClassificationMetrics bestMetrics = measured[best];

        return new TunedForest(best, bestMetrics.Accuracy, bestMetrics.MacroF1);
    }

    private static string CandidateKey(ForestCandidate candidate) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{candidate.MaxDepth:D2}|{candidate.FeatureSubset:F2}|{candidate.MinDocumentsPerLeaf:D2}");

    /// <summary>
    /// Trains the linear model on the fit split and scores every candidate on the validation split,
    /// then returns the best one. The test split is deliberately absent from the signature.
    /// </summary>
    public static TunedLinear TuneLinear(
        IReadOnlyList<ClassificationDocument> fit,
        IReadOnlyList<ClassificationDocument> validation,
        IReadOnlyList<LinearCandidate> candidates,
        LinearClassifierOptions baseOptions,
        Func<LinearClassifierOptions, ITextClassifier> factory)
    {
        ArgumentNullException.ThrowIfNull(fit);
        ArgumentNullException.ThrowIfNull(validation);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(baseOptions);
        ArgumentNullException.ThrowIfNull(factory);

        if (candidates.Count == 0)
            throw new ArgumentException("At least one candidate is required.", nameof(candidates));

        var scored = new List<(LinearCandidate Candidate, double Score)>(candidates.Count);
        var measured = new Dictionary<LinearCandidate, ClassificationMetrics>(candidates.Count);

        foreach (LinearCandidate candidate in candidates)
        {
            var options = baseOptions with
            {
                Epochs = candidate.Epochs,
                LearningRate = candidate.LearningRate,
                L2 = candidate.L2,
            };

            ClassificationMetrics metrics = MeasureClassifier(
                "Linear", fit, validation, () => factory(options), confidence: false);
            scored.Add((candidate, metrics.Accuracy));
            measured[candidate] = metrics;
        }

        LinearCandidate best = SelectBest(scored, LinearKey);
        ClassificationMetrics bestMetrics = measured[best];

        return new TunedLinear(best, bestMetrics.Accuracy, bestMetrics.MacroF1);
    }

    private static string LinearKey(LinearCandidate candidate) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{candidate.Epochs:D3}|{candidate.LearningRate:F3}|{candidate.L2:G3}");

    public static ClassificationMetrics MeasureNaiveBayes(
        IReadOnlyList<ClassificationDocument> train,
        IReadOnlyList<ClassificationDocument> test)
    {
        var classifier = new NaiveBayesClassifier();

        var trainTime = Stopwatch.StartNew();
        classifier.Train(train.Select(ToSearchDocument));
        trainTime.Stop();

        var predictTime = Stopwatch.StartNew();
        var predictions = new string?[test.Count];

        for (int i = 0; i < test.Count; i++)
            predictions[i] = classifier.PredictBest(test[i].Text);

        predictTime.Stop();

        return Score("Naive Bayes", test, predictions, double.NaN, trainTime.Elapsed, predictTime.Elapsed);
    }

    public static ClassificationMetrics MeasureDecisionTree(
        IReadOnlyList<ClassificationDocument> train,
        IReadOnlyList<ClassificationDocument> test,
        DecisionTreeOptions options)
    {
        var classifier = new DecisionTreeClassifier(options: options);

        var trainTime = Stopwatch.StartNew();
        classifier.Train(train.Select(ToSearchDocument));
        trainTime.Stop();

        var predictTime = Stopwatch.StartNew();
        var predictions = new string?[test.Count];
        long questions = 0;

        for (int i = 0; i < test.Count; i++)
        {
            var explanation = classifier.Explain(test[i].Text);
            predictions[i] = explanation?.Outcome.Category;
            questions += explanation?.Path.Count ?? 0;
        }

        predictTime.Stop();

        double averageQuestions = test.Count == 0 ? double.NaN : (double)questions / test.Count;

        return Score(
            "Decision tree",
            test,
            predictions,
            averageQuestions,
            trainTime.Elapsed,
            predictTime.Elapsed);
    }

    /// <summary>
    /// Fits a temperature on a validation slice of the train split, then measures the raw and
    /// calibrated log-loss and Brier of the full-train model on test. The test split is never used
    /// to fit the temperature.
    /// </summary>
    public static CalibrationMetrics MeasureCalibration(
        string method,
        IReadOnlyList<ClassificationDocument> train,
        IReadOnlyList<ClassificationDocument> test,
        double validationFraction,
        Func<ITextClassifier> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        var split = HoldOut(train, validationFraction);
        var validationModel = factory();
        validationModel.Train(split.Fit.Select(ToSearchDocument));

        var validationSamples = split.Validation
            .Select(document => new CalibrationSample(
                validationModel.Predict(document.Text, limit: int.MaxValue),
                document.Category))
            .ToList();
        var calibrator = TemperatureCalibrator.Fit(validationSamples);

        var testModel = factory();
        testModel.Train(train.Select(ToSearchDocument));

        var testSamples = test
            .Select(document => new CalibrationSample(
                testModel.Predict(document.Text, limit: int.MaxValue),
                document.Category))
            .ToList();

        var (logLoss, brier) = CalibrationScore(testSamples, calibrator: null);
        var (calibratedLogLoss, calibratedBrier) = CalibrationScore(testSamples, calibrator);

        return new CalibrationMetrics(
            method,
            calibrator.Temperature,
            logLoss,
            calibratedLogLoss,
            brier,
            calibratedBrier);
    }

    public static CalibrationMetrics MeasureLinearCalibration(
        IReadOnlyList<ClassificationDocument> train,
        IReadOnlyList<ClassificationDocument> test,
        LinearClassifierOptions options,
        double validationFraction) =>
        MeasureCalibration(
            "Linear",
            train,
            test,
            validationFraction,
            () => new LinearClassifier(options: options));

    internal static (double LogLoss, double Brier) CalibrationScore(
        IReadOnlyList<CalibrationSample> samples,
        TemperatureCalibrator? calibrator)
    {
        double logLoss = 0;
        double brier = 0;
        int count = 0;

        foreach (var sample in samples)
        {
            IReadOnlyList<ClassificationResult> distribution = calibrator is null
                ? sample.Distribution
                : calibrator.Calibrate(sample.Distribution);

            double actual = 0;
            double brierSum = 0;

            foreach (var result in distribution)
            {
                double probability = Math.Max(result.Probability, 1e-12);
                bool isActual = result.Category == sample.Actual;

                if (isActual)
                    actual = probability;

                double target = isActual ? 1 : 0;
                double difference = probability - target;
                brierSum += difference * difference;
            }

            if (actual <= 0)
                continue;

            logLoss -= Math.Log(actual);
            brier += brierSum;
            count++;
        }

        return count == 0 ? (0, 0) : (logLoss / count, brier / count);
    }

    public static ClassificationMetrics MeasureClassifier(
        string method,
        IReadOnlyList<ClassificationDocument> train,
        IReadOnlyList<ClassificationDocument> test,
        Func<ITextClassifier> factory,
        bool confidence = true)
    {
        ArgumentNullException.ThrowIfNull(factory);

        var classifier = factory();

        var trainTime = Stopwatch.StartNew();
        classifier.Train(train.Select(ToSearchDocument));
        trainTime.Stop();

        var predictTime = Stopwatch.StartNew();
        var predictions = new string?[test.Count];

        for (int i = 0; i < test.Count; i++)
            predictions[i] = classifier.PredictBest(test[i].Text);

        predictTime.Stop();

        return Score(
            method,
            test,
            predictions,
            double.NaN,
            trainTime.Elapsed,
            predictTime.Elapsed,
            confidence);
    }

    public static ClassificationMetrics MeasureLinear(
        IReadOnlyList<ClassificationDocument> train,
        IReadOnlyList<ClassificationDocument> test,
        LinearClassifierOptions options) =>
        MeasureClassifier(
            "Linear",
            train,
            test,
            () => new LinearClassifier(options: options));

    public static ClassificationMetrics MeasureRandomForest(
        IReadOnlyList<ClassificationDocument> train,
        IReadOnlyList<ClassificationDocument> test,
        RandomForestOptions options)
    {
        var classifier = new RandomForestClassifier(options: options);

        var trainTime = Stopwatch.StartNew();
        classifier.Train(train.Select(ToSearchDocument));
        trainTime.Stop();

        var predictTime = Stopwatch.StartNew();
        var predictions = new string?[test.Count];

        for (int i = 0; i < test.Count; i++)
            predictions[i] = classifier.PredictBest(test[i].Text);

        predictTime.Stop();

        return Score("Random forest", test, predictions, double.NaN, trainTime.Elapsed, predictTime.Elapsed);
    }

    /// <summary>Scores predictions against labels, including the macro-F1 over the labels present.</summary>
    internal static ClassificationMetrics Score(
        string method,
        IReadOnlyList<ClassificationDocument> test,
        IReadOnlyList<string?> predictions,
        double averageQuestions,
        TimeSpan trainTime,
        TimeSpan predictTime,
        bool confidence = true)
    {
        if (test.Count != predictions.Count)
            throw new ArgumentException("One prediction is required per test document.", nameof(predictions));

        string[] categories = test
            .Select(document => document.Category)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(category => category, StringComparer.Ordinal)
            .ToArray();

        var truePositive = new Dictionary<string, int>(StringComparer.Ordinal);
        var falsePositive = new Dictionary<string, int>(StringComparer.Ordinal);
        var falseNegative = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (string category in categories)
        {
            truePositive[category] = 0;
            falsePositive[category] = 0;
            falseNegative[category] = 0;
        }

        int correct = 0;

        for (int i = 0; i < test.Count; i++)
        {
            string actual = test[i].Category;
            string? predicted = predictions[i];

            if (string.Equals(actual, predicted, StringComparison.Ordinal))
            {
                correct++;
                truePositive[actual]++;
                continue;
            }

            falseNegative[actual]++;

            if (predicted is not null && falsePositive.ContainsKey(predicted))
                falsePositive[predicted]++;
        }

        double macroF1 = 0;
        var perClassF1 = new Dictionary<string, double>(categories.Length, StringComparer.Ordinal);

        foreach (string category in categories)
        {
            int tp = truePositive[category];
            int fp = falsePositive[category];
            int fn = falseNegative[category];
            double precision = tp + fp == 0 ? 0 : (double)tp / (tp + fp);
            double recall = tp + fn == 0 ? 0 : (double)tp / (tp + fn);
            double f1 = precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
            perClassF1[category] = f1;
            macroF1 += f1;
        }

        if (categories.Length > 0)
            macroF1 /= categories.Length;

        double accuracy = test.Count == 0 ? 0 : (double)correct / test.Count;
        BootstrapIntervals intervals = confidence
            ? ClassificationStatistics.Bootstrap(test, predictions)
            : new BootstrapIntervals(
                new ConfidenceInterval(accuracy, accuracy),
                new ConfidenceInterval(macroF1, macroF1));

        return new ClassificationMetrics(
            method,
            test.Count,
            accuracy,
            macroF1,
            intervals.Accuracy,
            intervals.MacroF1,
            averageQuestions,
            trainTime,
            predictTime,
            perClassF1,
            HashPredictions(test, predictions),
            predictions);
    }

    /// <summary>
    /// McNemar's test on the paired correctness of two classifiers: only the documents they
    /// disagree on contribute, which is the right comparison for two models scored on one split.
    /// The p-value is the chi-square 1 df approximation with continuity correction.
    /// </summary>
    public static McNemarResult McNemar(
        IReadOnlyList<ClassificationDocument> test,
        IReadOnlyList<string?> baseline,
        IReadOnlyList<string?> candidate,
        string baselineName,
        string candidateName)
    {
        ArgumentNullException.ThrowIfNull(test);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        if (test.Count != baseline.Count || test.Count != candidate.Count)
            throw new ArgumentException("One prediction is required per test document.");

        int baselineOnly = 0;
        int candidateOnly = 0;

        for (int i = 0; i < test.Count; i++)
        {
            bool baselineCorrect = string.Equals(baseline[i], test[i].Category, StringComparison.Ordinal);
            bool candidateCorrect = string.Equals(candidate[i], test[i].Category, StringComparison.Ordinal);

            if (baselineCorrect && !candidateCorrect)
                baselineOnly++;
            else if (!baselineCorrect && candidateCorrect)
                candidateOnly++;
        }

        int discordant = baselineOnly + candidateOnly;
        double pValue = discordant == 0
            ? 1.0
            : Math.Clamp(
                Erfc(Math.Sqrt(Math.Pow(Math.Abs(baselineOnly - candidateOnly) - 1, 2) / discordant / 2)),
                0.0,
                1.0);

        return new McNemarResult(baselineName, candidateName, baselineOnly, candidateOnly, pValue);
    }

    /// <summary>
    /// Sweeps the winning probability and reports precision over the documents each threshold
    /// covers. The recommended threshold is the one with the highest precision among thresholds
    /// that still cover at least <paramref name="minimumCoverage"/> of the test split; ties go to
    /// the wider coverage.
    /// </summary>
    /// <param name="method">The model name, for the report.</param>
    /// <param name="train">The training split; the model is fitted on it.</param>
    /// <param name="test">The held-out split.</param>
    /// <param name="factory">Builds the model to measure.</param>
    /// <param name="minimumCoverage">The share of documents the recommendation must cover, in (0, 1].</param>
    /// <returns>The curve and the recommendation.</returns>
    public static CoverageReport MeasureCoverage(
        string method,
        IReadOnlyList<ClassificationDocument> train,
        IReadOnlyList<ClassificationDocument> test,
        Func<ITextClassifier> factory,
        double minimumCoverage = 0.5)
    {
        ArgumentNullException.ThrowIfNull(factory);

        var model = factory();
        model.Train(train.Select(ToSearchDocument));

        return MeasureCoverage(
            method,
            test,
            text => model.Predict(text, limit: int.MaxValue),
            minimumCoverage);
    }

    /// <summary>
    /// Sweeps the winning probability over already-computed distributions. Exposed separately so a
    /// caller can feed calibrated distributions without retraining.
    /// </summary>
    /// <param name="method">The model name, for the report.</param>
    /// <param name="test">The held-out split.</param>
    /// <param name="predict">Returns the full distribution for a text.</param>
    /// <param name="minimumCoverage">The share of documents the recommendation must cover, in (0, 1].</param>
    /// <returns>The curve and the recommendation.</returns>
    public static CoverageReport MeasureCoverage(
        string method,
        IReadOnlyList<ClassificationDocument> test,
        Func<string, IReadOnlyList<ClassificationResult>> predict,
        double minimumCoverage = 0.5)
    {
        ArgumentNullException.ThrowIfNull(test);
        ArgumentNullException.ThrowIfNull(predict);

        if (!double.IsFinite(minimumCoverage) || minimumCoverage <= 0 || minimumCoverage > 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minimumCoverage),
                "The coverage target must be greater than 0 and at most 1.");
        }

        int total = test.Count;

        if (total == 0)
        {
            var empty = new CoveragePoint(1, 0, 0, 0, 0);
            return new CoverageReport(method, new[] { empty }, empty);
        }

        var outcomes = CollectOutcomes(test, predict);
        var points = BuildCurve(outcomes, total);
        CoveragePoint recommended = Recommend(outcomes, total, minimumCoverage) ?? points[0];

        return new CoverageReport(method, points, recommended);
    }

    private static (double Probability, bool Correct)[] CollectOutcomes(
        IReadOnlyList<ClassificationDocument> test,
        Func<string, IReadOnlyList<ClassificationResult>> predict)
    {
        var outcomes = new (double Probability, bool Correct)[test.Count];

        for (int i = 0; i < test.Count; i++)
        {
            IReadOnlyList<ClassificationResult> distribution = predict(test[i].Text);
            double probability = distribution.Count > 0 ? distribution[0].Probability : 0;
            bool correct = distribution.Count > 0
                && string.Equals(distribution[0].Category, test[i].Category, StringComparison.Ordinal);
            outcomes[i] = (probability, correct);
        }

        Array.Sort(outcomes, static (left, right) => right.Probability.CompareTo(left.Probability));
        return outcomes;
    }

    private static List<CoveragePoint> BuildCurve(
        (double Probability, bool Correct)[] outcomes,
        int total)
    {
        var points = new List<CoveragePoint>(11);

        for (int step = 0; step <= 10; step++)
        {
            double threshold = step / 10.0;
            int covered = 0;
            int correct = 0;

            foreach (var outcome in outcomes)
            {
                if (outcome.Probability < threshold)
                    continue;

                covered++;
                correct += outcome.Correct ? 1 : 0;
            }

            points.Add(new CoveragePoint(
                threshold,
                covered,
                total,
                (double)covered / total,
                covered == 0 ? 0 : (double)correct / covered));
        }

        return points;
    }

    private static CoveragePoint? Recommend(
        (double Probability, bool Correct)[] outcomes,
        int total,
        double minimumCoverage)
    {
        CoveragePoint? recommended = null;
        int covered = 0;
        int correct = 0;
        int index = 0;

        while (index < total)
        {
            double probability = outcomes[index].Probability;
            int next = index;

            while (next < total && outcomes[next].Probability == probability)
            {
                covered++;
                correct += outcomes[next].Correct ? 1 : 0;
                next++;
            }

            double coverage = (double)covered / total;

            if (coverage + 1e-12 >= minimumCoverage)
            {
                var point = new CoveragePoint(
                    probability,
                    covered,
                    total,
                    coverage,
                    (double)correct / covered);

                if (recommended is null
                    || point.Precision > recommended.Precision + 1e-12
                    || (Math.Abs(point.Precision - recommended.Precision) <= 1e-12
                        && point.Coverage > recommended.Coverage))
                {
                    recommended = point;
                }
            }

            index = next;
        }

        return recommended;
    }

    /// <summary>
    /// Stratified k-fold cross-validation on the training split. The test split is not an
    /// argument: the folds estimate what the model would do on unseen data, and the test remains
    /// the one held-out measurement.
    /// </summary>
    public static CrossValidationMetrics CrossValidate(
        string method,
        IReadOnlyList<ClassificationDocument> train,
        int folds,
        Func<ITextClassifier> factory)
    {
        ArgumentNullException.ThrowIfNull(train);
        ArgumentNullException.ThrowIfNull(factory);

        if (folds < 2)
            throw new ArgumentOutOfRangeException(nameof(folds), "At least two folds are required.");

        int[] foldOf = AssignFolds(train, folds);
        var accuracies = new double[folds];
        var macros = new double[folds];

        for (int fold = 0; fold < folds; fold++)
        {
            var fit = new List<ClassificationDocument>();
            var validation = new List<ClassificationDocument>();

            for (int i = 0; i < train.Count; i++)
                (foldOf[i] == fold ? validation : fit).Add(train[i]);

            var metrics = MeasureClassifier(method, fit, validation, factory, confidence: false);
            accuracies[fold] = metrics.Accuracy;
            macros[fold] = metrics.MacroF1;
        }

        return new CrossValidationMetrics(
            method,
            folds,
            Mean(accuracies),
            StandardDeviation(accuracies),
            Mean(macros),
            StandardDeviation(macros));
    }

    private static int[] AssignFolds(IReadOnlyList<ClassificationDocument> train, int folds)
    {
        var foldOf = new int[train.Count];
        var random = new Random(7); // NOSONAR:S2245 (fixed seed: the folds are part of the reproduction)

        foreach (var group in train
                     .Select((document, index) => (document, index))
                     .GroupBy(pair => pair.document.Category, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var indices = group
                .Select(pair => pair.index)
                .OrderBy(index => train[index].Id, StringComparer.Ordinal)
                .ToList();

            for (int i = indices.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (indices[i], indices[j]) = (indices[j], indices[i]);
            }

            for (int i = 0; i < indices.Count; i++)
                foldOf[indices[i]] = i % folds;
        }

        return foldOf;
    }

    private static double Mean(double[] values) => values.Average();

    private static double StandardDeviation(double[] values)
    {
        if (values.Length < 2)
            return 0;

        double mean = values.Average();
        double sum = 0;

        foreach (double value in values)
            sum += (value - mean) * (value - mean);

        return Math.Sqrt(sum / (values.Length - 1));
    }

    /// <summary>A stable hash of the ordered predictions, for the pin.</summary>
    internal static string HashPredictions(
        IReadOnlyList<ClassificationDocument> test,
        IReadOnlyList<string?> predictions)
    {
        if (test.Count != predictions.Count)
            throw new ArgumentException("One prediction is required per test document.", nameof(predictions));

        var builder = new StringBuilder(test.Count * 24);

        for (int i = 0; i < test.Count; i++)
        {
            builder.Append(test[i].Id)
                .Append('\t')
                .Append(predictions[i] ?? "<none>")
                .Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>The complementary error function, for the chi-square 1 df tail.</summary>
    private static double Erfc(double x)
    {
        double z = Math.Abs(x);
        double t = 1.0 / (1.0 + (0.5 * z));

        // Horner form: one addition per coefficient, and no mixed-operator ambiguity.
        double polynomial = -0.82215223 + (t * 0.17087277);
        polynomial = 1.48851587 + (t * polynomial);
        polynomial = -1.13520398 + (t * polynomial);
        polynomial = 0.27886807 + (t * polynomial);
        polynomial = -0.18628806 + (t * polynomial);
        polynomial = 0.09678418 + (t * polynomial);
        polynomial = 0.37409196 + (t * polynomial);
        polynomial = 1.00002368 + (t * polynomial);

        double result = t * Math.Exp(-(z * z) - 1.26551223 + (t * polynomial));

        return x >= 0 ? result : 2.0 - result;
    }

    private static SearchDocument ToSearchDocument(ClassificationDocument document) =>
        new(document.Id, document.Text, Category: document.Category);
}
