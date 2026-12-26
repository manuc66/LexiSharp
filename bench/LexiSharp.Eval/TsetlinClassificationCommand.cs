using System.Diagnostics;
using System.Globalization;
using System.Text;
using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Eval;

/// <summary>One classifier's measured result on the fixed benchmark split.</summary>
internal sealed record TsetlinBenchmarkRow(
    string Name,
    double Accuracy,
    double TrainMilliseconds,
    double PredictMilliseconds);

/// <summary>
/// The <c>classification-tsetlin</c> verb: a fixed, reproducible comparison of the Fuzzy-Pattern
/// Tsetlin Machine against Naive Bayes, the linear classifier and the greedy decision tree on
/// 20 Newsgroups, plus vocabulary-coverage diagnostics and the seed variance of the Tsetlin
/// machine.
/// </summary>
internal static class TsetlinClassificationCommand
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
        List<ClassificationDocument> test;
        string evaluationLabel;

        if (options.UseTestSplit)
        {
            test = TakePerClass(corpus.Test, options.PerClass);
            evaluationLabel = "official test split (--test)";
        }
        else
        {
            if (options.SplitMode == ClassificationSplitMode.Chronological)
            {
                int missingDates = train.Count(document => document.Timestamp is null);
                if (missingDates > 0)
                {
                    Console.Error.WriteLine(
                        $"classification-tsetlin: chronological split needs a Date header; " +
                        $"{missingDates}/{train.Count} documents are missing one in the prepared 20 Newsgroups " +
                        "archive. Use --split article-order for the explicit article-id proxy or --split holdout.");
                    return 2;
                }
            }

            if (options.SplitMode == ClassificationSplitMode.ArticleOrder)
            {
                Console.WriteLine(
                    "Article-order split: ordering by numeric article id per category; " +
                    "this is a time proxy, not parsed timestamps.");
            }

            ClassificationSplit split = ClassificationSplitModes.Split(
                train,
                options.ValidationFraction,
                options.SplitMode);
            train = split.Fit.ToList();
            test = split.Validation.ToList();
            evaluationLabel = ClassificationSplitModes.Describe(
                options.SplitMode,
                options.ValidationFraction);
        }

        if (train.Count == 0 || test.Count == 0)
        {
            Console.Error.WriteLine("classification-tsetlin: the selected split is empty.");
            return 2;
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"20 Newsgroups ({corpus.Name}): {train.Count} fit, {test.Count} evaluated, {corpus.Categories.Count} categories"));
        Console.WriteLine($"Evaluation: {evaluationLabel}");

        if (options.UseTestSplit)
        {
            Console.WriteLine(
                "Warning: --test scores the official test split. Choose configuration on the default " +
                "validation split first; use this only for the final report.");
        }

        bool tsetlinMachine = string.Equals(options.Engine, "tm", StringComparison.Ordinal);
        string engineName = tsetlinMachine ? "TM" : "FPTM";
        Console.WriteLine(tsetlinMachine
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"TM config: clauses={options.ClausesPerClass}, epochs={options.Epochs}, margin={options.VoteMargin}, " +
                $"specificity={options.Specificity}, L={options.MaxClauseLiterals}, " +
                $"max-features={options.MaxFeatures}, negated-literals={options.AllowNegatedLiterals}, " +
                $"max-negated-lits={options.MaxNegatedLiteralsPerClause}, max-ngram={options.MaxNgram}, " +
                $"stopwords={options.RemoveStopWords}, per-class={options.PerClass}, seeds={string.Join(',', options.Seeds)}")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"FPTM config: clauses={options.ClausesPerClass}, epochs={options.Epochs}, margin={options.VoteMargin}, " +
                $"specificity={options.Specificity}, L={options.MaxClauseLiterals}, LF={options.MaxFuzzyFailures}, " +
                $"max-features={options.MaxFeatures}, candidate-limit={options.FeedbackCandidateLimit}, " +
                $"max-ngram={options.MaxNgram}, stopwords={options.RemoveStopWords}, " +
                $"per-class={options.PerClass}, seeds={string.Join(',', options.Seeds)}"));
        Console.WriteLine();

        var rows = new List<TsetlinBenchmarkRow>
        {
            FromMetrics(ClassificationEvaluation.MeasureNaiveBayes(train, test)),
            FromMetrics(ClassificationEvaluation.MeasureClassifier(
                "Linear",
                train,
                test,
                () => new LinearClassifier(),
                confidence: false)),
            FromMetrics(ClassificationEvaluation.MeasureDecisionTree(
                train,
                test,
                new DecisionTreeOptions
                {
                    MaxDepth = 12,
                    MinDocumentsPerLeaf = 5,
                    MinDocumentFrequency = 2,
                })),
        };

        Console.WriteLine($"{"model",-22} {"accuracy",10} {"train ms",12} {"predict ms",12}");
        Console.WriteLine(new string('-', 60));

        foreach (TsetlinBenchmarkRow row in rows)
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{row.Name,-22} {row.Accuracy,10:F4} {row.TrainMilliseconds,12:F0} {row.PredictMilliseconds,12:F0}"));
        }

        double[] accuracies = new double[options.Seeds.Length];
        var trainMilliseconds = new double[options.Seeds.Length];
        var predictMilliseconds = new double[options.Seeds.Length];
        IReadOnlyList<string>? firstVocabulary = null;
        string[] categoryNames = corpus.Categories.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var categoryIndex = new Dictionary<string, int>(categoryNames.Length, StringComparer.Ordinal);

        for (int i = 0; i < categoryNames.Length; i++)
            categoryIndex[categoryNames[i]] = i;

        var ensembleSums = options.Seeds.Length > 1 ? new double[test.Count][] : null;

        for (int i = 0; i < options.Seeds.Length; i++)
        {
            int seed = options.Seeds[i];
            TextFeatureSource features = CreateFeatures(options);
            ITextClassifier model;
            IReadOnlyList<string> vocabulary;

            if (tsetlinMachine)
            {
                var tm = new TsetlinMachineClassifier(features, new TsetlinMachineOptions
                {
                    ClausesPerClass = options.ClausesPerClass,
                    Epochs = options.Epochs,
                    VoteMargin = options.VoteMargin,
                    Specificity = options.Specificity,
                    MaxClauseLiterals = options.MaxClauseLiterals,
                    MaxFeatures = options.MaxFeatures,
                    Seed = seed,
                    AllowNegatedLiterals = options.AllowNegatedLiterals,
                    MaxNegatedLiteralsPerClause = options.MaxNegatedLiteralsPerClause,
                });
                model = tm;
                var tmWatch = Stopwatch.StartNew();
                tm.Train(train.Select(ToDocument));
                tmWatch.Stop();
                trainMilliseconds[i] = tmWatch.Elapsed.TotalMilliseconds;
                vocabulary = tm.Vocabulary;
            }
            else
            {
                var fptm = new FuzzyPatternTsetlinClassifier(features, new FuzzyPatternTsetlinOptions
                {
                    ClausesPerClass = options.ClausesPerClass,
                    Epochs = options.Epochs,
                    VoteMargin = options.VoteMargin,
                    Specificity = options.Specificity,
                    MaxClauseLiterals = options.MaxClauseLiterals,
                    MaxFuzzyFailures = options.MaxFuzzyFailures,
                    MaxFeatures = options.MaxFeatures,
                    FeedbackCandidateLimit = options.FeedbackCandidateLimit,
                    Seed = seed,
                });
                model = fptm;
                var fptmWatch = Stopwatch.StartNew();
                fptm.Train(train.Select(ToDocument));
                fptmWatch.Stop();
                trainMilliseconds[i] = fptmWatch.Elapsed.TotalMilliseconds;
                vocabulary = fptm.Vocabulary;
            }

            var watch = Stopwatch.StartNew();
            int correct = 0;

            for (int d = 0; d < test.Count; d++)
            {
                ClassificationDocument document = test[d];
                IReadOnlyList<ClassificationResult> predictions = model.Predict(document.Text, limit: int.MaxValue);

                if (predictions.Count > 0
                    && string.Equals(predictions[0].Category, document.Category, StringComparison.Ordinal))
                {
                    correct++;
                }

                if (ensembleSums is not null)
                {
                    double[] sums = ensembleSums[d] ??= new double[categoryNames.Length];

                    foreach (ClassificationResult prediction in predictions)
                        sums[categoryIndex[prediction.Category]] += prediction.Probability;
                }
            }

            watch.Stop();
            predictMilliseconds[i] = watch.Elapsed.TotalMilliseconds;
            accuracies[i] = (double)correct / test.Count;
            firstVocabulary ??= vocabulary;

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{engineName} seed {seed,-10} {accuracies[i],10:F4} {trainMilliseconds[i],12:F0} {predictMilliseconds[i],12:F0}"));
        }

        double mean = accuracies.Average();
        double standardDeviation = SampleStandardDeviation(accuracies);
        Console.WriteLine(new string('-', 60));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{engineName + " mean±sd",-22} {mean,10:F4} ± {standardDeviation:F4}"));

        if (ensembleSums is not null)
        {
            int ensembleCorrect = 0;

            for (int d = 0; d < test.Count; d++)
            {
                double[] sums = ensembleSums[d];
                int best = 0;

                for (int c = 1; c < sums.Length; c++)
                {
                    if (sums[c] > sums[best])
                        best = c;
                }

                if (string.Equals(categoryNames[best], test[d].Category, StringComparison.Ordinal))
                    ensembleCorrect++;
            }

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{engineName} ensemble({options.Seeds.Length}) { (double)ensembleCorrect / test.Count,10:F4}"));
        }

        if (firstVocabulary is not null)
            PrintCoverage(options, firstVocabulary, train, test);

        if (options.ExportMatrixDir is not null && firstVocabulary is not null)
        {
            ExportMatrix(options, firstVocabulary, train, test, categoryNames);
        }

        return 0;
    }

    private static void PrintCoverage(
        CommandOptions options,
        IReadOnlyList<string> modelVocabulary,
        IReadOnlyList<ClassificationDocument> train,
        IReadOnlyList<ClassificationDocument> test)
    {
        var vocabulary = new HashSet<string>(modelVocabulary, StringComparer.Ordinal);
        TextFeatureSource features = CreateFeatures(options);
        var counts = test.Select(document =>
        {
            IFeatureSet set = features.FeaturesOf(ToDocument(document));
            int count = 0;

            foreach (string feature in set.Features)
            {
                if (set.State(feature) == FeatureState.Present && vocabulary.Contains(feature))
                    count++;
            }

            return count;
        }).ToList();

        double average = counts.Count == 0 ? 0 : counts.Average();
        int zero = counts.Count(count => count == 0);
        int min = counts.Count == 0 ? 0 : counts.Min();
        int max = counts.Count == 0 ? 0 : counts.Max();

        Console.WriteLine();
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Coverage: vocabulary={vocabulary.Count}, selected features present per evaluated document " +
            $"avg={average:F1}, min={min}, max={max}, zero={zero}/{counts.Count} (fit {train.Count})"));
    }

    private static TextFeatureSource CreateFeatures(CommandOptions options) =>
        new(
            new Tokenizer(new TokenizerOptions
            {
                RemoveStopWords = options.RemoveStopWords,
            }),
            emitTermFrequency: false,
            maxNgram: options.MaxNgram);

    private static SearchDocument ToDocument(ClassificationDocument document) =>
        new(document.Id, document.Text, Category: document.Category);

    private static TsetlinBenchmarkRow FromMetrics(ClassificationMetrics metrics) =>
        new(
            metrics.Method,
            metrics.Accuracy,
            metrics.TrainTime.TotalMilliseconds,
            metrics.PredictTime.TotalMilliseconds);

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

    private static void ExportMatrix(
        CommandOptions options,
        IReadOnlyList<string> vocabulary,
        IReadOnlyList<ClassificationDocument> fit,
        IReadOnlyList<ClassificationDocument> evaluated,
        string[] categoryNames)
    {
        string directory = Path.GetFullPath(options.ExportMatrixDir!);
        Directory.CreateDirectory(directory);
        var categoryIndex = new Dictionary<string, int>(categoryNames.Length, StringComparer.Ordinal);

        for (int i = 0; i < categoryNames.Length; i++)
            categoryIndex[categoryNames[i]] = i;

        TextFeatureSource features = CreateFeatures(options);
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        File.WriteAllLines(Path.Combine(directory, "vocabulary.txt"), vocabulary, encoding);
        WriteMatrix(Path.Combine(directory, "fit.tsv"), fit, vocabulary, features, categoryIndex, encoding);
        WriteMatrix(Path.Combine(directory, "eval.tsv"), evaluated, vocabulary, features, categoryIndex, encoding);
        Console.WriteLine($"Exported reference matrix ({vocabulary.Count} features) to {directory}");

        static void WriteMatrix(
            string path,
            IReadOnlyList<ClassificationDocument> documents,
            IReadOnlyList<string> vocabulary,
            TextFeatureSource features,
            Dictionary<string, int> categoryIndex,
            Encoding encoding)
        {
            var vocabularySet = new HashSet<string>(vocabulary, StringComparer.Ordinal);
            using var writer = new StreamWriter(path, append: false, encoding);
            writer.Write(vocabulary.Count);
            writer.Write('\n');

            foreach (ClassificationDocument document in documents)
            {
                IFeatureSet set = features.FeaturesOf(new SearchDocument(document.Id, document.Text, Category: document.Category));
                writer.Write(categoryIndex[document.Category]);
                writer.Write('\t');

                for (int i = 0; i < vocabulary.Count; i++)
                {
                    if (i > 0)
                        writer.Write(' ');

                    string feature = vocabulary[i];
                    bool present = vocabularySet.Contains(feature)
                        && set.State(feature) == FeatureState.Present;
                    writer.Write(present ? '1' : '0');
                }

                writer.Write('\n');
            }
        }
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

                case "--clauses" when i + 1 < args.Length
                    && CommandParsing.TryPositiveInt(args[i + 1], out int clauses)
                    && clauses % 2 == 0:
                    options.ClausesPerClass = clauses;
                    options.ClausesSpecified = true;
                    i++;
                    break;

                case "--epochs" when i + 1 < args.Length
                    && CommandParsing.TryPositiveInt(args[i + 1], out int epochs):
                    options.Epochs = epochs;
                    i++;
                    break;

                case "--margin" when i + 1 < args.Length
                    && CommandParsing.TryPositiveInt(args[i + 1], out int margin):
                    options.VoteMargin = margin;
                    options.MarginSpecified = true;
                    i++;
                    break;

                case "--specificity" when i + 1 < args.Length
                    && CommandParsing.TryPositiveInt(args[i + 1], out int specificity):
                    options.Specificity = specificity;
                    i++;
                    break;

                case "--max-literals" when i + 1 < args.Length
                    && CommandParsing.TryPositiveInt(args[i + 1], out int literals):
                    options.MaxClauseLiterals = literals;
                    i++;
                    break;

                case "--max-failures" when i + 1 < args.Length
                    && CommandParsing.TryPositiveInt(args[i + 1], out int failures):
                    options.MaxFuzzyFailures = failures;
                    i++;
                    break;

                case "--no-negated-literals":
                    options.AllowNegatedLiterals = false;
                    break;

                case "--max-negated-literals" when i + 1 < args.Length
                    && CommandParsing.TryNonNegativeInt(args[i + 1], out int maxNegatedLiterals):
                    options.MaxNegatedLiteralsPerClause = maxNegatedLiterals;
                    i++;
                    break;

                case "--max-features" when i + 1 < args.Length
                    && CommandParsing.TryPositiveInt(args[i + 1], out int features):
                    options.MaxFeatures = features;
                    i++;
                    break;

                case "--candidate-limit" when i + 1 < args.Length
                    && CommandParsing.TryNonNegativeInt(args[i + 1], out int candidateLimit):
                    options.FeedbackCandidateLimit = candidateLimit;
                    i++;
                    break;

                case "--engine" when i + 1 < args.Length:
                    if (!string.Equals(args[i + 1], "fptm", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(args[i + 1], "tm", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.Error.WriteLine("classification-tsetlin: --engine expects 'fptm' or 'tm'.");
                        return false;
                    }

                    options.Engine = args[i + 1].ToLowerInvariant();
                    i++;
                    break;

                case "--max-ngram" when i + 1 < args.Length
                    && CommandParsing.TryPositiveInt(args[i + 1], out int maxNgram):
                    options.MaxNgram = maxNgram;
                    i++;
                    break;

                case "--remove-stopwords":
                    options.RemoveStopWords = true;
                    break;

                case "--text" when i + 1 < args.Length
                    && CommandParsing.TryTextMode(args[i + 1], out ClassificationTextMode mode):
                    options.TextMode = mode;
                    i++;
                    break;

                case "--test":
                    options.UseTestSplit = true;
                    break;

                case "--validation" when i + 1 < args.Length
                    && CommandParsing.TryFraction(args[i + 1], out double validationFraction):
                    options.ValidationFraction = validationFraction;
                    i++;
                    break;

                case "--split" when i + 1 < args.Length:
                    if (!ClassificationSplitModes.TryParse(args[i + 1], out ClassificationSplitMode splitMode))
                    {
                        Console.Error.WriteLine("classification-tsetlin: --split expects 'holdout', 'chronological' or 'article-order'.");
                        return false;
                    }

                    options.SplitMode = splitMode;
                    i++;
                    break;

                case "--export-matrix" when i + 1 < args.Length:
                    options.ExportMatrixDir = args[++i];
                    break;

                case "--seeds" when i + 1 < args.Length:
                    i++;
                    seeds.Clear();

                    foreach (string part in args[i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!CommandParsing.TryNonNegativeInt(part, out int seed))
                        {
                            Console.Error.WriteLine("classification-tsetlin: --seeds expects comma-separated non-negative integers.");
                            return false;
                        }

                        seeds.Add(seed);
                    }

                    if (seeds.Count == 0)
                    {
                        Console.Error.WriteLine("classification-tsetlin: --seeds needs at least one seed.");
                        return false;
                    }

                    break;

                default:
                    Console.Error.WriteLine($"classification-tsetlin: unknown or invalid argument '{args[i]}'.");
                    return false;
            }
        }

        if (seeds.Count > 0)
            options.Seeds = [.. seeds];

        if (options.Engine == "tm")
        {
            if (!options.ClausesSpecified)
                options.ClausesPerClass = TsetlinMachineOptions.Default.ClausesPerClass;

            if (!options.MarginSpecified)
                options.VoteMargin = TsetlinMachineOptions.Default.VoteMargin;
        }

        return true;
    }

    private sealed class CommandOptions
    {
        public string DataBaseDir { get; set; } = Path.Combine(AppContext.BaseDirectory, "../../../data");

        public int PerClass { get; set; } = 0;

        public int ClausesPerClass { get; set; } = 128;

        public int Epochs { get; set; } = 20;

        public int VoteMargin { get; set; } = 14;

        public int Specificity { get; set; } = 32;

        public int MaxClauseLiterals { get; set; } = 8;

        public int MaxFuzzyFailures { get; set; } = 1;

        public string Engine { get; set; } = "fptm";

        public bool ClausesSpecified { get; set; }

        public bool MarginSpecified { get; set; }

        public int MaxFeatures { get; set; } = 512;

        public bool AllowNegatedLiterals { get; set; } = true;

        public int MaxNegatedLiteralsPerClause { get; set; } = int.MaxValue;

        public int FeedbackCandidateLimit { get; set; }

        public int MaxNgram { get; set; } = 1;

        public bool RemoveStopWords { get; set; }

        public bool UseTestSplit { get; set; }

        public string? ExportMatrixDir { get; set; }

        public double ValidationFraction { get; set; } = 0.15;

        public ClassificationSplitMode SplitMode { get; set; } = ClassificationSplitMode.HoldOut;

        public ClassificationTextMode TextMode { get; set; } = ClassificationTextMode.SubjectAndBody;

        public int[] Seeds { get; set; } = DefaultSeeds;
    }
}
