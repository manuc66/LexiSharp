using System.Diagnostics;
using System.Globalization;
using System.Text;

using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Linguistics;

namespace LexiSharp.Eval;

/// <summary>
/// The <c>classification-memory</c> verb: measures the accuracy/memory curve of the linear
/// classifier (top-k chi-square vocabulary and feature hashing) and the Tsetlin Machine
/// (dense state and a sparse compressed inference representation) on 20 Newsgroups.
/// Validation only; the official test split is never evaluated.
/// </summary>
internal static class ClassificationMemoryCommand
{
    private static readonly int[] DefaultFeatureCounts = [512, 1024, 2048, 4096];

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
            Console.Error.WriteLine("classification-memory: the selected split is empty.");
            return 2;
        }

        ClassificationSplit outer = ClassificationEvaluation.HoldOut(train, options.ValidationFraction);

        if (outer.Fit.Count == 0 || outer.Validation.Count == 0)
        {
            Console.Error.WriteLine("classification-memory: the selected split is too small.");
            return 2;
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"20 Newsgroups ({corpus.Name}): {outer.Fit.Count} fit, {outer.Validation.Count} validation; validation holdout only, official test is not evaluated."));
        Console.WriteLine($"Feature budgets: {string.Join(", ", options.FeatureCounts)}; seeds: {string.Join(", ", options.Seeds)}");
        Console.WriteLine();

        var rows = new List<MemoryRow>();

        foreach (int seed in options.Seeds)
        {
            var seedWatch = Stopwatch.StartNew();

            foreach (int featureCount in options.FeatureCounts)
            {
                FeatureSelection selection = FeatureSelector.Select(
                    outer.Fit.Select(ToDocument),
                    new FeatureSelectionOptions
                    {
                        MaxTerms = featureCount,
                        MinDocumentFrequency = 1,
                    });

                // Linear with the same top-k chi-square vocabulary budget as the TM.
                var topKFeatures = new LimitedFeatureSource(
                    new TextFeatureSource(),
                    selection.Terms);
                var topKLinear = new LinearClassifier(
                    topKFeatures,
                    new LinearClassifierOptions { Seed = seed });
                var watch = Stopwatch.StartNew();
                topKLinear.Train(outer.Fit.Select(ToDocument));
                long topKTrainMs = watch.ElapsedMilliseconds;
                double topKAccuracy = Evaluate(topKLinear, outer.Validation);
                long topKSize = SerializedSize(topKLinear);
                rows.Add(new MemoryRow("Linear-topK", featureCount, topKAccuracy, topKSize, topKTrainMs, seed, 0));

                // Linear with deterministic feature hashing to exactly D dimensions.
                var hashed = new LinearClassifier(
                    new HashedFeatureSource(featureCount),
                    new LinearClassifierOptions { Seed = seed });
                watch.Restart();
                hashed.Train(outer.Fit.Select(ToDocument));
                long hashTrainMs = watch.ElapsedMilliseconds;
                double hashAccuracy = Evaluate(hashed, outer.Validation);
                long hashSize = SerializedSize(hashed);
                rows.Add(new MemoryRow("Linear-hash", featureCount, hashAccuracy, hashSize, hashTrainMs, seed, 0));

                // Canonical Tsetlin Machine at the same feature budget.
                var tm = new TsetlinMachineClassifier(
                    options: TsetlinMachineOptions.Default with
                    {
                        MaxFeatures = featureCount,
                        Seed = seed,
                    });
                watch.Restart();
                tm.Train(outer.Fit.Select(ToDocument));
                long tmTrainMs = watch.ElapsedMilliseconds;
                double tmAccuracy = Evaluate(tm, outer.Validation);
                long tmSize = SerializedSize(tm);
                long denseBytes = DenseStateBytes(tm);
                CompressedReport compressed = CompressAndVerify(tm, outer.Validation);
                rows.Add(new MemoryRow(
                    "TM-dense-state",
                    featureCount,
                    tmAccuracy,
                    denseBytes,
                    tmTrainMs,
                    seed,
                    compressed.AverageLiterals));
                rows.Add(new MemoryRow(
                    "TM-serialized",
                    featureCount,
                    compressed.Accuracy,
                    tmSize,
                    tmTrainMs,
                    seed,
                    compressed.AverageLiterals));

                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"F={featureCount,4} | Linear-topK acc={topKAccuracy:F4} size={FormatSize(topKSize)} train={topKTrainMs}ms"));
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"       | Linear-hash acc={hashAccuracy:F4} size={FormatSize(hashSize)} train={hashTrainMs}ms"));
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"       | TM acc={tmAccuracy:F4} dense-state={FormatSize(denseBytes)} serialized={FormatSize(tmSize)} " +
                    $"avgLit={compressed.AverageLiterals:F2} maxLit={compressed.MaxLiterals} empty={compressed.EmptyClauses} " +
                    $"compressedAcc={compressed.Accuracy:F4} match={compressed.MatchesDense} train={tmTrainMs}ms"));
            }

            Console.WriteLine($"seed {seed} total {seedWatch.ElapsedMilliseconds} ms");
            Console.WriteLine();
        }

        PrintSummary(rows, options.Seeds.Length);
        return 0;
    }

    private static void PrintSummary(List<MemoryRow> rows, int seeds)
    {
        Console.WriteLine($"{"mode",-16} {"F",5} {"mean acc",10} {"sd",7} {"size",10} {"train ms",9}");
        Console.WriteLine(new string('-', 60));

        var groups = rows
            .GroupBy(row => (row.Mode, row.FeatureCount))
            .Select(group => new SummaryRow(
                group.Key.Mode,
                group.Key.FeatureCount,
                group.Average(row => row.Accuracy),
                StandardDeviation(group.Select(row => row.Accuracy).ToArray()),
                (long)group.Average(row => row.MemoryBytes),
                (long)group.Average(row => row.TrainMs)))
            .OrderBy(row => row.Mode, StringComparer.Ordinal)
            .ThenBy(row => row.FeatureCount)
            .ToList();

        foreach (var group in groups)
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{group.Mode,-16} {group.FeatureCount,5} {group.Accuracy,10:F4} {group.StandardDeviation,7:F4} " +
                $"{FormatSize(group.MemoryBytes),10} {group.TrainMs,9}"));
        }

        Console.WriteLine();

        foreach (string mode in new[] { "Linear-topK", "Linear-hash", "TM-dense-state", "TM-serialized" })
        {
            Console.WriteLine(ThresholdLine(groups, mode, 0.80));
            Console.WriteLine(ThresholdLine(groups, mode, 0.85));
        }

        Console.WriteLine($"({seeds} seed(s); validation only, no official test evaluation)");
    }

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

    private static string ThresholdLine(
        List<SummaryRow> groups,
        string mode,
        double threshold)
    {
        SummaryRow? winner = groups
            .Where(row => row.Mode == mode && row.Accuracy >= threshold)
            .OrderBy(row => row.MemoryBytes)
            .ThenByDescending(row => row.Accuracy)
            .FirstOrDefault();

        return winner is null
            ? string.Create(CultureInfo.InvariantCulture, $"threshold {threshold:F2} {mode}: not reached")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"threshold {threshold:F2} {mode}: F={winner.FeatureCount}, mean acc={winner.Accuracy:F4}, size={FormatSize(winner.MemoryBytes)}");
    }

    private static double Evaluate(ITextClassifier model, IReadOnlyList<ClassificationDocument> validation)
    {
        int correct = 0;

        foreach (ClassificationDocument document in validation)
        {
            string? predicted = model.PredictBest(document.Text);

            if (string.Equals(predicted, document.Category, StringComparison.Ordinal))
                correct++;
        }

        return validation.Count == 0 ? 0 : (double)correct / validation.Count;
    }

    private static long DenseStateBytes(TsetlinMachineClassifier model)
    {
        int literals = 2 * model.Vocabulary.Count;
        int chunks = (literals + 31) / 32;
        return (long)model.Categories.Count
            * TsetlinMachineOptions.Default.ClausesPerClass
            * chunks
            * 8
            * sizeof(uint);
    }

    private static long SerializedSize(ITextClassifier model)
    {
        using var stream = new MemoryStream();
        ClassificationModelSerializer.Save(model, stream);
        return stream.Length;
    }

    private static CompressedReport CompressAndVerify(
        TsetlinMachineClassifier model,
        IReadOnlyList<ClassificationDocument> validation)
    {
        string[] categories = model.Categories.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var categoryIndex = new Dictionary<string, int>(categories.Length, StringComparer.Ordinal);
        for (int i = 0; i < categories.Length; i++)
            categoryIndex[categories[i]] = i;

        string[] vocabulary = model.Vocabulary.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var vocabularyIndex = new Dictionary<string, int>(vocabulary.Length, StringComparer.Ordinal);
        for (int i = 0; i < vocabulary.Length; i++)
            vocabularyIndex[vocabulary[i]] = i;

        int featureCount = vocabulary.Length;
        var clauses = new List<CompressedClause>[categories.Length];
        for (int c = 0; c < categories.Length; c++)
            clauses[c] = new List<CompressedClause>();

        foreach (TsetlinClause clause in model.Clauses)
        {
            var literals = new List<int>(clause.Literals.Count);

            foreach (TsetlinLiteral literal in clause.Literals)
            {
                int id = vocabularyIndex[literal.Feature];
                literals.Add(literal.Negated ? featureCount + id : id);
            }

            literals.Sort();
            clauses[categoryIndex[clause.Category]].Add(new CompressedClause(clause.Index, literals.ToArray()));
        }

        for (int c = 0; c < clauses.Length; c++)
            clauses[c].Sort((left, right) => left.Index.CompareTo(right.Index));

        int totalLiterals = 0;
        int maxLiterals = 0;
        int emptyClauses = 0;
        int nonEmpty = 0;

        for (int c = 0; c < clauses.Length; c++)
        {
            foreach (CompressedClause clause in clauses[c])
            {
                totalLiterals += clause.Literals.Length;
                maxLiterals = Math.Max(maxLiterals, clause.Literals.Length);

                if (clause.Literals.Length == 0)
                    emptyClauses++;
                else
                    nonEmpty++;
            }
        }

        long compressedBytes = CompressedSize(categories, vocabulary, clauses);
        var features = new TextFeatureSource();
        int correct = 0;
        int matchesDense = 0;

        for (int i = 0; i < validation.Count; i++)
        {
            IFeatureSet featureSet = features.FeaturesOf(ToDocument(validation[i]));
            var present = new bool[featureCount];

            foreach (string feature in featureSet.Features)
            {
                if (featureSet.State(feature) == FeatureState.Present
                    && vocabularyIndex.TryGetValue(feature, out int id))
                {
                    present[id] = true;
                }
            }

            int bestCategory = 0;
            int bestScore = int.MinValue;

            for (int c = 0; c < categories.Length; c++)
            {
                int score = 0;

                foreach (CompressedClause clause in clauses[c])
                {
                    if (clause.Literals.Length == 0)
                        continue;

                    bool matches = true;

                    foreach (int literal in clause.Literals)
                    {
                        bool negated = literal >= featureCount;
                        int feature = negated ? literal - featureCount : literal;

                        if (present[feature] == negated)
                        {
                            matches = false;
                            break;
                        }
                    }

                    if (matches)
                        score += clause.Index % 2 == 0 ? 1 : -1;
                }

                score = Math.Clamp(score, -TsetlinMachineOptions.Default.VoteMargin, TsetlinMachineOptions.Default.VoteMargin);

                if (score > bestScore)
                {
                    bestScore = score;
                    bestCategory = c;
                }
            }

            string densePrediction = model.PredictBest(validation[i].Text) ?? string.Empty;
            string sparsePrediction = categories[bestCategory];

            if (string.Equals(sparsePrediction, densePrediction, StringComparison.Ordinal))
                matchesDense++;

            if (string.Equals(sparsePrediction, validation[i].Category, StringComparison.Ordinal))
                correct++;
        }

        return new CompressedReport(
            compressedBytes,
            emptyClauses == 0 ? 0 : (double)totalLiterals / nonEmpty,
            maxLiterals,
            emptyClauses,
            validation.Count == 0 ? 0 : (double)correct / validation.Count,
            matchesDense == validation.Count);
    }

    private static long CompressedSize(
        string[] categories,
        string[] vocabulary,
        List<CompressedClause>[] clauses)
    {
        using var stream = new MemoryStream();
        WriteVarInt(stream, (uint)categories.Length);

        foreach (string category in categories)
            WriteString(stream, category);

        WriteVarInt(stream, (uint)vocabulary.Length);

        foreach (string feature in vocabulary)
            WriteString(stream, feature);

        WriteOptions(stream, TsetlinMachineOptions.Default with { MaxFeatures = vocabulary.Length });

        for (int c = 0; c < clauses.Length; c++)
        {
            WriteVarInt(stream, (uint)clauses[c].Count);

            foreach (CompressedClause clause in clauses[c])
            {
                WriteVarInt(stream, (uint)clause.Literals.Length);
                int previous = 0;

                foreach (int literal in clause.Literals)
                {
                    WriteVarInt(stream, (uint)(literal - previous));
                    previous = literal;
                }
            }
        }

        return stream.Length;
    }

    private static void WriteOptions(Stream stream, TsetlinMachineOptions options)
    {
        WriteVarInt(stream, (uint)options.ClausesPerClass);
        WriteVarInt(stream, (uint)options.Epochs);
        WriteVarInt(stream, (uint)options.VoteMargin);
        WriteVarInt(stream, (uint)options.Specificity);
        WriteVarInt(stream, (uint)options.MaxClauseLiterals);
        WriteVarInt(stream, (uint)options.MaxFeatures);
        stream.Write(BitConverter.GetBytes(options.Temperature));
        WriteVarInt(stream, (uint)options.Seed);
    }

    private static void WriteString(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteVarInt(stream, (uint)bytes.Length);
        stream.Write(bytes);
    }

    private static void WriteVarInt(Stream stream, uint value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        stream.WriteByte((byte)value);
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / (1024.0 * 1024.0):F2}MiB"
            : bytes >= 1024
                ? $"{bytes / 1024.0:F1}KiB"
                : $"{bytes}B";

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
        var featureCounts = new List<int>();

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

                case "--feature-counts" when i + 1 < args.Length:
                    i++;
                    featureCounts.Clear();

                    foreach (string part in args[i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!CommandParsing.TryPositiveInt(part, out int featureCount))
                        {
                            Console.Error.WriteLine("classification-memory: --feature-counts expects positive integers.");
                            return false;
                        }

                        featureCounts.Add(featureCount);
                    }

                    if (featureCounts.Count == 0)
                    {
                        Console.Error.WriteLine("classification-memory: --feature-counts needs at least one value.");
                        return false;
                    }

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
                            Console.Error.WriteLine("classification-memory: --seeds expects comma-separated non-negative integers.");
                            return false;
                        }

                        seeds.Add(seed);
                    }

                    if (seeds.Count == 0)
                    {
                        Console.Error.WriteLine("classification-memory: --seeds needs at least one seed.");
                        return false;
                    }

                    break;

                default:
                    Console.Error.WriteLine($"classification-memory: unknown or invalid argument '{args[i]}'.");
                    return false;
            }
        }

        if (seeds.Count > 0)
            options.Seeds = [.. seeds];

        if (featureCounts.Count > 0)
            options.FeatureCounts = [.. featureCounts];

        return true;
    }

    private sealed class CommandOptions
    {
        public string DataBaseDir { get; set; } = Path.Combine(AppContext.BaseDirectory, "../../../data");

        public int PerClass { get; set; }

        public double ValidationFraction { get; set; } = 0.15;

        public ClassificationTextMode TextMode { get; set; } = ClassificationTextMode.SubjectAndBody;

        public int[] FeatureCounts { get; set; } = DefaultFeatureCounts;

        public int[] Seeds { get; set; } = [7];
    }

    private sealed record CompressedClause(int Index, int[] Literals);

    private sealed record CompressedReport(
        long CompressedBytes,
        double AverageLiterals,
        int MaxLiterals,
        int EmptyClauses,
        double Accuracy,
        bool MatchesDense);

    private sealed record MemoryRow(
        string Mode,
        int FeatureCount,
        double Accuracy,
        long MemoryBytes,
        long TrainMs,
        int Seed,
        double AverageLiterals);

    private sealed record SummaryRow(
        string Mode,
        int FeatureCount,
        double Accuracy,
        double StandardDeviation,
        long MemoryBytes,
        long TrainMs);

    private sealed class LimitedFeatureSource : IFeatureSource<SearchDocument>
    {
        private readonly IFeatureSource<SearchDocument> _inner;
        private readonly IReadOnlySet<string> _vocabulary;

        public LimitedFeatureSource(IFeatureSource<SearchDocument> inner, IReadOnlySet<string> vocabulary)
        {
            _inner = inner;
            _vocabulary = vocabulary;
        }

        public IFeatureSet FeaturesOf(SearchDocument item)
        {
            IFeatureSet set = _inner.FeaturesOf(item);
            var names = new List<string>();

            foreach (string feature in set.Features)
            {
                if (set.State(feature) == FeatureState.Present && _vocabulary.Contains(feature))
                    names.Add(feature);
            }

            return new FeatureSet(names);
        }
    }

    private sealed class HashedFeatureSource : IFeatureSource<SearchDocument>
    {
        private readonly int _dimensions;
        private readonly TextFeatureSource _inner = new();

        public HashedFeatureSource(int dimensions)
        {
            _dimensions = dimensions;
        }

        public IFeatureSet FeaturesOf(SearchDocument item)
        {
            IFeatureSet set = _inner.FeaturesOf(item);
            var names = new HashSet<string>(StringComparer.Ordinal);

            foreach (string feature in set.Features)
            {
                if (set.State(feature) != FeatureState.Present)
                    continue;

                uint hash = 2166136261u;

                foreach (char character in feature)
                {
                    hash ^= character;
                    hash *= 16777619u;
                }

                names.Add("h:" + (hash % (uint)_dimensions).ToString(CultureInfo.InvariantCulture));
            }

            return new FeatureSet(names);
        }
    }
}
