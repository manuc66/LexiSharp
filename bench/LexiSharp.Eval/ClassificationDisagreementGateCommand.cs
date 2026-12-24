using System.Diagnostics;
using System.Globalization;

using LexiSharp.Classification;
using LexiSharp.Core;

namespace LexiSharp.Eval;

/// <summary>One row of the disagreement-gate experiment.</summary>
internal sealed record DisagreementGateRow(string Name, double Accuracy, string Detail);

/// <summary>
/// The <c>classification-disagreement-gate</c> verb: only when Linear and the Tsetlin Machine
/// disagree, a binary L2-regularized logistic gate (predicted classes with partial pooling,
/// calibrated confidences/margins/entropies) decides whether to keep Linear or choose TM.
/// Gate config/threshold are selected on cross-validated OOF disagreement scores; the outer
/// validation holdout is read once per seed and the test split is never evaluated.
/// </summary>
internal static class ClassificationDisagreementGateCommand
{
    private static readonly int[] DefaultSeeds = [7, 11, 42, 99, 123];
    private static readonly double[] L2Grid = [0.001, 0.01, 0.1, 1.0];
    private static readonly double[] ThresholdGrid = [0.05, 0.1, 0.15, 0.2, 0.25, 0.3, 0.35, 0.4, 0.45, 0.5, 0.55, 0.6, 0.65, 0.7, 0.75, 0.8, 0.85, 0.9, 0.95];
    private static readonly double[] CurveThresholds = [0.1, 0.3, 0.5, 0.7, 0.9];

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
            Console.Error.WriteLine("classification-disagreement-gate: the selected split is empty.");
            return 2;
        }

        string[] categories = corpus.Categories.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var categoryIndex = new Dictionary<string, int>(categories.Length, StringComparer.Ordinal);
        for (int i = 0; i < categories.Length; i++)
            categoryIndex[categories[i]] = i;

        ClassificationSplit outer = ClassificationEvaluation.HoldOut(train, options.ValidationFraction);

        if (outer.Fit.Count == 0 || outer.Validation.Count == 0)
        {
            Console.Error.WriteLine("classification-disagreement-gate: the selected split is too small.");
            return 2;
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"20 Newsgroups ({corpus.Name}): {outer.Fit.Count} fit, {outer.Validation.Count} validation, {categories.Length} categories; official test is not evaluated."));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Disagreement gate: {options.Folds}-fold OOF Linear/TM; temperatures, gate config/hyperparams and threshold selected on OOF only; outer validation read once per seed."));
        Console.WriteLine($"Seeds: {string.Join(',', options.Seeds)}");
        Console.WriteLine();

        var rows = new List<DisagreementGateRow>();
        var seedMetrics = new List<SeedMetric>();
        var curveMetrics = new Dictionary<double, List<(double Coverage, double Precision, double Net)>>();
        var gateMasks = new List<bool[]>();
        var linearMasks = new List<bool[]>();
        foreach (double t in CurveThresholds)
            curveMetrics[t] = new List<(double, double, double)>();
        int significantWins = 0;
        bool verificationFailed = false;

        foreach (int seed in options.Seeds)
        {
            var watch = Stopwatch.StartNew();
            (double[][] linearOof, double[][] tmOof, OofAudit audit) = ComputeOutOfFold(
                outer.Fit,
                options.Folds,
                seed,
                categoryIndex,
                categories.Length);

            if (audit.IndexOverlap != 0 || audit.IdCollisions != 0 || audit.MissingPredictions != 0)
                verificationFailed = true;

            var linear = new LinearClassifier(options: new LinearClassifierOptions { Seed = seed });
            linear.Train(outer.Fit.Select(ToDocument));
            var tm = new TsetlinMachineClassifier(
                options: TsetlinMachineOptions.Default with { Seed = seed });
            tm.Train(outer.Fit.Select(ToDocument));

            double[][] linearOuter = PredictAll(linear, outer.Validation, categoryIndex, categories.Length);
            double[][] tmOuter = PredictAll(tm, outer.Validation, categoryIndex, categories.Length);

            double tLinear = FitTemperature(linearOof, outer.Fit, categories);
            double tTm = FitTemperature(tmOof, outer.Fit, categories);
            double[][] linearOofCal = ApplyTemperature(linearOof, tLinear);
            double[][] tmOofCal = ApplyTemperature(tmOof, tTm);
            double[][] linearOuterCal = ApplyTemperature(linearOuter, tLinear);
            double[][] tmOuterCal = ApplyTemperature(tmOuter, tTm);

            List<int> oofDisagreements = FindDisagreements(linearOofCal, tmOofCal);
            List<int> outerDisagreements = FindDisagreements(linearOuterCal, tmOuterCal);
            int[] oofLabels = oofDisagreements.Select(index =>
                ArgMax(tmOofCal[index]) == categoryIndex[outer.Fit[index].Category] ? 1 : 0).ToArray();
            int[] oofLinearCorrect = oofDisagreements.Select(index =>
                ArgMax(linearOofCal[index]) == categoryIndex[outer.Fit[index].Category] ? 1 : 0).ToArray();

            GateConfig config = SelectConfig(
                outer.Fit,
                oofDisagreements,
                oofLabels,
                linearOofCal,
                tmOofCal,
                categories,
                seed,
                out double[] cvScores,
                out double cvLogLoss);
            double threshold = SelectThreshold(cvScores, oofLabels, oofLinearCorrect);
            (double oofPrecision, double oofCoverage, double oofNet) = ThresholdMetrics(
                cvScores,
                oofLabels,
                oofLinearCorrect,
                threshold);

            LinearClassifier<GateItem> gate = TrainGate(
                outer.Fit,
                oofDisagreements,
                oofLabels,
                linearOofCal,
                tmOofCal,
                categories,
                config,
                seed);

            double[] outerScores = new double[outerDisagreements.Count];

            for (int i = 0; i < outerDisagreements.Count; i++)
            {
                int index = outerDisagreements[i];
                GateItem item = new(
                    BuildGateFeatures(linearOuterCal[index], tmOuterCal[index], categories, config.Features),
                    Label: null);
                outerScores[i] = TmProbability(gate, item);
            }

            bool[] linearMask = CorrectMask(linearOuterCal, outer.Validation, categoryIndex);
            bool[] tmMask = CorrectMask(tmOuterCal, outer.Validation, categoryIndex);
            bool[] gateMask = (bool[])linearMask.Clone();
            int outerChosen = 0;
            int outerCorrections = 0;
            int outerRegressions = 0;

            for (int i = 0; i < outerDisagreements.Count; i++)
            {
                int docIndex = outerDisagreements[i];
                bool chooseTm = outerScores[i] >= threshold;
                int tmBest = ArgMax(tmOuterCal[docIndex]);
                int linearBest = ArgMax(linearOuterCal[docIndex]);
                bool tmRight = tmBest == categoryIndex[outer.Validation[docIndex].Category];
                bool linearRight = linearBest == categoryIndex[outer.Validation[docIndex].Category];

                if (chooseTm)
                {
                    outerChosen++;
                    gateMask[docIndex] = tmRight;

                    if (tmRight)
                        outerCorrections++;

                    if (linearRight)
                        outerRegressions++;
                }
                else
                {
                    gateMask[docIndex] = linearRight;
                }
            }

            double outerPrecision = outerChosen == 0 ? 0 : (double)outerCorrections / outerChosen;
            double outerCoverage = outerDisagreements.Count == 0 ? 0 : (double)outerChosen / outerDisagreements.Count;
            int outerNet = outerCorrections - outerRegressions;
            double count = outer.Validation.Count;
            double linearAccuracy = CountTrue(linearMask) / count;
            double tmAccuracy = CountTrue(tmMask) / count;
            double gateAccuracy = CountTrue(gateMask) / count;
            int allOracle = CountTrue(linearMask.Select((value, index) => value || tmMask[index]).ToArray());
            double oracleAccuracy = allOracle / count;
            int bLinearOnly = outerDisagreements.Count(index => linearMask[index] && !tmMask[index]);
            int cTmOnly = outerDisagreements.Count(index => !linearMask[index] && tmMask[index]);
            int bothWrong = outerDisagreements.Count - bLinearOnly - cTmOnly;
            (int better, int worse, double pValue) = McNemar(linearMask, gateMask);

            if (better > worse && pValue < 0.05)
                significantWins++;

            int actualNet = CountTrue(gateMask) - CountTrue(linearMask);
            int declaredNet = outerCorrections - outerRegressions;
            bool pairedNetConsistent = actualNet == declaredNet;

            if (!pairedNetConsistent)
                verificationFailed = true;

            gateMasks.Add(gateMask);
            linearMasks.Add(linearMask);

            foreach (double curveThreshold in CurveThresholds)
            {
                int chosen = outerScores.Count(score => score >= curveThreshold);
                int corrections = 0;
                int regressions = 0;

                for (int k = 0; k < outerDisagreements.Count; k++)
                {
                    if (outerScores[k] < curveThreshold)
                        continue;

                    int idx = outerDisagreements[k];

                    if (tmMask[idx])
                        corrections++;

                    if (linearMask[idx])
                        regressions++;
                }

                double coverage = outerDisagreements.Count == 0 ? 0 : (double)chosen / outerDisagreements.Count;
                double precision = chosen == 0 ? 0 : (double)corrections / chosen;
                curveMetrics[curveThreshold].Add((coverage, precision, corrections - regressions));
            }

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"seed {seed}: Linear {linearAccuracy:F4} | TM {tmAccuracy:F4} | Gate {gateAccuracy:F4} | Oracle {oracleAccuracy:F4}; " +
                $"discordant OOF={oofDisagreements.Count}, outer={outerDisagreements.Count} " +
                $"(b Lin-only={bLinearOnly}, c TM-only={cTmOnly}, both-wrong={bothWrong}, oracle-gain=+{cTmOnly}, alwaysTM-net={cTmOnly - bLinearOnly:+0;-0;0}); " +
                $"gate chosen={outerChosen}, corrections={outerCorrections}, regressions={outerRegressions}, net={outerNet:+0;-0;0}"));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  config={config.Features}, L2={config.L2:G}, threshold={threshold:F2}; " +
                $"OOF CV logloss={cvLogLoss:F3}, OOF precision={oofPrecision:F3}, coverage={oofCoverage:P1}, net={oofNet:+0;-0;0}; " +
                $"outer precision={outerPrecision:F3}, coverage={outerCoverage:P1}; " +
                $"temps Linear={tLinear:F3}, TM={tTm:F3}; " +
                $"McNemar Gate vs Linear better={better} worse={worse} p={pValue:0.0000}; total {watch.ElapsedMilliseconds} ms"));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  OOF audit: docs={audit.Documents}, indexOverlap={audit.IndexOverlap}, idCollisions={audit.IdCollisions}, " +
                $"missing={audit.MissingPredictions}, foldSizes={string.Join(',', audit.FoldSizes)}; " +
                $"gate pairing: mask net={actualNet}, declared net={declaredNet}, consistent={pairedNetConsistent}"));

            rows.Add(new DisagreementGateRow("Linear", linearAccuracy, string.Empty));
            rows.Add(new DisagreementGateRow("TM", tmAccuracy, string.Empty));
            rows.Add(new DisagreementGateRow("Gate", gateAccuracy, $"net={outerNet:+0;-0;0}, p={pValue:0.0000}"));
            rows.Add(new DisagreementGateRow("Oracle", oracleAccuracy, string.Empty));
            seedMetrics.Add(new SeedMetric(
                seed,
                gateAccuracy - linearAccuracy,
                outerNet,
                outerPrecision,
                outerCoverage,
                outerCorrections,
                outerRegressions,
                pValue));
        }

        Console.WriteLine();
        PrintSummary(rows, seedMetrics, curveMetrics, gateMasks, linearMasks, significantWins, options.Seeds.Length);
        Console.WriteLine($"Verification failed (OOF audit): {verificationFailed}");
        return verificationFailed ? 2 : 0;
    }

    private static void PrintSummary(
        List<DisagreementGateRow> rows,
        List<SeedMetric> seedMetrics,
        Dictionary<double, List<(double Coverage, double Precision, double Net)>> curve,
        List<bool[]> gateMasks,
        List<bool[]> linearMasks,
        int significantWins,
        int seeds)
    {
        Console.WriteLine($"{"mode",-8} {"mean acc",10} {"detail",24}");
        Console.WriteLine(new string('-', 44));

        foreach (string name in new[] { "Linear", "TM", "Gate", "Oracle" })
        {
            List<DisagreementGateRow> group = rows.Where(row => row.Name == name).ToList();
            double accuracy = group.Average(row => row.Accuracy);
            string detail = name == "Gate"
                ? $"mean net={seedMetrics.Average(m => m.Net):+0.0;-0.0;0.0}"
                : string.Empty;
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{name,-8} {accuracy,10:F4} {detail,24}"));
        }

        double meanGain = seedMetrics.Average(m => m.Gain);
        double sdGain = SampleStandardDeviation(seedMetrics.Select(m => m.Gain).ToArray());
        double ciGain = 2.776 * sdGain / Math.Sqrt(Math.Max(1, seeds));
        double meanNet = seedMetrics.Average(m => m.Net);
        double sdNet = SampleStandardDeviation(seedMetrics.Select(m => (double)m.Net).ToArray());
        double ciNet = 2.776 * sdNet / Math.Sqrt(Math.Max(1, seeds));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Gate gain vs Linear: {meanGain:+0.0000;-0.0000;0.0000} ± {sdGain:F4} (t95 CI [{meanGain - ciGain:+0.0000;-0.0000;0.0000}, {meanGain + ciGain:+0.0000;-0.0000;0.0000}]); " +
            $"net docs {meanNet:+0.0;-0.0;0.0} ± {sdNet:F1} (CI [{meanNet - ciNet:+0.0;-0.0;0.0}, {meanNet + ciNet:+0.0;-0.0;0.0}])"));
        double pairedMaskGain = MeanMaskGain(gateMasks, linearMasks);
        (double ciLow, double ciHigh) = BootstrapMeanGain(gateMasks, linearMasks, replicates: 2000);
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Bootstrap check: {gateMasks.Count} seed(s) x {gateMasks[0].Length} documents paired by document index; " +
            $"mask mean gain={pairedMaskGain:+0.0000;-0.0000;0.0000} vs seed mean={meanGain:+0.0000;-0.0000;0.0000} " +
            $"(delta={Math.Abs(pairedMaskGain - meanGain):E2})"));
        bool passStoppingRule = meanGain >= 0.003 && ciLow > 0;
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Grouped document bootstrap 95% CI for mean gain: [{ciLow:+0.0000;-0.0000;0.0000}, {ciHigh:+0.0000;-0.0000;0.0000}]; " +
            $"stopping rule (gain >= +0.003 and CI > 0): {(passStoppingRule ? "KEEP gate candidate" : "STOP - keep Linear alone")}"));
        Console.WriteLine($"Significant McNemar wins vs Linear: {significantWins}/{seeds}");
        Console.WriteLine("Per-seed gate metrics:");
        foreach (SeedMetric metric in seedMetrics)
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  seed {metric.Seed}: gain={metric.Gain:+0.0000;-0.0000;0.0000}, net={metric.Net:+0;-0;0}, " +
                $"precision={metric.Precision:F3}, coverage={metric.Coverage:P1}, corrections={metric.Corrections}, regressions={metric.Regressions}, p={metric.PValue:0.0000}"));
        }

        Console.WriteLine("Outer precision/coverage curve (mean over seeds at fixed score threshold):");
        Console.WriteLine($"{"threshold",10} {"coverage",9} {"precision",10} {"net",6}");

        foreach (double t in CurveThresholds)
        {
            var values = curve[t];
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{t,10:F2} {values.Average(v => v.Coverage),8:P1} {values.Average(v => v.Precision),10:F3} {values.Average(v => v.Net),6:+0.0;-0.0;0.0}"));
        }
    }

    private static double MeanMaskGain(List<bool[]> gateMasks, List<bool[]> linearMasks)
    {
        if (gateMasks.Count == 0 || gateMasks.Count != linearMasks.Count)
            return 0;

        int documents = gateMasks[0].Length;
        double total = 0;

        for (int s = 0; s < gateMasks.Count; s++)
        {
            if (gateMasks[s].Length != documents || linearMasks[s].Length != documents)
                throw new InvalidOperationException("Gate and Linear masks are not paired on the same documents.");

            for (int d = 0; d < documents; d++)
            {
                if (gateMasks[s][d] && !linearMasks[s][d])
                    total += 1.0;
                else if (!gateMasks[s][d] && linearMasks[s][d])
                    total -= 1.0;
            }
        }

        return total / (documents * gateMasks.Count);
    }

    private static (double Low, double High) BootstrapMeanGain(
        List<bool[]> gateMasks,
        List<bool[]> linearMasks,
        int replicates)
    {
        int seedCount = gateMasks.Count;

        if (seedCount == 0 || gateMasks[0].Length == 0)
            return (0, 0);

        int documents = gateMasks[0].Length;

        if (gateMasks.Count != linearMasks.Count)
            throw new InvalidOperationException("Gate and Linear masks are not paired by seed.");

        for (int s = 0; s < seedCount; s++)
        {
            if (gateMasks[s].Length != documents || linearMasks[s].Length != documents)
                throw new InvalidOperationException("Gate and Linear masks are not paired on the same documents.");
        }
        var random = new Random(12345);
        var samples = new double[replicates];

        for (int r = 0; r < replicates; r++)
        {
            double total = 0;

            for (int d = 0; d < documents; d++)
            {
                int index = random.Next(documents);

                for (int s = 0; s < seedCount; s++)
                {
                    if (gateMasks[s][index] && !linearMasks[s][index])
                        total += 1.0;
                    else if (!gateMasks[s][index] && linearMasks[s][index])
                        total -= 1.0;
                }
            }

            samples[r] = total / (documents * seedCount);
        }

        Array.Sort(samples);
        int low = Math.Clamp((int)(0.025 * replicates), 0, replicates - 1);
        int high = Math.Clamp((int)(0.975 * replicates), 0, replicates - 1);
        return (samples[low], samples[high]);
    }

    private static double SampleStandardDeviation(double[] values)
    {
        if (values.Length < 2)
            return 0;

        double mean = values.Average();
        double sum = 0;

        foreach (double value in values)
            sum += (value - mean) * (value - mean);

        return Math.Sqrt(sum / (values.Length - 1));
    }

    private static GateConfig SelectConfig(
        IReadOnlyList<ClassificationDocument> fit,
        IReadOnlyList<int> discordant,
        int[] labels,
        double[][] linear,
        double[][] tm,
        string[] categories,
        int seed,
        out double[] bestScores,
        out double bestLogLoss)
    {
        int[] folds = StratifiedGateFolds(labels, 4);
        GateConfig best = new(GateFeatures.Margins, 0.01);
        bestLogLoss = double.PositiveInfinity;
        bestScores = new double[discordant.Count];
        double[] candidateScores = new double[discordant.Count];

        foreach (GateFeatures features in new[] { GateFeatures.Margins, GateFeatures.LinearClass, GateFeatures.BothClasses })
        {
            foreach (double l2 in L2Grid)
            {
                var config = new GateConfig(features, l2);
                Array.Clear(candidateScores);

                for (int fold = 0; fold < 4; fold++)
                {
                    var trainIndices = new List<int>();
                    var evalIndices = new List<int>();

                    for (int i = 0; i < discordant.Count; i++)
                    {
                        if (folds[i] == fold)
                            evalIndices.Add(i);
                        else
                            trainIndices.Add(i);
                    }

                    if (trainIndices.Count == 0 || evalIndices.Count == 0)
                        continue;

                    var trainItems = new List<GateItem>(trainIndices.Count);

                    foreach (int i in trainIndices)
                    {
                        int docIndex = discordant[i];
                        trainItems.Add(new GateItem(
                            BuildGateFeatures(linear[docIndex], tm[docIndex], categories, features),
                            labels[i] == 1 ? "TM" : "Linear"));
                    }

                    LinearClassifier<GateItem> gate = CreateGate(l2, seed);
                    gate.Train(trainItems);

                    foreach (int i in evalIndices)
                    {
                        int docIndex = discordant[i];
                        GateItem item = new(
                            BuildGateFeatures(linear[docIndex], tm[docIndex], categories, features),
                            Label: null);
                        candidateScores[i] = TmProbability(gate, item);
                    }
                }

                double loss = 0;
                for (int i = 0; i < discordant.Count; i++)
                {
                    double probability = Math.Clamp(candidateScores[i], 1e-6, 1 - 1e-6);
                    loss -= labels[i] == 1 ? Math.Log(probability) : Math.Log(1 - probability);
                }

                loss /= Math.Max(1, discordant.Count);

                if (loss < bestLogLoss - 1e-12
                    || (Math.Abs(loss - bestLogLoss) <= 1e-12
                        && (config.Features < best.Features || (config.Features == best.Features && config.L2 > best.L2))))
                {
                    bestLogLoss = loss;
                    best = config;
                    Array.Copy(candidateScores, bestScores, candidateScores.Length);
                }
            }
        }

        return best;
    }

    private static double SelectThreshold(double[] scores, int[] tmCorrect, int[] linearCorrect)
    {
        double bestThreshold = 1.0;
        int bestNet = int.MinValue;
        double bestPrecision = -1;

        foreach (double threshold in ThresholdGrid)
        {
            int chosen = 0;
            int corrections = 0;
            int regressions = 0;

            for (int i = 0; i < scores.Length; i++)
            {
                if (scores[i] < threshold)
                    continue;

                chosen++;

                if (tmCorrect[i] == 1)
                    corrections++;

                if (linearCorrect[i] == 1)
                    regressions++;
            }

            int net = corrections - regressions;
            double precision = chosen == 0 ? 0 : (double)corrections / chosen;

            if (net > bestNet || (net == bestNet && (precision > bestPrecision + 1e-12 || (Math.Abs(precision - bestPrecision) <= 1e-12 && threshold > bestThreshold))))
            {
                bestThreshold = threshold;
                bestNet = net;
                bestPrecision = precision;
            }
        }

        return bestThreshold;
    }

    private static (double Precision, double Coverage, double Net) ThresholdMetrics(
        double[] scores,
        int[] tmCorrect,
        int[] linearCorrect,
        double threshold)
    {
        int chosen = 0;
        int corrections = 0;
        int regressions = 0;

        for (int i = 0; i < scores.Length; i++)
        {
            if (scores[i] < threshold)
                continue;

            chosen++;

            if (tmCorrect[i] == 1)
                corrections++;

            if (linearCorrect[i] == 1)
                regressions++;
        }

        double precision = chosen == 0 ? 0 : (double)corrections / chosen;
        double coverage = tmCorrect.Length == 0 ? 0 : (double)chosen / tmCorrect.Length;
        return (precision, coverage, corrections - regressions);
    }

    private static LinearClassifier<GateItem> TrainGate(
        IReadOnlyList<ClassificationDocument> fit,
        IReadOnlyList<int> discordant,
        int[] labels,
        double[][] linear,
        double[][] tm,
        string[] categories,
        GateConfig config,
        int seed)
    {
        var items = new List<GateItem>(discordant.Count);

        for (int i = 0; i < discordant.Count; i++)
        {
            int docIndex = discordant[i];
            items.Add(new GateItem(
                BuildGateFeatures(linear[docIndex], tm[docIndex], categories, config.Features),
                labels[i] == 1 ? "TM" : "Linear"));
        }

        LinearClassifier<GateItem> gate = CreateGate(config.L2, seed);
        gate.Train(items);
        return gate;
    }

    private static LinearClassifier<GateItem> CreateGate(double l2, int seed) =>
        new(
            new GateFeatureSource(),
            item => item.Label,
            options: new LinearClassifierOptions
            {
                Epochs = 30,
                LearningRate = 0.1,
                L2 = l2,
                MinDocumentFrequency = 1,
                StandardizeNumericFeatures = true,
                Seed = seed,
            });

    private static FeatureSet BuildGateFeatures(
        double[] linear,
        double[] tm,
        string[] categories,
        GateFeatures features)
    {
        double linTop1, linTop2, linEntropy;
        double tmTop1, tmTop2, tmEntropy;
        Summarize(linear, out linTop1, out linTop2, out linEntropy);
        Summarize(tm, out tmTop1, out tmTop2, out tmEntropy);
        double linMargin = linTop1 - linTop2;
        double tmMargin = tmTop1 - tmTop2;
        int classes = features == GateFeatures.Margins
            ? 0
            : categories.Length * (features == GateFeatures.BothClasses ? 2 : 1);
        var numeric = new Dictionary<string, double>(18 + classes, StringComparer.Ordinal)
        {
            ["lin_conf"] = linTop1,
            ["tm_conf"] = tmTop1,
            ["conf_diff"] = tmTop1 - linTop1,
            ["lin_margin"] = linMargin,
            ["tm_margin"] = tmMargin,
            ["margin_diff"] = tmMargin - linMargin,
            ["lin_log_margin"] = LogRatio(linTop1, linTop2),
            ["tm_log_margin"] = LogRatio(tmTop1, tmTop2),
            ["lin_entropy"] = linEntropy,
            ["tm_entropy"] = tmEntropy,
            ["entropy_diff"] = tmEntropy - linEntropy,
            ["tm_conf_x_lin_margin"] = tmTop1 * linMargin,
            ["tm_margin_x_lin_margin"] = tmMargin * linMargin,
            ["tm_conf_x_lin_conf"] = tmTop1 * linTop1,
            ["tm_log_margin_minus_lin"] = LogRatio(tmTop1, tmTop2) - LogRatio(linTop1, linTop2),
        };

        if (features != GateFeatures.Margins)
        {
            int linBest = ArgMax(linear);
            int tmBest = ArgMax(tm);

            for (int c = 0; c < categories.Length; c++)
            {
                numeric["lin_cat:" + categories[c]] = linBest == c ? 1.0 : 0.0;

                if (features == GateFeatures.BothClasses)
                    numeric["tm_cat:" + categories[c]] = tmBest == c ? 1.0 : 0.0;
            }
        }

        return new FeatureSet(Array.Empty<string>(), numeric);
    }

    private static void Summarize(
        double[] probabilities,
        out double top1,
        out double top2,
        out double entropy)
    {
        top1 = double.NegativeInfinity;
        top2 = double.NegativeInfinity;
        entropy = 0;

        for (int c = 0; c < probabilities.Length; c++)
        {
            double p = Math.Max(probabilities[c], 0);

            if (p > top1)
            {
                top2 = top1;
                top1 = p;
            }
            else if (p > top2)
            {
                top2 = p;
            }

            if (p > 0)
                entropy -= p * Math.Log(p);
        }

        top2 = Math.Max(top2, 0);
        entropy = probabilities.Length <= 1 ? 0 : entropy / Math.Log(probabilities.Length);
    }

    private static double LogRatio(double a, double b) =>
        Math.Log(Math.Max(a, 1e-12) / Math.Max(b, 1e-12));

    private static double TmProbability(LinearClassifier<GateItem> gate, GateItem item)
    {
        foreach (ClassificationResult result in gate.Predict(item, limit: int.MaxValue))
        {
            if (result.Category == "TM")
                return result.Probability;
        }

        return 0;
    }

    private static List<int> FindDisagreements(double[][] linear, double[][] tm)
    {
        var indices = new List<int>();

        for (int i = 0; i < linear.Length; i++)
        {
            if (ArgMax(linear[i]) != ArgMax(tm[i]))
                indices.Add(i);
        }

        return indices;
    }

    private static int[] StratifiedGateFolds(int[] labels, int folds)
    {
        var foldOf = new int[labels.Length];
        var counts = new int[2];

        for (int i = 0; i < labels.Length; i++)
        {
            int label = labels[i] == 1 ? 1 : 0;
            foldOf[i] = counts[label] % folds;
            counts[label]++;
        }

        return foldOf;
    }

    private static (double[][] Linear, double[][] Tm, OofAudit Audit) ComputeOutOfFold(
        IReadOnlyList<ClassificationDocument> fit,
        int folds,
        int seed,
        Dictionary<string, int> categoryIndex,
        int categoryCount)
    {
        int[] foldOf = StratifiedFolds(fit, folds);
        var linearResult = new double[fit.Count][];
        var tmResult = new double[fit.Count][];
        int indexOverlap = 0;
        int idCollisions = 0;
        var foldSizes = new int[folds];

        for (int fold = 0; fold < folds; fold++)
        {
            var foldTrain = new List<SearchDocument>();
            var foldEval = new List<ClassificationDocument>();
            var foldEvalIndices = new List<int>();
            var trainIndices = new HashSet<int>();
            var trainIds = new HashSet<string>(StringComparer.Ordinal);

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
                    trainIndices.Add(i);
                    trainIds.Add(fit[i].Id);
                }
            }

            foldSizes[fold] = foldEval.Count;

            foreach (int index in foldEvalIndices)
            {
                if (trainIndices.Contains(index))
                    indexOverlap++;

                if (trainIds.Contains(fit[index].Id))
                    idCollisions++;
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

        int missing = 0;
        for (int i = 0; i < fit.Count; i++)
        {
            if (linearResult[i] is null || tmResult[i] is null)
                missing++;
        }

        return (linearResult, tmResult, new OofAudit(folds, fit.Count, indexOverlap, idCollisions, missing, foldSizes));
    }

    private static double FitTemperature(
        double[][] probabilities,
        IReadOnlyList<ClassificationDocument> documents,
        string[] categories)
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
                            Console.Error.WriteLine("classification-disagreement-gate: --seeds expects comma-separated non-negative integers.");
                            return false;
                        }

                        seeds.Add(seed);
                    }

                    if (seeds.Count == 0)
                    {
                        Console.Error.WriteLine("classification-disagreement-gate: --seeds needs at least one seed.");
                        return false;
                    }

                    break;

                default:
                    Console.Error.WriteLine($"classification-disagreement-gate: unknown or invalid argument '{args[i]}'.");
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

    private enum GateFeatures
    {
        Margins,
        LinearClass,
        BothClasses,
    }

    private sealed record GateConfig(GateFeatures Features, double L2);

    private sealed record OofAudit(int Folds, int Documents, int IndexOverlap, int IdCollisions, int MissingPredictions, int[] FoldSizes);

    private sealed record SeedMetric(
        int Seed,
        double Gain,
        int Net,
        double Precision,
        double Coverage,
        int Corrections,
        int Regressions,
        double PValue);

    private sealed class GateItem
    {
        public GateItem(IFeatureSet features, string? Label)
        {
            Features = features;
            this.Label = Label;
        }

        public IFeatureSet Features { get; }

        public string? Label { get; }
    }

    private sealed class GateFeatureSource : IFeatureSource<GateItem>
    {
        public IFeatureSet FeaturesOf(GateItem item) => item.Features;
    }
}
