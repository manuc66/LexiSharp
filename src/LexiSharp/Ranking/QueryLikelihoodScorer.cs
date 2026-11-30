using LexiSharp.Core;

namespace LexiSharp.Ranking;

/// <summary>
/// Query likelihood retrieval model with Jelinek-Mercer smoothing, a probabilistic
/// language-model alternative to BM25.
/// </summary>
/// <remarks>
/// <c>score(q, d) = Σ_t log P(t | d)</c> where
/// <c>P(t | d) = (1 − λ) · tf(t, d) / |d| + λ · cf(t) / C</c>.
/// The mixture weight <c>λ</c> interpolates between the document language model and the
/// collection model; values around <c>0.1–0.3</c> behave well in practice. Scores are
/// log-probabilities (negative for matching documents); a document sharing no term with
/// the query scores exactly <c>0</c>, so the engine's « score 0 means no match » rule applies.
/// </remarks>
public sealed class QueryLikelihoodScorer : ITermOverlapScorer, IQueryPlannableScorer, IScoreExplainer
{
    private readonly double _lambda;

    /// <param name="lambda">Collection-model weight in <c>(0, 1]</c>. Closer to 0 ⇒ smoother, more dependent on document.</param>
    public QueryLikelihoodScorer(double lambda = 0.2)
    {
        if (double.IsNaN(lambda) || lambda is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(lambda), lambda, "lambda must be finite and within (0, 1].");

        _lambda = lambda;
    }

    /// <inheritdoc />
    public string Name => "QueryLikelihood";

    /// <inheritdoc />
    public double Score(string documentId, IReadOnlyList<string> queryTerms, IReadOnlyTextIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(queryTerms);

        int documentLength = index.DocumentLength(documentId);
        long collectionTokens = index.CorpusTokenCount;

        if (documentLength == 0 || collectionTokens == 0)
            return 0;

        double score = 0;
        bool sharesTerm = false;

        // Indexed loop over the IReadOnlyList<string> interface: a foreach would box the
        // enumerator once per scored document.
        var terms = queryTerms is DistinctTermList ? queryTerms : TermDeduplicator.Distinct(queryTerms);

        for (int i = 0; i < terms.Count; i++)
        {
            string term = terms[i];
            int tf = index.TermFrequency(documentId, term);
            int cf = index.CorpusFrequency(term);

            // Terms unseen in the whole corpus carry no information.
            if (cf == 0)
                continue;

            if (tf > 0)
                sharesTerm = true;

            double documentProbability = (double)tf / documentLength;
            double collectionProbability = (double)cf / collectionTokens;

            double probability = ((1.0 - _lambda) * documentProbability) + (_lambda * collectionProbability);
            score += Math.Log(probability);
        }

        // Honor the "score 0 means no match" convention used by the search engine.
        return sharesTerm ? score : 0;
    }

    ISearchQueryPlan IQueryPlannableScorer.CreatePlan(IReadOnlyList<string> queryTerms, IReadOnlyTextIndex index)
    {
        ArgumentNullException.ThrowIfNull(queryTerms);
        ArgumentNullException.ThrowIfNull(index);

        return new QueryLikelihoodQueryPlan(queryTerms, index, _lambda);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Each term contributes its log-probability <c>log P(t | d)</c>, including query terms the
    /// document does not contain (their contribution is the smoothed collection probability).
    /// Because the engine treats a document sharing no term as a non-match (score <c>0</c>),
    /// <see cref="ScoreExplanation.TotalScore"/> follows that convention while the per-term
    /// contributions still expose the raw probabilities. Language models apply no length
    /// normalization beyond <c>P(t | d)</c>, so <see cref="ScoreExplanation.LengthNormalization"/>
    /// is <c>1</c>.
    /// </remarks>
    public ScoreExplanation Explain(string documentId, IReadOnlyList<string> queryTerms, IReadOnlyTextIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(queryTerms);

        int documentLength = index.DocumentLength(documentId);
        long collectionTokens = index.CorpusTokenCount;
        double averageLength = index.AverageDocumentLength;
        double lengthRatio = averageLength > 0 ? documentLength / averageLength : 0;

        var contributions = new List<TermContribution>();
        double sum = 0;
        bool sharesTerm = false;

        if (documentLength > 0 && collectionTokens > 0)
        {
            var terms = queryTerms is DistinctTermList ? queryTerms : TermDeduplicator.Distinct(queryTerms);

            for (int i = 0; i < terms.Count; i++)
            {
                string term = terms[i];
                int cf = index.CorpusFrequency(term);

                // Terms unseen in the whole corpus carry no information.
                if (cf == 0)
                    continue;

                int tf = index.TermFrequency(documentId, term);

                if (tf > 0)
                    sharesTerm = true;

                double documentProbability = (double)tf / documentLength;
                double collectionProbability = (double)cf / collectionTokens;
                double probability = ((1.0 - _lambda) * documentProbability) + (_lambda * collectionProbability);
                double contribution = Math.Log(probability);

                contributions.Add(new TermContribution(
                    term, tf, index.DocumentFrequency(term), InverseDocumentFrequency: 0, contribution));
                sum += contribution;
            }
        }

        return new ScoreExplanation(
            documentId,
            Name,
            sharesTerm ? sum : 0,
            documentLength,
            averageLength,
            lengthRatio,
            LengthNormalization: 1.0,
            contributions,
            new Dictionary<string, double> { ["lambda"] = _lambda });
    }

    private sealed class QueryLikelihoodQueryPlan : ISearchQueryPlan
    {
        private readonly IReadOnlyTextIndex _index;
        private readonly string[] _terms;
        private readonly double[] _collectionProbability;
        private readonly double _lambda;

        /// <summary>
        /// One resolved cursor per retained term, when the index can resolve a term once. This plan
        /// asks the same terms at every candidate, and resolving a term is the term table's binary
        /// search — 69% of the look-up, measured — so the cursors keep it from being paid once per
        /// candidate. Null when the index cannot, and then the plan asks per document.
        /// </summary>
        private readonly ITermCursor?[]? _cursors;

        public QueryLikelihoodQueryPlan(IReadOnlyList<string> queryTerms, IReadOnlyTextIndex index, double lambda)
        {
            _index = index;
            _lambda = lambda;

            long collectionTokens = index.CorpusTokenCount;

            // Query likelihood has no query-frequency mode: like its Score and Explain paths, the
            // plan scores each distinct query term once. The engine deliberately hands plans the
            // raw list so scorers that *do* count repetitions can, which makes this deduplication
            // part of the scorer's policy rather than something the plan may omit.
            var distinctTerms = queryTerms is DistinctTermList
                ? queryTerms
                : TermDeduplicator.Distinct(queryTerms);

            int retained = 0;
            var terms = new string[distinctTerms.Count];
            var probabilities = new double[distinctTerms.Count];

            foreach (var term in distinctTerms)
            {
                // Terms unseen in the whole corpus carry no information.
                int cf = index.CorpusFrequency(term);
                if (cf == 0 || collectionTokens == 0)
                    continue;

                terms[retained] = term;
                probabilities[retained] = (double)cf / collectionTokens;
                retained++;
            }

            if (retained < distinctTerms.Count)
            {
                Array.Resize(ref terms, retained);
                Array.Resize(ref probabilities, retained);
            }

            _terms = terms;
            _collectionProbability = probabilities;

            if (index is ITermCursorIndex cursorIndex)
            {
                var cursors = new ITermCursor?[terms.Length];
                bool resolved = true;

                for (int i = 0; i < terms.Length; i++)
                {
                    cursors[i] = cursorIndex.ResolveTerm(terms[i]);
                    resolved &= cursors[i] is not null;
                }

                // Only when every term resolved. A plan that fell back mid-loop would mix two paths
                // for one document, and the slower path whole is easier to reason about than either.
                _cursors = resolved ? cursors : null;
            }
        }

        /// <inheritdoc />
        public double Score(string documentId)
        {
            int documentLength = _index.DocumentLength(documentId);

            if (documentLength == 0)
                return 0;

            double score = 0;
            bool sharesTerm = false;

            for (int i = 0; i < _terms.Length; i++)
            {
                int tf = _cursors is null
                    ? _index.TermFrequency(documentId, _terms[i])
                    // The cursors were kept only when every term resolved, so a non-null array has
                    // one in every slot: all of them, or none and the read above took the other path.
                    // The `!` is that, and it stays because this is the per-term-per-document loop.
                    : _cursors[i]!.Frequency(documentId);

                if (tf > 0)
                    sharesTerm = true;

                double documentProbability = (double)tf / documentLength;
                double probability =
                    ((1.0 - _lambda) * documentProbability) + (_lambda * _collectionProbability[i]);
                score += Math.Log(probability);
            }

            // Honor the "score 0 means no match" convention used by the search engine.
            return sharesTerm ? score : 0;
        }
    }
}