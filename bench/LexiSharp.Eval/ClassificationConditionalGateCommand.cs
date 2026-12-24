using System.Diagnostics;
using System.Globalization;

using LexiSharp.Classification;
using LexiSharp.Core;

namespace LexiSharp.Eval;

/// <summary>One row of the conditional-gate experiment.</summary>
internal sealed record ConditionalGateRow(string Name, double Accuracy, string Detail);

/// <summary>
/// The <c>classification-conditional-gate</c> verb: conditional oracle per category (estimated on
/// out-of-fold predictions and confirmed on outer validation), a category-specific Linear+TM logit
/// gate, separate temperature calibration of Linear and TM, and simple confidence/margin gates.
/// Official test split is never evaluated.
/// </summary>
internal static class ClassificationConditionalGateCommand
{
    private static readonly int[] DefaultSeeds = [7, 11, 42, 99, 123];

    private static readonly double[] AlphaGrid =
        [0, 0.05, 0.1, 0.15, 0.2, 0.25, 0.3, 0.35, 0.4, 0.45, 0.5, 0.6, 0.7, 0.8, 0.9, 1.0, 1.25, 1.5, 2.0];

    private static readonly double[] ThresholdGrid =
        [0, 0.05, 0.1, 0.15, 0.2, 0.25, 0.3, 0.35, 0.4, 0.45, 0.5, 0.55, 0.6, 0.65, 0.7, 0.75, 0.8, 0.85, 0.9, 0.95];

    public static async Task<int> RunAsync(string[] args)
    {
        var options = new CommandOptions();

        if (!TryParse(args, options))
            return 2;

        ClassificationCorpus corpus = await TwentyNewsgroups.LoadOrDownloadAsync(
            options.DataBaseDir,
            limit: null,
            options.TextMode);

        List<ClassificationDocument> train = TakePerClass(corpus.Train, options.PerClass);

        if (train.Count == 0)
        {
            Console.Error.WriteLine("classification-conditional-gate: the selected split is empty.");
            return 2;
        }

        string[] categories = corpus.Categories.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var categoryIndex = new Dictionary<string, int>(categories.Length, StringComparer.Ordinal);

        for (int i = 0; i < categories.Length; i++)
            categoryIndex[categories[i]] = i;

        ClassificationSplit outer = ClassificationEvaluation.HoldOut(train, options.ValidationFraction);

        if (outer.Fit.Count == 0 || outer.Validation.Count == 0)
        {
            Console.Error.WriteLine("classification-conditional-gate: the selected split is too small.");
            return 2;
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"20 Newsgroups ({corpus.Name}): {outer.Fit.Count} fit, {outer.Validation.Count} validation, {categories.Length} categories; official test is not evaluated."));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Gate protocol: {options.Folds}-fold OOF Linear/TM on fit; all gate weights and temperatures fit on OOF; outer validation read once per seed; gate = log p_linear + alpha_c * log p_tm."));
        Console.WriteLine($"Seeds: {string.Join(',', options.Seeds)}");
        Console.WriteLine();

        var rows = new List<ConditionalGateRow>();
        var oofOracle = new CategoryOracleAccumulator(categories);
        var outerOracle = new CategoryOracleAccumulator(categories);
        var alphaSums = new double[categories.Length];
        double[] temperatureLinear = new double[options.Seeds.Length];
        double[] temperatureTm = new double[options.Seeds.Length];
        double[] outerLogLossLinearBefore = new double[options.Seeds.Length];
        double[] outerLogLossLinearAfter = new double[options.Seeds.Length];
        double[] outerLogLossTmBefore = new double[options.Seeds.Length];
        double[] outerLogLossTmAfter = new double[options.Seeds.Length];
        int significantRawWins = 0;
        int significantCalibratedWins = 0;

        for (int seedIndex = 0; seedIndex < options.Seeds.Length; seedIndex++)
        {
            int seed = options.Seeds[seedIndex];
            var watch = Stopwatch.StartNew();
            (double[][] linearOof, double[][] tmOof) = ComputeOutOfFold(
                outer.Fit,
                options.Folds,
                seed,
                categoryIndex,
                categories.Length);
            long oofMs = watch.ElapsedMilliseconds;

            var linear = new LinearClassifier(options: new LinearClassifierOptions { Seed = seed });
            linear.Train(outer.Fit.Select(ToDocument));

            var tm = new TsetlinMachineClassifier(
                options: TsetlinMachineOptions.Default with { Seed = seed });
            tm.Train(outer.Fit.Select(ToDocument));

            double[][] linearOuter = PredictAll(linear, outer.Validation, categoryIndex, categories.Length);
            double[][] tmOuter = PredictAll(tm, outer.Validation, categoryIndex, categories.Length);

            // OOF temperatures, applied only as scaling of log-probabilities.
            double tLinear = FitTemperature(linearOof, outer.Fit, categories, categoryIndex);
            double tTm = FitTemperature(tmOof, outer.Fit, categories, categoryIndex);
            temperatureLinear[seedIndex] = tLinear;
            temperatureTm[seedIndex] = tTm;

            double[][] linearOofCal = ApplyTemperature(linearOof, tLinear);
            double[][] tmOofCal = ApplyTemperature(tmOof, tTm);
            double[][] linearOuterCal = ApplyTemperature(linearOuter, tLinear);
            double[][] tmOuterCal = ApplyTemperature(tmOuter, tTm);

            outerLogLossLinearBefore[seedIndex] = LogLoss(linearOuter, outer.Validation, categoryIndex, categories.Length);
            outerLogLossLinearAfter[seedIndex] = LogLoss(linearOuterCal, outer.Validation, categoryIndex, categories.Length);
            outerLogLossTmBefore[seedIndex] = LogLoss(tmOuter, outer.Validation, categoryIndex, categories.Length);
            outerLogLossTmAfter[seedIndex] = LogLoss(tmOuterCal, outer.Validation, categoryIndex, categories.Length);

            bool[] linearMask = CorrectMask(linearOuter, outer.Validation, categoryIndex);
            bool[] tmMask = CorrectMask(tmOuter, outer.Validation, categoryIndex);

            // Conditional oracle accumulators: OOF first, outer for confirmation only.
            AccumulateOracle(oofOracle, linearOof, tmOof, outer.Fit, categoryIndex);
            AccumulateOracle(outerOracle, linearOuter, tmOuter, outer.Validation, categoryIndex);

            // A. Category gate, raw and calibrated.
            (double[] alphaRaw, double oofAccRaw) = TuneCategoryGate(
                linearOof,
                tmOof,
                outer.Fit,
                categoryIndex);
            bool[] gateRawMask = EvaluateCategoryGate(
                linearOuter,
                tmOuter,
                outer.Validation,
                categoryIndex,
                alphaRaw);
            (double[] alphaCal, double oofAccCal) = TuneCategoryGate(
                linearOofCal,
                tmOofCal,
                outer.Fit,
                categoryIndex);
            bool[] gateCalMask = EvaluateCategoryGate(
                linearOuterCal,
                tmOuterCal,
                outer.Validation,
                categoryIndex,
                alphaCal);

            for (int c = 0; c < categories.Length; c++)
                alphaSums[c] += alphaRaw[c];

            // B. Low-confidence and low-margin gates, thresholds tuned on OOF.
            int[] actualOof = outer.Fit.Select(document => categoryIndex[document.Category]).ToArray();
            double[] confidenceOof = new double[outer.Fit.Count];
            double[] marginOof = new double[outer.Fit.Count];

            for (int i = 0; i < outer.Fit.Count; i++)
                ConfidenceAndMargin(linearOof[i], out confidenceOof[i], out marginOof[i]);

            double confidenceThreshold = TuneThresholdGate(
                confidenceOof,
                actualOof,
                linearOof,
                tmOof,
                categoryIndex,
                categories.Length);
            double marginThreshold = TuneThresholdGate(
                marginOof,
                actualOof,
                linearOof,
                tmOof,
                categoryIndex,
                categories.Length);

            double[] confidenceOuter = new double[outer.Validation.Count];
            double[] marginOuter = new double[outer.Validation.Count];

            for (int i = 0; i < outer.Validation.Count; i++)
                ConfidenceAndMargin(linearOuter[i], out confidenceOuter[i], out marginOuter[i]);

            bool[] confidenceMask = ThresholdGateMask(
                confidenceOuter,
                confidenceThreshold,
                linearMask,
                tmMask);
            bool[] marginMask = ThresholdGateMask(
                marginOuter,
                marginThreshold,
                linearMask,
                tmMask);

            int oracleCorrect = 0;

            for (int i = 0; i < outer.Validation.Count; i++)
            {
                if (linearMask[i] || tmMask[i])
                    oracleCorrect++;
            }

            double count = outer.Validation.Count;
            double linearAccuracy = CountTrue(linearMask) / count;
            double tmAccuracy = CountTrue(tmMask) / count;
            double oracleAccuracy = oracleCorrect / count;
            double gateRawAccuracy = CountTrue(gateRawMask) / count;
            double gateCalAccuracy = CountTrue(gateCalMask) / count;
            double confidenceAccuracy = CountTrue(confidenceMask) / count;
            double marginAccuracy = CountTrue(marginMask) / count;
            (int betterRaw, int worseRaw, double pRaw) = McNemar(linearMask, gateRawMask);
            (int betterCal, int worseCal, double pCal) = McNemar(linearMask, gateCalMask);

            if (betterRaw > worseRaw && pRaw < 0.05)
                significantRawWins++;

            if (betterCal > worseCal && pCal < 0.05)
                significantCalibratedWins++;

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"seed {seed}: Linear {linearAccuracy:F4} | TM {tmAccuracy:F4} | Oracle {oracleAccuracy:F4} | " +
                $"CatGate raw OOF={oofAccRaw:F4} outer={gateRawAccuracy:F4} (p={pRaw:0.0000}); " +
                $"calibrated OOF={oofAccCal:F4} outer={gateCalAccuracy:F4} (p={pCal:0.0000})"));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  temps Linear={tLinear:F3} TM={tTm:F3}; outer logloss Linear {outerLogLossLinearBefore[seedIndex]:F4}->{outerLogLossLinearAfter[seedIndex]:F4}, " +
                $"TM {outerLogLossTmBefore[seedIndex]:F4}->{outerLogLossTmAfter[seedIndex]:F4}; " +
                $"confidence gate T<{confidenceThreshold:F2} acc={confidenceAccuracy:F4}; margin gate T<{marginThreshold:F2} acc={marginAccuracy:F4}; " +
                $"raw alpha nonzero={alphaRaw.Count(a => a > 0)}/{alphaRaw.Length}, oof ms={oofMs}"));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  McNemar raw gate better={betterRaw} worse={worseRaw} p={pRaw:0.0000}; " +
                $"calibrated gate better={betterCal} worse={worseCal} p={pCal:0.0000}; total {watch.ElapsedMilliseconds} ms"));

            rows.Add(new ConditionalGateRow("Linear", linearAccuracy, string.Empty));
            rows.Add(new ConditionalGateRow("TM", tmAccuracy, string.Empty));
            rows.Add(new ConditionalGateRow("CatGateRaw", gateRawAccuracy, $"p={pRaw:0.0000}"));
            rows.Add(new ConditionalGateRow("CatGateCal", gateCalAccuracy, $"p={pCal:0.0000}"));
            rows.Add(new ConditionalGateRow("ConfGate", confidenceAccuracy, $"T<{confidenceThreshold:F2}"));
            rows.Add(new ConditionalGateRow("MarginGate", marginAccuracy, $"T<{marginThreshold:F2}"));
            rows.Add(new ConditionalGateRow("Oracle", oracleAccuracy, string.Empty));
        }

        Console.WriteLine();
        PrintSummary(rows, alphaSums, categories, options.Seeds.Length);
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Temperatures mean: Linear={temperatureLinear.Average():F3}, TM={temperatureTm.Average():F3}; " +
            $"outer logloss Linear={outerLogLossLinearBefore.Average():F4}->{outerLogLossLinearAfter.Average():F4}, " +
            $"TM={outerLogLossTmBefore.Average():F4}->{outerLogLossTmAfter.Average():F4}"));
        Console.WriteLine($"Significant CategoryGate raw wins: {significantRawWins}/{options.Seeds.Length}; calibrated: {significantCalibratedWins}/{options.Seeds.Length}");
        Console.WriteLine($"Mean alpha positive categories: {string.Join(", ", alphaSums.Select((sum, i) => (sum / options.Seeds.Length, Name: categories[i])).Where(item => item.Item1 > 0.05).OrderByDescending(item => item.Item1).Take(8).Select(item => $"{item.Name}={item.Item1:F2}"))}");
        Console.WriteLine("OOF conditional oracle per category (aggregated over seeds):");
        oofOracle.Print();
        Console.WriteLine("Outer validation conditional oracle per category (confirmation):");
        outerOracle.Print();
        Console.WriteLine($"({options.Seeds.Length} seed(s); validation only, no official test evaluation)");
        return 0;
    }

    private static void PrintSummary(
        List<ConditionalGateRow> rows,
        double[] alphaSums,
        string[] categories,
        int seeds)
    {
        Console.WriteLine($"{"mode",-12} {"mean acc",10} {"detail",20}");
        Console.WriteLine(new string('-', 44));

        foreach (string name in new[] { "Linear", "TM", "CatGateRaw", "CatGateCal", "ConfGate", "MarginGate", "Oracle" })
        {
            List<ConditionalGateRow> group = rows.Where(row => row.Name == name).ToList();
            double accuracy = group.Average(row => row.Accuracy);
            string detail = name == "CatGateRaw" || name == "CatGateCal"
                ? string.Join("; ", group.Select(row => row.Detail))
                : string.Empty;
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{name,-12} {accuracy,10:F4} {detail,20}"));
        }

        Console.WriteLine($"({seeds} seed(s); validation only, no official test evaluation)");
    }

    private static void AccumulateOracle(
        CategoryOracleAccumulator accumulator,
        double[][] linear,
        double[][] tm,
        IReadOnlyList<ClassificationDocument> documents,
        Dictionary<string, int> categoryIndex)
    {
        for (int i = 0; i < documents.Count; i++)
        {
            int actual = categoryIndex[documents[i].Category];
            int linearBest = ArgMax(linear[i]);
            int tmBest = ArgMax(tm[i]);
            bool linearRight = linearBest == actual;
            bool tmRight = tmBest == actual;
            accumulator.Add(actual, linearRight, tmRight, linearBest != tmBest);
        }
    }

    private sealed class CategoryOracleAccumulator
    {
        private readonly string[] _categories;
        private readonly int[] _documents;
        private readonly int[] _fixes;
        private readonly int[] _breaks;
        private readonly int[] _bothWrong;
        private readonly int[] _disagree;

        public CategoryOracleAccumulator(string[] categories)
        {
            _categories = categories;
            _documents = new int[categories.Length];
            _fixes = new int[categories.Length];
            _breaks = new int[categories.Length];
            _bothWrong = new int[categories.Length];
            _disagree = new int[categories.Length];
        }

        public void Add(int actual, bool linearRight, bool tmRight, bool disagree)
        {
            _documents[actual]++;

            if (!linearRight && tmRight)
                _fixes[actual]++;
            else if (linearRight && !tmRight)
                _breaks[actual]++;
            else if (!linearRight && !tmRight)
                _bothWrong[actual]++;

            if (disagree)
                _disagree[actual]++;
        }

        public void Print()
        {
            Console.WriteLine($"{"category",-24} {"docs",7} {"fixes",6} {"breaks",7} {"bothW",6} {"TMprec|Lwrong",13} {"disagree",9}");
            Console.WriteLine(new string('-', 82));

            for (int c = 0; c < _categories.Length; c++)
            {
                int linearWrong = _fixes[c] + _bothWrong[c];
                double precision = linearWrong == 0 ? 0 : (double)_fixes[c] / linearWrong;
                double disagree = _documents[c] == 0 ? 0 : (double)_disagree[c] / _documents[c];
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{_categories[c],-24} {_documents[c],7} {_fixes[c],6} {_breaks[c],7} {_bothWrong[c],6} " +
                    $"{precision,13:F3} {disagree,9:P1}"));
            }
        }
    }

    private static (double[] Alphas, double OofAccuracy) TuneCategoryGate(
        double[][] linearProbs,
        double[][] tmProbs,
        IReadOnlyList<ClassificationDocument> documents,
        Dictionary<string, int> categoryIndex)
    {
        int n = documents.Count;
        int categoryCount = linearProbs[0].Length;
        double[][] linearLog = LogProbabilities(linearProbs);
        double[][] tmLog = LogProbabilities(tmProbs);
        int[] actual = new int[n];

        for (int i = 0; i < n; i++)
            actual[i] = categoryIndex[documents[i].Category];

        double[] alphas = new double[categoryCount];
        double[] scores = new double[categoryCount];

        for (int pass = 0; pass < 2; pass++)
        {
            for (int c = 0; c < categoryCount; c++)
            {
                double[] bestOtherScores = new double[n];
                int[] bestOther = new int[n];

                for (int i = 0; i < n; i++)
                {
                    int best = -1;
                    double bestScore = double.NegativeInfinity;

                    for (int k = 0; k < categoryCount; k++)
                    {
                        if (k == c)
                            continue;

                        double score = linearLog[i][k] + (alphas[k] * tmLog[i][k]);

                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = k;
                        }
                    }

                    bestOtherScores[i] = bestScore;
                    bestOther[i] = best;
                }

                double bestAlpha = alphas[c];
                int bestCorrect = -1;

                foreach (double candidate in AlphaGrid)
                {
                    int correct = 0;

                    for (int i = 0; i < n; i++)
                    {
                        double score = linearLog[i][c] + (candidate * tmLog[i][c]);
                        int predicted = score > bestOtherScores[i]
                            || (Math.Abs(score - bestOtherScores[i]) <= 1e-12 && c < bestOther[i])
                            ? c
                            : bestOther[i];

                        if (predicted == actual[i])
                            correct++;
                    }

                    if (correct > bestCorrect || (correct == bestCorrect && candidate < bestAlpha - 1e-12))
                    {
                        bestCorrect = correct;
                        bestAlpha = candidate;
                    }
                }

                alphas[c] = bestAlpha;
            }
        }

        int finalCorrect = 0;

        for (int i = 0; i < n; i++)
        {
            int best = 0;
            double bestScore = double.NegativeInfinity;
            double[] row = new double[categoryCount];

            for (int c = 0; c < categoryCount; c++)
            {
                row[c] = linearLog[i][c] + (alphas[c] * tmLog[i][c]);
                if (row[c] > bestScore)
                {
                    bestScore = row[c];
                    best = c;
                }
            }

            if (best == actual[i])
                finalCorrect++;
        }

        return (alphas, n == 0 ? 0 : (double)finalCorrect / n);
    }

    private static bool[] EvaluateCategoryGate(
        double[][] linearProbs,
        double[][] tmProbs,
        IReadOnlyList<ClassificationDocument> documents,
        Dictionary<string, int> categoryIndex,
        double[] alphas)
    {
        int n = documents.Count;
        int categoryCount = linearProbs[0].Length;
        double[][] linearLog = LogProbabilities(linearProbs);
        double[][] tmLog = LogProbabilities(tmProbs);
        var mask = new bool[n];

        for (int i = 0; i < n; i++)
        {
            int best = 0;
            double bestScore = double.NegativeInfinity;

            for (int c = 0; c < categoryCount; c++)
            {
                double score = linearLog[i][c] + (alphas[c] * tmLog[i][c]);

                if (score > bestScore)
                {
                    bestScore = score;
                    best = c;
                }
            }

            mask[i] = best == categoryIndex[documents[i].Category];
        }

        return mask;
    }

    private static double[][] LogProbabilities(double[][] probabilities)
    {
        var result = new double[probabilities.Length][];

        for (int i = 0; i < probabilities.Length; i++)
        {
            var row = new double[probabilities[i].Length];

            for (int c = 0; c < row.Length; c++)
                row[c] = Math.Log(Math.Max(probabilities[i][c], 1e-12));

            result[i] = row;
        }

        return result;
    }

    private static double FitTemperature(
        double[][] probabilities,
        IReadOnlyList<ClassificationDocument> documents,
        string[] categories,
        Dictionary<string, int> categoryIndex)
    {
        var samples = new List<CalibrationSample>(documents.Count);

        for (int i = 0; i < documents.Count; i++)
        {
            var distribution = new List<ClassificationResult>(categories.Length);

            for (int c = 0; c < categories.Length; c++)
                distribution.Add(new ClassificationResult(categories[c], probabilities[i][c]));

            samples.Add(new CalibrationSample(distribution, documents[i].Category));
        }

        return TemperatureCalibrator.Fit(samples).Temperature;
    }

    private static double[][] ApplyTemperature(double[][] probabilities, double temperature)
    {
        if (Math.Abs(temperature - 1.0) <= 1e-12)
            return probabilities;

        var result = new double[probabilities.Length][];

        for (int i = 0; i < probabilities.Length; i++)
        {
            var row = new double[probabilities[i].Length];
            double sum = 0;

            for (int c = 0; c < row.Length; c++)
            {
                double value = Math.Pow(Math.Max(probabilities[i][c], 1e-12), 1.0 / temperature);
                row[c] = value;
                sum += value;
            }

            for (int c = 0; c < row.Length; c++)
                row[c] /= sum;

            result[i] = row;
        }

        return result;
    }

    private static double LogLoss(
        double[][] probabilities,
        IReadOnlyList<ClassificationDocument> documents,
        Dictionary<string, int> categoryIndex,
        int categoryCount)
    {
        double loss = 0;

        for (int i = 0; i < documents.Count; i++)
        {
            int actual = categoryIndex[documents[i].Category];
            loss -= Math.Log(Math.Max(probabilities[i][actual], 1e-12));
        }

        return documents.Count == 0 ? 0 : loss / documents.Count;
    }

    private static void ConfidenceAndMargin(double[] probabilities, out double confidence, out double margin)
    {
        double top1 = double.NegativeInfinity;
        double top2 = double.NegativeInfinity;

        foreach (double probability in probabilities)
        {
            if (probability > top1)
            {
                top2 = top1;
                top1 = probability;
            }
            else if (probability > top2)
            {
                top2 = probability;
            }
        }

        confidence = top1;
        margin = top1 - top2;
    }

    private static double TuneThresholdGate(
        double[] signal,
        int[] actual,
        double[][] linearProbs,
        double[][] tmProbs,
        Dictionary<string, int> categoryIndex,
        int categoryCount)
    {
        double bestThreshold = 0;
        int bestCorrect = -1;

        for (int i = 0; i < linearProbs.Length; i++)
        {
            if (ArgMax(linearProbs[i]) == actual[i])
                bestCorrect++;
        }

        foreach (double threshold in ThresholdGrid)
        {
            if (threshold <= 0)
                continue;

            int correct = 0;

            for (int i = 0; i < linearProbs.Length; i++)
            {
                int predicted = signal[i] < threshold
                    ? ArgMax(tmProbs[i])
                    : ArgMax(linearProbs[i]);

                if (predicted == actual[i])
                    correct++;
            }

            if (correct > bestCorrect)
            {
                bestCorrect = correct;
                bestThreshold = threshold;
            }
        }

        return bestThreshold;
    }

    private static bool[] ThresholdGateMask(
        double[] signal,
        double threshold,
        bool[] linearMask,
        bool[] tmMask)
    {
        var mask = new bool[linearMask.Length];

        for (int i = 0; i < mask.Length; i++)
            mask[i] = threshold > 0 && signal[i] < threshold ? tmMask[i] : linearMask[i];

        return mask;
    }

    private static (double[][] Linear, double[][] Tm) ComputeOutOfFold(
        IReadOnlyList<ClassificationDocument> fit,
        int folds,
        int seed,
        Dictionary<string, int> categoryIndex,
        int categoryCount)
    {
        int[] foldOf = StratifiedFolds(fit, folds);
        var linearResult = new double[fit.Count][];
        var tmResult = new double[fit.Count][];

        for (int fold = 0; fold < folds; fold++)
        {
            var foldTrain = new List<SearchDocument>();
            var foldEval = new List<ClassificationDocument>();
            var foldEvalIndices = new List<int>();

            for (int i = 0; i < fit.Count; i++)
            {
                if (foldOf[i] == fold)
                {
                    foldEval.Add(fit[i]);
                    foldEvalIndices.Add(i);
                }
                else
                {
                    foldTrain.Add(ToDocument(fit[i]));
                }
            }

            if (foldEval.Count == 0)
                continue;

            var linear = new LinearClassifier(options: new LinearClassifierOptions { Seed = seed });
            linear.Train(foldTrain);
            double[][] linearScores = PredictAll(linear, foldEval, categoryIndex, categoryCount);

            var tm = new TsetlinMachineClassifier(
                options: TsetlinMachineOptions.Default with { Seed = seed });
            tm.Train(foldTrain);
            double[][] tmScores = PredictAll(tm, foldEval, categoryIndex, categoryCount);

            for (int i = 0; i < foldEval.Count; i++)
            {
                int index = foldEvalIndices[i];
                linearResult[index] = linearScores[i];
                tmResult[index] = tmScores[i];
            }
        }

        return (linearResult, tmResult);
    }

    private static double[][] PredictAll(
        ITextClassifier model,
        IReadOnlyList<ClassificationDocument> documents,
        Dictionary<string, int> categoryIndex,
        int categoryCount)
    {
        var result = new double[documents.Count][];

        for (int i = 0; i < documents.Count; i++)
        {
            var scores = new double[categoryCount];

            foreach (ClassificationResult prediction in model.Predict(documents[i].Text, limit: int.MaxValue))
            {
                if (categoryIndex.TryGetValue(prediction.Category, out int index))
                    scores[index] = prediction.Probability;
            }

            result[i] = scores;
        }

        return result;
    }

    private static bool[] CorrectMask(
        double[][] scores,
        IReadOnlyList<ClassificationDocument> documents,
        Dictionary<string, int> categoryIndex)
    {
        var mask = new bool[documents.Count];

        for (int i = 0; i < documents.Count; i++)
            mask[i] = ArgMax(scores[i]) == categoryIndex[documents[i].Category];

        return mask;
    }

    private static int CountTrue(bool[] mask)
    {
        int count = 0;

        foreach (bool value in mask)
        {
            if (value)
                count++;
        }

        return count;
    }

    private static int ArgMax(double[] scores)
    {
        int best = 0;

        for (int i = 1; i < scores.Length; i++)
        {
            if (scores[i] > scores[best])
                best = i;
        }

        return best;
    }

    private static int[] StratifiedFolds(IReadOnlyList<ClassificationDocument> documents, int folds)
    {
        var foldOf = new int[documents.Count];

        foreach (var group in documents
                     .Select((document, index) => (document, index))
                     .GroupBy(item => item.document.Category, StringComparer.Ordinal))
        {
            int position = 0;

            foreach (var item in group.OrderBy(entry => entry.document.Id, StringComparer.Ordinal))
            {
                foldOf[item.index] = position % folds;
                position++;
            }
        }

        return foldOf;
    }

    private static (int Better, int Worse, double PValue) McNemar(bool[] baseline, bool[] candidate)
    {
        int baselineOnly = 0;
        int candidateOnly = 0;

        for (int i = 0; i < baseline.Length; i++)
        {
            if (baseline[i] && !candidate[i])
                baselineOnly++;
            else if (!baseline[i] && candidate[i])
                candidateOnly++;
        }

        int discordant = baselineOnly + candidateOnly;

        if (discordant == 0)
            return (0, 0, 1.0);

        int tail = Math.Min(baselineOnly, candidateOnly);
        double term = discordant * Math.Log(0.5);
        double logSum = term;

        for (int k = 0; k < tail; k++)
        {
            term += Math.Log((discordant - k) / (double)(k + 1));
            logSum = LogAdd(logSum, term);
        }

        double p = Math.Min(1.0, 2.0 * Math.Exp(logSum));
        return (candidateOnly, baselineOnly, p);
    }

    private static double LogAdd(double a, double b)
    {
        if (a == double.NegativeInfinity)
            return b;

        if (b == double.NegativeInfinity)
            return a;

        return Math.Max(a, b) + Math.Log(1.0 + Math.Exp(-Math.Abs(a - b)));
    }

    private static List<ClassificationDocument> TakePerClass(
        IReadOnlyList<ClassificationDocument> documents,
        int perClass)
    {
        if (perClass <= 0)
            return documents.ToList();

        var selected = new List<ClassificationDocument>();

        foreach (var group in documents
                     .GroupBy(document => document.Category, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            selected.AddRange(group
                .OrderBy(document => document.Id, StringComparer.Ordinal)
                .Take(perClass));
        }

        return selected;
    }

    private static SearchDocument ToDocument(ClassificationDocument document) =>
        new(document.Id, document.Text, Category: document.Category);

    private static bool TryParse(string[] args, CommandOptions options)
    {
        var seeds = new List<int>();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--data" when i + 1 < args.Length:
                    options.DataBaseDir = args[++i];
                    break;

                case "--per-class" when i + 1 < args.Length
                    && CommandParsing.TryNonNegativeInt(args[i + 1], out int perClass):
                    options.PerClass = perClass;
                    i++;
                    break;

                case "--validation" when i + 1 < args.Length
                    && CommandParsing.TryFraction(args[i + 1], out double validationFraction):
                    options.ValidationFraction = validationFraction;
                    i++;
                    break;

                case "--folds" when i + 1 < args.Length
                    && CommandParsing.TryPositiveInt(args[i + 1], out int folds):
                    options.Folds = folds;
                    i++;
                    break;

                case "--text" when i + 1 < args.Length
                    && CommandParsing.TryTextMode(args[i + 1], out ClassificationTextMode mode):
                    options.TextMode = mode;
                    i++;
                    break;

                case "--seeds" when i + 1 < args.Length:
                    i++;
                    seeds.Clear();

                    foreach (string part in args[i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!CommandParsing.TryNonNegativeInt(part, out int seed))
                        {
                            Console.Error.WriteLine("classification-conditional-gate: --seeds expects comma-separated non-negative integers.");
                            return false;
                        }

                        seeds.Add(seed);
                    }

                    if (seeds.Count == 0)
                    {
                        Console.Error.WriteLine("classification-conditional-gate: --seeds needs at least one seed.");
                        return false;
                    }

                    break;

                default:
                    Console.Error.WriteLine($"classification-conditional-gate: unknown or invalid argument '{args[i]}'.");
                    return false;
            }
        }

        if (seeds.Count > 0)
            options.Seeds = [.. seeds];

        return true;
    }

    private sealed class CommandOptions
    {
        public string DataBaseDir { get; set; } = Path.Combine(AppContext.BaseDirectory, "../../../data");

        public int PerClass { get; set; }

        public double ValidationFraction { get; set; } = 0.15;

        public int Folds { get; set; } = 3;

        public ClassificationTextMode TextMode { get; set; } = ClassificationTextMode.SubjectAndBody;

        public int[] Seeds { get; set; } = DefaultSeeds;
    }
}
