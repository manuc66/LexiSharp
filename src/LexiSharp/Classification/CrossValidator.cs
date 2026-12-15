using LexiSharp.Core;

namespace LexiSharp.Classification;

/// <summary>One fold of a cross-validation split.</summary>
/// <param name="Index">Zero-based fold number.</param>
/// <param name="Train">Documents the model trains on.</param>
/// <param name="Test">Documents the model is scored on; disjoint from <paramref name="Train"/>.</param>
public sealed record CrossValidationFold(
    int Index,
    IReadOnlyList<SearchDocument> Train,
    IReadOnlyList<SearchDocument> Test);

/// <summary>The score of one fold.</summary>
/// <param name="Fold">Zero-based fold number.</param>
/// <param name="TrainCount">Documents in the fold's training set.</param>
/// <param name="TestCount">Documents in the fold's test set.</param>
/// <param name="Accuracy">Top-1 accuracy on the fold's test set.</param>
/// <param name="MacroF1">Macro-F1 on the fold's test set, over the categories it contains.</param>
public sealed record CrossValidationFoldResult(
    int Fold,
    int TrainCount,
    int TestCount,
    double Accuracy,
    double MacroF1);

/// <summary>The outcome of a cross-validation run.</summary>
/// <param name="Method">The classifier type name reported by the factory.</param>
/// <param name="Folds">Number of folds.</param>
/// <param name="Stratified">Whether the split kept the category proportions.</param>
/// <param name="Seed">The seed that fixed the split.</param>
/// <param name="MeanAccuracy">Mean top-1 accuracy over the folds.</param>
/// <param name="AccuracyStandardDeviation">Sample standard deviation of the per-fold accuracies.</param>
/// <param name="MeanMacroF1">Mean macro-F1 over the folds.</param>
/// <param name="MacroF1StandardDeviation">Sample standard deviation of the per-fold macro-F1 scores.</param>
/// <param name="PerFold">One entry per fold, in fold order.</param>
public sealed record CrossValidationReport(
    string Method,
    int Folds,
    bool Stratified,
    int Seed,
    double MeanAccuracy,
    double AccuracyStandardDeviation,
    double MeanMacroF1,
    double MacroF1StandardDeviation,
    IReadOnlyList<CrossValidationFoldResult> PerFold);

/// <summary>Options for <see cref="CrossValidator.Evaluate"/>.</summary>
public sealed record CrossValidationOptions
{
    /// <summary>Number of folds. Default: <c>5</c>.</summary>
    public int Folds { get; init; } = 5;

    /// <summary>
    /// Whether each category is dealt across the folds separately, so every fold keeps the corpus
    /// proportions. Default: <c>true</c>.
    /// </summary>
    public bool Stratified { get; init; } = true;

    /// <summary>Fixed seed, so the split and the report are reproducible. Default: <c>7</c>.</summary>
    public int Seed { get; init; } = 7;
}

/// <summary>
/// k-fold cross-validation over a labelled corpus: split, train once per fold, score the held-out
/// fold.
/// </summary>
/// <remarks>
/// <para>
/// The split is deterministic for a seed: the same corpus and the same options produce the same
/// folds, so a figure is reproducible without pinning the fold membership. Stratified splitting
/// deals each category across the folds round-robin after a seeded shuffle, which keeps every fold's
/// category mix close to the corpus and stops a rare category from landing entirely in one test
/// set.
/// </para>
/// <para>
/// The mean over folds is the estimate. The standard deviation is the spread of the fold scores,
/// <b>not</b> a confidence interval: the folds share training documents, so their errors are
/// correlated and the spread understates the uncertainty of the mean. A paired comparison of two
/// models belongs on the same folds — see <see cref="SignificanceTests"/> for the McNemar and
/// bootstrap tests the library already ships.
/// </para>
/// <para>
/// A fold whose training set does not contain a category that its test set does cannot predict
/// that category, and the rows are scored as errors rather than dropped. That is the honest
/// reading of a held-out fold; use stratification to keep it rare.
/// </para>
/// </remarks>
public static class CrossValidator
{
    /// <summary>Splits a labelled corpus into <paramref name="folds"/> train/test pairs.</summary>
    /// <param name="documents">Labelled corpus; every document needs a non-empty <see cref="SearchDocument.Category"/>.</param>
    /// <param name="folds">Number of folds, at least 2.</param>
    /// <param name="stratified">Whether to keep the category proportions in every fold.</param>
    /// <param name="seed">Fixed seed for the shuffle.</param>
    /// <returns>One fold per index; every document appears in exactly one test set.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="documents"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The corpus is empty, has fewer documents than folds, contains a null document, or a document
    /// has no category.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="folds"/> is below 2.</exception>
    public static IReadOnlyList<CrossValidationFold> Split(
        IReadOnlyList<SearchDocument> documents,
        int folds = 5,
        bool stratified = true,
        int seed = 7)
    {
        ArgumentNullException.ThrowIfNull(documents);
        Validate(documents, folds);

        var random = new Random(seed); // NOSONAR:S2245 (fixed seed: the split is reproducible)
        var buckets = new List<SearchDocument>[folds];

        for (int i = 0; i < folds; i++)
            buckets[i] = new List<SearchDocument>();

        if (stratified)
        {
            var groups = documents
                .GroupBy(document => document.Category!, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal);

            // The cursor runs across categories instead of restarting at zero: each category is
            // still dealt one item at a time and spread as evenly as its size allows, and the fold
            // sizes stay balanced, which restarting would break (two categories of ten over four
            // folds would give 6/6/4/4).
            int cursor = 0;

            foreach (IGrouping<string, SearchDocument> group in groups)
            {
                List<SearchDocument> items = group.ToList();
                Shuffle(items, random);

                foreach (SearchDocument item in items)
                    buckets[cursor++ % folds].Add(item);
            }
        }
        else
        {
            List<SearchDocument> items = documents.ToList();
            Shuffle(items, random);

            for (int i = 0; i < items.Count; i++)
                buckets[i % folds].Add(items[i]);
        }

        var result = new List<CrossValidationFold>(folds);

        for (int index = 0; index < folds; index++)
        {
            var train = new List<SearchDocument>(documents.Count - buckets[index].Count);

            for (int other = 0; other < folds; other++)
            {
                if (other != index)
                    train.AddRange(buckets[other]);
            }

            result.Add(new CrossValidationFold(index, train, buckets[index]));
        }

        return result;
    }

    /// <summary>
    /// Runs k-fold cross-validation: a fresh model per fold, trained on the fold's training set and
    /// scored on its test set.
    /// </summary>
    /// <param name="factory">
    /// Creates an <b>untrained</b> model; called once per fold, because <see cref="ITextClassifier.Train"/>
    /// is called on what it returns.
    /// </param>
    /// <param name="documents">Labelled corpus; every document needs a non-empty <see cref="SearchDocument.Category"/>.</param>
    /// <param name="options">Fold count, stratification and seed; null uses the defaults.</param>
    /// <returns>Per-fold scores and their mean and spread.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="InvalidOperationException">The factory returned null.</exception>
    /// <exception cref="ArgumentException">The corpus or a document is invalid; see <see cref="Split"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The fold count is below 2.</exception>
    public static CrossValidationReport Evaluate(
        Func<ITextClassifier> factory,
        IReadOnlyList<SearchDocument> documents,
        CrossValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(factory);

        options ??= new CrossValidationOptions();

        IReadOnlyList<CrossValidationFold> folds = Split(
            documents, options.Folds, options.Stratified, options.Seed);

        var perFold = new List<CrossValidationFoldResult>(folds.Count);
        string? method = null;

        foreach (CrossValidationFold fold in folds)
        {
            ITextClassifier model = factory()
                ?? throw new InvalidOperationException("The classifier factory returned null.");
            method ??= model.GetType().Name;
            model.Train(fold.Train);

            var actual = new string[fold.Test.Count];
            var predicted = new string?[fold.Test.Count];

            for (int i = 0; i < fold.Test.Count; i++)
            {
                actual[i] = fold.Test[i].Category!;
                predicted[i] = model.PredictBest(fold.Test[i].Text);
            }

            perFold.Add(new CrossValidationFoldResult(
                fold.Index,
                fold.Train.Count,
                fold.Test.Count,
                ClassificationMetrics.Accuracy(actual, predicted),
                ClassificationMetrics.MacroF1(actual, predicted)));
        }

        return new CrossValidationReport(
            method ?? nameof(ITextClassifier),
            folds.Count,
            options.Stratified,
            options.Seed,
            Mean(perFold.Select(fold => fold.Accuracy)),
            StandardDeviation(perFold.Select(fold => fold.Accuracy)),
            Mean(perFold.Select(fold => fold.MacroF1)),
            StandardDeviation(perFold.Select(fold => fold.MacroF1)),
            perFold);
    }

    private static void Validate(IReadOnlyList<SearchDocument> documents, int folds)
    {
        if (folds < 2)
            throw new ArgumentOutOfRangeException(nameof(folds), "At least two folds are required.");

        if (documents.Count < folds)
        {
            throw new ArgumentException(
                $"A {folds}-fold split needs at least {folds} documents; the corpus has {documents.Count}.",
                nameof(documents));
        }

        foreach (SearchDocument document in documents)
        {
            ArgumentNullException.ThrowIfNull(document, nameof(documents));

            if (string.IsNullOrEmpty(document.Category))
                throw new ArgumentException($"Document '{document.Id}' has no category.", nameof(documents));
        }
    }

    private static void Shuffle(List<SearchDocument> items, Random random)
    {
        for (int i = items.Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private static double Mean(IEnumerable<double> values)
    {
        double sum = 0;
        int count = 0;

        foreach (double value in values)
        {
            sum += value;
            count++;
        }

        return count == 0 ? 0 : sum / count;
    }

    private static double StandardDeviation(IEnumerable<double> values)
    {
        double[] array = values.ToArray();

        if (array.Length < 2)
            return 0;

        double mean = Mean(array);
        double sum = 0;

        foreach (double value in array)
            sum += (value - mean) * (value - mean);

        return Math.Sqrt(sum / (array.Length - 1));
    }
}
