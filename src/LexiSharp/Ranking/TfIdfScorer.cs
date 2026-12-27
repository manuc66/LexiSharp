using LexiSharp.Core;

namespace LexiSharp.Ranking;

/// <summary>
/// Classic TF-IDF relevance. A document matches when it contains at least one query term;
/// rare terms are weighted more than common ones.
/// </summary>
/// <remarks>
/// <c>score(t, d) = tf(t, d) * idf(t)</c> with
/// <c>idf(t) = log((N + 1) / (df(t) + 1)) + 1</c>.
/// This smoothed variant guarantees a positive idf, so a score of 0 truly means « no match ».
/// </remarks>
public sealed class TfIdfScorer : ITermOverlapScorer, IQueryPlannableScorer, IScoreExplainer, IQueryTermStatistics, IScoreBoundScorer
{
    /// <inheritdoc />
    public string Name => "TF-IDF";

    /// <inheritdoc />
    public IReadOnlyList<QueryTermStatistic> DescribeTerms(IReadOnlyList<string> terms, IReadOnlyTextIndex index) =>
        TermStatistics.Describe(terms, index, TermStatistics.SmoothedIdf);

    /// <inheritdoc />
    /// <remarks>
    /// TF-IDF has no length normalization, so the bound is the term's largest frequency times its
    /// idf. The document length the index reports is unused by the formula and therefore unused here.
    /// </remarks>
    bool IScoreBoundScorer.TryGetQueryBound(
        IReadOnlyList<string> queryTerms,
        IReadOnlyTextIndex index,
        out QueryScoreBound bound)
    {
        ArgumentNullException.ThrowIfNull(queryTerms);
        ArgumentNullException.ThrowIfNull(index);

        int documentCount = index.StatisticDocumentCount;

        if (documentCount == 0)
        {
            bound = new QueryScoreBound(Name, 0, Array.Empty<TermScoreBound>());

            return true;
        }

        var terms = queryTerms is DistinctTermList
            ? queryTerms
            : TermDeduplicator.Distinct(queryTerms);

        var entries = new TermScoreBound[terms.Count];
        double total = 0;

        for (int i = 0; i < terms.Count; i++)
        {
            string term = terms[i];
            int df = index.DocumentFrequency(term);

            if (df <= 0)
            {
                entries[i] = new TermScoreBound(term, 0, 0, 0, 0, 0);
                continue;
            }

            if (!index.TryGetTermFrequencyBound(term, out TermFrequencyBound frequencies) ||
                frequencies.MaxFrequency <= 0)
            {
                bound = default;

                return false;
            }

            double idf = Math.Log((documentCount + 1.0) / (df + 1.0)) + 1.0;
            double contribution = frequencies.MaxFrequency * idf;

            entries[i] = new TermScoreBound(
                term,
                df,
                frequencies.MaxFrequency,
                frequencies.MinDocumentLength,
                idf,
                contribution);

            total += contribution;
        }

        bound = new QueryScoreBound(Name, total, entries);

        return true;
    }

    /// <inheritdoc />
    public double Score(string documentId, IReadOnlyList<string> queryTerms, IReadOnlyTextIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(queryTerms);

        int documentCount = index.StatisticDocumentCount;

        if (documentCount == 0)
            return 0;

        double score = 0;

        // Indexed loop over the IReadOnlyList<string> interface: a foreach would box the
        // enumerator once per scored document.
        var terms = queryTerms is DistinctTermList ? queryTerms : TermDeduplicator.Distinct(queryTerms);

        for (int i = 0; i < terms.Count; i++)
        {
            string term = terms[i];
            int tf = index.TermFrequency(documentId, term);

            if (tf == 0)
                continue;

            int df = index.DocumentFrequency(term);

            double idf = Math.Log((documentCount + 1.0) / (df + 1.0)) + 1.0;
            score += tf * idf;
        }

        return score;
    }

    ISearchQueryPlan IQueryPlannableScorer.CreatePlan(IReadOnlyList<string> queryTerms, IReadOnlyTextIndex index)
    {
        ArgumentNullException.ThrowIfNull(queryTerms);
        ArgumentNullException.ThrowIfNull(index);

        return new TfIdfQueryPlan(queryTerms, index);
    }

    /// <inheritdoc />
    /// <remarks>
    /// TF-IDF applies no document-length normalization, so
    /// <see cref="ScoreExplanation.LengthNormalization"/> is always <c>1</c>. Terms absent from
    /// the document are omitted, and <see cref="ScoreExplanation.TotalScore"/> always equals
    /// <see cref="Score"/> for the same inputs.
    /// </remarks>
    public ScoreExplanation Explain(string documentId, IReadOnlyList<string> queryTerms, IReadOnlyTextIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(queryTerms);

        int documentCount = index.StatisticDocumentCount;
        int documentLength = index.DocumentLength(documentId);
        double averageLength = index.AverageDocumentLength;
        double lengthRatio = averageLength > 0 ? documentLength / averageLength : 0;

        var contributions = new List<TermContribution>();
        double total = 0;

        if (documentCount > 0)
        {
            var terms = queryTerms is DistinctTermList ? queryTerms : TermDeduplicator.Distinct(queryTerms);

            for (int i = 0; i < terms.Count; i++)
            {
                string term = terms[i];
                int tf = index.TermFrequency(documentId, term);

                if (tf == 0)
                    continue;

                int df = index.DocumentFrequency(term);
                double idf = Math.Log((documentCount + 1.0) / (df + 1.0)) + 1.0;
                double termScore = tf * idf;

                contributions.Add(new TermContribution(term, tf, df, idf, termScore));
                total += termScore;
            }
        }

        return new ScoreExplanation(
            documentId,
            Name,
            total,
            documentLength,
            averageLength,
            lengthRatio,
            LengthNormalization: 1.0,
            contributions,
            new Dictionary<string, double>());
    }

    private sealed class TfIdfQueryPlan : IAccumulatingQueryPlan
    {
        private readonly IReadOnlyTextIndex _index;
        private readonly string[] _terms;
        private readonly double[] _idf;

        public TfIdfQueryPlan(IReadOnlyList<string> queryTerms, IReadOnlyTextIndex index)
        {
            _index = index;

            // TF-IDF has no query-frequency weighting: Score deduplicates the terms, so the plan
            // must too, or a clean query and the same query with a word repeated score differently
            // through the engine. The engine hands plans the raw list so a scorer that does count
            // occurrences (BM25's QueryTermWeighting.QueryFrequency) can; this scorer does not.
            IReadOnlyList<string> terms = queryTerms is DistinctTermList
                ? queryTerms
                : TermDeduplicator.Distinct(queryTerms);

            _terms = new string[terms.Count];
            _idf = new double[terms.Count];

            int documentCount = index.StatisticDocumentCount;

            for (int i = 0; i < terms.Count; i++)
            {
                string term = terms[i];
                _terms[i] = term;

                if (documentCount == 0)
                    continue;

                int df = index.DocumentFrequency(term);
                _idf[i] = Math.Log((documentCount + 1.0) / (df + 1.0)) + 1.0;
            }
        }

        /// <inheritdoc />
        public double Score(string documentId)
        {
            double score = 0;

            for (int i = 0; i < _terms.Length; i++)
            {
                int tf = _index.TermFrequency(documentId, _terms[i]);

                if (tf == 0)
                    continue;

                score += tf * _idf[i];
            }

            return score;
        }

        /// <inheritdoc />
        /// <remarks>
        /// TF-IDF applies no length normalization, so a document's contribution depends on its term
        /// frequency alone and the accumulation loop has nothing to carry but the idf.
        /// </remarks>
        /// <inheritdoc />
        public bool TryAccumulate(IAccumulatingIndex index, ScoreAccumulator accumulator) =>
            TryAccumulateGated(index, accumulator, eligibility: null);

        /// <inheritdoc />
        public bool TryAccumulateGated(
            IAccumulatingIndex index, ScoreAccumulator accumulator, OrdinalEligibility? eligibility)
        {
            if (_index.Count == 0)
                return false;

            for (int i = 0; i < _terms.Length; i++)
                index.AccumulateGated(new TfIdfWeight(_terms[i], _idf[i]), accumulator, eligibility);

            return true;
        }

        /// <inheritdoc />
        /// <inheritdoc />
        public bool TryScoreDocuments(IPostingArrayIndex index, IDocumentScoreSink sink) =>
            TryScoreDocumentsGated(index, sink, eligibility: null);

        public bool TryScoreDocumentsGated(IPostingArrayIndex index, IDocumentScoreSink sink, OrdinalEligibility? eligibility)
        {
            if (_index.Count == 0 || index.LengthsByOrdinal is not { } lengths)
                return false;

            var weights = new TfIdfWeight[_terms.Length];
            var postings = new PostingArrays[_terms.Length];

            for (int i = 0; i < _terms.Length; i++)
            {
                weights[i] = new TfIdfWeight(_terms[i], _idf[i]);

                if (!index.TryResolvePostingArrays(_terms[i], out postings[i]))
                    postings[i] = PostingArrays.Empty;
            }

            DocumentAtATime.Score(weights, postings, lengths, sink, eligibility);

            return true;
        }
    }

    private readonly struct TfIdfWeight(string term, double idf) : IPostingWeight
    {
        public string Term => term;

        public double Weight(int termFrequency, int documentLength) => termFrequency * idf;
    }
}