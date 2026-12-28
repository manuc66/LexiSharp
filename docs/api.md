---
title: API reference
nav_order: 15
description: >-
  Every public type in the four packages, generated from the compiled assemblies and
  the XML documentation they ship: the contracts you implement, and the classes that
  implement them for you.
---

# API reference

The public surface, generated from the assemblies and the XML documentation they ship.
The **What it is** column is the type's own summary, not a sentence written for this
page: it is what the author wrote above the declaration, trimmed to its first
paragraph. Where it is not enough, the **Guide** column is the page that argues the
case.

This page indexes the surface; it does not teach it. The [guide](index.md) is where a
pipeline is built, and the API reference answers the narrower question of what exists
to build it with.

## The contracts

Every interface the library asks you to satisfy, and the ones it asks you to satisfy
*something* with. These are the seams: an engine, a scorer, a merger, a reranker, a
model provider. Implementing one is how the library is extended, which is why they
are listed first.

### Core package

| Contract | Extends | What it is | Guide |
| --- | --- | --- | --- |
| `IAdaptiveFeedbackPolicy<TContext>` | — | A policy that predicts and learns from feedback; the seam an evaluator replays. | [guide](adaptive-feedback.md) |
| `IContextCodec<TContext>` | — | Encodes a context into the stable, opaque key a memory persists. | [guide](adaptive-feedback.md) |
| `IDecisionPolicy` | — | A policy that turns a calibrated distribution and costs into an action. | [guide](adaptive-feedback.md) |
| `IDriftDetector` | — | Common contract of the accuracy-change detectors used by the adaptive layer. | [guide](adaptive-feedback.md) |
| `IExplorationPolicy` | — | Chooses a category to try when the caller allows exploration. | [guide](adaptive-feedback.md) |
| `IMisclassificationCost` | — | The cost of predicting one category when the truth is another. | [guide](adaptive-feedback.md) |
| `IPreferencePolicy` | — | A re-ranker learned from relative choices. | [guide](adaptive-feedback.md) |
| `IContextualTextClassifier` | `ITextClassifier` | A classifier that accepts request-scoped evidence in addition to the text. | [guide](text-analysis.md) |
| `IFeatureSet` | — | The features of one item, as a question sees them: a set of names, no domain. | [guide](text-analysis.md) |
| `IFeatureSource<TItem>` | — | Extracts the features of an item — the seam that keeps the question trees domain-agnostic. | [guide](text-analysis.md) |
| `IAsyncContextualEvidenceScorer` | — | Asynchronous counterpart of IContextualEvidenceScorer: scores a (query, candidate, context) triple without blocking the caller. Use this when the model is… | [guide](reference.md) |
| `IAsyncCrossEncoderScorer` | — | Asynchronous counterpart of ICrossEncoderScorer: scores a (query, document) pair without blocking the caller. Use this when the model is remote or otherwise… | [guide](reference.md) |
| `IAsyncReranker` | — | Asynchronous counterpart of IReranker: re-orders a candidate list without blocking the caller. See IAsyncCrossEncoderScorer for the rationale and the limits of… | [guide](reference.md) |
| `IAsyncTextClassifier` | `ITextClassifier` | Optional capability of an ITextClassifier: the same training and prediction operations, with provider calls that can complete asynchronously. | [guide](reference.md) |
| `IBatchEmbeddingProvider` | `IEmbeddingProvider` | An IEmbeddingProvider that can embed several texts in one call. Engines that index a corpus check for this interface and use it instead of calling… | [guide](reference.md) |
| `ICandidateIndex` | `IReadOnlyTextIndex` | Capability for an index that can enumerate only the documents containing at least one of the given query terms, instead of scanning the whole corpus. | [guide](reference.md) |
| `ICandidateTextSource` | — | Produces categories that no trained classifier has learned, from the text alone. | [guide](reference.md) |
| `IChunkContextEnricher` | — | Augments the searchable text of a SearchDocument before it is indexed — the « contextual retrieval » seam. A chunk that only says "the benefit rose 12%" is… | [guide](reference.md) |
| `IColumnAwareBatchEmbeddingProvider` | `IBatchEmbeddingProvider`, `IEmbeddingProvider` | A batch provider that also knows which column the texts belong to — the pair of capabilities a PostgreSQL engine with EmbeddingColumns needs to batch one column… | [guide](reference.md) |
| `ICompressingSearchEngine` | `ITextSearchEngine` | Optional capability of an ITextSearchEngine that can return, alongside the ranked page, each document compressed to its query-relevant content — the surface a… | [guide](reference.md) |
| `IContextCompressor` | — | Reduces a document's text to the content a query actually cares about — the token-reduction seam between a ranked page and a generation model. LexiSharp never… | [guide](reference.md) |
| `IContextPacker` | — | Packs an already-ranked page of hits into the bounded context handed to a generation model — the stage after retrieval and reranking, complementing… | [guide](reference.md) |
| `IContextualEvidenceScorer` | — | Scores whether a candidate passage is necessary evidence for answering a question, conditioned on the evidence already retrieved — the seam for a contextual… | [guide](reference.md) |
| `IContextualSearchEngine<TPayload>` | `ITextSearchEngine` | An ITextSearchEngine that accepts a caller-supplied payload alongside a query, for the cases a query alone does not carry: who is asking, what time it is, which… | [guide](reference.md) |
| `ICrossEncoderScorer` | — | Scores a (query, document) pair as a single relevance value — the job of a cross-encoder (concatenate query and document into one input) or, more generally, of… | [guide](reference.md) |
| `IDetailedSearchEngine` | — | Optional capability of an ITextSearchEngine that can return, alongside the merged ranking, the per-source score breakdown that fed it (see Contributions). | [guide](reference.md) |
| `IEmbeddingProvider` | — | Contract for producing text embeddings. LexiSharp never computes embeddings itself: implementing this interface is up to the consumer — a local ONNX model, an… | [guide](reference.md) |
| `IEmbeddingSignatureProvider` | — | An IEmbeddingProvider that can identify the model and preprocessing that produce its vectors. The signature is what lets a persisted index refuse to compare… | [guide](reference.md) |
| `IEntityPattern` | — | Pattern-based entity matcher. | [guide](reference.md) |
| `IExplainableSearchEngine` | — | Optional capability of an ITextSearchEngine that can explain why a document received the score it did for a query, when its scorer is an IScoreExplainer. | [guide](reference.md) |
| `IExplainableTextClassifier` | `ITextClassifier` | Optional capability of an ITextClassifier that can explain a prediction: the predicted categories, the contribution of each underlying lane (for blended models)… | [guide](reference.md) |
| `IFacetedSearchEngine` | `ITextSearchEngine` | Optional capability of an ITextSearchEngine that can return, alongside the ranked results, facet counts over Fields. | [guide](reference.md) |
| `IFieldScopedScorer` | `ITextScorer` | Capability for a scorer that can score a query term from one field's statistics instead of the whole document's: the arithmetic behind title:term. | [guide](reference.md) |
| `IFieldStatisticsIndex` | `IReadOnlyTextIndex` | Capability for an index that tracks per-field statistics: how many times a term occurs in one field of one document, how long each field is, the corpus averages… | [guide](reference.md) |
| `IGraphOverviewProvider` | — | Optional capability a IKnowledgeGraphBridge can implement to answer queries that mine no entity with graph-wide community summaries (a global GraphRAG… | [guide](reference.md) |
| `IGraphSearchEngine` | `ITextSearchEngine` | Optional capability of an ITextSearchEngine that can return, alongside the ranked page, the knowledge-graph facts connected to the query — the search-side half… | [guide](reference.md) |
| `IIncrementalAsyncTextClassifier` | `IAsyncTextClassifier`, `ITextClassifier` | Optional capability of an IAsyncTextClassifier: add or retract one labelled document without a retraining pass, asynchronously. | [guide](reference.md) |
| `IIncrementalTextClassifier` | `ITextClassifier` | Optional capability of an ITextClassifier: add or retract single labelled documents without a retraining pass over the whole corpus. Detected with pattern… | [guide](reference.md) |
| `IKnowledgeGraphBridge` | — | Contracts for connecting the engines to a knowledge graph — the GraphRAG seam. LexiSharp never runs a model or a graph itself: relation extraction is the model… | [guide](reference.md) |
| `IListableSearchEngine` | — | Optional capability of a ITextSearchEngine that can enumerate the identifiers of the documents it currently holds, without materializing the full documents. | [guide](reference.md) |
| `INamedEntityRecognizer` | — | Optional ML/NER seam for named entities. | [guide](reference.md) |
| `IProvenanceGraphBridge` | `IKnowledgeGraphBridge` | Optional bridge capability returning facts with provenance and validity. | [guide](reference.md) |
| `IQueryCostEstimator` | — | Picks which of several engines a RoutedSearchEngine should run a query on. | [guide](reference.md) |
| `IQueryCostProbe` | — | Optional capability of an ITextSearchEngine that can estimate, cheaply and without running a search, how many documents a query is likely to touch — the signal… | [guide](reference.md) |
| `IQueryRouter` | — | Picks which route (engine + optional filters) a RoutingSearchEngine should run a query on — a semantic/intent decision, as opposed to IQueryCostEstimator which… | [guide](reference.md) |
| `IQuerySyntaxSupport` | — | Declares which QueryFeatures an ITextSearchEngine interprets, so callers can discover the supported query syntax instead of discovering it by getting wrong… | [guide](reference.md) |
| `IQueryTermStatistics` | `ITextScorer` | Optional capability of an ITextScorer that can describe a query's terms from the corpus statistics alone, without scoring a document. | [guide](reference.md) |
| `IQueryTermWeighter` | — | Computes a weight for each term of a tokenized query, before the query reaches a scorer. | [guide](reference.md) |
| `IQueryTransformer` | — | Rewrites a raw query into one or more searchable variants before retrieval — the « pre-retrieval transformation » seam. Rewriting, decomposing a question into… | [guide](reference.md) |
| `IReadOnlyTextIndex` | — | The read-only view of an ITextIndex: the corpus statistics and per-document lookups a scorer, a reranker or an extractor needs, with none of the mutation… | [guide](reference.md) |
| `IReinforceableTextClassifier` | `ITextClassifier` | Optional capability of an ITextClassifier: adjust a trained model from user feedback, one text-to-category association at a time, without a retraining pass over… | [guide](reference.md) |
| `IReranker` | — | Contract for re-ordering a list of candidate results after retrieval — the seam for second-stage ranking strategies (diversity preservation, cross-encoders,… | [guide](reference.md) |
| `IRerankerExplainer` | `IReranker` | Optional capability of an IReranker that can justify its re-ordering: it produces a RerankExplanation decomposing the contribution of every signal it used. | [guide](reference.md) |
| `IRetrievalMetrics` | — | Receives the measurements a RetrievalTelemetry takes. Implement it to ship numbers to a metrics backend (OpenTelemetry, Prometheus, StatsD, ...). | [guide](reference.md) |
| `IScoreBoundScorer` | `ITextScorer` | Optional capability of an ITextScorer that can state a query's theoretical upper bound from corpus statistics alone, without scoring a document. | [guide](reference.md) |
| `IScoreBoundSearchEngine` | `ITextSearchEngine` | Optional capability of an ITextSearchEngine that can report the theoretical upper bound of the ranking it would produce for a query. | [guide](reference.md) |
| `IScoreExplainer` | `ITextScorer` | Optional capability of an ITextScorer that can justify its scores: it produces a ScoreExplanation decomposing the contribution of every matched query term. | [guide](reference.md) |
| `ISortedSearchEngine` | `ITextSearchEngine` | Optional capability of an engine that can sort matches by fields and return a cursor for the next page. | [guide](reference.md) |
| `ISparseEmbeddingProvider` | — | Contract for producing sparse text embeddings — e.g. SPLADE/SPLADE-v2, uniCOIL, or any learned sparse model. Sparse embeddings map vocabulary terms to weights,… | [guide](reference.md) |
| `IStructureAwareSearchEngine` | `ITextSearchEngine` | Optional capability of an ITextSearchEngine that knows the hierarchical structure its documents live in — the « structure-aware retriever » seam. Flat retrieval… | [guide](reference.md) |
| `ITemporalPriorSource` | — | Produces additive log-prior evidence for categories based on a temporal context. | [guide](reference.md) |
| `ITermCorrector` | — | Corrects a single query term — the query-side seam for spell correction, typo tolerance and keyboard-aware matching. The vocabulary is a construction concern of… | [guide](reference.md) |
| `ITermOverlapScorer` | `ITextScorer` | Capability for a scorer whose score is exactly 0 for every document sharing no query term with the query, which lets the search engine skip such documents… | [guide](reference.md) |
| `ITermWeightedClassifier` | `ITextClassifier` | Optional capability of an ITextClassifier that can report the weight of a single term for a category, used for term-level explainability. | [guide](reference.md) |
| `ITextChunker` | — | Cuts a document's text into TextChunks — the seam between whole documents and the pieces a RAG pipeline indexes, retrieves and cites. LexiSharp owns the seam… | [guide](reference.md) |
| `ITextClassifier` | — | Supervised text classifier trained on labelled documents. | [guide](reference.md) |
| `ITextIndex` | `IReadOnlyTextIndex` | A write-capable index: the read surface of IReadOnlyTextIndex plus the mutations a caller that owns the corpus performs (Index/Add/Remove/Clear). | [guide](reference.md) |
| `ITextPriorSource` | — | Produces additive log-prior evidence for categories a trained model already holds. | [guide](reference.md) |
| `ITextScorer` | — | Computes how relevant a single document is with respect to a tokenized query, given a shared IReadOnlyTextIndex for corpus statistics. | [guide](reference.md) |
| `ITextSearchEngine` | — | The public search surface of the library: index documents and rank them against a query. | [guide](reference.md) |
| `ITokenEmbeddingProvider` | — | Produces a sequence of token-level embeddings for a text — the building block of late interaction (ColBERT-style) ranking, where a query is matched to a… | [guide](reference.md) |
| `IVocabularyIndex` | `IReadOnlyTextIndex` | Capability for an index that can enumerate its vocabulary — the seam prefix/fuzzy query expansion reads at search time. | [guide](reference.md) |
| `IWeightedPredictor` | — | Optional capability of a ITextClassifier that accepts WeightedTokens instead of raw text, bypassing internal tokenization. Detected with pattern matching… | [guide](reference.md) |
| `IWeightedQueryScorer` | `ITextScorer` | A scorer that can be rebuilt with per-query term weights, which is what lets a decorator apply an IQueryTermWeighter without knowing which scorer it wraps. | [guide](reference.md) |
| `ITermExpander` | — | Derives the additional terms to index for a document from its own tokenization. | [guide](embeddings.md) |
| `IContextualMergeExplainer` | `IMergeExplainer` | A merge explainer that can report the arithmetic a contextual merge actually used. | [guide](pipelines.md) |
| `IContextualResultMerger` | `IResultMerger` | A result merger that can use each source engine's query context when the hybrid has one. | [guide](pipelines.md) |
| `IContextualScoreNormalizer` | `IScoreNormalizer` | A score normalizer that can use a source engine's query context, when the merger has one, instead of measuring the result list alone. | [guide](pipelines.md) |
| `IMergeExplainer` | — | A merger that can state the arithmetic behind the list it returned, without keeping any state between searches. | [guide](pipelines.md) |
| `IResultMerger` | — | Strategy that turns several ranked result lists — one per source engine — into a single coherent, de-duplicated, ordered list. | [guide](pipelines.md) |
| `IScoreNormalizer` | — | Strategy that puts one source engine's scores on a scale comparable with another's, before a score-blending merger combines them. | [guide](pipelines.md) |
| `IKeywordExtractor` | — | Strategy for pulling the most representative terms out of a single text — tag generation, query expansion seeds, summary highlights. | [guide](text-analysis.md) |
| `ISpanTokenizer` | `ITokenizer` | A tokenizer that can also report where each normalized term sits in the source text — the basis for search-result highlighting. | [guide](text-analysis.md) |
| `IStemmer` | — | Pluggable stemmer used by the Tokenizer to fold inflected forms onto a common stem. The library ships one implementation, PorterStemmer (English, no… | [guide](text-analysis.md) |
| `ITokenizer` | — | Converts raw text into a list of normalized terms. | [guide](text-analysis.md) |

### `LexiSharp.Postgres` package

| Contract | Extends | What it is | Guide |
| --- | --- | --- | --- |
| `IColumnAwareEmbeddingProvider` | `IEmbeddingProvider` | Optional capability of an IEmbeddingProvider used by a multi-column PostgresVectorSearchEngine: the provider is told which embedding column the text is being… | [guide](backends.md) |

### `LexiSharp.Onnx` package

| Contract | Extends | What it is | Guide |
| --- | --- | --- | --- |
| `IOnnxTokenizer` | — | The tokenizer seam an ONNX encoder needs: text in, ids out. LexiSharp does not ship a model vocabulary, so the implementation carries the checkpoint's own rules… | [guide](onnx.md) |

## The types

Everything else that is public, by namespace. `record`, `record struct` and `class` are
told apart by the members the compiler adds to each — the difference is in the page
because `SearchDocument` is constructed and `InMemoryTextIndex` is not, and because a
`record struct` is neither: it is a value type with value equality and a `with`
expression, and calling it a `struct` would be as wrong as calling a `record` a class.

### Core package

#### `LexiSharp`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `LexiSharpFacetedResult<TDocument>` | record | — | Ranked hits plus one facet bucket per requested field, as returned by LexiSharpIndex. |
| `LexiSharpHit<TDocument>` | record | — | One search hit over a user document, as returned by LexiSharpIndex. |
| `LexiSharpIndex<TDocument>` | class | `IDisposable` | The drop-in entry point of the library: an opinionated, typed search index that maps your own documents to the engine internals and back — from "a list of… |
| `LexiSharpIndexOptions<TDocument>` | class | — | Configuration of a LexiSharpIndex: how caller documents map to indexable records, and which engine pieces to use. |
| `LexiSharpQueryOptions` | record | — | Per-search options for LexiSharpIndex and friends. |
| `LexiSharpSearchPage<TDocument>` | record | — | One page of a typed search with its facet buckets and optional cursor for the next sorted page, as returned by LexiSharpIndex and SearchTool. |
| `PathSafety` | class | — | Guards file paths against traversal sequences such as .., which would let a caller escape an intended base directory. |
| `SearchTool<TDocument>` | class | — | Exposes a LexiSharpIndex as a JSON-schema-described search tool for LLMs and programmatic tool runners: SearchTool advertises the accepted arguments and… |
| `SearchToolOptions` | record | — | Options for the JSON tool schema and invocation exposed by SearchTool. |
| `SearchToolSchema` | record | — | A JSON tool descriptor generated from a LexiSharpIndex: its name, description and JSON Schema for the arguments accepted by SearchTool. |

#### `LexiSharp.Adaptive`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `AdaptiveEvaluationOptions` | record | — | Options of an adaptive replay. |
| `AdaptiveEvaluator` | class | — | Replays a feedback stream through an adaptive policy: predict first, then observe. |
| `AdaptiveExplanation` | record | — | A prediction with the contributions that produced it. |
| `AdaptiveFeedbackRanker<TContext>` | class | `IAdaptiveFeedbackPolicy`, `IDisposable` | Wraps a text classifier with a FeedbackMemory and an optional WeightedConformalCalibrator: the model ranks, the memory reweights by context, the calibrator… |
| `AdaptiveOptions` | record | — | Tunable weights of the adaptive ranker. |
| `AdaptiveRanking` | record | — | The outcome of one adaptive prediction. |
| `AdaptiveReport` | record | — | The outcome of one adaptive replay. |
| `AdaptiveScore` | record | — | One category's three contributions in an adaptive ranking. |
| `AdaptiveSnapshot` | record | — | The complete persisted state of an adaptive ranker: options, memory and calibration. |
| `AdaptiveSnapshotSerializer` | class | — | Reads and writes the versioned LXFA adaptive snapshot. |
| `AdwinDriftMonitor` | class | `IDriftDetector` | ADWIN2 change detector over a stream of correctness outcomes: it keeps a variable-length window of recent bits compressed into exponential buckets and raises an… |
| `AdwinOptions` | record | — | Parameters of the ADWIN accuracy-change detector. |
| `CalibrationEntry` | record struct | — | One non-conformity score and the instant it was observed at. |
| `CategoryFeedbackSnapshot` | record | — | One category's masses in a persisted feedback memory. |
| `CategoryMisclassificationCost` | class | `IMisclassificationCost` | A cost keyed by the true category, with one fallback for the others. |
| `CategoryPrior` | record | — | One category's evidence in a context, projected to an instant. |
| `ContextCodecs` | class | — | The built-in context codecs: a hashed key by default, a raw key for debugging. |
| `ContextFeedbackSnapshot` | record | — | One context in a persisted feedback memory. |
| `ContextPrior` | record | — | The evidence a memory holds for one context, projected to an instant. |
| `CostAwareDecisionPolicy` | class | `IDecisionPolicy` | The default cost-sensitive policy: accepts the category with the lowest expected misclassification cost, asks when the value of information pays for the… |
| `Decision` | record | — | The recommended action and the options that produced it. |
| `DecisionCosts` | record | — | The costs the decision layer minimizes. |
| `DecisionKind` | enum | — | The action the decision layer recommends. |
| `DecisionOption` | record | — | One considered action and its expected cost. |
| `DecisionOptions` | record | — | Options of the cost-aware decision policy. |
| `DriftDetectorKind` | enum | — | Which accuracy-change detector an adaptive ranker uses when half-life tuning is on. |
| `DriftMonitor` | class | `IDriftDetector` | A Page–Hinkley detector over a stream of correctness outcomes. It signals a drop in accuracy and suggests a shorter half-life; it never changes a policy by… |
| `DriftOptions` | record | — | Parameters of the Page–Hinkley drift monitor. |
| `FeedbackEvent<TContext>` | record | — | One logged interaction with a suggestion, at the instant it happened. |
| `FeedbackMemory<TContext>` | class | `IDisposable` | A bounded, thread-safe memory of acceptances and refusals per context, decaying with a RecencyPolicy and shrunk towards a global acceptance prior. |
| `FeedbackMemoryOptions` | record | — | Bounds and smoothing for a FeedbackMemory. |
| `FeedbackOutcome` | enum | — | What the user did with a suggestion. |
| `FeedbackSnapshot` | record | — | A versioned, projected view of a FeedbackMemory. |
| `GlobalFeedbackSnapshot` | record | — | The global acceptance prior in a persisted feedback memory. |
| `ImportanceReport` | record | — | A self-normalized IPS estimate with its effective sample size. |
| `PreferenceCategorySnapshot` | record | — | One category's weights in a persisted preference model. |
| `PreferenceEvaluationOptions` | record | — | Options of a preference replay. |
| `PreferenceEvaluator` | class | — | Replays logged choices through a fixed preference policy. |
| `PreferenceEvent` | record | — | One logged choice among ranked candidates. |
| `PreferenceItem` | record | — | One candidate and the text/context it is scored against. |
| `PreferenceLearner` | class | `IPreferencePolicy` | A linear pairwise re-ranker trained from logged choices: the chosen category is pushed above each rejected one, with AdaGrad and a seeded shuffle. |
| `PreferenceOptions` | record | — | Options of the pairwise preference learner. |
| `PreferenceReport` | record | — | The outcome of one preference replay. |
| `PreferenceReranker` | class | `IDisposable`, `IReranker` | A learned re-ranker over a shortlist: one shared weight vector over query–document features, trained from logged choices with a pairwise loss and exposed as an… |
| `PreferenceSnapshot` | record | — | A versioned view of a PreferenceLearner. |
| `PreferenceSnapshotSerializer` | class | — | Reads and writes the versioned LXPR preference snapshot. |
| `PreferenceWeightSnapshot` | record | — | One weight in a persisted preference model. |
| `RankSlice` | record | — | Agreement metrics for one logged rank. |
| `RecencyPolicy` | record | — | Describes how quickly a sample loses weight as it ages, and how repeated observations of the same item are damped. |
| `RepetitionRegretReport` | record | — | How often a corrected bad offer was repeated before it disappeared. |
| `RerankFeatureSource` | class | `IFeatureSource` | The default query–document features: query terms, document terms, context and base rank. |
| `RerankItem` | record | — | One candidate as the reranker sees it: the query, the document and its base rank. |
| `SampleWeightMode` | enum | — | How a sample weight is applied when a model consumes timed observations. |
| `SampleWeighting` | class | — | Expands timed documents into the whole copies a model without sample weights can consume. |
| `TextPreferenceFeatureSource` | class | `IFeatureSource` | The default feature source: text unigrams plus one context feature. |
| `TimeToRecoveryReport` | record | — | How quickly the policy recovers the accepted category after a correction. |
| `TimedDocument` | record struct | — | A document with the instant it was observed at, and how many times it was seen. |
| `UniformMisclassificationCost` | class | `IMisclassificationCost` | A single cost for every wrong prediction. |
| `WeightedConformalCalibrator` | class | — | Split-conformal calibration whose quantile is weighted by a RecencyPolicy: an old score counts less, so the coverage follows a change in habits instead of… |
| `WeightedConformalSnapshot` | record | — | A versioned view of a WeightedConformalCalibrator. |

#### `LexiSharp.Benchmarking`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `BenchmarkComparer` | class | — | Builds a BenchmarkComparison from two runs. |
| `BenchmarkComparison` | record | — | A baseline-versus-candidate comparison, per query and in aggregate. This is the artifact that answers "what did this change actually do", which a pair of means… |
| `BenchmarkConfig` | record | — | A named recipe for building the search engine a benchmark run evaluates. The build closure receives the shared index and the query set so a configuration can… |
| `BenchmarkConfigResult` | record | — | The outcome of benchmarking one BenchmarkConfig against a corpus and a query set: the retrieval metrics averaged over the judged queries, plus the latency… |
| `BenchmarkDeltaVerdict` | enum | — | How a query's nDCG moved between two configurations. |
| `BenchmarkMetrics` | record | — | Mean retrieval metrics of one benchmark configuration over the judged queries, at the configured topK. Every value lives in [0, 1]; all numerators and… |
| `BenchmarkOptions` | record | — | Tuning knobs of a Run. |
| `BenchmarkQuery` | record | — | One labeled query of a benchmark run: a raw query together with the relevance judgments a good ranking should reproduce. |
| `BenchmarkQueryDelta` | record | — | One query's movement between two benchmark runs, with the evidence for it. |
| `BenchmarkQueryResult` | record | — | The outcome of benchmarking one query: its own metrics, the ids the engine returned, and where the first judged document landed. |
| `CorpusBenchmark` | class | — | Runs a retrieval benchmark: builds one shared in-memory index over a corpus, evaluates every requested BenchmarkConfig against the same query set, and reports… |
| `PanelEvaluationResult` | record | — | The outcome of evaluating a live engine against a RetrievalEvaluator's panel: the retrieval metrics averaged over the judged queries, plus the wall-clock time… |
| `RankingOverlap` | class | — | Page-level overlap between two ranked lists of document ids: set overlap at a cut-off (JaccardAtK) and order-weighted prefix overlap (RankBiasedOverlap). |
| `RetrievalEvaluator` | class | — | Evaluates a liveITextSearchEngine against a fixed panel of labeled queries, on demand — the runtime complement to CorpusBenchmark, which builds a fresh index… |
| `TieAwareSummary` | record | — | What a configuration's per-query tie measurements add up to: how often the score failed to separate the documents, and how much of the reported nDCG the… |
| `TrecRun` | class | — | A run in TREC format — the interchange format trec_eval, PyTerrier, Anserini and every published IR harness speak — read, written, and turned into rankings the… |
| `TrecRunEntry` | record | — | One line of a TREC run file: a query, a document, the rank and score the producing system wrote down, and the system's tag. |
| `TrecRunEvaluator` | class | — | Scores an external TREC run against labeled queries with the same metric, tie-aware and per-query code CorpusBenchmark and RetrievalEvaluator use. |

#### `LexiSharp.Classification`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `AdaptiveClassifier` | class | `ITextClassifier` | A thread-safe holder for an ITextClassifier that can be swapped atomically after an online update or a retrain. It forwards Predict to the current model and… |
| `BlendContext` | record | — | Evidence supplied for one prediction, instead of being configured as a source on the blend. |
| `BlendPrediction` | record | — | The outcome of a BlendTextClassifier prediction with its evidence mass. |
| `BlendTextClassifier` | class | `IContextualTextClassifier`, `IExplainableTextClassifier`, `IIncrementalTextClassifier`, `ITextClassifier` | Blends any number of text classifiers, then optionally injects candidate categories and log-prior bonuses. |
| `CalibratedClassifier` | class | `IContextualTextClassifier`, `IExplainableTextClassifier`, `IIncrementalTextClassifier`, `IReinforceableTextClassifier`, `ITermWeightedClassifier`,… | Wraps an ITextClassifier with a fitted temperature, so Predict returns the calibrated distribution and PredictBest the same top category. |
| `CalibrationSample` | record | — | One validation observation for calibration: the distribution a model produced and the category that was actually right. |
| `CandidateLane` | record | — | One source of categories no model learned, and the weight of its evidence. |
| `CentroidClassifier` | class | `IAsyncTextClassifier`, `IExplainableTextClassifier`, `IIncrementalAsyncTextClassifier`, `IIncrementalTextClassifier`, `ITextClassifier` | Text wrapper over the generic nearest-centroid model: embeds documents with an IEmbeddingProvider, computes one centroid per Category, and classifies a text by… |
| `CentroidClassifier<TItem>` | class | — | Nearest-centroid classifier over caller-supplied vectors: one mean per category, ranked by cosine similarity, with a softmax over the cosines as the posterior. |
| `CentroidClassifierOptions` | record | — | Tunable knobs for the nearest-centroid classifiers: the softmax temperature, and the embedding role the text wrapper uses on each side. |
| `ClassificationInterval` | record struct | — | A percentile confidence interval. |
| `ClassificationModelSerializer` | class | — | Saves and loads trained text classifiers in a versioned, dependency-free binary format. |
| `CompositeFeatureSource<TItem>` | class | `IFeatureSource` | Combines several feature sources by union: an item carries every feature any source reports. |
| `ConformalClassifier<TInner>` | class | `IContextualTextClassifier`, `IExplainableTextClassifier`, `IIncrementalTextClassifier`, `IReinforceableTextClassifier`, `ITermWeightedClassifier`,… | Wraps an ITextClassifier with split-conformal calibration: at prediction time it returns the smallest set of categories whose confidence reaches the requested… |
| `CorpusCluster` | record | — | One terminal region of a corpus division: its document ids, the features that best represent it, and the depth at which it was found. |
| `CorpusDivider` | class | — | The text convenience over CorpusDivider: divides a SearchDocument corpus by the terms of Text. |
| `CorpusDivider<TItem>` | class | — | Divides an unlabelled corpus over any feature space into two recursively: at each node it asks the feature whose presence splits the items into the two most… |
| `CorpusDividerOptions` | record | — | Tunable knobs for CorpusDivider; the defaults keep the tree shallow enough to read and bound the vocabulary the split search compares. |
| `CorpusDivision` | class | — | The tree and terminal clusters produced by CorpusDivider. |
| `CorrectingTextClassifier` | class | `IContextualTextClassifier`, `IIncrementalTextClassifier`, `IReinforceableTextClassifier`, `ITermWeightedClassifier`, `ITextClassifier` | ITextClassifier decorator that corrects selected unknown terms before classifying, predicting on both the original and the corrected text and keeping the… |
| `CrossValidationFold` | record | — | One fold of a cross-validation split. |
| `CrossValidationFoldResult` | record | — | The score of one fold. |
| `CrossValidationOptions` | record | — | Options for Evaluate. |
| `CrossValidationReport` | record | — | The outcome of a cross-validation run. |
| `CrossValidator` | class | — | k-fold cross-validation over a labelled corpus: split, train once per fold, score the held-out fold. |
| `DecisionBranch` | record | `DecisionTreeNode` | An internal node: a question, the two subtrees it selects between, and the score the split earned when the tree was built. |
| `DecisionExplanation` | record | — | The path an item took through a tree, and the leaf it reached. |
| `DecisionLeaf` | record | `DecisionTreeNode` | A leaf: the category the tree predicts and the smoothed class distribution behind it. |
| `DecisionSplitMetrics` | record | — | The measurements behind one chosen split. |
| `DecisionTreeClassifier` | class | `IReinforceableTextClassifier`, `ITextClassifier` | The text convenience over DecisionTreeClassifier: a SearchDocument classifier that reads Text and implements ITextClassifier. |
| `DecisionTreeClassifier<TItem>` | class | — | A supervised classifier over any feature space: at each node it asks the feature whose presence best separates the training labels, so the most discriminative… |
| `DecisionTreeNode` | record | — | A node of a trained decision tree: either a question or a leaf. |
| `DecisionTreeOptions` | record | — | Tunable knobs for DecisionTreeClassifier; the defaults stop a tree before it memorizes the training corpus. |
| `DelegateFeatureSource<TItem>` | class | `IFeatureSource` | A feature source built from a delegate, for the one-off projection that does not deserve a class. |
| `DivisionBranch` | record | `DivisionNode` | An internal node of a corpus division: the question that split this region of the corpus and the two regions it produced. |
| `DivisionLeaf` | record | `DivisionNode` | A terminal region of the corpus. |
| `DivisionNode` | record | — | A node of a corpus division: either a question or a cluster. |
| `DivisionSplitMetrics` | record | — | The measurements behind one chosen corpus split. |
| `FeatureKind` | enum | — | What a feature's value means: a binary presence, a term count, or a numeric measurement. |
| `FeaturePresenceQuestion` | record | `FeatureQuestion` | True when the item carries a given feature — the only question the built-in builders ask. |
| `FeatureQuestion` | record | — | A yes/no question asked of an item's features — the unit a question tree is built from. |
| `FeatureSelection` | record | — | The terms a FeatureSelector kept, with the score that kept each one. |
| `FeatureSelectionOptions` | record | — | Options for Select. |
| `FeatureSelector` | class | — | Selects the terms worth training on, by chi-square association with the categories, and filters corpora and texts down to them. |
| `FeatureSet` | class | `IFeatureSet` | The default IFeatureSet: a set of names with ordinal comparison, optionally with a numeric value attached to some of them. |
| `FeatureState` | enum | — | What a feature set knows about one feature: it is present, it is known to be absent, or the source could not determine it. A binary question answers no for both… |
| `FusedTextClassifier` | class | `IIncrementalTextClassifier`, `ITextClassifier` | Blends two text classifiers by probability: (1 - w) · P(first) + w · P(second). |
| `FuzzyPatternTsetlinClassifier` | class | `IExplainableTextClassifier`, `ITextClassifier` | A Fuzzy-Pattern Tsetlin Machine (FPTM) text classifier: propositional clauses over Boolean features, learned by Tsetlin automata with a fuzzy failure tolerance… |
| `FuzzyPatternTsetlinOptions` | record | — | Tunable knobs for FuzzyPatternTsetlinClassifier. |
| `IdfMode` | enum | — | How term evidence is scaled by corpus rarity during classification. Term frequency is always counted from the training corpus; this knob decides whether (and… |
| `LeadingTokenPrior` | class | `TokenPositionPrior` | A log-prior from the first tokens of a text. |
| `LinearClassifier` | class | `IReinforceableTextClassifier`, `ITermWeightedClassifier`, `ITextClassifier` | The text convenience over LinearClassifier: a SearchDocument model over Text. |
| `LinearClassifier<TItem>` | class | — | A multinomial logistic regression over the same IFeatureSource seam as the question trees, trained with AdaGrad and a deterministic shuffle. |
| `LinearClassifierOptions` | record | — | Tunable knobs for LinearClassifier: the AdaGrad pass, the vocabulary floor, and the abstention threshold. |
| `LinearFeatureWeight` | record | — | One feature and the weight the linear model gives it for a category. |
| `MaskedFeatureSource<TItem>` | class | `IFeatureSource` | Suppresses an inner feature source for the items a mask predicate selects, and reports the mask's own features instead. |
| `NaiveBayesClassifier` | class | `IExplainableTextClassifier`, `IIncrementalTextClassifier`, `IReinforceableTextClassifier`, `ITermWeightedClassifier`, `ITextClassifier`, `IWeightedPredictor` | Multinomial Naive Bayes trained on labelled documents. |
| `NaiveBayesOptions` | record | — | Tunable knobs for NaiveBayesClassifier; the defaults reproduce the classic Laplace-smoothed, unweighted multinomial Naive Bayes. |
| `NearestNeighborClassifier` | class | `IAsyncTextClassifier`, `IExplainableTextClassifier`, `IIncrementalAsyncTextClassifier`, `IIncrementalTextClassifier`, `ITextClassifier` | K-nearest-neighbour text classifier: BM25 over terms, or cosine over embeddings, with a configurable vote. |
| `NearestNeighborClassifier<TItem>` | class | — | K-nearest-neighbour classifier over caller-supplied vectors. |
| `NearestNeighborOptions` | record | — | Tunable knobs for NearestNeighborClassifier: how many neighbours vote, how their scores become weights, the BM25 parameters of the lexical path, and the… |
| `NeighborVote` | enum | — | How a neighbour's similarity becomes a vote. |
| `NumericThresholdQuestion` | record | `FeatureQuestion` | True when a feature's numeric value is at or above the threshold. A missing value — the feature is absent, carries no number, or carries NaN — answers no, which… |
| `ObservedAssignment` | record struct | — | One past assignment, with the local time it happened at. |
| `ObservedText` | record struct | — | One past text and the category it was assigned to. |
| `OnlineBucketMetrics` | record | — | Accuracy and macro-F1 for one slice of the stream. |
| `OnlineClassificationEvaluator` | class | — | Replays a labelled stream through any ITextClassifier: predict first, then learn. |
| `OnlineCoveragePoint` | record | — | One point of the precision/coverage curve. |
| `OnlineEvaluationExample` | record | — | One labelled document in the stream, with the block (day, period, ...) it belongs to and an optional request context for a contextual classifier. |
| `OnlineEvaluationOptions` | record | — | Options for Evaluate. |
| `OnlineReport` | record | — | The outcome of one predict-then-learn run. |
| `PermutationImportance` | class | — | Measures how much a trained text classifier relies on each term, by permuting the term's presence across the corpus and watching the score fall. |
| `PermutationImportanceOptions` | record | — | Options for Compute. |
| `PermutationImportanceReport` | record | — | The outcome of one permutation-importance pass. |
| `PermutationMetric` | enum | — | The score a permutation-importance pass measures. |
| `PredictionScope` | record | — | Restricts a prediction to an explicit candidate set. |
| `PriorLane` | record | — | One source of log-prior bonuses on categories a model already holds. |
| `PriorValidationSample` | record struct | — | One validation observation for tuning prior weights: the text and the category that was right. |
| `PriorWeightTuner` | class | — | Fits the weights of log-prior sources on a validation split by minimizing log-loss, optionally after a temperature has been applied to the base classifier. |
| `PriorWeightTuning` | record | — | The weights a PriorWeightTuner chose, aligned with the source list. |
| `QuestionAnswer` | record | — | One question and the answer a particular item gave it. |
| `RandomForestClassifier` | class | `ITextClassifier` | The text convenience over RandomForestClassifier: a SearchDocument forest over Text. |
| `RandomForestClassifier<TItem>` | class | — | A bagged forest of DecisionTreeClassifier trees: each tree sees a bootstrap sample and a random subset of the features, and the forest averages their… |
| `RandomForestOptions` | record | — | Tunable knobs for RandomForestClassifier: how many trees, how deep, and how much of the feature space each tree is allowed to see. |
| `RecordingClassifier` | class | `ITextClassifier` | ITextClassifier decorator that remembers the last prediction of the wrapped classifier, so a result can be attributed to its strongest signal. |
| `SplitCriterion` | enum | — | How a candidate split is scored when a decision tree chooses its next question. |
| `SynchronizedTextClassifier` | class | `IAsyncTextClassifier`, `IContextualTextClassifier`, `IDisposable`, `IIncrementalAsyncTextClassifier`, `IIncrementalTextClassifier`,… | Wraps an ITextClassifier so that concurrent prediction and concurrent mutation stop being the caller's problem: any number of Predict and PredictBest calls may… |
| `SynonymTextClassifier` | class | `IContextualTextClassifier`, `IIncrementalTextClassifier`, `IReinforceableTextClassifier`, `ITermWeightedClassifier`, `ITextClassifier` | ITextClassifier decorator that canonicalizes terms in both training and query text using a SynonymTokenizer, so a wrapped classifier sees one form per synonym… |
| `TemperatureCalibrator` | class | — | A one-parameter post-hoc calibrator: it divides the log-probabilities by a temperature fitted on a validation set to minimize log-loss. |
| `TemporalPrior` | class | `ITemporalPriorSource`, `ITextPriorSource` | A temporal prior built from past assignments: how often each category was accepted at a given weekday and block of the day, with Dirichlet smoothing for rare… |
| `TermImportance` | record | — | How much one term's presence contributes to a classifier's score. |
| `TextClassifierLane` | record | — | One trained classifier and the weight its distribution carries in the blend. |
| `TextFeatureSource` | class | `IFeatureSource` | The text feature space: the normalized terms of Text. |
| `TimeOfDayPrior` | class | `TemporalPrior` | Alias for TemporalPrior. |
| `TimeSeriesSplit` | record | — | A split of a labelled stream into a training prefix and a test suffix. |
| `TimeSeriesSplitter` | class | — | Helpers for candidate-scoped, time-ordered evaluation. |
| `TokenPosition` | enum | — | Which end of a text a TokenPositionPrior reads. |
| `TokenPositionPrior` | class | `ITextPriorSource` | A log-prior over categories derived from the tokens at one end of the text: how often a token at that position was seen with each category in the observations,… |
| `TrailingTokenPrior` | class | `TokenPositionPrior` | A log-prior from the last tokens of a text. |
| `TsetlinClause` | record | — | A learned Tsetlin clause, rendered for inspection. |
| `TsetlinLiteral` | record | — | One literal of a Tsetlin clause: a feature or its negation. |
| `TsetlinMachineClassifier` | class | `IExplainableTextClassifier`, `ITextClassifier` | A canonical Tsetlin Machine (TM) text classifier: alternating positive and negative clauses over feature-presence literals, learned by 8-bit Tsetlin automata… |
| `TsetlinMachineOptions` | record | — | Tunable knobs for TsetlinMachineClassifier. |
| `UnknownIndicatorSource<TItem>` | class | `IFeatureSource` | Turns every unknown feature into an explicit binary indicator named prefix + feature, so a model that only asks binary questions can learn the difference… |
| `VocabularyGate` | class | `VocabularyOverlapGate` | Backwards-friendly alias for VocabularyOverlapGate. |
| `VocabularyOverlapGate` | class | `ITextClassifier` | ITextClassifier decorator that drops categories sharing no token with the query: a model may still return a distribution for an unseen text, and a strong prior… |

#### `LexiSharp.Compression`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `CompressingTextSearchEngine` | class | `ICompressingSearchEngine`, `ITextSearchEngine` | A decorator that adds the ICompressingSearchEngine surface to any engine: searching and writing are forwarded unchanged, and SearchCompressed returns each hit's… |
| `ContextPacker` | class | `IContextPacker` | The reference IContextPacker: walks the ranked hits best-first and keeps each one whole while the budget lasts — the cross-hit counterpart of… |
| `ParentExpandingContextPacker` | class | `IContextPacker` | Retrieve-small, pack-big: an IContextPacker decorator that replaces each chunk hit with its parent document's full text before packing, so the context a… |
| `QueryWindowCompressor` | class | `IContextCompressor` | The model-free IContextCompressor: keeps the windows of words around each occurrence of a query term and drops everything else — the deterministic, offline… |

#### `LexiSharp.Core`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `AtomicClassifierReference` | class | — | The atomic publish point for the « snapshot swap » concurrency pattern on a classifier: one thread trains, clones or otherwise builds a fresh model off-lock,… |
| `AtomicEngineReference` | class | — | The atomic publish point for the « snapshot swap » concurrency pattern: one thread builds a fresh engine off-lock, then Swap makes it visible to every… |
| `BoostContext<TPayload>` | class | — | What a boost function is told about the search it is adjusting: the query, the ranking the inner engine produced before any boost, the caller's payload, and the… |
| `BoostedTextSearchEngine` | class | `IQueryCostProbe`, `ITextSearchEngine` | A decorator engine that boosts or damps the matches of an inner engine after ranking, from a function of the candidate alone. |
| `BoostedTextSearchEngine<TPayload>` | class | `IContextualSearchEngine`, `IQueryCostProbe`, `ITextSearchEngine` | A decorator engine that boosts or damps the matches of an inner engine after ranking, with a boost that sees the search it is adjusting. |
| `CheapestByCandidateCountEstimator` | class | `IQueryCostEstimator` | Picks the engine with the smallest EstimateCandidateCount. Engines that do not implement IQueryCostProbe cannot be costed and are only used when no probed… |
| `ClassificationExplanation` | record | — | A transparent breakdown of a classification prediction. |
| `ClassificationResult` | record | — | A category predicted for a piece of text, with its estimated probability. |
| `CompressedHit` | record | — | One compressed hit of SearchCompressed: the ranked document's id and score, its text reduced to the query-relevant content, and how much of the source that… |
| `ContextPackOptions` | record | — | Knobs for an IContextPacker: how much context, measured how. |
| `ContextualBoost<TPayload>` | delegate | — | A boost that depends on the search as a whole, not only on the candidate in hand: it sees the query, the pre-boost ranking, and the caller's payload. |
| `Counterfactual` | record | — | The effect of removing one term from a text on the predicted category. |
| `DamerauLevenshteinTermCorrector` | class | `ITermCorrector` | A corrector based on Damerau-Levenshtein distance (insertion, deletion, substitution and adjacent transposition), walked over the vocabulary. Distance 1 and 2… |
| `DetailedSearchResult` | record | — | A ranked document whose final score is broken down by the source signal that produced it. |
| `DiscriminationProfile` | record | — | One query's score structure, measured once and read by every consumer. |
| `DiscriminationVerdict` | enum | — | Whether a query's scores separate the documents it returned, decided from the scores alone and with no relevance judgement. |
| `DocumentHierarchy` | class | — | A validated parent/child forest over searchable document ids — the « hierarchical metadata » seam. Declare the tree your chunks belong to (a chunk under a… |
| `EmbeddingProviderExtensions` | class | — | Backwards-compatible call shape: embeds text as a Passage. |
| `EmbeddingProviderSyncExtensions` | class | — | Synchronous adapters over IEmbeddingProvider for callers that cannot await. |
| `EmbeddingUse` | enum | — | The role a piece of text plays when it is embedded. Several models encode queries and documents differently by construction (e.g. E5 prefixes queries with… |
| `EngineRetrievalMetrics` | record | — | Aggregated measurements for one engine. |
| `EntityExtractionRequest` | record | — | Input to an extraction pass. |
| `EntityExtractionResult` | record | — | The result of an extraction pass. |
| `EntityExtractor` | class | — | Generic entity extractor: runs configurable patterns (and an optional NER), then deduplicates overlapping spans. No business-specific patterns are enabled by… |
| `EntityTriplet` | record | — | One fact of a knowledge graph: a subject and an object linked by a predicate — the subject-verb-object shape relation extraction produces (« acme » → « supplies… |
| `ExtractedEntity` | record | — | A candidate entity extracted from text. |
| `FacetBucket` | record | — | Value counts for one facet field. |
| `FacetSort` | enum | — | Ordering of matched facet values. |
| `FacetValue` | record | — | A distinct field value and how many counted documents carry it. |
| `FacetValueSearch` | class | — | Searches the values of a facet: keeps the counted values matching what the user typed, matching after normalization (case, accents, ligatures), by whole-value… |
| `FacetValueSearchResult` | record | — | Result of a facet value search, including counts before the limit. |
| `FacetedSearchResult` | record | — | Ranked results plus one bucket per requested facet field. |
| `FieldRange` | record | — | A range constraint over a structured document field, produced by the query syntax (year:[2020 TO 2024], year:&gt;=2020). |
| `FieldScopedPhrase` | record | — | A double-quoted phrase restricted to a single field: title:"ssh tunnel" asks for the phrase at consecutive positions inside that field. |
| `FieldScopedTerm` | record | — | One query term restricted to a single field: title:ssh is new FieldScopedTerm("title", "ssh"). |
| `FieldType` | enum | — | The shape of a document field, used by MetadataFilter to interpret the stored string value when no explicit parsing is requested. |
| `FilterExpression` | class | — | A boolean filter over Fields: comparisons, field ranges, and AND / OR / NOT combinations. Assign it to Filter to gate documents before scoring. |
| `FilterString` | class | — | Parses and prints filter expressions over Fields: kind = "article" AND (year &gt;= 2023 OR draft != true). |
| `GenericEntityPatterns` | class | — | Generic built-in patterns that are not tied to any business domain. |
| `GraphAwareSearchEngine` | class | `IGraphSearchEngine`, `ITextSearchEngine` | A decorator that layers a IKnowledgeGraphBridge over an existing engine: searching and writing are forwarded unchanged, and the IGraphSearchEngine surface adds… |
| `GraphContext` | record | — | The answer a IKnowledgeGraphBridge returns for a sub-graph query around a set of entities: the local facts that touch them, plus the community summaries the… |
| `GraphHydratedResults` | record | — | The outcome of SearchWithGraphFacts: the ordinary ranked page plus the facts the IKnowledgeGraphBridge returned for the query's entities. |
| `HierarchicalTextSearchEngine` | class | `IStructureAwareSearchEngine`, `ITextSearchEngine` | A decorator that layers a DocumentHierarchy over an existing engine: searches and writes are forwarded unchanged — flat retrieval still finds the precise node —… |
| `InMemoryRetrievalMetrics` | class | `IRetrievalMetrics` | The default IRetrievalMetrics: in-memory counters grouped by engine and stage, with no external dependency. Enough to assert on in tests and to back a… |
| `IndexRetrievalMetrics` | record | — | The latest observed size of one engine's index. |
| `KeyboardAwareTermCorrector` | class | `ITermCorrector` | A spell corrector that weights substitutions by keyboard proximity: swapping two adjacent keys costs less than swapping two distant ones, and transpositions of… |
| `KeyboardLayout` | enum | — | Keyboard layouts supported by KeyboardAwareTermCorrector. |
| `KeyboardLayouts` | class | — | Key positions for the supported layouts. |
| `LaneContribution` | record | — | The contribution of one underlying lane (classifier) to a blended prediction. |
| `MetadataFilter` | record | — | A declarative, single-field predicate over Fields — the raw material of structured filtering (e.g. category = article, year &gt; 2023, tags containing nlp). |
| `MetadataFilterOperator` | enum | — | Comparison applied by a MetadataFilter. |
| `MinHashOptions` | record | — | Configuration for a NearDuplicateDetector. |
| `MinHashSignature` | class | — | A MinHash signature: one minimum per hash function over a document's shingle set. Two signatures estimate the Jaccard similarity of their shingle sets by the… |
| `MoreLikeThis` | class | — | Builds a query from one already-indexed document and re-runs it through an engine, so the caller gets the documents most like it — the classic "more like this"… |
| `NearDuplicateDetector` | class | — | Finds near-duplicate documents with MinHash signatures over token shingles and LSH banding. |
| `NearDuplicateGroup` | record | — | A set of documents whose shingle sets are pairwise chained at or above a threshold. |
| `NumericFacetBucket` | record | — | The numeric facet counts for one requested field: its ranges, in requested order, plus the values that could not be read as numbers. |
| `NumericFacetRange` | record | — | One numeric bucket: how many counted documents fall between From and To — in [From, To), or in [From, To] when UpperInclusive is set. |
| `NumericFacetRequest` | record | — | One numeric facet over Fields: either explicit boundaries, or a bucket count whose boundaries are derived from the match set — a histogram. |
| `PackedContext` | record | — | The result of packing a ranked page under a budget (IContextPacker): Text is the context to hand a generation model, Items says which hits it was packed from,… |
| `PackedContextItem` | record | — | One hit included in a PackedContext: the citation for one passage of the packed text. A caller rendering citations for a generation model reads the chunk's id… |
| `ParsedQuery` | record | — | The structured form of a raw query: free terms, quoted phrase constraints, expansion atoms, and the combined literal term list a scorer starts from. |
| `PassthroughTermCorrector` | class | `ITermCorrector` | A corrector that returns the term unchanged — the safe default that never alters a query. |
| `PredictionSet` | record | — | A set of categories produced by a conformal (or otherwise calibrated) classifier: the smallest set of labels whose combined confidence reaches the requested… |
| `QueryDiscrimination` | class | — | Measures whether a result list discriminates, from the scores alone. |
| `QueryExpansion` | record | — | A free-text query atom carrying a search-time expansion operator: the base term (already tokenized to exactly one term) is matched against the index vocabulary… |
| `QueryExpansionKind` | enum | — | How a query atom expands against the index vocabulary. |
| `QueryFeatures` | enum | — | The optional LexiSharp query-syntax features a raw query can carry. Engines declare which ones they interpret; using an unsupported one is a hard error rather… |
| `QueryJson` | class | — | Reads and writes the canonical JSON form of a QueryRequest. |
| `QueryParseException` | class | `FormatException` | A syntax error reported by ParseStrict, with the position that failed. |
| `QueryParser` | class | — | Splits a raw query on double quotes before tokenization — the tokenizer treats " as an ordinary separator and would destroy the delimiters — and recognizes the… |
| `QueryRequest` | record | — | A search request as data: the raw query text, an optional filter string, paging and query-syntax flags. Use QueryJson to read or write its canonical JSON form. |
| `QueryRequestSearchExtensions` | class | — | Runs a QueryRequest read from JSON or built by a caller against an engine. |
| `QueryRoute` | record | — | The decision an IQueryRouter returns for a query: which route to run, and how confident the router is. |
| `QueryScoreBound` | record struct | — | A scorer's theoretical upper bound for one query: no document in the corpus can score above UpperBound, and each term's share of that bound is listed. |
| `QuerySuggester` | class | — | Builds "did you mean" suggestions for a query from the terms of an index vocabulary. |
| `QuerySuggestion` | record | — | A corrected version of a query, with the corrections that built it. |
| `QuerySuggestionMode` | enum | — | Which words QuerySuggester is allowed to correct. |
| `QuerySuggestionOptions` | record | — | Limits and weights used by QuerySuggester. |
| `QuerySyntax` | class | — | Detects and validates the LexiSharp query syntax a raw query carries, so an engine that does not interpret a feature fails fast instead of silently treating the… |
| `QueryTermOperator` | enum | — | What a query atom asks of the documents that contain it. |
| `QueryTermStatistic` | record | — | What the corpus says about one query term: how many documents carry it, and how rare the active scorer considers it. |
| `RawQuerySegments` | record | — | The raw, un-tokenized quote-level split of a query: text outside quotes and the literal interior of each quoted segment. SQL backends forward these strings to… |
| `RegexEntityPattern` | class | `IEntityPattern` | Pattern backed by a regular expression. |
| `RerankExplanation` | record | — | Decomposition of a rerank decision: the signals that contributed to a candidate's final score, each with its weight and value, plus a human-readable summary. |
| `RerankSignal` | record | — | A single signal's contribution to a reranked score. |
| `RerankedTextSearchEngine` | class | `IQueryCostProbe`, `ITextSearchEngine` | A decorator engine that re-ranks the matches of an inner engine before they are returned. |
| `RerankerExtensions` | class | — | Convenience extensions for IRerankerExplainer. |
| `RetrievalAgreement` | enum | — | How much the sources of a federated search agree about one document. |
| `RetrievalAgreementAnalyzer` | class | — | Classifies each document of a federated page by how much its sources agree, from the per-source scores in Contributions. |
| `RetrievalAgreementReport` | record | — | One document's agreement across the sources that produced the page, with the per-source strengths it was derived from. |
| `RetrievalLog` | delegate | — | Sink for the events a RetrievalTelemetry produces. |
| `RetrievalLogEvent` | record struct | — | One observability event emitted by a search engine. Immutable and allocation-free to build, so a sink can consume it without the engine paying more than the… |
| `RetrievalLogEvents` | class | — | Stable event names carried by Event. |
| `RetrievalLogLevel` | enum | — | Severity of a RetrievalLogEvent. |
| `RetrievalMetricsSnapshot` | record | — | A copy of every counter an InMemoryRetrievalMetrics holds. |
| `RetrievalTelemetry` | class | — | The opt-in bundle an engine holds to report what it did: a RetrievalLog sink, an IRetrievalMetrics collector, or both. Pass it to an engine's telemetry… |
| `RoutedEngine` | record | — | A named engine candidate for a RoutedSearchEngine. |
| `RoutedSearchEngine` | class | `IDetailedSearchEngine`, `IExplainableSearchEngine`, `IFacetedSearchEngine`, `IQueryCostProbe`, `ITextSearchEngine` | Opt-in decorator that forwards each query to one of several pre-filled engines, chosen by an IQueryCostEstimator — with CheapestByCandidateCountEstimator the… |
| `RoutingSearchEngine` | class | `ITextSearchEngine` | Opt-in decorator that asks an IQueryRouter which SearchRoute to run each query on, then runs that route's engine with the route's filters merged into the… |
| `ScoreBoost` | record struct | — | A signed score adjustment: a multiplicative factor plus an additive offset. Both can go up or down, so positive and negative boosts are expressed the same way. |
| `ScoreExplanation` | record | — | A transparent breakdown of why a document received its score for a query: global corpus figures, per-term contributions and the scorer's parameter values. |
| `SearchCostStage` | record struct | — | One pipeline stage's share of what a single query cost: what it processed, and how long it took. |
| `SearchCosts` | class | — | The per-query cost sheet a caller opts into: what the query was made of, and what each pipeline stage it went through processed and cost. |
| `SearchDocument` | record | — | A single unit of text that can be indexed and searched. |
| `SearchOptions` | record | — | Controls how a search is performed and how results are returned. |
| `SearchPage` | record | — | One page of a sorted search and, when more matches remain, the cursor for the next page. |
| `SearchResult` | record struct | — | A document ranked against a query. |
| `SearchRoute` | record | — | A named route a RoutingSearchEngine can run: an engine plus optional metadata filters AND-ed onto the caller's own filters when this route is selected. |
| `SearchTrace` | class | — | Collects a TraceStep per document per stage, so a ranking can be explained end to end: which engine scored a document, what each merger contributed, what the… |
| `SignificanceTests` | class | — | Non-parametric significance tests for paired samples. |
| `SortDirection` | enum | — | Direction of one SortField. |
| `SortField` | record | — | One field to sort search matches by. Values compare numerically when both parse as numbers (invariant culture) and ordinally otherwise; a document missing the… |
| `SourcedGraphFact` | record | — | A graph fact with its source document and optional validity window. |
| `SourcedGraphResults` | record | — | Graph facts with provenance returned beside the unchanged search page. |
| `SparseEmbeddingProviderExtensions` | class | — | Backwards-compatible call shape: embeds text as a Passage. |
| `StageRetrievalMetrics` | record | — | Aggregated measurements for one pipeline stage of one engine. |
| `SyncContextualEvidenceScorerAdapter` | class | `IAsyncContextualEvidenceScorer` | Adapts a synchronous IContextualEvidenceScorer to IAsyncContextualEvidenceScorer by running it on the calling thread inside a completed task. Useful for reusing… |
| `SyncCrossEncoderScorerAdapter` | class | `IAsyncCrossEncoderScorer` | Adapts a synchronous ICrossEncoderScorer to IAsyncCrossEncoderScorer by running it on the calling thread inside a completed task. Useful for reusing an… |
| `SyncRerankerAdapter` | class | `IAsyncReranker` | Adapts a synchronous IReranker to IAsyncReranker by running it on the calling thread inside a completed task. |
| `SynchronizedTextSearchEngine` | class | `IDetailedSearchEngine`, `IDisposable`, `IExplainableSearchEngine`, `IFacetedSearchEngine`, `ITextSearchEngine` | Wraps an ITextSearchEngine so that concurrent searches and concurrent mutation stop being the caller's problem: any number of Search (and the capability calls… |
| `TermContribution` | record | — | The contribution of a single query term to a document's score, as broken down by an IScoreExplainer. |
| `TermFrequencyBound` | record struct | — | The two posting statistics an upper bound on a term's score is built from: the largest term frequency any document carrying the term has, and the smallest token… |
| `TermScoreBound` | record struct | — | One query term's contribution to a scorer's theoretical upper bound: the corpus figures the bound was read from, and the bound itself. |
| `TermSuggester` | class | — | Suggests vocabulary terms starting with a typed prefix, ranked by document frequency and then ordinal order. |
| `TermSuggestion` | record struct | — | One vocabulary term offered as an autocomplete suggestion, with the number of documents that contain it. |
| `TextChunk` | record | — | One piece of a document, cut by an ITextChunker — the unit a RAG pipeline indexes and later cites. A chunk carries its text and, when it is a verbatim slice of… |
| `TextEvidence` | record | — | A category with an unnormalized weight, produced by a source that is not a trained classifier. |
| `TextFields` | class | — | Field naming rules shared by the index and the field-aware scorers. |
| `TextIndexStatistics` | record | — | A read-only snapshot of the corpus statistics of an ITextIndex — useful for observability, dashboards and corpus introspection. |
| `TokenCorrection` | record | — | One word replaced by a query suggestion. |
| `TokenEmbeddingProviderExtensions` | class | — | Backwards-compatible call shape: embeds text as a Passage. |
| `TraceStage` | enum | — | The pipeline stage a TraceStep was recorded at. |
| `TraceStep` | record struct | — | One recorded step of a document's journey through the search pipeline: the stage it was at, the score going in, the score coming out, and a stage-specific… |
| `WeightedToken` | record | — | A token paired with a fractional relevance weight, for classifiers that can consume pre-weightened tokens (e.g. a token corrected by a spell-corrector should… |

#### `LexiSharp.Diagnostics`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `RetrievalDiagnostics` | class | `IDisposable`, `IRetrievalMetrics` | Turns the IRetrievalMetrics seam into Meter instruments and ActivitySource spans, using only types that ship with .NET. |

#### `LexiSharp.Embeddings`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `HashingEmbeddingProvider` | class | `IEmbeddingProvider`, `ITokenEmbeddingProvider` | A deterministic, dependency-free embedding provider built on the hashing trick (feature hashing): every token is hashed to one dimension of a fixed-size vector… |

#### `LexiSharp.Expansion`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `CoOccurrenceQueryTermWeighter` | class | `IQueryTermWeighter` | Weights the terms of a query by how redundant each one is with the rest of the query in a corpus-derived co-occurrence graph: a term tied to many of the other… |
| `ContextualExpansionSearchEngine` | class | `ITextSearchEngine` | A decorator that implements multi-hop evidence retrieval in the style of the SAG2 architecture: an initial BM25 pass, then passage-to-term-to-passage expansion,… |
| `CorrectingSubjectRanker` | class | `ITextClassifier` | Obsolete alias for CorrectingTextClassifier. |
| `CorrectingTextSearchEngine` | class | `IQueryCostProbe`, `ITextSearchEngine` | A decorator engine that corrects query terms against the index vocabulary before searching — the consuming side of ITermCorrector, proving the seam is usable… |
| `ExpandedTerm` | record struct | — | A single additional term injected into the index for a document, alongside its source text tokenization. The term is indexed as a regular inverted-list member… |
| `ExpandingTextSearchEngine` | class | `IDetailedSearchEngine`, `IExplainableSearchEngine`, `IFacetedSearchEngine`, `IQueryCostProbe`, `ITextSearchEngine` | A decorator engine that widens the query with related terms before delegating to the inner engine — the query-side counterpart of ExpansionTextIndex, which… |
| `ExpansionQueryTransformer` | class | `IQueryTransformer` | A model-free IQueryTransformer that returns two variants — the caller's query and the same query widened with the terms an ITermExpander derives — the… |
| `ExpansionRanking` | enum | — | Which statistic orders an input term's candidate neighbours before the expansion budget applies. |
| `FuzzyTextSearchEngine` | class | `IQueryCostProbe`, `ITextSearchEngine` | A decorator engine that widens the query with vocabulary terms within a small edit distance of each query term — in-memory fuzzy matching, the counterpart of… |
| `PmiTermExpander` | class | `ITermExpander` | A corpus-derived ITermExpander: it learns which terms habitually appear in the same context window and expands a document with the top positively associated… |
| `PmiTermExpanderOptions` | class | — | Configuration of a PmiTermExpander: how the corpus is analyzed and how many expansion terms each document gets. |
| `QueryTermWeightingMode` | enum | — | Which direction the co-occurrence graph moves a query term's weight. |
| `ReformulatingTextSearchEngine` | class | `IQueryCostProbe`, `ITextSearchEngine` | A decorator engine that generates query variants from a term corrector's uncertainty and fuses their results, instead of committing to a single correction or… |
| `ReweightingTextSearchEngine` | class | `ITextSearchEngine` | A decorator engine that weights the terms of each query before ranking it, through an IQueryTermWeighter, and then searches with a scorer rebuilt for that… |
| `TransformingTextSearchEngine` | class | `IQueryCostProbe`, `ITextSearchEngine` | A decorator engine that runs an IQueryTransformer on the raw query, searches the inner engine for every variant, and fuses the rankings — the query-side… |

#### `LexiSharp.Highlighting`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `HighlightOptions` | record | — | Knobs for TextHighlighter. |
| `HighlightSnippet` | record | — | One highlighted excerpt: the source window [Start, Start + Length) with match tags already injected into Text. |
| `TextHighlighter` | class | — | Wraps query matches in the original text: full-string marking for short fields (titles, labels) or padded, word-snapped snippets for long documents. |

#### `LexiSharp.Hybrid`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `AsyncCrossEncoderReranker` | class | `IAsyncReranker` | Asynchronous counterpart of CrossEncoderReranker: re-scores every candidate with a pairwise (cross-encoder) model via IAsyncCrossEncoderScorer and reorders the… |
| `BayesianFusionMerger` | class | `IMergeExplainer`, `IResultMerger` | Merges per-engine results by calibrating each engine's native score to a probability of relevance and combining them with the naive Bayes rule, instead of… |
| `CascadeRerankOptions` | record | — | Controls how a CascadeRerankPipeline passes candidates from stage to stage. |
| `CascadeRerankPipeline` | class | `IReranker`, `IRerankerExplainer` | Chains rerankers in cascade: each stage re-ranks the output of the previous one, and the shortlist may be trimmed between stages so only the strongest… |
| `CombMNZResultMerger` | class | `IContextualResultMerger`, `IResultMerger` | Blend strategy that multiplies each document's CombSUM score by the number of engines that retrieved it — the classic CombMNZ. |
| `CombSumResultMerger` | class | `IContextualResultMerger`, `IResultMerger` | Blend strategy that sums the normalized per-engine scores of every document — the classic CombSUM of score-based fusion. |
| `ContextualTermOverlapScorer` | class | `IContextualEvidenceScorer` | A model-free IContextualEvidenceScorer used to exercise the multi-hop expansion stack with no external dependency: it scores a candidate by the fraction of… |
| `CrossEncoderReranker` | class | `IReranker`, `IRerankerExplainer` | Precision-oriented reranker: re-scores every candidate with a pairwise (cross-encoder) model and reorders the list by the model's judgment. |
| `FusionWeightTuner` | class | — | Learns fusion weights for LearnedFusionMerger by grid search on a validation set of (per-engine results, graded relevance) pairs. |
| `FusionWeightTuner.TuningPoint` | record | — | A single fusion-weight tuning point. |
| `FusionWeightTuner.TuningResult` | record | — | Result of a Tune call. |
| `HybridTextSearchEngine` | class | `IDetailedSearchEngine`, `ITextSearchEngine` | A federated search engine: queries a list of delegate engines, then merges their results into one coherent ordering through an IResultMerger. |
| `LearnedFusionMerger` | class | `IResultMerger` | Fusion merger that blends per-engine scores with learned weights instead of the fixed weights of WeightedScoreResultMerger or the rank-based heuristic of… |
| `MaxScoreNormalizer` | class | `IScoreNormalizer` | Divides each engine's scores by that engine's largest finite score — the mapping both score mergers applied before IScoreNormalizer existed, and the default. |
| `MaxSimReranker` | class | `IReranker`, `IRerankerExplainer` | Late-interaction reranker (ColBERT-style): scores each candidate with MaxSim between the token-level embeddings of the query and of the document, then reorders… |
| `MaximalMarginalRelevanceReranker` | class | `IReranker`, `IRerankerExplainer` | Diversity-preserving reranker: greedily re-orders candidates so that each next pick is both relevant to the query and different from what has already been… |
| `MergeExplanation` | record | — | The arithmetic a weighted merge applied: one weight and one normalisation per source engine. |
| `MinMaxScoreNormalizer` | class | `IScoreNormalizer` | Stretches each engine's scores across [0, 1]: subtract that engine's smallest positive score, divide by the distance to its largest. |
| `ReciprocalRankFusionMerger` | class | `IResultMerger` | Merges ranked lists with Reciprocal Rank Fusion: each document accumulates the reciprocal of its rank (plus a constant k) across every engine that returned it. |
| `RerankingResultMerger` | class | `IResultMerger` | Default merger: rebuilds a single temporary index from the union of candidate documents returned by every engine, then re-scores every candidate with one shared… |
| `ScoreNormalization` | record struct | — | One engine's scores mapped onto a comparable scale: subtract Offset, then divide by Scale — (s − offset) / scale. |
| `ScoreNormalizationContext` | record | — | What a hybrid knows about one source engine's scores beyond the result list itself: the query's theoretical upper bound, when the engine can report one. |
| `SparseSemanticEncoder` | class | `ISparseEmbeddingProvider` | A model-free sparse encoder that augments a text with its n-gram phrases (bigrams and trigrams) as weighted virtual terms, so that a lexical engine can match… |
| `SumScoreNormalizer` | class | `IScoreNormalizer` | Divides each engine's scores by their sum, so each engine contributes one unit of mass in total however many documents it returned. |
| `UpperBoundBayesianFusionMerger` | class | `IContextualResultMerger`, `IResultMerger` | Merges per-engine results by normalizing each engine's scores by its query upper bound and combining them with the naive Bayes rule — the same combination as… |
| `UpperBoundScoreNormalizer` | class | `IContextualScoreNormalizer`, `IScoreNormalizer` | Divides a lexical engine's scores by the theoretical upper bound for the query, when the engine can report it, so a score becomes a fraction of what the query… |
| `VectorSimilarity` | class | — | Pure vector math helpers used to compare embeddings. These are arithmetic utilities, not an embedding pipeline: vectors must already exist (see… |
| `WeightedScoreResultMerger` | class | `IContextualMergeExplainer`, `IContextualResultMerger`, `IMergeExplainer`, `IResultMerger` | Blends the native per-engine scores instead of re-ranking. Every engine's scores are put on a comparable scale by an IScoreNormalizer — by default divided by… |

#### `LexiSharp.Indexing`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `AverageLengthDivisor` | enum | — | Which document count divides the corpus token count when AverageDocumentLength is computed. |
| `ContextEnrichingIndex` | class | `ICandidateIndex`, `IFieldStatisticsIndex`, `IReadOnlyTextIndex`, `ITextIndex`, `IVocabularyIndex` | An ITextIndex whose documents first pass through an IChunkContextEnricher: the enriched text is what gets tokenized and scored, while the original document the… |
| `ExpansionTextIndex` | class | `ICandidateIndex`, `IFieldStatisticsIndex`, `IReadOnlyTextIndex`, `ITextIndex`, `IVocabularyIndex` | An InMemoryTextIndex whose documents are additionally indexed under the weak terms returned by an ITermExpander — the « semantic lexical index ». The search… |
| `FieldPrefixContextEnricher` | class | `IChunkContextEnricher` | A model-free IChunkContextEnricher that prefixes a document's text with the values of named Fields — the deterministic, offline cousin of a context-injection… |
| `InMemoryTextIndex` | class | `ICandidateIndex`, `IFieldStatisticsIndex`, `IReadOnlyTextIndex`, `ITextIndex`, `IVocabularyIndex` | In-memory inverted index: for each term, the documents containing it and the positions within each document. Exposes the corpus statistics required by scorers. |
| `InMemoryVectorSearchEngine` | class | `IQueryCostProbe`, `IQuerySyntaxSupport`, `ITextSearchEngine` | In-memory dense (vector) search engine: embeds documents with an IEmbeddingProvider and answers queries by cosine similarity over the whole corpus — a linear… |
| `InMemoryVectorSearchOptions` | record | — | Options for InMemoryVectorSearchEngine: how its vectors are stored, which is the only choice the engine makes on its own storage. |
| `JournalFlushPolicy` | enum | — | How long a write-ahead journal entry may sit unflushed. |
| `JournalOptions` | record | — | What a store's write-ahead journal does: whether it exists, when it flushes, and how much it may let accumulate. |
| `SegmentSourceMode` | enum | — | How a store opens the segments already in its directory. |
| `SegmentedTextIndex` | class | `ICandidateIndex`, `IDisposable`, `IReadOnlyTextIndex`, `ITextIndex`, `IVocabularyIndex` | A search index that can be written to and read back from disk: immutable segments, a live overlay, and tombstones that survive until a merge reclaims them. |
| `SparseBlockMaxOptions` | record | — | Configuration for SparseBlockMaxSearchEngine. |
| `SparseBlockMaxSearchEngine` | class | `IQuerySyntaxSupport`, `ITextSearchEngine` | Immutable in-memory sparse search engine with block-max pruning over an ordered snapshot. |
| `SparseBlockOrder` | enum | — | Document order used by SparseBlockMaxSearchEngine to group postings into block-maximum windows. |
| `SparseBlockPrecision` | enum | — | Weight representation stored in a SparseBlockMaxSearchEngine snapshot. |
| `SparseBlockQueryPlan` | enum | — | Execution plan chosen for one sparse query. |
| `SparseIndexEntry` | record | — | A document together with its stored sparse vector — the atomic unit of Export and Import, and what a persistence backend serializes to reload a corpus without… |
| `SparseIndexStorage` | class | — | LXSP v1 serializer for sparse entries and the immutable block-max snapshot: documents, sorted term dictionary, postings, stored document order and sparse… |
| `SparseTextSearchEngine` | class | `IQuerySyntaxSupport`, `ITextSearchEngine` | In-memory sparse search engine: indexes documents as their sparse learned embeddings (SPLADE, uniCOIL, ...) and answers queries by dot-product scoring. |
| `VectorIndexEntry` | record | — | A document together with its stored dense embedding — the atomic unit of Export / Import, letting a corpus be reloaded without re-embedding it. |
| `VectorIndexSnapshot` | record | — | A whole vector index: its entries and the identity of the embedding pipeline that produced them. ExportSnapshot writes one and ImportSnapshot reads it, refusing… |
| `VectorQuantization` | enum | — | How InMemoryVectorSearchEngine stores the document vectors it scans. |

#### `LexiSharp.Keywords`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `Keyword` | record | — | A keyword extracted from a text, with its extractor-specific relevance score (higher is better; the score scale depends on the extractor). |
| `TextRankKeywordExtractor` | class | `IKeywordExtractor` | Keyword extraction with the graph-based TextRank algorithm: terms are nodes, co-occurring terms within a sliding window are edges, and the PageRank of each node… |
| `TfIdfKeywordExtractor` | class | `IKeywordExtractor` | Keyword extraction by smoothed TF-IDF: a term's score is its frequency inside the text, optionally discounted by how common the term is across a reference… |

#### `LexiSharp.Linguistics`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `CharNGramTokenizer` | class | `ITokenizer` | ITokenizer decorator that expands every term produced by the wrapped tokenizer into the term itself (when so configured) plus its character n-grams, in the… |
| `CharNGramTokenizerOptions` | record | — | Configuration for a CharNGramTokenizer. |
| `FrenchStemmer` | class | `IStemmer` | French stemmer implementing the Snowball French algorithm: an IStemmer that folds inflected French forms onto a common stem (continuer → continu, contractait →… |
| `LanguageAwareTokenizer` | class | `ITokenizer` | ITokenizer decorator that picks a tokenizer per document based on a crude language guess, so mixed-language corpora can use a French stemmer on French text and… |
| `NormalizedTerm` | record struct | — | One normalized term of a tokenized text: a slice of the text that produced it, or the string it had to be materialized into. |
| `PorterStemmer` | class | `IStemmer` | English stemmer implementing Porter's suffix-stripping algorithm: an IStemmer that folds inflected English forms onto a common stem (caresses → caress, motoring… |
| `SentenceSpan` | record struct | — | A sentence located in a source text, as the half-open character range [Start, Start + Length). |
| `SentenceSplitter` | class | — | Splits text into sentences and reports where each one sits in the source. |
| `SentenceSplitterOptions` | record | — | Configuration for the SentenceSplitter. |
| `StopWords` | class | — | Built-in sets of low-information words that can be removed during tokenization. |
| `SynonymMap` | class | — | Raw synonym edges: one-way rewrites (Add) and bidirectional equivalence groups (AddEquivalent). Entries are plain text and may be single words or multi-word… |
| `SynonymTokenizer` | class | `ITokenizer` | ITokenizer decorator that canonicalizes terms using a SynonymMap: every member of an equivalence group (and the source of a one-way edge) is rewritten to a… |
| `TokenSpan` | record struct | — | A normalized term together with the half-open character range [Start, Start + Length) it occupies in the original text. Offsets are UTF-16 indices (string… |
| `Tokenizer` | class | `ISpanTokenizer`, `ITokenizer` | Splits raw text into normalized terms. |
| `TokenizerOptions` | record | — | Configuration knobs for the Tokenizer. |
| `WordSegmentation` | enum | — | How a character between two word characters affects the word, when WordSegmentation is not Flat. |

#### `LexiSharp.Ranking`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `Bm25Arithmetic` | enum | — | The precision BM25's arithmetic is carried out in. |
| `Bm25CorpusStatistics` | class | — | An immutable snapshot of the corpus-level statistics Okapi BM25 needs: document count, average document length and document frequency per term. |
| `Bm25FGridPoint` | record | — | One evaluated BM25F configuration and the quality it achieved. |
| `Bm25FParameterTuner` | class | — | Finds the BM25F parameters (k1, b, and a weight per named field) that best satisfy a set of labeled validation queries, by brute-force grid search in two… |
| `Bm25FParameters` | record | — | BM25F tuning knobs: term-frequency saturation (k1), document-length normalization (b), and how much each field counts for. |
| `Bm25FScorer` | class | `IFieldScopedScorer`, `IQueryTermStatistics`, `IScoreExplainer`, `ITermOverlapScorer`, `ITextScorer` | BM25F ranking: BM25 over a document split into weighted fields, so a term in a title can count for more than the same term in a body. |
| `Bm25FTuningResult` | record | — | The outcome of a Tune run: the best configuration found, the quality it achieved, and the full evaluation grid for inspection. |
| `Bm25GridPoint` | record | — | One evaluated (k1, b) combination and the quality it achieved. |
| `Bm25LGridPoint` | record | — | One evaluated BM25L configuration and the quality it achieved. |
| `Bm25LParameterTuner` | class | — | Finds the BM25L parameters (k1, b and the lower bound delta) that best satisfy a set of labeled validation queries, by brute-force grid search. |
| `Bm25LScorer` | class | `IQueryTermStatistics`, `IScoreBoundScorer`, `IScoreExplainer`, `ITermOverlapScorer`, `ITextScorer` | BM25L relevance: Okapi BM25 with a compressed term frequency in the numerator and a lower bound on it, which lengthens the reach of rare terms in long… |
| `Bm25LTuningResult` | record | — | The outcome of a Tune run: the best configuration found, the quality it achieved, and the full evaluation grid for inspection. |
| `Bm25ParameterTuner` | class | — | Finds the Okapi BM25 parameters (k1, b) that best satisfy a set of labeled validation queries, by brute-force grid search. |
| `Bm25Parameters` | record | — | Okapi BM25 tuning knobs: term-frequency saturation (k1) and document-length normalization (b). |
| `Bm25PlusGridPoint` | record | — | One evaluated BM25+ configuration and the quality it achieved. |
| `Bm25PlusParameterTuner` | class | — | Finds the BM25+ parameters (k1, b and the lower bound delta) that best satisfy a set of labeled validation queries, by brute-force grid search. |
| `Bm25PlusScorer` | class | `IQueryTermStatistics`, `IScoreBoundScorer`, `IScoreExplainer`, `ITermOverlapScorer`, `ITextScorer` | BM25+ relevance: Okapi BM25 with the hard term-presence cut replaced by a lower-bounded one, so a document that matches more distinct query terms is rewarded… |
| `Bm25PlusTuningResult` | record | — | The outcome of a Tune run: the best configuration found, the quality it achieved, and the full evaluation grid for inspection. |
| `Bm25RankedText` | record struct | — | One ranked text produced by RankTopK: its original zero-based index in the input shortlist, its original text and its BM25 score. |
| `Bm25Reranker` | class | `IReranker`, `IRerankerExplainer` | Standalone Okapi BM25 reranker: scores any shortlist of texts or SearchResult candidates without requiring a LexiSharp index, using the same BM25 arithmetic and… |
| `Bm25Scorer` | class | `IQueryTermStatistics`, `IScoreBoundScorer`, `IScoreExplainer`, `ITermOverlapScorer`, `ITextScorer`, `IWeightedQueryScorer` | Okapi BM25 relevance — the standard non-semantic ranking model for full-text search. It blends term saturation (k1) with document-length normalization (b). |
| `Bm25Tuner` | class | — | Auto-tunes the BM25 parameters (k1, b) of a corpus by grid search on a validation set of (query, graded-relevance) pairs, and reports the best configuration… |
| `Bm25TuningResult` | record | — | The outcome of a Tune run: the best parameter pair found, the quality it achieved and the full evaluation grid for inspection. |
| `Bm25VaGridPoint` | record | — | One evaluated (k1, b) combination of a Bm25VaParameterTuner. |
| `Bm25VaParameterTuner` | class | — | Finds the (k1, b) of Bm25VaScorer that best satisfy a set of labeled validation queries, by the same brute-force grid search as Bm25ParameterTuner. |
| `Bm25VaScorer` | class | `IQueryTermStatistics`, `IScoreExplainer`, `ITermOverlapScorer`, `ITextScorer` | BM25VA — Okapi BM25 whose length normalization is shared with the document's verboseness, the average number of times a term is repeated in the document… |
| `Bm25VaTuningResult` | record | — | The outcome of a Bm25VaParameterTuner run: the best (k1, b) found, the quality it achieved and the full grid for inspection. |
| `Bm25ValidationPanelBuilder` | class | — | Builds a Bm25ParameterTuner validation panel from labelled decisions. |
| `Bm25ValidationQuery` | record | — | One labeled validation query of a Bm25ParameterTuner: a raw query together with the ids of the documents a good ranking should surface. |
| `BooleanMatch` | enum | — | How the modifiers of a BooleanScorer are combined. |
| `BooleanScorer` | class | `IScoreExplainer`, `ITermOverlapScorer`, `ITextScorer` | Pure boolean filter. A matching document gets a score of 1, a non-matching one 0. Because the RankedTextSearchEngine discards scores below MinimumScore, this… |
| `CalibratedBm25Scorer` | class | `IScoreExplainer`, `ITextScorer` | A BM25 scorer whose raw scores are mapped to calibrated probabilities via Platt scaling (logistic regression on the raw score), fitted on a labelled validation… |
| `CalibratedScoreConfidence` | class | — | A learned confidence calibrator that maps raw scores to calibrated probabilities using isotonic regression or Platt scaling, with an optional Youden-derived… |
| `CalibrationMethod` | enum | — | The calibration method used by CalibratedScoreConfidence. |
| `CalibrationMetrics` | class | — | Calibration metrics for a classifier or scorer whose outputs are interpreted as probabilities: Expected Calibration Error (ECE), Maximum Calibration Error (MCE)… |
| `CalibrationReport` | record | — | Result of a Evaluate call. |
| `DecayingMrrAtK` | class | — | An exponentially weighted mean reciprocal rank over a stream of queries, with weights from a RecencyPolicy. |
| `DecayingNdcgAtK` | class | — | An exponentially weighted nDCG@k over a stream of queries, with weights from a RecencyPolicy. |
| `DocumentLengthRatioScorer` | class | `ITextScorer` | A document's length relative to the corpus average: \|D\| / avgdl, where both figures come from the index. One for an average document, above one for a long… |
| `FeedbackAwareTextSearchEngine` | class | `IQueryCostProbe`, `ITextSearchEngine` | A decorator engine that augments a primary search engine with a learned query → document feedback channel — one history for every search. |
| `FeedbackAwareTextSearchEngine<TPayload>` | class | `IContextualSearchEngine`, `IQueryCostProbe`, `ITextSearchEngine` | A decorator engine that augments a primary search engine with a learned query → document feedback channel, choosing the history per search from the caller's… |
| `FeedbackBoostMode` | enum | — | How a feedback channel's strength changes a candidate's base score. |
| `NdcgGain` | enum | — | How a relevance level is turned into a gain in NdcgAtK. |
| `ProximityMode` | enum | — | How ProximityReranker turns a term window into a score change. |
| `ProximityReranker` | class | `IReranker` | Re-ranks a candidate list by how close together the query terms actually occur in each document, refining the order a term-frequency scorer produced without… |
| `QueryFeedbackHistory` | class | `IDisposable` | A learned relevance feedback channel: it records which document a user chose for past queries, and uses those associations to boost matching documents in future… |
| `QueryLikelihoodScorer` | class | `IScoreExplainer`, `ITermOverlapScorer`, `ITextScorer` | Query likelihood retrieval model with Jelinek-Mercer smoothing, a probabilistic language-model alternative to BM25. |
| `QueryTermWeighting` | enum | — | How a scorer treats a term that occurs more than once in a query. |
| `RankedTextSearchEngine` | class | `IExplainableSearchEngine`, `IFacetedSearchEngine`, `IQueryCostProbe`, `IQuerySyntaxSupport`, `IScoreBoundSearchEngine`, `ISortedSearchEngine`,… | The stock search engine: delegates the corpus storage to an IReadOnlyTextIndex, delegates the relevance math to an ITextScorer, and takes care of query… |
| `ReliabilityBin` | record | — | Per-bin statistics for a reliability diagram. |
| `RetrievalMetrics` | class | — | Standard top-k retrieval metrics over a ranked list of document ids, used to evaluate (and tune) ranking quality against a validation set. |
| `RollingMrrAtK` | class | — | An incremental MRR contribution — the mean reciprocal rank over a sliding window of queries, bounded either by observation count or elapsed time. |
| `RollingNdcgAtK` | class | — | An incremental nDCG@k over a sliding window of queries, bounded either by observation count or by elapsed time. |
| `SaturatingQueryTermWeighter` | class | `IQueryTermWeighter` | Weights a query's terms by a saturating function of how many times each one was written: w(t) = (k3 + 1) · qtf(t) / (k3 + qtf(t)), normalized so the heaviest… |
| `ScoreConfidence` | class | — | Maps an ordered result set's raw scores into calibrated confidences in [0,1] — the "is this really the answer?" gauge that raw lexical scores (BM25, TF-IDF,… |
| `ScoreConfidenceMethod` | enum | — | How an ordered result set's raw scores are mapped into a calibrated per-result confidence in [0,1]. |
| `SpreadBm25Scorer` | class | `IScoreExplainer`, `ITermOverlapScorer`, `ITextScorer` | BM25 whose term frequency is a spatial spread rather than a count: how many distinct windows of the document contain the term, instead of how many times it… |
| `TfIdfScorer` | class | `IQueryTermStatistics`, `IScoreBoundScorer`, `IScoreExplainer`, `ITermOverlapScorer`, `ITextScorer` | Classic TF-IDF relevance. A document matches when it contains at least one query term; rare terms are weighted more than common ones. |
| `TieAwareMetric` | record struct | — | A metric's value over every ordering the scores leave admissible: the expectation under uniform random tie-breaking, and the exact best and worst case. |
| `TieBreak` | enum | — | How the engines order candidates whose scores are exactly equal. |
| `TuningMetric` | enum | — | The quality metric a Bm25ParameterTuner maximizes over its validation set. |
| `TuningPoint` | record | — | A single point in the (k1, b) tuning grid. |
| `TuningResult` | record | — | The result of a Tune call. |
| `WeightedCompositeScorer` | class | `ITextScorer` | A scorer built from other scorers: the weighted sum of their scores, Σ wᵢ · componentᵢ, computed in one pass over one candidate set. |
| `WindowBm25Scorer` | class | `ITermOverlapScorer`, `ITextScorer` | Scores a document by its best window rather than by its whole text: BM25's saturation computed over term frequencies counted inside a sliding window, and the… |

#### `LexiSharp.Similarity`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `LevenshteinDistance` | class | — | Levenshtein edit distance between two strings: the minimum number of single-character insertions, deletions or substitutions to turn one into the other. |
| `LexicalSimilarity` | class | — | Pairwise lexical similarity measures over short strings — the in-memory answer to "are these two texts roughly the same?": near-duplicate detection,… |

#### `LexiSharp.Sources`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `CodeTextChunker` | class | `ITextChunker` | A code-oriented ITextChunker: a new chunk starts at a line that looks like a declaration (C#, Java/Kotlin, JavaScript/TypeScript, Python, Rust, Go, ...), while… |
| `DocumentChunking` | class | — | Applies an ITextChunker to loaded documents: the folder-to-chunks path (MarkdownLoader.LoadDirectory(...) then chunking) without the loaders themselves growing… |
| `JsonDocumentLoadOptions` | record | — | Knobs for JsonDocumentsLoader: which object property holds what. |
| `JsonDocumentsLoader` | class | — | Loads documents from a JSON array of objects, e.g. [{"id": "1", "text": "hello"}]. |
| `LineTextChunker` | class | `ITextChunker` | A line-oriented ITextChunker: consecutive whole lines are grouped up to the character budget, and only a single line longer than the budget is split further.… |
| `LoadedDocument` | record | — | A document loaded from an external source (a markdown file, a JSON record, a text file) and ready to be indexed — the bridge between your data and the search… |
| `MarkdownLoadOptions` | record | — | Knobs for MarkdownLoader. |
| `MarkdownLoader` | class | — | Loads markdown documents: the optional YAML front matter (----delimited block at the top of the file) is parsed into structured fields, and the rest of the file… |
| `MarkdownTextChunker` | class | `ITextChunker` | The structure-aware ITextChunker: markdown headings (# to ######) are hard boundaries — a chunk never straddles two sections — and the grouping inside each… |
| `SentenceTextChunker` | class | `ITextChunker` | The reference ITextChunker LexiSharp owns: a recursive, span-preserving grouper — paragraphs first, then the sentences SentenceSplitter reports in them, then… |
| `TextFileLoadOptions` | record | — | Knobs for TextFileLoader. |
| `TextFileLoader` | class | — | Loads plain text files from a directory, whole file content becoming the indexed text. |

### `LexiSharp.MessagePack` package

#### `LexiSharp.MessagePack`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `MessagePackSparseIndexPersistence` | class | — | Saves and reloads a SparseTextSearchEngine as MessagePack binary (LZ4-compressed): the documents themselves — id, text, fields, category — plus the learned… |
| `MessagePackTextIndexPersistence` | class | — | Saves and reloads an InMemoryTextIndex as MessagePack binary (LZ4-compressed): the documents themselves — id, text, fields, category — plus the tokenizer… |

### `LexiSharp.Postgres` package

#### `LexiSharp.ParadeDB`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `ParadeDBOptions` | record | — | Naming and behavior options for the ParadeDB-backed engine. |
| `ParadeDBTextSearchEngine` | class | `IDisposable`, `IQuerySyntaxSupport`, `ITextSearchEngine` | ParadeDB/PG_search-backed ITextSearchEngine: true BM25 ranking built on the Tantivy index of the pg_search extension. The search field is matched with the… |

#### `LexiSharp.Postgres`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `PostgresBm25Options` | record | — | Naming, analysis and ranking options for the stock-PostgreSQL BM25 engine. |
| `PostgresBm25SearchEngine` | class | `IDisposable`, `IQuerySyntaxSupport`, `ITextSearchEngine` | Okapi BM25 on stock PostgreSQL: the tsvector column and GIN index do the matching, and Bm25Scorer does the ranking over the term frequencies the vector already… |
| `PostgresFieldWeight` | enum | — | The four weight classes a tsvector lexeme can carry, which setweight writes and ts_rank_cd reads back through its weights array. |
| `PostgresFuzzyOptions` | record | — | Naming and behavior options for the PostgresFuzzySearchEngine. |
| `PostgresFuzzySearchEngine` | class | `IDisposable`, `IQuerySyntaxSupport`, `ITextSearchEngine` | PostgreSQL-backed ITextSearchEngine for approximate, typo-tolerant matching on top of the pg_trgm extension (trigram similarity) and fuzzystrmatch (levenshtein… |
| `PostgresIndexOptions` | record | — | Naming and behavior options for the PostgreSQL-backed index. |
| `PostgresMatchMode` | enum | — | How the lexical engine turns a multi-term query into a match. |
| `PostgresSchema` | class | — | Shared DDL for the documents table. Used by the lexical (tsvector), BM25 (PostgresBm25SearchEngine), vector (pgvector ANN) and ParadeDB (pg_search BM25) engines… |
| `PostgresSparseOptions` | record | — | Naming, vocabulary and behavior options for the pgvector sparsevec index. The table layout is shared with the lexical engine so both engines can serve a single… |
| `PostgresSparseSearchEngine` | class | `IDisposable`, `IQuerySyntaxSupport`, `ITextSearchEngine` | PostgreSQL-backed learned-sparse search engine (pgvector sparsevec + HNSW): stores each document's learned sparse vector (SPLADE-style term weights) in the… |
| `PostgresTextSearchEngine` | class | `IDisposable`, `IQuerySyntaxSupport`, `ITextSearchEngine` | PostgreSQL-backed ITextSearchEngine: lexical full-text search over a tsvector column with a GIN index, queried with websearch_to_tsquery and ranked with… |
| `PostgresVectorOptions` | record | — | Naming and behavior options for the embeddings-backed (pgvector) index. The table layout is shared with the lexical engine so both engines can serve a single… |
| `PostgresVectorSearchEngine` | class | `IDetailedSearchEngine`, `IDisposable`, `IListableSearchEngine`, `IQuerySyntaxSupport`, `ITextSearchEngine` | PostgreSQL-backed vector search engine (pgvector ANN): stores document embeddings in a shared documents table and answers queries with an approximate… |
| `SparseDistance` | enum | — | Distance operator driving the sparse ANN index and the query ordering. |
| `TrgmIndexKind` | enum | — | Which trigram index structures are created on the content field. |
| `TrgmSearchMode` | enum | — | The way approximate (trigram) search matches documents. |
| `TsvExpressionSql` | record | — | A tsv expression and the values it binds. |
| `VectorDistance` | enum | — | Distance operator driving the ANN index and the query ordering. |
| `VectorIndexMethod` | enum | — | Index access method used for the ANN index over the embedding column. |

### `LexiSharp.AspNetCore` package

#### `LexiSharp.AspNetCore`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `LexiSharpContextEndpoint` | class | — | The testable heart of the context endpoint: an HTTP-agnostic function from an index and request parameters to an IResult. It ranks with the index's configured… |
| `LexiSharpContextEndpointBuilder` | class | — | Minimal-API wiring for the LexiSharpContextEndpoint handler. |
| `LexiSharpContextError` | record | — | The payload of a failed context response. |
| `LexiSharpContextParameters` | record | — | Query-string parameters of a LexiSharpContextEndpoint request, bound by ASP.NET Core model binding. |
| `LexiSharpContextResponse` | record | — | The payload of a successful context response. |
| `LexiSharpContextSource` | record | — | One cited source of a LexiSharpContextResponse. |
| `LexiSharpFeedbackEndpoint` | class | — | The testable heart of the feedback endpoint: an HTTP-agnostic function from an index and a feedback request to an IResult. The minimal-API extension only wires… |
| `LexiSharpFeedbackEndpointBuilder` | class | — | Minimal-API wiring for the LexiSharpFeedbackEndpoint handler. |
| `LexiSharpFeedbackError` | record | — | The payload of a failed feedback request. |
| `LexiSharpFeedbackRequest` | record | — | The payload of a feedback request: which document was chosen for which query. |
| `LexiSharpIndexHealthCheck` | class | `IHealthCheck` | Reports whether a search index is ready to serve traffic: non-empty, and optionally connected to its backing store and not too stale. |
| `LexiSharpIndexHealthCheckOptions` | class | — | Tuning for the registration helpers on LexiSharpObservabilityServiceCollectionExtensions. |
| `LexiSharpJsonAndFilter` | record | `LexiSharpJsonQueryFilter` | A logical AND in a structured JSON filter. |
| `LexiSharpJsonComparisonFilter` | record | `LexiSharpJsonQueryFilter` | A comparison leaf in a structured JSON filter. |
| `LexiSharpJsonContextEndpoint` | class | — | The testable heart of the structured JSON context endpoint: an HTTP-agnostic function from an index and a LexiSharpJsonContextRequest to an IResult. |
| `LexiSharpJsonContextRequest` | record | — | JSON body of a structured POST /context request: the query, character budget and candidate count of the GET route plus an optional filter string or structured… |
| `LexiSharpJsonExistsFilter` | record | `LexiSharpJsonQueryFilter` | An exists leaf in a structured JSON filter. |
| `LexiSharpJsonFacetValuesEndpoint` | class | — | The testable heart of the structured facet-value JSON endpoint: an HTTP-agnostic function from an index and a LexiSharpJsonFacetValuesRequest to an IResult. |
| `LexiSharpJsonFacetValuesRequest` | record | — | JSON body of a structured facet-value search: searches within the values of one facet over the whole match set and returns matching values and counts in the… |
| `LexiSharpJsonFacetValuesResponse` | record | — | The payload of a successful facet-value search response. |
| `LexiSharpJsonHistogramFacet` | record | `LexiSharpJsonNumericFacet` | A histogram numeric facet in a JSON search request. |
| `LexiSharpJsonNotFilter` | record | `LexiSharpJsonQueryFilter` | A logical NOT in a structured JSON filter. |
| `LexiSharpJsonNumericFacet` | record | — | Numeric facet request accepted by NumericFacets. |
| `LexiSharpJsonOrFilter` | record | `LexiSharpJsonQueryFilter` | A logical OR in a structured JSON filter. |
| `LexiSharpJsonQueryFilter` | record | — | Structured filter tree accepted by Where. |
| `LexiSharpJsonRangeFacet` | record | `LexiSharpJsonNumericFacet` | A ranges numeric facet in a JSON search request. |
| `LexiSharpJsonRangeFilter` | record | `LexiSharpJsonQueryFilter` | A range leaf in a structured JSON filter. |
| `LexiSharpJsonSearchEndpoint` | class | — | The testable heart of the structured JSON search endpoint: an HTTP-agnostic function from an index and a LexiSharpJsonSearchRequest to an IResult. |
| `LexiSharpJsonSearchRequest` | record | — | JSON body of a structured POST /search request. Supports filters, a polymorphic Where tree, sorting, cursor paging, distinct collapsing, string/numeric facets,… |
| `LexiSharpJsonSortField` | record | — | One sort field in a JSON search request. |
| `LexiSharpObservabilityServiceCollectionExtensions` | class | — | One-call registration of the LexiSharp observability pieces on an IServiceCollection. |
| `LexiSharpSearchEndpoint` | class | — | The testable heart of the search endpoint: an HTTP-agnostic function from an index and request parameters to an IResult. The minimal-API extension only wires… |
| `LexiSharpSearchEndpointBuilder` | class | — | Minimal-API wiring for the LexiSharpSearchEndpoint handler. |
| `LexiSharpSearchError` | record | — | The payload of a failed search response. |
| `LexiSharpSearchHit<TDocument>` | record | — | One hit of a LexiSharpSearchResponse. |
| `LexiSharpSearchParameters` | record | — | Query-string parameters of a LexiSharpSearchEndpoint request, bound by ASP.NET Core model binding. Mirror the knobs of LexiSharpQueryOptions. |
| `LexiSharpSearchResponse<TDocument>` | record | — | The payload of a successful search response. |
| `RetrievalLogger` | class | — | Bridges a RetrievalTelemetry onto ILogger, so an application that already has a logging pipeline gets retrieval events in it without the LexiSharp core taking a… |

### `LexiSharp.Onnx` package

#### `LexiSharp.Onnx`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `BatchedCrossEncoderReranker` | class | `IReranker` | The batched counterpart of CrossEncoderReranker: it re-scores the whole shortlist in one padded session call instead of one call per candidate, and otherwise… |
| `BertWordPieceOptions` | class | — | Normalization rules for BertWordPieceTokenizer. The BERT family does not agree on them: bert-base-uncased lowercases and strips accents, bert-base-cased does… |
| `BertWordPieceTokenizer` | class | `IOnnxTokenizer` | A BERT WordPiece tokenizer over a vocab.txt: the tokenizer most BERT-derived encoders and cross-encoders (including the MiniLM family) publish beside their ONNX… |
| `BpeOnnxTokenizer` | class | `IOnnxTokenizer` | A byte-level BPE tokenizer loaded from a HuggingFace tokenizer.json — the file most modern exports actually ship, where vocab.json and merges.txt are no longer… |
| `BpeOnnxTokenizerOptions` | class | — | Options for BpeOnnxTokenizer: the file carries the vocabulary and the merges, the caller states the byte-level and special-token conventions. |
| `EmbeddingCache` | class | `PersistentEmbeddingCache` | Backwards-friendly alias for PersistentEmbeddingCache. |
| `OnnxCrossEncoderOptions` | class | — | Everything the pairwise scorer needs from the caller. As with the dense encoder, no default guesses a checkpoint: the export states its own tensor names, its… |
| `OnnxCrossEncoderScorer` | class | `ICrossEncoderScorer`, `IDisposable` | A pairwise relevance model backed by an ONNX Runtime session: the shipped implementation of ICrossEncoderScorer for a local cross-encoder, ready for… |
| `OnnxPooling` | enum | — | How a token-level model output is reduced to one vector per text. |
| `OnnxScoreTransform` | enum | — | How the selected cross-encoder logit is turned into a score. |
| `OnnxTextEncoder` | class | `IBatchEmbeddingProvider`, `IDisposable`, `IEmbeddingProvider`, `IEmbeddingSignatureProvider` | A dense text encoder backed by an ONNX Runtime session: the shipped implementation of IEmbeddingProvider when the model runs in-process rather than behind an… |
| `OnnxTextEncoderOptions` | class | — | Everything the dense encoder needs from the caller: the model file, the tokenizer and the graph's own names. Nothing here has a default that guesses a… |
| `OnnxTokenizedText` | struct | — | A tokenized text ready to be bound to an ONNX graph: the token ids and the optional segment ids, with no padding applied. Padding and batching are the caller's… |
| `PersistentEmbeddingCache` | class | `IDisposable`, `IEmbeddingProvider` | Persists text embeddings on disk, keyed by a hash of the text and role, one file per vector space (provider, model, tokenizer version). It wraps an… |
| `SentencePieceOnnxTokenizer` | class | `IOnnxTokenizer` | A SentencePiece tokenizer over a checkpoint's sentencepiece.bpe.model (or spiece.model): the tokenizer E5, multilingual MiniLM and most non-BERT encoders… |
| `SentencePieceOnnxTokenizerOptions` | class | — | Options for SentencePieceOnnxTokenizer: the model decides the pieces, the caller decides the special tokens and the id remapping. |

### `LexiSharp.StaticEmbeddings` package

#### `LexiSharp.StaticEmbeddings`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `StaticEmbeddingModel` | class | `IBatchEmbeddingProvider`, `IEmbeddingProvider`, `IEmbeddingSignatureProvider`, `ITokenEmbeddingProvider` | A Model2Vec static embedding model loaded from a checkpoint directory and run in pure managed code: the mean of its token vectors for the text's tokens,… |
| `StaticEmbeddingModelOptions` | class | — | Explicit overrides for the settings a Model2Vec checkpoint declares in its config.json. |
| `StaticEmbeddingTokenizer` | class | — | A pure-BCL tokenizer matching the Hugging Face tokenizers pipelines used by Model2Vec checkpoints: added tokens matched literally or after normalization, the… |

### `LexiSharp.VectorData` package

#### `LexiSharp.VectorData`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `LexiSharpVectorStore` | class | `VectorStore` | In-process VectorStore backed by LexiSharp: collections hold typed records with vector properties, metadata fields and full-text search. |
| `LexiSharpVectorStoreCollection<TKey, TRecord>` | class | `IKeywordHybridSearchable`, `VectorStoreCollection` | A VectorStoreCollection over LexiSharp: stores records with dense vectors, metadata fields and a lexical BM25 index, and supports dense, lexical and RRF hybrid… |

### `LexiSharp.OfficeIMO` package

#### `LexiSharp.OfficeIMO`

| Type | Kind | Contracts | What it is |
| --- | --- | --- | --- |
| `DocumentLoadOptions` | record | — | Knobs for DocumentLoader. |
| `DocumentLoadResult` | record | — | The chunks extracted from a directory plus the files that produced none. |
| `DocumentLoader` | class | — | Loads PDF, Office, email, ebook and other document formats into chunked SearchDocuments using OfficeIMO.Reader. |
| `DocumentReadFailure` | record | — | One file that could not be turned into searchable chunks. |

