using System.Globalization;
using System.Text;

using LexiSharp.Classification;
using LexiSharp.Core;

namespace LexiSharp.Eval;

/// <summary>
/// The <c>classification-clauses</c> verb: inspects the learned Tsetlin Machine clauses and
/// their activation on the validation holdout (literal counts, duplicates, class overlap, votes,
/// coverage of Linear top features). Validation only; the official test split is never evaluated.
/// </summary>
internal static class ClassificationClausesCommand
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
            Console.Error.WriteLine("classification-clauses: the selected split is empty.");
            return 2;
        }

        ClassificationSplit outer = ClassificationEvaluation.HoldOut(train, options.ValidationFraction);

        if (outer.Fit.Count == 0 || outer.Validation.Count == 0)
        {
            Console.Error.WriteLine("classification-clauses: the selected split is too small.");
            return 2;
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"20 Newsgroups ({corpus.Name}): {outer.Fit.Count} fit, {outer.Validation.Count} validation; " +
            $"official test is not evaluated."));
        Console.WriteLine($"TM defaults: C={TsetlinMachineOptions.Default.ClausesPerClass}, T={TsetlinMachineOptions.Default.VoteMargin}, " +
            $"s={TsetlinMachineOptions.Default.Specificity}, L={TsetlinMachineOptions.Default.MaxClauseLiterals}, " +
            $"features={TsetlinMachineOptions.Default.MaxFeatures}");
        Console.WriteLine();

        foreach (int seed in options.Seeds)
        {
            var tm = new TsetlinMachineClassifier(
                options: TsetlinMachineOptions.Default with
                {
                    Seed = seed,
                    AllowNegatedLiterals = options.AllowNegatedLiterals,
                    MaxNegatedLiteralsPerClause = options.MaxNegatedLiteralsPerClause,
                });
            tm.Train(outer.Fit.Select(ToDocument));

            var linear = new LinearClassifier(
                options: new LinearClassifierOptions { Seed = seed });
            linear.Train(outer.Fit.Select(ToDocument));

            Diagnose(seed, tm, linear, outer.Fit, outer.Validation);
        }

        return 0;
    }

    private static void Diagnose(
        int seed,
        TsetlinMachineClassifier tm,
        LinearClassifier linear,
        IReadOnlyList<ClassificationDocument> fit,
        IReadOnlyList<ClassificationDocument> validation)
    {
        string[] categories = tm.Categories.OrderBy(category => category, StringComparer.Ordinal).ToArray();
        var categoryIndex = new Dictionary<string, int>(categories.Length, StringComparer.Ordinal);
        for (int i = 0; i < categories.Length; i++)
            categoryIndex[categories[i]] = i;

        string[] vocabulary = tm.Vocabulary.OrderBy(feature => feature, StringComparer.Ordinal).ToArray();
        var featureIndex = new Dictionary<string, int>(vocabulary.Length, StringComparer.Ordinal);
        for (int i = 0; i < vocabulary.Length; i++)
            featureIndex[vocabulary[i]] = i;

        int featureCount = vocabulary.Length;
        int clausesPerClass = TsetlinMachineOptions.Default.ClausesPerClass;
        var clauses = new int[categories.Length][][];

        for (int c = 0; c < categories.Length; c++)
        {
            clauses[c] = new int[clausesPerClass][];

            for (int j = 0; j < clausesPerClass; j++)
                clauses[c][j] = Array.Empty<int>();
        }

        foreach (TsetlinClause clause in tm.Clauses)
        {
            int c = categoryIndex[clause.Category];
            var literals = new int[clause.Literals.Count];

            for (int i = 0; i < clause.Literals.Count; i++)
            {
                TsetlinLiteral literal = clause.Literals[i];
                int id = featureIndex[literal.Feature];
                literals[i] = literal.Negated ? featureCount + id : id;
            }

            Array.Sort(literals);
            clauses[c][clause.Index] = literals;
        }

        int emptyClauses = 0;
        int contradictoryClauses = 0;
        int totalLiterals = 0;
        int positiveLiterals = 0;
        int maxLiterals = 0;
        var histogram = new int[6]; // 0, 1-2, 3-4, 5-8, 9-12, 13+
        var withinDuplicates = new int[categories.Length];
        var signatureClasses = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var categoryLiteralSets = new HashSet<int>[categories.Length];
        var categoryPositiveSets = new HashSet<int>[categories.Length];

        for (int c = 0; c < categories.Length; c++)
        {
            categoryLiteralSets[c] = new HashSet<int>();
            categoryPositiveSets[c] = new HashSet<int>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (int j = 0; j < clausesPerClass; j++)
            {
                int[] literals = clauses[c][j];
                totalLiterals += literals.Length;
                maxLiterals = Math.Max(maxLiterals, literals.Length);

                if (literals.Length == 0)
                {
                    emptyClauses++;
                    histogram[0]++;
                    continue;
                }

                int bucket = literals.Length switch
                {
                    <= 2 => 1,
                    <= 4 => 2,
                    <= 8 => 3,
                    <= 12 => 4,
                    _ => 5,
                };
                histogram[bucket]++;

                var positiveFeatures = new HashSet<int>();

                foreach (int literal in literals)
                {
                    if (literal < featureCount)
                    {
                        positiveLiterals++;
                        categoryLiteralSets[c].Add(literal);
                        categoryPositiveSets[c].Add(literal);
                        positiveFeatures.Add(literal);
                    }
                    else
                    {
                        categoryLiteralSets[c].Add(literal);
                    }
                }

                for (int k = 0; k < literals.Length; k++)
                {
                    if (literals[k] < featureCount && positiveFeatures.Contains(literals[k] + featureCount))
                        contradictoryClauses++;
                }

                string signature = string.Join(',', literals);

                if (!seen.Add(signature))
                    withinDuplicates[c]++;

                if (!signatureClasses.TryGetValue(signature, out HashSet<int>? owners))
                {
                    owners = new HashSet<int>();
                    signatureClasses[signature] = owners;
                }

                owners.Add(c);
            }
        }

        int duplicateExactPairs = 0;

        foreach (var pair in signatureClasses)
        {
            int groups = pair.Value.Count;

            if (groups > 1)
                duplicateExactPairs++;
        }

        double jaccardSum = 0;
        int jaccardPairs = 0;

        for (int a = 0; a < categories.Length; a++)
        {
            for (int b = a + 1; b < categories.Length; b++)
            {
                HashSet<int> left = categoryLiteralSets[a];
                HashSet<int> right = categoryLiteralSets[b];
                int intersection = left.Count(item => right.Contains(item));
                int union = left.Count + right.Count - intersection;
                jaccardSum += union == 0 ? 0 : (double)intersection / union;
                jaccardPairs++;
            }
        }

        double meanJaccard = jaccardPairs == 0 ? 0 : jaccardSum / jaccardPairs;

        // Activation on the validation holdout.
        var features = new TextFeatureSource();
        var featureSets = new bool[validation.Count][];
        var vocabMap = featureIndex;

        for (int i = 0; i < validation.Count; i++)
        {
            var present = new bool[featureCount];
            IFeatureSet set = features.FeaturesOf(ToDocument(validation[i]));

            foreach (string feature in set.Features)
            {
                if (set.State(feature) == FeatureState.Present
                    && vocabMap.TryGetValue(feature, out int id))
                {
                    present[id] = true;
                }
            }

            featureSets[i] = present;
        }

        var activeFlags = new bool[categories.Length][];
        for (int c = 0; c < categories.Length; c++)
            activeFlags[c] = new bool[clausesPerClass];

        int totalClauses = categories.Length * clausesPerClass;
        int bitWords = (validation.Count + 63) / 64;
        var activationBits = new ulong[totalClauses][];
        var activationCounts = new int[totalClauses];

        for (int i = 0; i < activationBits.Length; i++)
            activationBits[i] = new ulong[bitWords];

        var totalMatches = new long[categories.Length];
        var totalPositiveMatches = new long[categories.Length];
        var totalNegativeMatches = new long[categories.Length];
        var correctByCategory = new int[categories.Length];
        var documentsByCategory = new int[categories.Length];
        int totalCorrect = 0;
        long allMatches = 0;

        for (int d = 0; d < validation.Count; d++)
        {
            bool[] present = featureSets[d];
            int actual = categoryIndex[validation[d].Category];
            documentsByCategory[actual]++;
            int predicted = 0;
            int bestScore = int.MinValue;

            for (int c = 0; c < categories.Length; c++)
            {
                int score = 0;

                for (int j = 0; j < clausesPerClass; j++)
                {
                    int[] literals = clauses[c][j];

                    if (literals.Length == 0)
                        continue;

                    bool matches = true;

                    foreach (int literal in literals)
                    {
                        bool negated = literal >= featureCount;
                        int id = negated ? literal - featureCount : literal;

                        if (present[id] == negated)
                        {
                            matches = false;
                            break;
                        }
                    }

                    if (!matches)
                        continue;

                    activeFlags[c][j] = true;
                    int clauseKey = (c * clausesPerClass) + j;
                    activationBits[clauseKey][d >> 6] |= 1UL << (d & 63);
                    activationCounts[clauseKey]++;
                    totalMatches[c]++;
                    allMatches++;

                    if (j % 2 == 0)
                    {
                        totalPositiveMatches[c]++;
                        score++;
                    }
                    else
                    {
                        totalNegativeMatches[c]++;
                        score--;
                    }
                }

                score = Math.Clamp(score, -TsetlinMachineOptions.Default.VoteMargin, TsetlinMachineOptions.Default.VoteMargin);

                if (score > bestScore)
                {
                    bestScore = score;
                    predicted = c;
                }
            }

            if (predicted == actual)
            {
                totalCorrect++;
                correctByCategory[actual]++;
            }
        }

        int activeNonEmpty = 0;
        int neverActive = 0;

        for (int c = 0; c < categories.Length; c++)
        {
            for (int j = 0; j < clausesPerClass; j++)
            {
                if (clauses[c][j].Length == 0)
                    continue;

                if (activeFlags[c][j])
                    activeNonEmpty++;
                else
                    neverActive++;
            }
        }

        int nonEmpty = categories.Length * clausesPerClass - emptyClauses;

        Console.WriteLine($"=== seed {seed} ===");
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"clauses: {categories.Length * clausesPerClass} total, {nonEmpty} non-empty, {emptyClauses} empty " +
            $"({100.0 * emptyClauses / (categories.Length * clausesPerClass):F1}%), " +
            $"literals/clause={((double)totalLiterals / nonEmpty):F2}, max={maxLiterals}, " +
            $"positive={positiveLiterals}, negated={totalLiterals - positiveLiterals}, contradictory={contradictoryClauses}"));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"literal count histogram: 0={histogram[0]}, 1-2={histogram[1]}, 3-4={histogram[2]}, 5-8={histogram[3]}, " +
            $"9-12={histogram[4]}, 13+={histogram[5]}"));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"duplicates exact within class={withinDuplicates.Sum()}, shared across classes={duplicateExactPairs}, " +
            $"literal-set Jaccard between classes={meanJaccard:F3}"));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"activation: active clauses={activeNonEmpty}/{nonEmpty}, never active={neverActive}, " +
            $"matches/doc(all classes)={(double)allMatches / validation.Count:F1}, accuracy={((double)totalCorrect / validation.Count):F4}"));
        Console.WriteLine();

        Console.WriteLine($"{"category",-24} {"nonEmpty",8} {"avgLit",7} {"act/d",7} {"active%",8} {"pos/d",6} {"neg/d",6} {"acc",6}");
        Console.WriteLine(new string('-', 78));

        for (int c = 0; c < categories.Length; c++)
        {
            int nonEmptyCategory = clauses[c].Count(clause => clause.Length > 0);
            double averageLiterals = 0;

            foreach (int[] clause in clauses[c])
            {
                if (clause.Length > 0)
                    averageLiterals += clause.Length;
            }

            averageLiterals = nonEmptyCategory == 0 ? 0 : averageLiterals / nonEmptyCategory;
            int activeCategory = 0;

            for (int j = 0; j < clausesPerClass; j++)
            {
                if (clauses[c][j].Length > 0 && activeFlags[c][j])
                    activeCategory++;
            }

            double activeRate = nonEmptyCategory == 0 ? 0 : (double)activeCategory / nonEmptyCategory;
            int totalDocuments = validation.Count;
            double accuracy = documentsByCategory[c] == 0
                ? 0
                : (double)correctByCategory[c] / documentsByCategory[c];

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{Truncate(categories[c], 24),-24} {nonEmptyCategory,8} {averageLiterals,7:F2} " +
                $"{(double)totalMatches[c] / totalDocuments,7:F2} {activeRate,8:P1} " +
                $"{(double)totalPositiveMatches[c] / totalDocuments,6:F2} {(double)totalNegativeMatches[c] / totalDocuments,6:F2} " +
                $"{accuracy,6:F3}"));
        }

        PrintCorrelations(
            categories.Length,
            clausesPerClass,
            validation.Count,
            activationBits,
            activationCounts);

        // Compare Linear's strongest positive coefficients with the TM literals.
        var linearTopAll = new int[categories.Length];
        var linearTopPositive = new int[categories.Length];
        var linearTopTotal = new int[categories.Length];
        var linearTopCoverageAll = new int[categories.Length];
        var linearTopCoveragePositive = new int[categories.Length];

        for (int c = 0; c < categories.Length; c++)
        {
            IReadOnlyList<LinearFeatureWeight> top = linear.TopFeatures(categories[c], count: 100);
            var positives = top.Where(item => item.Weight > 0).Take(10).ToArray();
            linearTopTotal[c] = positives.Length;

            foreach (LinearFeatureWeight item in positives)
            {
                if (!featureIndex.TryGetValue(item.Feature, out int id))
                    continue;

                if (categoryLiteralSets[c].Contains(id) || categoryLiteralSets[c].Contains(featureCount + id))
                    linearTopCoverageAll[c]++;

                if (categoryPositiveSets[c].Contains(id))
                    linearTopCoveragePositive[c]++;
            }

            linearTopAll[c] = linearTopCoverageAll[c];
            linearTopPositive[c] = linearTopCoveragePositive[c];
        }

        int topTotal = linearTopTotal.Sum();
        double coverageAll = topTotal == 0 ? 0 : (double)linearTopAll.Sum() / topTotal;
        double coveragePositive = topTotal == 0 ? 0 : (double)linearTopPositive.Sum() / topTotal;

        Console.WriteLine();
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Linear top-10 positive features covered by TM clauses: any polarity={coverageAll:P1}, positive literal={coveragePositive:P1} " +
            $"({linearTopAll.Sum()}/{topTotal} and {linearTopPositive.Sum()}/{topTotal})"));
        Console.WriteLine();
    }

    private static void PrintCorrelations(
        int categoryCount,
        int clausesPerClass,
        int documentCount,
        ulong[][] activationBits,
        int[] activationCounts)
    {
        var withinSame = new CorrelationStats();
        var withinOpposite = new CorrelationStats();
        var crossSame = new CorrelationStats();
        var crossOpposite = new CorrelationStats();

        for (int c = 0; c < categoryCount; c++)
        {
            for (int j = 0; j < clausesPerClass; j++)
            {
                int a = (c * clausesPerClass) + j;

                if (activationCounts[a] == 0 || activationCounts[a] == documentCount)
                    continue;

                for (int k = j + 1; k < clausesPerClass; k++)
                {
                    int b = (c * clausesPerClass) + k;

                    if (activationCounts[b] == 0 || activationCounts[b] == documentCount)
                        continue;

                    int both = CountBoth(activationBits[a], activationBits[b]);
                    bool samePolarity = (j & 1) == (k & 1);
                    (samePolarity ? withinSame : withinOpposite).Add(
                        both,
                        activationCounts[a],
                        activationCounts[b],
                        documentCount);
                }
            }
        }

        for (int c1 = 0; c1 < categoryCount; c1++)
        {
            for (int c2 = c1 + 1; c2 < categoryCount; c2++)
            {
                for (int j = 0; j < clausesPerClass; j++)
                {
                    int a = (c1 * clausesPerClass) + j;

                    if (activationCounts[a] == 0 || activationCounts[a] == documentCount)
                        continue;

                    for (int k = 0; k < clausesPerClass; k++)
                    {
                        int b = (c2 * clausesPerClass) + k;

                        if (activationCounts[b] == 0 || activationCounts[b] == documentCount)
                            continue;

                        int both = CountBoth(activationBits[a], activationBits[b]);
                        bool samePolarity = (j & 1) == (k & 1);
                        (samePolarity ? crossSame : crossOpposite).Add(
                            both,
                            activationCounts[a],
                            activationCounts[b],
                            documentCount);
                    }
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine("activation correlation r over validation documents (binary vectors):");
        Console.WriteLine($"{"pairs",-24} {"pairs",10} {"mean r",8} {"mean |r|",9} {"|r|>=0.5",9} {"|r|>=0.8",9} {"r<=-0.2",8}");
        Console.WriteLine(new string('-', 82));
        Console.WriteLine(withinSame.Format("within class same polarity"));
        Console.WriteLine(withinOpposite.Format("within class opposite"));
        Console.WriteLine(crossSame.Format("across classes same polarity"));
        Console.WriteLine(crossOpposite.Format("across classes opposite"));
        Console.WriteLine();
    }

    private static int CountBoth(ulong[] left, ulong[] right)
    {
        int count = 0;

        for (int w = 0; w < left.Length; w++)
            count += System.Numerics.BitOperations.PopCount(left[w] & right[w]);

        return count;
    }

    private sealed class CorrelationStats
    {
        private long _pairs;
        private double _sum;
        private double _sumAbs;
        private double _maxAbs;
        private long _ge05;
        private long _ge08;
        private long _leNeg02;

        internal void Add(int both, int left, int right, int documents)
        {
            double numerator = (both * (double)documents) - ((double)left * right);
            double denominator = Math.Sqrt(
                (double)left * (documents - left) * right * (documents - right));

            if (denominator <= 0)
                return;

            double r = numerator / denominator;
            _pairs++;
            _sum += r;
            _sumAbs += Math.Abs(r);
            _maxAbs = Math.Max(_maxAbs, Math.Abs(r));

            if (Math.Abs(r) >= 0.5)
                _ge05++;

            if (Math.Abs(r) >= 0.8)
                _ge08++;

            if (r <= -0.2)
                _leNeg02++;
        }

        internal string Format(string name)
        {
            if (_pairs == 0)
                return $"{name,-24} {0,10} {0,8:F3} {0,9:F3} {0,9:P1} {0,9:P1} {0,8:P1}";

            return string.Create(
                CultureInfo.InvariantCulture,
                $"{name,-24} {_pairs,10} {_sum / _pairs,8:F3} {_sumAbs / _pairs,9:F3} " +
                $"{(double)_ge05 / _pairs,9:P1} {(double)_ge08 / _pairs,9:P1} {(double)_leNeg02 / _pairs,8:P1}");
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..(max - 1)] + "…";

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

                case "--no-negated-literals":
                    options.AllowNegatedLiterals = false;
                    break;

                case "--max-negated-literals" when i + 1 < args.Length
                    && CommandParsing.TryNonNegativeInt(args[i + 1], out int maxNegatedLiterals):
                    options.MaxNegatedLiteralsPerClause = maxNegatedLiterals;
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
                            Console.Error.WriteLine("classification-clauses: --seeds expects comma-separated non-negative integers.");
                            return false;
                        }

                        seeds.Add(seed);
                    }

                    if (seeds.Count == 0)
                    {
                        Console.Error.WriteLine("classification-clauses: --seeds needs at least one seed.");
                        return false;
                    }

                    break;

                default:
                    Console.Error.WriteLine($"classification-clauses: unknown or invalid argument '{args[i]}'.");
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

        public bool AllowNegatedLiterals { get; set; } = true;

        public int MaxNegatedLiteralsPerClause { get; set; } = int.MaxValue;

        public int[] Seeds { get; set; } = [7];
    }
}
