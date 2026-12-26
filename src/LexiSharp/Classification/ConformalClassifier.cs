using LexiSharp.Core;

namespace LexiSharp.Classification;

/// <summary>
/// Wraps an <see cref="ITextClassifier"/> with split-conformal calibration: at prediction time
/// it returns the smallest set of categories whose confidence reaches the requested coverage
/// level, and abstains (empty set) when no category is confident enough.
/// </summary>
/// <typeparam name="TInner">The wrapped classifier type.</typeparam>
/// <remarks>
/// <para>
/// Calibration uses a held-out set that must not have been used to train the wrapped classifier.
/// For each calibration example the non-conformity score <c>1 - p(y | x)</c> is computed; the
/// quantile of these scores at level <c>ceil((n+1)(1-α))/n</c> becomes the inclusion threshold.
/// A category is included iff <c>p(c | x) ≥ 1 - q</c>.
/// </para>
/// <para>
/// When fewer than <c>minCalibrationSize</c> calibration examples are available the wrapper falls
/// back to a probability threshold of <c>1 - α</c> instead of throwing.
/// </para>
/// </remarks>
public sealed class ConformalClassifier<TInner>
    : ITextClassifier, IExplainableTextClassifier, IIncrementalTextClassifier,
      IReinforceableTextClassifier, IContextualTextClassifier, ITermWeightedClassifier,
      IClassifierDecorator
    where TInner : ITextClassifier
{
    private readonly TInner _inner;
    private int _minCalibrationSize;
    private double _alpha;

    private double[] _scores = [];
    private IReadOnlyList<double> _scoresView = Array.Empty<double>();
    private double _quantile = double.NaN;
    private bool _calibrated;

    /// <summary>
    /// Fits a temperature on <paramref name="calibrationDocuments"/> and then conformal-calibrates
    /// the calibrated classifier on the same set.
    /// </summary>
    /// <remarks>
    /// Reusing one set for both steps is convenient but not a strict split-conformal guarantee:
    /// the temperature is part of the model, so the non-conformity scores are not fully held out.
    /// Use the two-set overload when the data allows it.
    /// <para>
    /// Unlike the plain constructor, this factory throws when no calibration document carries a
    /// category: <see cref="TemperatureCalibrator.Fit"/> cannot fit a temperature without a valid
    /// sample. The plain constructor instead falls back to the probability threshold.
    /// </para>
    /// </remarks>
    public static ConformalClassifier<CalibratedClassifier> FitCalibrated(
        ITextClassifier inner,
        IEnumerable<SearchDocument> calibrationDocuments,
        double alpha = 0.10,
        int minCalibrationSize = 20)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(calibrationDocuments);

        var documents = calibrationDocuments.ToList();
        var calibrated = CalibratedClassifier.Fit(inner, documents);
        return new ConformalClassifier<CalibratedClassifier>(calibrated, documents, alpha, minCalibrationSize);
    }

    /// <summary>
    /// Fits a temperature on <paramref name="temperatureCalibration"/> and then conformal-calibrates
    /// on the disjoint <paramref name="conformalCalibration"/> set.
    /// </summary>
    public static ConformalClassifier<CalibratedClassifier> FitCalibrated(
        ITextClassifier inner,
        IEnumerable<SearchDocument> temperatureCalibration,
        IEnumerable<SearchDocument> conformalCalibration,
        double alpha = 0.10,
        int minCalibrationSize = 20)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(temperatureCalibration);
        ArgumentNullException.ThrowIfNull(conformalCalibration);

        var temperatureDocuments = temperatureCalibration.ToList();
        var conformalDocuments = conformalCalibration.ToList();
        var temperatureIds = temperatureDocuments
            .Where(document => document is not null)
            .Select(document => document.Id)
            .ToHashSet(StringComparer.Ordinal);

        if (conformalDocuments.Any(document => document is not null && temperatureIds.Contains(document.Id)))
        {
            throw new ArgumentException(
                "The temperature and conformal calibration sets must be disjoint.",
                nameof(conformalCalibration));
        }

        var calibrated = CalibratedClassifier.Fit(inner, temperatureDocuments);
        return new ConformalClassifier<CalibratedClassifier>(calibrated, conformalDocuments, alpha, minCalibrationSize);
    }

    /// <summary>Wraps <paramref name="inner"/> and calibrates on <paramref name="calibrationDocuments"/>.</summary>
    /// <param name="inner">A trained classifier. Not owned by this wrapper.</param>
    /// <param name="calibrationDocuments">Held-out labelled examples used for calibration; may be null to calibrate later.</param>
    /// <param name="alpha">Miscoverage level in (0, 1); coverage is 1 - alpha.</param>
    /// <param name="minCalibrationSize">Minimum number of calibration examples required for conformal mode.</param>
    public ConformalClassifier(
        TInner inner,
        IEnumerable<SearchDocument>? calibrationDocuments = null,
        double alpha = 0.10,
        int minCalibrationSize = 20)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (!double.IsFinite(alpha) || alpha is <= 0 or >= 1)
        {
            throw new ArgumentOutOfRangeException(nameof(alpha), alpha, "alpha must be finite and in (0, 1).");
        }

        if (minCalibrationSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minCalibrationSize), minCalibrationSize, "Must be non-negative.");
        }

        _inner = inner;
        _alpha = alpha;
        _minCalibrationSize = minCalibrationSize;

        if (calibrationDocuments is not null)
        {
            Calibrate(calibrationDocuments);
        }
    }

    /// <summary>The wrapped classifier.</summary>
    public TInner Inner => _inner;

    ITextClassifier IClassifierDecorator.InnerClassifier => _inner;

    /// <summary>The miscoverage level.</summary>
    public double Alpha => _alpha;

    /// <summary>Whether conformal calibration succeeded.</summary>
    public bool IsCalibrated => _calibrated;

    /// <summary>The calibrated quantile (possibly +infinity), or <see cref="double.NaN"/> when not calibrated.</summary>
    public double Quantile => _quantile;

    /// <summary>The calibration non-conformity scores, sorted ascending.</summary>
    public IReadOnlyList<double> NonConformityScores => _scoresView;

    /// <summary>Recomputes the calibration from <paramref name="calibrationDocuments"/>.</summary>
    public void Calibrate(IEnumerable<SearchDocument> calibrationDocuments)
    {
        ArgumentNullException.ThrowIfNull(calibrationDocuments);

        var scores = new List<double>();
        foreach (SearchDocument document in calibrationDocuments)
        {
            if (string.IsNullOrWhiteSpace(document.Category))
            {
                continue;
            }

            IReadOnlyList<ClassificationResult> predicted = _inner.Predict(document.Text, limit: int.MaxValue);
            double probability = 0;
            foreach (ClassificationResult result in predicted)
            {
                if (string.Equals(result.Category, document.Category, StringComparison.Ordinal))
                {
                    probability = result.Probability;
                    break;
                }
            }

            scores.Add(1.0 - probability);
        }

        scores.Sort();
        _scores = scores.ToArray();
        _scoresView = Array.AsReadOnly(_scores);

        if (scores.Count == 0 || scores.Count < _minCalibrationSize)
        {
            _calibrated = false;
            _quantile = double.NaN;
            return;
        }

        _quantile = ComputeQuantile(scores, _alpha);
        _calibrated = true;
    }

    /// <summary>Writes the fitted calibration (alpha, minimum size and non-conformity scores).</summary>
    public void SaveCalibration(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        using var writer = new BinaryWriter(destination, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(_alpha);
        writer.Write(_minCalibrationSize);
        writer.Write(_scores.Length);
        foreach (double score in _scores)
        {
            writer.Write(score);
        }
    }

    /// <summary>Reads a calibration written by <see cref="SaveCalibration"/>.</summary>
    public void LoadCalibration(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);

        using var reader = new BinaryReader(source, System.Text.Encoding.UTF8, leaveOpen: true);
        double alpha = reader.ReadDouble();
        int minSize = reader.ReadInt32();
        int count = reader.ReadInt32();
        if (count < 0)
        {
            throw new InvalidDataException("The calibration stream is corrupt.");
        }

        var scores = new double[count];
        for (int i = 0; i < count; i++)
        {
            scores[i] = reader.ReadDouble();
        }

        ApplyCalibration(alpha, minSize, scores);
    }

    private void ApplyCalibration(double alpha, int minSize, double[] scores)
    {
        if (!double.IsFinite(alpha) || alpha is <= 0 or >= 1 || minSize < 0)
        {
            throw new InvalidDataException("The calibration stream carries invalid parameters.");
        }

        Array.Sort(scores);
        _scores = scores;
        _scoresView = Array.AsReadOnly(scores);
        _alpha = alpha;
        _minCalibrationSize = minSize;

        if (scores.Length == 0 || scores.Length < minSize)
        {
            _calibrated = false;
            _quantile = double.NaN;
            return;
        }

        _quantile = ComputeQuantile(scores, alpha);
        _calibrated = true;
    }

    private static double ComputeQuantile(IReadOnlyList<double> sortedScores, double alpha)
    {
        int rank = (int)Math.Ceiling(((long)sortedScores.Count + 1) * (1.0 - alpha));

        // Split conformal uses the next order statistic, at rank n + 1, as +infinity. Clamping
        // to the largest observed score would claim coverage that the calibration set cannot give.
        if (rank > sortedScores.Count)
            return double.PositiveInfinity;

        int index = Math.Max(rank, 1) - 1;
        return sortedScores[index];
    }

    /// <inheritdoc />
    public void Train(IEnumerable<SearchDocument> documents) => _inner.Train(documents);

    /// <inheritdoc />
    public void Learn(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        RequireIncremental().Learn(document);
    }

    /// <inheritdoc />
    public void Unlearn(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        RequireIncremental().Unlearn(document);
    }

    /// <inheritdoc />
    public void Reinforce(string text, string category, double weight = 1.0) =>
        RequireReinforceable().Reinforce(text, category, weight);

    /// <inheritdoc />
    public void Unreinforce(string text, string category, double weight = 1.0) =>
        RequireReinforceable().Unreinforce(text, category, weight);

    /// <inheritdoc />
    public void ForgetReinforcement() => RequireReinforceable().ForgetReinforcement();

    /// <inheritdoc />
    public double TermWeight(string category, string term) =>
        RequireTermWeighted().TermWeight(category, term);

    /// <inheritdoc />
    public IReadOnlyList<ClassificationResult> Predict(
        string text,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null) =>
        _inner.Predict(text, limit, excludedCategories);

    /// <inheritdoc />
    public IReadOnlyList<ClassificationResult> Predict(
        string text,
        BlendContext context,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(context);

        if (!ClassifierCapabilities.IsContextual(_inner)
            || _inner is not IContextualTextClassifier contextual)
        {
            throw new NotSupportedException(
                $"{_inner.GetType().Name} does not implement {nameof(IContextualTextClassifier)}.");
        }

        return contextual.Predict(text, context, limit, excludedCategories);
    }

    /// <summary>
    /// Returns the conformal prediction set for <paramref name="text"/>: the categories whose
    /// confidence is high enough to reach the configured coverage level. Empty means abstention.
    /// </summary>
    /// <param name="text">Text to classify.</param>
    /// <param name="topK">Optional cap on the number of returned categories.</param>
    public PredictionSet PredictSet(string text, int? topK = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        IReadOnlyList<ClassificationResult> predicted = _inner.Predict(text, limit: int.MaxValue);
        double threshold = _calibrated
            ? 1.0 - _quantile
            : 1.0 - _alpha;

        int cap = topK is > 0 ? Math.Min(topK.Value, predicted.Count) : predicted.Count;
        var included = new List<ClassificationResult>(cap);

        for (int i = 0; i < predicted.Count; i++)
        {
            ClassificationResult result = predicted[i];
            if (result.Probability >= threshold - 1e-12)
            {
                included.Add(result);
                if (included.Count == cap)
                {
                    break;
                }
            }
        }

        var categories = new List<string>(included.Count);
        for (int i = 0; i < included.Count; i++)
        {
            categories.Add(included[i].Category);
        }

        return new PredictionSet(categories, included);
    }

    /// <inheritdoc />
    public string? PredictBest(string text, IReadOnlySet<string>? excludedCategories = null) =>
        _inner.PredictBest(text, excludedCategories);

    /// <inheritdoc />
    public ClassificationExplanation? Explain(
        string text,
        int limit = 3,
        IReadOnlySet<string>? excludedCategories = null)
    {
        if (_inner is IExplainableTextClassifier explainable)
        {
            return explainable.Explain(text, limit, excludedCategories);
        }

        return null;
    }

    private IIncrementalTextClassifier RequireIncremental()
    {
        if (ClassifierCapabilities.IsIncremental(_inner)
            && _inner is IIncrementalTextClassifier incremental)
        {
            return incremental;
        }

        throw new NotSupportedException(
            $"{_inner.GetType().Name} does not implement {nameof(IIncrementalTextClassifier)}.");
    }

    private IReinforceableTextClassifier RequireReinforceable()
    {
        if (ClassifierCapabilities.IsReinforceable(_inner)
            && _inner is IReinforceableTextClassifier reinforceable)
        {
            return reinforceable;
        }

        throw new NotSupportedException(
            $"{_inner.GetType().Name} does not implement {nameof(IReinforceableTextClassifier)}.");
    }

    private ITermWeightedClassifier RequireTermWeighted()
    {
        if (ClassifierCapabilities.IsTermWeighted(_inner)
            && _inner is ITermWeightedClassifier weighted)
        {
            return weighted;
        }

        throw new NotSupportedException(
            $"{_inner.GetType().Name} does not implement {nameof(ITermWeightedClassifier)}.");
    }
}
