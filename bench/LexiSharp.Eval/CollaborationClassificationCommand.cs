using System.Diagnostics;
using System.Globalization;
using LexiSharp.Classification;
using LexiSharp.Core;

namespace LexiSharp.Eval;

/// <summary>One collaboration mode measured on the outer validation holdout.</summary>
internal sealed record CollaborationRow(
    string Name,
    double Accuracy,
    double Coverage,
    string Detail);

/// <summary>
/// The <c>classification-collaboration</c> verb: compares Naive Bayes and the Fisher-free
/// Fuzzy-Pattern Tsetlin Machine alone, a probability blend and a confidence/OOV fallback gate on
/// a validation holdout of the 20 Newsgroups train split. Blend weights and gate thresholds are
/// chosen on an inner holdout of the fit split; the outer validation split is read once per seed,
/// and the official test split is never loaded.
/// </summary>
internal static class CollaborationClassificationCommand
{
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
            Console.Error.WriteLine("classification-collaboration: the selected split is empty.");
            return 2;
        }

        string[] categories = corpus.Categories.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var categoryIndex = new Dictionary<string, int>(categories.Length, StringComparer.Ordinal);

        for (int i = 0; i < categories.Length; i++)
            categoryIndex[categories[i]] = i;

        ClassificationSplit outer = ClassificationEvaluation.HoldOut(train, options.ValidationFraction);
        ClassificationSplit inner = ClassificationEvaluation.HoldOut(outer.Fit, options.ValidationFraction);

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"20 Newsgroups ({corpus.Name}): {outer.Fit.Count} fit, {outer.Validation.Count} outer validation, " +
            $"{categories.Length} categories"));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Inner tuning: {inner.Fit.Count} fit / {inner.Validation.Count} validation; " +
            $"outer validation is read once per seed; official test is not loaded."));
        Console.WriteLine($"Seeds: {string.Join(',', options.Seeds)}");
        Console.WriteLine();

        var fptmOptions = new FuzzyPatternTsetlinOptions();
        var rows = new List<CollaborationRow>();
        var blendWeights = new List<double>();
        var linearBlendWeights = new List<double>();
        var gateDetails = new List<string>();

        foreach (int seed in options.Seeds)
        {
            var innerNb = new NaiveBayesClassifier();
            innerNb.Train(inner.Fit.Select(ToDocument));

            var innerFptmOptions = fptmOptions with { Seed = seed };
            var innerFptm = new FuzzyPatternTsetlinClassifier(options: innerFptmOptions);
            innerFptm.Train(inner.Fit.Select(ToDocument));

            var innerLinear = new LinearClassifier();
            innerLinear.Train(inner.Fit.Select(ToDocument));

            double[][] innerNbScores = PredictAll(innerNb, inner.Validation, categoryIndex, categories.Length);
            double[][] innerFptmScores = PredictAll(innerFptm, inner.Validation, categoryIndex, categories.Length);
            double[][] innerLinearScores = PredictAll(innerLinear, inner.Validation, categoryIndex, categories.Length);

            (bool LogBlend, double Weight) blend = TuneBlend(
                innerNbScores,
                innerFptmScores,
                inner.Validation,
                categoryIndex);
            (bool LogBlend, double Weight) linearBlend = TuneBlend(
                innerLinearScores,
                innerFptmScores,
                inner.Validation,
                categoryIndex);

            (double Threshold, bool OovFallback) gate = TuneGate(
                innerNb,
                inner.Validation,
                innerNbScores,
                innerFptmScores,
                categoryIndex,
                categories);

            var nb = new NaiveBayesClassifier();
            var watch = Stopwatch.StartNew();
            nb.Train(outer.Fit.Select(ToDocument));
            long nbTrainMs = watch.ElapsedMilliseconds;

            var fptm = new FuzzyPatternTsetlinClassifier(options: fptmOptions with { Seed = seed });
            watch.Restart();
            fptm.Train(outer.Fit.Select(ToDocument));
            long fptmTrainMs = watch.ElapsedMilliseconds;

            var linear = new LinearClassifier();
            watch.Restart();
            linear.Train(outer.Fit.Select(ToDocument));
            long linearTrainMs = watch.ElapsedMilliseconds;

            double[][] nbScores = PredictAll(nb, outer.Validation, categoryIndex, categories.Length);
            double[][] fptmScores = PredictAll(fptm, outer.Validation, categoryIndex, categories.Length);
            double[][] linearScores = PredictAll(linear, outer.Validation, categoryIndex, categories.Length);

            int nbCorrect = CountCorrect(nbScores, outer.Validation, categoryIndex);
            int fptmCorrect = CountCorrect(fptmScores, outer.Validation, categoryIndex);
            int linearCorrect = CountCorrect(linearScores, outer.Validation, categoryIndex);
            double blendAccuracy = ScoreBlend(blend.LogBlend, blend.Weight, nbScores, fptmScores, outer.Validation, categoryIndex);
            double linearBlendAccuracy = ScoreBlend(
                linearBlend.LogBlend,
                linearBlend.Weight,
                linearScores,
                fptmScores,
                outer.Validation,
                categoryIndex);

            bool[] nbMask = CorrectMask(nbScores, outer.Validation, categoryIndex);
            bool[] linearMask = CorrectMask(linearScores, outer.Validation, categoryIndex);
            bool[] blendMask = BlendCorrectMask(blend.LogBlend, blend.Weight, nbScores, fptmScores, outer.Validation, categoryIndex);
            bool[] linearBlendMask = BlendCorrectMask(
                linearBlend.LogBlend,
                linearBlend.Weight,
                linearScores,
                fptmScores,
                outer.Validation,
                categoryIndex);
            bool[] gateMask = GateCorrectMask(
                gate.Threshold,
                gate.OovFallback,
                nb,
                outer.Validation,
                nbScores,
                fptmScores,
                categoryIndex);
            (int BlendBetter, int BlendWorse, double BlendP) = McNemar(nbMask, blendMask);
            (int LinBetter, int LinWorse, double LinP) = McNemar(linearMask, linearBlendMask);
            (int GateBetter, int GateWorse, double GateP) = McNemar(nbMask, gateMask);
            (double gateAccuracy, double nbCoverage, int delegated) = ScoreGate(
                gate.Threshold,
                gate.OovFallback,
                nb,
                outer.Validation,
                nbScores,
                fptmScores,
                categoryIndex);

            int disagreements = 0;
            int nbDisagreeCorrect = 0;
            int fptmDisagreeCorrect = 0;

            for (int i = 0; i < outer.Validation.Count; i++)
            {
                int nbBest = ArgMax(nbScores[i]);
                int fptmBest = ArgMax(fptmScores[i]);

                if (nbBest == fptmBest)
                    continue;

                disagreements++;
                int actual = categoryIndex[outer.Validation[i].Category];

                if (nbBest == actual)
                    nbDisagreeCorrect++;

                if (fptmBest == actual)
                    fptmDisagreeCorrect++;
            }

            double count = outer.Validation.Count;
            string blendMode = blend.LogBlend ? "geometric" : "linear";
            string linearBlendMode = linearBlend.LogBlend ? "geometric" : "linear";
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"seed {seed}: NB {nbCorrect / count:F4} | FPTM {fptmCorrect / count:F4} | " +
                $"Linear {linearCorrect / count:F4} | blend({blendMode}, w={blend.Weight:F2}) {blendAccuracy:F4} | " +
                $"lin+FPTM({linearBlendMode}, w={linearBlend.Weight:F2}) {linearBlendAccuracy:F4} | " +
                $"gate(T>{gate.Threshold:F2}, oov={gate.OovFallback}) {gateAccuracy:F4} " +
                $"(NB coverage {nbCoverage:F2}, delegated {delegated}); train ms NB {nbTrainMs}, Linear {linearTrainMs}, FPTM {fptmTrainMs}; " +
                $"disagree {disagreements}: NB {nbDisagreeCorrect}, FPTM {fptmDisagreeCorrect}"));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  McNemar exact: Blend vs NB better={BlendBetter} worse={BlendWorse} p={BlendP:0.0000}; " +
                $"BlendLin vs Linear better={LinBetter} worse={LinWorse} p={LinP:0.0000}; " +
                $"Gate vs NB better={GateBetter} worse={GateWorse} p={GateP:0.0000}"));

            rows.Add(new CollaborationRow("NB", nbCorrect / count, 1.0, string.Empty));
            rows.Add(new CollaborationRow("FPTM", fptmCorrect / count, 1.0, string.Empty));
            rows.Add(new CollaborationRow("Linear", linearCorrect / count, 1.0, string.Empty));
            rows.Add(new CollaborationRow("Blend", blendAccuracy, 1.0, $"{blendMode} w={blend.Weight:F2}"));
            rows.Add(new CollaborationRow("BlendLin", linearBlendAccuracy, 1.0, $"{linearBlendMode} w={linearBlend.Weight:F2}"));
            rows.Add(new CollaborationRow("Gate", gateAccuracy, nbCoverage, $"T={gate.Threshold:F2} oov={gate.OovFallback}"));
            blendWeights.Add(blend.Weight);
            linearBlendWeights.Add(linearBlend.Weight);
            gateDetails.Add($"T={gate.Threshold:F2} oov={gate.OovFallback} delegated={delegated}");
        }

        Console.WriteLine();
        PrintSummary(rows, options.Seeds.Length);
        Console.WriteLine();
        Console.WriteLine(
            $"Mean NB blend weight: {blendWeights.Average():F3}; " +
            $"mean Linear blend weight: {linearBlendWeights.Average():F3}; " +
            $"gates: {string.Join("; ", gateDetails)}");
        return 0;
    }

    private static void PrintSummary(List<CollaborationRow> rows, int seeds)
    {
        Console.WriteLine($"{"mode",-8} {"mean acc",10} {"mean cov",10}");
        Console.WriteLine(new string('-', 32));

        foreach (string name in new[] { "NB", "FPTM", "Linear", "Blend", "BlendLin", "Gate" })
        {
            List<CollaborationRow> group = rows.Where(row => row.Name == name).ToList();
            double accuracy = group.Average(row => row.Accuracy);
            double coverage = group.Average(row => row.Coverage);
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{name,-8} {accuracy,10:F4} {coverage,10:F4}"));
        }

        Console.WriteLine($"({seeds} seed(s); no official test read)");
    }

    private static (bool LogBlend, double Weight) TuneBlend(
        double[][] nbScores,
        double[][] fptmScores,
        IReadOnlyList<ClassificationDocument> validation,
        Dictionary<string, int> categoryIndex)
    {
        (bool LogBlend, double Weight, double Accuracy) best = (false, 1.0, -1);

        for (int logIndex = 0; logIndex < 2; logIndex++)
        {
            bool logBlend = logIndex == 1;

            for (int step = 0; step <= 20; step++)
            {
                double weight = step * 0.05;
                double accuracy = ScoreBlend(logBlend, weight, nbScores, fptmScores, validation, categoryIndex);

                if (accuracy > best.Accuracy + 1e-12
                    || (Math.Abs(accuracy - best.Accuracy) <= 1e-12
                        && weight > best.Weight))
                {
                    best = (logBlend, weight, accuracy);
                }
            }
        }

        return (best.LogBlend, best.Weight);
    }

    private static (double Threshold, bool OovFallback) TuneGate(
        NaiveBayesClassifier nb,
        IReadOnlyList<ClassificationDocument> validation,
        double[][] nbScores,
        double[][] fptmScores,
        Dictionary<string, int> categoryIndex,
        string[] categories)
    {
        (double Threshold, bool OovFallback, double Accuracy, double Coverage) best = (0, false, -1, -1);

        for (int oovIndex = 0; oovIndex < 2; oovIndex++)
        {
            bool oovFallback = oovIndex == 1;

            for (int step = 0; step <= 18; step++)
            {
                double threshold = step * 0.05;
                (double accuracy, double coverage, int _) = ScoreGate(
                    threshold,
                    oovFallback,
                    nb,
                    validation,
                    nbScores,
                    fptmScores,
                    categoryIndex);

                if (accuracy > best.Accuracy + 1e-12
                    || (Math.Abs(accuracy - best.Accuracy) <= 1e-12 && coverage > best.Coverage))
                {
                    best = (threshold, oovFallback, accuracy, coverage);
                }
            }
        }

        return (best.Threshold, best.OovFallback);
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

    private static bool[] BlendCorrectMask(
        bool logBlend,
        double weight,
        double[][] first,
        double[][] second,
        IReadOnlyList<ClassificationDocument> documents,
        Dictionary<string, int> categoryIndex)
    {
        var mask = new bool[documents.Count];

        for (int i = 0; i < documents.Count; i++)
        {
            int actual = categoryIndex[documents[i].Category];
            int best = 0;
            double bestScore = double.NegativeInfinity;

            for (int category = 0; category < first[i].Length; category++)
            {
                double a = first[i][category];
                double b = second[i][category];
                double score = logBlend
                    ? (weight * Math.Log(Math.Max(a, 1e-12))) + ((1 - weight) * Math.Log(Math.Max(b, 1e-12)))
                    : (weight * a) + ((1 - weight) * b);

                if (score > bestScore)
                {
                    bestScore = score;
                    best = category;
                }
            }

            mask[i] = best == actual;
        }

        return mask;
    }

    private static bool[] GateCorrectMask(
        double threshold,
        bool oovFallback,
        NaiveBayesClassifier nb,
        IReadOnlyList<ClassificationDocument> documents,
        double[][] nbScores,
        double[][] fptmScores,
        Dictionary<string, int> categoryIndex)
    {
        var mask = new bool[documents.Count];

        for (int i = 0; i < documents.Count; i++)
        {
            bool oov = oovFallback && !nb.HasAnyVocabularyOverlap(documents[i].Text);
            bool useFptm = oov || (threshold > 0 && nbScores[i].Max() < threshold);
            int best = ArgMax(useFptm ? fptmScores[i] : nbScores[i]);
            mask[i] = best == categoryIndex[documents[i].Category];
        }

        return mask;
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

    private static double ScoreBlend(
        bool logBlend,
        double weight,
        double[][] nbScores,
        double[][] fptmScores,
        IReadOnlyList<ClassificationDocument> validation,
        Dictionary<string, int> categoryIndex)
    {
        int correct = 0;

        for (int i = 0; i < validation.Count; i++)
        {
            int actual = categoryIndex[validation[i].Category];
            int best = 0;
            double bestScore = double.NegativeInfinity;

            for (int category = 0; category < nbScores[i].Length; category++)
            {
                double nb = nbScores[i][category];
                double fptm = fptmScores[i][category];
                double score = logBlend
                    ? (weight * Math.Log(Math.Max(nb, 1e-12)))
                        + ((1 - weight) * Math.Log(Math.Max(fptm, 1e-12)))
                    : (weight * nb) + ((1 - weight) * fptm);

                if (score > bestScore)
                {
                    bestScore = score;
                    best = category;
                }
            }

            if (best == actual)
                correct++;
        }

        return validation.Count == 0 ? 0 : (double)correct / validation.Count;
    }

    private static (double Accuracy, double NbCoverage, int Delegated) ScoreGate(
        double threshold,
        bool oovFallback,
        NaiveBayesClassifier nb,
        IReadOnlyList<ClassificationDocument> validation,
        double[][] nbScores,
        double[][] fptmScores,
        Dictionary<string, int> categoryIndex)
    {
        int correct = 0;
        int nbChosen = 0;

        for (int i = 0; i < validation.Count; i++)
        {
            bool oov = oovFallback && !nb.HasAnyVocabularyOverlap(validation[i].Text);
            bool useFptm = oov || (threshold > 0 && nbScores[i].Max() < threshold);

            if (!useFptm)
                nbChosen++;

            int best = ArgMax(useFptm ? fptmScores[i] : nbScores[i]);

            if (best == categoryIndex[validation[i].Category])
                correct++;
        }

        double count = validation.Count;
        return (
            count == 0 ? 0 : correct / count,
            count == 0 ? 0 : (double)nbChosen / count,
            validation.Count - nbChosen);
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

    private static int CountCorrect(
        double[][] scores,
        IReadOnlyList<ClassificationDocument> documents,
        Dictionary<string, int> categoryIndex)
    {
        int correct = 0;

        for (int i = 0; i < documents.Count; i++)
        {
            if (ArgMax(scores[i]) == categoryIndex[documents[i].Category])
                correct++;
        }

        return correct;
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

                case "--seeds" when i + 1 < args.Length:
                    i++;
                    seeds.Clear();

                    foreach (string part in args[i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!CommandParsing.TryNonNegativeInt(part, out int seed))
                        {
                            Console.Error.WriteLine("classification-collaboration: --seeds expects comma-separated non-negative integers.");
                            return false;
                        }

                        seeds.Add(seed);
                    }

                    if (seeds.Count == 0)
                    {
                        Console.Error.WriteLine("classification-collaboration: --seeds needs at least one seed.");
                        return false;
                    }

                    break;

                case "--text" when i + 1 < args.Length
                    && CommandParsing.TryTextMode(args[i + 1], out ClassificationTextMode mode):
                    options.TextMode = mode;
                    i++;
                    break;

                default:
                    Console.Error.WriteLine($"classification-collaboration: unknown or invalid argument '{args[i]}'.");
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

        public int PerClass { get; set; } = 100;

        public double ValidationFraction { get; set; } = 0.15;

        public ClassificationTextMode TextMode { get; set; } = ClassificationTextMode.SubjectAndBody;

        public int[] Seeds { get; set; } = [7];
    }
}
