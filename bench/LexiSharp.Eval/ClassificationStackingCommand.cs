using System.Diagnostics;
using System.Globalization;

using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.StaticEmbeddings;

namespace LexiSharp.Eval;

/// <summary>One stacking mode measured on the outer validation holdout.</summary>
internal sealed record StackingRow(string Name, double Accuracy, string Detail);

/// <summary>
/// The <c>classification-stacking</c> verb: tries to combine Naive Bayes, the linear classifier
/// and the canonical Tsetlin Machine with a multinomial logistic meta-model. Base-model
/// probabilities on the fit split are produced out-of-fold; meta hyperparameters are chosen by
/// cross-validation on those out-of-fold predictions; the outer validation holdout is read once
/// per seed and the official test split is never evaluated.
/// </summary>
internal static class ClassificationStackingCommand
{
    private static readonly int[] DefaultSeeds = [7, 11, 42, 99, 123];

    private static readonly double[] L2Grid = [0.0001, 0.001, 0.01, 0.1, 1.0];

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
            Console.Error.WriteLine("classification-stacking: the selected split is empty.");
            return 2;
        }

        string[] categories = corpus.Categories.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var categoryIndex = new Dictionary<string, int>(categories.Length, StringComparer.Ordinal);

        for (int i = 0; i < categories.Length; i++)
            categoryIndex[categories[i]] = i;

        if (options.SplitMode == ClassificationSplitMode.Chronological)
        {
            int missingDates = train.Count(document => document.Timestamp is null);
            if (missingDates > 0)
            {
                Console.Error.WriteLine(
                    $"classification-stacking: chronological split needs a Date header; " +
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

        ClassificationSplit outer = ClassificationSplitModes.Split(
            train,
            options.ValidationFraction,
            options.SplitMode);

        if (outer.Fit.Count == 0 || outer.Validation.Count == 0)
        {
            Console.Error.WriteLine("classification-stacking: the selected split is too small.");
            return 2;
        }

        StaticEmbeddingModel? embedder = null;
        ReadOnlyMemory<float>[]? fitVectors = null;
        ReadOnlyMemory<float>[]? validationVectors = null;

        if (options.EmbeddingModelDir is not null)
        {
            var embeddingWatch = Stopwatch.StartNew();
            embedder = new StaticEmbeddingModel(options.EmbeddingModelDir);
            fitVectors = embedder.GetEmbeddings(
                outer.Fit.Select(document => document.Text).ToArray(),
                EmbeddingUse.Passage).ToArray();
            validationVectors = embedder.GetEmbeddings(
                outer.Validation.Select(document => document.Text).ToArray(),
                EmbeddingUse.Passage).ToArray();
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Embedding lane: {embedder.Name}, {embedder.Dimension} dimensions, " +
                $"max-length {embedder.MaxLength?.ToString(CultureInfo.InvariantCulture) ?? "none"}; " +
                $"embedded {outer.Fit.Count + outer.Validation.Count} texts in {embeddingWatch.ElapsedMilliseconds} ms"));
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"20 Newsgroups ({corpus.Name}): {outer.Fit.Count} fit, {outer.Validation.Count} outer validation, " +
            $"{categories.Length} categories"));
        string baseModels = embedder is null
            ? "Naive Bayes, Linear, Tsetlin Machine"
            : "Naive Bayes, Linear, Tsetlin Machine, static-embedding centroid";
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Base models: {baseModels} (TM default C={TsetlinMachineOptions.Default.ClausesPerClass}, " +
            $"T={TsetlinMachineOptions.Default.VoteMargin}); {options.Folds}-fold out-of-fold meta training; " +
            $"meta CV {options.MetaFolds} folds; outer validation read once per seed; official test is not evaluated."));
        Console.WriteLine(
            $"Outer split: {ClassificationSplitModes.Describe(options.SplitMode, options.ValidationFraction)}");
        Console.WriteLine($"Seeds: {string.Join(',', options.Seeds)}");
        Console.WriteLine();

        var rows = new List<StackingRow>();
        int significantWins = 0;

        foreach (int seed in options.Seeds)
        {
            var seedWatch = Stopwatch.StartNew();
            (double[][] nbOof, double[][] linearOof, double[][] tmOof, double[][]? embeddingOof) = ComputeOutOfFold(
                outer.Fit,
                fitVectors,
                options,
                seed,
                categoryIndex,
                categories.Length);
            long oofMs = seedWatch.ElapsedMilliseconds;

            LoadedMeta loadedMeta = TuneMeta(
                outer.Fit,
                nbOof,
                linearOof,
                tmOof,
                embeddingOof,
                categories.Length,
                options,
                seed);
            MetaConfig config = loadedMeta.Config;

            var nb = new NaiveBayesClassifier();
            nb.Train(outer.Fit.Select(ToDocument));

            var linear = new LinearClassifier();
            linear.Train(outer.Fit.Select(ToDocument));

            var tm = new TsetlinMachineClassifier(
                options: TsetlinMachineOptions.Default with { Seed = seed });
            tm.Train(outer.Fit.Select(ToDocument));

            double[][] nbScores = PredictAll(nb, outer.Validation, categoryIndex, categories.Length);
            double[][] linearScores = PredictAll(linear, outer.Validation, categoryIndex, categories.Length);
            double[][] tmScores = PredictAll(tm, outer.Validation, categoryIndex, categories.Length);
            double[][]? embeddingScores = null;

            if (fitVectors is not null && validationVectors is not null)
            {
                CentroidClassifier<LabelledEmbedding> centroid = TrainEmbeddingModel(
                    outer.Fit,
                    fitVectors,
                    Enumerable.Range(0, outer.Fit.Count).ToArray());
                embeddingScores = PredictEmbeddingAll(
                    centroid,
                    validationVectors,
                    Enumerable.Range(0, validationVectors.Length).ToArray(),
                    categoryIndex,
                    categories.Length);
            }

            LinearClassifier<MetaItem> meta = TrainMeta(
                outer.Fit,
                nbOof,
                linearOof,
                tmOof,
                embeddingOof,
                config,
                categories.Length,
                options.MetaEpochs,
                seed);
            bool[] metaMask = PredictMetaMask(
                meta,
                outer.Validation,
                nbScores,
                linearScores,
                tmScores,
                embeddingScores,
                config,
                categoryIndex,
                categories.Length);

            bool[] nbMask = CorrectMask(nbScores, outer.Validation, categoryIndex);
            bool[] linearMask = CorrectMask(linearScores, outer.Validation, categoryIndex);
            bool[] tmMask = CorrectMask(tmScores, outer.Validation, categoryIndex);
            bool[]? embeddingMask = embeddingScores is null
                ? null
                : CorrectMask(embeddingScores, outer.Validation, categoryIndex);
            bool[] oracleMask = OracleMask(nbMask, linearMask, tmMask, embeddingMask);

            int nbCorrect = CountTrue(nbMask);
            int linearCorrect = CountTrue(linearMask);
            int tmCorrect = CountTrue(tmMask);
            int embeddingCorrect = embeddingMask is null ? 0 : CountTrue(embeddingMask);
            int metaCorrect = CountTrue(metaMask);
            int oracleCorrect = CountTrue(oracleMask);

            int linearWrongMetaRight = 0;
            int linearRightMetaWrong = 0;
            int nbOnly = 0;
            int linearOnly = 0;
            int tmOnly = 0;
            int allThreeWrong = 0;

            for (int i = 0; i < outer.Validation.Count; i++)
            {
                if (!linearMask[i] && metaMask[i])
                    linearWrongMetaRight++;

                if (linearMask[i] && !metaMask[i])
                    linearRightMetaWrong++;

                if (nbMask[i] && !linearMask[i] && !tmMask[i])
                    nbOnly++;

                if (linearMask[i] && !nbMask[i] && !tmMask[i])
                    linearOnly++;

                if (tmMask[i] && !nbMask[i] && !linearMask[i])
                    tmOnly++;

                if (!nbMask[i] && !linearMask[i] && !tmMask[i])
                    allThreeWrong++;
            }

            (int better, int worse, double pValue) = McNemar(linearMask, metaMask);

            if (better > worse && pValue < 0.05)
                significantWins++;

            double count = outer.Validation.Count;
            string subsetName = config.Features switch
            {
                MetaFeatures.Raw => "raw",
                MetaFeatures.Log => "log",
                _ => "both",
            };

            string embeddingDetail = embeddingMask is null
                ? string.Empty
                : $" | Emb {embeddingCorrect / count:F4}";
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"seed {seed}: NB {nbCorrect / count:F4} | Linear {linearCorrect / count:F4} | " +
                $"TM {tmCorrect / count:F4}{embeddingDetail} | Stacker {metaCorrect / count:F4} | " +
                $"meta({subsetName}, L2={config.L2:G}, cv={loadedMeta.Accuracy:F4}) | " +
                $"oracle {oracleCorrect / count:F4}; oof ms {oofMs}; " +
                $"Linear-Wrong/Meta-Right {linearWrongMetaRight}, Linear-Right/Meta-Wrong {linearRightMetaWrong}; " +
                $"only NB {nbOnly}, only Linear {linearOnly}, only TM {tmOnly}, all three wrong {allThreeWrong}"));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  McNemar exact Stacker vs Linear: better={better} worse={worse} p={pValue:0.0000}; " +
                $"total {seedWatch.ElapsedMilliseconds} ms"));

            rows.Add(new StackingRow("NB", nbCorrect / count, string.Empty));
            rows.Add(new StackingRow("Linear", linearCorrect / count, string.Empty));
            rows.Add(new StackingRow("TM", tmCorrect / count, string.Empty));

            if (embeddingMask is not null)
                rows.Add(new StackingRow("Emb", embeddingCorrect / count, string.Empty));

            rows.Add(new StackingRow("Stacker", metaCorrect / count, $"{subsetName}, L2={config.L2:G}"));
            rows.Add(new StackingRow("Oracle", oracleCorrect / count, string.Empty));
        }

        Console.WriteLine();
        PrintSummary(rows, options.Seeds.Length);
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Exact McNemar Stacker vs Linear significant wins: {significantWins}/{options.Seeds.Length} seed(s); no official test evaluation."));
        return 0;
    }

    private static (double[][] Nb, double[][] Linear, double[][] Tm, double[][]? Embedding) ComputeOutOfFold(
        IReadOnlyList<ClassificationDocument> fit,
        ReadOnlyMemory<float>[]? fitVectors,
        CommandOptions options,
        int seed,
        Dictionary<string, int> categoryIndex,
        int categoryCount)
    {
        int[] foldOf = StratifiedFolds(fit, options.Folds);
        var nbResult = new double[fit.Count][];
        var linearResult = new double[fit.Count][];
        var tmResult = new double[fit.Count][];
        var embeddingResult = fitVectors is null ? null : new double[fit.Count][];

        for (int fold = 0; fold < options.Folds; fold++)
        {
            var foldTrain = new List<SearchDocument>();
            var foldTrainIndices = new List<int>();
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
                    foldTrainIndices.Add(i);
                }
            }

            if (foldEval.Count == 0)
                continue;

            var nb = new NaiveBayesClassifier();
            nb.Train(foldTrain);
            double[][] nbScores = PredictAll(nb, foldEval, categoryIndex, categoryCount);

            var linear = new LinearClassifier();
            linear.Train(foldTrain);
            double[][] linearScores = PredictAll(linear, foldEval, categoryIndex, categoryCount);

            var tm = new TsetlinMachineClassifier(
                options: TsetlinMachineOptions.Default with { Seed = seed });
            tm.Train(foldTrain);
            double[][] tmScores = PredictAll(tm, foldEval, categoryIndex, categoryCount);
            double[][]? embeddingScores = null;

            if (fitVectors is not null)
            {
                CentroidClassifier<LabelledEmbedding> centroid = TrainEmbeddingModel(
                    fit,
                    fitVectors,
                    foldTrainIndices);
                embeddingScores = PredictEmbeddingAll(
                    centroid,
                    fitVectors,
                    foldEvalIndices,
                    categoryIndex,
                    categoryCount);
            }

            for (int i = 0; i < foldEval.Count; i++)
            {
                int index = foldEvalIndices[i];
                nbResult[index] = nbScores[i];
                linearResult[index] = linearScores[i];
                tmResult[index] = tmScores[i];

                if (embeddingScores is not null && embeddingResult is not null)
                    embeddingResult[index] = embeddingScores[i];
            }
        }

        return (nbResult, linearResult, tmResult, embeddingResult);
    }

    private static LoadedMeta TuneMeta(
        IReadOnlyList<ClassificationDocument> fit,
        double[][] nbOof,
        double[][] linearOof,
        double[][] tmOof,
        double[][]? embeddingOof,
        int categoryCount,
        CommandOptions options,
        int seed)
    {
        int[] metaFolds = StratifiedFolds(fit, options.MetaFolds);
        var candidates = new List<MetaConfig>();

        foreach (MetaFeatures features in new[] { MetaFeatures.Raw, MetaFeatures.Log })
        {
            foreach (double l2 in L2Grid)
                candidates.Add(new MetaConfig(features, l2));
        }

        var best = new MetaConfig(MetaFeatures.Raw, 0.01);
        double bestAccuracy = -1;

        foreach (MetaConfig candidate in candidates)
        {
            int correct = 0;

            for (int fold = 0; fold < options.MetaFolds; fold++)
            {
                var trainIndices = new List<int>();
                var evalIndices = new List<int>();

                for (int i = 0; i < fit.Count; i++)
                {
                    if (metaFolds[i] == fold)
                        evalIndices.Add(i);
                    else
                        trainIndices.Add(i);
                }

                if (trainIndices.Count == 0 || evalIndices.Count == 0)
                    continue;

                var trainItems = new List<MetaItem>(trainIndices.Count);

                foreach (int index in trainIndices)
                {
                    double[] vector = BuildMetaFeatures(
                        nbOof[index],
                        linearOof[index],
                        tmOof[index],
                        embeddingOof?[index],
                        candidate,
                        categoryCount);
                    trainItems.Add(new MetaItem(vector, fit[index].Category));
                }

                LinearClassifier<MetaItem> meta = CreateMeta(options.MetaEpochs, candidate.L2, seed);
                meta.Train(trainItems);

                foreach (int index in evalIndices)
                {
                    double[] vector = BuildMetaFeatures(
                        nbOof[index],
                        linearOof[index],
                        tmOof[index],
                        embeddingOof?[index],
                        candidate,
                        categoryCount);
                    var item = new MetaItem(vector, category: null);

                    if (string.Equals(meta.PredictBest(item), fit[index].Category, StringComparison.Ordinal))
                        correct++;
                }
            }

            double accuracy = fit.Count == 0 ? 0 : (double)correct / fit.Count;

            if (accuracy > bestAccuracy + 1e-12
                || (Math.Abs(accuracy - bestAccuracy) <= 1e-12
                    && (candidate.Features > best.Features || candidate.L2 > best.L2)))
            {
                bestAccuracy = accuracy;
                best = candidate;
            }
        }

        return new LoadedMeta(best, bestAccuracy);
    }

    private static LinearClassifier<MetaItem> TrainMeta(
        IReadOnlyList<ClassificationDocument> fit,
        double[][] nbOof,
        double[][] linearOof,
        double[][] tmOof,
        double[][]? embeddingOof,
        MetaConfig config,
        int categoryCount,
        int epochs,
        int seed)
    {
        var items = new List<MetaItem>(fit.Count);

        for (int i = 0; i < fit.Count; i++)
        {
            double[] vector = BuildMetaFeatures(
                nbOof[i],
                linearOof[i],
                tmOof[i],
                embeddingOof?[i],
                config,
                categoryCount);
            items.Add(new MetaItem(vector, fit[i].Category));
        }

        LinearClassifier<MetaItem> meta = CreateMeta(epochs, config.L2, seed);
        meta.Train(items);
        return meta;
    }

    private static LinearClassifier<MetaItem> CreateMeta(int epochs, double l2, int seed) =>
        new(
            new MetaFeatureSource(),
            item => item.Category,
            options: new LinearClassifierOptions
            {
                Epochs = epochs,
                LearningRate = 0.1,
                L2 = l2,
                MinDocumentFrequency = 1,
                StandardizeNumericFeatures = true,
                Seed = seed,
            });

    private static double[] BuildMetaFeatures(
        double[] nb,
        double[] linear,
        double[] tm,
        double[]? embedding,
        MetaConfig config,
        int categoryCount)
    {
        double[] vector = new double[(embedding is null ? 3 : 4) * categoryCount];
        int offset = 0;
        bool log = config.Features == MetaFeatures.Log;
        offset = AppendScores(vector, offset, nb, log);
        offset = AppendScores(vector, offset, linear, log);
        offset = AppendScores(vector, offset, tm, log);

        if (embedding is not null)
            offset = AppendScores(vector, offset, embedding, log);

        return vector;
    }

    private static int AppendScores(double[] vector, int offset, double[] scores, bool log)
    {
        for (int c = 0; c < scores.Length; c++)
        {
            double value = scores[c];
            vector[offset++] = log ? Math.Log(Math.Max(value, 1e-6)) : value;
        }

        return offset;
    }

    private static bool[] PredictMetaMask(
        LinearClassifier<MetaItem> meta,
        IReadOnlyList<ClassificationDocument> documents,
        double[][] nbScores,
        double[][] linearScores,
        double[][] tmScores,
        double[][]? embeddingScores,
        MetaConfig config,
        Dictionary<string, int> categoryIndex,
        int categoryCount)
    {
        var mask = new bool[documents.Count];

        for (int i = 0; i < documents.Count; i++)
        {
            double[] vector = BuildMetaFeatures(
                nbScores[i],
                linearScores[i],
                tmScores[i],
                embeddingScores?[i],
                config,
                categoryCount);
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

    private static bool[] OracleMask(bool[] nb, bool[] linear, bool[] tm, bool[]? embedding)
    {
        var mask = new bool[nb.Length];

        for (int i = 0; i < nb.Length; i++)
            mask[i] = nb[i] || linear[i] || tm[i] || (embedding is not null && embedding[i]);

        return mask;
    }

    private static CentroidClassifier<LabelledEmbedding> TrainEmbeddingModel(
        IReadOnlyList<ClassificationDocument> fit,
        ReadOnlyMemory<float>[] vectors,
        IReadOnlyList<int> indices)
    {
        var centroid = new CentroidClassifier<LabelledEmbedding>(
            static item => item.Vector,
            static item => item.Category,
            new CentroidClassifierOptions());

        centroid.Train(indices.Select(index =>
            new LabelledEmbedding(vectors[index], fit[index].Category)));
        return centroid;
    }

    private static double[][] PredictEmbeddingAll(
        CentroidClassifier<LabelledEmbedding> model,
        ReadOnlyMemory<float>[] vectors,
        IReadOnlyList<int> indices,
        Dictionary<string, int> categoryIndex,
        int categoryCount)
    {
        var result = new double[indices.Count][];

        for (int i = 0; i < indices.Count; i++)
        {
            var scores = new double[categoryCount];

            foreach (ClassificationResult prediction in model.Predict(
                vectors[indices[i]],
                limit: int.MaxValue))
            {
                if (categoryIndex.TryGetValue(prediction.Category, out int index))
                    scores[index] = prediction.Probability;
            }

            result[i] = scores;
        }

        return result;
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

    private static void PrintSummary(List<StackingRow> rows, int seeds)
    {
        Console.WriteLine($"{"mode",-10} {"mean acc",10}");
        Console.WriteLine(new string('-', 24));

        foreach (string name in new[] { "NB", "Linear", "TM", "Emb", "Stacker", "Oracle" })
        {
            List<StackingRow> group = rows.Where(row => row.Name == name).ToList();

            if (group.Count == 0)
                continue;

            double accuracy = group.Average(row => row.Accuracy);
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{name,-10} {accuracy,10:F4}"));
        }

        Console.WriteLine($"({seeds} seed(s); no official test evaluation)");
    }

    private enum MetaFeatures
    {
        Raw = 0,
        Log = 1,
    }

    private sealed record MetaConfig(MetaFeatures Features, double L2);

    private sealed record LabelledEmbedding(ReadOnlyMemory<float> Vector, string Category);

    private sealed record LoadedMeta(MetaConfig Config, double Accuracy);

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

                case "--split" when i + 1 < args.Length:
                    if (!ClassificationSplitModes.TryParse(args[i + 1], out ClassificationSplitMode splitMode))
                    {
                        Console.Error.WriteLine("classification-stacking: --split expects 'holdout', 'chronological' or 'article-order'.");
                        return false;
                    }

                    options.SplitMode = splitMode;
                    i++;
                    break;

                case "--folds" when i + 1 < args.Length
                    && CommandParsing.TryPositiveInt(args[i + 1], out int folds):
                    options.Folds = folds;
                    i++;
                    break;

                case "--meta-folds" when i + 1 < args.Length
                    && CommandParsing.TryPositiveInt(args[i + 1], out int metaFolds):
                    options.MetaFolds = metaFolds;
                    i++;
                    break;

                case "--embedding-model" when i + 1 < args.Length:
                    options.EmbeddingModelDir = args[++i];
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
                            Console.Error.WriteLine("classification-stacking: --seeds expects comma-separated non-negative integers.");
                            return false;
                        }

                        seeds.Add(seed);
                    }

                    if (seeds.Count == 0)
                    {
                        Console.Error.WriteLine("classification-stacking: --seeds needs at least one seed.");
                        return false;
                    }

                    break;

                default:
                    Console.Error.WriteLine($"classification-stacking: unknown or invalid argument '{args[i]}'.");
                    return false;
            }
        }

        if (seeds.Count > 0)
            options.Seeds = [.. seeds];

        if (options.Folds < 2 || options.MetaFolds < 2)
        {
            Console.Error.WriteLine("classification-stacking: --folds and --meta-folds must be at least 2.");
            return false;
        }

        return true;
    }

    private sealed class CommandOptions
    {
        public string DataBaseDir { get; set; } = Path.Combine(AppContext.BaseDirectory, "../../../data");

        public int PerClass { get; set; } = 0;

        public double ValidationFraction { get; set; } = 0.15;

        public ClassificationSplitMode SplitMode { get; set; } = ClassificationSplitMode.HoldOut;

        public int Folds { get; set; } = 3;

        public int MetaFolds { get; set; } = 3;

        public int MetaEpochs { get; set; } = 30;

        public ClassificationTextMode TextMode { get; set; } = ClassificationTextMode.SubjectAndBody;

        public string? EmbeddingModelDir { get; set; }

        public int[] Seeds { get; set; } = DefaultSeeds;
    }
}
