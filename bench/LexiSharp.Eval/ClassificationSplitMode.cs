namespace LexiSharp.Eval;

/// <summary>How a classification benchmark partitions its training split into fit and validation.</summary>
internal enum ClassificationSplitMode
{
    /// <summary>The original stratified random holdout, deterministic for its seed.</summary>
    HoldOut,

    /// <summary>A chronological suffix per category, ordered by the message Date header.</summary>
    Chronological,

    /// <summary>A per-category suffix ordered by the numeric article id (a time proxy).</summary>
    ArticleOrder,
}

internal static class ClassificationSplitModes
{
    public static bool TryParse(string value, out ClassificationSplitMode mode)
    {
        if (string.Equals(value, "holdout", StringComparison.OrdinalIgnoreCase))
        {
            mode = ClassificationSplitMode.HoldOut;
            return true;
        }

        if (string.Equals(value, "chronological", StringComparison.OrdinalIgnoreCase))
        {
            mode = ClassificationSplitMode.Chronological;
            return true;
        }

        if (string.Equals(value, "article-order", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "ordered", StringComparison.OrdinalIgnoreCase))
        {
            mode = ClassificationSplitMode.ArticleOrder;
            return true;
        }

        mode = ClassificationSplitMode.HoldOut;
        return false;
    }

    public static ClassificationSplit Split(
        IReadOnlyList<ClassificationDocument> documents,
        double validationFraction,
        ClassificationSplitMode mode) => mode switch
        {
            ClassificationSplitMode.Chronological =>
                ClassificationEvaluation.ChronologicalHoldOut(documents, validationFraction),
            ClassificationSplitMode.ArticleOrder =>
                ClassificationEvaluation.ArticleOrderHoldOut(documents, validationFraction),
            _ => ClassificationEvaluation.HoldOut(documents, validationFraction),
        };

    public static string Describe(ClassificationSplitMode mode, double validationFraction) =>
        mode switch
        {
            ClassificationSplitMode.Chronological => string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"chronological validation holdout (latest {validationFraction:P0} per category)"),
            ClassificationSplitMode.ArticleOrder => string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"article-order validation split (latest {validationFraction:P0} article ids per category; not timestamps)"),
            _ => string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"validation holdout ({validationFraction:P0} of train, stratified)"),
        };
}
