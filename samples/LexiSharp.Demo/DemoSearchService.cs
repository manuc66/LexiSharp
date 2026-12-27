using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Encodings.Web;
using LexiSharp;
using LexiSharp.Core;
using LexiSharp.Embeddings;
using LexiSharp.Expansion;
using LexiSharp.Highlighting;
using LexiSharp.Hybrid;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using LexiSharp.StaticEmbeddings;
using System.Linq;

namespace LexiSharp.Demo;

/// <summary>
/// Builds five retrieval strategies over the same corpus and exposes a comparison API:
/// <list type="bullet">
///   <item>lexical — plain BM25;</item>
///   <item>semantic — BM25 over an index whose documents were widened with PPMI-derived terms;</item>
///   <item>dense — cosine similarity over deterministic hashing embeddings;</item>
///   <item>hybrid — lexical, semantic and dense fused by reciprocal rank fusion;</item>
///   <item>rerank — the hybrid shortlist reordered by a query-term-overlap scorer.</item>
/// </list>
/// Every lane reuses an existing LexiSharp piece; the demo only wires them together.
/// </summary>
public sealed class DemoSearchService : IDisposable
{
    private readonly ITokenizer _tokenizer;
    private readonly IEmbeddingProvider _embedder;
    private readonly string _denseLabel;
    private readonly string _denseDescription;
    private readonly string _mmrDescription;
    private readonly IReadOnlyList<DemoCorpusQuery> _evaluationQueries;
    private readonly ISpanTokenizer? _spanTokenizer;
    private readonly LexiSharpIndex<SearchDocument> _lexical;
    private readonly LexiSharpIndex<SearchDocument> _semantic;
    private readonly InMemoryVectorSearchEngine _dense;
    private readonly HybridTextSearchEngine _hybrid;
    private readonly RerankedTextSearchEngine _rerank;
    private readonly IReranker _rerankReranker;
    private readonly ReformulatingTextSearchEngine _reformulate;
    private readonly RerankedTextSearchEngine _mmr;
    private readonly IReranker _mmrReranker;
    private readonly RerankedTextSearchEngine _cascade;
    private readonly IReranker _cascadeReranker;
    private readonly ContextualExpansionSearchEngine _contextual;
    private readonly HybridTextSearchEngine _bayesian;
    private readonly QueryFeedbackHistory _globalFeedbackHistory;
    private readonly FeedbackAwareTextSearchEngine _feedbackGlobal;
    private readonly ConcurrentDictionary<string, QueryFeedbackHistory> _sessionFeedbackHistories = new(StringComparer.Ordinal);

    /// <summary>
    /// The same corpus, served from a committed segment store rather than from memory.
    /// </summary>
    /// <remarks>
    /// This lane exists to make one claim visible: the page a store serves is the page the in-memory
    /// index serves, bit for bit, and the difference is latency. It is the property the whole segment
    /// design rests on, and it has only ever been asserted against synthetic corpora — this is the
    /// first place it is checked on a real one, beside the lane it has to match.
    /// </remarks>
    private readonly SegmentedTextIndex _segment;
    private readonly RankedTextSearchEngine _segmentEngine;
    private readonly string _segmentDirectory;
    private bool _disposed;

    /// <summary>What the segment lane cost to build, commit and reopen, in milliseconds.</summary>
    private readonly DemoSegmentCost _segmentCost;

    /// <summary>Indexes <paramref name="corpus"/> and builds the five lanes over it.</summary>
    /// <param name="corpus">
    /// The documents every lane is built over. The built-in corpus makes the demo run from a fresh
    /// clone; a BEIR corpus puts the same five lanes on data at a realistic scale.
    /// </param>
    /// <param name="segmentation">
    /// How a non-word character inside a word is treated. One tokenizer serves all five lanes on
    /// purpose: segmentation changes document frequencies, and document frequencies change every
    /// score that weights a term, so a comparison across two segmentations would not be a
    /// comparison of ranking strategies.
    /// </param>
    /// <param name="embeddingProvider">
    /// Optional dense provider. When omitted the demo uses the deterministic hashing embedder so it
    /// runs with no model; pass a <c>StaticEmbeddingModel</c> or any <c>IEmbeddingProvider</c> to
    /// replace it for the dense, hybrid, MMR and cascade lanes without touching the rest.
    /// </param>
    public DemoSearchService(
        DemoCorpusSet corpus,
        WordSegmentation segmentation,
        IEmbeddingProvider? embeddingProvider = null)
    {
        ArgumentNullException.ThrowIfNull(corpus);

        // Stop-word removal keeps the corpus-derived associations meaningful: without it,
        // words like "the" or "with" co-occur with everything and act as noisy bridges.
        //
        // The segmentation is not cosmetic. Under Flat a separator always ends a word, so "1,000"
        // indexes as the term "000" — measured on the SciFact corpus, that term carried 19.3% of
        // the top score for the query "1,000 genomes project" — and "don't" indexes as "don".
        // The cost is not measured: enabling it takes the scan off the bulk ASCII skip.
        _tokenizer = new Tokenizer(new TokenizerOptions
        {
            RemoveStopWords = true,
            WordSegmentation = segmentation,
        });

        _spanTokenizer = _tokenizer as ISpanTokenizer;

        IReadOnlyList<SearchDocument> documents = corpus.Documents;
        _evaluationQueries = corpus.EvaluationQueries ?? [];
        var expander = PmiTermExpander.LearnFrom(documents, _tokenizer);

        _lexical = new LexiSharpIndex<SearchDocument>(options => options.Tokenizer = _tokenizer);
        _semantic = new LexiSharpIndex<SearchDocument>(options =>
        {
            options.Tokenizer = _tokenizer;
            options.TermExpander = expander;
        });

        _lexical.AddRange(documents);
        _semantic.AddRange(documents);

        // No model by default: the deterministic hashing provider makes the dense lane work offline.
        // A caller that passes a provider (for example StaticEmbeddingModel) swaps only the vectors.
        _embedder = embeddingProvider ?? new HashingEmbeddingProvider(512, _tokenizer);
        string providerName = _embedder switch
        {
            StaticEmbeddingModel staticModel => staticModel.Name,
            HashingEmbeddingProvider hashing => hashing.Name,
            ITokenEmbeddingProvider named => named.Name,
            _ => _embedder.GetType().Name,
        };
        _denseLabel = embeddingProvider is null ? "Dense · hashing embedding" : $"Dense · {providerName}";
        _denseDescription = embeddingProvider is null
            ? "cosine over deterministic hashed vectors"
            : $"cosine over {providerName} embeddings";
        _mmrDescription = embeddingProvider is null
            ? "maximal marginal relevance over hashed embeddings"
            : $"maximal marginal relevance over {providerName} embeddings";

        _dense = new InMemoryVectorSearchEngine(_embedder);
        _dense.Index(documents);

        _hybrid = new HybridTextSearchEngine(
            new ITextSearchEngine[] { _lexical.Engine, _semantic.Engine, _dense },
            new ReciprocalRankFusionMerger(),
            sourceNames: new[] { "lexical", "semantic", "dense" });

        // Bayesian fusion lane: calibrate only on the selected corpus's own qrels. A corpus with
        // no judgements (or too few examples to fit both classes) is explicitly an RRF fallback.
        var labelledQueries = _evaluationQueries
            .Where(query => query.Relevance.Count > 0)
            .Select(query => (query.Text, Relevant: query.Relevance.Keys.ToArray()))
            .ToArray();

        if (labelledQueries.Length == 0)
        {
            _bayesian = _hybrid;
        }
        else
        {
            try
            {
                var calibrators = new List<CalibratedScoreConfidence>();

                foreach (var engine in new ITextSearchEngine[] { _lexical.Engine, _semantic.Engine, _dense })
                {
                    var examples = new List<(double Score, bool IsCorrect)>();

                    foreach (var (query, relevant) in labelledQueries)
                    {
                        var relevantSet = new HashSet<string>(relevant, StringComparer.Ordinal);
                        var hits = engine.Search(query, new SearchOptions(Limit: 5));

                        foreach (var hit in hits)
                            examples.Add((hit.Score, relevantSet.Contains(hit.DocumentId)));
                    }

                    calibrators.Add(CalibratedScoreConfidence.Fit(examples));
                }

                _bayesian = new HybridTextSearchEngine(
                    new ITextSearchEngine[] { _lexical.Engine, _semantic.Engine, _dense },
                    new BayesianFusionMerger(calibrators.ToArray()),
                    sourceNames: new[] { "lexical", "semantic", "dense" });
            }
            catch (ArgumentException)
            {
                _bayesian = _hybrid;
            }
        }

        _rerankReranker = new CrossEncoderReranker(new OverlapCrossEncoder(_tokenizer));
        _rerank = new RerankedTextSearchEngine(_hybrid, _rerankReranker);

        // Reformulation lane: try corrected variants of the query, fused by RRF.
        var vocabulary = documents.SelectMany(d => _tokenizer.Tokenize(d.Text)).Distinct(StringComparer.Ordinal).ToList();
        var corrector = new KeyboardAwareTermCorrector(vocabulary);
        _reformulate = new ReformulatingTextSearchEngine(_lexical.Engine, corrector, _tokenizer);

        // MMR lane: diversity-aware rerank of the hybrid shortlist. Without a supplied provider it
        // keeps the 256-dimension hashing vectors it has always used.
        IEmbeddingProvider mmrEmbedder = embeddingProvider ?? new HashingEmbeddingProvider(256, _tokenizer);
        var vectors = documents.ToDictionary(
            d => d.Id,
            d => mmrEmbedder.GetTextEmbeddingAsync(d.Text, EmbeddingUse.Passage).GetAwaiter().GetResult(),
            StringComparer.Ordinal);
        _mmrReranker = new MaximalMarginalRelevanceReranker(vectors, lambda: 0.5, limit: 6);
        _mmr = new RerankedTextSearchEngine(_hybrid, _mmrReranker);

        _cascadeReranker = new CascadeRerankPipeline(new IReranker[]
        {
            new CrossEncoderReranker(new OverlapCrossEncoder(_tokenizer)),
            new MaximalMarginalRelevanceReranker(vectors, lambda: 0.5, limit: 6),
        });
        _cascade = new RerankedTextSearchEngine(_hybrid, _cascadeReranker);

        _contextual = new ContextualExpansionSearchEngine(
            _lexical.Engine,
            new ContextualTermOverlapScorer(_tokenizer),
            _lexical.TextIndex,
            _tokenizer);

        // Feedback channels: a corpus-level (global) history shared by everyone, and per-session
        // histories that live only in memory for the lifetime of a browser session. Neither stores
        // anything beyond term counts and chosen document ids.
        _globalFeedbackHistory = new QueryFeedbackHistory(_tokenizer);
        _feedbackGlobal = new FeedbackAwareTextSearchEngine(_hybrid, _globalFeedbackHistory, maxBoost: 5.0);
        // The segment lane: the same documents, the same tokenizer, written to a segment, committed,
        // and reopened from disk. A caller of the demo sees the page it serves beside the lexical
        // lane's, which is the parity claim made visible rather than asserted.
        _segment = BuildSegmentStore(documents, _tokenizer, out DemoSegmentCost cost, out _segmentDirectory);
        _segmentCost = cost;

        try
        {
            _segmentEngine = new RankedTextSearchEngine(_segment, new Bm25Scorer(), _tokenizer);
            WarmUp(corpus);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Writes <paramref name="documents"/> to a segment store, commits it, reopens it from disk, and
    /// reports what each step cost.
    /// </summary>
    /// <remarks>
    /// The directory is per-process and deleted on exit: the lane's job is to demonstrate reading a
    /// corpus back from disk, not to persist it between runs. A caller that wants a store on disk
    /// commits it wherever it likes.
    /// </remarks>
    private static SegmentedTextIndex BuildSegmentStore(
        IReadOnlyList<SearchDocument> documents,
        ITokenizer tokenizer,
        out DemoSegmentCost cost,
        out string directory)
    {
        // A fresh directory per service, so two runs never read each other's segment. Ownership
        // passes to DemoSearchService, which disposes the reopened store and deletes the directory.
        directory = Path.Combine(
            Path.GetTempPath(),
            "lexisharp-demo-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(directory);
        SegmentedTextIndex? reopened = null;

        try
        {
            using var store = new SegmentedTextIndex(directory, tokenizer);

            // The tokenizer has to be the one the segments are written with: the dictionary holds
            // normalized terms, so a lookup is by the normalized form. Building the store with any
            // other tokenizer would serve a page that differs from the lexical lane's in a way nothing
            // here would notice.
            var addStarted = Stopwatch.StartNew();
            store.Index(documents);
            addStarted.Stop();

            var commitStarted = Stopwatch.StartNew();
            using var committed = store.Commit();
            commitStarted.Stop();

            var openStarted = Stopwatch.StartNew();

            // Reopen from the directory alone, the way a restart would, so the timing below is what a
            // process pays to have the corpus searchable again.
            reopened = new SegmentedTextIndex(directory, tokenizer);
            openStarted.Stop();

            cost = new DemoSegmentCost(
                addStarted.Elapsed.TotalMilliseconds,
                commitStarted.Elapsed.TotalMilliseconds,
                openStarted.Elapsed.TotalMilliseconds,
                committed.Count,
                committed.SegmentCount);

            return reopened;
        }
        catch
        {
            reopened?.Dispose();

            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);

            throw;
        }
    }

    /// <summary>What the segment lane cost, in milliseconds, and what it produced.</summary>
    /// <param name="IndexMs">Writing the corpus into the store's overlay.</param>
    /// <param name="CommitMs">Flushing the overlay and the tombstones into one segment on disk.</param>
    /// <param name="OpenMs">Reopening that segment from the directory, as a restart would.</param>
    /// <param name="Documents">Documents the committed segment holds.</param>
    /// <param name="Segments">Segments on disk afterwards; a commit keeps it at one.</param>
    private sealed record DemoSegmentCost(
        double IndexMs,
        double CommitMs,
        double OpenMs,
        int Documents,
        int Segments);

    /// <summary>The private directory owned by the segment lane; exposed to its lifetime tests.</summary>
    internal string SegmentDirectory => _segmentDirectory;

    /// <summary>Number of indexed documents.</summary>
    public int DocumentCount => _lexical.Count;

    /// <summary>Vector length of the dense lane's embedder.</summary>
    public int EmbeddingDimension => _embedder.Dimension;

    /// <summary>Human-readable name of the dense lane's embedder.</summary>
    public string EmbeddingProviderName => _embedder switch
    {
        StaticEmbeddingModel staticModel => staticModel.Name,
        HashingEmbeddingProvider hashing => hashing.Name,
        ITokenEmbeddingProvider named => named.Name,
        _ => _embedder.GetType().Name,
    };

    /// <summary>Model signature when the embedder publishes one, otherwise <c>null</c>.</summary>
    public string? EmbeddingSignature =>
        _embedder is IEmbeddingSignatureProvider signatureProvider ? signatureProvider.EmbeddingSignature : null;

    /// <summary>Releases the segment mappings and removes the demo's temporary store.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _segment.Dispose();

        if (Directory.Exists(_segmentDirectory))
            Directory.Delete(_segmentDirectory, recursive: true);

        _disposed = true;
    }

    /// <summary>What the segment lane cost to build, commit and reopen, in milliseconds.</summary>
    public DemoSegmentCostDto SegmentCost => new(
        _segmentCost.IndexMs,
        _segmentCost.CommitMs,
        _segmentCost.OpenMs,
        _segmentCost.Documents,
        _segmentCost.Segments);

    /// <summary>The segment lane's cost, for <c>/api/meta</c>.</summary>
    public sealed record DemoSegmentCostDto(
        double IndexMs,
        double CommitMs,
        double OpenMs,
        int Documents,
        int Segments);

    /// <summary>Prefix completions for the search box, ranked by document frequency.</summary>
    public IReadOnlyList<TermSuggestionDto> SuggestTerms(string prefix, int limit)
    {
        if (string.IsNullOrWhiteSpace(prefix))
            return Array.Empty<TermSuggestionDto>();

        return _lexical.SuggestTerms(prefix, Math.Clamp(limit, 1, 25))
            .Select(term => new TermSuggestionDto(term.Term, term.DocumentFrequency))
            .ToList();
    }

    /// <summary>Multi-word "did you mean" corrections for the search box.</summary>
    public IReadOnlyList<QuerySuggestionDto> SuggestQueries(string query, int limit)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<QuerySuggestionDto>();

        return _lexical.Suggest(
                query,
                new QuerySuggestionOptions { MaxSuggestions = Math.Clamp(limit, 1, 5) })
            .Select(suggestion => new QuerySuggestionDto(
                suggestion.Text,
                suggestion.Score,
                suggestion.Edits,
                suggestion.Corrections
                    .Select(correction => new TokenCorrectionDto(
                        correction.Original,
                        correction.Replacement,
                        correction.StartOffset,
                        correction.EndOffset,
                        correction.Edits))
                    .ToList()))
            .ToList();
    }

    /// <summary>Runs the strategies and returns their pages side by side, with their syntax mode.</summary>
    public CompareResponse Compare(string query, int limit, string? sessionId = null)
    {
        QueryFeatures features = QuerySyntax.Detect(query);
        bool hasSyntax = features != QueryFeatures.None;

        string Mode(bool usesDense) => hasSyntax && usesDense ? "plain" : "full";

        var lanes = new List<LaneResult>
        {
            Measure("lexical", "Lexical · BM25", "literal term match, length-normalized", Mode(false), () => LexicalHits(query, limit)),
            Measure("semantic", "Semantic · BM25 + PMI expansion", "documents carry corpus-derived related terms", Mode(false), () => SemanticHits(query, limit)),
            Measure("dense", _denseLabel, _denseDescription, Mode(true), () => DenseHits(query, limit)),
            Measure("hybrid", "Hybrid · RRF fusion", "lexical, semantic and dense fused by rank", Mode(true), () => HybridHits(query, limit)),
            Measure("rerank", "Hybrid + reranker", "query-term overlap reorders the hybrid shortlist", Mode(true), () => RerankHits(query, limit)),
            Measure("reformulate", "Reformulate · typo-tolerant", "query variants from a keyboard-aware corrector", Mode(false), () => ReformulateHits(query, limit)),
            Measure("mmr", "MMR · diversity", _mmrDescription, Mode(true), () => MmrHits(query, limit)),
            Measure("contextual", "Contextual · expansion", "multi-hop expansion guided by term overlap", Mode(false), () => ContextualHits(query, limit)),
            Measure("cascade", "Cascade · rerank+MMR", "overlap rerank then diversity pass", Mode(true), () => CascadeHits(query, limit)),
            Measure(
                "bayesian",
                ReferenceEquals(_bayesian, _hybrid) ? "Bayesian · RRF fallback" : "Bayesian · fusion",
                ReferenceEquals(_bayesian, _hybrid)
                    ? "calibration unavailable for this corpus; reciprocal-rank fusion fallback"
                    : "calibrated fusion of lexical, semantic and dense",
                Mode(true),
                () => BayesianHits(query, limit)),
            Measure("segment", "Segment · BM25 from disk", "the same BM25, served from a committed segment", Mode(false), () => SegmentHits(query, limit)),
            Measure("feedback-global", "Feedback · global history", "corpus-level learned preferences, shared by everyone", Mode(true), () => FeedbackHits(query, limit, _globalFeedbackHistory)),
        };

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            lanes.Add(Measure("feedback-session", "Feedback · session history", "per-browser ephemeral preferences, never persisted", Mode(true), () => FeedbackHits(query, limit, GetSessionHistory(sessionId!))));
        }

        var plainFallback = lanes
            .Where(l => l.SyntaxMode == "plain" && hasSyntax)
            .Select(l => l.Key)
            .ToList();

        return new CompareResponse(
            query,
            lanes,
            new QuerySyntaxDto(features.ToString(), hasSyntax, plainFallback));
    }

    /// <summary>
    /// Records that <paramref name="documentId"/> was chosen for <paramref name="query"/>, so a
    /// future similar query boosts it. <paramref name="global"/> selects the corpus-level history;
    /// otherwise the per-session history keyed by <paramref name="sessionId"/> is used.
    /// </summary>
    public void Learn(string query, string documentId, string? sessionId, bool global)
    {
        if (global || string.IsNullOrWhiteSpace(sessionId))
        {
            _feedbackGlobal.Learn(query, documentId);
            return;
        }

        GetSessionHistory(sessionId!).Record(query, documentId);
    }

    public IReadOnlyList<SearchMetricDto> EvaluateSearch()
    {
        var sums = new Dictionary<string, double>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var evaluated in _evaluationQueries.Where(query => query.Relevance.Count > 0))
        {
            var comparison = Compare(evaluated.Text, 5);

            foreach (var lane in comparison.Lanes)
            {
                var ids = lane.Hits.Select(h => h.Id).ToList();
                double ndcg = RetrievalMetrics.NdcgAtK(ids, evaluated.Relevance, 5);

                sums.TryGetValue(lane.Key, out double current);
                sums[lane.Key] = current + ndcg;

                counts.TryGetValue(lane.Key, out int c);
                counts[lane.Key] = c + 1;
            }
        }

        return sums
            .Select(kv => new SearchMetricDto(kv.Key, kv.Value / counts[kv.Key]))
            .OrderByDescending(m => m.NdcgAt5)
            .ToList();
    }

    private QueryFeedbackHistory GetSessionHistory(string sessionId) =>
        _sessionFeedbackHistories.GetOrAdd(sessionId, _ => new QueryFeedbackHistory(_tokenizer));

public sealed record SearchMetricDto(string Lane, double NdcgAt5);

    private IReadOnlyList<HitResult> FeedbackHits(string query, int limit, QueryFeedbackHistory history)
    {
        query = WithoutPhraseSyntax(query);
        var engine = history == _globalFeedbackHistory
            ? _feedbackGlobal
            : new FeedbackAwareTextSearchEngine(_hybrid, history, maxBoost: 5.0);

        var hits = engine.Search(query, new SearchOptions(Limit: limit));
        var results = new HitResult[hits.Count];

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            results[i] = ToHit(hit.DocumentId, hit.Score, hit.Document, Highlight(query, hit.Document.Text), null);
        }

        return results;
    }

    /// <summary>
    /// Explains a document's rank in a lane. Every lane additionally returns the full
    /// <see cref="SearchTrace"/> chain for that document — the stages it passed through and the
    /// score going in and out of each — which is what makes a reranked or boosted rank explicable
    /// at all. The per-term breakdown is still filled in for the lanes whose scorer implements
    /// <see cref="IScoreExplainer"/>.
    /// </summary>
    public ExplanationDto? Explain(string query, string lane, string documentId, string? sessionId = null)
    {
        var stages = TraceChain(query, lane, documentId, sessionId);
        string searchQuery = QueryForLane(query, lane);
        var agreement = UsesHybrid(lane) ? Agreement(searchQuery, documentId) : null;
        return ExplainSelectedLane(lane, documentId, searchQuery, sessionId, stages, agreement);
    }

    private ExplanationDto? ExplainSelectedLane(
        string lane,
        string documentId,
        string searchQuery,
        string? sessionId,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement) =>
        lane switch
        {
            "lexical" or "semantic" => ExplainTermLane(lane, documentId, searchQuery, stages, agreement),
            "dense" => ExplainDenseLane(documentId, searchQuery, stages, agreement),
            "hybrid" or "bayesian" => ExplainFusionLane(lane, documentId, searchQuery, stages, agreement),
            "segment" => ExplainSegmentLane(documentId, searchQuery, stages, agreement),
            _ => ExplainExtendedLane(lane, documentId, searchQuery, sessionId, stages, agreement),
        };

    private ExplanationDto? ExplainExtendedLane(
        string lane,
        string documentId,
        string searchQuery,
        string? sessionId,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement) =>
        lane switch
        {
            "rerank" or "mmr" or "cascade" => ExplainRerankedLane(lane, documentId, searchQuery, stages, agreement),
            "feedback-global" or "feedback-session" => ExplainFeedbackLane(lane, documentId, searchQuery, sessionId, stages, agreement),
            "reformulate" or "contextual" => ExplainExpansionLane(lane, documentId, searchQuery, stages, agreement),
            _ => null,
        };

    private ExplanationDto? ExplainTermLane(
        string lane,
        string documentId,
        string searchQuery,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement)
    {
        var explanation = lane == "lexical"
            ? _lexical.Explain(documentId, searchQuery)
            : _semantic.Explain(documentId, searchQuery);

        if (explanation is null)
            return stages.Count == 0 ? null : FromEngine(lane, documentId, FinalScore(stages), stages, agreement);

        return FromTerms(explanation, stages, agreement);
    }

    private ExplanationDto? ExplainDenseLane(
        string documentId,
        string searchQuery,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement)
    {
        var dense = Find(_dense, searchQuery, documentId);

        if (dense.DocumentId is null)
            return null;

        return new ExplanationDto(
            dense.DocumentId,
            "sources",
            "Dense cosine",
            dense.Score,
            null,
            null,
            Array.Empty<TermContributionDto>(),
            new Dictionary<string, double>(StringComparer.Ordinal) { ["dense"] = dense.Score },
            new Dictionary<string, double>(StringComparer.Ordinal),
            stages,
            agreement);
    }

    private ExplanationDto? ExplainFusionLane(
        string lane,
        string documentId,
        string searchQuery,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement)
    {
        HybridTextSearchEngine engine = lane == "hybrid" ? _hybrid : _bayesian;
        var match = engine
            .SearchWithDetails(searchQuery, new SearchOptions(Limit: 50))
            .FirstOrDefault(result => string.Equals(result.DocumentId, documentId, StringComparison.Ordinal));

        if (match is null)
            return null;

        string algorithm = lane == "bayesian" && ReferenceEquals(_bayesian, _hybrid)
            ? "RRF fallback"
            : lane == "bayesian" ? "Bayesian fusion" : "RRF fusion";

        return new ExplanationDto(
            match.DocumentId,
            "sources",
            algorithm,
            match.Score,
            null,
            null,
            Array.Empty<TermContributionDto>(),
            match.Contributions,
            new Dictionary<string, double>(StringComparer.Ordinal),
            stages,
            agreement);
    }

    private ExplanationDto? ExplainSegmentLane(
        string documentId,
        string searchQuery,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement)
    {
        var hit = Find(_segmentEngine, searchQuery, documentId);

        if (hit.DocumentId is null)
            return null;

        var explanation = _segmentEngine.Explain(documentId, searchQuery);
        return explanation is null
            ? FromEngine("segment", documentId, hit.Score, stages, agreement)
            : FromTerms(explanation, stages, agreement);
    }

    private ExplanationDto? ExplainRerankedLane(
        string lane,
        string documentId,
        string searchQuery,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement)
    {
        ITextSearchEngine engine = lane switch
        {
            "rerank" => _rerank,
            "mmr" => _mmr,
            _ => _cascade,
        };
        IReranker reranker = lane switch
        {
            "rerank" => _rerankReranker,
            "mmr" => _mmrReranker,
            _ => _cascadeReranker,
        };
        var hit = Find(engine, searchQuery, documentId);

        if (hit.DocumentId is null)
            return null;

        // The reranker owns the final score. Re-run the same 50-document hybrid shortlist the
        // decorator hands it, then ask the reranker's own explanation capability for its signals.
        var candidates = _hybrid.Search(searchQuery, new SearchOptions(Limit: 50));
        var explanation = reranker.ExplainRerank(searchQuery, candidates, documentId);

        return explanation is null
            ? FromEngine(lane, documentId, hit.Score, stages, agreement, reranker.Name)
            : FromRerank(explanation, hit.Score, stages, agreement);
    }

    private ExplanationDto? ExplainFeedbackLane(
        string lane,
        string documentId,
        string searchQuery,
        string? sessionId,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement)
    {
        QueryFeedbackHistory? history = FeedbackHistoryFor(lane, sessionId);

        if (history is null)
            return null;

        var hit = Find(FeedbackEngine(history), searchQuery, documentId);

        if (hit.DocumentId is null)
            return null;

        var baseMatch = _hybrid
            .SearchWithDetails(searchQuery, new SearchOptions(Limit: 50))
            .FirstOrDefault(result => string.Equals(result.DocumentId, documentId, StringComparison.Ordinal));

        return new ExplanationDto(
            hit.DocumentId,
            "boost",
            "Feedback boost over RRF",
            hit.Score,
            null,
            null,
            Array.Empty<TermContributionDto>(),
            baseMatch?.Contributions ?? new Dictionary<string, double>(StringComparer.Ordinal),
            new Dictionary<string, double>(StringComparer.Ordinal) { ["maxBoost"] = 5.0 },
            stages,
            agreement);
    }

    private ExplanationDto? ExplainExpansionLane(
        string lane,
        string documentId,
        string searchQuery,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement)
    {
        ITextSearchEngine engine = lane == "reformulate" ? _reformulate : _contextual;
        var hit = Find(engine, searchQuery, documentId);
        return hit.DocumentId is null ? null : FromEngine(lane, documentId, hit.Score, stages, agreement);
    }

    private static SearchResult Find(ITextSearchEngine engine, string query, string documentId) =>
        engine.Search(query, new SearchOptions(Limit: 50))
            .FirstOrDefault(result => string.Equals(result.DocumentId, documentId, StringComparison.Ordinal));

    private static string QueryForLane(string query, string lane) =>
        lane is "dense" or "hybrid" or "rerank" or "mmr" or "cascade" or "bayesian"
            or "feedback-global" or "feedback-session"
            ? WithoutPhraseSyntax(query)
            : query;

    private static bool UsesHybrid(string lane) =>
        lane is "hybrid" or "rerank" or "mmr" or "cascade" or "bayesian"
            or "feedback-global" or "feedback-session";

    private QueryFeedbackHistory? FeedbackHistoryFor(string lane, string? sessionId) => lane switch
    {
        "feedback-global" => _globalFeedbackHistory,
        "feedback-session" when !string.IsNullOrWhiteSpace(sessionId) => GetSessionHistory(sessionId!),
        _ => null,
    };

    private FeedbackAwareTextSearchEngine FeedbackEngine(QueryFeedbackHistory history) =>
        ReferenceEquals(history, _globalFeedbackHistory)
            ? _feedbackGlobal
            : new FeedbackAwareTextSearchEngine(_hybrid, history, maxBoost: 5.0);

    private static ExplanationDto FromEngine(
        string lane,
        string documentId,
        double total,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement,
        string? algorithm = null) =>
        new(
            documentId,
            "stages",
            algorithm ?? lane,
            total,
            null,
            null,
            Array.Empty<TermContributionDto>(),
            new Dictionary<string, double>(StringComparer.Ordinal),
            new Dictionary<string, double>(StringComparer.Ordinal),
            stages,
            agreement);

    private static ExplanationDto FromRerank(
        RerankExplanation explanation,
        double finalScore,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement)
    {
        var signals = new Dictionary<string, double>(StringComparer.Ordinal);
        var parameters = new Dictionary<string, double>(StringComparer.Ordinal);

        foreach (var signal in explanation.Signals)
        {
            signals[signal.Name] = signal.Contribution;
            parameters[signal.Name + ".weight"] = signal.Weight;
            parameters[signal.Name + ".value"] = signal.Value;
        }

        return new ExplanationDto(
            explanation.DocumentId,
            "rerank",
            explanation.Summary,
            finalScore,
            null,
            null,
            Array.Empty<TermContributionDto>(),
            signals,
            parameters,
            stages,
            agreement);
    }

    /// <summary>
    /// Classifies the document against the demo's three federated sources, so the panel can say
    /// whether it is in the page because everything agreed or because one lane insisted. Null when
    /// the document is not on the fused page at all - there is nothing to compare.
    /// </summary>
    private AgreementDto? Agreement(string query, string documentId)
    {
        var page = _hybrid.SearchWithDetails(WithoutPhraseSyntax(query), new SearchOptions(Limit: 20));
        var reports = RetrievalAgreementAnalyzer.Analyze(page, sourceNames: ["lexical", "semantic", "dense"]);

        var report = reports.FirstOrDefault(entry =>
            string.Equals(entry.DocumentId, documentId, StringComparison.Ordinal));

        return report is null ? null : new AgreementDto(
            ToLabel(report.Agreement),
            report.Strengths,
            report.StrongSources,
            report.AbsentSources);
    }

    /// <summary>Lowercase name for the UI; the enum is structural so the labels stay camelCase.</summary>
    private static string ToLabel(RetrievalAgreement agreement) => agreement switch
    {
        RetrievalAgreement.None => "none",
        RetrievalAgreement.SingleSource => "singleSource",
        RetrievalAgreement.Lukewarm => "lukewarm",
        RetrievalAgreement.Disputed => "disputed",
        RetrievalAgreement.Unanimous => "unanimous",
        _ => agreement.ToString().ToLowerInvariant(),
    };

    /// <summary>
    /// Replays a lane's search with a trace attached and returns the recorded steps for one
    /// document, in pipeline order. The search is deterministic, so replaying it yields the same
    /// ranking the user just clicked on.
    /// </summary>
    private IReadOnlyList<TraceStageDto> TraceChain(string query, string lane, string documentId, string? sessionId)
    {
        // A page deep enough to contain the document the user clicked, so a document ranked below
        // the visible page is still explainable.
        // Three 50-result source pages, their merge and the final rerank/boost all have to fit. A
        // 128-step collector used to drop the very stage this panel was opened to explain.
        var trace = new SearchTrace(capacity: 1_024);
        string searchQuery = QueryForLane(query, lane);

        switch (lane)
        {
            case "lexical":
                _lexical.Search(searchQuery, new LexiSharpQueryOptions(Limit: 50, Trace: trace));
                break;
            case "semantic":
                _semantic.Search(searchQuery, new LexiSharpQueryOptions(Limit: 50, Trace: trace));
                break;
            case "dense":
                _dense.Search(searchQuery, new SearchOptions(Limit: 50, Trace: trace));
                break;
            case "hybrid":
                _hybrid.SearchWithDetails(searchQuery, new SearchOptions(Limit: 50, Trace: trace));
                break;
            case "rerank":
                _rerank.Search(searchQuery, new SearchOptions(Limit: 50, Trace: trace));
                break;
            case "reformulate":
                _reformulate.Search(searchQuery, new SearchOptions(Limit: 50, Trace: trace));
                break;
            case "mmr":
                _mmr.Search(searchQuery, new SearchOptions(Limit: 50, Trace: trace));
                break;
            case "contextual":
                _contextual.Search(searchQuery, new SearchOptions(Limit: 50, Trace: trace));
                break;
            case "cascade":
                _cascade.Search(searchQuery, new SearchOptions(Limit: 50, Trace: trace));
                break;
            case "bayesian":
                _bayesian.Search(searchQuery, new SearchOptions(Limit: 50, Trace: trace));
                break;
            case "segment":
                _segmentEngine.Search(searchQuery, new SearchOptions(Limit: 50, Trace: trace));
                break;
            case "feedback-global":
            case "feedback-session":
                QueryFeedbackHistory? history = FeedbackHistoryFor(lane, sessionId);

                if (history is null)
                    return Array.Empty<TraceStageDto>();

                IReadOnlyList<SearchResult> feedbackHits = FeedbackEngine(history)
                    .Search(searchQuery, new SearchOptions(Limit: 50, Trace: trace));
                SearchResult baseHit = _hybrid
                    .Search(searchQuery, new SearchOptions(Limit: 50))
                    .FirstOrDefault(result => string.Equals(result.DocumentId, documentId, StringComparison.Ordinal));
                SearchResult boostedHit = feedbackHits
                    .FirstOrDefault(result => string.Equals(result.DocumentId, documentId, StringComparison.Ordinal));

                // The generic feedback decorator forwards the inner trace but does not record its
                // boost. Add that final arithmetic here, where both scores are available, rather than
                // leaving the panel with an RRF chain that ends before the feedback stage.
                if (baseHit.DocumentId is not null && boostedHit.DocumentId is not null)
                {
                    trace.Record(new TraceStep(
                        TraceStage.Boost,
                        documentId,
                        baseHit.Score,
                        boostedHit.Score,
                        "query feedback"));
                }

                break;
            default:
                return Array.Empty<TraceStageDto>();
        }

        var stages = new List<TraceStageDto>();

        foreach (var step in trace.Steps)
        {
            // The route decision is per query, not per document: keep it on every chain so the
            // panel can show which lane path was taken.
            bool keep = step.Stage == TraceStage.Route
                        || string.Equals(step.DocumentId, documentId, StringComparison.Ordinal);

            if (keep)
            {
                stages.Add(new TraceStageDto(
                    step.Stage.ToString().ToLowerInvariant(),
                    step.DocumentId,
                    step.Before,
                    step.After,
                    step.Detail));
            }
        }

        return stages;
    }

    /// <summary>The score the chain ended on: the last recorded after-score that is a number.</summary>
    private static double FinalScore(IReadOnlyList<TraceStageDto> stages)
    {
        for (int i = stages.Count - 1; i >= 0; i--)
        {
            if (!double.IsNaN(stages[i].After))
                return stages[i].After;
        }

        return 0;
    }

    /// <summary>
    /// The dense engine and every hybrid that includes it support plain queries only. The lexical
    /// lanes honour the syntax, so the dense lanes search the plain words instead of failing the
    /// whole comparison: quotes, prefix stars and leading +/− operators are removed.
    /// </summary>
    private static string WithoutPhraseSyntax(string query)
    {
        if (string.IsNullOrEmpty(query))
            return query;

        var cleaned = query
            .Replace("\"", string.Empty, StringComparison.Ordinal)
            .Replace("*", string.Empty, StringComparison.Ordinal);

        var tokens = cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        for (int i = 0; i < tokens.Length; i++)
            tokens[i] = tokens[i].TrimStart('+', '-');

        return string.Join(' ', tokens);
    }

    private IReadOnlyList<HitResult> LexicalHits(string query, int limit)
    {
        var hits = _lexical.Search(query, new LexiSharpQueryOptions(Limit: limit, Highlight: true)
        {
            HighlightOptions = DemoHighlight,
        });
        var results = new HitResult[hits.Count];

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            results[i] = ToHit(hit.DocumentId, hit.Score, hit.Document, hit.HighlightedText, null);
        }

        return results;
    }

    private IReadOnlyList<HitResult> SegmentHits(string query, int limit)
    {
        var results = _segmentEngine.Search(query, new SearchOptions { Limit = limit });

        var hits = new HitResult[results.Count];

        for (int i = 0; i < results.Count; i++)
        {
            // The page has to be the lexical lane's page, and the scores have to be the same bits: the
            // two lanes are the same corpus under the same scorer, and the store's whole claim is that
            // being on disk changes none of it.
            var expected = _lexical.Search(query, new LexiSharpQueryOptions(Limit: limit));

            if (expected.Count != results.Count || expected[i].DocumentId != results[i].DocumentId ||
                BitConverter.DoubleToInt64Bits(expected[i].Score) != BitConverter.DoubleToInt64Bits(results[i].Score))
                throw new InvalidOperationException("the segment lane's page differs from the lexical lane's");

            // No fields and no highlights: a segment holds a document's id and its text and nothing
            // else, which is a stated limit of the format rather than a defect in the lane.
            var hit = results[i];
            hits[i] = ToHit(hit.DocumentId, hit.Score, hit.Document, null, null);
        }

        return hits;
    }

    private IReadOnlyList<HitResult> SemanticHits(string query, int limit)
    {
        var hits = _semantic.Search(query, new LexiSharpQueryOptions(Limit: limit, Highlight: true)
        {
            HighlightOptions = DemoHighlight,
        });
        var results = new HitResult[hits.Count];

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            results[i] = ToHit(hit.DocumentId, hit.Score, hit.Document, hit.HighlightedText, null);
        }

        return results;
    }

    private IReadOnlyList<HitResult> DenseHits(string query, int limit)
    {
        var hits = _dense.Search(WithoutPhraseSyntax(query), new SearchOptions(Limit: limit));
        var results = new HitResult[hits.Count];

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            results[i] = ToHit(hit.DocumentId, hit.Score, hit.Document, Highlight(query, hit.Document.Text), null);
        }

        return results;
    }

    private IReadOnlyList<HitResult> HybridHits(string query, int limit)
    {
        var details = _hybrid.SearchWithDetails(WithoutPhraseSyntax(query), new SearchOptions(Limit: limit));
        var results = new HitResult[details.Count];

        for (int i = 0; i < details.Count; i++)
        {
            var detail = details[i];
            results[i] = ToHit(detail.DocumentId, detail.Score, detail.Document, Highlight(query, detail.Document.Text), detail.Contributions);
        }

        return results;
    }

    private IReadOnlyList<HitResult> RerankHits(string query, int limit)
    {
        var hits = _rerank.Search(WithoutPhraseSyntax(query), new SearchOptions(Limit: limit));
        var results = new HitResult[hits.Count];

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            results[i] = ToHit(hit.DocumentId, hit.Score, hit.Document, Highlight(query, hit.Document.Text), null);
        }

        return results;
    }

    private IReadOnlyList<HitResult> ReformulateHits(string query, int limit)
    {
        var hits = _reformulate.Search(query, new SearchOptions(Limit: limit));
        var results = new HitResult[hits.Count];

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            results[i] = ToHit(hit.DocumentId, hit.Score, hit.Document, Highlight(query, hit.Document.Text), null);
        }

        return results;
    }

    private IReadOnlyList<HitResult> MmrHits(string query, int limit)
    {
        var hits = _mmr.Search(WithoutPhraseSyntax(query), new SearchOptions(Limit: limit));
        var results = new HitResult[hits.Count];

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            results[i] = ToHit(hit.DocumentId, hit.Score, hit.Document, Highlight(query, hit.Document.Text), null);
        }

        return results;
    }

    private IReadOnlyList<HitResult> ContextualHits(string query, int limit)
    {
        var hits = _contextual.Search(query, new SearchOptions(Limit: limit));
        var results = new HitResult[hits.Count];

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            results[i] = ToHit(hit.DocumentId, hit.Score, hit.Document, Highlight(query, hit.Document.Text), null);
        }

        return results;
    }

    private IReadOnlyList<HitResult> CascadeHits(string query, int limit)
    {
        var hits = _cascade.Search(WithoutPhraseSyntax(query), new SearchOptions(Limit: limit));
        var results = new HitResult[hits.Count];

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            results[i] = ToHit(hit.DocumentId, hit.Score, hit.Document, Highlight(query, hit.Document.Text), null);
        }

        return results;
    }

    private IReadOnlyList<HitResult> BayesianHits(string query, int limit)
    {
        var hits = _bayesian.Search(WithoutPhraseSyntax(query), new SearchOptions(Limit: limit));
        var results = new HitResult[hits.Count];

        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            results[i] = ToHit(hit.DocumentId, hit.Score, hit.Document, Highlight(query, hit.Document.Text), null);
        }

        return results;
    }

    private static LaneResult Measure(
        string key,
        string label,
        string description,
        string syntaxMode,
        Func<IReadOnlyList<HitResult>> run)
    {
        var stopwatch = Stopwatch.StartNew();
        var hits = run();
        stopwatch.Stop();

        return new LaneResult(
            key,
            label,
            description,
            Math.Round(stopwatch.Elapsed.TotalMilliseconds, 3),
            hits,
            syntaxMode);
    }

    private HitResult ToHit(
        string id,
        double score,
        SearchDocument document,
        string? highlighted,
        IReadOnlyDictionary<string, double>? sources) =>
        new(
            id,
            Field(document, "title"),
            Field(document, "category"),
            score,
            Snippet(document.Text),
            highlighted ?? Snippet(document.Text),
            sources);

    /// <summary>Length at or below which a document is highlighted whole rather than as a window.</summary>
    private const int FullHighlightLimit = 400;

    /// <summary>
    /// The tags the page renders, with the document's own characters encoded around them.
    /// </summary>
    /// <remarks>
    /// `index.html` inserts this text as HTML - it is the only field it does not pass through
    /// `esc()` - because the highlighter's tags have to survive. That makes the encoding the
    /// library's job, not the page's: a corpus document carrying `&lt;img onerror=...&gt;` is a
    /// document, not a fragment of the page. A BEIR corpus read from disk is data this page did not
    /// write, so it is exactly the case that has to be encoded.
    /// </remarks>
    private static readonly HighlightOptions DemoHighlight = new() { MaxSnippets = 1, EscapeHtml = true };

    /// <summary>
    /// The text a hit card shows, with the matched terms marked. A document short enough to read at
    /// a glance is returned whole, so every match is visible; a longer one is cut to the first
    /// window around a match, because a BEIR abstract or argument rendered in full makes a page of
    /// six hits per lane unreadable and the payload large.
    /// </summary>
    private string Highlight(string query, string text)
    {
        if (_spanTokenizer is null)
            return text;

        var terms = QueryParser.Parse(query, _tokenizer).AllTerms;

        if (terms.Count == 0)
            return text;

        if (text.Length <= FullHighlightLimit)
            return TextHighlighter.HighlightFull(text, terms, _spanTokenizer, DemoHighlight);

        var snippets = TextHighlighter.Highlight(text, terms, _spanTokenizer, DemoHighlight);

        return snippets.Count != 0 ? snippets[0].Text : Snippet(text);
    }

    private static ExplanationDto FromTerms(
        ScoreExplanation explanation,
        IReadOnlyList<TraceStageDto> stages,
        AgreementDto? agreement)
    {
        var terms = new TermContributionDto[explanation.Terms.Count];

        for (int i = 0; i < explanation.Terms.Count; i++)
        {
            var term = explanation.Terms[i];
            terms[i] = new TermContributionDto(
                term.Term,
                term.TermFrequency,
                term.DocumentFrequency,
                term.InverseDocumentFrequency,
                term.Score);
        }

        return new ExplanationDto(
            explanation.DocumentId,
            "terms",
            explanation.Algorithm,
            explanation.TotalScore,
            explanation.DocumentLength,
            explanation.AverageDocumentLength,
            terms,
            new Dictionary<string, double>(StringComparer.Ordinal),
            explanation.Parameters,
            stages,
            agreement);
    }

    /// <summary>
    /// A field's value, for the hit card. <see cref="SearchDocument.TextFields"/> is consulted as
    /// well as <see cref="SearchDocument.Fields"/>: a BEIR corpus carries its title as a text
    /// field -- the shape <c>LexiSharp.Eval.Evaluation.BuildDocuments</c> builds, and the shape the
    /// index itself reads for field-aware scoring -- so reading only <c>Fields</c> left every hit
    /// card titled with its document id, on the one corpus whose documents have titles.
    /// </summary>
    /// <remarks>
    /// The category fallback is what a corpus with no category column gets: the hit card renders
    /// that field unconditionally, so an unresolved lookup would put the document id in a slot
    /// labelled as a category.
    /// </remarks>
    private static string Field(SearchDocument document, string key)
    {
        if (document.Fields is not null && document.Fields.TryGetValue(key, out string? value))
            return value;

        if (document.TextFields is not null && document.TextFields.TryGetValue(key, out string? text))
            return text;

        return key == "category" && !string.IsNullOrEmpty(document.Category)
            ? document.Category
            : document.Id;
    }

    /// <summary>
    /// The first 220 characters of a document, encoded: `ToHit` puts this in the same HTML
    /// position as a highlighted snippet, so it leaves the service ready to render rather than
    /// relying on every caller to escape it.
    /// </summary>
    private static string Snippet(string text) =>
        HtmlEncoder.Default.Encode(text.Length <= 220 ? text : text[..220].TrimEnd() + "…");

    /// <summary>
    /// Runs one query through every lane before serving. The first timing a user sees is otherwise
    /// dominated by first-touch work — lazy index construction, span-tokenizer warm-up — and would
    /// report the cost of starting up as the cost of searching.
    /// </summary>
    /// <param name="corpus">The corpus being served, whose own first query is used as the seed.</param>
    private void WarmUp(DemoCorpusSet corpus)
    {
        string seed = corpus.SampleQueries.Count != 0 ? corpus.SampleQueries[0] : "refresh token";

        _lexical.Search(seed, new LexiSharpQueryOptions(Limit: 5));
        _semantic.Search(seed, new LexiSharpQueryOptions(Limit: 5));
        _dense.Search(seed, new SearchOptions(Limit: 5));
        _hybrid.SearchWithDetails(seed, new SearchOptions(Limit: 5));
        _rerank.Search(seed, new SearchOptions(Limit: 5));
    }
}
