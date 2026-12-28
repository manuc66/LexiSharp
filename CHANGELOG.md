## [1.7.0] — 2026-12-28

### Added

- **`LexiSharp.OfficeIMO` and `--documents` extraction in CLI/MCP.** New package wraps
  OfficeIMO.Reader to extract PDF, Word, Excel, PowerPoint, OpenDocument, RTF, ebooks, email,
  HTML, CSV, Visio, OneNote, XPS and other documents into `SearchDocument` chunks with
  `path`/`source`/`format`, `chunk_index`/`chunk_start`/`chunk_length` and recovered location
  fields (`page`, `sheet`, `range`, `slide`, `heading`). `lexisharp search`, `mcp` and
  `segment build|add|sync|watch` accept `--documents`; the store manifest remembers the choice
  for later syncs. Per-file extraction failures are reported and skipped. Tests:
  `DocumentLoaderTests`, `DocumentCliTests`; guide in `docs/officeimo.md`.

- **`LexiSharp.VectorData` — first-class `Microsoft.Extensions.VectorData` 11.1 adapter.**
  New package `LexiSharp.VectorData` exposes `LexiSharpVectorStore : VectorStore` and
  `LexiSharpVectorStoreCollection<TKey, TRecord> : VectorStoreCollection<TKey, TRecord>,
  IKeywordHybridSearchable<TRecord>` over in-process LexiSharp indexes. Records map through
  `[VectorStoreKey]`, `[VectorStoreData(IsFullTextIndexed = true)]` and `[VectorStoreVector]` (or a
  `VectorStoreCollectionDefinition`, including dynamic `Dictionary<string, object?>` collections);
  vectors may be supplied as `ReadOnlyMemory<float>`, `Memory<float>`, `float[]`, `IEnumerable<float>`
  or `Embedding<float>`, or generated from the record text through an
  `IEmbeddingGenerator<string, Embedding<float>>` configured on the store or collection definition.
  Supports upsert/get/delete (single and batch), filtered `GetAsync` with `OrderBy`/`Skip`/`IncludeVectors`,
  LINQ filters translated through `FilterExpression.For<TRecord>`, dense search with cosine,
  dot-product, cosine-distance, negative-dot-product, Euclidean, squared-Euclidean, Manhattan and
  Hamming metrics, `Skip`/`ScoreThreshold`/`IncludeVectors`, full-text BM25 hybrid RRF search with
  `AdditionalProperty` scoping, collection existence/listing/deletion and deterministic disposal.
  Tests: `tests/LexiSharp.Tests/VectorDataAdapterTests.cs`; guide in `docs/vector-data.md`.

- **Exponentially weighted retrieval metrics (`DecayingNdcgAtK`, `DecayingMrrAtK`).** The rolling
  nDCG@k and MRR accumulators gain a `RecencyPolicy`-weighted variant: each query contributes
  `2^(-(now - at) / halfLife)` (via `RecencyPolicy.Weight`), `Value` is the weighted mean, and
  `ValueAt(now)` advances the checkpoint and drops observations beyond `MaxAge`. The state is O(1)
  when `MaxAge` is infinite and retains only observations inside `MaxAge` otherwise; instants are
  explicit and non-decreasing and access is thread-safe. This is a weighted mean, not a decayed
  rate: a lone old query keeps its own score until newer evidence outweighs it or `MaxAge` drops
  it. Tests: `tests/LexiSharp.Tests/DecayingRankingMetricsTests.cs`; guide in `docs/evaluation.md`.

- **Workspace CLI code profile.** `lexisharp search` and `lexisharp mcp` on a workspace now
  rank files with `Bm25PlusScorer` and damp `is_test=true` documents by `0.75` by default
  (`--test-boost 1.0` disables; `segment search` uses BM25+ for workspace stores). The core
  library and generic corpus search keep stock BM25 as their default. Tests:
  `WorkspaceCorpusTests` (`CliWorkspaceProfileRanksSourceBeforeTestFilesByDefault`).

- **`CodeTextChunker`: symbol/line-aware code chunker.** Starts a new chunk at lines that look
  like declarations (C#, Java/Kotlin, JS/TS, Python, Rust, Go, Ruby/PHP) and groups consecutive
  lines up to the budget, falling back to line splits for overlong declarations or files with
  no recognized symbol. The CLI workspace loader uses it for source files. Tests:
  `CodeTextChunkerTests`.

- **Dual-level workspace MCP: file ranking + cited chunk context.** `mcp` on a workspace (or
  workspace store) now ranks whole files with metadata (`path`/`language`/`is_test`/lines) for
  `search`, and uses the chunk index only to select up to three matching passages per top file
  for `context` citations (with source/start/length spans). This recovers file-level ranking
  while preserving passage-level context; store-backed MCP reconstructs files from chunks.
  Tests: `McpServerTests` (`DualLevelSearchRanksFilesAndContextCitesPassagesFromThoseFiles`).

- **Workspace metadata fields for code filtering/ranking.** Each workspace chunk/document now
  carries `path`, `language`, `is_test`, `line_start` and `line_end` (1-based) alongside the
  chunk provenance fields, so existing `FilterString`/`FilterExpression` queries can restrict
  or facet by file type, path and test status. `--test-boost <factor>` (CLI `search`, `mcp`,
  `segment search`; and `McpServer` constructor `testBoost`) optionally damps documents with
  `is_test=true`; default `1.0` leaves ranking unchanged. Tests: `WorkspaceCorpusTests`,
  `McpServerTests`.

- **Match-centered MCP snippets.** `search`/`similar` snippets now start around the longest
  query token found in the document (snapped to a word boundary and prefixed with `…`),
  instead of always showing the beginning of the file. Tests: `McpServerTests`.

- **`LineTextChunker`: line-oriented code chunker.** Groups consecutive whole lines up to a
  character budget (default 1 200) and splits only an overlong line, preserving verbatim
  source spans and never cutting a UTF-16 surrogate pair. The CLI workspace loader now uses it
  for source/text files while markdown keeps `MarkdownTextChunker`, replacing sentence-based
  chunking that produced tens of thousands of tiny code fragments. Tests:
  `LineTextChunkerTests`.

- **Workspace ignore rules and gitignore patterns.** `MarkdownLoadOptions.ExcludedPatterns`
  and `TextFileLoadOptions.ExcludedPatterns` accept gitignore-style patterns (comments, blank
  lines, negation `!`, directory-only trailing `/`, anchored/relative paths, `*`, `?`, `**`,
  character classes), evaluated last-match-wins. `FileSystemScan` now walks directories with
  pruning instead of enumerating ignored trees. The CLI workspace loader reads root
  `.gitignore` and `.git/info/exclude` automatically, on top of the conservative default
  directory list and `--exclude` overrides. Tests: `LoaderTests`,
  `WorkspaceCorpusTests`.

- **MCP tool-call observability.** `McpServer` accepts an optional request log writer and the
  CLI `mcp --log <path>` appends one JSON line per tool call (`ts`, `tool`, `arguments`,
  `duration_ms`, `result_count`, `is_error`, optional `error`). Tests: `McpServerTests`.

- **Persistent incremental workspace store and watcher.** `segment build --workspace` and
  `segment add --workspace` index the chunked workspace corpus; `segment sync <store> --corpus
  <dir>` diffs documents by id/text and incrementally adds, replaces or tombstones only what
  changed (optionally `--commit`); `segment watch <store> --corpus <dir>` debounces
  `FileSystemWatcher` events and syncs automatically. The manifest records the workspace mode,
  and `mcp` resolves and serves an existing store through a read-only reader instead of
  rescanning. Tests: `SegmentCommandTests`.

- **Workspace corpus for `search`/`mcp`: source files, exclusions and chunking.**
  The CLI's `search` and `mcp` paths now load a developer workspace instead of markdown/text
  only: markdown keeps front-matter fields, plain text and common source extensions (`.cs`,
  project/props files, JSON/YAML/XML, TypeScript/JavaScript, shell, Python, ...) are indexed
  as text. A conservative default skip list (`bin`, `obj`, `node_modules`, `TestResults`,
  `BenchmarkDotNet.Artifacts`, `__pycache__`) avoids build output; `--exclude <dir>` adds a
  directory name or relative path (repeatable) and `--no-default-excludes` disables the
  built-in list. `MarkdownLoadOptions.ExcludedDirectories` and
  `TextFileLoadOptions.ExcludedDirectories` expose the same filter with case-insensitive
  name-or-relative-path matching, so nothing is burned without an override. Evaluation
  commands (`benchmark`, `diff`, `baseline`, `verify`) accept `--workspace` to evaluate the
  same workspace at file-level ids (compatible with file qrels and TREC runs), plus
  `--exclude`/`--no-default-excludes`. Workspace documents are chunked (`MarkdownTextChunker` for markdown,
  `SentenceTextChunker` otherwise, 1 200-character budget) so the budgeted MCP `context`
  tool returns cited passages with `source`/`chunk_start`/`chunk_length` provenance instead
  of skipping oversized documents. Tests: `LoaderTests`, `WorkspaceCorpusTests`,
  `McpServerTests`.

- **HTTP facet-value search, boundary mutation scopes and AOT isolation guard.**
  `MapLexiSharpJsonFacetValues<TDocument>()` maps `POST /search/facet-values` with
  `LexiSharpJsonFacetValuesRequest` / `LexiSharpJsonFacetValuesResponse` and
  `LexiSharpJsonFacetValuesEndpoint.Handle` (filters/`where`, paging, alpha/count sort, totals and
  has-more), closing the HTTP/MCP parity gap. Added Stryker scopes `http-boundaries` and
  `mcp-boundaries` for the new JSON boundary code; `LexiSharp.AotSmoke` and
  `BoundaryIsolationTests` now assert that the core assembly neither references JsonSubTypes nor
  exposes generated converter types.
- **Structured search controls, stricter filters and first-class tool/HTTP JSON surfaces.**
  - `SearchOptions.Sort` / `SearchAfter`, `ISortedSearchEngine`, `SearchPage`, `SearchOptions.Distinct`,
    facet statistics (`FacetBucket.DistinctCount`, `NumericFacetBucket.Min`/`Max`), facet value
    search (`FacetValueSearch`, `SearchFacetValues`/`SearchFacetValuesPage`, `FacetValueSearchResult`)
    and typed `LexiSharpIndex<T>.SearchPage`; `FilterExpression.For<T>` gained null checks,
    collection `Contains`/`Any` and custom array delimiters; `QueryParser.ParseStrict` with
    positioned `QueryParseException`; `SearchTool<T>` / `SearchToolSchema` JSON schema + invocation
    and `SearchToolOptions`.
  - `lexisharp mcp`: `search` supports `filter`, `where`, `sort`, `search_after`, `distinct`,
    `facets`, `numeric_facets`, `offset`, `parse_query_syntax` and returns `next_cursor`; `context`
    accepts `filter`, `where` and `parse_query_syntax`; `facets` accepts filters/numeric facets;
    new `facet_values` tool.
  - `LexiSharp.AspNetCore`: `MapLexiSharpJsonSearch<T>()` maps structured `POST /search`
    (`LexiSharpJsonSearchRequest`, polymorphic `LexiSharpJsonQueryFilter`/`LexiSharpJsonNumericFacet`)
    and `MapLexiSharpJsonContext<T>()` maps structured `POST /context`
    (`LexiSharpJsonContextRequest`), with `LexiSharpSearchResponse.NumericFacets`/`NextCursor`.
  - `JsonSubTypes.Text.Json` lives at the MCP and ASP.NET Core boundaries (shared polymorphic
    taxonomy source, AOT generator in the CLI, runtime converter in ASP.NET Core); the core
    `LexiSharp` package stays free of JsonSubTypes dependencies and generated public types.
  - `LexiSharpQueryOptions.ParseQuerySyntax` init property on the typed facade.
  Tests: `SortedSearchTests`, `DistinctSearchTests`, `FacetValueSearchTests`,
  `QueryStrictParserTests`, `SearchToolTests`, `McpServerTests`, `AspNetCoreJsonSearchEndpointTests`,
  `AspNetCoreJsonContextEndpointTests`.

- **`LexiSharp.AspNetCore` `GET /context` endpoint: cited context packed under a character budget.**
  `MapLexiSharpContext<TDocument>(pattern = "/context")` and the HTTP-agnostic
  `LexiSharpContextEndpoint.Handle` rank with the index's configured pipeline, pack the best
  passages with `ContextPacker` under `budget` (default 1200, max 100 000, optional `topK`
  candidates, default 10, max 100), and return `{ query, context, budget, usedCharacters,
  sources }`; `sources` carries `cite`, `documentId`, `sourceDocumentId`, `score` and optional
  `start`/`length` from chunk provenance. Invalid input (blank `q`, out-of-range `budget`/`topK`,
  query refused by the engine) returns `400` with `{ field, message }`; empty context is a
  `200` with empty `context`/`sources`. Tests: `AspNetCoreContextEndpointTests`.
- **`lexisharp mcp` `context` tool: cited context packed under a character budget.**
  Runs the configured retrieval lane (lexical BM25, or hybrid/semantic with `--model`; optional
  `mode` selects one lane) and packs the best hits with `ContextPacker` under `budget` (default
  1200 characters, optional `top_k` candidates), returning numbered passages `[1]`, `[2]` with
  source and chunk span provenance from `ChunkProvenance`, plus `used_chars`, `count` and a
  `sources` list (`cite`, `id`, `source`, `score`, optional `start`/`length`) in
  `structuredContent`. One MCP call replaces search + repeated fetch + manual budget trimming.
  Tests: `McpServerTests` (`ContextPacksRankedPassagesUnderABudgetWithCitations`,
  `ContextRendersSourceProvenanceForChunkedDocuments`, `ContextValidatesQueryBudgetTopKAndMode`,
  `ContextReportsNoMatchesOrNothingFittingTheBudget`).
- **Explicit per-query tokenizer/language (`SearchOptions.QueryTokenizer`).**
  `LanguageAwareTokenizer.TokenizerFor(language)` returns a configured branch (`fr`/default)
  without the detection heuristic, and `SearchOptions.QueryTokenizer` (init property outside the
  record constructor; default `null` keeps today's behavior exactly) applies it to one query in
  `RankedTextSearchEngine`: literal and span parsing, `TokenizeQueryTerms`, `TryRunSpanQuery`,
  `TryGetQueryBound` and `EstimateCandidateCount`. An unaccented French query such as
  `deploiement`/`chevaux` reaches the French analyzer branch explicitly while the default
  heuristic is unchanged. Tests: `QueryAnalyzerSelectionTests` and `LanguageDetectionTests`.
- **`SparseBlockMaxSearchEngine`: immutable public block-max sparse engine.** Builds once from
  `IEnumerable<SparseIndexEntry>` and an `ISparseEmbeddingProvider`; writes (`Index`/`Add`/
  `Remove`/`Clear`) throw `NotSupportedException`. `SparseBlockMaxOptions` selects `BlockSize`
  (default 8), document order (`Insertion`/`Cluster`, default deterministic sparse k-means
  `Cluster`) and precision (`Float32` exact default, `Uint8` opt-in document quantization in the
  `0..255` scale). The layout is a sparse per-term CSR of block ids, block maxima and posting
  ranges over term-major postings — no dense `term × block` table — with filter/exclusion gating
  before posting folding, `Offset`/`Limit`/`MinimumScore`/`TieBreak`, `SearchInto`, `SearchAsync`,
  a concurrent query-embedding cache and `SearchTrace` (`SparseBlockMax`). Float32 pages match
  `SparseTextSearchEngine` exactly on the measured corpora (`SparseBlockMaxSearchEngineTests`);
  through the public class NFCorpus b=8 reads ~0.10–0.15 ms p50 against ~0.14 ms for the inverted
  engine on a shared host, while SciFact's long queries stay faster on `SparseTextSearchEngine`
  (the public b=8 win there is against forward scanning, not inverted scoring; b=128 narrows the
  gap). Benchmark lane `sparse-block-max`, limits and figures in `docs/benchmarks.md`.
- **Adaptive query plan for `SparseBlockMaxSearchEngine` (`SparseBlockQueryPlan`).**
  `SparseBlockMaxOptions.Plan` (default `Auto`) chooses per query between the block-max traversal
  and an exhaustive inverted posting fold from a calibrated O(query terms) cost estimate over
  query terms, postings and term-block entries; `BlockMax` pins the pure traversal and `PostingFold`
  the exhaustive fold. Both plans share filters-before-fold, `Offset`/`Limit`/`MinimumScore`,
  `TieBreak`, `Trace`, `SearchInto`/`SearchAsync` and the `Uint8` quantized scale, and return
  identical pages/scores. Measured on SPLADE-v3 SciFact, `Auto` brings b=8 from 1.106 ms to
  0.357 ms p50 against 0.305 ms for `SparseTextSearchEngine` (0 mismatches, maxΔscore 0), while
  NFCorpus stays at 0.081–0.098 ms; protocol and synthetic third-corpus validation are in
  `docs/benchmarks.md`. Tests: `SparseQueryPlannerTests` and the expanded
  `SparseBlockMaxSearchEngineTests`.
- **Paired statistical gate and per-query latency (`PairedGate`,
  `BenchmarkQueryResult.LatencyMilliseconds`).** `bench/LexiSharp.Eval/PairedGate.cs` turns the
  existing sign-flip/Holm-BH bootstrap rows into an explicit `Accept`/`Reject`/`Inconclusive`
  decision, with a latency-ratio budget (`DecideWithLatency`, `ExceedsLatencyBudget`) and a
  versioned JSON report (`ToJson`). `FusionOptimizerCommand` prints the gate decision for its OOF
  configurations. `CorpusBenchmark` now records optional per-query wall-clock latency on
  `BenchmarkQueryResult`. Tests: `PairedGateTests` (`Graph`/benchmark comparison suites stay
  green).
- **Additive sourced-fact/provenance surface for GraphRAG (`SourcedGraphFact`,
  `IProvenanceGraphBridge`, `SearchWithSourcedGraphFacts`).** A bridge can return facts with
  `SourceDocumentId` and optional `ValidFrom`/`ValidUntil`; `GraphAwareSearchEngine` filters them
  to the requested `asOf` instant while keeping the lexical page unchanged. Bridges without the
  capability return no sourced facts and keep the existing GraphRAG contract. Tests:
  `GraphProvenanceTests`.
- **Durable sparse storage (`SparseIndexStorage`, LXSP v1).** Serializes canonical sparse
  entries (`Save`/`Load`) and the immutable block-max snapshot (`SaveBlockMax`/`LoadBlockMax`,
  including `DocumentOrder`, sparse term-block CSR, postings and `quantizationMaxWeight` for
  Float32/Uint8) to checksummed little-endian bytes, streams or atomic files
  (`SaveFile`/`SaveBlockMaxFile` with `PathSafety`). Restored engines keep identical pages/scores
  without re-embedding or re-clustering; malformed/forged payloads throw `InvalidDataException`.
  Measured on SPLADE NFCorpus/SciFact: load 47–129 ms against 495–1 236 ms to rebuild the
  clustered snapshot, 0 mismatches (`sparse-store`, `docs/benchmarks.md`). Tests:
  `SparseIndexStorageTests` including signed mutations and versioned v1 fixtures.
- **Optional graph overview for global GraphRAG questions (`IGraphOverviewProvider`).**
  A knowledge-graph bridge can additionally implement `IGraphOverviewProvider`
  (`QueryCommunitySummariesAsync(entities, maxHops, ct)`). `GraphAwareSearchEngine` calls it with
  an empty entity set when a query mines no entity and returns the community summaries; bridges
  that do not implement it keep the existing empty-context behavior and never call the sub-graph.
  Tests: `GraphOverviewTests`.
- **Page overlap between two rankings (`RankingOverlap`).** `JaccardAtK` and `JaccardDistanceAtK`
  compare the top-k document-id sets of two rankings (order ignored; both empty = 1, one empty = 0);
  `RankBiasedOverlap` weights shared prefixes at each rank with persistence (default 0.9) to see
  order changes. They read `IReadOnlyList<string>`, require no judgments, and sit beside
  `BenchmarkComparer` in `LexiSharp.Benchmarking`; guide in `docs/evaluation.md`. Tests:
  `tests/LexiSharp.Tests/RankingOverlapTests.cs`.
- **Language-support matrix and RAG truncation guidance.** `docs/indexing.md` now states what the
  analyzer ships per language (English/French stemmers and stop words, UAX29-measured script rules,
  no dictionary segmentation, unprobed Thai/Lao/Khmer, FR/EN-only heuristic detection) and how to
  handle provider truncation, tail-preserving chunks for logs, metadata filters and multiple
  chunkings without pretending LexiSharp owns a semantic splitter.
- **Sliding-window retrieval metrics (`RollingNdcgAtK`, `RollingMrrAtK`).** Incremental per-query
  nDCG@k and MRR over either the last N observations or a caller-timed duration, with O(1) update,
  eviction and read (the bounded window stores only score and instant), explicit non-decreasing
  instants, `ValueAt(now)` for time windows, `Reset()`, thread-safe access and graded-relevance
  nDCG. Queries with no relevant/positive document are ignored (`Observe` returns `false`); a bad
  ranking over relevant documents is recorded as zero (`true`). Tests:
  `tests/LexiSharp.Tests/RollingRankingMetricsTests.cs`; guide in `docs/evaluation.md`.
- **Optional ADWIN drift detector for adaptive feedback.** `AdwinDriftMonitor` detects a change in
  correctness without requiring `DriftOptions.ExpectedAccuracy`: it keeps a compressed ADWIN2
  window of bits and compares subwindow means at bucket boundaries, with bounded bucket storage.
  `IDriftDetector` is the common contract with the existing Page–Hinkley `DriftMonitor`;
  `AdaptiveOptions.DriftDetector = DriftDetectorKind.Adwin` and `AdwinOptions` select it when
  `AutoTuneHalfLife` is on, while Page–Hinkley remains the default. Adaptive snapshots are now
  version 2 (version 1 files still load with the Page–Hinkley defaults). Tests:
  `tests/LexiSharp.Tests/AdwinDriftMonitorTests.cs` and the ADWIN auto-tune/snapshot tests.
- **Capability forwarding on classification decorators and the default models.**
  `LinearClassifier` and `DecisionTreeClassifier` now advertise
  `IReinforceableTextClassifier` (they already had the methods; they deliberately stay out of
  `IIncrementalTextClassifier`, whose corpus-parity contract a correction ledger does not meet).
  `CalibratedClassifier`, `ConformalClassifier`, `CorrectingTextClassifier` and
  `SynonymTextClassifier` now forward incremental learning, reinforcement, contextual prediction
  and term weights when their inner model supports them, throwing a clear
  `NotSupportedException` otherwise; `SynchronizedTextClassifier` exposes `SupportsReinforceable`,
  `SupportsTermWeighted` and `TermWeight`. `ClassifierCapabilities` probes recurse through the
  decorators so a wrapper never claims a capability its inner lacks. Tests:
  `tests/LexiSharp.Tests/DecoratorCapabilityTests.cs`; `PublicApiBaseline.txt` updated.
- **Split selection for classification benchmarks.** `classification-tsetlin` and
  `classification-stacking` accept `--split holdout|chronological|article-order` (default
  `holdout`). `chronological` orders by the message `Date` header and refuses to run when dates
  are missing; the prepared `20news-bydate` archive in the harness strips `Date`, so
  `article-order` is the explicit per-category numeric article-id proxy for a time-like suffix.
  The split is reported by name in the benchmark output; the official test split is never read
  by these options.

- **Opt-in per-choice exponential decay in `QueryFeedbackHistory`.** Constructing the history with
  a `RecencyPolicy` gives every `(query, document)` pair its own `(mass, last_at)` clock:
  `Record(query, documentId, reward, at)` decays the signed reward mass from the pair's previous
  instant, adds the reward, and a read with `now` exposes the bounded strength
  `sign(x)(1 - 2^-|x|)` in `[-1, 1]`. The 0…1 max-normalized mode is the default and is
  unchanged; in the decaying mode there is no per-query max division, so old queries and old
  single-document choices actually fade, including in `GetFuzzyAssociationScores`. Timestamps are
  caller-supplied (`Record`, `Seed`, `GetAssociations`, `GetFuzzyAssociations`,
  `GetFuzzyAssociationScores`), untimed members throw on a decaying history, and
  `SnapshotTimed`/`RestoreTimed` persist the instants (`Restore(entries, at)` adopts an old
  untimed snapshot at one instant). Both feedback decorators now carry the instant through
  `Search(query, now, ...)` and `Learn(query, documentId, at)` (payload overloads on
  `FeedbackAwareTextSearchEngine<TPayload>`) and reject untimed calls on a decaying history before
  touching any channel. `QueryFeedbackHistory` is thread-safe (concurrent readers, exclusive
  writers, detached snapshots) and implements `IDisposable` to release its lock. A fresh click
  reads `0.5` instead of the historical `1.0`, so recalibrate
  `maxBoost` for the engine. On SciFact, a fresh one-association-per-query decayed history at
  `maxBoost: 10` reproduces the historical `0.6891`; in a synthetic-age correction scenario (ten
  wrong clicks 180 days old vs one fresh correct click) decayed `H = 30d` reads 0.3753 on the
  73-query subset against 0.2668 undecayed and 0.2550 base, with the detail table and limits in
  `docs/ranking.md`. Integration tests cover per-pair clocks, signed decay, `maxAge`, fuzzy
  absolute strengths, ordering, snapshot round-trip, engine timestamp wiring and the unchanged
  default path (`tests/LexiSharp.Tests/QueryFeedbackHistoryDecayTests.cs`,
  `CalibrationMeasurementTests.FeedbackHistory_Decay_OnSciFact`).

- **Frozen Linear baseline record** (`docs/linear-baseline-freeze.md`, tag
  `linear-baseline-freeze-2026-12-25`): pins implementation commit `41ee7ca`, `LinearClassifier`
  defaults and preprocessing (Epochs 20, lr 0.1, L2 1e-4, min document frequency 2, seed 7,
  binary presence features, no IDF), the validation reference 0.8951 (9,603 fit / 1,697
  validation, reproduced at 1,519 / 1,697; five-seed shuffle mean 0.8928 ± 0.0031), exact
  shared-set SHA-256 text deduplication (11,314/7,532 raw → 11,300/7,525, test deduplicated
  against train), and the final rule: retrain from scratch on all 11,300 deduplicated train
  documents and read the 7,525-document test split once. Also clarifies that the memory curve
  matches feature counts, not byte sizes (512 features: Linear 97.8 KiB vs TM 57.2 KiB), and
  does not establish a winner at an exact 57 KiB budget. Tag history is recorded: moved once from
  `57e5a92` to `c779771` before any test read, documentation-only diff from `41ee7ca`
  (`CHANGELOG.md`, `docs/linear-baseline-freeze.md`, `docs/text-analysis.md`), then fixed. **The
  single official test read was performed on 2026-12-25** on the frozen record (`c779771`,
  implementation `41ee7ca`): retrained on all 11,300 deduplicated train documents (seed 7,
  frozen defaults), **6,084 / 7,525 correct, accuracy 0.8085** on the 7,525 deduplicated test
  documents. No post-test adjustment; the gap vs 0.8951 mixes larger-train retraining and the
  chronological test shift.

- **Sparse inference form for `TsetlinMachineClassifier`.** After training, the bit-packed
  automaton state is compacted to the included literals of each clause and the dense arrays are
  released; predictions are unchanged (verified on 512–4096 validation runs). Persistence writes
  this sparse form as `ClassificationModelSerializer` kind 10 with delta-varint literals (dense
  kind 9 files remain readable and are compacted on load). On 20 Newsgroups validation the
  serialized model falls from 5–40 MiB to ~57–118 KiB (×90 to ×346 over 512–4096 features),
  without changing accuracy.
- **`TsetlinMachineClassifier`, the canonical pairwise Tsetlin Machine.** Ports the reference
  `pyTsetlinMachine` algorithm (bit-packed 8-bit automata, alternating positive/negative clauses,
  pairwise target/random-negative feedback, Type I/Ia/Ib/II updates, one-vs-rest categories) with
  the same chi-square feature selection, `Explain`, `Clauses`, `Describe`, deterministic seeding
  and persistence (`ClassificationModelSerializer`, kind 9, `LoadTsetlinMachine`) as the FPTM.
  `TsetlinMachineOptions` defaults to 256 clauses per class, 20 epochs, margin 50, specificity 32,
  8 literals and 512 features. On the validation holdout (`classification-tsetlin --engine tm
  --per-class 0`, five seeds) it reads **0.6913 ± 0.0216** (seed 7: 0.6959; five-seed ensemble
  0.7183), matching the `pyTsetlinMachine` reference 0.6948 on the same exported matrix and
  improving on the FPTM default 0.6596 ± 0.0137; the linear classifier remains higher at 0.8951.
  The benchmark accepts `--engine fptm` (default) or `--engine tm`; `--test` stays locked.
- **`FuzzyPatternTsetlinClassifier`, an experimental logic-based text classifier.**
  Implements the Fuzzy-Pattern Tsetlin Machine (propositional clauses over Boolean feature
  presence, positive and negative clause pairs so category votes can be signed, fuzzy
  failure-tolerant clause votes, Tsetlin-automaton Type I/Ib/II feedback with no gradients,
  one-vs-rest categories, deterministic for a seed). Exposes `Train`, `Predict`,
  `PredictBest`, `Explain`, `Clauses` and `Describe`; vocabulary is capped to the
  `FuzzyPatternTsetlinOptions.MaxFeatures` terms most associated with categories by chi-square.
  `FuzzyPatternTsetlinOptions` exposes clauses per class, epochs, vote margin, specificity,
  clause-size cap, fuzzy tolerance, temperature and seed. Persisted by
  `ClassificationModelSerializer` (kind 8, feature-space hash verified on load). On the
  full validation holdout (`classification-tsetlin --per-class 0`), the current defaults
  (128 clauses, margin 14, strict clauses with `MaxFuzzyFailures = 1`) read
  **0.6596 ± 0.0137** over five seeds (Naive Bayes 0.8179, linear 0.8951, greedy tree 0.3618);
  a probability average of the five seeds reads **0.7154** at five times the cost. The test
  split is only read with `--test` on a frozen configuration. Shuffling the non-target category
  feedback order moved the earlier 32-clause fuzzy default from 0.4793 ± 0.0355 to
  0.5056 ± 0.0241; strict clauses with 128 clauses then raised it to 0.6596. The experimental
  `FeedbackCandidateLimit` option (default `0`, exhaustive) narrows clause feedback to present
  features, included literals and top frequent candidates; measured on the earlier default it
  read 0.3498 ± 0.0368 against 0.5056 ± 0.0241, so it stays opt-in. The
  `classification-collaboration` benchmark compares the lanes together on the validation holdout
  (blend weights and fallback threshold tuned on an inner holdout): 5-seed means are NB 0.8179,
  FPTM 0.6596, NB+FPTM blend 0.8301, linear 0.8951, linear+FPTM blend 0.8977 and confidence/OOV
  NB→FPTM gate 0.8198 (NB coverage 0.963). Exact McNemar per seed: Blend vs NB p =
  0.0022/0.0086/0.1686/0.0022/0.0642 (3 of 5 below 0.05); BlendLin vs Linear p =
  0.4583/0.7552/0.7011/0.0351/0.8388 (only 1 of 5, mean gain +0.0026); Gate vs NB never
  below 0.2. The linear+FPTM gain is not demonstrated and costs the FPTM training; the linear
  classifier remains the practical choice. Pushing capacity beyond the default did not help:
  256 clauses / T=50 / LF=1 read 0.6358 ± 0.0214 over three validation seeds against
  0.6596 ± 0.0137 for 128 / T=14 / LF=1; a minimum document-frequency filter was neutral up to
  5 and degraded at 10–20.
- **Disagreement-only binary gate (`classification-disagreement-gate`).** Trains a binary
  L2 logistic gate only on OOF Linear/TM disagreements, with OOF-fitted temperatures, predicted
  class indicators/interactions, OOF CV selection among feature sets and L2, threshold on OOF CV
  scores, grouped document bootstrap and a pre-written stop rule. Over five seeds the oracle
  potential on outer disagreements is +45 to +55 documents (`c`), while always-TM net is
  -298 to -390 (`c-b`). The OOF-selected gate has OOF CV precision 0.496-0.567 but outer
  precision 0.319-0.456 at 7.8-13.8% coverage; net outer gains -3/-5/+7/+4/-4 docs, mean accuracy
  0.8926 vs Linear 0.8928 (McNemar p >= 0.37, 0/5 significant). Stop rule fails: no gain
  demonstrated with these features; keep Linear. The validation split is now a development set;
  the official test stays reserved for one final frozen-configuration read. The `--per-class
  100` fast split gives -0.0483 (-29 docs over 2 seeds x 300), likely from estimation variance
  (weaker base models, 46.5% discordant outer rate) plus OOF-to-outer selection shift; the
  pairing audit (`mask net == corrections - regressions`) is consistent, so it is not a gate
  bug. `classification-tsetlin` and `classification-collaboration` defaults moved from
  `--per-class 100` to `--per-class 0` (full validation); the fast split is explicit only.
- **Verification controls for Linear+TM (`classification-pair-meta`).** Adds simple disagreement
  rules (choose TM / higher confidence / higher margin), per-category Meta-vs-Linear deltas, an
  OOF audit (fold partition, train/eval ID collisions, missing predictions, fit/validation ID
  overlap) and an exact save/load prediction replay check; exits non-zero if an audit fails.
  Five-seed results: simple disagreement rules read 0.6913 (TM) / 0.8378 (higher confidence) /
  0.8374 (higher margin) vs Meta 0.8919 and Linear 0.8928; per-category deltas range from -2.92
  pt (`comp.sys.ibm.pc.hardware`) to +5.26 pt (`talk.religion.misc`); OOF audits have zero
  overlap/collisions/missing predictions on every seed; save/load replay has zero probability
  mismatches for both models.
- **Rich Linear+TM meta-model and error matrix (`classification-pair-meta`).** Trains a
  regularized logistic meta-model on 3-fold OOF Linear/TM log-probabilities, raw probabilities,
  margins, entropy, confidence and disagreement, tuned on a stratified split of OOF, and prints
  the 4-way error matrix. Over five validation seeds it reads 0.8919 vs 0.8928 for Linear alone
  (seed 7 0.8963 vs 0.8951, p = 0.9007; none significant). The matrix shows why: meta catches
  48.6% of the 249 TM-only cases (TM confidence 0.873 vs Linear 0.611) while breaking 8.4% of the
  1,958 Linear-only cases; the TM is also overconfident in the 661 both-wrong cases (0.724
  mean confidence, 6.6% meta correct). No gain is demonstrated with these features; later
  gating experiments also failed to harvest the oracle complementarity, so Linear remains the
  reference and TM stays an experimental standalone model.
- **Controlled negation ablation and Linear+TM pair (`classification-clauses`,
  `classification-pair`, `TsetlinMachineOptions.AllowNegatedLiterals` /
  `MaxNegatedLiteralsPerClause`).** Disabling negated literals drops TM validation accuracy
  from 0.6779 (3 seeds) to 0.5724; capping them at 1/2/4 per clause gives 0.5441/0.5413/0.5669,
  so negative literals carry essential exclusion evidence rather than merely parasitic noise.
  Activation correlations over validation are near zero across classes (mean r 0.006–0.009;
  <=0.5% of pairs with |r|>=0.5), while within-class same-polarity clauses have mean r 0.086
  and 4.2% above 0.5: the literal overlap is not behavioural duplication. Over five seeds the
  pure Linear+TM pair reads 0.8954 vs Linear 0.8928 (TM right on ~25–31% of Linear errors,
  but inner-selected blend nets only +0.0026; McNemar p >= 0.26; pair oracle 0.9221).
- **Clause diagnostics benchmark (`classification-clauses`).** Reports non-empty/empty clauses,
  literal counts and polarity, exact duplication and class literal-set overlap, activation and
  positive/negative matches per document on validation, per-category recall, and coverage of
  Linear's top-10 positive features. On default TM seed 7: 5,103/5,120 non-empty clauses, 6.85
  literals/clause, 83.4% negated literal references, 0 contradictions, 31 within-class duplicates,
  167 cross-class shared signatures, literal-set Jaccard 0.654 between classes, 199 never-active
  clauses, and 52.0% coverage of Linear top-10 positive features (49.5% as positive literals).
  A one-at-a-time sensitivity probe around `C=256, T=50, s=32` (0.6959 seed 7) found the defaults
  near the local optimum; `C=512` read 0.7000 ± 0.0081 over five seeds vs 0.6913 ± 0.0216, with a
  mixed paired direction, so the default is unchanged. Also made explicit in the linear-model docs
  that `Learn`/`Unlearn` is an additive logit correction ledger, distinct from batch training and
  from probability recalibration.
- **Experimental stacking benchmark (`classification-stacking`).** Combines Naive Bayes, the
  linear classifier and the canonical Tsetlin Machine through a multinomial logistic meta-model.
  Base probabilities on the fit split are generated out-of-fold; meta hyperparameters (raw vs log
  probabilities and L2) are chosen by cross-validation on those out-of-fold predictions; the outer
  validation holdout is read once per seed and the test split is not evaluated. Over five seeds the
  stacker reads **0.9038 ± 0.0027** against **0.8951** for Linear alone (mean gain +0.0088, better
  on 5/5 seeds; exact McNemar p = 0.3425/0.0183/0.0869/0.0119/0.1550, 2 of 5 below 0.05). The
  base-model oracle is 0.9482, so the gain is modest; Linear remains the simple default.
  An optional static-embedding centroid lane (`--embedding-model <Model2Vec dir>`, measured on
  `potion-base-8M`) reads 0.6847 alone and changes the stacker to 0.9028 ± 0.0016 (mean -0.0011
  vs the lexical stacker; McNemar p = 0.3203/0.0396/0.1619/0.0925/0.1619) even though the
  four-model oracle rises to 0.9610; static word vectors do not help here.
- **Accuracy/memory benchmark (`classification-memory`).** Compares the linear classifier with a
  top-k chi-square vocabulary or deterministic feature hashing against the Tsetlin Machine with
  dense automaton state and a sparse compressed inference representation (only included literals,
  varint-encoded) at 512–4096 features on validation. The compressed TM reproduces dense
  predictions exactly and is ~90×–346× smaller (57–118 KiB vs 5–40 MiB), but the TM never reaches
  0.80 accuracy (0.668–0.688). Linear reaches 0.80 at 1024 top-k features (~195 KiB) and 0.85 at
  2048 (~389 KiB); hashing reaches 0.80 only at 4096 (~776 KiB) and never 0.85.
- **`LexiSharp.StaticEmbeddings`, Model2Vec static embeddings in pure managed code.**
  `StaticEmbeddingModel` reads a Model2Vec checkpoint (`model.safetensors` with `F32`, `F16` or
  `I8` embeddings, optional `weights` and `mapping`; `config.json`; `tokenizer.json` or a
  `vocab.txt` fallback) and implements `IEmbeddingProvider`, `IBatchEmbeddingProvider`,
  `ITokenEmbeddingProvider` and `IEmbeddingSignatureProvider` with no native library, GPU or
  network call, so it is WebAssembly- and NativeAOT-safe. `StaticEmbeddingTokenizer` reproduces
  the reference BERT WordPiece pipeline (literal added tokens, BERT normalization including the
  Unicode `İ` lowercase case, CJK spacing, punctuation isolation, greedy WordPiece,
  character pre-truncation, token truncation and unknown-token removal) and the multilingual
  Hugging Face `tokenizers` pipelines used by Model2Vec checkpoints: `Sequence`, `Precompiled`
  SentencePiece charsmap, `Replace` (string/regex), `Strip`, `Lowercase` and Unicode normalizers;
  `Whitespace`, `WhitespaceSplit`, `Metaspace` and `FixedLength` pre-tokenizers; `WordLevel` and
  `Unigram` (including byte fallback) models; and `added_tokens` with
  `single_word`/`lstrip`/`rstrip`/`normalized` matched with a compact longest-match trie. This
  covers `potion-multilingual-128M`, `blink-multilingual-64M`, `potion-code-16M` (`F64` weights
  included) and `M2V_base_glove`; sparse `shimmer` checkpoints are not dense embeddings and stay
  unsupported. `F16` and `I8` embedding matrices stay in their stored width in memory and are
  widened per token when pooled instead of being copied into a full `float[]` on load (the int8
  multilingual checkpoint holds ~64 MB of weights rather than 256 MB). Real-checkpoint parity
  against Model2Vec Python was measured on `potion-multilingual-128M`, `blink-multilingual-64M`
  (F32 and int8), `potion-code-16M` and `potion-code-16M-v2`; on the German/Italian/Dutch
  `ellamind/wikipedia-2023-11-retrieval-multilingual` passages, `blink-multilingual-64M-int8`
  beats BM25 and its RRF hybrid improves on both lanes, while `potion-multilingual-128M` trails
  BM25. `StaticEmbeddingTokenizer` parses the standard `tokenizer.json` directly from UTF-8 with
  `Utf8JsonReader` and builds the Unigram trie from pooled byte buffers; frozen category tables from
  `unicode_categories` 0.1.1 make BERT punctuation/clean-text/combining-mark classification match
  `tokenizers` 0.21.4 across a 1,137,156-string Unicode sweep, with
  `scripts/check-tokenizer-parity.py` as the reproducible differential fuzz tool. Embedding
  matrices are read in place from the safetensors buffer for F32/F16/I8 instead of being copied
  into a widened `float[]` (the WASM demo reports its parse stages and avoids the copy), and
  `InMemoryVectorSearchEngine` stores document norms at insert instead of taking a square root on
  every query scan. Blazor WebAssembly has no `string.Normalize`; the core tokenizer falls back to
  a generated Unicode folding table so accented and multilingual documents tokenize in the
  browser. The WASM demo now also pins `minishlab/blink-multilingual-64M-int8` behind a second
  button and `?model=hf-multilingual`, streams downloads with progress, caches pinned files in
  browser Cache Storage, reports MiB consistently and includes six multilingual sample documents
  and query chips next to the English corpus. The browser loader computes the safetensors part of
  `EmbeddingSignature` with WebCrypto over the cached blob and caches a binary parsed-tokenizer
  snapshot produced by the first parse; headless Chromium parsed a fresh 72.1 MiB multilingual
  load in 1.7 s and a cached repeat in 10.9 ms (2.3 s end to end). Pooling averages token
  vectors with optional per-token weights and vocabulary mapping, divides by the token count and
  L2-normalizes when configured; unknown or empty text yields the zero vector. `StaticEmbeddingModelOptions`
  overrides `normalize`/`max_length`, and the effective settings and model data feed the
  `EmbeddingSignature` checked by dense indexes. No model ships in the package.
- **`lexisharp mcp`, a generic Model Context Protocol server over any local corpus.**
  `lexisharp mcp [<dir>] [--model <dir>] [--analyzer default|english] [--top-k <n>]` serves the
  folder over stdin/stdout (newline-delimited JSON-RPC 2.0, diagnostics on stderr) with tools
  `search`, `fetch`, `explain`, `facets`, `stats` and — when `--model` loads a Model2Vec
  checkpoint — `similar`. Without a model search is BM25 lexical; with one it is hybrid
  Reciprocal Rank Fusion over BM25 and the static-embedding dense lane, with per-lane
  contributions in the structured result. Successful calls return both readable text and
  snake_case `structuredContent`; protocol and execution errors follow the MCP/JSON-RPC
  conventions.
- **Model2Vec wired into the existing retrieval seams.** `BenchmarkConfig.Dense(provider)` and
  `BenchmarkConfig.HybridDense(provider)` measure any `IEmbeddingProvider` over a corpus with
  `CorpusBenchmark`. `lexisharp search --model <dir>` fuses BM25 with a static Model2Vec lane by
  RRF, and `--mode lexical|dense|hybrid` selects BM25 only, static embeddings only (through
  `InMemoryVectorSearchEngine`), or the default hybrid (refused against a segment store, which
  holds no document text); `lexisharp benchmark
  --configs static,hybrid-static --model <dir>` runs the new configurations,
  `bench/LexiSharp.Eval --static-model <dir>` adds dense and RRF rows to a BEIR run, and the Rag
  and server demos accept `--model <dir>` to replace their hashing vectors for MMR, dense lanes
  and dense classifiers while keeping the model-free default. The server demo reports the
  provider name, dimension and signature in `/api/meta`. No checkpoint is bundled.

### Changed

- **Metadata filters and exclusions gate lexical folds before scoring.** `RankedTextSearchEngine`
  now builds one request-scoped `OrdinalEligibility` cache and passes it through the internal
  `IAccumulatingIndex`/`ISpanAccumulatingIndex` and plan overloads (`AccumulateGated`,
  `AccumulateResolvedGated`, `TryAccumulate*Gated`, `TryScore*Gated`). In-memory, segment,
  segment-chain and overlay folds plus BM25/BM25+/BM25L/TF-IDF and cursor walks skip ineligible
  postings before weight computation or `ScoreAccumulator.Record`; exclusions short-circuit
  through `IOrdinalIdIndex.IdAt` before document decoding, and fold/finish/sink share the cache.
  Decorators forward through their inner index; indexes/plans without the capability fall back
  to the finish gate with identical pages, scores, ties, traces, facets and allocations without
  filters. Tests: `AccumulateFilteredQueriesTests`, `CursorPassParityTests`,
  `ScoringPassSelectionTests`, `FilteredSearchAllocationTests`, segment-chain/overlay suites,
  `QueryPlanParityTests`. When
  `SearchOptions.Filters` or `ExcludedDocumentIds` is present, `SparseTextSearchEngine` builds one
  ordinal eligibility array per query and `FoldEntry` skips rejected documents before accumulating
  any score; unfiltered queries rent no array and keep the previous path. Pages, scores, ties,
  offsets and `MinimumScore` are unchanged (`SparseFilterBeforeScoringTests`). Measured toward 2–3×
  at 10 % selectivity and 1–2× at 1 % on SPLADE-v3 vectors, with no measurable unfiltered cost; the
  benchmark lane (`sparse-engine --filters`) and limits are in `docs/benchmarks.md`. The lexical
  accumulation path is unchanged (its plans would have to decode documents per posting).

### Fixed

- **`LanguageAwareTokenizer` markers on short queries.** The French and English marker
  lists were matched with surrounding spaces, so `le`, `les`, `de`, `le chat` and
  sentence-initial `Les chats dorment` had no marker and fell to the default English detector.
  Markers now match as whole words at any position (so `desk` still does not match `des`); an
  ambiguous unaccented content word (`table`, `deploiement`) still falls to the default — the
  heuristic's limit remains explicit. Tests: `LanguageDetectionTests` marker-boundary and
  tokenizer-selection cases.
- **`WordSegmentation.UnicodeWordBoundaries` no longer drops standalone one-code-point terms by
  default.** Han ideographs, Hiragana, emoji and configured symbols emitted by the UAX29 scanner
  are kept even when `KeepSingleCharTerms` keeps its default `false`; that option still filters
  ordinary one-character word terms (for example a one-letter tail chunk). This fixes an index
  of `東京`, `きょう` or `👍` tokenizing to nothing under the mode's defaults without changing
  the measured Lucene parity configurations. Docs: `TokenizerOptions` and `docs/indexing.md`.
  Tests: `UnicodeWordBoundaryDefaultTests`.

## [1.6.0] — 2026-12-16

### Added

- **Chunking seam with a sentence-grouping reference.** `ITextChunker` cuts a document's text
  into `TextChunk`s (text, reading-order index, and — for verbatim slices — the
  `Start`/`Length` span in the source; `Start = -1` marks synthesized text), and
  `DocumentChunking` applies any chunker to `LoadedDocument`s: the folder path
  (`MarkdownLoader.LoadDirectory(...)` then chunking) in one stage, whichever loader produced
  the documents, with each chunk document carrying the source's fields/category/text fields plus
  `source`, `chunk_index`, `chunk_start` and `chunk_length` provenance fields and a
  `"<document>#<index>"` id. The one implementation LexiSharp owns, `SentenceTextChunker`,
  groups the sentences `SentenceSplitter` already reports into chunks within a budget —
  characters by default, or a caller-supplied `measure` (e.g. a model token count; the measure
  sees each candidate slice whole) — each chunk a verbatim source slice — chosen because
  token-aware, semantic and structure-aware chunkers each import an owner (a model's tokenizer,
  embeddings, a parser)
  the core does not have, so those remain caller implementations of the seam, and a caller who
  already has chunks indexes them directly without a chunker at all. An over-budget sentence is
  kept whole rather than split mid-sentence, chunks do not overlap, and the 1200-character
  default is an unmeasured starting point. A chunker that returns null, a chunk for the wrong
  document or a duplicated index is rejected by name instead of being indexed.
- **Context packer under a caller-measured budget.** `IContextPacker` packs an already-ranked
  page into the bounded context handed to a generation model, complementing `IContextCompressor`
  (which shrinks each hit alone) with a budget across hits; `ContextPacker` is the reference
  implementation. It keeps the caller's rank order and never re-ranks or truncates: a hit that
  does not fit whole is skipped and the scan continues so a smaller later hit can still fill the
  budget, duplicate ids/texts keep their first occurrence, and zero/non-finite scores and blank
  texts carry no evidence. The budget's unit is the caller's `Measure` (characters by default),
  so no model tokenizer is owned. `PackedContext` carries the joined text plus one
  `PackedContextItem` per included hit — id, score, source document id and source span read from
  the chunk fields when stamped — as the citation surface for the packed passages.
- **Parent expansion for packing (retrieve small, pack big).** `ParentExpandingContextPacker`
  decorates any `IContextPacker`: it replaces each chunk hit with its parent document's full
  text, resolved by the caller from their own ledger by `source` id (consulted once per distinct
  source per pack; exceptions propagate), before the inner packer applies the budget — so the
  packed context carries the surroundings a chunk loses at its boundaries, and two hits of one
  parent become one passage at the better hit's rank and score. A source the resolver cannot
  produce (null or blank) keeps its chunks unchanged, spans included. The stated trade: an
  expanded passage cites its parent document with no span, where the plain packer cites the
  chunk at character precision.
- **RAG sample.** `samples/LexiSharp.RagDemo` runs the whole path in a terminal with no model:
  a folder of markdown notes → `SentenceTextChunker` chunks → BM25 over chunks → MMR over
  hashing vectors → the hits packed under a budget both ways (`ContextPacker` with span
  citations, `ParentExpandingContextPacker` against the sample's ledger), so the
  precision-for-context trade is visible in one run. `--dir` points it at your own notes;
  `--query` (repeatable), `--budget` and `--chunk-budget` size the run.
- **Recursive chunking and a markdown section chunker.** `SentenceTextChunker` no longer keeps an
  over-budget sentence whole: it groups paragraphs first (a chunk never straddles a paragraph
  boundary), then sentences inside an over-budget paragraph, then falls back to clauses, words
  and a hard character split — every chunk still a verbatim source slice with its span, so a
  single-sentence log or legal document chunks within budget instead of producing one enormous
  chunk. `overlapSentences` optionally re-seeds sentence-group chunks with the previous chunk's
  last sentences (same paragraph only; default 0, no duplicated text). `MarkdownTextChunker`
  makes markdown headings hard section boundaries — never merged across, heading verbatim at
  its section's first chunk, fenced lines never headings — and delegates grouping inside each
  section to an inner `ITextChunker`, rebasing spans onto the whole document.
- **`SentenceSplitter`.** Splits text into sentences and returns `SentenceSpan` values
  (`Start`/`Length`/`End`, `Slice`) instead of strings, so a highlight, a snippet and an extractive
  summary share the same source offsets. The terminator and any closing quote or bracket belong to
  the sentence; spans never include surrounding whitespace. Splitting is conservative by design:
  an abbreviation, a single-letter initial, a dotted initialism, a decimal and a domain name do not
  end a sentence, and when two readings are plausible the splitter does not split. The built-in
  abbreviation list is English and French and is replaced through
  `SentenceSplitterOptions.Abbreviations`; a single line break is whitespace rather than a boundary
  (a blank line is), and a list marker such as `1.` is read as a sentence end. The splitter is
  immutable, safe for concurrent use, and allocates the result list only — sentences are slices of
  the caller's text.
- **`PermutationImportance`.** Measures how much a trained classifier relies on each term by
  permuting that term's presence across the corpus — keeping its document frequency — and reading
  the score drop. It is model-agnostic on purpose, so the same pass covers Naive Bayes, the linear
  model, a tree, a forest and a blend, including the models that have no per-term weight to
  inspect. On a dense model the term is measured through the embedding, so the number describes the
  pair rather than the vector space. `PermutationImportanceOptions` selects the tokenizer the model
  was trained with (a model does not expose it), the terms (`Terms`, or the `MaxTerms` most frequent,
  default `20`), the permutations per term (`Repeats`, default `5`), a fixed `Seed` (default `7`,
  so a report is reproducible) and the metric (`Accuracy` by default, or `MacroF1`). A permuted
  document is rebuilt from its token stream with the term removed or appended, so punctuation is
  not preserved and a tokenizer that is not idempotent is measured together with the model. A term
  carried by every document or by none cannot be permuted: its importance is `0`, which means the
  pass could not test it, and the automatic selection skips those terms. Cost is
  `terms × repeats` prediction passes over the corpus. The mean over repeats is a point estimate,
  not a confidence interval.
- **`CrossValidator`.** k-fold cross-validation over a labelled corpus: `Split` returns the folds
  and `Evaluate` trains a fresh model per fold and scores the held-out one. The split is
  deterministic for a `Seed` (default `7`) and stratified by default — each category is dealt
  across the folds so every fold keeps the corpus proportions and fold sizes stay balanced.
  `CrossValidationReport` carries per-fold accuracy and macro-F1, their mean and sample standard
  deviation, and the method name. The standard deviation is the spread of the fold scores, not a
  confidence interval: the folds share training documents, so their errors are correlated; a paired
  comparison belongs on the same folds, with `SignificanceTests`' McNemar or paired bootstrap. A
  category absent from a fold's training set cannot be predicted there, and those rows are scored
  as errors rather than dropped.
- **Standalone BM25 reranker over any shortlist.** `Bm25Reranker` implements `IReranker` and
  `IRerankerExplainer` over `SearchResult`s without requiring a LexiSharp index — built for
  shortlists coming from a vector store, EF Core, a remote search API or a language model — and
  ranks raw strings through `RankTopK`/`RankTopKAsync`, returning each match's original zero-based
  index, original text and score. It uses the same distinct-query-term, double-precision BM25
  arithmetic as a default `Bm25Scorer`, drops unmatched and non-finite scores, honors
  `limit`/`minimumScore`, keeps incoming order on ties, and explains itself with one
  `bm25:<term>` signal per matched query term. `Bm25CorpusStatistics` (sync and async creation)
  snapshots full-corpus document frequencies, token count and average length for reuse across
  arbitrary shortlists; omitting it treats each shortlist as its own corpus so the reranker needs
  no upfront corpus pass. `Bm25RankedText` carries the raw-text result. All types are BCL-only,
  net10.0, and safe for concurrent queries.
- **`ITextSearchEngine.SearchInto`.** Searches and writes the ranked page into a caller-owned
  `Span<SearchResult>`, returning the number of rows written. The built-in in-process engines write
  directly into the destination, so returning a page of ten costs 232 B instead of 496 B on the
  benchmark corpus (680 B before the accompanying pooling pass). The interface method has a
  default implementation that forwards to `Search` and copies, so custom engines remain
  source-compatible. `SynchronizedTextSearchEngine` forwards it under its read lock, and the
  in-memory vector and sparse engines also override it, so the three built-in in-process engines
  write the page directly into the caller's buffer; string overloads avoid materializing a query
  that is already a string.
- **`CharNGramTokenizer`.** An `ITokenizer` decorator that expands every term of the wrapped
  tokenizer into the term itself plus its character n-grams (`CharNGramTokenizerOptions`:
  `NGramMin`/`NGramMax` default 3–5, one space of word-boundary padding per side by default,
  `IncludeOriginalTerm`), so a misspelled or morphologically varied word still shares most of its
  features with the trained form instead of falling out of vocabulary. It deliberately does not
  implement `ISpanTokenizer`: a gram is not a source slice at a word position, and overlapping
  grams would corrupt highlighting and phrase matching, so it wraps what a classifier counts, not
  what an index stores. Measured on a 5,000/2,000 subject-and-body split of 20 Newsgroups:
  wrapping Naive Bayes moved accuracy 0.680 → 0.707 clean (124 fixed against 69 broken, McNemar
  χ² = 15.7) and held it at 0.711 / 0.714 with synthetic typos in 10% / 20% of test words, where
  the unwrapped model scored 0.689 / 0.687; the same wrapping moved the linear classifier
  0.748 → 0.720. The token count multiplies several-fold and training and prediction cost follows
  it, so it is an opt-in for count-based models, to be measured on the caller's corpus.
- **`NearDuplicateDetector`.** Groups near-duplicate documents by MinHash signatures over token
  shingles (default: 3-token shingles, 128 hash functions). `ComputeSignature` signs one text or
  document; `MinHashSignature.EstimateJaccard` reads the similarity estimate from the agreeing
  fraction (standard error about `sqrt(J(1−J)/128)`). `FindGroups` generates candidate pairs by
  LSH banding (default 32 bands × 4 rows) and confirms each pair with the exact Jaccard
  similarity of the shingle sets against the threshold (default 0.8), so the estimate
  accelerates the search without deciding it. Grouping is transitive, documents with no tokens
  never group, and ids must be non-empty and unique. The permutation coefficients come from a
  SplitMix64 generator seeded by `MinHashOptions.Seed` (default 7), so signatures are identical
  across runtimes; `MinHashOptions.Tokenizer` selects the term space (default
  `Tokenizer.Default`), without which signatures from different tokenizers are not comparable.
- **`FeatureSelector`.** Selects the terms worth training on by chi-square association with a
  category and filters corpora and prediction texts down to them. A term's score is the maximum
  over categories of the chi-square statistic of its document-presence table (present or absent ×
  in the category or not), ties broken by ordinal term order; `FeatureSelectionOptions` caps the
  vocabulary (`MaxTerms`, default 5000), floors document frequency (`MinDocumentFrequency`,
  default 1) and selects the tokenizer (default `Tokenizer.Default`).
  `FeatureSelector.FilterDocuments` rebuilds each document from its surviving tokens — ids,
  categories and metadata preserved, punctuation dropped — and `FilterText` does the same for one
  prediction text. The selection is model-agnostic, so it serves classifiers with no vocabulary
  control of their own. Measured on a 5,000/2,000 subject-and-body split of 20 Newsgroups:
  keeping the top 5,000 of 74,646 terms moved Naive Bayes 0.680 → 0.735 (McNemar χ² = 39.1) and
  the linear classifier 0.748 → 0.766 (χ² = 4.4). Mutual information matched chi-square on Naive
  Bayes but moved the linear model backwards (0.731), and document-frequency pruning reached
  only 0.722 / 0.704, so chi-square is the shipped metric. The count is that split's answer, not
  a constant — choose it by cross-validation — and the selection must be computed on the
  training corpus only, or the scored documents' labels leak into the vocabulary.

### Changed

- **Search window, phrase-gate and stop-word path allocations.** `TopRankedWindow` rents its entry
  buffers from `ArrayPool` and returns managed references cleared; the list-returning `Search` drops
  from 680 B to 496 B at Limit 10. Phrase matching reads position slices from
  `InMemoryTextIndex` through an internal memory contract instead of boxing an `ArraySegment<int>`
  or materializing `int[]` per candidate term: a phrase query drops from 475 KB to 1.6 KB (1.3 KB
  with `SearchInto`) and gains 23–29 % throughput at 1–8 callers on the benchmark corpus. A phrase
  candidate intersection through `IPhraseCandidateIndex` then enumerates only the matching
  documents and raises phrase throughput another 2.6–3× at 1–8 callers. Stop-word filtering uses
  span lookup and no longer forces a query onto the materializing tokenizer path.
- **A query no term of which is in the vocabulary no longer runs the string pipeline.** The span
  pass reads the document frequencies it needs anyway and, when every term is absent, returns the
  empty page on the spot instead of parsing, planning and folding nothing. On the benchmark corpus
  a query matching nothing drops from 664 B to 96 B with `Search` and from 640 B to 72 B with
  `SearchInto`, and from 632–706 ns to 270–287 ns per query on the same host. The cost sheet keeps
  the query's token count and its `score` stage with zero documents scored.
- **The query-syntax gate no longer parses a query that uses no syntax.**
  `QuerySyntax.EnsureSupported` used to call `Detect` — tokenizer, term list, `ParsedQuery` — to
  discover that a plain query uses none of the features it is asked about; it now returns as soon
  as `QueryParser.IsPlain` says so. `Search` and `SearchAsync` pay that on every engine, not only
  the caller-buffer overload: on the embedding-backed engines a plain search drops from 1,048 B to
  736 B (sparse) and from 576 B to 192 B (dense). An internal slice overload lets an engine check a
  span without materializing it, and the method still throws exactly what it threw before, with the
  same message, for every query that does use the grammar.
- **`InMemoryVectorSearchEngine.SearchInto(ReadOnlySpan<char>)` no longer materializes its query on
  a cache hit.** The query-embedding cache is read through
  `Dictionary<string, float[]>.AlternateLookup<ReadOnlySpan<char>>`, so a slice query answered from
  it costs the page and the window — 72 B instead of 504 B on the benchmark corpus, the same as the
  `string` overload. A query that has to be embedded still becomes a string, because
  `IEmbeddingProvider` takes one; the sparse engine's slice overload keeps its 24 B for the same
  reason.
- **The document-at-a-time cursor pass now costs what the query's postings cost, not what the corpus
  costs.** The block walk started at ordinal 0 and stepped a block at a time to the end of the index,
  clearing 64 score slots and 64 presence flags in each: 157 blocks for a tail query at 10,000
  documents, 1,563 at 100,000. It now jumps to the block holding the next posting and tracks presence
  in a 64-bit word, so what the sink is offered — the same documents, in the same ascending order,
  summed in the same order — is unchanged while the walk follows the entries. Through `SearchInto` at
  `Limit: 10` on the benchmark corpus's Zipf queries, `p50` drops from 15.5 to 1.9 µs at df 10 and
  from 17.4 to 2.7 µs at df 33 over 10,000 documents, and from 106.6 to 1.6 µs at df 9 and from 137.0
  to 19.7 µs at df 367 over 100,000. The per-term weight and posting-array tables are rented from
  `ArrayPool` and cleared on return, and the cursor array lives on the stack up to 64 query terms,
  which takes a cursor query from 408 B to 264 B. `DocumentAtATimeTests` pins the traversal's offer
  order across blocks, and `CursorPassParityTests` gains a fixture whose postings skip blocks.
- **The cursor pass's density rule was refitted against the generation-stamped accumulator.** The
  cap `df <= N/200` was fitted in October 2026 against an accumulator that cleared a corpus-sized
  buffer per search; generation stamps removed that clear, and re-measuring both passes forced on
  one build (alternating batches through `SearchInto`, `Limit: 10`) puts the accumulator ahead at
  every measured reach at or above the accumulation floor at 100,000 documents (cursor 1.14× at
  df 10 to 1.49× at df 250) and at 500,000 (1.13× at df 1,000 to 1.43× at df 2,505). The divisor is
  now 20,000 — the accumulation floor's own scaling — so the cursor pass is taken only at the
  sparsest reach that takes an accumulating pass at all, and sparse queries up to 500,000 documents
  take the accumulator instead, 1.13–1.49× ahead of the pass they left at those reaches. No page
  changes: `ScoringPassSelectionTests` pins the selection, and the parity tests still force both
  passes against each other. Corpora above 500,000 documents are not measured; the floor-shaped cap
  leaves the pass in place at the sparsest reaches for the case where the accumulator's corpus-sized
  arrays outgrow the processor cache.
- **The per-query engine objects are pooled.** `TopRankedWindow`, `ScoreAccumulator` and the BM25
  span query plan (with its `double[] idf`, now rented) are returned to `ConcurrentBag` pools
  instead of being allocated per search; the engine disposes the span plan when the span pass ends.
  A plain hit through `SearchInto` drops from 232 B to **0 B** in steady state on the benchmark
  corpus, a miss drops from 72 B to 0 B, and the list-returning `Search` drops from 496 B to
  264 B (the page array). `QueryAllocationBreakdownTests` pins the caller-buffer hit at 64 B. The
  dense and sparse engines rent the window the same way.
- **The query-rewriting decorators forward `SearchInto` to their inner engine.**
  `FuzzyTextSearchEngine`, `CorrectingTextSearchEngine` and `ReweightingTextSearchEngine` build
  the rewritten (or reweighted) query exactly as their `Search` does and hand it to the inner
  engine's caller-buffer search, so the returned page is written into the caller's buffer instead
  of a fresh array; `DecoratorSearchIntoTests` pins the page against `Search`, truncation
  included. The decorators that fuse or re-rank candidate lists internally keep the default
  forwarding implementation.
- **`SparseTextSearchEngine` memoizes query embeddings, as the dense engine does.** Repeated
  queries against a real provider no longer re-embed: the cache is bounded at 64 entries, cleared
  when full and on every mutation, and the span overload reads it through
  `AlternateLookup<ReadOnlySpan<char>>`, so a cache hit materializes nothing. The window resolvers
  are held as fields (a method-group conversion allocated two delegates per query) and the fold
  enumerates a concrete `Dictionary<string, float>` by value. A repeated sparse query through
  either `SearchInto` overload now reads **0 B** in steady state, down from 472 B (string) and
  496 B (span); `SearchIntoSparseDenseTests` pins the budget at 128 B. The public surface is
  unchanged — `Search` and `SearchAsync` read the same cache.

## [1.5.0] — 2026-12-11

### Changed

- **`LexiSharp.MessagePack` moves to MessagePack 4.1.1.** The wire format does not move with it: the
  LZ4 envelope is still the v3 one, so an index or a sparse engine saved by an earlier build loads
  unchanged, and two committed fixtures written by 1.4.0 pin that rather than assert it. The cost is
  in the dependency graph — `MessagePack.LZ4` brings native LZ4 binaries (x64 and arm64, no x86 and no
  WebAssembly), and a consumer that also references `MessagePack` 3.x directly is unified onto 4.x and
  must migrate its own serialization code.
- **`OnnxInferenceScheduler` runs inference on its dedicated worker thread.** The worker awaited the
  queue, and an await gives the `LongRunning` thread back, so every inference ran as a ThreadPool
  continuation; when the pool was busy it started seconds late. The worker now blocks on the queue on
  its own thread, which is what "dedicated workers" was already documented to mean. No API change.

## [1.4.0] — 2026-12-11

### Added

- **`PersistentEmbeddingCache.TryGetTextEmbedding` and `SetTextEmbedding`.** A caller can now read a
  cached vector without computing it, and store a vector computed elsewhere (for example by a batch
  encoder) so the next call returns it. Both share the existing role-aware key and write throttle.

### Fixed

- **Vulnerable transitive dependency in the Blazor WASM demo** (CVE-2026-136568): upgraded
  `Microsoft.AspNetCore.Components.WebAssembly` and its dev server to 10.0.16. The 10.0.15 line pulls
  `Microsoft.Extensions.Validation` 10.0.15, which NuGet audit rejects, so a Release build failed.

## [1.3.1] — 2026-11-30

### Fixed

- **Search, classification, integration and tooling issues** (#114): corrected search pipeline, classification
  paths, PostgreSQL integration and tooling scripts that shipped in 1.3.0.
- **Top-impact correctness issues** (#116): resolved the highest-impact documented bugs, with regression
  tests for the corrected paths.
- **PostgreSQL sparse option validation** and ranking/telemetry regression coverage added.

### Changed

- **SonarCloud cleanup** in bench tooling (argument parsing, console rendering, API surface) without
  behaviour change.
- **Coverage gate** raised to 80% line coverage for the library.
- **Dependencies** bumped: Npgsql 11.0.0, Microsoft.ML.OnnxRuntime 1.32.0, Microsoft.ML.Tokenizers 3.0.0.

### Added

- Targeted regression tests for corrected search, classification, ranking, telemetry and tokenizer paths.

## [1.3.0] — 2026-11-29

### Added

- **Recency policy and sample weights.** `RecencyPolicy` turns an age into a weight in `[0, 1]` with
  a half-life, a maximum age and frequency damping; every member takes the instant it is evaluated
  at. `LinearClassifier`, `DecisionTreeClassifier` and `RandomForestClassifier` now expose the
  `weightOf` overloads their generic cores already accepted. The existing constructors keep their
  binary signatures, and the delegate is not persisted: the trained coefficients carry the weights.
  `SampleWeightMode.Quantized` and `SampleWeighting.Expand` remain the fallback for models without
  weights, default off.
- **Adaptive feedback memory and ranker.** `FeedbackMemory<TContext>` keeps decayed acceptance and
  refusal masses per opaque context, shrinks towards a global prior and vetoes after a configurable
  refusal threshold. `AdaptiveFeedbackRanker<TContext>` composes it with the model and an optional
  `WeightedConformalCalibrator`; with an empty memory and no calibrator it returns the model's
  distribution unchanged. `Ignored` is an exposure, never a refusal; a snapshot carries no text.
- **Weighted conformal calibration.** `WeightedConformalCalibrator` stores non-conformity scores
  with their instants and recomputes the quantile at prediction time under a `RecencyPolicy`. With
  uniform weights it reduces exactly to the split-conformal index used by `ConformalClassifier`.
- **Adaptive evaluation.** `AdaptiveEvaluator.Replay` predicts before observing and reports outcome
  counts, labeled accuracy with a block-bootstrap interval, ECE, Brier, log-loss, conformal
  coverage, time-to-recovery, repetition regret and a self-normalized IPS estimate with its
  effective sample size.
- **Drift monitor.** `DriftMonitor` detects a drop in accuracy with a Page–Hinkley statistic and
  suggests a halved half-life on drift, or a 5 percent growth after a stable window; it never
  changes a policy by itself. `AdaptiveOptions.AutoTuneHalfLife` lets the ranker apply the
  suggestion, default off.
- **Cost-sensitive decisions.** `CostAwareDecisionPolicy` turns a calibrated distribution and a cost
  matrix into `Accept`, `Ask`, `Abstain` or `Explore`. It asks about the smallest candidate set that
  reaches a mass target when the value of information pays for the question, and never explores
  without an explicit `IExplorationPolicy`.
- **Preference re-ranking.** `PreferenceLearner` trains one sparse weight vector per category from
  logged choices with a pairwise RankNet loss, AdaGrad and a seeded shuffle. `PreferenceReranker`
  applies the same loss to a **shared** query–document scorer and implements `IReranker`, so it
  generalizes to documents outside the log; `PreferenceEvaluator` reports top-1 agreement, MRR,
  per-logged-rank slices and a self-normalized IPS estimate. Without weights, both are the identity.
- **Adaptive and preference snapshots.** `AdaptiveSnapshotSerializer` writes the options, memory and
  optional calibration as `LXFA` v1, and `PreferenceSnapshotSerializer` writes a preference model
  as `LXPR` v1; both end with a SHA-256, and an unknown version, a codec mismatch or a tampered byte
  is refused.
- **Position priors and validation-tuned weights.** `TokenPositionPrior` with `LeadingTokenPrior` and
  `TrailingTokenPrior` turns observed openings and endings into additive log-priors through the
  existing `ITextPriorSource` / `PriorLane` seam. `PriorWeightTuner.Fit` chooses their weights by
  minimizing log-loss on a validation split, optionally after temperature calibration, with two
  distinct slices to avoid double-dipping. Additive only; no existing signature changed.
- **Hot-path allocation pins.** `HotPathAllocationTests` budgets every rewritten hot component,
  and `docs/benchmarks.md` records the measured allocations and the method behind them.

No existing public signature changed; the new surface is additive in `LexiSharp.Adaptive`.
The namespace is experimental for one release: the preference reranker's context seam may change
in a minor release.

### Changed

- **Hot paths reworked without an API break.** `LanguageAwareTokenizer` detects language through a
  pooled open-addressing n-gram table instead of building ~4,000 substrings per call;
  `DamerauLevenshteinTermCorrector` uses a three-row pooled edit matrix instead of an `int[,]` per
  term; `NaiveBayesClassifier.TermWeight` is O(1) instead of summing the vocabulary;
  `EntityExtractor` sorts and deduplicates in linear time; `RetrievalMetrics.NdcgAtK` selects the
  top levels with a min-heap instead of sorting every gain; the two tuners reuse their buffers.
  `AdaptiveClassifier.TrySwapSignificant` sums the binomial tail in log space, so a large balanced
  validation set no longer overflows into a false significant result. `CorrectingTextClassifier`
  preserves the casing and punctuation of unchanged tokens instead of rebuilding the whole text
  from normalized tokens. `TemporalPrior` builds its evidence once and enumerates history once;
  predictions are unchanged. `docs/benchmarks.md` carries the measured allocations.
- **The package version moves to 1.3.0.** The adaptive layer and the position priors shipped on
  `main` after `v1.2.0`; they are part of this release, not a patch of 1.2.0.

### Fixed

- **An undefined `EmbeddingUse` no longer shares the passage cache key.** `EmbeddingCache.Hash`
  keeps the legacy numeric suffix for values outside the enum, and `NearestNeighborClassifier`
  rejects invalid stored embedding roles just as the centroid loader already did.

## [1.2.0] — 2026-11-24

### Added

- **Conformal abstention** (`ConformalClassifier<TInner>`, `PredictionSet`), with calibration
  persistence (`SaveCalibration` / `LoadCalibration`) and `FitCalibrated` factories that compose
  temperature calibration before conformal calibration (including a disjoint-sets overload).
- **Continuous adaptation** (`AdaptiveClassifier`) with atomic model swap, incremental
  `Learn`/`Unlearn`, an accuracy gate (`TrySwap`) and a paired McNemar gate (`TrySwapSignificant`).
- **Temporal prior** (`TemporalPrior` / `TimeOfDayPrior`) with Dirichlet smoothing and
  `ITemporalPriorSource`.
- **Generic entity extraction** (`EntityExtractor`, `IEntityPattern`, `INamedEntityRecognizer`).
- **Strict text correction** (`CorrectingTextClassifier`): alphabetic-only candidates, identifier
  exclusion (configurable), source-span replacement and a minimum confidence gain. It requires an
  `ISpanTokenizer` so a lossy token-join fallback cannot silently rewrite the text; overlapping
  n-gram spans are skipped.
- **Classifier explainability**: `TermContribution.Lane`, `ITermWeightedClassifier`, and
  `Counterfactuals`.
- **Significance tests** (`SignificanceTests`) and language detection by character n-grams.
- **Disk embedding cache** (`PersistentEmbeddingCache` / `EmbeddingCache`).

### Changed

- `Bm25Tuner.TuneWithRefinement` and `FusionWeightTuner.TuneWithRefinement` expose the opt-in
  coordinate-descent refinement; the existing `Tune` signatures are unchanged and grid-only.
- `Tokenizer.Normalize` folds `œ`, `æ` and `ß` (including uppercase forms) to ASCII. Reindex a
  corpus that contains those ligatures: the normalized term changed, so an index built by an older
  version no longer matches the new query terms.
- `TemporalPrior` still implements `ITextPriorSource` for compatibility, but `Prior(string)`
  returns an empty prior unless the prior was constructed with an explicit clock; use
  `Prior(DateTimeOffset)` for session-scoped temporal evidence.
- `CorrectingSubjectRanker` is an obsolete compatibility wrapper over
  `CorrectingTextClassifier`.

### Fixed

- `SignificanceTests.PairedBootstrap` now tests the centered differences against zero, so a
  consistent improvement is reported as significant.

## [1.1.0] — 2026-11-22

### Breaking changes & migration

- **Segment format v6** is still the write format, but a **v5 segment is now read in degraded mode**
  instead of being refused: term postings, documents and lengths are read as before, and
  `TryGetTermFrequencyBound` returns `false`, so `IScoreBoundScorer` declines and
  `UpperBoundScoreNormalizer` falls back to `MaxScoreNormalizer` until the index is rebuilt.
  A `Trace.TraceWarning` is emitted on open. Versions older than 5 are still refused.
  See [docs/migration.md](docs/migration.md).
- **PostgreSQL `TieBreak.InsertionOrder`** still throws `NotSupportedException` (unchanged);
  use `TieBreak.DocumentId` (the default). See [docs/migration.md](docs/migration.md).
- **TF-IDF** scores on repeated query terms were corrected (see Fixed); rankings may move.

### Added

- **`SegmentTextIndex`, `SegmentFile.Open` and `MappedSegment.Open` accept an optional `RetrievalLog?`.**
  A v5 (degraded) segment now reports its warning through the same dependency-free sink the rest of
  the engine uses, instead of only through `Trace`; pass `null` (the default) to keep the previous
  behaviour. No new dependency is introduced.

- **A `vocabulary-memory` lane measures the index, the ordered set and the fuzzy trie at scale.** At
  1,000,000 terms the ordered vocabulary set costs **48 B/term** (45.6 MiB of nodes) and the trie
  **190 B/term** (180.8 MiB, 373 ms to build); both are linear between 200,000 and 1,000,000. The
  250,000 cap therefore holds the trie at ~46 MiB, and a million-term host now knows that lifting it
  buys a ~57 µs warm atom against 87–89 ms for the walk, for 181 MiB and 373 ms of build. The lane
  and its caveats are in
  [benchmarks.md](docs/benchmarks.md#vocabulary-memory-lane-vocabulary-memory-index-ordered-set-and-trie-bytes-at-scale).

- **A bound-tightness lane measures how much of the theoretical upper bound a query reaches.** The
  bound is valid but not necessarily tight; `bound-tightness` reports `oracleMax / UpperBound` for
  the judged queries of the BEIR corpora, where `oracleMax` is the highest score over every matching
  document. Measured: NFCorpus BM25 median **72.8%** (p90 100%), SciFact BM25 median **43.2%**
  (p90 65.2%), and the bound loosens with query width — 5 frequent terms use 89–91%, 50 use 32–36%.
  No score exceeded its bound after the TF-IDF defect below was fixed. The lane and the caveats are
  in [benchmarks.md](docs/benchmarks.md#bound-tightness-lane-bound-tightness-how-much-of-the-upper-bound-a-query-reaches).

- **`InMemoryTextIndex` answers a fuzzy atom from a trie.** The first fuzzy query builds a trie over
  the vocabulary and walks it with a Levenshtein row, pruning a subtree once every cell is above the
  edit budget. On 200,000 terms the build costs **~110 ms and 46 MiB allocated**, and a warm atom
  costs **~57–71 µs** against **17–88 ms** for the whole-vocabulary walk. A single fuzzy atom is
  slower than the walk on its first query; repeated atoms amortize the build. The trie stays current
  through `Add`/`Remove` (a removal clears the terminal flag and keeps the path). Because the node
  count follows the vocabulary rather than the matches, the trie is **not built above 250,000
  terms**; the resolver then uses the bounded walk. At 1,000,000 terms the lane measures that walk
  at **87–89 ms** per atom and no build. An index without the capability — a segment, a PostgreSQL
  backend, a decorator, or an in-memory index above the cap — keeps the walk, bounded by the 32-atom
  cap.

- **The learned channels' own criteria are measured, and the French stemmer's effect is measured as
  a mechanism.**

  The two channels this repository shipped with "no retrieval figure claimed" now have one, on
  SciFact (5,183 documents, 300 judged test queries, BM25 at `k1 = 1.5, b = 0.75`):

  - **Fitted confidence.** One pair per query — the top result's score and whether that result is
    relevant — gives 300 pairs, 162 positive. Youden's J is **0.3838** over all of them; fitted on
    the first 150 and read on the second, the threshold reaches the training half's best (0.3579 at
    `AbstainScore = 28.80`) and scores **0.4125** held out, against an oracle of 0.4342 on that
    half. The document-level figure the older measurement printed — every result of every query,
    1.4 M pairs of which 0.02 % are positive, J = 0.869 — answers whether a score separates a
    relevant document from the rest, which any scorer does at that imbalance, and is not a
    query-level confidence.
  - **Feedback channel.** With the history built from the first 150 queries and read on the second,
    a history of *other* queries moves nDCG@10 by **+0.0042** at 150 recorded queries (31 of 150
    held-out queries reached by an association, 2 improved, none worse). One association per query,
    for the query itself, is worth **+0.0595** (0.6891 against 0.6297, 30 improved, none worse).
    So the channel pays for the queries it has seen and is nearly inert for the ones it has not —
    which is a narrower question than "does it pay".

  - **Contextual boost, and the example is the failure.** The title-match boost `ranking.md` uses
    as its example (`ScoreBoost(1.5, 0)` on any query term appearing in a title) takes SciFact's
    base nDCG@10 from 0.6623 to **0.0996**, with 222 of 300 queries worse; gating it on
    `TopConfidence < 0.5` recovers part of it to **0.2056**, with 187 still worse. The gate removes
    35 regressions and leaves 187: the multiplier is a different ranking rather than a correction,
    and that is a property of the boost, not evidence about the seam.

  - **French stemming, as a mechanism.** The reference vocabulary's 21,653 distinct words fold onto
    **9,926 stems** (−54.2 %), **3,964** of them shared by more than one word, the largest group
    holding 29. That is the folding that can match an inflection and the ambiguity that can
    conflate two words, together; which dominates a ranking is still unmeasured, because no French
    corpus with judgments is part of the harness.

  Both learned-channel figures come from `CalibrationMeasurementTests`, report-only tests that
  print the table and assert nothing; the stemmer's counts are pinned in
  `FrenchStemmerTests.StemmingFoldsTheReferenceVocabularyOntoFewerStems` because they are
  deterministic. Limits stated with the figures: one corpus, one scorer configuration, binary
  relevance, judged-relevant documents standing in for real clicks, and a file-order split.

- **`InMemoryTextIndex` answers a prefix as an ordered range.** It now implements the internal
  `IVocabularyPrefixIndex`: the vocabulary is kept in code-unit order as terms are added and removed,
  at an `O(log V)` update rather than a rebuild, and a prefix becomes a range plus the matching
  terms. On a 200,000-term corpus, the first query in the process pays 6.5 ms of JIT, then 36.2 µs
  for 64 matches and 1.8 µs for one, against 5.1 ms for the whole-vocabulary walk. A write between
  two queries costs an insertion. Fuzzy atoms are unchanged and still walk the vocabulary.

- **`prefix-expansion` lane in `bench/LexiSharp.Benchmarks`**, measuring the ordered range, the
  cold sort, and the fallback walk on the same 200,000-term vocabulary. Recorded in
  `docs/benchmarks.md`.

- **Theoretical query bounds for lexical scores.** `TermFrequencyBound` and
  `IReadOnlyTextIndex.TryGetTermFrequencyBound` expose the largest frequency and the smallest
  document length among the documents carrying a term; `IScoreBoundScorer` turns that pair into a
  query's upper bound, and `IScoreBoundSearchEngine` exposes the same bound from
  `RankedTextSearchEngine`. `BM25`, `BM25+`, `BM25L` and TF-IDF implement the scorer capability;
  `BM25F`, `BM25VA`, query-likelihood and boolean decline, and a syntax-bearing query is declined
  because the engine rewrites which terms score. The in-memory index reads the pair from the flat
  posting copy it already builds; a segment stores it in the term dictionary, aggregated by the same
  pass that sizes the posting blocks, so a query pays no posting walk for it. The bound is valid but
  not tight — it sums each term's independent maximum — and a scorer's arithmetic is the only source
  of it.

- **`UpperBoundScoreNormalizer`** (`LexiSharp.Hybrid`), with `IContextualScoreNormalizer`,
  `IContextualResultMerger`, `IContextualMergeExplainer` and `ScoreNormalizationContext`, wired into
  `HybridTextSearchEngine`, `WeightedScoreResultMerger`, `CombSumResultMerger` and
  `CombMNZResultMerger`. It divides a lexical engine's scores by the query's theoretical maximum when
  the engine reports one, and falls back to `MaxScoreNormalizer` otherwise — an unsupported scorer, a
  rewritten query, an empty corpus or an index without posting statistics. Measured on the
  lexical + dense lane (multilingual-e5-small, weights 1/1, 10,000-resample paired bootstrap):
  **SciFact +0.0130 nDCG@10** (95 % CI [+0.0064, +0.0207], Holm p = 0.0036) and **NFCorpus −0.0006**
  (CI [−0.0041, +0.0027]). Its SciFact gain is the one that survives the Holm correction, and its
  NFCorpus result is neutral; min-max has the larger point estimate on both, but its SciFact interval
  includes zero. Two corpora and one dense model are still a direction rather than a replacement, so
  `MaxScoreNormalizer` stays the default. The merge trace reports the divisor the merge actually
  used.

- **`--hybrid-normalizer upper-bound`** in `bench/LexiSharp.Eval`, beside `max`, `minmax` and `sum`,
  and the dense lane now adds one `Hybrid BM25+Dense weighted` row per requested normalizer. That is
  the lane the mapping is measurable on; the BM25 + query-likelihood rows the flag also reaches are
  not complementary enough to distinguish the normalizers.

- **`SparseTextSearchEngine`'s postings are now ordinal-based and contiguous.** A document gets an
  integer ordinal; each term keeps arrays of `(ordinal, weight)` instead of
  `Dictionary<documentId, weight>`; a query accumulates into the same generation-stamped
  `ScoreAccumulator` the lexical engine uses and fills a bounded top-`k` window. The public surface
  and the learned weights are unchanged. A `TieBreak.InsertionOrder` request now orders a tied page
  by the document's ordinal, as the lexical engine does; before this change the engine ignored the
  option and ordered ties by document id. On the synthetic 50,000-document SPLADE shape, 10,000
  documents / 40 head terms falls from **~800 µs and 390 KB per search** to **~98 µs and 1.4 KB**
  (same generated query set), and a 50,000-document import from ~4.0 s to ~2.4 s. The new
  `sparse-engine` lane separates the fixed cost (40 absent terms: 4.1 µs) from the posting work
  (100 head terms: 1.35 ms), which is why the term dictionary was left as a dictionary: it is 40
  lookups per query, not one hash per posting.

- **`segment-wand` lane in `bench/LexiSharp.Benchmarks`**: the block-bound ceiling on a real
  segment, per block and per eight-block skip-table entry, beside the cost of walking headers versus
  decoding entries and the array/mapped engine on the same query. At 100,000 documents the head term
  reads 98.3 % of its entries in a block below the final top-10 threshold and 87.7 % in an eight-block
  group that could be skipped together, but the full decode is only about 10 % of the search's p50;
  tail queries have nothing to prune. It is a ceiling, not a traversal, and it does not measure a
  skip entry carrying a bound. Recorded in `docs/benchmarks.md`.

- **`sparse-wand` lane in `bench/LexiSharp.Benchmarks`**: the pruning ceiling for learned-sparse
  vectors, measured on the shape a SPLADE model produces (50,000 documents, 173 postings each,
  queries drawn by document frequency) in the layout a sparse index would store — contiguous
  `(ordinal, weight)` arrays per term. The ceiling is the share of entries sitting in a window whose
  maximum possible score is below the query's final top-10 threshold: a low ceiling is conclusive,
  a high one only opens the next question. With the **128-ordinal** windows `PostingBlocks` writes,
  an expanded query's ceiling is **0.0 %** — the bound sums a near-global maximum per term, and a
  head term's maximum is reached in almost every window, so the bound sits an order of magnitude
  above the threshold everywhere. It recovers only as the window shrinks (12.2 % at eight ordinals
  for an expanded query, 84.4 % for a keyword one). The exhaustive pass on that layout costs
  0.6–1.4 ms per query (2–4 ns per entry), so a traversal's bookkeeping would have to be nearly free
  to pay for a 12 % saving. Recorded in `docs/benchmarks.md`; the lane does not measure a
  smaller-block format, impact ordering or quantized weights.

- **`IScoreNormalizer`** (`LexiSharp.Hybrid`), with `MaxScoreNormalizer` (the default),
  `MinMaxScoreNormalizer` and `SumScoreNormalizer`, wired into `WeightedScoreResultMerger`,
  `CombSumResultMerger` and `CombMNZResultMerger`. The mapping from one engine's scores to a
  comparable scale is now a seam instead of a hard-coded division: `max` divides by the list's best
  score, `minmax` stretches the list across `[0, 1]`, `sum` gives each engine one unit of mass. All
  three are stateless and read the candidate list they are handed, so none needs a calibration set.
  The default is `max`, so an existing pipeline's scores do not move — the one exception is a
  list whose scores are all negative, which is outside the library's scoring contract and now
  contributes nothing instead of dividing by a negative maximum. `MergeExplanation` gained
  `Offsets` (the shift a min-max mapping applies), `IMergeExplainer` gained `NormalizationName`, and
  the merge trace prints both, so a contribution can still be reproduced by hand. Measured
  nDCG@10 on `Hybrid BM25+QL` (weights 1/1, `--no-tuned`): ArguAna 0.320 / 0.320 / 0.320,
  FiQA-2018 0.232 / 0.232 / 0.232, **NFCorpus 0.308 / 0.299 / 0.308** (max / minmax / sum),
  SciFact 0.662 / 0.662 / 0.662. No
  normalizer beats the default and min-max loses 0.009 on NFCorpus, which is why the default did not
  change; on these corpora the blend reads BM25's score, so the run bounds the risk rather than
  settling which mapping is right for two complementary halves.

- **`--hybrid-normalizer <list>`** in `bench/LexiSharp.Eval`: one `Hybrid BM25+QL weighted` row per
  normalizer in the list (`max`, `minmax`, `sum`), beside the default row rather than replacing it.

- **`SaturatingQueryTermWeighter`** (`LexiSharp.Ranking`): the query-side half of BM25's saturation.
  A term written `qtf` times in the query weighs `(k3 + 1) · qtf / (k3 + qtf)` — normalized so the
  heaviest term keeps `1` — instead of counting `qtf` times, which is what `QueryTermWeighting`
  does with no ceiling. `k3 = 0` returns `1` for every term and is the no-op control; a query whose
  terms all occur once returns an empty map and ranks through the prototype scorer, at no cost.
  Apply it through `ReweightingTextSearchEngine`, which rebuilds the scorer per query; it is the
  saturating alternative to `QueryTermWeighting.QueryFrequency`, not an addition to it. Measured
  nDCG@10, `--no-tuned`, default analysis, k1 = 1.5 / b = 0.75: **ArguAna 0.320 → 0.346** (k3 = 8;
  0.343 at k3 = 4, 0.346 at k3 = 16, 0.320 at k3 = 0) with no wall-clock change, **FiQA-2018
  0.232 → 0.234**, **NFCorpus 0.308 → 0.307** and **SciFact 0.662 → 0.662**. The reading is the
  query length: ArguAna's queries are whole arguments whose content words repeat, FiQA's are
  questions, the other two are keyword strings that do not.

- **`--query-saturation <list>`** in `bench/LexiSharp.Eval`, one BM25 row per `k3` in a
  comma-separated list (`k3 = 0` is the control), so a workload with real model-generated expansions
  can be measured with the same harness, corpus and qrels as every other row. Uses
  `--reference-bm25` as its operating point when that flag is given.

- **`QueryTermStatistic` and `IQueryTermStatistics`** (`LexiSharp.Core`), with
  `RankedTextSearchEngine.DescribeQuery` and `LexiSharpIndex<T>.DescribeQuery` on top: one entry per
  distinct query term with its document frequency, the corpus's document count, its share of the
  corpus and the active scorer's inverse document frequency — read off the index without scoring a
  document, so the answer costs one vocabulary walk per term. The terms described are the ones a
  search would score, after query-language parsing, synonym and prefix/fuzzy resolution and
  prohibited-atom removal. The idf is the scorer's own (BM25's `ln(1 + (N − df + 0.5) / (df + 0.5))`,
  TF-IDF's smoothed variant) and is `null` for a scorer that has no such quantity, rather than a
  number attributed to it; a test pins it against `Explain`'s per-term figure for the same term.
  `DocumentShare` (`df / N`) is the scorer-independent reading, which is what a caller comparing
  corpora or scorers should read.

- **`stats` and `facets` on the ASP.NET Core search endpoint**, and `Terms`/`Facets` on
  `LexiSharpSearchResponse<TDocument>`. `stats=true` returns the term statistics above;
  `facets=kind,lang` returns string-facet buckets counted over the whole match set, the same
  contract as `SearchWithFacets`. Both are opt-in and change neither the ranking nor the page, and
  a request that asks for neither receives a payload byte-identical to the previous one — the two
  properties are omitted from the JSON rather than written as `null`. The facet list is bounded by
  `LexiSharpSearchEndpoint.MaxFacetFields` (8) and a larger request is refused with `400`: counting
  is one increment per matched document per field, so an unbounded list would let one request buy
  arbitrary work per result.

- **`IFacetedSearchEngine.SearchWithFacets(…, CancellationToken)`** and the matching
  `LexiSharpIndex<T>.SearchWithFacets` overload: the faceted path now observes the request's token
  in `RankedTextSearchEngine`, where a client that disconnects mid-count used to leave the counting
  pass reading every matched document. A default implementation keeps third-party engines that do
  not override it compiling and running as before.

- **`PostgresBm25SearchEngine`** (`LexiSharp.Postgres`): Okapi BM25 over **stock PostgreSQL**. The
  `tsvector` column and its GIN index do the matching and `Bm25Scorer` does the ranking over the
  term frequencies the vector already stores, so the only server-side requirement is
  `CREATE EXTENSION unaccent`. That is what makes a real BM25 available on RDS, Cloud SQL and Azure
  Database for PostgreSQL, where ParadeDB's `pg_search` cannot be installed. `N`, the average
  length and each term's document frequency come from one cached `ts_stat` snapshot (invalidated by
  writes, rebuildable with `RefreshStatistics()`), while the term frequencies and the length come
  from the candidate row's own vector. Measured with the candidate gate below: **0.3072 nDCG@10 on
  NFCorpus and 0.6665 on SciFact**, against 0.308 / 0.662 for the in-memory scorer and 0.3084 /
  0.6619 for ParadeDB.

- **`PostgresIndexOptions.MatchMode`** (`PostgresMatchMode.AllTerms | AnyTerm`): how a multi-term
  query becomes a `tsquery` on the lexical engine. `AllTerms` is the previous behaviour
  (`websearch_to_tsquery`, AND); `AnyTerm` ORs the query's lexemes, takes them from the column's own
  configuration, and keeps quoted phrases as hard gates. On long queries the AND rule was what buried
  the corpus: SciFact moves 0.0188 → 0.0988 nDCG@10 (5.3×), while the ranker is still the rest —
  0.0988 is far from BM25's 0.662 — and NFCorpus barely moves (0.1864 → 0.1881).

- **A candidate gate on the stock-PostgreSQL BM25** (`RareTermGate`, on by default). A GIN index
  cannot return rows in score order, so without it a query whose common terms
  match most of the corpus pays a full scan. The gate generates candidates from the query's rarest
  terms — ascending document frequency while their summed frequency stays inside
  `RareTermGateBudget` (default 1,000 rows) — and scores them with the whole query. It is a recall
  bound, it falls back to the whole match set when even the rarest term exceeds the budget, and a
  quoted phrase bypasses it. Measured at the default budget it reads the exact ranking's nDCG on
  both BEIR corpora (0.3072 / 0.6665) at 10.0 / 58.8 ms p50, against 0.2999 / 0.5636 at 25.7 /
  265.0 ms with the gate off.

- **`--backend bm25`, `--backend-match all|any`, `--backend-gate rare|off`, `--backend-gate-budget`
  and `--backend-pool <n>`** in
  `bench/LexiSharp.Eval`, so the portable BM25 row and the match rule are measured by the same
  harness, corpus and qrels as every other row.

- **`postgres` lane in `bench/LexiSharp.Benchmarks`**: index build, statistics build and search
  latency (p50/p95/p99/mean) of the stock-PostgreSQL text engines on the BEIR corpora, per match
  rule, candidate-gate budget and pool size, interleaved so one row does not inherit another's
  cache state. It is the measurement the quality harness deliberately does not take. At the default
  gate the BM25 row reads 10.0 ms p50 / 17.8 ms mean on NFCorpus and 58.8 / 63.9 ms on SciFact,
  against 25.7 / 50.0 and 265.0 / 284.4 ms with the gate off. `--keep` leaves the table for
  `EXPLAIN`.

- **`uax29` now reproduces Lucene 10.5.2's `StandardTokenizer` term for term.** Under
  `WordSegmentation.UnicodeWordBoundaries`, the tokenizer emits Extended_Pictographic symbols
  (Unicode 12.1, the revision the reference grammar declares), one term per Han ideograph, keeps
  combining marks and format characters inside the word, chops a token at the reference's 255-unit
  buffer, and treats U+202F as a word extender. The other analyzers are unchanged, pinned by
  `AnalysisScopeTests`. FiQA-2018's index now holds the reference's **5,288,635** terms and its
  per-document term stream is **byte-identical** to Lucene 10.5.2's `EnglishAnalyzer`; the
  NFCorpus/SciFact/ArguAna fingerprints and aligned scores are unchanged. Multi-code-point emoji
  sequences (ZWJ, flags, keycaps, skin tones) are the one knowingly unimplemented rule — FiQA
  contains none, and a test pins the divergence.

- **FiQA-2018 as a fourth selectable corpus** (`--dataset fiqa`; 57,638 documents, 648 test
  queries). It is not part of `--dataset all` or the pinned comparison: it is the candidate gate's
  evidence on a corpus of another nature (financial Q&A, short queries). At pool 1,000 the gate
  reads **0.2061** nDCG@10 against **0.1077** without it; Anserini's published BM25 is 0.2361 with
  its own analysis. Same cause as SciFact: the ungated candidates are chosen by coverage and
  truncated, the gated ones by idf.

- **`SearchTrace` on the SQL backends, and a `TraceStage.Gate`.** The PostgreSQL engines now record
  the `Score` stage for the page they return — `Postgres lexical`, `Postgres BM25`, `pgvector`,
  `sparsevec`, `pg_trgm`, `ParadeDB BM25` — where they previously ignored `SearchOptions.Trace`
  entirely. The stock-PostgreSQL BM25 engine also records one query-level `Gate` step naming the
  rule that chose its candidate set (the rare terms and their budget, `phrase gate`, or the whole
  query) and the candidate count, so a result missing because no gate term matched is
  distinguishable from one that scored badly. `SearchTrace.RecordScoreStage` is public for the same
  reason: a custom engine outside the core assembly needs to report the stage under the same name.

### Changed

- **The sparse engine stores a document's vector as two aligned arrays instead of a dictionary.**
  Importing 50,000 documents / 8,650,000 postings allocated **775.8 MB** (15,516 B/document), half
  of it a second `Dictionary<string,float>` per document that re-hashed every term only to filter
  invalid weights and take ownership. Aligned `string[]` / `float[]` arrays cut that to
  **371.6 MB** (7,431 B/document) and process CPU from 3.3–5.0 s to 2.9–3.9 s on the same corpus.
  `Export` materializes the dictionaries on demand; `SparseIndexEntry`, the public API and the
  ownership guarantee (a caller's dictionary cannot alias the engine) are unchanged. The
  `sparse-engine` lane gains `--import-only`, allocation and process-CPU columns, and the
  measurements are in [benchmarks.md](docs/benchmarks.md#sparse-engine-lane-sparse-engine-where-a-learned-sparse-query-spends-its-time).

- **Sparse import sizes each posting list once instead of doubling it.** `Import` counts the valid
  postings per term in a first pass and allocates the aligned `(ordinal, weight)` arrays at their
  final size. On 50,000 documents / 8,650,000 postings the second walk over the terms is cheaper
  than the copies it avoids: **371.6 → 200.4 MB** allocated (7,431 → 4,008 B/document) and
  **2.9–3.9 → 2.6–2.7 s** process CPU. A lazy `Import` source is materialized for the count; a
  source that throws leaves the previous corpus in place instead of a cleared engine. `Add` keeps
  the doubling list because it has no count to size from.

- **Removing a sparse document no longer walks its posting lists.** The old removal scanned each
  list to close the gap — O(df) per term — which is worst exactly where it matters, in a dense
  vocabulary. On 1,000,000 documents × 50 terms, removal now binary-searches the ordinal and
  tombstones the weight: **16.07 ms → 40 µs per document** at df 500,000, **2.09 ms → 62 µs** at df
  50,000, and 100,000 documents (10% of the corpus) removed in **0.98 s**. A list compacts when
  fewer than half its entries are live, search skips a tombstone only in a list that has one, and a
  list whose freed ordinal was reused out of order falls back to the old linear scan. Search over a
  10%-smaller corpus is unchanged within noise.

- **Fuzzy expansion fetches a candidate's document frequency once per resolver pass.** The sort
  comparer previously called `DocumentFrequency` twice per comparison, so a term's constant
  frequency was probed O(candidates log candidates) times; the frequency now travels with the
  candidate. The order is unchanged, and a candidate still costs one distance.

- **`TieBreak.InsertionOrder` is refused by every SQL engine.** Insertion order is the document's
  position in the in-memory index's ordinal space, and a SQL table has no such position for the
  engine to read: ordering by the heap's physical order would stop being true after an update, a
  `VACUUM FULL` or a plan change. The backends answered with an id-ordered page under the option's
  name; they now throw `NotSupportedException` before opening a connection. `TieBreak.DocumentId` —
  the default, and the order `id COLLATE "C"` implements — is unchanged.

- **The segment format is version 6: a term dictionary entry carries its largest frequency and
  smallest document length.** The two integers are aggregated by the pass that already measures each
  posting block, so the write pays no second walk; a reader gets a scorer's term bound in the same
  binary search that finds the postings. A version-5 segment is refused by the reader rather than
  misread, as every earlier format change has been. The in-memory index needs no format change: the
  pair is computed with the flat posting copy it already builds on first use.

- The shared documents table's upsert and row reader are now one implementation
  (`PostgresDocumentWriter`/`PostgresDocumentReader`), used by the lexical and BM25 engines, and the
  `tsquery` a search is matched and ranked with is built once (`PostgresMatchExpression`). A query
  that means one thing at the gate cannot mean another at the rank.

- **The BM25 candidate read is two-phase.** The candidate query ranks ids and returns one
  `tsvector` per candidate; the page's documents are fetched afterwards, by id. Carrying content,
  category and jsonb through the sort made PostgreSQL spill it to disk. The per-candidate
  `tsvector` reader also keeps only the query's terms now, while still counting every position for
  the document length. On NFCorpus the pool-1,000 row moved from 26.9 ms to 16.0 ms at the median
  and from 63.7 ms to 37.3 ms at the mean.

### Fixed

- **TF-IDF's query plan counted a repeated query term once per occurrence, while its `Score` counted
  it once.** The engine hands plans the raw term list so a scorer with `QueryTermWeighting` can
  count occurrences; TF-IDF has no such setting, so `term term term` tripled a document's score on
  the accumulating path and left it unchanged on the per-document path. The query bound
  deduplicates, so the engine could also return a score above the bound it had just published —
  measured on NFCorpus and SciFact at **134%** and **121%** of the bound. The plan now deduplicates
  as `Score` does, and a parity test pins it.

- **The `uax29` analysis now matches the reference on Hiragana, emoji sequences and marks after a
  standalone term.** Each rule was measured against Lucene 10.5.2's `EnglishAnalyzer` on 84 probe
  strings; the `uax29` fingerprints and the three pinned nDCG values are unchanged, so FiQA did not
  exercise these sequences.

  - **Hiragana is one term per character**, as the reference's `<HIRAGANA>` state emits it:
    `ひらがな` is four terms, `きょう` three. Katakana stays a run (`カタカナ`, `カタカナ` with the
    prolonged mark U+30FC, halfwidth forms), and a mixed run splits only at the Hiragana. Hiragana
    and Katakana are not `ALetter`, so a separator that joins two letters does not join them:
    `q·ひら`, `q·カナ` and `カ·ナ` split.
  - **An emoji sequence is one term.** A ZWJ family, a flag pair, a skin-tone modifier, a keycap
    (`#️⃣`) and a tag sequence are one term each; two flags are two terms. A lone regional
    indicator is not a term at all, and a `ZWJ` that joins nothing stays in the token (`👨‍z`).
  - **A standalone term absorbs the `Extend`/`Format` characters after it**: `尺̇`, `が` and
    `尺\uFEFF` are one term each, including a variation selector after an emoji or a symbol.
  - **A combining mark that lands at the 255-unit chunk boundary is dropped**, because the
    reference scanner, refilling there, cannot open a token on it. A mark before the boundary
    survives in the first chunk.

  The changes are scoped to `WordSegmentation.UnicodeWordBoundaries`; the flat, English, Porter and
  identifier analyses keep their behavior.

- **A `MidLetter` separator no longer joins a letter to a Han ideograph under `uax29`.** The
  ideograph rule split `尺` into its own term, but the join tests still read it as a letter because
  `Rune.IsLetter` answers true. A dot between `a` and `尺` was then consumed as part of the Latin
  word, producing `a.` and `尺`; the reference's word-break data gives Han the `Ideographic` class,
  which does not satisfy the `ALetter` rule, so the result is `a` and `尺`. `StartsWordAt`,
  `LeadsWordAt`, `ContinuesWord` and `ClassAt` now treat an ideograph as `Other` for the conditional
  join tests when the measured boundaries are in effect; the flat, English, Porter and identifier
  analyses are unchanged.

- **A text field's name is a bound parameter, so `standard_conforming_strings` no longer matters.**
  The `tsv` expression the lexical, vector and sparse writers use turned each `FieldWeights` key into
  a quoted literal, doubling the quote — complete only while `standard_conforming_strings` was on.
  With it off, a backslash escapes the closing quote and a name can end its own literal. The
  expression now carries the names as parameters (`PostgresSchema.TsvExpression` returns
  `TsvExpressionSql`, and the callers bind them), which removes the server-setting precondition; a
  live test indexes a name holding both a quote and a backslash on a session with the setting off.
  The SQL for an unweighted table is unchanged.

- **The FiQA page attributed the stock-PostgreSQL BM25 row's 0.2291 to its analysis.** It is the
  rare-term gate: ungated, the same `english` configuration reads **0.2430** at k1=0.9/b=0.4 with
  linear gains and depth 1,000, above the reference analysis's 0.2378 in memory and above the
  published 0.2361. The gate's budget is the lever on short-query corpora: 1,000 → 0.2291,
  2,000 → 0.2363, 5,000 → 0.2417, exact → 0.2430. The default stays 1,000, which is free on
  NFCorpus and SciFact; the trade is now stated.

- **The evaluation harness measured a rounded run in the engine's tie-break, not in the run reader's.**
  The four-decimal rounding reproduces what the reference writes down, and a written run is read back
  by `trec_eval`, which ignores the rank column and breaks an exact score tie by document number
  **descending** (`comp_sim_docno` in `form_res_rels.c`). The harness kept the engine's order
  (document id ascending), so on ArguAna it reported **0.4005** where `trec_eval` reads **0.3970**
  from the same file: 5,699 exact duplicate scores, 183 queries with a tie in the top 10, 84 queries
  whose nDCG differs. Applying the reader's tie-break to a rounded run makes the two per-query equal,
  1,406 of 1,406, and the pin `arguana/uax29-aligned` is re-recorded from 0.4005 to **0.3970** as a
  measured value, not a copied one. The replay also retrieves at the reference run's depth (1,000)
  rather than 10: a document at rank 11 can enter the top ten by tying the tenth score, and that
  boundary alone is worth 0.0004 in the aggregate, across four queries. NFCorpus and SciFact are
  unchanged; no configuration had a tie inside their top ten. The table header now names the depth
  the metrics are measured at (`MetricDepth.Cutoff`) instead of `--top-k`, which had printed
  `nDCG@1000` over an nDCG@10 value.

- **The evaluation page attributed `ts_rank_cd`'s NFCorpus gap to its matching rule.** It is not:
  OR-ing the terms moves NFCorpus 0.1864 → 0.1881, so the gap there is the ranker (coverage has no
  idf). On SciFact the rule is worth 5.3× and the ranker is still the rest. The rows behind both
  statements are now published.

## [1.0.0] — 2026-11-10

The first stable release. The public API is now versioned by semantic versioning: a breaking
change requires a major release, additions are minor, and fixes are patches. The package metadata,
the symbol packages and the generated API page are part of the release gate.

### Compatibility

- **No public type or member was removed since 0.10.0.** The feedback engine's 0.10 constructor
  and `CreateMulti` overloads are retained alongside the new `candidatePool` and `boostMode`
  parameters, so an assembly compiled against 0.10.0 keeps binding. The only contract change is
  additive: `Bm25Scorer` now implements `IWeightedQueryScorer`.
- **The positive-feedback aggregation changed** (see Fixed). Callers that tuned `minSimilarity`,
  `maxBoost` or channel weights on 0.10.0 should re-measure.

### Added

- **`--diagnose-doc <id>`** in `bench/LexiSharp.Eval` (`DocumentDiagnosis`): the dual of
  `--analyze` — not *which queries does this configuration miss* but **why does no technique, or
  only a minority, surface this document**. It replaces the metrics table (same fixed rows, probed
  for one document) and is refused with exit 2 alongside the flags whose output lives only in that
  table. Per judging query — or per the one `--diagnose-query` names, whether or not it judges the
  document — it prints the reach verdict, decided from the index before any rank is read
  (`Excluded`, `QueryHasNoTerms`, `DocumentHasNoTerms`, `VocabularyAbsent`,
  `AnalysisRemovedOverlap`, `NoVocabularyOverlap`, `Reachable`); the analyzed query terms with df
  and presence, the surface words the analysis removed, and the covered idf mass with its
  `--analyze` band; the baseline BM25 arithmetic plus the page cut the document had to reach; and
  one rank per fixed row at `--diagnose-depth` (default 1000), cascade rows capped at their shipped
  candidate pool and marked `†`. Two counterfactual probes are added and never counted as
  techniques — `b=0` isolates length normalization, an analysis-free control index separates *the
  analyzer removed the match* from *the words were never there* — and `missing` names the IR
  capability the measurement asserts is absent, each entry carrying the row, rank or idf number
  behind it. Lanes the run never enabled read as `not measured`, never as a failure. The row list
  comes from `Evaluation.BuildConfigurations`, now shared with the metrics table so the two cannot
  drift. Pinned by `DocumentDiagnosisTests`.

- **`--analysis-diff <analyzer>`** (`AnalysisDiff` in `bench/LexiSharp.Eval`): what a second
  analysis would change about a corpus, in the two units a percentage cannot give — terms and pairs.
  Runs instead of the metrics table and is refused (exit 2) alongside it, and with `--dense` /
  `--rerank`, which it never reads: it prints both fingerprints' term counts in one delta, the terms
  only one analysis indexes (top ten by document frequency), the documents either analysis reduces
  to zero terms, and how many judged (query, document) pairs change **reach verdict** — transition
  counts first, then up to twenty ids. The verdicts come from `DocumentDiagnosis.Measure` and
  `DocumentDiagnosis.Reach`, extracted for this so that a verdict here and the same pair under
  `--diagnose-doc` are one definition rather than two. Measured on NFCorpus, default against
  `--analyzer english`: 838,399 → 655,153 terms, 15,204 / 7,888 terms one side alone, and **1,667 of
  12,334 judged pairs (13.5%)** moving verdict — 1,131 `Reachable → AnalysisRemovedOverlap` (the
  stop list took the only shared word) and 383 `NoVocabularyOverlap → Reachable` (Porter put one
  back). Reachability only: nothing searches, so the changed ids are input to `--diagnose-doc`
  rather than a result. The fingerprint's "scores below are comparable" sentence is now printed
  only when scores are actually printed — `--fingerprint` and this mode both stopped before the
  table and were saying something about scores they never produced. Pinned by `AnalysisDiffTests`.

- **`IContextualEvidenceScorer`** (core) and **`ContextualExpansionSearchEngine`**
  (`LexiSharp.Expansion`): multi-hop evidence retrieval in the SAG2 style — an initial BM25
  pass followed by passage-to-term-to-passage expansion, where a contextual decision model
  (JEV and its open, locally-runnable alternatives: jevos, Von, Decider, or any chat model
  behind `Microsoft.Extensions.AI`) judges each candidate against the evidence chain assembled
  so far. LexiSharp never runs the model; it is supplied by the consumer behind the seam. A
  model-free `ContextualTermOverlapScorer` exercises the loop offline. Parameters (B, s, L, p, H)
  are configurable; the default matches the published architecture (B=100, s=10, L=20, p=5, H=2).

- **`Bm25VaScorer`** (`LexiSharp.Ranking`): BM25VA, Okapi BM25 whose normalization interpolates
  between document verboseness (`|d| / distinct terms`) and length (Lipani, Lupu and Hanbury,
  2015). `b = 1` reproduces `Bm25Scorer` to the bit — pinned by
  `Bm25VaScorerTests.AtBOneIsExactlyBm25` and by a `BM25 (b=1) [control]` row in the harness —
  and `b = 0` removes length from the ranking. `Bm25VaParameterTuner` fits `(k1, b)` and reports a
  winner at `b = 1` as the null result (the search collapsed onto BM25). Measured with
  `--bm25va` / `--tune-bm25va`: the fitted `b` is interior (0.25 on NFCorpus, 0.5 on SciFact) but
  the score ties tuned BM25 on NFCorpus (0.311) and beats it by 0.001 on SciFact (0.665), with
  recall@10 moving the other way; on ArguAna the fixed points lose 0.021 and verboseness alone
  loses 0.120. The scorer declines the term-at-a-time fast paths (verboseness is not in the
  postings), so on ArguAna a row costs 55 s at `--jobs 8` against BM25's 0.5 s. See
  `docs/ranking.md#bm25va-verboseness-normalized-bm25`.

- **Query-term reweighting** (`IQueryTermWeighter`, `IWeightedQueryScorer` in
  `LexiSharp.Core`; `CoOccurrenceQueryTermWeighter`, `QueryTermWeightingMode` and
  `ReweightingTextSearchEngine` in `LexiSharp.Expansion`): weights each query term from the
  windowed co-occurrence graph `PmiTermExpander` already learns, and applies it in the scoring sum
  — the terms stay in the query, so candidate enumeration is unchanged. `Bm25Scorer` implements
  `IWeightedQueryScorer`: `WithTermWeights` returns a private copy whose idf carries the weights,
  the prototype is never mutated, and the decorator rebuilds the scorer per search so concurrent
  queries cannot see each other's weights. Syntax-bearing queries pass through untouched.
  `PmiTermExpander.AssociationsWith` exposes one term's PPMI to a set of others in one pass.
  Measured with `--reweight` (nDCG@10, in-sample): `redundancy` down-weighting loses on all three
  corpora (0.308 → 0.301 on NFCorpus, 0.662 → 0.548 on SciFact, 0.320 → 0.219 on ArguAna);
  `centrality` up-weighting gains 0.008 on ArguAna (0.320 → 0.328) and loses 0.012–0.046 on the
  two short-query corpora. `minimumQueryTerms` (floor 30 measured here) makes the short-query
  corpora exact no-ops while keeping the ArguAna gain, so the direction matters and the estimate
  is only worth acting on when the query is long enough. At the tuned operating point the gain is
  **not additive**: on ArguAna, `b = 1` reads 0.353 and the weighter reads 0.354 / 0.355, so the
  +0.008 at the library default becomes +0.001 / +0.002 and the feature is not a default. Opt-in;
  see `docs/ranking.md#query-term-reweighting`.

- **`SpreadBm25Scorer`** (`LexiSharp.Ranking`): BM25 whose term frequency is the number of distinct
  non-overlapping windows holding the term, blended with the raw count by `alpha` (`0` is exactly
  `Bm25Scorer` — pinned by `SpreadBm25ScorerTests.AtAlphaZeroIsExactlyBm25` — and `1` is the spread
  alone). Measured with `--spread` across `b = 0, 0.5, 1`: the hypothesis that a spatial count makes
  length normalization redundant is **refuted** — at `alpha = 1`, `b = 0` reads 0.143 against 0.355
  on ArguAna and 0.642 against 0.663 on SciFact — and at a fixed `b` the spread moves nDCG by at
  most 0.002 on NFCorpus, SciFact and ArguAna. The scorer declines the term-at-a-time fast paths
  (it reads positions), so an ArguAna row costs 58–77 s at `--jobs 8` against BM25's 1 s. See
  `docs/ranking.md#spread-tf-bm25-over-distinct-windows`.

- **`FeedbackAwareTextSearchEngine` can over-fetch a candidate pool and scale its boost
  relatively.** `candidatePool` requests `Offset + max(Limit, candidatePool)` candidates from the
  inner engine and cuts the caller's page after the feedback boost, so a document beyond the
  requested page can still be promoted; `Offset` and `MinimumScore` then apply to the boosted
  ranking. `FeedbackBoostMode.Multiplicative` replaces the additive score-point bonus with
  `score * (1 + strength * maxBoost)`, so the same `maxBoost` means the same relative change
  whatever the scorer's scale. The defaults (`candidatePool: 0`, `Additive`) keep the previous
  behaviour. Pinned by `FeedbackAwareTextSearchEngineTests`.

### Fixed

- **`QueryFeedbackHistory` keeps the exact-match association ahead of loosely similar ones.**
  `2424421` replaced the per-document `Math.Max` with a sum so negative and positive associations
  could compose, but that also summed positives across every historical query: at
  `minSimilarity = 0.1`, a document chosen for four queries that each shared one token with the
  current query (4 × 0.5 = 2.0) beat the document chosen for the exact query (1.0), and the
  engine's `[-1, 1]` clamp erased the remaining difference — at a channel weight below 1 the
  exact match lost outright. Positive evidence now takes the strongest association again, while
  penalties accumulate separately; the result no longer depends on insertion order. Callers that
  only record positive rewards see the 0.9.0 behaviour again, and those that tuned
  `minSimilarity`, `maxBoost` or channel weights on 0.10.0 should re-measure. No API or persisted
  snapshot format changes.

### Security

- **File-backed loaders, segment stores and MessagePack persistence reject path traversal.**
  Every path those APIs open is checked by the new `PathSafety` helper before it touches the
  filesystem; a path containing `..` is refused with `ArgumentException` rather than resolved.
  Covers `TextFileLoader`, `MarkdownLoader`, `JsonDocumentsLoader`, `FileSystemScan`, the mapped
  and segmented stores, the journal, and the MessagePack save/load entry points. The helper is
  public so a consumer composing its own loader can apply the same rule.

## [0.10.0] — 2026-11-06

### Added

- **`BayesianFusionMerger`** in `LexiSharp.Hybrid`: merges per-engine results by calibrating
  each engine's native score to a probability of relevance (`CalibratedScoreConfidence`) and
  combining them with the naive Bayes rule, instead of blending ranks (RRF) or normalized
  scores. Measured on SciFact (150 held-out queries): nDCG@10 = 0.6927 vs RRF 0.6628 (+0.03).
  Requires one trained calibrator per source engine.

  Reproduces from `CalibrationMeasurementTests.BayesianFusion_OnSciFact` on the cached SciFact
  corpus and embeddings (no network). Settings: SciFact (BEIR, md5 5f7d1de60b170fc8027bb7898e2efca1),
  300 test queries, 150/150 train/held-out split by file order; `Tokenizer.Default` (lowercase,
  diacritics folded, no stemming); BM25 k1=1.5, b=0.75; dense multilingual-e5-small at 256 tokens,
  384 dimensions; gain convention linear (1.0 per relevant document); calibrator
  `CalibratedScoreConfidence` with `CalibrationMethod.IsotonicRegression` per engine; fusion is the
  naive Bayes combination `(p₁·p₂)/(p₁·p₂+(1−p₁)·(1−p₂))`; RRF k=60; metric nDCG@10. The test
  now asserts 0.6927 (±0.002) and a margin of 0.02 over RRF, instead of `Assert.True(true)`.

- **`BayesianFusionMerger` now explains its own arithmetic.** It implements `IMergeExplainer`:
  unit weights (naive Bayes does not weight sources) and identity normalisation (calibration is a
  function of each engine's own score, not a division), with `NormalizationName = "calibrated"` so
  the trace labels the row honestly. The per-document detail carries the raw per-engine scores
  already; the query-level step records the weights and the label, and a reader with the trace and
  the merger's calibrators can reproduce `p = (p₁·p₂)/(p₁·p₂+(1−p₁)·(1−p₂))` by hand.
  A rank merger still implements no such contract.

- **`ReformulatingTextSearchEngine`** in `LexiSharp.Expansion`: generates query variants
  from a term corrector's uncertainty (one variant per term with a distinct correction) and
  fuses the result lists. Accepts an optional `CalibratedScoreConfidence` to fuse variants
  by Bayesian fusion instead of RRF.

- **Negative feedback support** in `QueryFeedbackHistory` and `FeedbackAwareTextSearchEngine`:
  `Record(query, documentId, reward)` now accumulates negative rewards instead of
  neutralizing them, and the engine clamps combined strength to [-1, 1] instead of [0, 1],
  so a rejected document receives a penalty.

### Added

- **The classifier surface has an async contract and a snapshot publish point.** `IAsyncTextClassifier`
  and `IIncrementalAsyncTextClassifier` name the async train/predict/learn surface that
  `CentroidClassifier` and `NearestNeighborClassifier` already implemented, and
  `SynchronizedTextClassifier` now forwards it under the same lock as the synchronous members — so a
  caller mixing `PredictAsync`, `LearnAsync` and `Predict` no longer bypasses synchronization. A
  cancelled async call leaves the lock queue instead of waiting behind a long writer, and
  `SupportsIncrementalAsync` reports whether `LearnAsync`/`UnlearnAsync` are actually available.
  `AtomicClassifierReference` is the classifier counterpart of `AtomicEngineReference` for the
  retrain-and-swap path: build a fresh model off-lock, publish it atomically, and let each reader
  capture one model per prediction.

### Changed

- **The blend reuses its prediction scratch per thread and the divider runs on integer feature
  ids.** A blend prediction allocated a probability dictionary, a trained-category set, a bonus
  dictionary, a second dictionary to renormalize the priors and a ranking array on every call;
  those are now one per-thread scratch, reset on rent, so a prediction allocates only its result
  page. `BlendBenchmarks.TwoLanes` reads **787 ns and 576 B** instead of 870 ns and 1.6 KB. The
  divider resolves every feature to an id once, reorders the ids into ordinal name order (the
  split tie-break is then an integer compare), and walks the node frequencies, the postings
  (compressed sparse row) and the scores as flat integer arrays instead of string-keyed
  dictionaries and one list per candidate; the per-document slice buffer is rented from
  `ArrayPool`. `DivideCorpus` reads **5.65 ms instead of 9.58 ms**, and the tree it builds is
  identical node for node to the previous implementation on a 10 000-document corpus.

- **The classifiers added for 0.9.0 allocate less and use the vector width.** The BM25
  neighbour now carries a postings index for selective queries and keeps each document's sorted
  term frequencies for the scan a broad query uses instead; the estimate that chooses between
  them is `total postings > 2 × documents`. `NearestNeighborClassificationBenchmarks.PredictBm25K5`
  reads **1.05 ms** on the 38-word synthetic corpus (the scan-only variant reads 0.93 ms; those
  terms sit in most documents, which is the worst case for postings), while the pinned 20
  Newsgroups KNN run's predict phase falls from **857 ms to 310 ms**. The store retains **1.6 MB**
  against **849 KB** for the scan-only version; the full `InMemoryTextIndex` (positions and
  fields) was **8.8 MB** and is not used. The dense neighbour keeps its vectors in one buffer; the
  centroid attains one array of category/vector/norm entries and skips a second validation pass;
  the blend aggregates in place; and the linear model vectorizes its class loop with
  `Vector<double>`. `PredictDenseK5` reads **1.32 ms** instead of **1.58 ms**,
  `BlendBenchmarks.TwoLanes` **0.79 us** instead of **1.41 us** (576 B instead of 2.4 KB),
  `TrainDecisionTree` **36 ms** instead of **50 ms**, and the 25-tree forest's training phase in
  the 20 Newsgroups pin falls from **8.54 s to 6.57 s** with accuracy unchanged. `VectorSimilarity`
  now vectorizes `Center`, `Normalize`, `CenterAndNormalize` and the finite-value check used by
  the centroid and neighbour validators, and the hashing provider uses that shared normalize.

### Removed

- **`SearchOptions.PruneByBlockBound` and the block-bound pruning path.** Built, measured, and removed the
  same week. It was correct — the same page for seven scorers at three page sizes on both indexes — and on
  no shape did it beat the pass the engine already chooses. As a pivot it skips for real: **42 % off the
  document-at-a-time pass on a query of 20 mixed terms at 100,000 documents and on Quora's 522,931, 63 %
  at 500,000**. But that pass is 2.5-4.3× behind the accumulator on every shape, so the best row still
  ends **1.33× behind the accumulator**, and on a query of the corpus's heaviest terms the pivot costs
  **twice** the pass because nothing can be skipped. A controller that would decide from what the engine
  observes was tried five ways and rejected: every signal either kept both shapes or disabled both. The
  measurements and the reasoning stay on the benchmarks page; the code does not, and the `wand` lane
  remains as the instrument that prices the skips in entries.

### Fixed

- **The first prediction after a centroid or linear-classifier mutation no longer races another
  reader.** `CentroidClassifier.EnsureBuilt` filled `_globalMean`, `_centroids` and
  `_centroidEntries` in place from `Predict`, and `LinearClassifier.EffectiveCategories` wrote the
  category array, its index and the dirty flag as separate fields; the wrapper's read lock lets
  readers overlap, so two readers could observe a half-rebuilt table. Both now build one immutable
  state object under a private gate and publish it with a volatile write; the empty centroid state
  is read-only, so an untrained instance cannot leak a mutation into another. Both models have a
  two-hundred-round stress test that invalidates the state and starts eight readers on each round,
  and the centroid test runs with `CenterOnGlobalMean` on so it exercises the field that used to be
  filled in place.

- **A decoded-postings cache too small for a term no longer allocates 3.8 MB a query, and no longer
  drops the term.** `SegmentTextIndex` allocated `int[df]` twice before asking the cache whether it
  could keep the result, so on a 500,000-document store with the 200,000-entry budget the head term
  (477,361 entries) allocated **3,825,832 bytes per search** — a large-object allocation on every
  query — and the cache evicted it immediately, retaining nothing. The accumulation path then returned
  as soon as the cache declined, so the term contributed nothing and the page came back empty. The
  budget is now checked before the allocation, and a declined term falls through to the block walk.
  Measured on the store lane: 9.98 ms and 3,825,832 B became 7.97 ms and 6,808 B, and
  `CursorPassParityTests` pins the page against the in-memory index for a cache smaller than the term,
  because the empty page is the failure and only a page comparison catches it.

- **The search endpoint encodes the characters a document carries before they reach a page.**
  `highlightedText` is markup — the `<em>` tags sit inside the document's own text — and
  `LexiSharpSearchEndpoint.Handle` built its query options without `HighlightOptions`, so the core's
  default always applied: `EscapeHtml` off. A document holding `<img src=x onerror=...>` came back
  as an element, and no parameter on the route could say otherwise, which made the one field the
  endpoint returns for rendering the one field a page could not safely render. The endpoint now
  highlights with `EscapeHtml` on, so the tags it inserts are the only tags in the value. The
  core's default is unchanged, because a console or a log still wants the text verbatim; the
  façade can still choose either. The endpoint's test sends a document carrying an element, an
  ampersand and a quote, and reads `highlightedText` back out of the JSON.

- **A memory-mapped segment is searched concurrently without one search decoding another's block.**
  The fetch buffer belonged to the `SegmentReader`, and a `SegmentTextIndex` opens one reader per
  segment that every search over the segment shares. A mapped source hands out no spans, so each
  posting walk copies its block into that buffer and parses it there: two concurrent searches wrote
  the same bytes and the later copy won, which returned a different document's frequency for the
  ordinal asked — a wrong score and a wrong page, or a block that did not parse. The buffer is now
  per thread (8 KB, created on first use, nothing per search), which leaves the format's own rule
  in place: one source-backed walk at a time on a thread. `SegmentReaderConcurrencyTests` makes the
  interleave a fact with a barrier in the copy step rather than a scheduling accident; against the
  shared buffer it reads `1` where the document holds `4`.

- **A length read from a segment is checked without overflowing the check.** `Slice` and
  `ReadInt32` compared `offset + length` against the segment's size in 32-bit arithmetic, so a
  four-byte field holding `int.MaxValue` wrapped the sum negative and passed. On a viewed source
  that surfaced as `ArgumentOutOfRangeException` instead of `InvalidDataException`; on a mapped
  one it reached a buffer sized from the length. Both now compare `length > size - offset`, which
  cannot wrap, and `SegmentRoundTripTests` corrupts the table slot and the length field in turn.

## [0.9.0] — 2026-11-02

### Added

- **The concurrency lane can measure the store a deployment runs.** `concurrency --store` swaps the
  in-memory index for a committed `SegmentedTextIndex` opened with a decoded cache, and `--mapped` opens
  it as a mapping; the corpus, the query mix, the worker loop and the warm-up are unchanged, so the row
  is the same question asked of the deployable path. One run per row at a one-minute load of 3-5:
  throughput rises **4.1×** across eight callers against the eight that would be free, the mix's median
  grows 1.9× (array) and 3.1× (mapped), allocation per search is the page decode at 7,176 B in every
  row, and mapping costs 2.3× the array's median at one caller. The `sync` wrapper stays within 3 % of
  raw, because with no writers it is a read lock that never waits. It exercises concurrent searches
  through a mapped store but does not verify their pages — that is `SegmentReaderConcurrencyTests`'
  job, which drives the copy step through a barrier.

- **Online bucket metrics carry top-k accuracy.** `OnlineBucketMetrics` now has `AccuracyAtK` and
  its own block-bootstrap interval alongside top-1, so "the category was second" is visible inside
  the never-seen-text bucket and not only in the overall report. The online pin carries the same
  per-bucket top-k figures.
- **The predict-then-learn evaluator is a library API.** `OnlineClassificationEvaluator.Evaluate`
  takes any `ITextClassifier`, an ordered `OnlineEvaluationExample` stream with a block per row and
  an optional `BlendContext`, and returns top-k accuracy, seen/never-seen buckets, a
  precision/coverage curve and block-bootstrap intervals. The command-line lane now calls the same
  code instead of keeping its own copy in `bench/`.
- **An empty vector means "no embedding".** `IEmbeddingProvider` may return
  `ReadOnlyMemory<float>.Empty`; `CentroidClassifier` and the dense `NearestNeighborClassifier`
  skip that example in training, `Learn` and `Unlearn`, and return nothing for it at prediction.
  A provider no longer needs a sentinel vector or a dimension hack to decline a text.
- **Candidates are documented as normalized.** `BlendContext` says that the absolute evidence mass
  is discarded and that a caller who wants agreement to count must fold it into `CandidateWeight`.
- **The dense KNN caches each stored vector's norm.** A prediction computes the query norm once
  and then one dot product per document, instead of recomputing both norms for every pair. On the
  synthetic 2 000 × 256 benchmark `PredictDenseK5` reads **1.659 ms** for 16 queries instead of
  **2.703 ms**; `TrainDense` pays one norm pass per stored document. The online coverage sweep is
  now O(n log n) rather than O(n²), and the linear model caches its effective category array and
  index instead of rebuilding them per prediction.
- **A tested predict-then-learn evaluator, for any classifier.** `classification-online` replays an
  ordered stream, predicts before it learns, buckets rows by whether the text or the category had
  been seen, reports top-k accuracy, a precision/coverage curve and a block bootstrap interval. It
  pins the subject-only Naive Bayes run: accuracy@1 **0.6859** [0.6669, 0.7030], accuracy@3
  **0.8388**, macro-F1 **0.6787**, and **0.873** precision at 0.505 coverage. The three ad-hoc
  loops in the eval command remain for the existing pins; the new verb is the tested path.
- **A BM25/dense nearest-neighbour classifier.** `NearestNeighborClassifier` stores documents and
  ranks them with Okapi BM25 or cosine, with `Score`, `Rank` and `Temperature` votes, exact
  `Learn`/`Unlearn` by document id, exclusion before the top-k cut, and a bounded top-k buffer.
  On the subject split it selects `K = 3` on validation and reads **0.5073 / 0.4890** on test,
  against Naive Bayes's **0.5624 / 0.5293**; McNemar **p = 1.29e-12** in Naive Bayes's favour. The
  run is pinned in `classification-20news-subject-knn.json`, and the docs publish the loss.
- **A blend of any number of lanes, with injected evidence.** `BlendTextClassifier` generalizes
  `FusedTextClassifier` (which is now the two-lane facade) and adds `ICandidateTextSource` for
  categories no model learned and `ITextPriorSource` for additive log-prior bonuses on categories
  that are present. It is an `IIncrementalTextClassifier`: `Learn`/`Unlearn` reach every lane and
  refuse before mutating when one lane cannot learn. A `BlendContext` overload accepts candidates
  and priors for one request without storing them on the blend. The Jira/neighbour/recency
  implementations stay in the caller; the core only owns the seams.
- **Centroid `Learn`/`Unlearn` and centring.** `CentroidClassifier` now carries double-precision
  sums, counts and a global mean, so learning one document is indistinguishable from training on
  the whole corpus, unlearning is exact with a deterministic provider, and a category that loses
  its last document is retired. `CenterOnGlobalMean` subtracts the corpus mean before the cosine;
  it is off by default and its effect is not measured here. The model persists through
  `ClassificationModelSerializer`; the provider is not stored.
- **The linear model can learn a category it never trained on.** `Learn` now accepts an unseen
  label and scores it as a virtual category (ledger mass plus `UnseenCategoryBias`), with
  `CorrectionWeight` separating the strength of a correction from the training learning rate and
  the sample weight. `TopFeatures` returns an empty list for a virtual category; a label whose
  vocabulary is entirely unknown still cannot be learned without a retrain. The model format is
  **version 2**; version 1 is refused rather than guessed.

- **A centroid classifier reads vectors, and a fused classifier blends it with Naive Bayes.**
  `CentroidClassifier` computes one mean per category from an `IEmbeddingProvider` and ranks by
  cosine; `CentroidClassifier<TItem>` exposes the same model over caller-supplied vectors, so a
  non-text item (a window title, a time bucket, an image descriptor) uses the same arithmetic.
  `FusedTextClassifier` blends two `ITextClassifier` posteriors by a weight that has to be tuned
  on validation. The eval harness gains `classification-centroid`, which measures both models and
  the blend on 20 Newsgroups with an E5 ONNX export. No model ships; the ONNX provider is the
  `LexiSharp.Onnx` seam. Prediction caches each centroid's norm at training time and the query's
  once per call, so a category costs one dot product; only the returned categories become result
  objects.
- **Precision at a chosen coverage.** `classification --coverage` retrains each model, sweeps the
  winning probability and reports the precision over the documents each threshold covers;
  `--coverage-target` sets the share the recommendation must cover. On 20NG at a 50 % target the
  linear model reads **0.964** precision on **0.501** coverage, the forest **0.868** on **0.500**,
  Naive Bayes **0.914** on **0.500** and the tree **0.775** on **0.506**.
- **Question trees and a forest over any feature space.** `DecisionTreeClassifier` learns a binary
  question tree — the most discriminative feature first — and `Explain` returns the path;
  `CorpusDivider` does the same without labels, splitting an unlabelled corpus into two
  recursively; `RandomForestClassifier` bags the trees for accuracy and deliberately drops the
  path. All three read an `IFeatureSource<TItem>`, so text is one dimension among any others
  (bucketed time, transitions, derived flags), and all take an optional sample weight, which is
  where a half-life belongs: `weightOf: item => Math.Pow(0.5, age(item) / halfLife)`. The core
  never sees a clock. A feature can also carry a numeric value, and the tree scores thresholds
  over it, so a time or a frequency is learned as `>= t` rather than as a bucket name; a missing
  value answers no. A question can also carry a cost, and the split score is divided by it, so a
  cheap question that is almost as discriminative wins over an expensive one. The tree can decline
  to answer: `MinLeafProbability` and `MinLeafSupport` withhold a prediction whose leaf is too
  flat or too small, and `Explain` still shows the path. `ClassWeights` multiplies a category's
  sample weight, so a majority class no longer dominates the impurity and the leaves; a weight of
  zero removes the class. A feature can be present, absent or unknown; `UnknownIndicatorSource`
  turns the unknown into an explicit `unknown:<name>` feature, and `MaskedFeatureSource` suppresses
  the inner dimensions when an item is generic or excluded. The tree keeps a correction
  ledger: `Reinforce`/`Unreinforce` add or remove signed mass at the leaf an item reaches without
  retraining, `Explain` shows the adjusted leaf, and `Train` clears it. `LinearClassifier` is the
  accuracy companion: multinomial logistic regression over the same feature seam, AdaGrad, a
  deterministic shuffle, and coefficients through `TopFeatures`; it has no question path.
  `TemperatureCalibrator` fits one temperature on a validation set by minimizing log-loss, and
  `CalibratedClassifier` wraps any `ITextClassifier` with it without changing the top category; on
  the linear model it reads **T = 1.04**, log-loss **0.7741 → 0.7650**, Brier **0.2855 → 0.2855**,
  so the softmax was already close. The forest's averaged probabilities are underconfident
  (**T = 0.35**, log-loss **1.8156 → 1.2785**), while the tree's **T = 0.87** does not transfer.
  The forest is a bagged ensemble with a global feature subset per tree, not Breiman's per-split
  sampling, and has no OOB estimate or feature importance. The linear model also keeps a correction ledger:
  `Reinforce`/`Unreinforce` add or remove signed mass on the item's features without retraining,
  and `Train` clears it. `IdfWeighting` and `StandardizeNumericFeatures` are opt-in;
  IDF measured a loss on 20NG (**0.7753 / 0.7682** against **0.8085 / 0.8027**), and sublinear
  TF-IDF — `emitTermFrequency: true` plus `IdfWeighting` — lost too (**0.7757 / 0.7676**); both
  stay off.
  The classification pin stores per-class F1, a SHA-256 of the ordered predictions, and each
  metric's percentile-bootstrap 95 % interval over the test split; the eval prints McNemar
  against Naive Bayes: the linear model fixes 905 documents and breaks 520
  (p = 2.6e-24), while the forest and the tree lose significantly. `--cv` runs a stratified
  5-fold cross-validation on the train split, fixed seed: the linear model reads
  **0.8918 ± 0.0070** and Naive Bayes **0.8190 ± 0.0063**, about eight points above the held-out
  figures because `20news-bydate`'s halves are disjoint date windows — the held-out number is the
  one to quote, and the CV table is published with that limit. A CI job replays the tuned pin.
  `Learn`/`Unlearn` fold one labelled document into a trained tree or linear model and remove it
  exactly, without rebuilding the structure or the coefficients; at 11 300 documents a Learn pass
  over 2 260 reads **0.43 s / 0.63 s** against **14.1 s / 25.7 s** for a full retrain in the same
  run. `ClassificationModelSerializer` saves a trained tree, forest, linear model or calibrated wrapper
  in a versioned binary (`LXCL`, version 1) with the vocabulary, prediction options and ledger; the
  tokenizer is not stored, so load with the same feature source. The evidence is long 20 Newsgroups
  messages, and the subject-only run (`--text subject`) confirms it does not transfer: linear
  **0.5533 / 0.5295** against Naive Bayes **0.5624 / 0.5293**, McNemar p = 0.16.
  Measured on the standard `20news-bydate` split: the single tree reads **0.4457** accuracy / **0.4945**
  macro-F1, the forest **0.6621** / **0.6584**, Naive Bayes **0.7573** / **0.7289**, and
  `LinearClassifier` **0.8085** / **0.8027** — the tree and forest are explainability/ensemble
  options, the linear model is the accuracy one. See
  [evaluation](docs/evaluation.md#classification-on-20-newsgroups) and
  [text analysis](docs/text-analysis.md#question-trees-classification-and-corpus-division).

- **`OnnxTextEncoder` caches query embeddings and batches 8 texts by default.** The cache keeps
  256 text → vector entries keyed by query/passage role (`EmbeddingCacheCapacity`, `0` disables);
  only the single-text methods use it. The batch default moved from 32 to 8 after the medium
  benchmark put batch 8 ahead of both one-at-a-time and batch 32 on CPU.

- **E5's Unigram `tokenizer.json` is deliberately not accepted by `BpeOnnxTokenizer`.** The
  exception now names the file to use instead: the checkpoint's `sentencepiece.bpe.model` with
  `SentencePieceOnnxTokenizer`.

- **`OnnxTextEncoder` asynchronous methods run on bounded workers.** `MaxConcurrentInference`
  (default `1`) and `InferenceQueueCapacity` (default `64`) move the session call off the caller's
  thread and provide backpressure; the synchronous overloads are unchanged.

- **`LexiSharp.Onnx`, an optional ONNX Runtime package for local embeddings and reranking.**
  `OnnxTextEncoder` implements `IEmbeddingProvider` and `OnnxCrossEncoderScorer` implements
  `ICrossEncoderScorer`; `BatchedCrossEncoderReranker` is their `IReranker`. BERT WordPiece,
  SentencePiece and byte-level BPE tokenizers are included, and no model ships — the caller
  supplies the `.onnx` file, the vocabulary and the tensor names. Additive: installing the core
  package alone is unchanged. Its measurements, commands and limits are in
  [the ONNX guide](docs/onnx.md); the BEIR dense rows it reproduces are 0.304 / 0.655 / 0.313 on
  NFCorpus / SciFact / ArguAna.

- **`IBatchEmbeddingProvider` and atomic, chunked `IndexAsync` on the vector engines.** A provider
  that implements the batch interface embeds a corpus in bounded chunks; the in-memory engine
  leaves the previous corpus searchable when a provider call fails, and the PostgreSQL engine
  computes embeddings before opening the truncate-and-insert transaction. Existing
  `IEmbeddingProvider` implementations keep working one text at a time. `EmbeddingBatchSize`
  defaults to 128.

- **`IEmbeddingSignatureProvider`, `VectorIndexSnapshot` and a PostgreSQL `*_meta` signature.**
  A provider can identify the model, tokenizer and preprocessing that produced its vectors;
  `ExportSnapshot`/`ImportSnapshot` and `EnsureSchema` refuse a different pipeline unless the
  caller passes `allowSignatureMismatch`/`AllowSignatureMismatch`. Additive: a provider without a
  signature keeps the old behaviour until it is imported into a signed engine, which now requires
  the opt-in.

- **The cursor lane's table reaches 1,000,000 documents.** Two runs on 2026-10-29, both passes forced
  and alternated inside one loop, each cell the mean of the two: a one-term tail query reads a `p50`
  of **6.35 µs** and a three-term one **12.50 µs**, against an isolated clear of **18.9-19.9 µs**,
  where the same queries through the accumulator cost **24.60 µs** and **36.15 µs** (3.9× and 2.9×).
  The head term reads **10.78 ms** for 954,943 posting entries, 11.3 ns a entry against the 500,000
  row's 11.0. The before column at that size is the accumulator forced on the same build and not a
  checkout of the tree before the pass existed — the shipped build takes the cursor pass there now —
  and the page says which rows are which. A same-day control at 100,000 documents reproduced the
  published after column exactly on the three-term query and left the head row uninflated.

- **`LexiSharpIndex<T>.Search(query, options, CancellationToken)` and
  `LexiSharpSearchEndpoint.Handle(index, parameters, CancellationToken)`**, plus the route passing
  `HttpContext.RequestAborted` through. The engine already honored a token; nothing could supply one.
  `SearchWithFacets`/`SearchWithNumericFacets` still take none, because `IFacetedSearchEngine` does
  not and adding a parameter to an interface member breaks every engine that implements it.

- **`HighlightOptions.EscapeHtml`** encodes the document's own characters around the highlight tags,
  for a result that can be inserted into a web page; off by default so the existing output is
  unchanged. **`LexiSharpQueryOptions.HighlightOptions`** is how the facade reaches it —
  `LexiSharpHit<T>.HighlightedText` is markup, and a page that renders it must encode the text the
  document contributed.

- **`TokenizerOptions.SymbolTerms`, and the middle dot as a letter-to-letter joiner.** Two rules that
  the reference's analyzer applies and this one did not: Lucene 10 emits `©`, `®`, `™` and `↔` as
  terms where Lucene 4.8 dropped them, and joins `mg·dl` into one token where the tokenizer split it.
  Measured over the BEIR corpora the difference was 503 terms on NFCorpus and 43 on SciFact — the
  whole remaining gap between this library's index and the published term counts, which now match
  exactly (637 485, 838 128, 969 528) at zero tolerance. `SymbolTerms` is empty by default, so the
  default analysis is unchanged; the `uax29` analyzer sets both rules.

- **`InMemoryVectorSearchEngine` can store and scan int8 vectors.**

  `InMemoryVectorSearchOptions.Quantization = VectorQuantization.Int8` stores each row as signed
  bytes plus one scale (`scale = max|v| / 127`) and scans it in the quantised domain, keeping a
  quarter of the float32 payload: at 384 dimensions the layout is 392 B per vector against 1,540 B,
  because the per-vector scale and the cached squared norm do not shrink. The squared norm is
  recomputed from the stored components, `Σqᵢ²`, not copied from the float vector the row was made
  from — the cosine has to divide by the length of the vector the scan reads, or the engine ranks
  with a norm that belongs to a vector it does not hold. The per-vector scale cancels between the
  dot product and the norm, so it is not part of the ranking; it is stored because `Export` hands
  back the dequantised rows, and `Import` reproduces the same ranking.

  It is **opt-in and off by default**: `VectorQuantization.None` is the float32 block and the scan
  it always ran, and a test pins the default engine's exported vectors to the provider's exactly.
  Quantisation is not a default because its recall cost is a property of the embedding model and
  the corpus. The measured recall@10, memory per vector and scan latency, with the command, the
  corpus and what the measurement does not cover, are on
  [the benchmarks page](docs/benchmarks.md#dense-quantisation-lane-quantize).

- **The evaluation harness measures the sparse engine over precomputed SPLADE vectors.**

  `--sparse <dir>` adds a retrieval-quality row for `SparseTextSearchEngine` on the same BEIR queries
  and qrels as every other row, reading vectors produced outside the harness:
  `<dir>/<dataset>.docs.tsv`, `<dir>/<dataset>.queries.tsv`, one line per text keyed by the SHA-256
  of its exact UTF-8 bytes, beside `<dir>/<dataset>.meta.json`. The library still runs no model —
  `bench/LexiSharp.Eval/sparse/encode_splade.py` runs the ONNX export once, and the harness loads the
  result — so the row's name takes the model, the truncation and the top-k from the producer's
  manifest rather than from a flag, and its metrics contain no encode cost. A directory that is
  absent, a manifest that is missing, a malformed line, or a corpus the vectors do not cover is
  refused with the count and an example, because a metric over the covered subset would be a
  different corpus from the row beside it.

  The measured rows, the vectors' provenance and what they do not establish are on
  [the evaluation page](docs/evaluation.md#learned-sparse-splade-through-onnx).

- **The evaluation harness measures the PostgreSQL `sparsevec` engine on those same vectors.**

  `--backend sparse` adds a retrieval-quality row for `PostgresSparseSearchEngine` over the
  directory `--sparse` already names, so the SQL sparse engine and the in-memory one are scored on
  the same corpus, the same queries, the same qrels and the same SPLADE vectors: the difference
  between the rows is the index, not the model. The lane prints two rows over one table named
  `lexisharp_eval_<dataset>` and drops it afterwards — the engine's HNSW index, and the same table
  with `DROP INDEX` — and reports the plan PostgreSQL chose, labelling the first row from that plan
  rather than assuming the graph answered. The vocabulary is the sorted union of the terms in the
  run's vectors; `hnsw.ef_search` is pgvector's default 40, because the engine exposes no option
  that reaches it, and `--backend-ef` is refused with this backend rather than ignored. The
  measured row and what it does not cover are on
  [the evaluation page](docs/evaluation.md#the-sql-backends-on-the-same-corpora).

- **The evaluation harness measures the `pg_trgm` fuzzy backend.**

  `--backend fuzzy` adds a retrieval-quality row for `PostgresFuzzySearchEngine` on the same BEIR
  queries and qrels as the other backend rows, with one row per similarity threshold
  (`--backend-threshold`, comma-separated, default 0.3 — the engine's own). The threshold is the `%`
  operator's match rule, so the rows are a sweep of that rule over one index rather than a tuning
  result, and the printed row says so. The row's name carries the mode, the index shape and the
  thresholds it ran at.

  The measured rows and what they do and do not establish are on
  [the evaluation page](docs/evaluation.md#the-sql-backends-on-the-same-corpora).

- **Numeric range facets and histograms alongside the string facets.**

  `FacetValue` counts distinct strings, which cannot answer "how many hits under 50" or "a year
  histogram". `FacetedSearchResult` gains `NumericBuckets`, and
  `IFacetedSearchEngine.SearchWithNumericFacets` — also on the stock engine, the synchronized,
  routed and expanding wrappers, and `LexiSharpIndex` — takes `NumericFacetRequest`s:
  `Ranges(field, boundaries)` for explicit edges, `Histogram(field, bucketCount)` for equal-width
  buckets between the match set's minimum and maximum. Every explicit range is `[from, to)`; a
  histogram's last bucket is closed at the top, because its top edge is the match set's own
  maximum — and a zero-width match set reports one point bucket rather than dividing by zero.

  Values parse as invariant-culture numbers with the same `NumberStyles.Any` call `MetadataFilter`
  compares with, and a document missing the field does not count — the string facets' rule. A value
  that is not a finite number is in no range and is reported in `UnparseableCount`, because a
  numeric edge has no ordinal position to fall back to the way `MetadataFilter` does. Counts cover
  the whole match set independently of `Offset`/`Limit`, and `Results` is identical to `Search`.
  The existing `FacetValue`, `FacetBucket` and `SearchWithFacets` overloads are unchanged.
- **The query language reads a leading `+`/`-`, so a term can be required or prohibited.**

  `+term` requires the term and scores it; `-term` excludes every document containing it and
  contributes nothing to the score. Both apply to quoted phrases (`+"a phrase"`, `-"a phrase"`)
  and to prefix/fuzzy atoms (`+term*`, `-term~2`), gate before any relevance math, and are
  declared through `QueryFeatures.RequiredTerms`/`QueryFeatures.ProhibitedTerms` — an engine that
  does not implement them throws `NotSupportedException` instead of treating the sign as text.

  **A query whose token begins with `-` changes meaning.** With `SearchOptions.ParseQuerySyntax`
  at its default `true`, `-word` now excludes documents containing `word`; before, the tokenizer
  discarded the sign and the query searched for `word`. A corpus of prose that writes leading
  hyphens literally needs `ParseQuerySyntax: false`, where the query language is not consulted at
  all and `-word` is again ordinary text to the tokenizer. `+word` also used to search `word`; it
  now requires it, which narrows the result set to documents that contain it.

  A `-` inside a token is unchanged: `e-mail`, `well-being` and `foo-bar` tokenize exactly as
  before, because only a leading sign on a whitespace-delimited token is an operator. A query of
  only prohibited terms returns the complement at score `1.0` — a filter, ordered by the
  configured tie-break — and a query of only required terms scores on those terms.

  `RankedTextSearchEngine` implements both. The PostgreSQL and ParadeDB lexical engines declare
  them unsupported and refuse with `NotSupportedException` while the query language is on, as do
  the vector, sparse and fuzzy backends, which already refuse the rest of it; with
  `ParseQuerySyntax: false` the raw text is that backend's own grammar to read.

- **A query can scope an atom to one field: `title:term`, `title:"a phrase"`.**

  A known field name followed by a colon restricts the atom to that field. It combines with the
  existing operators (`+title:term` requires it, `-title:term` excludes it, `+title:"a phrase"`)
  and with the prefix/fuzzy atoms (`title:obsid*`). A scoped term matches only when the field
  carries it, and scores from that field's statistics — term frequency, field length, field
  document frequency — instead of the whole document's; a scoped phrase must sit at consecutive
  positions *inside* the field, so a body occurrence can never satisfy a title phrase. The scoped
  contribution is added to the unscoped terms of the same query, so `title:obsidian notes` ranks
  on both. `FieldScopedTerm`, `FieldScopedPhrase` and `ParsedQuery.ScopedTerms` expose the parsed
  split, and `IFieldScopedScorer.ScoreScoped` is the seam a scorer implements to score one field;
  `Bm25FScorer` is the built-in implementation.

  `RankedTextSearchEngine` declares `QueryFeatures.FieldScopes` only when its scorer implements
  `IFieldScopedScorer` and its index implements `IFieldStatisticsIndex`, and refuses a scoped
  query otherwise with `NotSupportedException` naming the missing capability. A name the index
  does not have is refused the same way rather than returning nothing. `IFieldStatisticsIndex`
  gains `FieldTermPositions` for the phrase check; it has a default implementation that throws, so
  an external index keeps compiling and answering the four statistics, and a scoped phrase over
  one that does not implement it fails loudly. `Explain` refuses a field-scoped query because a
  `ScoreExplanation` has no field per contribution.

- **The evaluation harness can fit BM25F, and reports whether the weighting earned it.**

  `--tune-bm25f` adds a row fitted by `Bm25FParameterTuner`: `(k1, b)` first, then the weight of
  each text field against a neutral `1.0`, with `WeightingHelped` printed beside both scores.
  Opt-in, because it is 29 evaluations over the whole validation set where BM25's grid is 25 and the
  pinned reference replays the default table. It exists to answer one question the fixed weights
  cannot — whether a weight beats leaving the fields neutral when both are fitted — and the answer
  is the same on all three BEIR corpora and the reference corpus: no fitted title weight leaves 1.0.

- **The store keeps a write-ahead journal, so a write survives a crash.**

  `SegmentedTextIndex` wrote the corpus to disk at `Commit` and kept everything written since in
  memory, so a crash cost the whole overlay — every write since the last commit, which on a large
  corpus is a corpus rewrite's worth of time. Writes are now appended to `journal.wal` beside the
  segments and replayed when the store opens.

  Measured on one NVMe host in one session, per 1 KiB entry: an append costs **0.5 µs**, an append with
  a device flush **3.1 ms**, and one flush covering a hundred entries **33 µs**. A commit of 40,000
  documents costs **1.4 s and 188 MB**, and its cost follows the corpus rather than the writes — which
  is why "commit often enough to keep the window small" is not an option that scales, and why the
  default is a grouped flush rather than a commit cadence.

  Three policies: `Grouped` (default — a hundred entries or fifty milliseconds), `PerWrite` (a device
  flush per write), `OnCommit` (never flushes outside a commit, so a process crash loses nothing and a
  power loss loses whatever the kernel had not written back). `FlushJournal()` closes a grouped window
  at a cadence the caller chooses. `JournalOptions.Disabled` restores the previous behaviour.

  What stops a replay lives in the segment, not in a side file: the header carries the last entry the
  segment contains, written into the temporary file before the fsync and published by the same rename,
  so the two cannot disagree. Replaying past it would not be idempotent — re-indexing a document
  tombstones its old ordinal and adds a new one.

  **Opening is a read.** The journal is validated and replayed at open, and the append handle is opened
  by the first write, so a corpus replica on a read-only mount opens and serves and only a write asks
  for write access. `TruncatedJournalBytes` reports what a torn tail cost, and a store opened with
  `JournalOptions.Disabled` refuses to ignore entries it would otherwise leave out of the corpus.

  A record is `[int32 length][uint32 checksum of the length][payload][uint32 checksum of the payload]`.
  The two checksums distinguish the two failures a journal meets. A **torn tail** — the record a crash
  interrupted — cannot present a whole frame, so the open reports it in `TruncatedJournalBytes` and the
  first append cuts the file back to a boundary; appending after the tear would make the next replay
  stop in the same place and lose everything after it. A **damaged** record — a length or a payload that
  does not match its checksum — makes the store refuse to open rather than replay an operation it cannot
  vouch for. The length carries its own checksum because a corrupted length is indistinguishable from an
  interrupted write by framing alone, and reading it as one would silently drop every record after it.
  The torn-tail test walks every byte cut of a four-record journal and asserts, per cut, what replay
  yields, what the open reports, and that the append after it is given the next sequence and is whole.

  The overlay build of 20,000 documents still allocates 395 MB against its 460 MB pin with the journal
  on: the encoder reuses its buffers, so the journal's own share is one serialized copy of each
  document rather than a stream, a writer and two arrays per write.
- **Retrieval metrics and search spans through .NET's own diagnostics APIs.**

  `LexiSharp.Diagnostics.RetrievalDiagnostics` implements `IRetrievalMetrics` over a
  `System.Diagnostics.Metrics.Meter` named `LexiSharp` and exposes an `ActivitySource` named
  `LexiSharp.Search`, built entirely from `System.Diagnostics.DiagnosticSource` — the core package
  references no package for it. Search and stage durations are histograms in seconds; search count,
  page size, stage runs and stage item counts are counters and histograms; index size is two
  gauges. `StartSearch` and `StartStage` open a search span and a child per pipeline stage when a
  listener is attached, and return `null` when none is. Engine and stage tags are documented as
  low-cardinality sets; query text, result ids and document ids are never tags. Exports are the
  host's job: the library ships no exporter, dashboard or SDK reference.

- **The evaluation harness's cross-encoder reranking is resumable.**

  Every scored `(query, document)` pair is appended to `data/rerank-cache/` (or
  `--rerank-cache <dir>`) with one line per pair, flushed to disk every 1,000 pairs, keyed by the
  corpus md5 and the model. An interrupted run restarts at the pair rather than at the first query,
  and the three reranked configurations of one corpus share candidates, so the later two reuse the
  earlier one's passes. The file is append-only — a kill costs the buffered tail and never the
  entries already written — and a truncated last line is skipped with a count rather than
  invalidating the cache.

- **The evaluation harness scores the PostgreSQL backends on the BEIR corpora.**

  `--backend lexical|paradedb --backend-connection <s>` adds a nDCG/MAP/MRR/recall row measured
  through a real SQL engine, over the same corpus, test queries and qrels as the in-memory table
  and through the same metric code at the same depth. The row is printed on its own rather than
  appended to that table: every row there is a different scorer over one shared index, and these
  engines own both their index and their ranking function. The lane builds a table named
  `lexisharp_eval_<dataset>` and drops it afterwards, so it never reads or empties a table an
  application uses.

  ParadeDB's row is Tantivy's BM25, with `--backend-bm25` setting k1/b as index-time tokenizer
  arguments and the title concatenated into the indexed content; the lexical row is `ts_rank_cd`,
  whose `websearch_to_tsquery` matcher ANDs every term; and `--backend vector --backend-ef` reports
  the pgvector ANN's cost in nDCG against the in-memory dense ranking of the same embeddings, one row
  per `ef_search`. ArguAna produces no row: both text engines refuse
  query text their matcher reads as a prefix operator, and 2 of its 1,406 test queries carry one, so
  the run reports the refusal rather than a metric over a different query set. The measured figures
  and what each one is comparable with are in `bench/LexiSharp.Eval/README.md` and
  `docs/evaluation.md`; they are not pinned, because the pinned job runs without a PostgreSQL service
  and a pin there could only ever skip.

- **`LexiSharp.Cli` is a .NET tool, so the library can be tried without writing code.**

  `dotnet tool install -g LexiSharp.Cli` puts `lexisharp` on the path: `search` scans a directory
  and searches it, `segment build|add|remove|commit|search|info` keeps a corpus on disk between
  runs, and `benchmark`, `diff`, `baseline` and `verify` are the evaluation commands over a corpus
  with labelled queries. The package carries the core assembly inside itself rather than depending
  on the `LexiSharp` package, so the install resolves nothing else.

  `baseline` and `verify` are this repository's own regression commands and reach internal
  reproduction switches through `InternalsVisibleTo`; they ship because they live in the same
  binary, and they are tooling rather than a stable API.

  A search does not have to be told where the store is. `lexisharp search --query "…"` reads the
  current directory, and a directory that holds a store — itself, or its `.lexisharp` — is searched
  through the store instead of being scanned as files; `segment build` writes `.lexisharp` when
  `--store` is omitted. Because a store records the analyzer it was built with, `--analyzer` is
  refused against one rather than silently reading a different index.

- **`SegmentedTextIndex`, an index that can be written to and read back from disk.**

  A search server needs to write to a corpus it serves, and it needs that corpus to survive a restart
  without being re-tokenized. `InMemoryTextIndex` mutates a corpus held in memory; a segment is written
  once and read many times. `SegmentedTextIndex` is both: a directory of immutable segments, a live
  overlay the writes land in, and tombstones the deletions leave.

  ```csharp
  var store = new SegmentedTextIndex("./corpus");   // opens, or creates an empty store

  store.Add(new SearchDocument("42", "the article body goes on about indexing"));
  store.Remove("17");                                // a tombstone, not a rewrite
  store.Commit();                                    // overlay + tombstones → one segment on disk
  ```

  The page a query serves is the page `InMemoryTextIndex` serves for the same corpus, bit for bit. Four
  things a caller needs to know, each from a measurement:

  - **A deletion removes a document from results and from `Count`, and touches nothing else.** The corpus
    statistics are the segments' own and stay frozen, because BM25's idf reads `N` and its length
    normalisation reads the average — any statistic a deletion moved would move every score. Measured on
    the same deletions over the same segment, a frozen statistic left 0 of 401 scores unchanged and a
    corrected one moved all 401. A merge rewrites them and the scores move with it.
  - **A tombstone costs 1.18× a head query at 10 ‰ deleted, and less from there.** `ShouldMerge()`
    reports when the count has passed 1 % of the live documents, which is where most of that tax sits. A
    merge of 40,000 documents — 100,000-term vocabulary, 124 tokens each, writing a 108 MB segment —
    costs about 0.9 s and 126 MB allocated, so it is a batch operation.
  - **A write is visible to the very next search**, and an overlay of 1,000 documents reads at 1.02× the
    same documents committed into a segment. What an overlay is not is durable: it is lost on a crash.
    `Commit()` writes one segment atomically, so a crash mid-write leaves the previous segment intact.
  - **Merging returns a new index rather than mutating this one**, because a search in flight reads the
    segments, their bases and the length array, and a write between those reads would fold half the old
    chain and half the new one. Swapping the reference an engine holds is the pattern
    `AtomicEngineReference` publishes.

  The tokenizer must be the one the segments were written with, and mutations are not safe to interleave
  with a search in flight — the same contract `InMemoryTextIndex` documents. A segment stores the whole
  document — id, text, metadata fields, category and text fields — so a document reads back as the
  document that was written, and each term's postings carry their positions, so a phrase or proximity
  query reads them rather than re-tokenizing the document. The positions are the posting block's third
  plane; on a 50,000-document corpus they took the segment from 42.5 MB to 48.7 MB (+14.8%) and a
  two-term phrase query from 392 ms and 265 MB a query to 51 ms and 845 KB. Not in this increment: a
  write-ahead log, so the overlay between writes is not durable.

- **The typed facade can be a store.** `LexiSharpIndex<T>` takes
  `LexiSharpIndexOptions<T>.Directory`, builds a `SegmentedTextIndex` over it, and gains `Commit()`,
  `Merge()`, `ShouldMerge()` and `Dispose()`, so the same typed API persists a corpus without the caller
  touching the store. `Commit`/`Merge` replace the store with a new one and the facade rebuilds the
  pipeline around it, which is what keeps `Engine` and `TextIndex` from serving the store that was
  replaced — a caller that captured either before a commit must read it again, while `Search` reads the
  current pipeline itself. Two combinations a store cannot serve are refused rather than degraded: an
  index-time `TermExpander`, whose expansion writes through an in-memory base index and would never
  reach disk, and a field-weighted scorer, which needs per-field statistics a store does not keep.
  `LexiSharpIndexOptions<T>.Load` maps an id back to the caller's document for a store reopened without
  re-adding it; it defaults to the index's own document when `TDocument` is `SearchDocument`.

- **`lexisharp segment`, a persistent store from the command line.** `build` indexes a corpus into a
  `SegmentedTextIndex` and commits it, `add` and `remove` change it and commit, `commit` compacts it,
  `search` ranks it and `info` reports its counts — each subcommand in its own process, because a
  store's overlay is not durable until a commit. The analysis is recorded in `store.json` beside the
  segments and every subcommand reads the recorded one: a store's dictionary holds normalized terms, so
  a search with a different tokenizer would read a different index without saying so, and `build` is the
  only subcommand that chooses the analyzer.

- **`SegmentSourceMode`, how a store opens the segments already in its directory.**

  `Array` (the default) reads each segment into memory. `Mapped` maps it. Both were measured on the same
  corpus and host, with the two variants alternated inside one loop:

  | | `Array` (default) | `Mapped` |
  |---|---|---|
  | opening, 40 k / 200 k documents | 6425 / 49307 us | 6644 / 46991 us |
  | search | 1.00x | 1.10-1.14x |
  | heap per open, 40 k / 200 k | 15.3 / 75.9 MB | 3.2 / 15.9 MB |

  Opening is at parity, which corrects an earlier figure in the plan that had a mapped source opening
  2-3x slower - that was taken on a loaded host and does not reproduce. What mapping saves is the
  segment's own bytes, about 300 a document, growing with segment size; what it costs is a constant
  ~1.11x on every query and a lifetime, because a mapped store holds a view over a file and must be
  disposed. `SegmentedTextIndex` becomes `IDisposable` for exactly that reason, and an `Array` store has
  nothing to release.

  The default is `Array`, and it is a convention rather than a fitted optimum: the saving only becomes
  the deciding factor when a segment is large enough that its copy into memory stops the store fitting,
  and which size that is depends on the machine and is not measured here. A store's mode survives a
  commit, and a mapped store serves the same page bit for bit as an array store - asserted, because
  that is the only thing that makes a second opening mode honest.

- **`ISpanTokenizer.TokenizeNormalized` and `NormalizedTerm` — tokenize without building a term that
  is already there.**

  A term the source already holds in its normalized form — lowercase ASCII, under an analysis that
  does not fold, stem, filter or trim — needs no string, and a caller that only looks terms up in a
  vocabulary can resolve it as a slice of the text. `TokenizeNormalized` fills a buffer of
  `NormalizedTerm`s with those slices, materializing a string only for the terms folding or a
  stemmer replaced, and returns `-1` when the analysis cannot serve the call at all, which is the
  caller's signal to take the string path. The default implementation returns `-1`, so a tokenizer
  that has not been written for it is unaffected.

- **`ITokenizer.TokenizeInto` — tokenize into a list the caller owns.**

  `Tokenize` returns a list the tokenizer sized, and it sizes it for a document. A caller that
  tokenizes a query per request can hand in its own list instead, and the search engine does. The
  default implementation forwards to `Tokenize(ReadOnlySpan<char>)` and adds what it returns, so an
  existing tokenizer keeps working unchanged; `Tokenizer` overrides it and fills the list in place.

- **A learned query → document channel, and a fitted confidence with an abstention threshold.**

  `QueryFeedbackHistory` records which document each query resolved to. `FeedbackAwareTextSearchEngine`
  consults it on every search and adds the association's strength to the primary score, bounded by
  `maxBoost`. The bonus is applied after the inner engine has ranked, so it promotes among what the
  base ranking returned and never introduces a document it rejected — it composes with a boosted or
  hybrid engine instead of replacing one. `GetFuzzyAssociations` reaches a differently-worded query
  through term overlap; `Snapshot`/`Restore` persist the history with its multiplicities.

  `CalibratedScoreConfidence` fits a score → probability mapping on labelled `(score, isCorrect)`
  pairs, by isotonic regression (PAVA) or Platt scaling, and derives the abstention threshold from
  Youden's J over those pairs. Untrained it returns `0.5` and never abstains. This is the fitted
  counterpart to `ScoreConfidence`, which remains the unfitted, scale-invariant gauge and is
  unchanged.

  No retrieval figure is claimed for either: both are new signals whose value depends on the
  corpus and on the history fed to them, and are to be measured by the caller on their data. See
  `docs/ranking.md` and `docs/observability.md`.

- **A boost that can see the search it is adjusting, and decline.**

  `BoostedTextSearchEngine<TPayload>` takes a boost that receives a `BoostContext<TPayload>`:
  the query as issued, the inner engine's ranking **before** any boost, each candidate's
  `WinnerMargin` confidence, and the caller's payload. That is what lets a boost be conditional on
  the base ranking being uncertain — `context.TopConfidence` — which a per-candidate boost cannot
  be, since it is never shown the ranking. The context is built once per search and shared by
  every candidate, so a whole-ranking check is evaluated once per query.

  It implements `IContextualSearchEngine<TPayload>`, an optional capability alongside
  `IFacetedSearchEngine` and `IDetailedSearchEngine`. The payload type is the interface's type
  parameter, not `object`: a `BoostedTextSearchEngine<UserContext>` answers to
  `IContextualSearchEngine<UserContext>` and to nothing else, so a mismatched payload does not
  compile. It is **not** a `SearchOptions` property — that record has value equality and a
  serializable shape, and a caller-defined value among its properties would put both at the mercy
  of that type's `Equals`.

  `TPayload` is constrained to a reference type, so the payload-less overload passes a genuine
  `null` rather than a value type's zero value, and a boost can test `Payload is null` without
  having to handle both. The cost is that "no payload" and "a payload that is null" are the same
  value to the boost; a caller where that distinction matters passes a payload that is never null.

  The plain `BoostedTextSearchEngine` — candidate-only, unchanged — is now a forwarder over the
  generic one, so there is one ranking implementation. `BoostContext<TPayload>` derives its
  confidences lazily, so that forwarder does not pay for a walk it cannot expose: on a
  500-document corpus at `maxCandidates: 50` it allocates 8928 B/search against the 8880 B it
  allocated before this type existed, and a contextual boost reading `TopConfidence` allocates
  9776 B.

  `requirePayload` (default `false`) makes the payload-less overload throw instead of running. A
  boost built on the payload — a per-user correction — silently ceasing to apply is a bug nobody
  reports, because the results still look plausible; the flag names it at the call site that
  dropped it. It throws after the empty-request check and before the inner engine runs, so an
  impossible request still returns an empty page and a misrouted call costs nothing. A boost that
  reads only the ranking leaves the flag off and keeps working through `ITextSearchEngine`.

  `BoostContext<TPayload>.PayloadSupplied` separates "no payload was offered" from "a null
  payload was offered", which `Payload` alone cannot. `requirePayload` rejects only the former.

  `FeedbackAwareTextSearchEngine<TPayload>` applies the same pattern to the learned channel: one
  engine serves many histories, the caller picks per search from the payload. A history shared
  across users is evidence about none of them in particular — serving someone the choices of
  strangers promotes documents they did not shape. It implements `IContextualSearchEngine<TPayload>`
  with `requirePayload` for the same reason, and `Learn` returns whether the choice was recorded,
  so a payload with no history reports that instead of silently discarding it. The
  non-generic `FeedbackAwareTextSearchEngine` — one history for every search — is unchanged in
  behaviour and now forwards to it.

- **`NaiveBayesClassifier` can decline to answer on text it has never seen.**

  A prediction was always available rather than earned: `Predict` returns a distribution whether or
  not the input says anything about it, so text sharing no token with the training vocabulary was
  still classified. Under Laplace smoothing an unseen token contributes
  `log(alpha / (N_c + alpha*V))` to class `c`, which favours the class with the *least* training
  text — so a paragraph of out-of-vocabulary words read as evidence for whichever class was trained
  on the least, and the confidence rose with the amount of text the model could not interpret.
  Measured on a 7/3 document split: French prose with no shared token returned the minority class
  at `0.97`, nonsense at `0.88`, and input with no tokens at all the class prior at `0.70`.

  `NaiveBayesOptions.AbstainWithoutVocabularyOverlap` returns no results instead. **Off by
  default**, so no existing caller's numbers move; it declines to report those figures rather than
  correcting them, and `SkipOutOfVocabularyTokens` remains the separate knob that stops unseen
  tokens contributing evidence — which does not abstain either, since an input with nothing left to
  contribute still falls through to the prior.

  `HasAnyVocabularyOverlap(string)` and its `WeightedToken` overload report the condition directly,
  for a caller whose fallback is not "nothing" or who wants to decide before paying for a
  prediction. It tokenizes with the model's own tokenizer so it agrees with `Predict`; text that
  tokenizes to nothing reports no overlap; reinforced terms count as vocabulary even though the
  corpus never carried them, because `Reinforce` writes to a ledger where such a term still
  contributes at full weight — abstaining on it would discard feedback the user gave explicitly.
  An untrained model reports no overlap for anything.

- **`VectorSimilarity` can centre embeddings, so a caller does not reimplement it.**

  `Mean` (over `ReadOnlyMemory<float>` or `float[]` rows — both shapes are real and C# covariance
  will not convert between them), `Center`, `Normalize` and `CenterAndNormalize` compute the
  shared offset of a corpus and remove it, then normalize. They exist because the arithmetic was
  previously reachable only through a provider's own channel handling, and a caller wanting it had
  to copy it.

  The span-taking members allocate nothing and may be called in place; `Mean` allocates, being a
  reduction over the corpus, and enumerates its input exactly once. A zero vector normalizes to
  zeros rather than NaN, matching what `CosineSimilarity` already reports for one.

  What these do **not** promise is that centreing improves retrieval anywhere — that depends on
  the embedding model and the corpus, and is not established by arithmetic.

- **A French stemmer and a French stop word list, both in the core and neither with a dependency.**

  `FrenchStemmer` implements the Snowball French algorithm, written from the project's published
  `algorithms/french.sbl` and pinned against its published vocabulary: **every one of 21 653
  reference words stems to its reference output**, word for word. That is the standard
  `PorterStemmer` has been held to since it was written, and it is what makes the name honest —
  a stemmer that cannot be checked against a reference can only claim to be *a* stemmer.

  `StopWords.French` is the 154-word list published alongside that stemmer, verbatim including its
  deliberate omissions: `été`, `son`, `est`, `as` and `avions` stay out because each is a homonym
  of an ordinary content word, and dropping them would remove content from an index in order to
  remove function words. One list rather than a choice of two, because nothing here depends on a
  French list's size the way `StopWords.EnglishFunction` does on the English one's.

  Two properties recorded rather than glossed over:

  It is **not idempotent** — stemming its own output can change it. 1843 of the 21653 reference
  outputs are not fixed points of the algorithm (`abréviations` → `abrévi` → `abrev`), because a
  second pass reaches rules the first pass moved the word into reach of. That is the algorithm's
  behaviour, not this implementation's, and it is why an idempotency test was removed rather than
  green-lit: asserting one would have asserted something false about someone else's algorithm.

  Its **effect on retrieval is not measured**. No French corpus is in the evaluation harness, and
  no nDCG figure is claimed for it. The English stemming numbers in the docs are English
  measurements and say nothing about French.

- **AOT validation for `LexiSharp` and `LexiSharp.Postgres`.**

  Both carry `IsAotCompatible`, so `IL2026`/`IL3050` are build errors here rather than notes in
  a log. `LexiSharp.Postgres` needed `PostgresJsonContext`, a source-generated context for its
  eleven `System.Text.Json` call sites, which went through the reflection serializer. CI
  publishes `tests/LexiSharp.AotSmoke` with `PublishAot` — ILC over the whole closure — and runs
  the binary: index, search, and a document round trip through PostgreSQL.

  Not claimed: `LexiSharp.MessagePack` passes the analyzers and still fails in an AOT binary
  (`MissingMethodException` on `ListFormatter<T>`, reached by reflection at first use), and
  `LexiSharp.AspNetCore` fails them at `MapGet(route, Delegate)`, which the framework annotates
  `RequiresUnreferencedCode`/`RequiresDynamicCode`.

- **`--analyze-disagreement-left` / `--analyze-disagreement-right` in the evaluation harness.**

  Four extra columns in the `--analyze` file measure how far apart two configurations' top-10
  rankings are, per query: the Jaccard distance over the ids they returned (`1 - |shared| / |union|`),
  and the shared, left-only and right-only counts. Two configurations that both returned nothing
  count as agreeing, so the queries nobody can answer do not head a table read as "where the
  expensive stage is needed". With `--analyze-candidate` the harness also prints the
  candidate-against-baseline delta sliced by disagreement band, plus a Spearman correlation between
  distance and `delta_ndcg` with average ranks for ties and no p-value. The flags are off by
  default: a run that does not name a pair writes the columns it always did.

  The distance needs both rankings, so it is measurable only after both retrievers have run — it
  cannot decide whether to pay for a dense encoder. It exists to ask whether a signal available at
  serving time predicts where a fusion or a reranking stage helps, a question the harness can now
  answer per corpus. The per-corpus answer is an experiment, not a claim, and this entry makes none.

- **`IMergeExplainer` and `MergeExplanation`: a weighted merge can state its own arithmetic.**

  `DetailedSearchResult.Contributions` gives the raw score each engine assigned a document, and a
  weighted blend's merged score is `Σ wᵢ·sᵢ/divisorᵢ` — with neither the weight nor the divisor
  anywhere in the result, so the contributions were readable but not checkable. `WeightedScoreResultMerger`
  now implements `IMergeExplainer`, returning the weights and the per-engine divisors (each engine's
  largest finite score) for the same input `Merge` took. `Explain` recomputes rather than remembers:
  a merger is shared across concurrent searches, and a stored "last explanation" would hand one
  search another's numbers under load.

  A traced hybrid search records that explanation as **one `Merge` step per search**, with an empty
  document id and the sources labelled in the per-document steps' order: `weights lexical=1
  dense=1 | max lexical=6.2 dense=0.812 | pools lexical=50 dense=50`. A rank merger implements no
  such contract — it reads order and never multiplies a score — so its trace is unchanged.

  Measured (`HybridTraceBenchmarks`, two engines over 2 000 documents): the untraced path allocates
  the same bytes with and without the explanation (60.1 KB per search), and the traced path pays
  1.4 KB more (71.0 → 72.4 KB) — one step per search against the ten per document already written.
  The timing rows are not quoted: run-to-run drift on the measuring host exceeded the effect.

- **The evaluation harness can fit the tuned rows out of sample.** `--heldout <share>` withholds a
  hash-chosen share of a corpus's validation queries from all four tuners (FNV-1a 64 of the query id
  modulo 1,000,000 — no RNG, no seed, no file-order dependence), scores the tuned rows on the fit set
  in the main table, and prints each row's fit-set nDCG@10 beside its score-set nDCG@10, MAP@10 and
  recall@10, with the fixed BM25 row on the same withheld queries as the reference. Without the flag
  the published in-sample rows keep their numbers and their parameters. The split rule, the commands
  and the measured fit/held-out pairs are in
  [Evaluation](docs/evaluation.md#held-out-measurement---heldout); `--analyze`, `--verify-reference`
  and `--fingerprint` are refused with it, because their output assumes every configuration scores
  every query or stops before scoring starts.
- **Field weights on the PostgreSQL `tsvector` path.**

  `PostgresIndexOptions.FieldWeights` maps a `SearchDocument.TextFields` entry to one of
  PostgreSQL's four weight classes and makes the engines write `tsv` as one
  `setweight(to_tsvector(...), class)` section per field, instead of flattening every field into one
  vector; the lexical engine passes `ts_rank_cd` the matching class-to-value array (`A = 1.0`,
  `B = 0.4`, `C = 0.2`, `D = 0.1`). `DefaultFieldWeight` is the class of the content and of every
  field the map does not name, and an unlisted field stays indexed. Unset or empty, the expression,
  the DDL and the scores are exactly the unweighted ones and `ts_rank_cd` is called without a
  weights array. `PostgresVectorOptions` and `PostgresSparseOptions` carry the same two properties
  because they write the same column: a table served by several engines needs the same value on each
  of them. The harness measures the row with `--backend lexical --backend-field-weights title=A`.

  Measured through `bench/LexiSharp.Eval`'s lexical row (text search configuration `simple`, harness
  defaults, exponential gains, one host, one session, one run per row; the unweighted row reproduced
  to four decimals on a second run): nDCG@10 on NFCorpus reads 0.1864 unweighted, 0.1869 at
  `title=A` and 0.1873 at `title=B`; on SciFact it reads 0.0188 for all three. The weighting is
  nearly inert on both corpora — at most +0.0009 — and SciFact's queries are long enough that
  `websearch_to_tsquery`'s AND gate decides the match set before the ranking does. `ts_rank_cd` has
  no per-field length normalisation, so the classes are a ratio between fields rather than a
  per-field scoring model.

  An existing table needs no DDL change: `tsv` is an ordinary column, so rows written before the
  option was set keep their unweighted vector until they are rewritten. `docs/backends.md` carries
  the `UPDATE` statement that rewrites them for a given map.

### Changed

- **The store path is timed, which is the path a deployment runs.** A new `store` lane writes a corpus
  into `SegmentedTextIndex`, commits it, reopens it three ways and measures the same three queries as
  the cursor lane. At 100,000 documents: building the in-memory index takes **4.5-4.7 s** while opening
  the committed segment takes **24-29 ms** (57.5 MB, about 170× less), the store costs **3.2-6.3×** the
  in-memory index on a tail query and **1.1-1.6×** on a head term, a decoded-postings cache halves the
  tail (6.30 → 3.20 µs) because it is what lets the cursor pass engage at all, and a store search
  allocates **6.6-7.8 KB** against 0.7-1.0 KB in memory because it decodes the page it returns. Mapping
  costs **2.0×** on a 1 µs tail query and **1.14×** on a 1.2 ms head one, so the 1.10-1.14× the
  indexing page records belongs with the query rather than with the mode. Two runs, every p50 within
  5 %; one corpus, `Limit: 10`, journal disabled for the write, and nothing above 100,000 documents.

- **The sparse knobs are settled: the truncation and budget margins add up, and the 8-bit export loses
  on two corpora of three.** NFCorpus encoded at 512 tokens with a 128-term budget reads nDCG@10
  **0.3627**, against 0.3567 at (256, 128), 0.3596 at (256, 256) and 0.3665 at (512, 256): doubling
  the truncation is worth +0.0060 / +0.0069 whichever budget is set, and halving the budget costs
  0.0038 / 0.0029 whichever truncation, so on NFCorpus the two choices are priced independently. On
  ArguAna the quantised export loses **0.0411** nDCG@10 under `--exclude-query-doc` (0.4805 against
  0.5216) and **0.0311** with the query document kept — four to six times the truncation move, and
  against the 0.0106 loss on NFCorpus and the 0.0153 gain on SciFact that two corpora alone made look
  like "no direction". The export is not a cheaper copy of the same ranking, and it is not a free
  trade either: choosing it needs a check per corpus, and the two corpora this harness could score
  when the export arrived would both have said yes.

- **The cursor pass's density crossing scales with the corpus, measured on three real ones.** TREC-COVID
  (171,332 real abstracts) puts the crossing at **df 1,000-2,500** and Quora (522,931 real questions) at
  **df 2,500-4,984**, against 25-250 at 8,674 to 10,000 documents: the interval rises with the ordinal
  space, which is what `CursorDensityDivisor` claims. At Quora's size the cursor pass wins 5.68-5.95× at
  df 50, 2.00-2.04× at df 250, 1.53-1.55× at df 500 and 1.16-1.19× at df 1,002, the two tie at df 2,493,
  and the accumulator wins 1.08-1.15× at df 4,984. The caps of 856 and 2,614 land on and just past those
  ties, so the engine gives up the pass where it stops helping; `CursorDensityDivisor` stays at 200. The
  clear is 9.3-9.6 µs at Quora against 0.10 µs at ArguAna, which is what widens the tail. Two runs each,
  every row within 5 % of its twin. Both real corpora have degenerate lengths — p50 21 and 9 tokens — so
  this is not a claim about typical web text.

- **The cursor lane times both accumulating passes, and its sweep runs over a real corpus.** A
  sweep row used to time only the pass the engine chose, so at a document frequency where the rule
  says "cursor" the row measured the cursor pass and found it fast — the decision testing itself.
  `--both` times the accumulator and the cursor pass on one build, one of each per iteration, and
  prints which pass the rule should have chosen; `--corpus <arguana|nfcorpus|scifact>` runs the same
  sweep over a BEIR corpus instead of the generated one, so the density axis can be read on
  documents whose lengths are not all 50 tokens. Measured three runs each: the crossing is an
  interval, **25 < df < 250**, on the synthetic corpus and on ArguAna's 8,674 real documents alike,
  with a tie at df 50 and the accumulator ahead from df 250 (1.09-1.11× synthetic, 1.13-1.18×
  ArguAna). `RankedTextSearchEngine.CursorDensityDivisor` stays at 200, whose cap of 43-50 sits
  inside that interval, so the constant is not a frequency of the generated corpus.

- **The ASP.NET Core endpoint bounds the page it will build, and answers a refused request with
  `400`.** `limit` is at most 100 and `offset` at most 10 000 (`LexiSharpSearchEndpoint.MaxLimit`,
  `MaxOffset`); a query the engine will not run — more than 32 distinct `term*`/`term~` atoms, or
  syntax the index cannot honor — is a `400` with the reason in `{ "field": "q", "message": ... }`
  rather than a `500`. Both bounds exist because a page is cut from a working window of
  `Offset + Limit` entries, so an unbounded request asked the engine to build the whole corpus'
  window for a page of ten.

- **A query resolves each distinct prefix/fuzzy atom once, and may carry at most
  `RankedTextSearchEngine.MaxExpansionAtoms` (32) of them.** `catt~` written ten times is one
  vocabulary walk instead of ten, and `+catt~`/`-catt~` share it; past 32 distinct atoms the query
  is refused with `ArgumentException` instead of paying one vocabulary walk per atom. `EnableFuzzy`
  rewrites plain terms into atoms, so a long query on a fuzzy index is bounded by the same number.

- **A saved index is read as untrusted input.** Both MessagePack persistence classes use
  `MessagePackSecurity.UntrustedData`: SipHash over the keys materialized from the payload (it
  carries `Dictionary<string, string>` fields read from the file) and a 64 MB ceiling on decompressed
  output, where the framework's "trusted" defaults cap at `int.MaxValue`. The wire format is
  unchanged and payloads saved by earlier builds still load.

- **The CLI prints corpus text for a terminal rather than as a byte stream.** Document text,
  document ids and the query lose their control and format characters before the line is written:
  `ESC` and the C1 introducers, the bidi overrides and the zero-width characters. A corpus is
  input — a transcript, a scraped page — and a terminal is an interpreter, so `ESC[2J` in a
  document reached the screen as a command (clear, retitle, write the clipboard). `segment search
  --json` is unchanged; that file is machine output and the serializer escapes it.

- **The PostgreSQL engines fetch at most 100 000 rows per query.** The window is `Offset + Limit`
  from the request, so an offset in the billions used to reach the database as a `LIMIT` of the same
  size; past the ceiling the page comes back short rather than the table coming back whole.

- **The aligned BM25 rows use the reference's own analyzer.** They read **0.3218** and **0.6789**
  against the published **0.3218** and **0.6789** — equal to the fourth decimal — where the figures
  this file withdraws below were the `english` analyzer's 0.3215 and 0.6788. `--analyzer uax29`
  implements the reference's word segmentation: an apostrophe is kept inside a word, possessives are
  stripped before the stop list, and its index lands within 0.1 % (NFCorpus) and 0.005 % (SciFact) of
  the reference's term count, against 2.8 % and 1.5 % for `english`. The four arithmetic options are
  what close the rest. Both the fingerprints and the scores are pinned, and `--verify-reference`
  replays them; the regression-pin format gained `referenceIndexStatistics`, `scoreRounding`,
  `omitSaturationConstant` and `singlePrecision` so a pin can name the configuration it was measured
  under instead of replaying a different one.

- **A sparse query is scored document-at-a-time on the cursor pass, and no ranking changes.**

  The accumulating scorers (BM25, BM25+, BM25L, TF-IDF) already received each term's postings in one
  pass; they now can receive the whole query as one cursor per term, summing one document at a time
  into the page window. The traversal needs no buffer as long as the ordinal space, so it does not pay
  the corpus-sized `Array.Clear` that measured 9.1–9.6 µs of a 13–21 µs tail query at 500,000
  documents. It is taken when the index can lend its postings as arrays **and** the query reaches at
  most `corpus / 200` documents — the density at which the crossing was measured, not a guess.
  `InMemoryTextIndex` always lends; a `SegmentedTextIndex` lends when it was opened with
  `decodedCacheEntries`, and every other index, and every denser query, keeps the accumulator
  unchanged.

  **No ranking change.** The cursor pass sums a document's terms in the same query order, with the
  same write-on-first-touch and adds after it, as the accumulator's fold; `QueryPlanParityTests` and
  the golden master are unchanged, and `CursorPassParityTests` compares the two passes on ids and
  score bits through the public surface for every accumulating scorer, with filters, exclusions and
  facets. The golden master is **132 unchanged, 0 changed**, and the full suite is **2,093 passed,
  0 failed, 114 skipped**. The measured latency and allocation are on
  [the benchmarks page](docs/benchmarks.md#cursor-lane-cursor-a-tail-querys-p50-p99-and-allocation).

- **A `name:` prefix that names a real field is a scope; every other colon is unchanged.**

  With `SearchOptions.ParseQuerySyntax` at its default `true`, a corpus whose index has a `title`
  field and a query `title:term` now means "`term` in the title" rather than the two tokens
  `title` and `term`; `title:"a phrase"` likewise. The prefix is a field **only when the name is a
  field of the index**, or a name the caller declared through the new
  `SearchOptions.KnownFields`. `http://x`, `12:30` and `key:value` therefore tokenize exactly as
  they did on any corpus without fields by those names — a prefix is never inferred from
  "a word followed by a colon". A name in `KnownFields` that the index does not have raises
  `NotSupportedException` instead of quietly returning no results.

  The SQL backends keep their phrase-only declaration and refuse a scoped query when the caller
  sets `KnownFields`; without that set the text reaches the backend's own grammar, since a backend
  with no field model cannot tell a scope from a colon in prose. `ParseQuerySyntax: false` returns
  the colon to the tokenizer, exactly as it does for `"` and a leading `-`.

  An earlier `title:term` query is only affected on a corpus that has a `title` field — the case
  where the new reading is the intended one; elsewhere the query is unchanged.

- **A store journals by default, and the store a commit replaces refuses writes.**
  `SegmentedTextIndex(directory)` now opens `journal.wal` beside its segments and replays it — creating
  the file on the first write. Pass `journal: JournalOptions.Disabled` for the previous behaviour. A
  directory holds one journal and one writer, so `Commit` and `Merge` hand the journal to the store
  they return and the previous one throws `InvalidOperationException` on its next write instead of
  handing out a sequence the new store would also take. Write through the store those methods return —
  which is what their remarks already said a caller should do.

- **The segment format is version 5.** The header gained an eight-byte field: the last write-ahead
  journal entry the segment contains, zero for a segment written without a journal. It lives in the
  segment rather than in a side file because it has to be atomic with the bytes it describes — the
  rename publishes both at once — and because a re-applied journal entry is not harmless: writing an
  id that is already present tombstones its old ordinal and adds a new one, so a replay has to be
  able to stop rather than repeat. A store written by an earlier build cannot be opened by this one;
  the reader refuses a version it does not read rather than guessing.

- **Query-time routing is measured, and the library routes nothing by default.**
  Fusing a dense lane with the lexical one gains where the lexical one fails — **+0.116** nDCG@10 on
  average over the 60 SciFact queries where BM25 scores zero, **+0.025** over 104 on NFCorpus, 39
  queries improved and none made worse across the 164 — so a router that runs the encoder only where
  it helps is the obvious next step. Three candidate signals were measured against it and none
  separates enough: the idf-coverage rule is fitted on the judgments and the two corpora
  do not place its threshold alike; an out-of-vocabulary trigger keeps 72 % of the gain for about
  0.2 ms a query; and the top-10 disagreement between the two lanes has a rank correlation of 0.006
  and −0.077 with the fusion gain and 0.075 with the rerank gain. The disagreement is also not a
  pre-retrieval signal — it needs both rankings — and its distribution saturates, so a threshold cuts
  the corpus rather than the hard cases. `HybridTextSearchEngine` queries every lane and both routers
  take a caller-supplied decision; the measurements are in
  [pipelines](docs/pipelines.md#whether-to-route-measured).
- **Every parameter tuner takes an optional `SearchOptions` template.**

  `Bm25ParameterTuner`, `Bm25FParameterTuner`, `Bm25PlusParameterTuner` and
  `Bm25LParameterTuner` accept `SearchOptions? searchOptions = null` on the constructor. When given,
  every candidate search starts from that instance and replaces only `Limit` (the tuning depth) and
  `ExcludedDocumentIds` (the validation query's own); everything else — above all
  `ParseQuerySyntax` — is the caller's. `null` is the library default, which is the run every tuner
  performed before the parameter existed.

  The case it closes is a tuner and a reported table reading the same validation query differently.
  With the default, `"a phrase"` is positional adjacency; a run reporting with syntax off reads the
  quotation marks as text. On ArguAna, where 138 of the 1,406 queries carry a straight quote, that is
  a different parameter choice from the one the table reports, and no query on NFCorpus or SciFact
  carries syntax, so those tuned rows do not depend on it. The BEIR harness passes its own options
  only under `--tune-search-options`, off by default; the tuned rows already published keep the
  parameters they were fitted with.

- **`ITextSearchEngine.Search` takes a `CancellationToken`, and the engines consult it where they can.**

  The signature is `Search(string query, SearchOptions? options = null, CancellationToken
  cancellationToken = default)`. Source-compatible for callers, because the parameter has a default;
  breaking for anyone implementing `ITextSearchEngine`, which is what puts it here.

  Every hop forwards it: the string overloads to the span and async overloads, each decorator to the
  engine it wraps, the benchmarks to the engines they measure. The ranked engine consults it on entry
  and then every 1 024 candidates on the two per-document paths and once per entry on the accumulation
  path. The PostgreSQL dense and sparse engines pass it to `OpenConnectionAsync`,
  `ExecuteReaderAsync` and the embedding call. A cancelled token throws `OperationCanceledException`
  instead of returning a result; `SearchCancellationTests` pins that, and the forwarding through a
  decorator.

  The three synchronous SQL engines reach the server through `NpgsqlCommand.Cancel`, registered on the
  token for the duration of the reader, because Npgsql's blocking API takes no token: a token
  cancelled before the call is refused on entry, and one cancelled during it fires the command's
  cancel on the cancelling thread, which is the thread Npgsql expects. `Cancel` on a command that is
  not executing is a no-op — measured against `pgvector/pgvector:pg16`: no exception, and the command
  still runs afterwards.

  Not claimed either: promptness on a large corpus. The 1 024-candidate interval bounds how long a
  pass can outlive a cancellation, and that is a property of the checkpoint rather than a figure.

- **A filtered query under a tie-break other than `DocumentId` is served by the accumulation pass.**

  The guard that sent such a request to the per-document loop existed because the two paths ordered
  tied documents differently, and the ordinal tie-break ended that. `AccumulateFilteredQueries:
  false` is now the only thing that asks for the loop.

  Measured on the three indexed BEIR corpora — test split of each, literal queries, a filter that
  rejects nothing, `Limit: 10`, three rounds of every query with the configurations interleaved inside
  one loop, one host, one session. Per search, p50 then mean:

  | corpus | loop | pass | gain, on the mean |
  |---|---|---|---|
  | arguana, 1,406 queries | 134,793 / 150,523 µs | 1,058 / 1,369 µs | **110x** |
  | scifact, 300 | 3,985 / 4,095 µs | 141 / 139 µs | **29x** |
  | nfcorpus, 323 | 133 / 621 µs | 8.7 / 32 µs | **19x** |

  The tie-break costs the pass nothing: the same query under `DocumentId` and under `InsertionOrder`
  measured 0.844-0.978x of each other, which is the host's drift rather than a difference. The page is
  the same either way on the raw score bits — measured over 1,023 queries across the three corpora in
  that session, and the equivalence is pinned in `InsertionOrderTieBreakTests` on a fixture whose
  documents tie exactly, with a budget that fails if the loop is ever served again.

  The regime where the pass loses is unchanged and still stated in the option's remarks: a filter
  that discards almost everything leaves the pass paying for postings it will not return, and on the
  same three corpora the loop wins there by 1.2-2.5x. That caller sets the option `false`.

- **`DocumentHierarchy.TryGetParent` and `SegmentOverlay.TryGetPostings` declare the out argument they can hand back as null.**

  Both declared their out as non-nullable and silenced the difference with a `!` — `parentId!`,
  `postings!` — so a caller who ignored the return value was told by the compiler that it was usable.
  Both bodies are a dictionary lookup, and a lookup that returns false leaves the out at its default,
  which neither method reassigned. Both now declare the out as nullable and carry the postcondition
  the code establishes, so the guarantee belongs to the signature: a caller who checks the return
  reads a non-null value with no `!` of its own, and a caller who does not check is told the value
  may be null. Source-compatible for every caller that checks the return; a caller that does not now
  gets the warning the declaration was hiding. The runtime behaviour is unchanged — both returned
  false with a null out before this.

- **A segment is measured before it is written, assembled into the array it returns, and planned once.**

  The writer walked the corpus twice: once to assemble the body into a growing buffer and once to copy
  it out into the array a caller receives, because the forty-byte header is only known after the body.
  The plan computes the segment's exact length, its dictionary's order and each term's postings size
  without writing a byte — every region's size comes from the same primitive that sizes the span it is
  written into — the array is allocated at that size, and the build assembles the body into it at
  offset 40 and patches the header in place. One allocation, no copy, and no walk repeated.

  Measured on a 100,000-document corpus whose segment is 267 MB, with the commit attributed per part in
  one run:

  | part of a commit | before | after |
  |---|---|---|
  | the write, no disk write and no reopen | **1,203 MB** | **284 MB** (267 of it the segment itself) |
  | the reopen (`_ids` and `_ordinals`) | 275 MB | 275 MB |
  | the flush source's constructor | 5 MB | 5 MB |
  | **the commit, end to end** | **1,487 MB** | **567 MB** — 2.6× less |

  A measure is a second walk, and the version that walked without sharing what it measured paid for it:
  resolving every term to size its postings measured 425 ms on this corpus, and that version's commit
  took **2,754 ms of processor time against the 2,481 ms of the writer this replaces — 11 % more.** The
  plan is what removed both the walk and its cost, and the figures below are the result.

  Allocation is the exact figure and it does not move between runs: **567 MB in every run, spread
  zero** — 284 MB for the write (267 of it the segment itself), 275 MB for the reopen, 5 MB for the
  flush source's constructor and 3 MB the parts do not account for.

  Time does move, and the reason is inside the operation rather than on the host. Ten runs of each
  writer, one corpus, one process, order alternating, both writers producing identical bytes:

  | | allocated | min | **median** | mean | max | spread |
  |---|---|---|---|---|---|---|
  | the writer before the plan | 278 MB | 2,140 ms | **2,257 ms** | 2,261 ms | 2,423 ms | 13 % |
  | the planned writer | 279 MB | 1,477 ms | **1,589 ms** | 1,587 ms | 1,696 ms | 14 % |

  **The same heap is collected in both paths, so the collection profile is not the gain.** Each write
  takes a gen-2 collection in five of ten runs, and that collection costs about 210 ms whichever path
  it lands in — it is the size of the write rather than its code. What the plan removes is 670 ms of
  median processor time that is there whether or not a collection lands: the second walk of every
  term's postings. A minimum would be a lower bound; the median is the figure a caller plans a batch
  from.

  The commit, measured the same way over eight runs with a fresh store each time: **567 MB with no
  spread, and 1,787 ms of median processor time** (1,708 min, 1,776 mean, 1,826 max, 7 % spread),
  against 1,487 MB and 2,481 ms for the writer this replaced.

  The plan and the build must agree exactly, and disagreeing could never have been silent: the
  destination is a span the size of the plan, so a body that overruns it is stopped by the span's own
  bounds check and a body that falls short is caught by the writer's own comparison. A postings region
  whose bytes differ from its planned size is caught by the same comparison, term by term. The suite
  asserts the agreement over 120 generated corpora — every UTF-8 byte width, dictionary shapes, and
  postings whose planes widen past a byte — and over two writes with a mutation between them, which is
  what pins the plan to the call that built it.

- **A segment index can hold a bounded cache of decoded postings for the terms it is asked for.**

  The compact form's per-entry decode is the whole gap between it and the in-memory index when a term
  is queried repeatedly. The cache fills on demand and keeps a term's flat `(ordinal, frequency)` arrays
  until an entry budget evicts it least-recently-used: a repeat look-up walks the same flat arrays in
  the same ascending order as the block walk, so the page a warm cache serves is the plain page bit for
  bit. It is opt-in through the index's internal constructor; the public story (who owns the budget,
  per-segment or shared) is a design decision still open.

  Measured on the same corpus, query and host: at 40k documents, the head query went from 965 to 636 µs
  and the mid-tail one from 621 to 450 µs (−30 % and −27 %), with the workload's terms holding about
  0.6 MB of arrays and a cold fill around one millisecond. At 1M documents the cache converged the
  compact segment to the in-memory index's speed from a 15 MB array set against a 7.4 GB index — but
  that run itself exceeded the host's memory (4 GB of swap), so those figures are indicative, not
  clean. Rare queries gain nothing (their decode is a microsecond); the cache is a bet a workload
  repeats its terms.

- **The segment's postings move from varint entries to byte-aligned planes.**

  Each block now packs its ordinal deltas and its frequencies in two planes at 8 or 16 bits per entry,
  the width chosen per block and announced by a seventh header varint; a plane widens only when one of
  its values exceeds 255. Decoding an entry is two aligned loads instead of two varint walks.
  `SegmentWriter.Version` bumps 1 → 2, and a reader refuses the old format rather than guessing.

  Measured on the same corpus, query and host as the previous figures: the decode of two head terms
  went from 844 to 270 µs (about 3.1×), the memory-mapped segment search from 1 457 to about 900 µs,
  and the in-memory segment search from about 1 370 to about 915 µs — a mapped head query is now about
  1.5× the in-memory index instead of 3×. The trade is stated with the figure: this corpus's postings
  are 8.0 % larger than the varint layout would have been, and 28 % smaller than the flat pair. Every
  test in the suite re-encodes and re-decodes, so the planes are round-tripped rather than pinned;
  a dedicated round-trip forces frequencies and deltas above 255, which the synthetic lists (capped at
  a frequency of 6) never did.

- **A source-backed posting reader feeds several blocks from one fetch.**

  The reader over a source that cannot be viewed (a memory-mapped segment) fetched a 2 KB window at
  every block boundary, so a head-term walk of 313 blocks paid 313 reads. It now fetches a window and
  refetches only when a block could straddle its end, and the index's scratch grew to 8 KB so a window
  holds more. Measured on the same corpus, query and host, the mapped fetch cost went from 359 to
  58 µs and the mapped head search from 1 777 to 1 457 µs; every search still returns bit-identical
  pages. The uncompressed decode is untouched, so the mapped gap to the in-memory index is now
  dominated by the varint format, not by the mapping.

- **The engine keeps its page by ordinal, and resolves a document only where one is needed.**

  The accumulation pass resolved every candidate document to offer it to the page window. For an
  in-memory index that resolution is a list index, and for a segment index it is a decode of the
  document's stored text — a per-candidate difference of 68× that a ten-thousand-candidate finish pass
  paid ten thousand times. Measured on the same corpus and query, a segment search went from **20× to
  about 3×** the in-memory index's time, and an in-memory segment from 10× to about 2.5×.

  The window now holds score and ordinal, resolves documents for the filters, exclusions and facet
  counter only when they are in play, reads identifiers only on an exact tie, and materializes the
  page at the end. Paths that already hold a document hand it to the window directly, in a side slot
  that exists only when the caller resolves — neither path pays for the other. A search now allocates
  about **16 bytes more**, the one per-query cost of the new page cut, and its attribution stops there.

  An index that offers the candidate path must also map its documents back to ordinals (`OrdinalOf`
  on the accumulating capability); the four in-repository indexes do, the two decorators by
  delegation. Full suite green, golden master unchanged.

- **An engine searches an index it cannot write to, and refuses a write instead of assuming one.**

  `RankedTextSearchEngine` took `ITextIndex` — the write-capable interface — so a corpus that cannot be
  written to had to implement `Add`/`Remove`/`Clear` to satisfy a constructor that never writes during a
  search, and could only refuse them at the call. It now holds `IReadOnlyTextIndex`, which is all a
  search reads, and asks for the write capability when one of its four mutating methods is called:

  ```
  RankedTextSearchEngine holds a read-only index (SegmentTextIndex):
  Index, Add, Remove and Clear need an index that accepts writes (ITextIndex).
  ```

  `RetrievalTelemetry.IndexChanged` narrows the same way — reporting an index's size is a read — and the
  type's published summary now says what it holds.

  **This is a binary-breaking change to a public constructor, and source-compatible**: an `ITextIndex`
  *is* an `IReadOnlyTextIndex`, so every existing call site compiles unchanged. It is the piece an
  immutable corpus needs — read from a segment, or from anywhere else nothing writes — to be searched
  without a type that lies about what it accepts. `ReadOnlyIndexTests` pins both halves: an engine over
  a read-only view returns the same page as one over the same index directly, and each mutation throws
  a message naming what is missing.

- **`SearchResult` is a value type, and a page of results costs a quarter less.**

  A page is read once and thrown away, and an object per row paid a header and a reference the answer
  never needed. As a `readonly record struct` a row is 24 bytes inline instead of a reference to a
  40-byte object: a page of ten allocates **896 → 656 B** per search, a page of one **320 → 296 B**,
  a page of a hundred **6,656 → 4,256 B** — 24 bytes a row, measured.

  **This changes the public shape of `SearchResult`.** A caller that treated it as a reference has to
  say something else: `FirstOrDefault` returns `default` rather than null, so an absent result is the
  value nobody produced — a null `DocumentId`, which is what the two callers in this repository that
  relied on the null now test (the demo's lane lookup and the AOT smoke test). `default(SearchResult)`
  is a value with no score, and a collection of results is a collection of values.

  Measured end to end, the same harness compiled against the two builds and alternated in one session
  (10,000-document corpus, two-term query, 20,000 searches a build): allocation **1,392 → 656 B** per
  search, and **no Gen0 collection at all** where the reference page had one. The latency of this
  change on its own is not resolvable in that harness — 149-152 µs against the 152-158 µs the span
  pass alone measured, overlapping distributions.

- **A plain query is scored without ever turning its terms into strings.**

  Every lookup a search made about a term — its document frequency, its posting list, its weight —
  went through the `string` the tokenizer had built for it, and for a term that is its own
  normalized form that string was a copy of characters the query already held.

  Three pieces, all of them internal to the library, so the public surface only gains
  `TokenizeNormalized` and `NormalizedTerm`:

  `ISpanAccumulatingIndex` resolves a slice to the same posting list and the same length array
  `IAccumulatingIndex.Accumulate` folds, and folds it with a weight that names no term;
  `ISpanAccumulatingQueryPlan` is BM25's plan for that shape — idf by span, the same arithmetic in
  the same order as the string plan; and the engine asks for the capability before it asks the
  scorer, so a decorator, a scorer without the plan, a phrase, an operator, a configured synonym, a
  query too rare to amortize the accumulation buffer and an analysis that materializes all keep the
  string path, which is unchanged.

  Measured on the 10,000-document corpus, a two-term query at `Limit: 10`: **1,168 → 896 B per
  search**, a page of one **592 → 320 B**, and a page of a hundred **6,929 → 6,656 B**. The fixed
  cost of a query falls to **256 B**, which makes the returned page 640 of those 896 — the API's
  shape rather than the engine's work.

  It is not only the allocation. The same harness compiled against the two builds and alternated in
  one session — single-threaded, 10,000-document corpus, two-term query, 20,000 searches a build —
  gives mean **208 → 155 µs** and p99 **375 → 235 µs**, while a phrase query, which does not take
  this path, stayed flat at 1,892-2,071 µs both ways. No collection count moved over 20,000
  searches in either build: what the win is made of is the work and the cache traffic avoided, not
  the pressure relieved. The string path wrote two new objects per search and read them back to hash
  them; the span path reads characters the caller already has.

  The golden master is unchanged — 132 rankings, no tie reordering — and so is every score bit the
  parity tests compare.

- **A search allocates 224 bytes less, and each returned row 8 less.**

  Four allocations a search was paying, none of them the answer.

  The tokenizer's `List<string>` is sized for a document — 184 bytes, sixteen terms — and a query
  rarely carries more than a handful. The engine now tokenizes into its own list, sized for a
  query: 120 bytes.

  A plain query — no quote, no prefix or fuzzy operator — built a `ParsedQuery` record (48 bytes)
  to say that it had no phrases and no expansions. `QueryParser.IsPlain` exposes the predicate
  `Parse` already used, so the engine skips the record when there is nothing in it.

  The BM25 plan copied the query terms into a `string[]` (40 bytes) that lived exactly as long as
  the list it copied them from, because both live exactly as long as the search. It holds the list
  instead.

  `TopRankedWindow` carried the arrival ordinal — the third thing a candidate has — under
  `TieBreak.DocumentId`, which never reads it: 8 bytes a retained row, allocated for an option
  that did not ask for them.

  Measured on the 10,000-document corpus, a two-term query at `Limit: 10`: **1392 → 1168 B per
  search**; a query matching nothing **1048 → 824 B**; a page of one **744 → 592 B**. Neither the
  page nor the scoring changed, and the golden master is unchanged — 132 rankings, no tie
  reordering.

- **`VectorSimilarity.Mean` runs on SIMD instead of one float at a time.**

  The class has always claimed `Vector<T>` kernels; `Mean` — added for centreing — was plain
  scalar, which contradicted the claim it sat under. Each SIMD slice now adds to its own slice of
  the running total. Measured on 100 000 × 384: **28.6 ms → 9.8 ms, 2.92×**, and the two
  implementations agree to 6e-8.

  `Mean` is where vectorizing earns its keep: it walks a whole corpus. `Center`, `Normalize`
  and `CenterAndNormalize` each touch one vector, once per query, and stay scalar — the register
  setup would cost more than the 384 floats it processes.

- **`CalibratedScoreConfidence.Fit` no longer costs O(n²) of its labelled pairs.**

  The Youden search recomputed a suffix sum per candidate threshold. Measured: **0.7 ms at 1 000
  pairs, 52.4 ms at 10 000** — the ~75× that an O(n²) pass shows at 10× the input, which puts
  100 000 pairs at seconds. It is now one downward walk carrying a running suffix, alongside the
  `O(n log n)` sort `Fit` already did: **1.69 ms at 10 000 (31×) and 18.2 ms at 100 000**, 10.8×
  for 10× the input. A test pins the *shape* rather than the wall clock, because a CI machine's
  speed is not this repository's to claim.

- **The decorators' page sort allocates ~1600 B less, and honours `SearchOptions.TieBreak`.**

  `OrderByDescending().ThenBy().Skip().Take().ToList()` became `ResultOrdering`, which sorts
  indices rather than records and rents the index array from `ArrayPool`. On a decorator holding
  fifty candidates and returning a page of ten: **9032 → 7296 B per search**. Pooling it was
  measured rather than assumed — best of seven interleaved rounds, 1184 ns against 1512 ns for
  `new int[total]`, because the cost of that allocation is not the bump pointer but the ~20 MB a
  round leaves Gen0 to collect. The **page itself is deliberately allocated and never pooled**: it
  escapes to the caller, and returning memory the caller still holds to a process-wide pool lets
  another search rewrite it.

  Neither decorator observed `SearchOptions.TieBreak` before — both hardcoded a document-id
  ordering. `InsertionOrder` now means the position the inner engine produced the candidate in,
  which is what the option documents.

- **The learned channel's lookup cost 77% less per search.**

  `FeedbackAwareTextSearchEngine` with a history of 200 recorded queries went **16 056 → 3664 B
  per search**, against an undecorated engine's 1504 B. Three things, in order of what each was
  worth:

  `association.DocumentCounts.Values.Max()` ran once per recorded query. The LINQ overload
  reached the struct enumerator through `IEnumerable<int>` and boxed it — ~40-54 B each, **200
  times per search ≈ 8000 B**. It is now a loop over the dictionary's own enumerator. Found by
  scaling the history: 752 B at one association, 8712 at two hundred, and the same 8712 whether
  it returned one document or forty — the growth was per association, which named the line.

  The page sort above, for the rest of the gap.

  The dictionary of associations was sized by filling it until it learned its own size, at
  1, 2, 4, 8, 16, 32, 64 — ~4400 B per search to hold forty entries. It is now told its size,
  and the engine passes the ids of *its page*: an association carrying four hundred documents of
  which ten will ever be consulted is four hundred inserts nobody reads.

- **`QueryFeedbackHistory` computes a recorded query's terms once, when it is recorded.**

  `GetFuzzyAssociations` walks every query the history holds, and it was tokenizing each of them
  on every search, so each search cost one tokenization per query ever recorded. The tokenizer
  belongs to the history and cannot change, so the terms are computed at construction and cannot
  go stale. Measured over a 2 000-query history: 3454 µs → 1283 µs per query, a 2.7× reduction,
  and the gap widens with the size of the history.

  `GetFuzzyAssociationScores` returns the same associations keyed by document id, which is the
  form a decorator applying them to a page needs; `GetFuzzyAssociations` is that dictionary
  projected and sorted, unchanged.

- **`ScoreBoost.None()`: the way to say "leave this candidate alone".**

  `default(ScoreBoost)` does not mean that. The optional constructor parameters give
  `new ScoreBoost()` a factor of 1, but `default` bypasses the constructor and is all zeroes, so
  its factor is 0 — which is the *exclude* case. A boost function returning `default` drops every
  document it is asked about, which is the opposite of what the expression reads as. `None` is the
  explicit value; this is called out on the type because the two read alike and mean opposites.

  Not a behaviour change for any existing caller — nothing in the repository returned
  `default(ScoreBoost)` from a boost, and a caller who did was excluding its documents already.

### Fixed

- **Every SQL engine breaks a tie by document id, ordinally.** The text, sparse and vector engines
  ordered on the score (or the distance) alone, so the page among exactly equal scores was whatever
  the executor produced. Measured on one server and four documents inserted in reverse id order: a
  `Seq Scan` returns the heap order (`d4,d3,d2,d1`), an `Index Scan` over the HNSW graph returns
  `d1,d2,d3,d4`, and nothing in the statement names either — the same query can page differently
  after a plan change. The in-memory engines break ties on `string.CompareOrdinal` under the default
  `TieBreak.DocumentId`, and the statements now append `id COLLATE "C" ASC`. The C collation is the
  point: `en_US.utf8` folds case and orders `a` before `A`, while ordinal order puts `A` first. The
  vector engine also compares the merged multi-column ranking by id, because a per-column tie-break
  cannot order two documents that are equal in different columns. The fuzzy and ParadeDB statements
  already carried an `id ASC` tie-break and now use the same ordinal spelling. The collation itself
  moves no figure: the C and `en_US.utf8` orders of the ids are identical on all three BEIR corpora,
  checked against every id.

- **The sparse backend's two PostgreSQL rows are re-measured under the tie-break.** They were
  published as `0.5200` (HNSW) and `0.5202` (exact scan) nDCG@10, with `0.8201` R@10 for the indexed
  row: the page among equally-scored documents was the executor's. With the ordinal tie-break both
  read `0.5216` / `0.4300` / `0.8179`, the same page the in-memory row returns. The run, the command
  and what it still does not cover are on [the evaluation page](docs/evaluation.md).

- **The vector and sparse engines write `tsv` on the insert, not only on a conflict.**

  Both `INSERT` statements listed `tsv` only in their `ON CONFLICT DO UPDATE` clause, so a document
  added to a fresh table through either engine left `tsv` `NULL` and was invisible to the lexical
  engine — on the shared table whose whole point is that one row serves both. Both statements now
  carry the column and `PostgresSchema.TsvExpression` on the way in as well as on the upsert, and an
  integration test compares the vector the lexical and vector engines store for one document.

- **`Commit` forces the segment to the device before the rename, and refuses an interrupted commit
  instead of opening an empty store.**

  `WriteToDisk` wrote through `File.WriteAllBytes`, which closes the stream without forcing the bytes
  to disk. A power loss could therefore leave a correctly named segment whose content was never
  written: the reader refuses it, correctly, while the generation it replaced had already been
  deleted — so the store could not be opened at all. The write now goes through a stream with
  `Flush(flushToDisk: true)` before the rename. The directory entry is still not fsynced (`.NET` has
  no portable API for it, and this type does not call into libc), and both the class remarks and
  `docs/indexing.md` now say exactly that instead of describing the commit as durable without
  qualification.

  A directory holding a temporary segment and no readable generation now throws
  `InvalidDataException` rather than opening as a new, empty store: answering "no documents" to every
  query, while the corpus is still on disk, is the one failure worse than an exception. Two tests,
  one of which pins that an empty directory still opens as a new store, so the refusal cannot spread
  to the legitimate first-commit case.

  No test observes the fsync itself — it is not visible from a unit test — so the durability claim is
  stated as what the code does, not asserted.

- **A commit interrupted after its rename served every document twice, and resurrected the deleted
  ones.**

  `SegmentedTextIndex.Commit` writes the merged segment to a temporary file, renames it into place,
  and only then deletes the segments it replaced. A crash in that window leaves the previous
  generation on disk beside its successor, and the constructor chained every `*.lxs` it found — so on
  the next open each shared document was returned twice, and every document the commit had deleted
  came back. The constructor now opens the newest generation only: the successor is the flush of
  everything live at commit time, so the older file is a subset of it by construction. Two tests in
  `SegmentRecoveryTests` pin it, one of them asserting that a document deleted before the commit stays
  gone.

  The mapped-mode variant of that path is **unverified on Windows**: Windows refuses to delete a file
  while a mapping is open, and every CI job here runs on Ubuntu. Stated in `docs/indexing.md` rather
  than fixed blind, with the workaround — dispose a mapped store before committing it.

- **`TieBreak.InsertionOrder` ordered tied documents by a position that moved with the corpus.**

  The option documents the order documents were added, and what it read was the position the engine
  *produced* each candidate in — a different quantity on every path. The term-at-a-time pass walks the
  posting lists and records a document at its first touch, so a query whose two terms alternate
  through the corpus records every document of the first term before it reaches the second; the
  per-document loop walks the union of the terms' candidates below the accumulation floor and the
  whole corpus once that union covers half of it. Which path served a query is a function of corpus
  size and term frequency, so the same documents, tied the same way, came back in two different
  orders at two corpus sizes — with nothing the caller did changing.

  Demonstrated on a fixture where documents alternate `alpha` and `beta` at consecutive ordinals and
  every candidate scores the same double, with ids descending in insertion order: below the
  accumulation floor the page was `doc-z, doc-y, doc-x, doc-w, doc-v, …` and above it `doc-z, doc-x,
  doc-v, doc-t, …, doc-y, doc-w, …` — the same scores in a different order. The full scan and a
  segment's candidate path already produced ordinal order; the three now agree because the tie reads
  the **document's ordinal**, the position it occupies in the index's ordinal space, which for a text
  index is the order documents were added.

  `TopRankedWindow` compares those ordinals instead of arrival positions, and no longer allocates the
  arrival-position array at all for an index that has an ordinal space. Measured on a 200-document
  corpus whose documents tie, a `Limit: 10` search under this option allocates **784 → 680 bytes** —
  104 of them the `long[10]` the arrival buffer costs, which is the whole of the difference, the
  comparison itself reading a field the window already holds. Both builds ran through the same probe
  in one session on one host, mean of five rounds of 20,000 searches, no spread in either figure. Two
  behaviours are pinned rather than changed: a document removed frees its ordinal and the next
  document added takes it, so a re-added document sorts at the slot it was handed rather than at the
  end; and an index that cannot enumerate its ordinals — a backend, or a caller's own — has no
  ordinal to read, so the order follows the order it enumerates its documents in, which is the only
  insertion order such an index can state.

  `InsertionOrderTieBreakTests` covers the accumulation pass, both sides of the candidate boundary,
  seven corpus sizes over the same tied documents, a filtered and a faceted query, the
  remove-and-re-add case, a store committed and overlaid, and the ordinal-less fallback. Each fixture
  asserts the path it exercised before asserting the page, so a fixture that quietly fell back could
  not pass for the wrong reason.

- **Youden's J was computed on a threshold no classifier can produce.**

  The search walked candidate thresholds and scored each with a suffix over the examples at
  indices `[i, n)`. But the predicate is `score >= threshold`, and with tied scores that spans the
  *whole run* of equal scores — including examples at lower indices. One threshold was therefore
  scored as counting part of a tied group positive and part negative, which no threshold can
  produce, so the J reported was not one either. The walk now evaluates only where the score
  changes, where suffix and predicate agree.

  Measured on a fixture built to contain ties: **J = 0.1552 where 0.1591 was achievable** — a
  threshold chosen as optimal that was not, and a caller abstaining at the wrong point of its own
  labelled data. A test now asserts the threshold reaches the best J of any threshold, against an
  O(n²) reference over the same pairs.

- **`BoostedTextSearchEngine` broke ties in a culture the rest of the library does not use.**

  Its `ThenBy(x => x.DocumentId)` passed no comparer, so it took `Comparer<string>.Default` —
  culture-sensitive for strings. `TieBreak.DocumentId` documents an *ordinal* id ordering and
  `TopRankedWindow` compares ordinally, so a decorated ranking disagreed with the ranking it was
  decorating, on ids differing only in accents or letter case. Both decorators now order through
  `ResultOrdering`, which compares ordinally.

- **A segment's `Documents` enumeration held null elements after a document lookup.**

  A lookup resolves the one slot it needs and leaves the rest of the segment's document array at their
  defaults, and the getter checked only whether the array existed. Three documents written, one looked
  up, and two nulls in the enumeration — on a collection the interface types as
  `IReadOnlyCollection<SearchDocument>`. The getter now asks whether the array is *complete* rather
  than whether it exists, and resolves whatever is still open, so a slot a lookup already decoded is
  read rather than re-decoded. The check keeps the getter O(1) after the first fill; it is read once
  per query on the full-corpus scoring path. `SegmentFileTests.Documents_ResolvesEverySlotALookupLeftOpen`
  fails with two nulls before the change and passes after it.

- **A window sized past the end of the corpus asked the engine to build a working set no page needed.**

  `SearchOptions.Window` is `Offset + Limit`, two numbers a caller owns, and `TopRankedWindow`
  allocated its entry array at that size in its constructor — before a document had been considered.
  `Offset: int.MaxValue` asked for 2 147 483 647 entries, which the CLR refuses outright rather than
  allocating: `OutOfMemoryException`, "Array dimensions exceeded supported range", in 14 ms, for a
  page that is empty either way. The minimal-API endpoint binds `Offset` from the query string, so a
  single request reached it.

  An engine now builds `min(Window, documentCount)`. A window is a working set the page is cut out
  of, and it cannot usefully be larger than the corpus it is cut from: `Offset + Limit` past the last
  document still produces the page it always did, an empty one, so the answer is unchanged and only
  the working set is bounded. `WindowSizeTests` pins both halves — the empty page, and that an
  oversized limit still returns every document a reachable one returns — for the ranked engine and
  the vector engine alike.

  Not the same class, and measured rather than assumed: `PostgresDocumentExclusion.FetchLimit` turns
  the same window into a SQL `LIMIT`, and an upper bound is not a demand — the server sends the rows
  the corpus holds and no more. Measured against a live `pgvector/pgvector:pg16`: a page requested at
  `Offset: int.MaxValue` comes back empty, and the same request with no offset returns the whole
  corpus. Pinned in `PostgresTextSearchEngineTests.Search_Offset_PaginatesTheRanking`.

- **The Youden complexity test timed the host, and the host is not the algorithm.**

  `YoudenThreshold_searchIsLinearNotQuadratic` compared two stopwatches — 2 000 pairs
  against 20 000 — and failed on a shared CI runner: 68.5 ms against 3.7 ms for the same
  input locally, a ratio read as a quadratic search that does not exist. Measured here,
  best-of-5: 0.51 ms at 2 000 pairs, 3.67 ms at 20 000, 22.3 ms at 100 000 — the walk is one
  pass in each direction. `ComputeYoudenThreshold` now reports the examples it looked at,
  and the test asserts `2n` and `10×` at 10× the input; a mutation that recomputes the
  suffix per threshold fails it.

### Withdrawn

- **The 10,000-document reading that the cursor pass won the df 50 point of the density crossing by
  1.12× (2.80 → 2.50 µs).** It came from alternating two builds, and at that document frequency the
  two passes were within this host's drift of each other; timing both on one build, one of each per
  iteration over three runs, reads the point as a tie (cursor 2.70-2.80 µs against accumulator
  2.70-2.90 µs). The crossing is an interval rather than a pair of points, and the benchmarks page
  now carries it that way. The same instrument reproduces the accumulator's advantage at df 250
  (1.09-1.11×), so the interval is unchanged in shape — only that one margin is gone.

- **The ArguAna figure 0.3970 and the claim that all 15,466 returned scores matched the reference's on
  the raw bits.** Both were carried by a parity row that `--verify-reference` displays and never
  replays, which is how they survived several corrections elsewhere. The documented configuration —
  the reference's analyzer, k1=0.9/b=0.4, linear gains, the repeated-term rule, the query document
  excluded, and the four arithmetic options — measures **0.4005** today, and did so at the commit
  that recorded 0.3970 as well (checked out and re-run). A gap of 0.0035 is not a rounding
  difference: it is dozens of scores. The row is now a pinned regression (`arguana/uax29-aligned`)
  and the pages say the gap is unclosed.

- **The aligned BM25 figures for NFCorpus and SciFact, 0.3215 and 0.6788.** They were published
  beside the reference's 0.3218 and 0.6789 as equal to the fourth decimal, and they were the
  `english` analyzer's exponential-gain, distinct-term readings. That analyzer splits a contraction
  into a stem and a fragment, so its index held 2.8 % and 1.5 % more terms and its scores were not
  built on the reference's document frequencies; the fourth-decimal agreement was a coincidence.
  Re-measured with the reference's analyzer and conventions the rows read **0.3218** and **0.6789**,
  as recorded above.

- **A segment write at 40,000 documents costing 2.9 GB allocated.** The figure is named because
  `docs/indexing.md` carried it and a reader may have planned a batch around it. It was measured on the
  writer that assembled the body in a growing buffer and copied it out again; the writer now measures
  the segment first and assembles it into the one array it returns. Measured on a 100,000-term
  vocabulary with 124 tokens a document, the merge of 40,000 documents is **126 MB against a 108 MB
  segment** — 23× less than the figure this withdraws — and about 0.9 s, the one part of the published
  number that still holds. The figure only ever lived in `[Unreleased]`, so no published release
  asserted it.

## [0.8.0] — 2026-10-06

### Added

- **A filtered query now uses the term-at-a-time pass by default.**
  `SearchOptions.AccumulateFilteredQueries` decides, and it now defaults to `true`; set it `false`
  for the previous behaviour. A query carrying `Filters` used to be declined by that pass and
  served by the per-document loop, which scores **every surviving candidate by document id** — one
  id-keyed length lookup plus one per query term. The pass scores by ordinal, as one walk of the
  posting entries that exist, and applies the filter to the ordinals it recorded.

  **Results do not change.** The two paths are numerically interchangeable — same terms, same
  summation order, same score bits — which the equivalence tests assert. Only the path serving the
  query moves.

  Sweeping a filter from keeping every document to keeping none, on all three indexed BEIR corpora,
  the per-document loop is **42× slower on arguana, 8.2× on scifact, 5.9× on nfcorpus** when the
  filter keeps everything, and the margin shrinks monotonically as the filter tightens. The pass
  loses only where a filter discards almost everything, and there by at most **1.7×**; on the two
  smaller corpora it wins even with nothing kept. **Not measured:** the crossover itself, and any
  corpus larger than arguana's 8,674 documents. This pass's cost is proportional to the posting
  entries a query touches rather than to what survives, so the region where it loses is expected to
  widen with corpus size — a caller whose query is broad *and* whose filter keeps almost nothing
  should set the option `false`.

  A request combining a filter with a `TieBreak` other than `DocumentId` keeps the per-document
  loop whatever the option says. The two paths do not produce candidates in the same order — a full
  scan is corpus order, the accumulation pass is posting order — so under `InsertionOrder` they
  order documents that tie exactly differently, which is the one thing that option exists to
  reproduce.

- `AtomicEngineReference`, the publish point for the « snapshot swap » pattern: build a fresh
  engine off-lock, `Swap` it in one atomic step, and readers capture the engine once per search
  through a volatile read — the frequent-writes counterpart of `SynchronizedTextSearchEngine`,
  with none of the reader-side lock cost and no claimed number attached to it. It displaces no
  engine: `Swap` returns the previous one, which the caller owns.
- `SynchronizedTextSearchEngine`, an opt-in wrapper that serializes engine writers against readers
  without serializing readers against each other — the search half of
  `SynchronizedTextClassifier`. Searches take the read lock, the mutating members the write lock,
  and `IFacetedSearchEngine`/`IDetailedSearchEngine`/`IExplainableSearchEngine` forward unchanged
  when the wrapped engine has them. The uncontended read pair is measured, not assumed: 0.984x and
  1.002x wrapped-to-unwrapped median on two same-session runs, straddling 1.0. Under write
  contention the same-measured picture is different: one writer toggling Add/Remove as fast as it
  can cut the readers' combined throughput to 0.15x the uncontended rate over a 3-second window,
  with no reader starved to zero — a ratio on one host, not a contract.
- `ExpandingTextSearchEngine` now forwards `IFacetedSearchEngine`, `IDetailedSearchEngine` and
  `IExplainableSearchEngine`, because its results are the inner engine's own against the expanded
  query — the one decorator where the forwarding is truthful. A wrapped engine without a
  capability throws by name, per call. `BoostedTextSearchEngine` and `RerankedTextSearchEngine`
  do not forward and say why in their remarks: they replace scores, and a forwarded facet page or
  explanation would describe the pre-transform ranking.
- `SearchOptions.ScoreRounding`, off by default. `ScoreRounding.FourDecimals` reproduces what a system
  that writes its scores down does to them before writing: round every returned score to four decimals,
  then walk down each run of scores within a ten-thousandth by one millionth a position, so that
  documents the arithmetic scored identically come out distinguishable. Lossy by construction and not an
  improvement — a decision about the comparison being made. Measured on ArguAna against that system's
  run: 14,168 of 14,168 compared scores identical on the raw bits, against 6.18% without it.
- `Bm25Scorer`'s `saturationConstant`, on by default. Passing `false` leaves `k1 + 1` out of the
  numerator, which is the same ranking scaled by `1 / (k1 + 1)` and therefore the same order — but the
  reference implementation's BM25 has no such factor, so a score compared against one of its runs is off
  by that factor before any rounding is discussed.
- `Bm25Arithmetic`, off by default. `SinglePrecision` computes each term's contribution in single
  precision, sums those in double and rounds the total once, and reads the length normalisation from a
  single-precision reciprocal table instead of evaluating it per document. Same ranking, one fewer
  significant figure, and it is the figure the reference has.
- Together, and only together, those three reach bit-for-bit equality with a run that reference
  implementation wrote: 14,168 of 14,168 scores, verified on all 1,406 ArguAna test queries. All three
  default to this library's own conventions and none of them is on by default.
- `LexiSharp.Eval` flags `--omit-saturation-constant`, `--single-precision-bm25` and
  `--reference-score-rounding`, and states the rounding on the run file it writes, since a score read
  back from that file is not the scorer's score when the flag is on.
- `IAccumulatingQueryPlan.Finalise`, a default-implemented member, so a scorer that rounds a score at
  the end of the sum can do so on the path that accumulates postings. It had nowhere to do it before:
  on a corpus large enough to take that path, the per-document loop is never called and the rounding
  was silently skipped.
- `IdealDcg` no longer lets a document of relevance level 0 occupy a rank in the ideal ranking. It
  added nothing to the ideal and advanced the rank, which shrank the denominator and so raised every
  nDCG computed against it. The corpus loader here drops judgments of 0, so no reported figure moves;
  it was reachable through the public `RetrievalMetrics.NdcgAtK` overload, which takes whatever map
  it is handed. Two tests cover it, one of which fails on the previous code.
- The evaluation harness measures its metrics at rank 10 rather than at the depth the run retrieves.
  The two were the same value, so a parity run — which retrieves one document deeper than it measures,
  to compare scores document by document — reported nDCG@11 under a heading reading nDCG@10. On
  ArguAna that was worth 0.006, and it is the whole of the gap this repository had been recording
  between its figure and the published one. The cutoff is now named (`MetricDepth`) and is
  independent of `--top-k`.
- `pinned.json` records the ArguAna parity figure as reproduced, at 0.397, with the verification
  written down: `trec_eval` 9.0.8 reads nDCG@10 0.3970 and recall@100 0.9324 from a run this harness
  wrote, against 0.3970 and 0.9324 published, so the aggregate no longer rests on this harness's own
  metric code. The 15,466 of 15,466 bit-identical raw scores are unchanged and are what makes the
  ranking the same ranking. A 0.0004 residual against `trec_eval` is recorded as measured, localized
  to the 102 of 1,406 queries that contain a score tie, and not explained.
- The reciprocal table `SinglePrecision` builds is now published through a single immutable reference
  behind a `Volatile` read and a lock, instead of two ordinary fields written in sequence. One scorer
  serves every query an engine runs and those run concurrently, and the previous shape let a thread
  publish a reference to an array another was still filling. It is the only state in that mode, which
  is why it went unnoticed until it was looked for: the symptom is a wrong score occasionally rather
  than a failure. Covered by a test that compares a shared scorer's answers under 64 threads with its
  own answers serially, on the raw bits.
- `IChunkContextEnricher` and `ContextEnrichingIndex`, the index-time context-enrichment seam: a
  document's searchable text is rewritten before it is tokenized — the caller's LLM-injected
  summary, or the model-free `FieldPrefixContextEnricher` that prefixes named `Fields` values — so
  the corpus that is scored can carry context the text does not spell out. The caller's original
  document stays the one `Documents`, `TryGetDocument` and every search result display, while
  statistics describe the enriched corpus. LexiSharp never runs a model itself; enrichment is
  synchronous (a model-backed implementation blocks, like `ICrossEncoderScorer`), and a changed id
  or a thrown enricher fails the `Add`. Reachable through `LexiSharpIndexOptions<>.ContextEnricher`.
- `IQueryTransformer` and `TransformingTextSearchEngine`, the pre-retrieval query-transformation
  seam: a raw query is rewritten into one or more variants — a rewrite, the sub-queries of a
  decomposed question, lexical variants, or a HyDE-style generated answer — each searched against
  the same inner engine and fused by best score per document, with the usual page cut applied to
  the fused ranking. Because every variant runs on one scorer's scale, the fusion is a per-document
  max rather than a rank fusion. A null/empty/blank result or a throwing transformer falls back to
  the untransformed query (the router rule), and variants are deduplicated. The model-free
  reference `ExpansionQueryTransformer` returns the query plus a widened variant — the
  `ExpandingTextSearchEngine` widening, fused instead of joined. Reachable through
  `LexiSharpIndexOptions<>.QueryTransformer`.
- `RetrievalEvaluator`, the runtime complement to `CorpusBenchmark`: it evaluates a <b>live</b>
  `ITextSearchEngine` — the engine an application actually serves, with whatever it currently
  holds — against a fixed panel of `BenchmarkQuery`s on demand, and reports the mean
  nDCG/MAP/MRR/recall/precision/F1 at a depth plus a per-query breakdown (retrieved ids, scores,
  rank of the first judged document). Calling it periodically and comparing successive results is
  the relevance side of data-drift observability. `CorpusBenchmark` builds its own fresh index
  from a document snapshot and compares configurations; this one measures the engine that is
  already running. The metrics are `RetrievalMetrics`'; a query without judgments is loaded but
  excluded from the averages; the caller's options pass through except `Limit`, pinned to the
  metric depth; graded judgments keep the exponential nDCG convention by default, with
  `NdcgGain.Linear` available.
- `DocumentHierarchy` and `HierarchicalTextSearchEngine`, the structure-aware slice of
  hierarchical retrieval, scoped to the application side of the split: the parent/child forest
  is declared over the ids a caller already indexes (a chunk under a section, a section under a
  book), built from a child→parent or parent→children map, and validated at construction —
  self-parenting, a node with two parents, and cycles are each refused by name. The decorator
  forwards searching and writing unchanged, and adds the `IStructureAwareSearchEngine`
  capability: `GetAncestorIds`/`GetAncestors` walk a hit's chain from its leaf up toward the
  overview, and `GetDescendants` drills the other way in breadth-first declared order. Ancestor
  ids resolve to documents through a caller-supplied ledger; without one, `GetAncestors`
  throws rather than fabricate documents. `SearchDocument` is deliberately untouched — adding
  parent/child to the central record is a breaking change with persistence and backend blast
  radius, and this seam covers the navigation without it.
- `IKnowledgeGraphBridge` and `GraphAwareSearchEngine`, the GraphRAG seam: a consumer-backed
  contract between the engines and a knowledge graph — relation extraction (subject-verb-object
  triplets via `ExtractRelationsAsync`) and neighbourhood reads (`QuerySubGraphAsync`) are the
  application's model and store (AGE, Neo4j, ...); LexiSharp runs neither. The decorator
  forwards searching and writing unchanged and adds the `IGraphSearchEngine` surface, where
  `SearchWithGraphFacts` mines the query's entities through the bridge's own extractor (one
  vocabulary for corpus and query), asks for the sub-graph, and packages the unchanged page
  with the connected facts and community summaries. A query that mines no entities skips the
  graph; the flat `Search` never touches the bridge, so a graph outage degrades nothing by
  default. Persisting extracted triplets is the implementation's ETL, not the decorator's.
- `IContextCompressor` and `CompressingTextSearchEngine`, the token-reduction seam between a
  ranked page and a generation model: `SearchCompressed` returns the same ranking with each
  hit's text reduced to its query-relevant content, and `CompressionRatio` measured once
  (`compressed.Length / source.Length`, 0 when the source is empty). The model-free
  `QueryWindowCompressor` keeps the word windows around query-term occurrences (merged,
  ellipsis-joined); a learned compressor (perplexity, LLM rewrite) is a consumer implementation
  of the same seam. The flat `Search` still returns full text — compression is an opt-in
  second surface, not a mutation of `SearchResult.Document`.
- The demo runs over a real corpus and names its analysis. `samples/LexiSharp.Demo` takes
  `--corpus` (`nfcorpus`, `scifact`, `arguana`, read from the evaluation harness's data
  directory — the demo does not download it, and the message says which command would) and
  `--segmentation` (`uax29`, the default, or `flat`). Example queries come from the corpus's
  own `queries.jsonl`, restricted to those with a positive judgement in `qrels/test.tsv`, so
  every chip has a known relevant document. `/api/meta` reports the active corpus, the
  document count and the segmentation, and the page shows them: a lane's score means nothing
  without the corpus and the analysis that produced it.

  Two defects the option carried are fixed. A hit card's title was read from
  `SearchDocument.Fields`, while a BEIR corpus carries its title as a `TextFields` entry — the
  shape `Evaluation.BuildDocuments` builds and the shape the index reads for field-aware
  scoring — so every card on a corpus with titles was titled with its document id. And
  `flat`'s description said `1,000` indexes as `1` and `000`; the tokenizer discards terms
  shorter than two characters unless `KeepSingleCharTerms` is set, which the demo does not
  set, so the term is `000` and the `1` is absent rather than present-and-light.

  The demo builds BEIR documents the way the harness does, and does not rank them the same
  way: on NFCorpus, 5 of 6 example queries come back with a different top-10 ordering under
  BM25(1.5, 0.75), for a mean top-10 overlap of 6.67 of 10, because the demo removes stop
  words and the harness's default analysis does not. Compare a demo figure against the
  harness by running the harness.

### Reproduced

**The ArguAna figure published by the independent BEIR regression — nDCG@10 0.3970 — is now
reproduced exactly, on all 1,406 queries, one by one.** Paired difference 0.00000000, 95 % interval
[0.00000000, 0.00000000]. Recall@100 (0.9324), recall@1000 (0.9872), nDCG@5 (0.3445), MAP@100 (0.3280)
and reciprocal rank (0.3282) all match as well. The two indexes agree **term for term**: 23,895 distinct terms
and 969,528 occurrences on each side, zero terms differing in document frequency, zero in term
frequency, and zero terms present in one index and not the other.

The deficit was never a ranking question. Four analysis rules accounted for it, each measured rather
than assumed, and each shipped as an option whose default is unchanged:

| option | default | what it aligns |
|---|---|---|
| `SearchOptions.ParseQuerySyntax` | `true` | a query language's `"` against prose's, 138 of 1,406 queries |
| `QueryTermWeighting.QueryFrequency` | `Distinct` | one boost per occurrence of a repeated query term |
| `TokenizerOptions.WordSegmentation` | `Flat` | 18 separators tested across digit and letter on both sides |
| `TokenizerOptions.StripPossessives` | `false` | possessive removal **before** the stop word list |
| `TokenizerOptions.FoldDiacritics` | `true` | diacritics kept |
| `InMemoryTextIndex.DocumentLengthQuantization` | `Exact` | lengths stored as one byte |

Two of these were defects in this library rather than differences of convention, and are fixed outright
below. The other four are conventions, and stay opt-in.

### Fixed

- **The sparse engine's rejection message named the pattern with a stray character in it.**
  `PostgresSparseOptions` reported that a schema and table "must match `[A-Za-z0-9_]_`", which is not
  the pattern any of the five engines checks and reads as a typo to whoever pastes the message into a
  search.

- **A schema, table or configuration name ending in a newline was accepted by the PostgreSQL
  engines.** The identifier check's pattern was `^[A-Za-z0-9_]+$`, and in .NET `$` matches at the end
  of a string *or immediately before a trailing newline* — so `"lexisharp\n"` passed. It affected
  `Schema`, `Table`, `TextSearchConfig`, `ContentField` and the `EmbeddingColumns` keys of all five
  engines, each of which reports that a name « must match [A-Za-z0-9_] ». The name is quoted before
  it reaches a statement, so a rejected-then-quoted name could not have broken one out; what it
  could do was create a table whose name is not the name anyone wrote. Those names now raise the
  same `ArgumentException` as any other character outside `[A-Za-z0-9_]`, and a property test pins
  the check to exactly that character set, so an anchoring mistake fails on generated input rather
  than on review.

- **A search that matched nothing was absent from the metrics.** `RerankedTextSearchEngine` reported
  its `retrieve` stage and then returned without a `SearchCompleted`, so a query whose inner engine
  retrieved nothing left a stage row with no search beside it — and the latency of that search, which
  on a real index is a miss rather than a fast path, never reached `RecordSearch`. A search that
  answers nothing is still a search, and it is now counted with zero results, the shape
  `HybridTextSearchEngine` already produced when every lane came back empty. A request the caller
  made empty (`Limit` of zero or less) is rejected before any work and still reports nothing.

- **A concurrent snapshot could read the minimum as zero before any search had timed.** The engine
  counters installed their "nothing seen yet" sentinel and converged on it in two separate operations,
  leaving a window in which a `Snapshot()` read the sentinel back as a minimum of `0` — indistinguishable
  from a search that genuinely finished in under a microsecond, which is the common case at this
  resolution. Seeding and converging now happen in one compare-exchange loop.

- **Sub-microsecond durations were truncated, biasing a long total low.** A sample of 0.6 microseconds
  cast to `long` recorded nothing, so a thousand of them totalled zero instead of one millisecond.
  Rounded rather than truncated.

- **The pinned reference replayed query syntax the table does not use.** `ReferenceVerifier` built
  its `SearchOptions` without naming `ParseQuerySyntax`, so every pin inherited the library default —
  a `"` is a phrase delimiter — while the table each row is compared against runs literal-text
  queries. On ArguAna, 146 of 1,406 test queries carry a straight `"`, so the whole ArguAna default
  family measured ~0.030 nDCG below the table's own figures while the gate stayed green: the pin
  family was being replayed by a path the table does not take. The four ArguAna pins are re-recorded
  to the table's convention with the syntax named in their configuration (`"querySyntax": false`):
  `arguana/default` 0.289 → 0.3195, `arguana/english+qtf` 0.271 → 0.3010, `arguana/english+qtf
  at k1=3.0` 0.331 → 0.3674, `arguana/english+exclude` 0.3806 → 0.4180. The parity figure 0.3970 is
  unaffected — it is measured on a run the table itself wrote under the same convention — and
  NFCorpus/SciFact pins are unchanged, their queries carrying too few quotes for the syntax to matter.

- **BM25's inverse document frequency was built over the wrong document count.** It used every indexed
  document; it should use the documents carrying the field. The difference is one document on any corpus
  holding one with no term in it — 1 of 8,674 on BEIR ArguAna — and it moved every score by about three
  parts in a hundred thousand, which is invisible in a ranking and decided the last digit of a score.
  Measured against a run produced by the reference implementation's own searcher: the median relative
  gap falls from 2.6e-05 to 3.3e-07. `ITextIndex.StatisticDocumentCount` is the new member, and the
  count it returns is the one `AverageDocumentLength` already divided by, so the two cannot drift apart;
  under the default divisor it is `Count` and nothing changes.

- **A combining mark ended the word it followed.** `celi\u0307l` was split into `celi` and `l` into two
  tokens, because the scanner accepted letters and digits and nothing else. A mark modifies the character
  it follows, so it extends a word and cannot open one — measured: `a\u0307b` and `a\u0307` are each one
  token, while `\u0307ab` is just `ab` and a lone mark is nothing. ArguAna holds no combining mark at all,
  SciFact none either, NFCorpus four characters out of 5,779,318; the rule is here because a word is the
  unit everything downstream counts.

- **`PorterStemmer` returned every term containing a non-ASCII character unchanged.** The guard read
  `!Ascii.IsValid(term)` and bailed, so `they’re`, `naïve`, `façade` and `exposé` were never stemmed —
  the algorithm is defined over characters, not scripts, and everything outside `aeiou` is a consonant.
  Asking the reference implementation's own stemmer settled what it does with those words (`they’re` →
  `they’r`, `naïve` → `naïv`, `façade` → `façad`); its answers are now this library's.

- **`Tokenizer` did not remove a possessive before consulting the stop word list.** Trimming the
  possessive inside the stemmer is too late: the list has already been tested, and it was tested on
  `it's` rather than on `it`. So `it's` survived as a stop word it should never have been and only then
  became `it`. On BEIR ArguAna this indexed an `it` 3,501 times where the reference has 3,134, and
  indexed a `that` (83 occurrences) and a `there` (36) the reference does not have at all — 486 of the
  487 occurrences by which the two indexes differed. The reference's own `it` comes from `its`, which
  is not a possessive and is not on the list. Correcting it in the tokenizer, before the list is
  consulted, accounts for all three to the occurrence.

- **`TokenizerOptions.WordSegmentation.UnicodeWordBoundaries` dropped a leading unconditional joiner.**
  The joiner rule needs a word character on both sides, which an underscore at the start of a token
  cannot satisfy, so `_630888` indexed as `630888` and `__alpha` as `_alpha`. Measured: the reference
  keeps `_630888`, `_alpha`, `__alpha` and `___` alone as `___`-with-no-word, while `-alpha` is just
  `alpha` — so this is the underscore's rule and not a rule about any separator.

- **`SearchOptions.ExcludedDocumentIds` was ignored on the term-at-a-time path.** The exclusion is
  implemented in `SearchOptions.PassesFilters`, and only the per-document loop called it; the
  accumulating pass carries its own gate list — NaN, infinity, zero, `MinimumScore` — and the
  exclusion was not in it. A query that took that path therefore ranked and returned the document it
  had been told to drop. The path is entered when the query reaches at least
  `max(MinimumPostingEntriesForAccumulation, OrdinalSpace / AccumulationCorpusDivisor)` documents,
  which is why the six tests for this option all passed: their fixture is three documents of
  identical text, so every one of them runs the other path.

  The cost was measurable and large on the corpus this matters for. When a query is a document's own
  text — ArguAna, where 1,298 of 1,406 test queries are corpus documents — the excluded document is
  the lexically closest thing to the query and takes rank 1. At k1=0.9, b=0.4 with the reference
  analysis, 1,406 queries: **0.271 → 0.364**, and the pin `arguana/english+exclude` moves from
  0.2864 to 0.3806. The seven other nDCG pins, all three index fingerprints and the golden master are
  unchanged. Two related measurements are settled in
  [docs/evaluation.md](docs/evaluation.md#measured-against-published-baselines): the option was inert
  on this path, and the gap between this library's defaults and the published baseline is four analysis
  conventions rather than anything about the corpus.

  The per-candidate cost is one null test on an already-hoisted set, the same shape as the gate
  already at the top of the other loop; **the benchmark could not resolve it**, so no timing claim is
  made here.

- **`SearchOptions.ExcludedDocumentIds` was ignored on every Postgres backend.** Four of the five —
  `PostgresTextSearchEngine`, `PostgresSparseSearchEngine`, `PostgresFuzzySearchEngine` and
  `PostgresVectorSearchEngine` — never read the option, so a caller excluding the query's own
  document got it back, ranked first. The fifth, `ParadeDBTextSearchEngine`, read it and still
  returned a short page: it fetched exactly `Options.Window` rows and then dropped the excluded ones
  from that prefix, so a caller asking for ten results received nine. The second failure is the
  quieter one, and it is the reason the fix is in a helper rather than four edits: one place decides
  how many rows to fetch and which to keep, and each engine applies it. `HybridTextSearchEngine`,
  `ExpandingTextSearchEngine`, `RerankedTextSearchEngine` and `BoostedTextSearchEngine` delegate to
  an inner engine, so they honour it transitively and are unchanged.

  The exclusion is applied in the C# loop rather than pushed into the SQL, which is what this
  package already does for `MinimumScore`, so the id list never becomes a parameter. The row count is
  raised by one per excluded id to keep the page full, saturating rather than overflowing. The
  arithmetic is unit-tested in `PostgresDocumentExclusionTests`; the wiring is integration-tested
  against a real server in `PostgresExcludedDocumentIdsTests`, and **that coverage runs in the CI jobs
  that carry `POSTGRES_TEST_CONNECTION`** — the suite self-skips without it, so a green run without
  that variable says nothing about this path either way.

- `RerankedTextSearchEngine`'s trace stage built its candidate map once per page entry, an
  O(page × candidates) re-fill that the per-stage `??=` only masked at the allocation site; it is
  built once, before the page loop, and SearchTraceTests still pins the step count.

### Changed

- **`QueryFeature` is renamed `QueryFeatures`.** The enumeration's own members are `None`,
  `Phrases` and `Expansions` — a set of flags, plural on every name but the type. The rename
  makes `QueryFeatures.Phrases` the sentence the rest of the API already reads like. It is a
  source-level break: a caller writing `QueryFeature.Phrases` or naming the type in a signature
  changes the identifier, and nothing else — the underlying type, the flag values and the
  wire representation are untouched.
- **`ITextIndex` splits into a read-only view and a write surface.** `IReadOnlyTextIndex` now
  carries the statistics and per-document lookups, and the scoring seams — `ITextScorer.Score`,
  `IScoreExplainer.Explain`, an `IQueryPlannableScorer`'s plan — receive that view, so the
  contract handed to a scorer proves it can only read. `ITextIndex` keeps
  `Index`/`Add`/`Remove`/`Clear`; `ICandidateIndex` and `IVocabularyIndex` are read capabilities
  over the read view. The per-field statistics leave `ITextIndex` entirely: `HasFieldStatistics`,
  `FieldTermFrequency`, `FieldLength`, `AverageFieldLength` and `FieldDocumentFrequency` move to a
  dedicated `IFieldStatisticsIndex` capability, detected with pattern matching like every other
  capability — the default-implemented members that threw `NotSupportedException` are gone.
  A caller that implements `ITextIndex` now implements `IReadOnlyTextIndex` and declares the four
  writes; a caller that used the per-field members on an `ITextIndex` value checks for
  `IFieldStatisticsIndex` instead.
- **`ITextSearchEngine.Remove` returns `bool`** — whether the document was present and removed — to
  match `ITextIndex.Remove` instead of discarding the answer. Engines forward the result of what
  they removed from; the SQL backends return whether a row was deleted.
- **A warning fails the build.** `TreatWarningsAsErrors` applies to every project, and the eleven of
  them compile with zero warnings in Release and in Debug, so nothing had to be fixed to turn it on.
  Nothing else was reading them: `dotnet build` fails on errors only, and the SonarCloud job that
  imports analyzer output into its own issues is skipped unless `SONAR_TOKEN` is configured, so a
  missing `<summary>` or a CA rule an SDK bump newly enables used to enter the tree unremarked.
  `BuildWarningGateTests` holds the property declared once, in `Directory.Build.props`. NU1903 — a
  dependency carrying a published advisory — is an error like any other, and fires when the advisory
  data is refreshed rather than when the source changes, which is what a vulnerability in a
  transitive package needs: no commit can be expected to notice it.

## [0.7.0]

### Added

- **`TokenizerOptions.WordJoiners`** and **`TokenizerOptions.WordSegmentation`**, which control which
  characters join a word and under which condition. `Flat` remains the default and joins nothing.
  Whether a character joins depends on what sits either side of it: a comma joins two digits and splits
  two letters, a colon does the exact opposite, a full stop and an apostrophe do both, an underscore
  joins anything. Flattening those into one set gets `1,2,3` right and `0335204279.pdf` wrong, and being
  wrong on one word out of a million still changes document frequencies, which changes every score.
  Eighteen separators were measured across digit and letter on both sides; characters outside that set
  are not implemented, because nothing has established here what they do.

- **`TokenizerOptions.StripPossessives`**, default `false`. The published algorithm removes a possessive
  as its first step, so without this `Adam's` stems to `adam'` — a word no query will ever contain. It
  lives in the tokenizer rather than the stemmer for a reason that was measured, not chosen: the stop
  word list is consulted in between, so trimming afterwards tests `it's` rather than `it` and lets
  through a term the caller asked to remove.

- **`TokenizerOptions.FoldTurkishDottedI`**, default `false`. Of the 505 code points whose lowercase
  differs from themselves over the ranges a European corpus contains, this is the single one where .NET's
  invariant casing and the reference implementation disagree: U+0130, the Turkish dotted capital I. Left
  alone it is the right answer for a Turkish index, where `İ` and `i` are different letters; folded, it is
  what a language-independent index wants. The fold is the Unicode **simple** mapping — U+0069, one
  character — and not the full one, which the reference's own index settles: it holds a five-character
  `celil`, and handing its analyzer a six-character `celi\u0307l` returns the dot intact.

- **`TokenizerOptions.FoldDiacritics`**, default `true`, exposed rather than fixed. Folding merges
  spellings and raises document frequencies; on BEIR ArguAna it is worth about 0.003 nDCG@10 in one
  direction, which is why an analysis claiming to reproduce a published figure has to say which way it
  went.

- **`InMemoryTextIndex.AverageLengthDivisor`** and **`DocumentLengthQuantization`**, default
  `AllDocuments` and `Exact`. The first chooses whether an empty document counts towards the average
  document length — on ArguAna, one document in 8,674, worth about one part in ten thousand, far too
  small to move a ranking but large enough to change the last bits of a score, and an exact tie is
  decided on exactly those bits. The second stores a length as one byte through an arithmetic encoding,
  which makes two documents of 149 and 151 terms score identically. Quantizing measured **worse**, by
  about 0.006: it is a device for reproducing a published figure, not an improvement.

- **`SearchOptions.TieBreak`**, default `TieBreak.DocumentId`. Two documents with the same score have
  no ranking between them, so something decides, and each convention answers a different question.
  `InsertionOrder` orders them by the position the engine produced them in, which is what a system that
  breaks ties as documents are added does — use it to reproduce one. The order stays total and
  deterministic, but it depends on the load order rather than only on the documents, so results are
  reproducible for a given index and not for a given set of documents.

- **`SearchOptions.ParseQuerySyntax`**, default `true`. When `true` the query is read as query syntax:
  `"a phrase"` requires positional adjacency, `term*` is a prefix, `term~` is fuzzy. When `false` the
  query is literal text and the parser is not consulted. This is not a preference — a double quote is
  ordinary text in prose, and a query language cannot tell a quotation mark from a phrase delimiter.
  Measured on BEIR ArguAna, where all 1,406 test queries are whole arguments: 138 contain a straight
  `"`, and each had the quoted span turned into a mandatory phrase, after which no document but the
  query's own could satisfy it. 91 returned nothing at all and 20 returned a single result, at any
  retrieval depth. Set it to `false` for a corpus of natural-language queries.

- **`QueryTermWeighting`** on `Bm25Scorer`, `Bm25PlusScorer` and `Bm25LScorer`. `Distinct` is the
  default and remains so; `QueryFrequency` counts a repeated query term once per occurrence. It is
  what the two ArguAna pins `arguana/english+qtf` and `arguana/english+qtf at k1=3.0` hold, and it
  is how a query whose text is a whole document — rather than a bag of keywords — is scored.
- **`StopWords.EnglishFunction`**, the 33-word set the conventional English analysis uses, so an
  index can be built that is comparable with the published BM25 figures. `StopWords.English` is
  unchanged: every recorded baseline was taken with it, and changing it would have invalidated
  them.
- **`NdcgGain`**, and the linear convention in `RetrievalMetrics`, which is the one the published
  figures use. `Exponential` stays the default, so no number moved.
- **`SearchOptions.ExcludedDocumentIds`**, which excludes the query's own document from the
  results. It is in the library rather than the harness because the tuner builds its own
  `SearchOptions` per query, and a harness-side filter would have left the tuned rows and the
  reranker disagreeing with the rest of the table.
- **`--fingerprint`** in the evaluation harness: documents, non-empty documents and total terms
  against the published index statistics, in integers, checked before any score is computed.
- **`--verify-reference`** and `reference/pinned.json`. Eight regression pins asserted at
  ±0.002, three index fingerprints, and three parity rows kept as evidence with their source rather
  than as assertions. Re-recording is by hand: run `--verify-reference` to see what moved, read why,
  then edit `expectedNdcg` in the pinned file as a reviewed change. `--write` is accepted and
  deliberately writes nothing.
- **A CI workflow that replays the pins.** It exists because three documents promised this net and
  nothing ran it. It runs on every push that can move a score, and weekly: the repository pins no
  SDK, so the one drift a push cannot see is the runner's own, and until this it was not replayed
  again until some later commit happened to touch the library.
- **`LexiSharp.CodeShape`**, build tooling that reads the structural shape of a compiled
  assembly — per method, the length of its IL and its decoded local signature — so a codegen
  change is diffable without rebuilding two commits on one machine.
- **An API reference generated from the assemblies**, checked in CI, replacing prose that had to be
  maintained by hand.

### Changed

- **Scoring is term-at-a-time.** `SearchQueryPlan` folds the inverted lists into an ordinal-indexed
  buffer, so a query costs one walk per term instead of two string-dictionary lookups per
  (document, term) pair. `BM25`, `BM25+`, `BM25L` and `TF-IDF` qualify; `BM25F` and query
  likelihood do not, because their contribution is not per-term, and they keep the per-document
  loop. The two loops produce the same doubles, not merely the same ranking, which matters because
  ties are broken on the score. The per-candidate figures are in
  [docs/benchmarks.md](docs/benchmarks.md).
- **The package version is declared once**, in `Directory.Build.props`, instead of in each of the
  four project files. `VersionTests` holds it there.
- **CS1591 is no longer suppressed.** Every public member now has a `<summary>`, and the generated
  reference reads the same XML, so a hole shows up there as an empty cell.
- **The golden master is a gate, not public API.** It is how ranking output is pinned; the type is
  no longer part of the surface a consumer depends on.

### Fixed

- **A repeated query term now reaches the scorer through the engine.** `QueryTermWeighting` was
  inert on the main search path: `RankedTextSearchEngine` deduplicated the query before handing it
  to the scorer, and the scorer short-circuits on a list it can prove is already distinct, so the
  two settings produced bit-identical rankings on every metric. Pinned by `arguana/english+qtf` and
  `arguana/english+qtf at k1=3.0`, and covered by `QueryTermWeightingTests`. The engine keeps its
  deduplicated list for the two decisions that need it — `SumDocumentFrequencies` and candidate
  enumeration — because a query repeating a term thirty times would otherwise claim thirty times
  the reach and flip the scoring path for a query matching the same documents.
- **The filter loop allocated an enumerator per candidate document.**
- **The drift message pointed at a flag that writes nothing.**

### Withdrawn

- **A quality claim that no code path could produce.** The README and two documentation pages
  reported **0.4061** on ArguAna — above the published figure — which the deduplicating engine
  could not have returned, and attributed the gap to a scoring rule that measurement then priced
  differently (+0.0705 claimed, +0.052 measured at matched parameters). The figure is named here
  so a reader carrying it can match it to this entry. The claim and the setting it rested on both
  landed on `main` **after** the `v0.6.0` tag — `QueryTermWeighting` is absent from it, and
  `git tag --contains` returns no tag for the commit that added it — so no published release ever
  asserted either. The measurement, the two conventions that were checked and ruled out, and the
  structural reason are in
  [docs/evaluation.md](docs/evaluation.md#measured-against-published-baselines); the figures are the
  `parity` rows of `reference/pinned.json`.
- **Three documentation pages led with a comparison that was not like-for-like.** They reported
  this library's defaults against figures produced by a different analysis, at different parameters,
  with a different gain convention and a different rule for repeated terms. Both readings are now
  kept and labelled: the defaults answer *what the library does*, the aligned run answers *is this
  comparable*.
- **A benchmark intercept.** Three "fixed cost" figures in `docs/benchmarks.md` were read as an
  intercept; part of that cost is an `Array.Clear` of the whole ordinal space, and the measurements
  behind the table are not affine in document frequency, which is what an intercept would require.
  The two slopes were re-measured at 100,000 documents; the intercepts were not re-run and the
  correction says so.

## [0.6.0] and earlier

Not recorded here. The tags are the record: `git log v0.6.0..main` for what changed, and the
commit messages carry the measurements.

- **`SearchOptions.Costs` — an opt-in per-query cost sheet, default `null`.** A `SearchCosts`
  instance records what one request cost: the tokens its query was parsed into, and per stage what
  that stage processed and how long it took. `RankedTextSearchEngine` records a `score` row;
  `RerankedTextSearchEngine` records `retrieve` and `rerank:<name>` on top of its inner engine's
  `score`, so a two-stage search reports three rows rather than two.
  It is the third half of a pair the library already had: a trace explains one search per document,
  a telemetry aggregates every search, and neither can say how two configurations compare on the
  same queries one query at a time. A sheet is per request and comes back with the results, so that
  comparison is two columns.
  A scoring stage's item count is **work rather than hits** — every document whose score was
  computed, including the ones that came back zero — which is deliberately not the `candidateCount`
  a telemetry reports. `Windows` is the column no library code fills, and says so in its own
  remarks: a scorer is a pure function of (document, query, index) and is handed no request, so
  window counts come from an engine, a decorator or a caller-side stage that has them in hand. The
  rows are bounded (`Capacity`, `Dropped`, `IsTruncated`) and the sheet is not thread-safe, like
  `SearchTrace`. With no sheet attached nothing is timestamped, built or allocated.
- **`WeightedCompositeScorer` — a scorer built out of scorers, `Σ wᵢ · componentᵢ`, in one pass
  over one candidate set.** For blending scores *inside* one scoring pass, where the weights are the
  only knob and every part is in one scale. That is a different operation from
  `WeightedScoreResultMerger`, which blends scores *across* finished rankings after normalizing
  each list by its own maximum — the right tool for sources whose scores are not commensurable, the
  wrong one for composing one score out of parts of itself, since a per-list maximum makes the blend
  depend on how many documents each list happened to return.
  Weights **may be negative**: that is how a part becomes a penalty, and `WeightedScoreResultMerger`
  refuses them because it blends non-negative normalized similarities. Only non-finite weights are
  rejected. A **zero weight removes** the part and the part is not called at all — because
  `0 × NaN` is `NaN`, so a part answering with a non-finite score must not be able to poison a weight
  saying it does not participate. A non-finite answer from a participating part propagates, so the
  engine rejects the document rather than reporting a score computed from a subset of the parts.
- **`DocumentLengthRatioScorer` — `|D| / avgdl`, the index's own document length over its own
  average.** One for an average document, above one for a long one. At a negative weight inside a
  composite it is a length prior, and it differs from BM25's `b` in kind: `b` damps a query term in
  a document that matched, in proportion to how much that term occurred, whereas this term is a
  property of the document alone — added to every document's score, matching or not, and scaling
  with no term. Two documents that matched identically can therefore be ranked differently by it.
  Used alone it ranks documents by length and nothing else, which is why it is a component and why
  it is not an `ITermOverlapScorer`; for the same reason a composite containing it cannot be one
  either, so a document sharing no query term receives a non-zero total and **can reach the page** —
  keep a matching part's weight above the priors', or compose inside a cascade stage so the
  candidates arrive from a retrieval stage that already decided what matched.
- **`WindowBm25Scorer` — score a document by its best window rather than by its whole text.** For a
  window `w` of width `s`, `Σ_t idf(t) · tf_w(t) · (k1 + 1) / (tf_w(t) + k1)`, and the document's
  score is the best over every window of every requested width. A window is a way of counting term
  frequencies, not a separate indexed unit: the document is returned whole and ranked against other
  documents, and nothing here chunks anything.
  The formula carries **no length normalization**, deliberately. A window's length is its own width
  by construction, so a term's damping inside it is decided by how many times the term occurs in
  those `s` positions and by nothing else — scoring by the best passage makes length stop being what
  ranks the document, and a caller who wants length to count puts it back as a term of its own with a
  weight they chose.
  `includeWholeDocument: true` scores the document as one window, which is BM25 with `b = 0` —
  **exactly**, asserted to the bit over a hand-built corpus, over 500 generated ones and over a
  measured corpus, so a windowed-versus-whole comparison made through this type compares one scorer
  against itself. **Combined with widths it changes nothing at all**, and that is the formula rather
  than a fault: with no length term a term's contribution rises with its frequency, the whole document
  dominates every window term by term, and a maximum over a set containing it can only be itself.
  Measured over 78,800 (query, document) pairs at `k1` = 0, 0.4, 1.5, 2.4 and 13.0 the gap is zero,
  and `WindowBm25ScorerTests` asserts it. **There is no multi-scale sweep to be had from this type**,
  and a fusion whose span set contains the whole document is a global scorer with extra steps.
  It stays an `ITermOverlapScorer`: a document sharing no query term has no position inside any
  window, so its score is `0` and the engine may skip it. It never takes the term-at-a-time
  accumulation pass, which scores by ordinal from a per-term weight and carries no positions — a
  price rather than a defect, and the reason the topology it belongs to is a cascade.
  **The width is the caller's decision, and the corpus's answer is not the same twice.** Measured on
  this type against its own whole-document counterpart — which `includeWholeDocument` makes BM25 at
  `b = 0` — the width chosen on a development split gave **+0.141 nDCG@10, interval [+0.092, +0.189]**
  on a corpus of meeting transcripts, and **+0.003, interval [−0.019, +0.026]** on one of book-length
  narrative, with no width excluding zero. The `b = 0` counterpart is the honest within-family
  comparison and not a strong scorer: against a whole-document BM25 tuned on the same development
  split, the same formula gains +0.035 on the first corpus and loses 0.036 on the second. Tuning
  **both** arms independently — the comparison that actually decides adoption — gives **+0.041,
  interval [+0.006, +0.079]** on the first and **−0.020, interval [−0.041, −0.001]** on the second,
  with both baselines at an interior optimum. Over the 180 windowed configurations swept on the first,
  the median against the tuned baseline is −0.003 and 48 % are positive; on the second, none of the
  180 is positive. So a caller who has already tuned `Bm25Scorer` should expect much less than +0.141,
  and should read one configuration's result as one corpus's result rather than as a property of
  windowing. The harness is outside this
  repository, so none of those figures is reproducible from it —
  [docs/ranking.md](docs/ranking.md#scoring-a-document-by-its-best-window-windowbm25scorer) carries
  them with the protocol, the corpora and the second baseline; `WindowBm25Scorer`'s remarks carry the
  rule and the pointer. Measure the sweep on the corpus you ship, choose the width on a split you then
  do not read, and read it per length band rather than as one average. No latency figure is quoted for
  this type, because none has been measured here.

- **A filtered query now uses the term-at-a-time pass by default.**
  `SearchOptions.AccumulateFilteredQueries` decides, and it now defaults to `true`; set it `false`
  for the previous behaviour. A query carrying `Filters` used to be declined by that pass and
  served by the per-document loop, which scores **every surviving candidate by document id** — one
  id-keyed length lookup plus one per query term. The pass scores by ordinal, as one walk of the
  posting entries that exist, and applies the filter to the ordinals it recorded.


[unreleased]: https://github.com/manuc66/LexiSharp/compare/v0.9.0...HEAD
[0.9.0]: https://github.com/manuc66/LexiSharp/compare/v0.8.0...v0.9.0
[0.8.0]: https://github.com/manuc66/LexiSharp/compare/v0.7.0...v0.8.0
[0.7.0]: https://github.com/manuc66/LexiSharp/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/manuc66/LexiSharp/releases/tag/v0.6.0
