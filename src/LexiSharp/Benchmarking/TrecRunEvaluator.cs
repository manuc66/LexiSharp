using LexiSharp.Core;
using LexiSharp.Ranking;

namespace LexiSharp.Benchmarking;

/// <summary>
/// Scores an external TREC run against labeled queries with the same metric, tie-aware and
/// per-query code <see cref="CorpusBenchmark"/> and <see cref="RetrievalEvaluator"/> use.
/// </summary>
/// <remarks>
/// This is the comparison seam with the Python/Java IR ecosystem: a run written by PyTerrier,
/// Anserini, Lucene or any other tool is scored here under this library's metric conventions —
/// including the reader's tie-break and the exact tie-aware nDCG interval — instead of comparing
/// numbers computed by two different metric stacks. Timing fields are zero because a recorded
/// run carries no latency.
/// </remarks>
public static class TrecRunEvaluator
{
    /// <summary>
    /// Evaluates <paramref name="run"/> over <paramref name="queries"/> at depth <paramref name="topK"/>.
    /// </summary>
    /// <param name="run">The external run.</param>
    /// <param name="queries">The labeled queries; queries without judgments are skipped, as everywhere else.</param>
    /// <param name="topK">Retrieval and measurement depth. Must be positive.</param>
    /// <param name="ndcgGain">nDCG gain convention for graded judgments.</param>
    /// <param name="name">Display name carried by the result; defaults to <c>"external run"</c>.</param>
    /// <returns>The result in the same shape a benchmark configuration produces.</returns>
    public static BenchmarkConfigResult Evaluate(
        TrecRun run,
        IEnumerable<BenchmarkQuery> queries,
        int topK = 10,
        NdcgGain ndcgGain = NdcgGain.Exponential,
        string name = "external run")
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(queries);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (topK <= 0)
            throw new ArgumentOutOfRangeException(nameof(topK), topK, "topK must be positive.");

        double ndcg = 0, map = 0, mrr = 0, recall = 0, precision = 0, f1 = 0;
        int judged = 0;
        var perQuery = new List<BenchmarkQueryResult>();

        foreach (BenchmarkQuery query in queries)
        {
            if (query.RelevantDocumentIds.Count == 0)
                continue;

            IReadOnlyList<TrecRunEntry> ranking = run.RankingFor(query.Id);
            IReadOnlyList<SearchResult> rankedResults = ToResults(ranking);

            IReadOnlyList<SearchResult> page = rankedResults.Count > topK
                ? rankedResults.Take(topK).ToArray()
                : rankedResults;

            var retrievedIds = new List<string>(page.Count);
            var retrievedScores = new List<double>(page.Count);

            foreach (SearchResult result in page)
            {
                retrievedIds.Add(result.DocumentId);
                retrievedScores.Add(result.Score);
            }

            double queryNdcg = RetrievalMetrics.NdcgAtK(retrievedIds, query.GradedRelevance, topK, ndcgGain);
            double queryMap = RetrievalMetrics.AveragePrecisionAtK(retrievedIds, query.RelevantDocumentIds, topK);
            double queryMrr = RetrievalMetrics.ReciprocalRankAtK(retrievedIds, query.RelevantDocumentIds, topK);
            double queryRecall = RetrievalMetrics.RecallAtK(retrievedIds, query.RelevantDocumentIds, topK);
            double queryPrecision = RetrievalMetrics.PrecisionAtK(retrievedIds, query.RelevantDocumentIds, topK);
            double queryF1 = RetrievalMetrics.F1AtK(retrievedIds, query.RelevantDocumentIds, topK);

            ndcg += queryNdcg;
            map += queryMap;
            mrr += queryMrr;
            recall += queryRecall;
            precision += queryPrecision;
            f1 += queryF1;
            judged++;

            // A run file does not say whether it was written at its producer's full depth, so the
            // profile takes the conservative reading: a list ending at the cut may be truncated.
            var discrimination = QueryDiscrimination.Measure(rankedResults, topK, complete: false);

            TieAwareMetric? tieAware = discrimination.CutStraddled
                ? null
                : RetrievalMetrics.TieAwareNdcgAtK(rankedResults, query.GradedRelevance, topK, ndcgGain);

            perQuery.Add(new BenchmarkQueryResult(
                query.Id,
                query.Text,
                new BenchmarkMetrics(queryNdcg, queryMap, queryMrr, queryRecall, queryPrecision, queryF1),
                retrievedIds,
                FirstRelevantRank(retrievedIds, query.RelevantDocumentIds),
                retrievedScores)
            {
                Discrimination = discrimination,
                TieAwareNdcg = tieAware,
            });
        }

        return new BenchmarkConfigResult(
            name,
            new BenchmarkMetrics(
                NdcgAtK: judged == 0 ? 0 : ndcg / judged,
                MapAtK: judged == 0 ? 0 : map / judged,
                MrrAtK: judged == 0 ? 0 : mrr / judged,
                RecallAtK: judged == 0 ? 0 : recall / judged,
                PrecisionAtK: judged == 0 ? 0 : precision / judged,
                F1AtK: judged == 0 ? 0 : f1 / judged),
            TotalMilliseconds: 0,
            MillisecondsPerQuery: 0,
            JudgedQueries: judged)
        {
            PerQuery = perQuery,
            TieAware = TieAwareSummary.Of(perQuery),
        };
    }

    private static IReadOnlyList<SearchResult> ToResults(IReadOnlyList<TrecRunEntry> ranking)
    {
        if (ranking.Count == 0)
            return Array.Empty<SearchResult>();

        var results = new SearchResult[ranking.Count];

        for (int i = 0; i < ranking.Count; i++)
        {
            TrecRunEntry entry = ranking[i];
            results[i] = new SearchResult(
                entry.DocumentId, entry.Score, new SearchDocument(entry.DocumentId, string.Empty));
        }

        return results;
    }

    private static int? FirstRelevantRank(
        IReadOnlyList<string> retrievedIds,
        IReadOnlyCollection<string> relevantIds)
    {
        var relevant = new HashSet<string>(relevantIds, StringComparer.Ordinal);

        for (int i = 0; i < retrievedIds.Count; i++)
        {
            if (relevant.Contains(retrievedIds[i]))
                return i + 1;
        }

        return null;
    }
}
