using System.Diagnostics;
using System.Globalization;

using LexiSharp.Classification;
using LexiSharp.Core;

namespace LexiSharp.Eval;

/// <summary>A Linear + Tsetlin Machine pair measurement on the outer validation holdout.</summary>
internal sealed record PairRow(
    string Name,
    double Accuracy,
    double? BlendWeight,
    string Detail);

/// <summary>
/// The <c>classification-pair</c> verb: measures the pure Linear + Tsetlin Machine duo on a
/// validation holdout. The blend weight/mode is selected on an inner holdout of the fit split;
/// the outer validation holdout is read once per seed and the official test split is never
/// evaluated.
/// </summary>
internal static class ClassificationPairCommand
{
    private static readonly int[] DefaultSeeds = [7, 11, 42, 99, 123];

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
            Console.Error.WriteLine("classification-pair: the selected split is empty.");
            return 2;
        }

        string[] categories = corpus.Categories.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var categoryIndex = new Dictionary<string, int>(categories.Length, StringComparer.Ordinal);

        for (int i = 0; i < categories.Length; i++)
            categoryIndex[categories[i]] = i;

        ClassificationSplit outer = ClassificationEvaluation.HoldOut(train, options.ValidationFraction);
        ClassificationSplit inner = ClassificationEvaluation.HoldOut(outer.Fit, options.ValidationFraction);

        if (inner.Fit.Count == 0 || inner.Validation.Count == 0 || outer.Validation.Count == 0)
        {
            Console.Error.WriteLine("classification-pair: the selected split is too small.");
            return 2;
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"20 Newsgroups ({corpus.Name}): {outer.Fit.Count} fit, {outer.Validation.Count} outer validation, " +
            $"{categories.Length} categories"));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Inner blend selection: {inner.Fit.Count} fit / {inner.Validation.Count} validation; outer validation read once per seed; official test is not evaluated."));
        Console.WriteLine($"Seeds: {string.Join(',', options.Seeds)}");
        Console.WriteLine();

        var rows = new List<PairRow>();

        foreach (int seed in options.Seeds)
        {
            var watch = Stopwatch.StartNew();
            var innerLinear = new LinearClassifier(
                options: new LinearClassifierOptions { Seed = seed });
            innerLinear.Train(inner.Fit.Select(ToDocument));

            var innerTm = new TsetlinMachineClassifier(
                options: TsetlinMachineOptions.Default with { Seed = seed });
            innerTm.Train(inner.Fit.Select(ToDocument));

            double[][] innerLinearScores = PredictAll(innerLinear, inner.Validation, categoryIndex, categories.Length);
            double[][] innerTmScores = PredictAll(innerTm, inner.Validation, categoryIndex, categories.Length);
            (bool LogBlend, double Weight) blend = TuneBlend(
                innerLinearScores,
                innerTmScores,
                inner.Validation,
                categoryIndex);

            var linear = new LinearClassifier(
                options: new LinearClassifierOptions { Seed = seed });
            linear.Train(outer.Fit.Select(ToDocument));

            var tm = new TsetlinMachineClassifier(
                options: TsetlinMachineOptions.Default with { Seed = seed });
            tm.Train(outer.Fit.Select(ToDocument));

            double[][] linearScores = PredictAll(linear, outer.Validation, categoryIndex, categories.Length);
            double[][] tmScores = PredictAll(tm, outer.Validation, categoryIndex, categories.Length);

            bool[] linearMask = CorrectMask(linearScores, outer.Validation, categoryIndex);
            bool[] tmMask = CorrectMask(tmScores, outer.Validation, categoryIndex);
            bool[] pairMask = BlendCorrectMask(blend.LogBlend, blend.Weight, linearScores, tmScores, outer.Validation, categoryIndex);

            int linearCorrect = CountTrue(linearMask);
            int tmCorrect = CountTrue(tmMask);
            int pairCorrect = CountTrue(pairMask);
            int oracleCorrect = 0;
            int bothCorrect = 0;
            int linearOnly = 0;
            int tmOnly = 0;
            int bothWrong = 0;
            int linearWrongTmRight = 0;
            int linearWrongPairRight = 0;
            int linearRightPairWrong = 0;
            int linearWrong = 0;
            int disagreements = 0;

            for (int i = 0; i < outer.Validation.Count; i++)
            {
                bool linearRight = linearMask[i];
                bool tmRight = tmMask[i];
                bool pairRight = pairMask[i];
                int actual = categoryIndex[outer.Validation[i].Category];
                int linearBest = ArgMax(linearScores[i]);
                int tmBest = ArgMax(tmScores[i]);

                if (linearBest != tmBest)
                    disagreements++;

                if (linearRight && tmRight)
                    bothCorrect++;
                else if (linearRight)
                    linearOnly++;
                else if (tmRight)
                    tmOnly++;
                else
                    bothWrong++;

                if (!linearRight)
                {
                    linearWrong++;

                    if (tmRight)
                        linearWrongTmRight++;

                    if (pairRight)
                        linearWrongPairRight++;
                }
                else if (!pairRight)
                {
                    linearRightPairWrong++;
                }

                if (linearRight || tmRight)
                    oracleCorrect++;
            }

            (int better, int worse, double pValue) = McNemar(linearMask, pairMask);
            double count = outer.Validation.Count;
            string mode = blend.LogBlend ? "geometric" : "linear";
            double gainedOverLinear = pairCorrect - linearCorrect;
            double tmFixesShare = linearWrong == 0 ? 0 : (double)linearWrongTmRight / linearWrong;

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"seed {seed}: Linear {(double)linearCorrect / count:F4} | TM {(double)tmCorrect / count:F4} | " +
                $"Pair({mode}, w={blend.Weight:F2}) {(double)pairCorrect / count:F4} | " +
                $"Oracle {(double)oracleCorrect / count:F4}; disagreements {disagreements}; " +
                $"both={bothCorrect}, Linear-only={linearOnly}, TM-only={tmOnly}, both-wrong={bothWrong}"));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  Linear wrong: {linearWrong}, TM right on them: {linearWrongTmRight} ({tmFixesShare:P1}), " +
                $"Pair fixes: {linearWrongPairRight}, Pair breaks Linear-correct: {linearRightPairWrong}; " +
                $"net {gainedOverLinear:+0;-0;0} docs; McNemar Pair vs Linear better={better} worse={worse} " +
                $"p={pValue:0.0000}; total {watch.ElapsedMilliseconds} ms"));

            rows.Add(new PairRow("Linear", (double)linearCorrect / count, null, string.Empty));
            rows.Add(new PairRow("TM", (double)tmCorrect / count, null, string.Empty));
            rows.Add(new PairRow("Pair", (double)pairCorrect / count, blend.Weight, $"{mode}; fixes={linearWrongPairRight}"));
            rows.Add(new PairRow("Oracle", (double)oracleCorrect / count, null, string.Empty));
        }

        Console.WriteLine();
        PrintSummary(rows, options.Seeds.Length);
        return 0;
    }

    private static void PrintSummary(List<PairRow> rows, int seeds)
    {
        Console.WriteLine($"{"mode",-8} {"mean acc",10} {"detail",24}");
        Console.WriteLine(new string('-', 46));

        foreach (string name in new[] { "Linear", "TM", "Pair", "Oracle" })
        {
            List<PairRow> group = rows.Where(row => row.Name == name).ToList();
            double accuracy = group.Average(row => row.Accuracy);
            string detail = name == "Pair"
                ? $"mean w={group.Average(row => row.BlendWeight ?? 0):F2} (inner-selected)"
                : string.Empty;
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{name,-8} {accuracy,10:F4} {detail,24}"));
        }

        Console.WriteLine($"({seeds} seed(s); validation only, no official test evaluation)");
    }

    private static (bool LogBlend, double Weight) TuneBlend(
        double[][] linearScores,
        double[][] tmScores,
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
                double accuracy = ScoreBlend(
                    logBlend,
                    weight,
                    linearScores,
                    tmScores,
                    validation,
                    categoryIndex);

                if (accuracy > best.Accuracy + 1e-12
                    || (Math.Abs(accuracy - best.Accuracy) <= 1e-12 && weight > best.Weight))
                {
                    best = (logBlend, weight, accuracy);
                }
            }
        }

        return (best.LogBlend, best.Weight);
    }

    private static double ScoreBlend(
        bool logBlend,
        double weight,
        double[][] first,
        double[][] second,
        IReadOnlyList<ClassificationDocument> validation,
        Dictionary<string, int> categoryIndex)
    {
        int correct = 0;

        for (int i = 0; i < validation.Count; i++)
        {
            int actual = categoryIndex[validation[i].Category];
            int best = 0;
            double bestScore = double.NegativeInfinity;

            for (int category = 0; category < first[i].Length; category++)
            {
                double a = first[i][category];
                double b = second[i][category];
                double score = logBlend
                    ? (weight * Math.Log(Math.Max(a, 1e-12)))
                        + ((1 - weight) * Math.Log(Math.Max(b, 1e-12)))
                    : (weight * a) + ((1 - weight) * b);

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

    private static bool[] BlendCorrectMask(
        bool logBlend,
        double weight,
        double[][] first,
        double[][] second,
        IReadOnlyList<ClassificationDocument> validation,
        Dictionary<string, int> categoryIndex)
    {
        var mask = new bool[validation.Count];

        for (int i = 0; i < validation.Count; i++)
        {
            int actual = categoryIndex[validation[i].Category];
            int best = 0;
            double bestScore = double.NegativeInfinity;

            for (int category = 0; category < first[i].Length; category++)
            {
                double a = first[i][category];
                double b = second[i][category];
                double score = logBlend
                    ? (weight * Math.Log(Math.Max(a, 1e-12)))
                        + ((1 - weight) * Math.Log(Math.Max(b, 1e-12)))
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
                            Console.Error.WriteLine("classification-pair: --seeds expects comma-separated non-negative integers.");
                            return false;
                        }

                        seeds.Add(seed);
                    }

                    if (seeds.Count == 0)
                    {
                        Console.Error.WriteLine("classification-pair: --seeds needs at least one seed.");
                        return false;
                    }

                    break;

                default:
                    Console.Error.WriteLine($"classification-pair: unknown or invalid argument '{args[i]}'.");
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

        public ClassificationTextMode TextMode { get; set; } = ClassificationTextMode.SubjectAndBody;

        public int[] Seeds { get; set; } = DefaultSeeds;
    }
}
