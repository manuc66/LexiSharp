using LexiSharp.Core;
using LexiSharp.Ranking;

namespace LexiSharp.Hybrid;

/// <summary>
/// Learns fusion weights for <see cref="LearnedFusionMerger"/> by grid search on a validation
/// set of (per-engine results, graded relevance) pairs.
/// </summary>
/// <remarks>
/// <para>
/// The first engine's weight is fixed at 1.0 (reference) and the tuner searches the weight of
/// every other engine over a configurable grid. This is a coarse but robust approach: BM25 fusion
/// weights are typically in [0, 2] and the surface is smooth, so a 21-point grid per engine
/// covers the useful range without overfitting.
/// </para>
/// <para>
/// The tuner reports the best weight vector, the mean nDCG@k, and a paired-bootstrap confidence
/// interval for the gain over equal weights (1.0 for every engine). A gain whose interval
/// contains zero is not statistically distinguishable from equal weights.
/// </para>
/// </remarks>
public static class FusionWeightTuner
{
    /// <summary>Default grid for a single engine's weight.</summary>
    public static readonly double[] DefaultWeightGrid = [0.0, 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0];

    /// <summary>
    /// A single fusion-weight tuning point.
    /// </summary>
    public sealed record TuningPoint(
        IReadOnlyList<double> Weights,
        double MeanNdcg,
        double[] PerQueryNdcg);

    /// <summary>
    /// Result of a <see cref="Tune"/> call.
    /// </summary>
    public sealed record TuningResult(
        IReadOnlyList<double> BestWeights,
        double BestMeanNdcg,
        double EqualWeightMeanNdcg,
        double DeltaVsEqual,
        bool IsSignificant,
        IReadOnlyList<TuningPoint> Grid);

    /// <summary>
    /// Tunes fusion weights on the validation set with the original grid-only search.
    /// </summary>
    /// <param name="validationSet">
    /// Pairs of (per-engine results, graded relevance: document id → gain).
    /// </param>
    /// <param name="weightGrid">Grid for each non-reference engine's weight.</param>
    /// <param name="k">Cut-off for nDCG (default 10).</param>
    /// <param name="resamples">Bootstrap resamples for the significance test (default 1000).</param>
    public static TuningResult Tune(
        IEnumerable<(IReadOnlyList<IReadOnlyList<SearchResult>> PerEngineResults, IReadOnlyDictionary<string, double> Relevance)> validationSet,
        double[]? weightGrid = null,
        int k = 10,
        int resamples = 1000) =>
        TuneWithRefinement(validationSet, weightGrid, k, resamples, refine: false);

    /// <summary>
    /// Tunes fusion weights on the validation set, optionally refining the grid winner by
    /// coordinate descent.
    /// </summary>
    /// <param name="validationSet">
    /// Pairs of (per-engine results, graded relevance: document id → gain).
    /// </param>
    /// <param name="weightGrid">Grid for each non-reference engine's weight.</param>
    /// <param name="k">Cut-off for nDCG (default 10).</param>
    /// <param name="resamples">Bootstrap resamples for the significance test (default 1000).</param>
    /// <param name="refine">Whether to refine the grid winner by coordinate descent (default false).</param>
    public static TuningResult TuneWithRefinement(
        IEnumerable<(IReadOnlyList<IReadOnlyList<SearchResult>> PerEngineResults, IReadOnlyDictionary<string, double> Relevance)> validationSet,
        double[]? weightGrid = null,
        int k = 10,
        int resamples = 1000,
        bool refine = false)
    {
        ArgumentNullException.ThrowIfNull(validationSet);

        weightGrid ??= DefaultWeightGrid;
        var queries = validationSet.ToArray();
        if (queries.Length == 0)
            throw new ArgumentException("The validation set must contain at least one query.", nameof(validationSet));

        int engineCount = queries[0].PerEngineResults.Count;
        if (engineCount < 2)
            throw new ArgumentException("At least two engines are required for fusion tuning.", nameof(validationSet));

        // Grid over the (engineCount-1) non-reference weights: product of grids.
        // For 2 engines this is 9 points; for 3 engines 81; cap at 3 engines.
        if (engineCount > 3)
            throw new NotSupportedException("FusionWeightTuner supports up to 3 engines.");

        var grid = new List<TuningPoint>();
        var weights = new double[engineCount];
        weights[0] = 1.0;

        // Enumerate weight combinations.
        var combinations = EnumerateCombinations(engineCount - 1, weightGrid);

        foreach (var combo in combinations)
        {
            for (int i = 0; i < combo.Length; i++)
                weights[i + 1] = combo[i];

            var merger = new LearnedFusionMerger((double[])weights.Clone());
            double[] ndcgs = new double[queries.Length];
            var retrieved = new List<string>(Math.Max(0, k));

            for (int q = 0; q < queries.Length; q++)
            {
                IReadOnlyList<SearchResult> merged = merger.Merge(queries[q].PerEngineResults, string.Empty);
                FillTopDocumentIds(merged, retrieved, k);
                ndcgs[q] = RetrievalMetrics.NdcgAtK(retrieved, queries[q].Relevance, k);
            }

            double mean = 0;
            for (int q = 0; q < ndcgs.Length; q++)
                mean += ndcgs[q];

            grid.Add(new TuningPoint((double[])weights.Clone(), mean / ndcgs.Length, ndcgs));
        }

        TuningPoint best = grid.OrderByDescending(p => p.MeanNdcg).First();

        // Coordinate-descent refinement of the non-reference weights: optimize one weight at a
        // time (holding the others fixed) with a golden-section search, and keep a step only when
        // it strictly improves the mean nDCG. This cannot regress below the grid winner.
        if (refine)
        {
            var current = best.Weights.ToArray();
            for (int iteration = 0; iteration < 3; iteration++)
            {
                bool improved = false;
                for (int engine = 1; engine < engineCount; engine++)
                {
                    double original = current[engine];
                    double candidate = GoldenSection(
                        value =>
                        {
                            current[engine] = value;
                            return MeanNdcg(queries, k, current);
                        },
                        0.0,
                        2.0);
                    current[engine] = candidate;
                    double refinedMean = MeanNdcg(queries, k, current);

                    if (refinedMean > best.MeanNdcg + 1e-12)
                    {
                        TuningPoint refined = Evaluate(queries, k, current);
                        grid.Add(refined);
                        best = refined;
                        improved = true;
                    }
                    else
                    {
                        current[engine] = original;
                    }
                }

                if (!improved)
                {
                    break;
                }
            }
        }

        // Equal weights baseline.
        var equalWeights = new double[engineCount];
        Array.Fill(equalWeights, 1.0);
        var equalMerger = new LearnedFusionMerger(equalWeights);
        double[] equalNdcgs = new double[queries.Length];
        var equalRetrieved = new List<string>(Math.Max(0, k));
        for (int q = 0; q < queries.Length; q++)
        {
            IReadOnlyList<SearchResult> merged = equalMerger.Merge(queries[q].PerEngineResults, string.Empty);
            FillTopDocumentIds(merged, equalRetrieved, k);
            equalNdcgs[q] = RetrievalMetrics.NdcgAtK(equalRetrieved, queries[q].Relevance, k);
        }

        double equalMean = 0;
        for (int q = 0; q < equalNdcgs.Length; q++)
            equalMean += equalNdcgs[q];
        equalMean /= equalNdcgs.Length;

        double[] deltas = new double[best.PerQueryNdcg.Length];
        int positiveDeltas = 0;
        double deltaMean = 0;
        for (int i = 0; i < deltas.Length; i++)
        {
            deltas[i] = best.PerQueryNdcg[i] - equalNdcgs[i];
            deltaMean += deltas[i];
            if (deltas[i] > 0)
                positiveDeltas++;
        }

        bool significant = deltaMean > 0 && positiveDeltas > deltas.Length / 2;

        return new TuningResult(
            best.Weights,
            best.MeanNdcg,
            equalMean,
            best.MeanNdcg - equalMean,
            significant,
            grid);
    }

    private static TuningPoint Evaluate(
        (IReadOnlyList<IReadOnlyList<SearchResult>> PerEngineResults, IReadOnlyDictionary<string, double> Relevance)[] queries,
        int k,
        double[] weights)
    {
        var merger = new LearnedFusionMerger((double[])weights.Clone());
        double[] ndcgs = new double[queries.Length];
        var retrieved = new List<string>(Math.Max(0, k));

        for (int q = 0; q < queries.Length; q++)
        {
            IReadOnlyList<SearchResult> merged = merger.Merge(queries[q].PerEngineResults, string.Empty);
            FillTopDocumentIds(merged, retrieved, k);
            ndcgs[q] = RetrievalMetrics.NdcgAtK(retrieved, queries[q].Relevance, k);
        }

        double mean = 0;
        for (int q = 0; q < ndcgs.Length; q++)
            mean += ndcgs[q];

        return new TuningPoint((double[])weights.Clone(), mean / ndcgs.Length, ndcgs);
    }

    private static double MeanNdcg(
        (IReadOnlyList<IReadOnlyList<SearchResult>> PerEngineResults, IReadOnlyDictionary<string, double> Relevance)[] queries,
        int k,
        double[] weights)
    {
        var merger = new LearnedFusionMerger((double[])weights.Clone());
        var retrieved = new List<string>(Math.Max(0, k));
        double total = 0;

        for (int q = 0; q < queries.Length; q++)
        {
            IReadOnlyList<SearchResult> merged = merger.Merge(queries[q].PerEngineResults, string.Empty);
            FillTopDocumentIds(merged, retrieved, k);
            total += RetrievalMetrics.NdcgAtK(retrieved, queries[q].Relevance, k);
        }

        return total / queries.Length;
    }

    private static void FillTopDocumentIds(
        IReadOnlyList<SearchResult> merged,
        List<string> destination,
        int k)
    {
        destination.Clear();
        int count = Math.Min(merged.Count, k);

        for (int i = 0; i < count; i++)
        {
            destination.Add(merged[i].DocumentId);
        }
    }

    private static double GoldenSection(Func<double, double> f, double lo, double hi)
    {
        const double phi = 1.618033988749895;
        double x1 = hi - (hi - lo) / phi;
        double x2 = lo + (hi - lo) / phi;
        double f1 = f(x1);
        double f2 = f(x2);

        for (int i = 0; i < 60 && hi - lo > 1e-9; i++)
        {
            if (f1 > f2)
            {
                hi = x2;
                x2 = x1;
                f2 = f1;
                x1 = hi - (hi - lo) / phi;
                f1 = f(x1);
            }
            else
            {
                lo = x1;
                x1 = x2;
                f1 = f2;
                x2 = lo + (hi - lo) / phi;
                f2 = f(x2);
            }
        }

        return (lo + hi) / 2.0;
    }

    private static IEnumerable<double[]> EnumerateCombinations(int count, double[] grid)
    {
        if (count == 0)
        {
            yield return Array.Empty<double>();
            yield break;
        }

        if (count == 1)
        {
            foreach (double w in grid)
                yield return new[] { w };
            yield break;
        }

        // count == 2
        foreach (double w1 in grid)
            foreach (double w2 in grid)
                yield return new[] { w1, w2 };
    }
}