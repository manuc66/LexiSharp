using System.Diagnostics;
using System.Globalization;

using LexiSharp.Classification;
using LexiSharp.Core;

namespace LexiSharp.Eval;

/// <summary>One row of the rich Linear+TM meta-classifier comparison.</summary>
internal sealed record PairMetaRow(string Name, double Accuracy, string Detail);

/// <summary>
/// The <c>classification-pair-meta</c> verb: Linear + Tsetlin Machine with a regularized logistic
/// meta-classifier over rich features (log-probabilities, raw probabilities, margins, confidence,
/// entropy, disagreement). Base predictions on the fit split are out-of-fold; meta L2/features are
/// selected on a stratified split of those OOF predictions; the outer validation holdout is read
/// once per seed and the official test split is never evaluated. Also prints the 4-way error
/// diagnostic matrix (both right, Linear-only, TM-only, both wrong) and confidence summaries.
/// </summary>
internal static class ClassificationPairMetaCommand
{
    private static readonly int[] DefaultSeeds = [7, 11, 42, 99, 123];

    private static readonly double[] L2Grid = [0.001, 0.01, 0.1];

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
            Console.Error.WriteLine("classification-pair-meta: the selected split is empty.");
            return 2;
        }

        string[] categories = corpus.Categories.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var categoryIndex = new Dictionary<string, int>(categories.Length, StringComparer.Ordinal);

        for (int i = 0; i < categories.Length; i++)
            categoryIndex[categories[i]] = i;

        ClassificationSplit outer = ClassificationEvaluation.HoldOut(train, options.ValidationFraction);

        if (outer.Fit.Count == 0 || outer.Validation.Count == 0)
        {
            Console.Error.WriteLine("classification-pair-meta: the selected split is too small.");
            return 2;
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"20 Newsgroups ({corpus.Name}): {outer.Fit.Count} fit, {outer.Validation.Count} validation, {categories.Length} categories; official test is not evaluated."));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Meta: multinomial logistic on Linear+TM log-probs, optional raw probs, margins, confidence, entropy, disagreement; " +
            $"{options.Folds}-fold OOF base training; meta tuning on a stratified split of OOF; outer validation once per seed."));
        Console.WriteLine($"Seeds: {string.Join(',', options.Seeds)}");
        Console.WriteLine();

        var rows = new List<PairMetaRow>();
        var groupAggregates = new GroupAggregate[4];
        for (int g = 0; g < 4; g++)
            groupAggregates[g] = new GroupAggregate();
        var fixesByCategory = new Dictionary<string, int>(StringComparer.Ordinal);
        var breaksByCategory = new Dictionary<string, int>(StringComparer.Ordinal);
        var categoryDocuments = new int[categories.Length];
        var categoryLinearCorrect = new int[categories.Length];
        var categoryMetaCorrect = new int[categories.Length];
        int significantWins = 0;
        bool verificationFailed = false;

        var fitIds = new HashSet<string>(outer.Fit.Select(document => document.Id), StringComparer.Ordinal);
        int fitValidationIdCollisions = outer.Validation.Count(document => fitIds.Contains(document.Id));

        if (fitValidationIdCollisions != 0)
            verificationFailed = true;

        foreach (int seed in options.Seeds)
        {
            var watch = Stopwatch.StartNew();
            (double[][] linearOof, double[][] tmOof, OofAudit oofAudit) = ComputeOutOfFold(
                outer.Fit,
                options.Folds,
                seed,
                categoryIndex,
                categories.Length);
            long oofMs = watch.ElapsedMilliseconds;

            if (oofAudit.IndexOverlap != 0
                || oofAudit.IdCollisions != 0
                || oofAudit.MissingPredictions != 0)
            {
                verificationFailed = true;
            }

            MetaConfig config = TuneMeta(
                outer.Fit,
                linearOof,
                tmOof,
                categories.Length,
                seed);

            var linear = new LinearClassifier(
                options: new LinearClassifierOptions { Seed = seed });
            linear.Train(outer.Fit.Select(ToDocument));

            var tm = new TsetlinMachineClassifier(
                options: TsetlinMachineOptions.Default with { Seed = seed });
            tm.Train(outer.Fit.Select(ToDocument));

            double[][] linearScores = PredictAll(linear, outer.Validation, categoryIndex, categories.Length);
            double[][] tmScores = PredictAll(tm, outer.Validation, categoryIndex, categories.Length);

            LinearClassifier<MetaItem> meta = TrainMeta(
                outer.Fit,
                linearOof,
                tmOof,
                config,
                seed);
            bool[] metaMask = PredictMetaMask(
                meta,
                outer.Validation,
                linearScores,
                tmScores,
                config,
                categoryIndex);

            bool[] linearMask = CorrectMask(linearScores, outer.Validation, categoryIndex);
            bool[] tmMask = CorrectMask(tmScores, outer.Validation, categoryIndex);
            bool[] alwaysTmMask = DisagreementRuleMask(
                linearScores,
                tmScores,
                outer.Validation,
                categoryIndex,
                DisagreementRule.AlwaysTm);
            bool[] higherConfidenceMask = DisagreementRuleMask(
                linearScores,
                tmScores,
                outer.Validation,
                categoryIndex,
                DisagreementRule.HigherConfidence);
            bool[] higherMarginMask = DisagreementRuleMask(
                linearScores,
                tmScores,
                outer.Validation,
                categoryIndex,
                DisagreementRule.HigherMargin);
            ReplayAudit replay = VerifyReplay(
                linear,
                tm,
                linearScores,
                tmScores,
                outer.Validation,
                categoryIndex,
                categories.Length);

            if (!replay.LinearExact || !replay.TmExact)
                verificationFailed = true;

            (int better, int worse, double pValue) = McNemar(linearMask, metaMask);

            if (better > worse && pValue < 0.05)
                significantWins++;

            int linearCorrect = CountTrue(linearMask);
            int tmCorrect = CountTrue(tmMask);
            int metaCorrect = CountTrue(metaMask);
            int oracleCorrect = 0;
            int[] groupCounts = new int[4];
            double[] groupLinearConfidence = new double[4];
            double[] groupTmConfidence = new double[4];
            int[] groupMetaCorrect = new int[4];

            for (int i = 0; i < outer.Validation.Count; i++)
            {
                bool lr = linearMask[i];
                bool tr = tmMask[i];
                int group = lr ? (tr ? 0 : 1) : (tr ? 2 : 3);
                groupCounts[group]++;

                if (lr || tr)
                    oracleCorrect++;

                double linearConfidence = linearScores[i].Max();
                double tmConfidence = tmScores[i].Max();
                groupLinearConfidence[group] += linearConfidence;
                groupTmConfidence[group] += tmConfidence;

                if (metaMask[i])
                    groupMetaCorrect[group]++;

                string actual = outer.Validation[i].Category;
                int actualIndex = categoryIndex[actual];
                categoryDocuments[actualIndex]++;

                if (lr)
                    categoryLinearCorrect[actualIndex]++;

                if (metaMask[i])
                    categoryMetaCorrect[actualIndex]++;

                if (group == 2)
                {
                    fixesByCategory.TryGetValue(actual, out int fixedCount);
                    fixesByCategory[actual] = fixedCount + 1;
                }
                else if (group == 1)
                {
                    breaksByCategory.TryGetValue(actual, out int brokenCount);
                    breaksByCategory[actual] = brokenCount + 1;
                }

                groupAggregates[group].Add(linearConfidence, tmConfidence, metaMask[i]);
            }

            double count = outer.Validation.Count;
            string featureDetail = config.IncludeRawProbabilities ? "log+raw" : "log";
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"seed {seed}: Linear {linearCorrect / count:F4} | TM {tmCorrect / count:F4} | " +
                $"Meta({featureDetail}, L2={config.L2:G}) {metaCorrect / count:F4} | Oracle {oracleCorrect / count:F4}; " +
                $"McNemar Meta vs Linear better={better} worse={worse} p={pValue:0.0000}; oof {oofMs} ms, total {watch.ElapsedMilliseconds} ms"));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  simple rules: disagree->TM {CountTrue(alwaysTmMask) / count:F4}, higher-conf {CountTrue(higherConfidenceMask) / count:F4}, " +
                $"higher-margin {CountTrue(higherMarginMask) / count:F4}; " +
                $"delta Meta-Linear={metaCorrect - linearCorrect:+0;-0;0} docs"));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  OOF audit: folds={oofAudit.Folds} docs={oofAudit.Documents} indexOverlap={oofAudit.IndexOverlap} " +
                $"idCollisions={oofAudit.IdCollisions} missingPredictions={oofAudit.MissingPredictions} " +
                $"foldSizes={string.Join(',', oofAudit.FoldSizes)}; fit/validation ID overlap={fitValidationIdCollisions}"));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  replay after save/load: Linear exact={replay.LinearExact} ({replay.LinearMismatches} mismatches), " +
                $"TM exact={replay.TmExact} ({replay.TmMismatches} mismatches); serialized Linear={replay.LinearBytes} B TM={replay.TmBytes} B"));

            string[] groupNames = ["both-right", "Linear-only", "TM-only", "both-wrong"];
            for (int g = 0; g < 4; g++)
            {
                double n = Math.Max(1, groupCounts[g]);
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {groupNames[g],-11} n={groupCounts[g],4} | mean conf Linear={groupLinearConfidence[g] / n:F3} " +
                    $"TM={groupTmConfidence[g] / n:F3} | meta correct={(double)groupMetaCorrect[g] / n:P1}"));
            }

            rows.Add(new PairMetaRow("Linear", linearCorrect / count, string.Empty));
            rows.Add(new PairMetaRow("TM", tmCorrect / count, string.Empty));
            rows.Add(new PairMetaRow("Meta", metaCorrect / count, $"{featureDetail}, L2={config.L2:G}"));
            rows.Add(new PairMetaRow("DisagreeTM", CountTrue(alwaysTmMask) / count, "disagree->TM"));
            rows.Add(new PairMetaRow("HigherConf", CountTrue(higherConfidenceMask) / count, "disagree->higher top1"));
            rows.Add(new PairMetaRow("HigherMargin", CountTrue(higherMarginMask) / count, "disagree->larger margin"));
            rows.Add(new PairMetaRow("Oracle", oracleCorrect / count, string.Empty));
        }

        Console.WriteLine();
        PrintSummary(rows, groupAggregates, fixesByCategory, breaksByCategory, options.Seeds.Length);
        Console.WriteLine();
        Console.WriteLine("Per-category Linear vs Meta accuracy (cumulative across seeds, sorted by Meta-Linear delta):");
        Console.WriteLine($"{"category",-24} {"docs",6} {"Linear",7} {"Meta",7} {"deltaDocs",9} {"deltaPt",9}");
        Console.WriteLine(new string('-', 70));

        foreach (var item in Enumerable.Range(0, categories.Length)
                     .Select(index => (
                         Category: categories[index],
                         Docs: categoryDocuments[index],
                         Linear: categoryLinearCorrect[index],
                         Meta: categoryMetaCorrect[index]))
                     .OrderBy(item => item.Meta - item.Linear)
                     .ThenBy(item => item.Category, StringComparer.Ordinal))
        {
            double linearRate = item.Docs == 0 ? 0 : (double)item.Linear / item.Docs;
            double metaRate = item.Docs == 0 ? 0 : (double)item.Meta / item.Docs;
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{item.Category,-24} {item.Docs,6} {linearRate,7:F4} {metaRate,7:F4} " +
                $"{item.Meta - item.Linear,+9} {(metaRate - linearRate) * 100,+9:F2}"));
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Exact McNemar Meta vs Linear significant wins: {significantWins}/{options.Seeds.Length} seed(s); no official test evaluation."));
        Console.WriteLine($"Verification failed: {verificationFailed}");
        return verificationFailed ? 2 : 0;
    }

    private static void PrintSummary(
        List<PairMetaRow> rows,
        GroupAggregate[] groups,
        Dictionary<string, int> fixesByCategory,
        Dictionary<string, int> breaksByCategory,
        int seeds)
    {
        Console.WriteLine($"{"mode",-8} {"mean acc",10} {"detail",18}");
        Console.WriteLine(new string('-', 40));

        foreach (string name in new[] { "Linear", "TM", "Meta", "DisagreeTM", "HigherConf", "HigherMargin", "Oracle" })
        {
            List<PairMetaRow> group = rows.Where(row => row.Name == name).ToList();
            double accuracy = group.Average(row => row.Accuracy);
            string detail = name == "Meta"
                ? string.Join("; ", group.Select(row => row.Detail).Distinct())
                : string.Empty;
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{name,-8} {accuracy,10:F4} {detail,18}"));
        }

        Console.WriteLine();
        Console.WriteLine("4-way error matrix (aggregated across seeds):");
        string[] groupNames = ["both-right", "Linear-only", "TM-only", "both-wrong"];
        for (int g = 0; g < 4; g++)
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  {groupNames[g],-11} docs={groups[g].Documents,5} | mean conf Linear={groups[g].LinearConfidence:F3} " +
                $"TM={groups[g].TmConfidence:F3} | meta correct={groups[g].MetaCorrectRate:P1}"));
        }

        Console.WriteLine("  TM fixes top categories: " + FormatTop(fixesByCategory));
        Console.WriteLine("  TM breaks top categories: " + FormatTop(breaksByCategory));
        Console.WriteLine($"({seeds} seed(s); validation only, no official test evaluation)");
    }

    private static string FormatTop(Dictionary<string, int> counts) =>
        string.Join(", ", counts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Take(5)
            .Select(pair => $"{pair.Key}={pair.Value}"));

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

        var audit = new OofAudit(folds, fit.Count, indexOverlap, idCollisions, missing, foldSizes);
        return (linearResult, tmResult, audit);
    }

    private static MetaConfig TuneMeta(
        IReadOnlyList<ClassificationDocument> fit,
        double[][] linearOof,
        double[][] tmOof,
        int categoryCount,
        int seed)
    {
        int[] folds = StratifiedFolds(fit, 5);
        var metaVal = new List<int>();
        var metaTrain = new List<int>();

        for (int i = 0; i < fit.Count; i++)
        {
            if (folds[i] == 0)
                metaVal.Add(i);
            else
                metaTrain.Add(i);
        }

        if (metaTrain.Count == 0 || metaVal.Count == 0)
        {
            metaTrain.Clear();
            metaVal.Clear();
            for (int i = 0; i < fit.Count; i++)
                metaTrain.Add(i);
        }

        var best = new MetaConfig(IncludeRawProbabilities: false, 0.01);
        double bestAccuracy = -1;

        foreach (bool includeRaw in new[] { false, true })
        {
            foreach (double l2 in L2Grid)
            {
                var candidate = new MetaConfig(includeRaw, l2);
                var trainItems = new List<MetaItem>(metaTrain.Count);

                foreach (int index in metaTrain)
                {
                    double[] vector = BuildMetaFeatures(linearOof[index], tmOof[index], candidate, categoryCount);
                    trainItems.Add(new MetaItem(vector, fit[index].Category));
                }

                LinearClassifier<MetaItem> meta = CreateMeta(l2, seed);
                meta.Train(trainItems);
                int correct = 0;

                foreach (int index in metaVal)
                {
                    double[] vector = BuildMetaFeatures(linearOof[index], tmOof[index], candidate, categoryCount);
                    string? predicted = meta.PredictBest(new MetaItem(vector, category: null));

                    if (string.Equals(predicted, fit[index].Category, StringComparison.Ordinal))
                        correct++;
                }

                double accuracy = metaVal.Count == 0 ? 0 : (double)correct / metaVal.Count;

                if (accuracy > bestAccuracy + 1e-12
                    || (Math.Abs(accuracy - bestAccuracy) <= 1e-12
                        && (candidate.IncludeRawProbabilities || candidate.L2 > best.L2)))
                {
                    bestAccuracy = accuracy;
                    best = candidate;
                }
            }
        }

        return best;
    }

    private static LinearClassifier<MetaItem> TrainMeta(
        IReadOnlyList<ClassificationDocument> fit,
        double[][] linearOof,
        double[][] tmOof,
        MetaConfig config,
        int seed)
    {
        var items = new List<MetaItem>(fit.Count);
        int categoryCount = linearOof[0].Length;

        for (int i = 0; i < fit.Count; i++)
        {
            double[] vector = BuildMetaFeatures(linearOof[i], tmOof[i], config, categoryCount);
            items.Add(new MetaItem(vector, fit[i].Category));
        }

        LinearClassifier<MetaItem> meta = CreateMeta(config.L2, seed);
        meta.Train(items);
        return meta;
    }

    private static LinearClassifier<MetaItem> CreateMeta(double l2, int seed) =>
        new(
            new MetaFeatureSource(),
            item => item.Category,
            options: new LinearClassifierOptions
            {
                Epochs = 20,
                LearningRate = 0.1,
                L2 = l2,
                MinDocumentFrequency = 1,
                StandardizeNumericFeatures = true,
                Seed = seed,
            });

    private static double[] BuildMetaFeatures(
        double[] linearScores,
        double[] tmScores,
        MetaConfig config,
        int categoryCount)
    {
        int scalarCount = 5;
        int perModel = categoryCount + (config.IncludeRawProbabilities ? categoryCount : 0) + scalarCount;
        double[] vector = new double[(2 * perModel) + 1];
        int offset = 0;
        offset = AppendModelFeatures(vector, offset, linearScores, config.IncludeRawProbabilities);
        offset = AppendModelFeatures(vector, offset, tmScores, config.IncludeRawProbabilities);
        vector[offset] = ArgMax(linearScores) != ArgMax(tmScores) ? 1.0 : 0.0;
        return vector;
    }

    private static int AppendModelFeatures(
        double[] vector,
        int offset,
        double[] scores,
        bool includeRaw)
    {
        int categoryCount = scores.Length;
        double top1 = double.NegativeInfinity;
        double top2 = double.NegativeInfinity;
        double entropy = 0;
        double floor = 1e-12;

        for (int c = 0; c < categoryCount; c++)
        {
            double p = Math.Max(scores[c], 0);
            double logp = Math.Log(Math.Max(p, floor));
            vector[offset++] = logp;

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

        if (includeRaw)
        {
            for (int c = 0; c < categoryCount; c++)
                vector[offset++] = Math.Max(scores[c], 0);
        }

        double positiveTop2 = Math.Max(top2, 0);
        double normalizedEntropy = categoryCount <= 1
            ? 0
            : entropy / Math.Log(categoryCount);
        vector[offset++] = Math.Max(top1, 0);
        vector[offset++] = positiveTop2;
        vector[offset++] = Math.Max(top1, 0) - positiveTop2;
        vector[offset++] = Math.Log(Math.Max(top1, floor) / Math.Max(positiveTop2, floor));
        vector[offset++] = normalizedEntropy;
        return offset;
    }

    private static bool[] PredictMetaMask(
        LinearClassifier<MetaItem> meta,
        IReadOnlyList<ClassificationDocument> documents,
        double[][] linearScores,
        double[][] tmScores,
        MetaConfig config,
        Dictionary<string, int> categoryIndex)
    {
        var mask = new bool[documents.Count];

        for (int i = 0; i < documents.Count; i++)
        {
            double[] vector = BuildMetaFeatures(linearScores[i], tmScores[i], config, linearScores[i].Length);
            string? predicted = meta.PredictBest(new MetaItem(vector, category: null));
            mask[i] = predicted is not null
                && categoryIndex.TryGetValue(predicted, out int index)
                && index == categoryIndex[documents[i].Category];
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
                            Console.Error.WriteLine("classification-pair-meta: --seeds expects comma-separated non-negative integers.");
                            return false;
                        }

                        seeds.Add(seed);
                    }

                    if (seeds.Count == 0)
                    {
                        Console.Error.WriteLine("classification-pair-meta: --seeds needs at least one seed.");
                        return false;
                    }

                    break;

                default:
                    Console.Error.WriteLine($"classification-pair-meta: unknown or invalid argument '{args[i]}'.");
                    return false;
            }
        }

        if (seeds.Count > 0)
            options.Seeds = [.. seeds];

        if (options.Folds < 2)
        {
            Console.Error.WriteLine("classification-pair-meta: --folds must be at least 2.");
            return false;
        }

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

    private enum DisagreementRule
    {
        AlwaysTm,
        HigherConfidence,
        HigherMargin,
    }

    private static bool[] DisagreementRuleMask(
        double[][] linearScores,
        double[][] tmScores,
        IReadOnlyList<ClassificationDocument> documents,
        Dictionary<string, int> categoryIndex,
        DisagreementRule rule)
    {
        var mask = new bool[documents.Count];

        for (int i = 0; i < documents.Count; i++)
        {
            int linearBest = ArgMax(linearScores[i]);
            int tmBest = ArgMax(tmScores[i]);
            int chosen;

            if (linearBest == tmBest)
            {
                chosen = linearBest;
            }
            else
            {
                chosen = rule switch
                {
                    DisagreementRule.AlwaysTm => tmBest,
                    DisagreementRule.HigherConfidence => linearScores[i][linearBest] >= tmScores[i][tmBest]
                        ? linearBest
                        : tmBest,
                    DisagreementRule.HigherMargin => TopMargin(linearScores[i]) >= TopMargin(tmScores[i])
                        ? linearBest
                        : tmBest,
                    _ => linearBest,
                };
            }

            mask[i] = chosen == categoryIndex[documents[i].Category];
        }

        return mask;
    }

    private static double TopMargin(double[] scores)
    {
        double top1 = double.NegativeInfinity;
        double top2 = double.NegativeInfinity;

        foreach (double score in scores)
        {
            if (score > top1)
            {
                top2 = top1;
                top1 = score;
            }
            else if (score > top2)
            {
                top2 = score;
            }
        }

        return top1 - top2;
    }

    private static ReplayAudit VerifyReplay(
        LinearClassifier linear,
        TsetlinMachineClassifier tm,
        double[][] expectedLinear,
        double[][] expectedTm,
        IReadOnlyList<ClassificationDocument> documents,
        Dictionary<string, int> categoryIndex,
        int categoryCount)
    {
        using var linearStream = new MemoryStream();
        ClassificationModelSerializer.Save(linear, linearStream);
        linearStream.Position = 0;
        var loadedLinear = ClassificationModelSerializer.LoadLinear(linearStream);
        double[][] replayLinear = PredictAll(loadedLinear, documents, categoryIndex, categoryCount);

        using var tmStream = new MemoryStream();
        ClassificationModelSerializer.Save(tm, tmStream);
        tmStream.Position = 0;
        var loadedTm = ClassificationModelSerializer.LoadTsetlinMachine(tmStream);
        double[][] replayTm = PredictAll(loadedTm, documents, categoryIndex, categoryCount);

        return new ReplayAudit(
            Matches(expectedLinear, replayLinear),
            CountMismatches(expectedLinear, replayLinear),
            linearStream.Length,
            Matches(expectedTm, replayTm),
            CountMismatches(expectedTm, replayTm),
            tmStream.Length);
    }

    private static bool Matches(double[][] left, double[][] right)
    {
        if (left.Length != right.Length)
            return false;

        for (int i = 0; i < left.Length; i++)
        {
            if (left[i].Length != right[i].Length)
                return false;

            for (int c = 0; c < left[i].Length; c++)
            {
                if (left[i][c] != right[i][c])
                    return false;
            }
        }

        return true;
    }

    private static int CountMismatches(double[][] left, double[][] right)
    {
        int mismatches = 0;

        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            for (int c = 0; c < Math.Min(left[i].Length, right[i].Length); c++)
            {
                if (left[i][c] != right[i][c])
                    mismatches++;
            }
        }

        return mismatches;
    }

    private sealed record OofAudit(
        int Folds,
        int Documents,
        int IndexOverlap,
        int IdCollisions,
        int MissingPredictions,
        int[] FoldSizes);

    private sealed record ReplayAudit(
        bool LinearExact,
        int LinearMismatches,
        long LinearBytes,
        bool TmExact,
        int TmMismatches,
        long TmBytes);

    private sealed record MetaConfig(bool IncludeRawProbabilities, double L2);

    private sealed class MetaItem
    {
        public MetaItem(double[] values, string? category)
        {
            Category = category;
            var numeric = new Dictionary<string, double>(values.Length, StringComparer.Ordinal);

            for (int i = 0; i < values.Length; i++)
                numeric["meta:" + i.ToString(CultureInfo.InvariantCulture)] = values[i];

            Features = new FeatureSet(Array.Empty<string>(), numeric);
        }

        public string? Category { get; }

        public IFeatureSet Features { get; }
    }

    private sealed class MetaFeatureSource : IFeatureSource<MetaItem>
    {
        public IFeatureSet FeaturesOf(MetaItem item) => item.Features;
    }

    private sealed class GroupAggregate
    {
        public long Documents { get; private set; }

        public double LinearConfidence { get; private set; }

        public double TmConfidence { get; private set; }

        public double MetaCorrectRate { get; private set; }

        private double _linearSum;
        private double _tmSum;
        private long _metaCorrect;

        public void Add(double linearConfidence, double tmConfidence, bool metaCorrect)
        {
            Documents++;
            _linearSum += linearConfidence;
            _tmSum += tmConfidence;

            if (metaCorrect)
                _metaCorrect++;

            LinearConfidence = Documents == 0 ? 0 : _linearSum / Documents;
            TmConfidence = Documents == 0 ? 0 : _tmSum / Documents;
            MetaCorrectRate = Documents == 0 ? 0 : (double)_metaCorrect / Documents;
        }
    }
}
