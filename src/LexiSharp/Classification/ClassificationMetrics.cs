namespace LexiSharp.Classification;

/// <summary>
/// The two point metrics every classifier report in this assembly is built on.
/// </summary>
/// <remarks>
/// One implementation rather than one per report: the online evaluator, the permutation-importance
/// pass and the cross-validator all ask "how often was the top prediction right" and "how does it
/// read per category", and three copies of the second question are three chances to disagree about
/// what an abstention does to a category's recall. It does the same thing here: a null prediction is
/// a false negative for the true category, not a row that disappears.
/// </remarks>
internal static class ClassificationMetrics
{
    /// <summary>Fraction of rows whose predicted category equals the actual one.</summary>
    public static double Accuracy(IReadOnlyList<string> actual, IReadOnlyList<string?> predicted)
    {
        if (actual.Count == 0)
            return 0;

        int correct = 0;

        for (int i = 0; i < actual.Count; i++)
        {
            if (string.Equals(actual[i], predicted[i], StringComparison.Ordinal))
                correct++;
        }

        return (double)correct / actual.Count;
    }

    /// <summary>
    /// Unweighted mean of per-category F1 over the categories that occur in <paramref name="actual"/>.
    /// </summary>
    /// <remarks>
    /// Categories are the actual ones, ordered ordinally, so the mean is reproducible; a category
    /// the model never predicts is still scored, at zero recall, instead of dropping out of the
    /// average.
    /// </remarks>
    public static double MacroF1(IReadOnlyList<string> actual, IReadOnlyList<string?> predicted)
    {
        if (actual.Count == 0)
            return 0;

        string[] categories = actual
            .Distinct(StringComparer.Ordinal)
            .OrderBy(category => category, StringComparer.Ordinal)
            .ToArray();

        double sum = 0;

        foreach (string category in categories)
        {
            int truePositive = 0;
            int falsePositive = 0;
            int falseNegative = 0;

            for (int i = 0; i < actual.Count; i++)
            {
                bool isActual = string.Equals(actual[i], category, StringComparison.Ordinal);
                bool isPredicted = string.Equals(predicted[i], category, StringComparison.Ordinal);

                if (isActual && isPredicted)
                    truePositive++;
                else if (!isActual && isPredicted)
                    falsePositive++;
                else if (isActual)
                    falseNegative++;
            }

            double precision = truePositive + falsePositive == 0
                ? 0
                : (double)truePositive / (truePositive + falsePositive);
            double recall = truePositive + falseNegative == 0
                ? 0
                : (double)truePositive / (truePositive + falseNegative);

            sum += precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
        }

        return sum / categories.Length;
    }
}
