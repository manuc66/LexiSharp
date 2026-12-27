---
title: Allocation and latency benchmarks
nav_order: 12
description: >-
  Allocation and latency measurements from BenchmarkDotNet, with the machine they
  were taken on and the command to reproduce them.
---

# Allocation and latency benchmarks

Numbers on this page come from BenchmarkDotNet runs on a single, aging developer machine —
they are **indicative only**, not a performance claim. Run the suite yourself before drawing
any conclusion about your own corpus and hardware.

## Machine & configuration

```
BenchmarkDotNet v0.14.0, Manjaro Linux
Intel Core i7-4790 CPU 3.60GHz (Haswell), 1 CPU, 8 logical and 4 physical cores
.NET SDK 10.0.111
Runtime: .NET 10.0.11 (X64 RyuJIT AVX2)
Job: default (not ShortRun) — measurements below were collected in a single suite run.
```

## Search (`SearchBenchmarks`)

Fast, non-noisy representative of the search hot path: a 10,000-document, 50-word corpus
(index built once before the loop; `Allocated` is per-query, not the corpus itself):

Host: BenchmarkDotNet v0.14.0, Manjaro Linux, Intel Core i7-8850H CPU 2.60GHz (Coffee Lake),
12 logical cores, .NET SDK 10.0.111, Runtime .NET 10.0.11, DefaultJob — the host named in
[Term-at-a-time scoring](#term-at-a-time-scoring), not the one at the top of this page.

| Method                          | Mean      | Error     | StdDev    | Allocated |
|-------------------------------- |----------:|----------:|----------:|----------:|
| Bm25Search                      |  121.6 µs |  2.38 µs |  2.23 µs |     672 B |
| TfIdfSearch                     |  104.8 µs |  1.58 µs |  1.47 µs |     944 B |
| QueryLikelihoodSearch           | 2,012.7 µs | 31.53 µs | 44.20 µs |   1,127 B |
| BooleanSearch                   | 1,099.6 µs | 21.90 µs | 57.30 µs |     955 B |
| Bm25SearchRunAllQueries         |   861.6 µs |  9.83 µs |  8.72 µs |   3,402 B |

Ranking output of every configuration is verified byte-for-byte against the pre-optimization
engine (`QueryPlanParityTests`, full suite green), so the speedups below come with no quality
trade-off. On the nfcorpus evaluation, all nDCG@10 scores are identical to the pre-optimization
baseline (BM25 0.308, TF-IDF 0.248, Query-Likelihood 0.288, Dense 0.304, hybrids 0.323/0.333).

### Ranking trace (`SearchTrace`) — allocation only, no timing

`SearchTrace` is opt-in through `SearchOptions.Trace` and defaults to `null`. The rows below exist
to price what that null costs, and they were **not** measured on the machine described above — this
run was made on a different host, in a sandbox that hid all but one core and forced
BenchmarkDotNet into `--inProcess`:

```
Intel Core i7-8850H CPU 2.60GHz (Coffee Lake), 1 CPU visible to BDN
Job: ShortRun and MediumRun, --inProcess (a separate process could not be launched)
```

| Variant                           | Allocated per search |
|-----------------------------------|---------------------:|
| `Trace: null` (default)           |             1.34 KB  |
| `TraceSaturated` (at capacity)    |             1.34 KB  |
| `TracePerSearch` (fresh per call) |             1.81 KB  |

**Allocation is the trustworthy column.** It came out identical in every run and at every job: a
saturated trace adds **0 bytes**, and a trace created per search costs **~0.47 KB** — the
`SearchTrace` object plus the backing array for its ten `TraceStep`s. Recording happens on the cut
page rather than per candidate, which is why the cost follows the page size and not the corpus.

**No timing is quoted, and that is a finding rather than an omission.** On this host the *baseline*
`Bm25Search` itself measured anywhere from 1.52 ms to 3.57 ms across identical runs, a 2.3× spread.
BenchmarkDotNet additionally reported bimodal and multimodal distributions on the pre-existing
search benchmarks, not only on the trace ones, and `TracePerSearch` came out *faster* than the
baseline in one run, which is physically impossible. A delta below that spread is not resolvable
here, so quoting one would be invention. Both benchmarks are in `SearchBenchmarks`; running them on
a quiet multi-core machine is what would produce a publishable timing.

The `Search allocation` workflow (`search-allocation.yml`, `workflow_dispatch`) re-measures this on
a second host when you dispatch it, and uploads the raw report with the machine configuration next to
it. **Read only its `Allocated` column.** Allocation is counted in bytes and does not depend on how
fast the host is, so that number travels; the `Mean` column does not. These are Azure VMs shared
between tenants, where host-level contention is a documented source of variance, and the effect
being measured here is a few percent — a shared runner cannot resolve it, and a `Mean` copied from
that artifact into this file would not be a measurement. The workflow gates nothing, deliberately, and
runs on no schedule: it has no committed baseline to compare against and no threshold to trip, so its
reader is a person opening a run.

What *does* gate, deterministically, is `lexisharp verify` in the `core` CI job: it replays this
corpus against the committed baseline and fails the build on any drift in ranking or metrics. No
clock is involved, so there is nothing to be noisy — which is the difference between a benchmark
and a regression test, and the reason behaviour is protected that way rather than by a threshold.

### Merge explanation on a traced hybrid search — allocation, before/after

`HybridTraceBenchmarks` prices the query-level merge step on a two-engine hybrid (2 000 synthetic
documents, `Limit: 10`, lexical + dense, `WeightedScoreResultMerger`). Measured on the host above
with the parent commit compiled in a separate worktree and the two builds **alternated in one
session**:

| Build | `Trace: null` | Traced |
|---|---:|---:|
| parent commit (no explanation) | 60.1 KB | 71.0 KB |
| with the explanation | 60.1 KB | 72.4 KB |

**The untraced path allocates the same bytes, to the byte.** That is the column that matters, and
it is not a timing claim: the explanation is written below the `trace is null` guard in
`RecordMergeStage`, so no line of it runs when nobody asks. The traced path pays **1.4 KB per
search** — one step and one formatted string, against the ten steps recording already writes per
document.

The timing rows are deliberately not reproduced here. On this host two runs of the *same* build for
the same untraced case read 318.8 µs and 325.7 µs (2 %), while the parent build read 314.8 µs —
run-to-run drift larger than the effect, and the machine was shared with another session. The
allocation counter does not have that problem.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- --filter "*HybridTraceBenchmarks*"
```

### Before / after the search optimization pass (the 'after' build is commit 639880e, same env)

| Method                          | Before          | After          | Mean Δ   | Alloc Δ   |
|-------------------------------- |----------------:|---------------:|---------:|----------:|
| Bm25Search                      |  6.923 ms / 4.12 MB |  2.336 ms / 1.33 KB | −66 % | −99.97 % |
| TfIdfSearch                     |  6.239 ms / 4.12 MB |  2.197 ms / 1.3 KB  | −65 % | −99.97 % |
| QueryLikelihoodSearch           |  7.062 ms / 4.12 MB |  3.009 ms / 1.35 KB | −57 % | −99.97 % |
| BooleanSearch                   |  1.922 ms / 1.07 MB |  1.077 ms / 1.19 KB | −44 % | −99.89 % |
| Bm25SearchRunAllQueries         | 47.421 ms / 20.74 MB | 24.283 ms / 6.87 KB | −49 % | −99.97 % |

The three big wins in the pass: a candidate-restricted scoring path for range scorers, a
bounded top-L insertion instead of a full sort, and a per-query plan that hoists corpus
statistics (idf, collection probabilities, average length) out of the per-document loop.

## Where a query's bytes go (`QueryAllocationBreakdownBenchmarks`)

> This table is the baseline before the caller-buffer and window-pooling pass; the current figures
> on a different host are in [Caller-provided result buffer](#caller-provided-result-buffer-outputbufferbenchmarks)
> below. The analysis of the components is kept as the record of where the bytes went.

`SearchBenchmarks` reports one figure per scorer. This class takes that figure apart: each row
isolates one component of a search, so a reduction attempt knows which component to aim at.

Host: BenchmarkDotNet v0.14.0, Manjaro Linux, Intel Core i7-8850H CPU 2.60GHz (Coffee Lake),
12 logical cores, .NET SDK 10.0.111, Runtime .NET 10.0.11, DefaultJob, `MemoryDiagnoser`. The
corpus is the same 10,000 × 50-word one as `SearchBenchmarks` (38-word vocabulary), the query is
"search engine" (two terms), the scorer is `Bm25Scorer`. Read the `Allocated` column only — the
same instruction the rest of this page carries.

| Method                | Allocated |
|-----------------------|----------:|
| `Tokenize`            |    264 B  |
| `TokenizeOneTerm`     |    224 B  |
| `Parse`               |    312 B  |
| `SearchHitLimit1`     |    312 B  |
| `SearchHitLimit10`    |    672 B  |
| `SearchHitLimit100`   |  4,273 B  |
| `SearchMissLimit10`   |    840 B  |
| `SearchPhraseLimit10` |  1,425 B  |
| `SearchLiteralLimit10`|    672 B  |

**Two rows do not reproduce under this diagnoser, and that is a property of the rows rather than
a mystery.** `Tokenize` has read 264 B, 2,308 B and 7,078 B, and `Parse` has read 312 B and 0 B,
for identical code across runs of this class; in the runs where `Allocated` reads 0 the Gen
columns still show allocation happening. Five of the six search rows reproduce byte for byte; the
phrase row has read 1,304 / 1,307 B across runs — read it as ≈1.31 KB.
The values shown are the ones that reproduce, and the tokenizer's split is confirmed by
`TokenizeOneTerm`: 224 B for one term against 264 B for two is 184 B of list plus 40 B a token.

**What the rows say.**

- **The tokenizer and the parser: 312 B through `Parse`.** `TokenizeOneTerm` at 224 B against
  `Tokenize` at 264 B separates the tokenizer's fixed cost from its per-token cost: 184 B for the
  list it builds into and 40 B a token. `Parse` adds the `ParsedQuery` record — 48 B — to that. A
  plain query is scored without either: `ISpanTokenizer.TokenizeNormalized` fills a buffer of
  `NormalizedTerm`s — a slice of the query for a term the query already holds, a materialized string
  for one that folding, stemming or trimming replaced — and the index resolves each slice by span.
  The `Tokenize` and `Parse` rows above describe the string pipeline a caller of those methods
  still pays for; a search pays none of it.
- **The fixed cost: 272 B.** Three page sizes on one query fall on one line — 312 / 672 /
  4,273 B — so everything a query costs before it returns anything is 272 B: the tokenization into
  slices, the query plan, the top window and the per-query markers, not split further here. The
  per-candidate work allocates nothing: the score arrays and the slice buffer are rented and
  returned, so a steady stream of searches allocates nothing after the first few.
- **A returned row: 40 B.** The slope of that line — a window entry of 16 B and a `SearchResult` of
  24, which is a value type and so sits in the page's array rather than behind a reference to an
  object of its own. Of the 656 B a two-term search returns, 400 B is the page of ten: **61 % of the
  figure is the shape of the answer**, not the engine's work. A caller that can take its page into a
  buffer of its own has more left to gain here than any change to the scoring path.
- **The paths price differently.** A query matching nothing takes the candidate path with the string
  tokenizer — it is too rare to amortize the accumulation buffer — and costs 840 B, *more* than the
  672 B of a query that returns a page: the page became the cheap part, and the string path did not.
  A quoted phrase is not a plain query, so it keeps the string path and gates every candidate
  positionally: 1,425 B. `ParseQuerySyntax: false` is plain by construction and costs exactly what
  the parsed one does.

**What is pinned.** `QueryAllocationBreakdownTests` holds the budgets a regression would break: the
tokenizer under 512 B, a two-term search under 2 KB, a returned row under 128 B, a query matching
nothing under 2 KB. A benchmark reports the number; the test refuses to let it come back.

Reproduce:

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- --filter '*QueryAllocationBreakdown*'
```

## Caller-provided result buffer (`OutputBufferBenchmarks`)

`SearchInto` writes the page into a caller-owned `Span<SearchResult>` instead of allocating a
`SearchResult[]` per query. The window buffers (`TopRankedWindow`) are rented from `ArrayPool`
in the same pass, and stop-word filtering stays on the span path instead of falling back to the
string tokenizer.

Host: BenchmarkDotNet v0.15.8, Linux Manjaro Linux, Intel Core i7-4790 CPU 3.60GHz (Haswell),
1 CPU, 8 logical cores, .NET SDK 10.0.403, Runtime .NET 10.0.14, DefaultJob, `MemoryDiagnoser`.
Same 10,000 × 50-word corpus and BM25 scorer as `QueryAllocationBreakdownBenchmarks`; query
"search engine". Read the **Allocated** column only: the L100 timing differed by 13 % between
two runs in the same session while its allocation did not move. The table separates the
list-returning API before the change (same host, `QueryAllocationBreakdownBenchmarks`), the
list-returning API after the window pooling, and `SearchInto` after both changes.

| Scenario (Limit 10 unless noted) | Before `Search` | After `Search` | After `SearchInto` |
|---|---:|---:|---:|
| BM25 hit, Limit 1 | 320 B | 280 B | 232 B |
| BM25 hit, Limit 10 | 680 B | 496 B | 232 B |
| BM25 hit, Limit 100 | 4,280 B | 2,656 B | 232 B |
| Miss, Limit 10 | 848 B | 664 B | 640 B |
| Literal mode (`ParseQuerySyntax: false`) | 680 B | 496 B | 232 B |
| Phrase (`"search engine"`) | 474,952 B | 1,656 B | 1,392 B |
| Stop-word tokenizer, Limit 10 | — | 496 B | 232 B |

**What the numbers say.**

- `SearchInto` is flat across page sizes: 232 B for Limit 1, 10 and 100. A page of 100 costs
  4,280 → 232 B (−94.6 %); the common page of ten costs 680 → 232 B (−65.9 %). The remaining
  232 B was the fixed per-query work (the BM25 span query plan, the accumulator and the window
  object), not the page; pooling those objects took it to zero — see below.
- The list-returning `Search` also improves from the window pooling alone: 680 → 496 B at Limit
  10 and 4,280 → 2,656 B at Limit 100, because the top window no longer allocates its entry array
  per query. Its per-row cost is now 24 B (the result array slot); the window entry is pooled.
- Stop-word removal no longer forces the string path: `HashSet<string>.AlternateLookup<ReadOnlySpan<char>>`
  lets the tokenizer drop stop words from slices. `SearchIntoWithStopWordsLimit10` reads the same
  232 B as the plain query; before that change the same stop-word query measured 536 B with
  `SearchInto` and 800 B with `Search` (same corpus, `GC.GetAllocatedBytesForCurrentThread`). A
  query matching nothing used to take the string path as well; see
  [the absent-term shortcut](#then-the-absent-term-shortcut) below for where it stands now.
- Phrase queries no longer box a position list per candidate and term: 474,952 → 1,656 B with
  `Search`, and 1,392 B with `SearchInto` (−99.7 %). The phrase gate used to call
  `GetTermPositions`, which returned an `ArraySegment<int>` through `IReadOnlyList<int>` — one
  32-byte box per candidate term hit — or materialized `placed.ToArray()` when no flat posting had
  been built yet. `InMemoryTextIndex` now lends the flat position slice as `ReadOnlyMemory<int>`
  through an internal capability, and the phrase matcher reads it without an allocation per
  document. Then `IPhraseCandidateIndex` intersects the phrase terms' flat postings directly
  (anchor on the rarest term, check consecutive positions) and yields only the phrase matches as
  candidates; the remaining gates and scoring are unchanged. That adds 48 B per query for the
  query-local posting array and iterator, and cuts the phrase query mean from 2.11 ms to 0.98 ms.
  The remaining ~1.3 KB is the string query-parser pipeline, not the phrase gate.
- Latency on the Limit 10 row was 147.2 µs before and 146.6–147.2 µs after (default job,
  overlapping confidence intervals). No latency claim is made for Limit 100: the two runs read
  285.5 µs and 322.8 µs for the same allocation, which is host variance rather than an effect.

What is pinned: `QueryAllocationBreakdownTests` keeps the original budgets,
`SearchIntoTests.SearchIntoStaysWithinItsFixedAllocationBudget` pins the 300 B fixed budget and
that the allocation does not grow between one and ten rows, and
`TokenizerNormalizedTests.AStopWordListFiltersNormalizedTermsWithoutMaterializingThem` pins the
span stop-word path.

### Then the per-query objects were pooled (2026-12-16)

The 232 B above was three objects: the `TopRankedWindow` (72 B), the BM25 span plan with its
`double[] idf`, and the `ScoreAccumulator`. All three are now rented from `ConcurrentBag` pools
(their buffers were already `ArrayPool` rentals), and the engine disposes the span plan at the end
of the span pass — every use is synchronous, and a decline returns to a caller that builds its own
string plan. Measured on the same corpus shape with `GC.GetAllocatedBytesForCurrentThread` over
warmed calls, a plain hit through `SearchInto` reads **0 B** at every page size (232 B before),
the list-returning `Search` reads 264 B at `Limit: 10` (the page array itself, 496 B before), and
a miss through `SearchInto` reads 0 B (72 B before — the window object was its whole cost).
`QueryAllocationBreakdownTests.ACallerBufferSearchAllocatesNothingInSteadyState` pins the hit at
64 B so a return to per-query engine objects fails as a budget rather than as a table nobody
re-measures. The dense and sparse engines rent the window the same way, so their fixed costs fall
with it. The query-rewriting decorators (`FuzzyTextSearchEngine`, `CorrectingTextSearchEngine`,
`ReweightingTextSearchEngine`) forward to their inner engine's caller-buffer search with the
rewritten query, so their page is not allocated either; the decorators that fuse or re-rank
candidate lists internally (`TransformingTextSearchEngine`, `ReformulatingTextSearchEngine`,
`FeedbackAwareTextSearchEngine`, `BoostedTextSearchEngine`, `RerankedTextSearchEngine`,
`HybridTextSearchEngine`) keep the default implementation, because their pipelines materialize
candidate lists regardless and a caller-buffer page would save only the final array.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- --filter '*OutputBufferBenchmarks*'
```

### Then quoted and operator queries stopped building tokenizer lists (2026-12-19)

The plain query path already resolves normalized terms as spans of the query. The parser now uses
the same `ISpanTokenizer.TokenizeNormalized` path for quoted phrases and free segments: only the
strings the `ParsedQuery` result must carry are materialized, the intermediate `List<string>` a
tokenizer call built is gone, a single phrase reuses its term array as `AllTerms`, and the operator
parser allocates its free/required/prohibited/phrase/expansion lists and scope state only when an
atom lands in them. The tokenizer's ordinary path remains the fallback for analyses that decline the
span contract (stemmer, n-grams, joiners, possessives).

Corpus and query shapes of `QueryAllocationBreakdownBenchmarks` (10,000 × 50 words, BM25,
`SearchInto` with `Limit: 10`), `GC.GetAllocatedBytesForCurrentThread` warm; bytes per call:

| Query | `Parse` before | `Parse` after | `SearchInto` before | `SearchInto` after |
|---|---:|---:|---:|---:|
| plain `search engine` | 392 B | **248 B** | 0 B | 0 B |
| phrase `"search engine"` | 552 B | **280 B** | 856 B | **576 B** |
| phrase + free `"search engine" ranking` | 848 B | **400 B** | 1,160 B | **704 B** |
| two phrases `"search engine" "index query"` | 1,000 B | **480 B** | 1,320 B | **792 B** |
| required `+needleterm` | 960 B | **296 B** | 1,233 B | **544 B** |
| prohibited `-needleterm` | 928 B | **296 B** | 1,024 B | **392 B** |
| mix `+search -engine` | 1,232 B | **448 B** | 1,480 B | **696 B** |
| prefix `needle*` | 968 B | **368 B** | 2,464 B | **1,883 B** |

`QueryAllocationBreakdownTests.PhraseAndOperatorParsingStayWithinTheirBudgets` pins the quoted and
operator parser rows at 420 B a parse.

### Then the absent-term shortcut

A query none of whose terms the vocabulary holds cannot match a document, yet it used to be the
*most* expensive shape in the table: too rare to reach the accumulation floor, the span pass
declined, and the string pipeline ran — tokenizer, `ParsedQuery`, materialized term strings — to
fold postings that do not exist. The span pass now answers it from the document frequencies it has
already read, before the plan is built and before the parser is consulted. It is still a query: the
cost sheet keeps its token count and its `score` stage, with zero documents scored.

Host: Intel Core i7-4790, .NET SDK 10.0.403, Runtime .NET 10.0.14, BenchmarkDotNet DefaultJob,
`MemoryDiagnoser`; same 10,000 × 50-word corpus and BM25 scorer, query `quokka wombat`. The
`Before` figures are the rows above, measured on the same corpus.

| Row | Before | After |
|---|---:|---:|
| `QueryAllocationBreakdownBenchmarks.SearchMissLimit10` | 664 B | **96 B** |
| `OutputBufferBenchmarks.SearchIntoMissLimit10` | 640 B | **72 B** |

The remaining 72 B with `SearchInto` was the `TopRankedWindow` object — the last per-query
allocation on the plain path, pooled on 2026-12-16 (see above), which took the miss to 0 B — and
the 24 B that separates it from `Search` is the page array. The
latency of the shortcut is measurable where the allocation figure alone would not say whether the
work was skipped: same host, `SearchInto` on the miss, warm, minimum of seven 50,000-iteration
rounds in three interleaved processes a side — **632–706 ns → 270–287 ns** per miss, ranges that do
not overlap.

`AbsentTermQueryTests` pins the answer (an empty page, the query's tokens and one empty `score`
stage) and that one known term is still enough to rank; the miss budget in
`QueryAllocationBreakdownTests` drops from the shared 880 B to 160 B.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- --filter '*QueryAllocationBreakdownBenchmarks.SearchMissLimit10*' '*OutputBufferBenchmarks.SearchIntoMissLimit10*'
```

### The embedding-backed engines, and the syntax gate every engine pays for

`InMemoryVectorSearchEngine` and `SparseTextSearchEngine` override `SearchInto` too. Their figures
below come from `GC.GetAllocatedBytesForCurrentThread` rather than BenchmarkDotNet — warm, 1,000
iterations, `Limit: 10`, a four-document dense corpus read from a warm query cache and, at the
first two sparse rows, a three-document one re-embedded on every call — so read them as a
comparison of shapes, not as a table to quote against the one above.

| Engine | `Search` | `SearchInto(string)` | `SearchInto(span)` |
|---|---:|---:|---:|
| Dense, before | 576 B | 456 B | 504 B |
| Dense, after | **192 B** | **72 B** | **72 B** |
| Dense, pooled window (2026-12-16) | **120 B** | **0 B** | **0 B** |
| Sparse, before | 1,048 B | 904 B | 928 B |
| Sparse, after | **736 B** | **592 B** | **616 B** |
| Sparse, pooled + cached (2026-12-16) | **144 B** | **0 B** | **0 B** |

Two changes, one cause. `QuerySyntax.EnsureSupported` used to parse the query — tokenizer, term list,
`ParsedQuery` — to discover that a plain query uses none of the syntax it is asked about; it now
returns as soon as `QueryParser.IsPlain` says there is nothing to find, which is the 312 B `Parse`
row from the breakdown table above leaving every plain query on every engine, `Search` and
`SearchAsync` included, not just the caller-buffer overload. The dense engine then reads its query
cache through `Dictionary<string, float[]>.AlternateLookup<ReadOnlySpan<char>>`, so a slice query
served from it is never materialized; a query that has to be embedded still becomes a string,
because `IEmbeddingProvider` takes one. At that measurement the sparse span overload stayed 24 B
above its string twin (`ISparseEmbeddingProvider` takes a `string`, and the slice was materialized
on every call). Since 2026-12-16 the sparse engine memoizes query embeddings exactly as the dense
one does — bounded at 64, cleared when full and on every mutation, read through
`AlternateLookup<ReadOnlySpan<char>>` — so a repeated query is embedded once and a span query
served from the cache materializes nothing; its window resolvers are held as fields rather than
method-group conversions, and the fold enumerates a concrete `Dictionary<string, float>` by value
instead of boxing the interface enumerator. That is the last row of the table: both engines read
**0 B** in steady state through either `SearchInto` overload, and `SearchIntoSparseDenseTests`
pins the sparse budget at 128 B beside the dense one's 200 B.

Reproduce with the same counters: `GC.GetAllocatedBytesForCurrentThread` around a warmed call, on
a corpus small enough that the scan is not what is being read. `SearchIntoSparseDenseTests` pins the
dense engine's fixed cost so a return to the parser shows up as a failed budget rather than as a
table nobody re-measures.

## Search throughput (`throughput` lane): plain vs phrase at 1, 4 and 8 callers

The allocation reduction is not only a memory figure: on a phrase query the old 475 KB per search
dominated the GC under concurrent load. `SearchThroughputLane` issues one shared
`RankedTextSearchEngine` from 1, 4 and 8 dedicated threads (barrier between a 700 ms warm-up and a
1,500 ms measurement; 2 runs per row; 10,000 × 50 corpus, BM25, `Limit: 10`) for `"search engine"`
and for `"\"search engine\""`. Both builds run the same lane on the same host.

Host: Intel Core i7-4790, 8 logical processors, Manjaro Linux, .NET 10.0.14.

| Build | Query | Allocation/search | 1 caller | 4 callers | 8 callers |
|---|---|---:|---:|---:|---:|
| `849ec27` (before) | plain | 680 B | 6,775 /s | 24,672 /s | 26,720 /s |
| after | plain | 496 B | 6,771 /s | 24,762 /s | 26,005 /s |
| `849ec27` (before) | phrase | 474,952 B | 384 /s | 1,271 /s | 1,654 /s |
| after | phrase | 1,608 B | 473 /s | 1,587 /s | 2,130 /s |

**What it says.** Plain queries are CPU-bound at this scale — the 184 B/search saved by window
pooling is below the noise of the throughput columns. Phrase queries gain **+23 % at one caller,
+25 % at four and +29 % at eight** from the allocation fix alone: the old allocation rate at eight
callers was roughly 0.8 GB/s, which the reduction to 1.6 KB removes. The throughput loop is a
stopwatch, not a BenchmarkDotNet report; read the medians with the per-run ranges from the lane
output, and read allocation as the deterministic column.

### Then the phrase candidate intersection

On top of that fix, `IPhraseCandidateIndex` intersects the phrase postings and enumerates only the
matching documents; the remaining gates and scoring still run unchanged. Interleaved runs of the
same lane against `a1408bf` (the allocation fix alone) on the same host:

| Build | Query allocation | Callers | Before (`a1408bf`) | After | Ratio |
|---|---:|---:|---:|---:|---:|
| after | 1,608 → 1,656 B | 1 | 325–350 /s | 986–1,059 /s | ≈ 3.0× |
| after | 1,608 → 1,656 B | 4 | 1,495–1,618 /s | 3,938–4,109 /s | ≈ 2.6× |
| after | 1,608 → 1,656 B | 8 | 1,824–1,890 /s | 5,391–5,419 /s | ≈ 2.9× |

Measured end to end against `849ec27`: phrase throughput moves from 384 / 1,271 / 1,654 /s to
roughly 1,022 / 4,023 / 5,405 /s at 1 / 4 / 8 callers, about 2.7–3.3×. The 48 B allocation rise is
the query-local flat-posting array and iterator; it is not a throughput cost and is far below the
page the caller can avoid with `SearchInto`.

Reproduce:

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- throughput --runs 2
```

## Index building (`IndexBenchmarks`)

Building an `InMemoryTextIndex` from scratch, 50 words per document. Gen0/Gen1/Gen2 columns
are GC collection counts per 1,000 operations (BenchmarkDotNet convention):

| Method                            | DocumentCount | WordsPerDocument | Mean      | Error    | StdDev   | Gen0      | Gen1      | Gen2     | Allocated |
|---------------------------------- |-------------- |----------------- |----------:|---------:|---------:|----------:|----------:|---------:|----------:|
| BuildInvertedIndex                | 1000          | 50               |  10.30 ms | 0.200 ms | 0.280 ms |  265.6250 |  171.8750 |        - |   6.63 MB |
| BuildIndexWithStopWordsAndStemmer | 1000          | 50               |  10.89 ms | 0.217 ms | 0.468 ms |  265.6250 |  171.8750 |        - |   6.67 MB |
| BuildInvertedIndex                | 10000         | 50               | 167.31 ms | 3.331 ms | 4.882 ms | 1500.0000 | 1250.0000 | 500.0000 |  64.94 MB |
| BuildIndexWithStopWordsAndStemmer | 10000         | 50               | 164.42 ms | 3.224 ms | 5.207 ms | 1750.0000 | 1500.0000 | 750.0000 |  65.34 MB |

Read at this scale (roughly): a 10k-document, 50-word corpus indexes in ~0.16 s and allocates
~65 MB in the process. Nothing is claimed here about larger corpora, search latency under
load, or memory behavior beyond a single run.

## Second pass: SIMD, shared term instances, bounded windows

Same machine, same corpus as above. **Method matters more than usual here.** The host drifts by
±10–16 % between process launches, so "7 rounds of A, then 7 rounds of B" produced a
confident-looking +10 % regression on BM25 that a three-way interleaved run in a single session
showed was noise. Every timing row below comes from binaries alternated **within** one loop, and
the byte counts are the load-bearing evidence, because they do not depend on the clock.

| What                             | Baseline   | After     | Delta      |
|----------------------------------|-----------:|----------:|-----------:|
| Dense search, 10k docs × 384-dim |  5,728 µs  |  1,257 µs | **−78 %** |
| Dense search allocation          | 424,568 B  |   3,008 B | **−99.3 %** |
| `InMemoryTextIndex` retained     |  58.91 MB  |  40.88 MB | **−30.6 %** |
| Index build, retained            |  52.08 MB  |  35.85 MB | **−31.2 %** |
| Index build, allocated           |  82.58 MB  |  86.93 MB | +5.3 %     |
| Index build, time                |   ~160 ms  |   ~159 ms | no change  |
| BM25 search allocation           |   1,360 B  |   1,280 B | −5.9 %     |
| BM25 search time                 |  ~2.9 ms   |  ~2.9 ms  | no change  |
| Naive Bayes `Predict`            |   9.5 µs   |   7.2 µs  | −24 %      |
| Naive Bayes `Predict` allocation |   2,385 B  |   2,505 B | +5.0 %     |

**Dense search, 4.5×.** `VectorSimilarity` runs on `Vector<float>` (AVX2/AVX-512 where the host
has it) with two independent accumulator chains, and the engine computes each document's squared
norm once at insert time, so a scan costs a dot product per document instead of a dot product
plus two norm accumulations. Vectors live in one contiguous dimension-strided block, so a scan
walks memory linearly rather than a dictionary entry per document. The page is cut by a bounded
worst-first window rather than materializing and sorting every document that scored above zero,
which is where the 99.3 % allocation drop comes from: the old path built a `SearchResult` for all
10,000 documents and a LINQ sort chain on top, to return 10 rows. The worst "after" sample
(2,206 µs) still beats the best "baseline" sample (4,900 µs), so the distributions do not overlap.

**Index size, −31 %.** The tokenizer allocates a fresh string per token occurrence, so an index
built straight from it holds one string object per *token* — 500,000 objects to represent 38
distinct words on this corpus. `InMemoryTextIndex` keeps one instance per term in its posting list
and rewrites each occurrence to it, so the corpus holds a vocabulary. It costs no extra hashing,
because resolving a term to its posting list is a required lookup anyway; the shared instance rides
along. Build allocation rises 5.3 % (a second, exactly-sized token list per document) and build
time is unchanged within this host's resolution.

**Lexical search: unchanged, and that is a measurement rather than an absence of one.** The pass
touched the scoring path only through the shared top-L window. It allocates 5.9 % less per search
and, timed, is indistinguishable from the baseline in a three-way interleaved run (minima
2,920 / 2,945 / 2,877 µs for baseline / with-window / with-window-reverted). The third build
exists to make that check falsifiable.

**Naive Bayes, −24 %.** The per-token idf weight and vocabulary flag were a dictionary lookup per
(class, token) pair, recomputed once per class inside the scoring loop. They are resolved once per
prediction into a single array, and the corpus count is materialized only when `Complement` is on,
so a default model pays for one array rather than five. Costs 5 % more allocation.

**The vocabulary membership lookup is unconditional.** Making it conditional on
`SkipOutOfVocabularyTokens` is wrong — `IdfWeight` reads the document-frequency table and needs the
answer whatever the options say, so an out-of-vocabulary query term would throw
`KeyNotFoundException` on any model with a non-default `IdfMode`. Membership is resolved
unconditionally and the flag array is only materialized when `SkipOutOfVocabularyTokens` is on. The
cost is one `TryGetValue` per query
token, and it is **not** measurable above noise on this host: 7 interleaved rounds of 40 000
`PredictBest` calls give 2.025 / 2.034 / 2.047 µs per call with the lookup against
1.911 / 2.046 / 2.015 µs without, i.e. overlapping. The −24 % stands; treat the per-token
lookup as free, because that is how it measured, not because it was argued to be.

Behaviour is unchanged: the full test suite passes and `lexisharp verify` reports 132 unchanged,
0 changed against the golden master. The `VectorSimilarity` kernels change the summation order,
which the existing property tests cover with their tolerances (1e-6 symmetric, 1e-3
scale-invariant).

### Candidate enumeration (`CandidateSearchBenchmarks`)

`SearchBenchmarks` cannot see this path. Its corpus is 38 words, so every term lands in ~74% of
documents, the summed document frequencies exceed half the corpus, and the engine's own cost
comparison concludes that scanning beats enumerating — so it scans. That makes those rows blind to
candidate generation, which is the path real queries take because real queries are made of rarer
words. `CandidateSearchBenchmarks` runs on a Zipf corpus (10,000 × 50 words, 30,000 terms, s = 1.07)
and queries the tail.

Before/after the unordered-candidate change, **min of 5 runs per side**, two binaries alternated
within one loop (`--job short --inProcess`), 12 logical cpus, load average 2.1–5.1 throughout:

| Method        | A: ordered | B: unordered | Ratio  | Allocated A / B |
|---------------|-----------:|-------------:|-------:|----------------:|
| `OneTerm`     |     385 ns |       395 ns |   1.0×  |    832 B / 832 B |
| `TwoTerms`    | 153,342 ns |       722 ns | **212×** |  1,161 B / 1,152 B |
| `ThreeTerms`  | 158,473 ns |       846 ns | **187×** |  1,217 B / 1,208 B |

The two distributions do not come close to touching: the worst A sample (168,218 ns) is 163× the
best B sample (1,027 ns).

`OneTerm` is the control, and it is the row that makes the other two trustworthy. With one query
term the engine takes *the same code path in both builds* — a single posting list already comes out
in corpus order, so there is no union and no ordering pass to skip — and the two sides differ by
10 ns, ~2.5%. That is the harness's resolution floor on this host, and it is the same order as the
`OneTerm` difference, so `OneTerm` is reported as unchanged rather than as a 2.5% regression.

**What the change is.** `ICandidateIndex.GetCandidateDocuments` documents that its result is in
corpus order, and honouring that costs a walk of the *entire* corpus after the union of the posting
lists — O(corpus) however few documents matched. A 3-term query whose candidate set is 2 documents
out of 10,000 still pays for 10,000 documents. The engine asks for the set through an internal
`IUnorderedCandidateIndex` capability, and the walk is gone. The public method keeps its documented
order, so this is the engine declining to pay for it, not the contract being narrowed.

This is safe because the ranking order is total and does not depend on candidate order:
`TopRankedWindow` orders by score descending with ties broken by ordinal document id — documented, and
checked by `CandidateEnumerationOrderTests`, which builds a corpus of 100
documents that all score *exactly* the same and runs the query twice, with the candidates handed
back ascending and then descending, asserting the two pages are identical — comparing the two runs
rather than asserting the expected ids, because a window that is order-dependent can still get the
right ids for one particular order (a « keep the last N offered » window returns the ten smallest
ids descending and the ten largest ascending, so a single-order assertion passes on half the broken
implementations). Three mutations were run against the suite and each is caught: removing the id
tie-break (4 tests fail), sending the engine back to the ordered path (1 fails), and dropping
documents from the unordered union (5 fail).

**This is a time win, not an allocation win** — the table's last column is essentially flat, because
the removed pass was enumerating an existing dictionary and allocated nothing. The `Allocated`
column being the load-bearing evidence elsewhere on this page does not apply here. Note also that
the *baseline* `SearchBenchmarks` numbers earlier on this page remain valid and unaffected: that
corpus never entered the candidate path.

### Term-at-a-time scoring

The 20× in the last subsection of this section — a 2-term query over the 38-word corpus — sits in a
regime real queries never enter, which is why the corpus here is a Zipf distribution rather than the
38-word one at the top of the page. The ratio itself is real.

**Host.** Different from the one named at the top of this page, and every number in this section
comes from it — nothing here is comparable with a table above:

```
BenchmarkDotNet v0.14.0, Manjaro Linux
Intel Core i7-8850H CPU @ 2.60GHz (Coffee Lake), 12 logical cores
.NET SDK 10.0.111 · Runtime: .NET 10.0.11 (X64 RyuJIT AVX2)
Job: default (ShortRun where stated)
```

Each before/after pair is **two BDN processes run back-to-back on this host**, which is what makes
the ratio meaningful: the two sides share a machine state, and neither absolute figure is
comparable with anything else on this page.

**What the change is.** Every range scorer was document-at-a-time: `Bm25QueryPlan.Score` asks
`index.TermFrequency(documentId, term)` for each (document, term) pair, and that is two
string-dictionary lookups — one to resolve the term's posting list, one to resolve the document
inside it. With `m` terms over `n` candidates that is `2·m·n` string hashes, and the term half of it
is the same lookup repeated for the same `m` values on every one of the `n` documents.

A scorer whose score decomposes into a per-term contribution depending on nothing but that
document's **term frequency and length** folds the inverted lists straight into an
ordinal-indexed score buffer: one walk of each term's postings, no id hashed anywhere. BM25,
BM25+, BM25L and TF-IDF qualify. BM25F (per-field geometry) and query likelihood (a `log P(t|d)`
term for documents that do *not* contain the query term) do not, and keep the per-document loop.

Three things make the two loops produce the *same doubles* rather than merely the same ranking —
which matters because `TopRankedWindow` breaks ties with `==` on the score, so a last-bit difference
reorders the page:

- Terms are folded in **query order**, one posting list at a time, so each document's contributions
  are summed in the order the per-document loop summed them. IEEE-754 addition is deterministic
  given an order, so the sums come out bit-identical.
- `QueryPlanParityTests` asserts that for 10 scorer configurations × 5 queries, and
  `Engine_ResultsAreIdenticalWhicheverScoringPathItTakes` asserts it again through the public
  surface, page for page, on a corpus deliberately full of exact ties.
- The accumulator's buffers come from `ArrayPool`, which is a **process-wide** pool, so the
  recorded-flags array is cleared on rent. Skipping that clear made the suite fail
  *intermittently* — different tests on different runs of the parallel suite, all passing in
  isolation. It is the kind of defect a benchmark would never surface, and
  `ScoreAccumulatorTests` pins it: remove the clear and that test fails, `Count` 0 against 512.

**Search, head terms** (`CandidateSearchBenchmarks`, Zipf 10,000 × 50 words, s = 1.07). This is
the representative table: a real term distribution, and the three head rows are the ones that
exercise the regime the 38-word corpus cannot reach, because there every term lands in ~74 % of
documents — analytically (37/38)^50 ≈ 0.264 — and the engine full-scans instead of enumerating. That
74 % is inherited from the existing benchmark comments, not re-measured here, and it is the number
the next table below is *not* about.

| Method           | Before      | After       | Speedup | Allocated before / after |
|------------------|------------:|------------:|--------:|-------------------------:|
| `OneTerm`        |    385.8 ns |    370.0 ns |   1.04× |     832 B / 848 B |
| `TwoTerms`       |    700.2 ns |    695.7 ns |   1.01× |   1,152 B / 1,152 B |
| `ThreeTerms`     |    813.2 ns |    783.7 ns |   1.04× |   1,208 B / 1,208 B |
| `HeadTerm`       |  919,532 ns |  121,631 ns |  **7.6×** |   1,217 B / 1,224 B |
| `TwoHeadTerms`   | 1,393,805 ns |  171,087 ns |  **8.1×** |   1,267 B / 1,272 B |
| `ThreeHeadTerms` | 2,949,926 ns |  190,469 ns | **15.5×** |   1,313 B / 1,320 B |

The three tail rows are at parity — slightly faster, in fact — and that is the point of them: they
are the queries the new loop is *not* meant to win, and it does not cost them anything measurable.
The `+16 B` on `OneTerm` is the only cost measured anywhere in this section and **its cause is not
identified**.

**What is verified about these figures, and what is not.** The query plan receives the raw term list
rather than the deduplicated one, so that a repeated query term reaches the scorer (see
`QueryTermWeighting`); every timing in the table above was taken before that change. The `Allocated`
column reproduces **byte for byte** on all six rows — 848 / 1,152 / 1,208 / 1,224 / 1,272 / 1,320 B —
which is what the reasoning predicts: `TermDeduplicator.Distinct` returns its input when it can prove
there is no duplicate, and none of these six queries repeats a term, so the plan receives the same
terms in the same order.

The **timings are not claimed to describe the current build.** A fresh run would not validate the
numbers above, it would replace them: the drift between two runs of the same code on this host is
larger than the effect a re-measurement is looking for, so validating a figure requires measuring
before and after in one session. What is claimed instead is narrower and
checked: the scored path is identical, not merely similar. Scoring the same eight queries against the
two builds — repetitions up to forty — gives **bit-identical** scores in round-trippable form, and
the golden master is unchanged at 132 rankings with no tie reordering.

**The speedup tracks the cost of the per-document loop, not the query's rarity as such.** Per unit
of work: the document-at-a-time loop costs ~96 ns per document it scores (one `DocumentLength`
hash plus one `TermFrequency` per query term, each a string hash), and the term-at-a-time pass
costs ~13 ns per posting entry. That ~7× slope is the mechanism; the ratio reaches 10-15× at the
head because the term-at-a-time path's fixed cost — clearing a corpus-sized buffer — has stopped
mattering by then, and is *below* 1× at df = 1 for the same reason. So a query that takes 200 ns does
not gain, and a query that takes 1.6 ms does, which is a different and more useful statement than
« it helps if your traffic has frequent terms ».

**Search, the degenerate corpus** (`SearchBenchmarks`, 38 words, so every row walks 10,000
documents). Quoted second and read as the upper bound it is: a corpus where *every* term is a head
term is not a distribution any real query log resembles.

| Method                    | Before      | After       | Speedup |
|---------------------------|------------:|------------:|--------:|
| `Bm25Search`              |  1,629.1 µs |    152.4 µs | **10.7×** |
| `TfIdfSearch`             |  1,265.4 µs |    135.1 µs |  **9.4×** |
| `QueryLikelihoodSearch`   |  2,139.2 µs |  1,848.5 µs |   1.16× |
| `BooleanSearch`           |    864.8 µs |    862.0 µs |   1.00× |
| `Bm25SearchRunAllQueries` | 14,656.8 µs |  1,022.3 µs | **14.3×** |
| `TraceSaturated`          |  1,504.1 µs |    151.1 µs |  **9.9×** |
| `TracePerSearch`          |  1,417.0 µs |    161.5 µs |  **8.8×** |

The two control rows are `QueryLikelihoodSearch` and `BooleanSearch`: neither scorer has a
separable per-term contribution, so neither takes the new loop, and **neither is claimed as a
result**. `BooleanSearch` is at parity within this host's run-to-run noise — three runs each side
gave 1,023 / 1,010 / 960 µs after and 1,042 / 1,044 / 1,349 µs before, so the distributions
overlap almost entirely. `QueryLikelihoodSearch`'s 1.16× is **most likely noise too**: no mechanism
for a real gain on that path has been identified, and the index changes make its per-document work
marginally *heavier*, not lighter (one extra array read for `DocumentLength`). It was **not** at
parity on the first attempt of the change, when the posting lists were keyed on a document object
and cost that path a third dictionary probe: measured 1,714 µs against a 1,073 µs baseline. The
`Allocated` column is identical to the byte on both sides for all four trace rows, so the
`SearchTrace` cost pinned above is untouched.

**How much of the gain is the loop inversion, and how much is the index restructuring?** Answered
above, in the 2×2 table that follows the crossover: the restructuring is neutral on the path it does
not accelerate, and the loop is the whole of the win.

**Why the tail rows are flat.** The pass clears a buffer sized to the corpus before it scores
anything, so it has a fixed cost the per-document loop does not have. `ScoringPathBenchmarks`
measures the crossover by running both loops over the same query through the public surface — a
metadata filter that passes every document is one of the two conditions that send a query down the
per-document loop, and it changes nothing else (ShortRun, so read the direction, not the last
digit):

| Target df | Term-at-a-time | Per-document | Ratio |
|----------:|---------------:|-------------:|------:|
|         1 |        355.6 ns |      357.0 ns |  1.00× |
|         4 |        645.8 ns |      666.2 ns |  0.97× |
|        16 |      1,402.7 ns |    1,884.6 ns |  1.34× |
|        64 |      2,337.1 ns |    5,930.2 ns |  2.54× |
|       256 |      6,862.1 ns |   23,217.5 ns |  3.38× |
|     1,024 |     17,103.4 ns |  102,627.3 ns |  6.00× |
|     4,096 |     56,140.6 ns |  443,565.8 ns |  7.90× |
|     9,525 |    120,129.6 ns |  935,566.9 ns |  7.79× |

Read the direction, not the last digit: this is a ShortRun, and the per-document row's confidence
interval is tens of microseconds wide at the bottom of the table. The shape is what carries the
claim.

**And the same crossover, at three corpus sizes** — the question the table above cannot answer,
because it only ever measured 10,000 documents. Zipf corpora of 10,000 / 100,000 / 1,000,000
documents, streamed so the document array is never resident alongside the index, min of N in one
process, both loops over the same query:

| corpus | resident | fixed cost | per posting entry | per candidate scored | break-even | threshold |
|------:|---------:|-----------:|------------------:|---------------------:|-----------:|----------:|
|   10,000 |   ~41 MB |    0.5 µs |           12.8 ns |                96 ns |      ≈ 6 |         8 |
|  100,000 |  725 MB |      1 µs |           11.5 ns |               245 ns |      ≈ 4 |         8 |
| 1,000,000 | 7,083 MB |   16.1 µs |           12.6 ns |               295 ns |     ≈ 57 |        50 |

**Correction, and the `fixed cost` column is the shaky one.** The pass opens with an
`Array.Clear` of the whole ordinal space — `ScoreAccumulator.Rent(index.OrdinalSpace)` — so
part of that fixed cost is a `memset` whose length is the corpus. Timed on its own, on a
pooled array of that size (best of 7 rounds of 400, this host):

| ordinal space | `Array.Clear`, measured alone | against the `fixed cost` above |
|---------------:|------------------------------:|--------------------------------:|
|         10,000 |                      196 ns |                            0.5 µs |
|        100,000 |                     2.35 µs |                              1 µs |
|       1,000,000 |                    18.5 µs |                           16.1 µs |

At 10,000 documents the two are consistent: a 196 ns clear sits inside a 0.5 µs fixed cost.
At 100,000 the clear alone is **2.3× the whole recorded fixed cost**, and at 1,000,000 it
exceeds it. So the column cannot be read as an end-to-end intercept at the two larger sizes,
and this re-measurement does not say which number is wrong — the clear here is timed in a
tight loop with the array hot in cache, which is the friendliest possible condition for it.

A second reason to distrust the column: the measurements behind it are **not affine in
document frequency**, so an intercept is not well defined in the first place. Re-running the
100,000-document probe and fitting its own output (the `df = 2` row excluded, because the
threshold there is 8 and the engine takes the per-document path at `df = 2`) gives a
worst-case residual of **21.9 µs** on the term-at-a-time row and an intercept of **−122 µs**
on the per-document row. What *does* survive the re-run are the two slopes — 11.6 ns per
posting entry and 255 ns per candidate scored, against the 11.5 and 245 recorded — because
a slope is what a wide-range fit can still get right when the intercept cannot. The `break-even`
column inherits the same weakness, since it is read off the crossing of two fitted lines.

**What this section does not claim to have verified:** the 10,000 and 1,000,000 rows of the
table above. Only 100,000 documents was re-measured, because the probe needs roughly 11 GB
and the host had 7 GB free.

Two results here, and the second one is the more useful:

- **The new pass's per-entry cost is flat** — 12.8 / 11.5 / 12.6 ns across two orders of magnitude —
  while the old loop's per-candidate cost *triples*, 96 → 245 → 295 ns, as the postings
  dictionaries outgrow the cache. That is the mechanism behind the whole section: the win grows
  with corpus size instead of being a constant, and it is a cache effect, not an algorithmic one.
- **The break-even barely moves** (6 / 4 / 57), so the fixed cost is *not* what should set the
  threshold. Scaling the threshold on the fixed cost alone gives 9 / 97 / 976 and hands back a
  **1.2-2.4× win at two of the three scales**. The divisor is 20,000, fitted to the three measured
  crossings, which gives 8 / 8 / 50.

At 1,000,000 documents the effect is unmistakable, and this is the scale where the change stops
being a throughput win and becomes a latency one — the 38-word and Zipf tables at the top of this
section are both 10,000-document numbers, where the whole search already fitted in a millisecond:

| 1,000,000 documents, Zipf | term-at-a-time | per-document | ratio |
|---|---:|---:|---:|
| one term, df 70 |       28 µs |      25 µs |  0.91× |
| one term, df 256 |       44 µs |      89 µs |  2.01× |
| one term, df 1,000 |    141 µs |     356 µs |  2.52× |
| one term, df 10,035 |   309 µs |   3,898 µs | 12.60× |
| one term, df 99,254 | 1,998 µs |  37,426 µs | 18.73× |
| one term, df 496,842 | 6,064 µs | 145,827 µs | 24.05× |
| **three mixed terms** | **11,215 µs** | **328,717 µs** | **29.3×** |

The three-mixed-terms row is the shape a real query has, and **11.2 ms against 328.7 ms** is the
number that decides the question this section opened with: at a million documents the old path
crosses into latency a user can feel, and the new one does not.

Two honest limits on the 1,000,000 row. The vocabulary is held at 30,000 terms while the corpus
grows, so the tail gets *thicker* with scale — the rarest term is in 70 documents, not 1 — and a
longer tail at the same corpus size is not what was measured. And below df ≈ 57 the two paths are
within 10 % of each other, which is why the threshold is set where it is rather than at 1.

**What is still not measured:** anything above a million documents. Extrapolating the fixed cost
alone would put a 10-million-document crossing near 400, and the divisor encodes that direction —
but at that size the per-candidate cost is the quantity with the least evidence behind it, and it
is the one that sets the crossing.

**How much of the gain is the loop inversion, and how much is the index restructuring?** The
restructuring is worth separating, because it is not a free enabler. All three available cells,
same corpus, `ScoringPathBenchmarks` in both builds so the per-document row is the same query on
each side:

| df 9,525, 1 term | old index | new index |
|---|---:|---:|
| **document-at-a-time** |   910,206 ns | 935,567 ns (1.03×, i.e. noise) |
| **term-at-a-time** | did not exist | 120,130 ns |

So the restructuring is **neutral** on the path it does not accelerate, and the term-at-a-time pass
is **7.8×** against that same path on the same index — which means essentially the whole 7.6×
end-to-end is the loop, not the storage.

That 1.03× is worth a note, because a version of this measurement read 1.31× *slower*. The per-document
row was allocating 321 KB per search, 288 KB of it a per-candidate enumerator (the `PassesFilters`
defect below), and the resulting garbage-collection pressure was being charged to the loop as if it
were work. **A time number measured on a path that allocates a quarter of a megabyte per call is a
measurement of the allocator**, and "the restructuring costs 31%" should be read as "the restructuring
exposed an allocation bug".

**A pre-existing allocation bug, found by that measurement.** `SearchOptions.PassesFilters` is called
once per candidate document — on a filtered full scan, once per document in the corpus. It walked the
filter list with a `foreach` over an `IReadOnlyList<MetadataFilter>`, so the enumerator was resolved
*through the interface* and heap-allocated on every call. The comment sitting next to that loop
explained that a LINQ `All()` had been avoided because it would allocate an enumerator per candidate;
the `foreach` it annotated allocated one per candidate anyway. Measured on a 10,000-document corpus
with one filter that rejects nothing: **288,072 bytes per search before, 72 after** — and the same
search without a filter allocates 1,224. This is not caused by the scoring work and is present in the
pre-change build. `FilteredSearchAllocationTests` pins it with an allocation assertion (reverting the
loop makes it fail at 317,587 bytes per query) rather than a stopwatch, because that is the property
that regressed.

**What it costs.** Index building is at parity (`IndexBenchmarks`, before / after on this host):

| Method                            | DocumentCount | Before      | After       | Allocated before / after |
|-----------------------------------|--------------:|------------:|------------:|-------------------------:|
| BuildInvertedIndex                |          1000 |   11.73 ms |   11.98 ms |  9.37 MB / 9.37 MB |
| BuildIndexWithStopWordsAndStemmer |          1000 |   12.51 ms |   12.39 ms |  9.41 MB / 9.41 MB |
| BuildInvertedIndex                |         10000 |  164.99 ms |  162.90 ms | 91.08 MB / 91.08 MB |
| BuildIndexWithStopWordsAndStemmer |         10000 |  172.25 ms |  169.45 ms | 91.48 MB / 91.48 MB |

Resident memory of a served 10,000-document index, measured with `GC.GetTotalMemory` around an
index build (the caller's document array is the same on both sides and is outside the delta):

| Corpus / state               | Before   | After    |
|------------------------------|---------:|---------:|
| 38 words, untouched          |  40.9 MB |  40.9 MB |
| 38 words, one query served   |  40.9 MB |  41.2 MB |
| Zipf, untouched              |  72.5 MB |  72.7 MB |
| Zipf, one query served       |  72.5 MB |  72.9 MB |
| Zipf, three head terms       |  72.5 MB |  72.9 MB |
| Zipf, 200 mid terms          |  72.5 MB |  72.9 MB |

That is the dense ordinals the documents carry, plus the flat copy of the posting lists the
term-at-a-time pass walks: 8 bytes per posting entry against roughly eighty for the dictionary
entry, the `List<int>` and its backing array it mirrors. **Nothing is claimed about a corpus where
that ratio differs**, and the last row is the honest statement of what a build-then-never-query
index costs: nothing at all.

**A contiguous posting layout was the larger of the two wins, and measurement found it rather than
reasoning.** The first working version walked the dictionary in the term-at-a-time pass and landed
at 1,208 µs for three head terms (26,525 posting entries) where the identical arithmetic over
contiguous arrays landed at 122 µs — a 10× gap, all of it pointer chasing, because the enumerator
has to follow a `List<int>` and a document object per entry. The flat copy is built on first use
and rebuilt when the corpus changes, so a read-only index pays the build once while an index
mutated between every query pays an O(df·log df) build per query. The dictionary stays
authoritative; the flat copy is derived and can be dropped at any time.

#### The 20× is real, and it sits in a regime real queries never enter

A CSR-posting-list prototype into a score accumulator indexed by integer document ordinal measures
**0.097 ms against 2.00 ms** for a 2-term query over 10,000 documents. That ratio holds in the one
regime where the engine deliberately does not use candidate generation: the 38-word benchmark corpus
puts every term in ~74 % of documents, so `sum(df)/Count < 0.5` fails and the engine full-scans. On a
Zipf corpus — where the candidate path is the one real queries take — the engine sits at
0.001–0.013 ms, and there are microseconds left to win. A three-term tail query there has a `df` sum
of 2; a three-term head query has 9,628. Parity is not the obstacle: the prototype's scores come back
bit-identical to the engine's.

So the 20× is a ratio against a baseline that mostly does not occur — the « tuned vs tuned » mistake in
a different costume, one side measured in a regime the other would never be in. What it establishes is
that the head terms are where the money is, which the shipped tables above confirm. This is also why
the accumulation path is gated on a `df` threshold at all: a speedup measured inside the one regime
that bypasses candidate generation would never have suggested one. See the crossover table.

Two properties the shipped design carries, both of which the shape above forced:

- The accumulator is 8 bytes × document count **per concurrent query** — 80 KB at 10,000 documents,
  8 MB at a million. It is rented from `ArrayPool` per search and returned, so a steady stream of
  searches allocates nothing after the first few; the memory tables above are the measured
  consequence, not a projection.
- The flat arrays carry ordinals and frequencies only. `GetTermPositions` therefore stays a dictionary
  lookup, which the phrase gate and `ProximityReranker` call per (document, phrase term); the
  pointer-chasing walk remains in the write path. Replacing the authoritative
  `Dictionary<string, List<int>>` is a larger change than this one and is not attempted.

#### The fold's cost is the scatter, not its arithmetic

A posting entry costs ~13 ns at the head, and the divisions in it are not what fills that time. BM25
evaluates one division per entry for the length normalization — `1 − b + b·dl/avgdl`, identical for
every document of the same length — and a second for the saturation.

The ceiling is measurable, and it is small. Replacing the normalization with a length-keyed table
that an exact score can use measures **0.1980 ms against 0.1984 ms** on a query that folds 9 525
entries (minima of seven launches of each build, alternated), and costs 440 B per query, 65 % of the
search's steady-state allocation, so the division stays. Removing the division *entirely* — a wrong
score, so it is an upper bound rather than a candidate — takes the same query from **124.8 to
122.3 µs, about 2 %**, with overlapping distributions. Removing the normalization **and** the
`lengths[ordinal]` read the compiler can then drop takes it to **112.9 µs, about 9 %**.

So the difference between 2 % and 9 % is one load, and that load is not removable: a weight needs the
document's length, and the table replaced a division with a second, *dependent* load
(`table[lengths[ordinal]]`) of the same order as the operation it removed. What the entry does cost
is that dependent read of `lengths[ordinal]` and one write into `_scores[ordinal]`, scattered across
a corpus-sized buffer, plus the per-entry bookkeeping. The out-of-order engine overlaps arithmetic
with those reads, so an operation that is expensive in isolation is free in context.

The same holds one level down, and the same measurement shape says so. The dense scan takes the
square root of a document's stored squared norm once per document per query; storing the norm itself
is bit-identical and removes 10 000 square roots per query, which measures inside the noise at 384
dimensions (2.71 against 2.66 ms over 10 000 documents, distributions overlapping) and inside it
again at 8 dimensions, where a document costs ~50 ns and the loop's branches and window insertion
dominate an eight-wide dot product. The upper bound agrees: removing the square root *and* the norm
supply takes 907 to 879 µs at 384 dimensions and 196 to 190 µs at 8, about 3 % in both, against ~0 %
for the exact change. The `DenseSearchBenchmarks` rows are the ones to re-measure it on.

So the distinction that decides these changes is not "arithmetic is cheap" but **how many times the
operand repeats**: an operation once per iteration is overlapped and invisible, an operation once per
*pair* — a norm recomputed for every (query token, document token) cosine — is multiplied by the
pair count and is where the time is.

## Scale lane (`scale`): index build and tail queries per corpus size

The search-side benchmark classes top out at 10,000 documents: `IndexBenchmarks`,
`CandidateSearchBenchmarks` and `ScoringPathBenchmarks` all build their corpus at that size (the one
larger corpus in the project is `StoreWriteBenchmarks`' 20,000-document write path), and the
crossover tables above contain 100,000- and 1,000,000-document rows that no class in the project
produces. The scale lane is the in-project command that builds a corpus at one or more of 10,000 /
100,000 / 1,000,000 documents and reports, per size, what the index cost to build and what a tail
query costs to serve.

It is a **direct run, not a BenchmarkDotNet report**. A BenchmarkDotNet job rebuilds its setup for
every invocation, so a 1,000,000-document index would pay the build on every launch and hold several
gigabytes while it did. The lane builds one index per size, once, in a process that does nothing
else. The measured rows in this section come from that mode — a `Stopwatch` in a plain process, with
the warm-up stated below and none of BenchmarkDotNet's outlier removal or confidence intervals — so
the absolute latencies are host-bound.

```bash
# the default lane: 10,000 and 100,000 documents
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- scale
# one size at a time; naming the size is the opt-in
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- scale 10000
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- scale 100000
# add 1,000,000 to the default set: by flag, or by environment variable
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- scale --include-1m
LEXISHARP_SCALE_INCLUDE_1M=1 dotnet run --project bench/LexiSharp.Benchmarks -c Release -- scale
```

A plain `dotnet run --project bench/LexiSharp.Benchmarks -c Release` still runs the BenchmarkDotNet
suite and nothing else, so the default invocation's cost is unchanged.

**What is reported, per size.**

- **Build** — one `RankedTextSearchEngine.Index` over the corpus, timed with a `Stopwatch`. A
  discarded 1,000-document build is run first so the reading is not the JIT's first touch; corpus
  generation is timed separately and excluded. It is a single build, not a mean.
- **Retained bytes** — `GC.GetTotalMemory` before and after the build, each reading preceded by two
  forced, blocking, compacting collections, divided by the document count. This is a **managed-heap**
  measurement: it does not count native or runtime memory (JIT code, thread stacks, the GC's own
  structures), page cache, or the corpus's `SearchDocument` objects and text — those are alive on
  both sides of the reading and therefore outside the delta. The `after queries` reading is taken
  again once the tail queries have run, which prices what a first search retains: the score
  accumulator rented from `ArrayPool` (8 + 1 + 4 bytes per ordinal number, returned to the pool
  rather than to the GC) and the flat posting copy of each queried term. At 10,000 documents that
  second reading did not move at the printed precision; at 100,000 it is 1.6 MB, consistent with the
  pooled accumulator's three arrays alone (1.63 MB at that ordinal space).
- **Query latency** — one tail term (`w20000x`) and three tail terms (`w20000x w25000x w29000x`),
  the same tail terms `CandidateSearchBenchmarks` uses, at `Limit: 10`. Each query is warmed for five
  seconds of wall time, then timed for 1,000 / 300 / 100 searches at 10,000 / 100,000 / 1,000,000
  documents; `min`, `p50` and `mean` are over individual searches in one process. The row prints the
  warm-up's search count and the cost of its last 100 ms beside the measured `p50`; the measurement
  below is why.
- **Allocation per search** — `GC.GetAllocatedBytesForCurrentThread` over a separate loop of the
  same length, divided by the iteration count, after the warm-up. It includes the result list the
  caller receives, so it is what a caller pays for that search.

The corpus is `CorpusFactory.CreateZipfDocuments` (Zipf exponent 1.07, 50 words per document, a
30,000-term vocabulary), the default tokenizer and `Bm25Scorer` — the same factory the 10,000-document
classes above use, and the query terms `CandidateSearchBenchmarks` uses, so a 10,000-document row
here and a row there describe the same corpus and the same queries. The lane prints each query's summed document frequency at every size, because the
vocabulary is held fixed while the corpus grows: a tail term is in 1 document at 10,000 and in 9 at
100,000, and the printed `df` is what keeps that visible.

**Measured on 2026-10-25**, three runs of `scale` (the default 10,000 and 100,000 sizes), on
Manjaro Linux, Intel Core i7-8850H (12 logical processors), .NET 10.0.13, `ServerGC=True`, 15 GiB
of RAM. The machine was not dedicated to this lane: other sessions were building on it. The build
column lists the readings in run order; latency is the median of the three run `p50`s with the
min–max of those `p50`s beside it. The retained figures and the allocation counts printed the same
values in all three runs.

| Documents | Build (3 runs) | Retained after build | B/document | Retained after queries | One tail term | p50 | Alloc/search | Three tail terms | p50 | Alloc/search |
|---:|---|---:|---:|---:|---|---:|---:|---|---:|---:|
| 10,000 | 665 / 638 / 655 ms | 76.9 MB | 8,063 | 76.9 MB | df 1, 1 hit | 0.40 µs (0.40) | 840 B | df sum 2, 2 hits | 0.90 µs (0.90–1.50) | 1,160 B |
| 100,000 | 5.04 / 4.86 / 4.82 s | 661.5 MB | 6,936 | 663.1 MB | df 9, 9 hits | 3.70 µs (3.60–3.80) | 648 B | df sum 29, 10 hits | 7.10 µs (4.40–8.20) | 688 B |
| 500,000 | 25.05 s (one run) | 3,224.0 MB | 6,761 | 3,224.0 MB | df 90, 10 hits | 13.20 µs | 672 B | df sum 220, 10 hits | 19.80 µs | 688 B |
| 1,000,000 | 53.93 s (one run) | 6,483.0 MB | 6,798 | 6,483.0 MB | df 152, 10 hits | 6.20 µs | 856 B | df sum 389, 10 hits | 12.50 µs | 1,008 B |

The 500,000- and 1,000,000-document rows are each a **single run**, made after the three above, on
the same host; their build columns are one reading rather than three, so they carry no spread. The
million-document run was previously impossible on this machine — at ~6.8 KB of managed heap per
document the index needs about 6.5 GB beside the corpus's own documents, and the host had 7.4 GB
available the first time it was tried. Clearing the build output of twenty worktrees freed enough for
it to fit: **6,483.0 MB retained, 53.93 s to build, 8.9 GB available at the start**.

**The 1,000,000 row is not the same pass as the three smaller ones.** It was measured after the
cursor pass landed, so its latency columns read the document-at-a-time traversal (6.20 / 12.50 µs);
the 10,000 / 100,000 / 500,000 rows predate it and price the accumulation pass. The cursor paragraph
below gives the current build's figures for those sizes; comparing the million-document row with
them directly would compare two traversals.

`hits` is the number of results the search returned at `Limit: 10`; the three-term query at
100,000 documents has 29 posting entries and returns a full page. The per-document retention reading
falls with size — 8,063 B at 10,000, 6,936 at 100,000, 6,761 at 500,000 — and the three points are a
direction in this lane's readings, not a cost model. The tail term thickens with the corpus while the
vocabulary is held at 30,000 words, which is why the `df` column matters: the one-term query costs
0.40 / 3.70 / 13.20 µs at df 1 / 9 / 90, so the growth is in the posting entries the query has to
read and not in the corpus size alone. The per-search allocation is also lower at the larger sizes
for the same query; the lane does not decompose it, and no cause is claimed here. The three-term
`p50` at 100,000 spans 4.40–8.20 µs across the three runs, which is this host's run-to-run spread,
not a property of the query.

**The two latency columns price the term-at-a-time accumulation pass.** A sparse query takes the
document-at-a-time cursor pass, which removes the corpus-sized buffer and its clear; the same queries
on the current build read 1.00 / 2.20 µs at 100,000 and 4.4–4.5 / 7.9–8.8 µs at 500,000 in the
[cursor lane](#cursor-lane-cursor-a-tail-querys-p50-p99-and-allocation) below and the scale lane's own
run of that build.

The build readings span 638–665 ms at 10,000 documents and 4.82–5.04 s at 100,000. Read the column
as a range on this host, not as a scaling factor: the machine was shared, and the lane times one
build per size rather than a mean.

**The same query through BenchmarkDotNet.** `CandidateSearchBenchmarks.OneTerm` issues the same
call on the same corpus. On this tree and host,
`--filter "*CandidateSearchBenchmarks.OneTerm" --job short` reports **537.2 ns mean, 522.3 ns min,
840 B allocated**, with a 99.9 % confidence-interval half-width of 416.7 ns on a host that was also
running other sessions' builds. The lane's 10,000-document row for that query reads **0.40 µs
`p50`, 0.45–0.55 µs mean, 840 B** across the three measured runs — the same allocation. A fourth
run of the same binary read 0.80 µs `p50` / 0.82 µs mean, so this host's spread on that row is
0.40–0.80 µs.

The warm-up is not politeness. Warming the query with 100 calls instead reads **2.2 µs** for this
row — 4.1× the BenchmarkDotNet mean, with byte-identical allocation, which is what shows the two
readings are the same code path. Timed in 100 ms windows on this host, the query costs ~3.5 µs per
search for the first 0.4 s, ~1.3 µs at half a second, and ~0.6 µs from 0.7 s onward; the same
binary with `DOTNET_TieredCompilation=0` reads 0.6 µs after the same 100-search warm-up. The extra
time is tiered compilation running its tier-1 instrumented code — not a different code path, and
not GC pacing: BenchmarkDotNet's process reports `GC = Concurrent Server` and the lane prints
`ServerGC=True`, so neither is workstation, and the lane's per-iteration clock reads cost a few
nanoseconds (mean 2–8 ns over 10,000 empty iterations). Each query is warmed for five seconds, and
the last 100 ms of that warm-up is printed with the row so that a run whose code has not settled is
visible rather than silent. The warm-up adds 20 s to the default two-size run; it is the difference
between measuring the search and measuring the JIT.

**The lane reaches 1,000,000 documents**, at about 6.5 GB of managed heap, and the row is in the
table above; it was taken once, on a host with 8.9 GB available. The 10,000 / 100,000 / 1,000,000
crossover figures elsewhere on this page are still the ad-hoc stopwatch harness's measurement, not
this lane's.

**What else this section does not establish.** Only the default tokenizer, BM25 and `Limit: 10` were
measured; head terms, other analyzers, filtered queries, concurrency, and a distribution beyond
`min` / `p50` / `mean` are all outside the lane. The retained figure is managed heap only and
excludes everything listed above, so it is not comparable with an RSS reading.

## Pruning headroom lane (`wand`): the posting entries a block bound can skip

A block-max WAND or MaxScore traversal pays only where it can skip posting entries the
term-at-a-time pass reads and scores. The lane measures that share on the same Zipf corpora and two
of the same tail queries the scale lane prices, plus a head term, so the question "is pruning worth
implementing here" is answered by a count rather than by the shape of the format.

```bash
# 100,000 documents
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- wand 100000
# 500,000 documents: about 3.2 GB of managed heap, so the size is named explicitly
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- wand 500000
```

**What it computes.** One index per size, from `CorpusFactory.CreateZipfDocuments` exactly as the
scale lane builds it. Each query term's postings are read out of the index's flat arrays (ordinals
ascending, term frequencies, document lengths), cut into the 128-ordinal windows `PostingBlocks`
writes (`ordinal / BlockSpan`, the same alignment, which is what makes the windows of different terms
summable), and each window is given the bound its largest term frequency and shortest document imply:

```
idf · maxTf · (k1 + 1) / (maxTf + k1 · (1 − b + b · minLen / avgdl))
```

That is the pair the block header stores — `maxFrequency` and `minDocumentLength` — evaluated through
BM25's monotone contribution, so it is a **true block bound**, not a term-level maximum. The lane
checks every entry against its own window's bound while building it. It also runs a term-level
variant, because the two have different costs: a global maximum can rule out *scoring* a document but
cannot skip the entry that would have to be read to know the document is there.

The traversal is document-at-a-time over those arrays with a top-10 window it fills itself. Let `d`
be the smallest current ordinal and `w` the earliest window end among the terms' current windows.
For a document `x` in `[d, w]`, a term whose cursor is at or below `x` has `x` inside its current
window, and a term whose cursor is above `x` does not hold `x` at all — so the sum of the current
window bounds bounds every document in the range. When that sum is below the threshold, every cursor
jumps past `w` and those entries are never read. A second test applies the same bound to the single
document at `d`, and a third variant uses the term-level maxima. No essential/non-essential ordering
is needed: the cursors say exactly which terms hold the document at `d`, so the bound is taken over
the terms that can contribute rather than over a prefix chosen by maximum, which is the refinement
MaxScore's ordering exists to approximate. Every final page is compared with the
engine's own answer, id for id and score bit for score; all of the compared pages match exactly.

**This is a lower bound, not a faithful BMW.** A real block-max WAND uses its pivot to advance over
documents this traversal still scores, so the skipped fractions here are a lower bound on what WAND
would skip. The threshold is grown from the window the traversal itself fills, never taken from the
exhaustive pass, so the count is not an oracle's.

**Where the bound comes from, and what is not reachable.** `InMemoryTextIndex` — the index the scale
lane measures — stores flat posting arrays and no blocks, so this lane computes the bounds from those
arrays. A segment written by `PostingBlocks` already carries the same bound in every block header,
and `PostingBlockReader` exposes it as `MaxFrequency` and `MinDocumentLength`, so a segment built
from this corpus carries the same bound over the same windows. This lane traverses the in-memory
postings, not a segment, and does not measure the segment path. The *cost* of
obtaining the bound does not transfer, and this lane measures neither side of it: a segment pays it
once, at write time; an in-memory pass would need a per-window array built at index time or a
per-query walk of the postings, and the latter is the work pruning is meant to avoid.
`PostingBlockReader` is internal to `LexiSharp`, and the benchmark project has no access to it, so no
production accessor was added or needed for this measurement.

**Measured on 2026-10-26**, Manjaro Linux, Intel Core i7-8850H (12 logical processors), .NET 10.0.13,
`ServerGC=True`, 15 GiB of RAM. The host was shared with another session's build and test runs, which
is why the lane prints the load average beside each size; the entry counts are deterministic and did
not move across runs, and the latencies did. The table below is one run of both sizes (load 2.9 at
the 100,000-document build, 3.4 at the 500,000-document build). The quietest readings of the same
tree were 3.40 / 4.10 µs and 1.19 ms at 100,000 documents and 13.10 / 19.30 µs and 5.40 ms at
500,000; a run at load 7–9 read 22.9 / 27.0 µs and 11.2 ms on identical counts.

| Documents | Query | df | Postings | Read | Skipped by the block bound | Skipped | Contributions computed | Ceiling, reads | Ceiling, weight | Contributions under the term-level bound |
|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 100,000 | `w20000x` | 9 | 9 | 9 | 0 | 0.0 % | 9 | 1.00× | 1.00× | 9 |
| 100,000 | `w20000x w25000x w29000x` | 29 | 29 | 29 | 0 | 0.0 % | 29 | 1.00× | 1.00× | 29 |
| 100,000 | `w1x` | 95,402 | 95,402 | 11,503 | 83,899 | 87.9 % | 11,503 | 8.29× | 8.29× | 95,402 |
| 500,000 | `w20000x` | 90 | 90 | 90 | 0 | 0.0 % | 90 | 1.00× | 1.00× | 90 |
| 500,000 | `w20000x w25000x w29000x` | 220 | 220 | 219 | 1 | 0.5 % | 64 | 1.00× | 3.44× | 64 |
| 500,000 | `w1x` | 477,361 | 477,361 | 16,719 | 460,642 | 96.5 % | 16,719 | 28.55× | 28.55× | 477,361 |

`df` is the summed document frequency of the query terms; `Read` is posting entries the traversal
touches, which is postings minus `Skipped`; `Contributions computed` is the entries whose BM25 weight
is evaluated, which for the block bound is the same as `Read` except on the three-term row, where 155
touched entries were cleared by the per-document test. The two ceilings divide the posting count by
`Read` and by `Contributions computed`: they are the speedup a traversal would get **if a posting
entry cost nothing but its read and its weight, and the traversal's bookkeeping and heap were free**.
They are not latency predictions.

The same queries, timed through `RankedTextSearchEngine.Search` at `Limit: 10` in the same process,
warmed for five seconds the way the scale lane warms them:

| Documents | Query | p50 | Postings at 12.6 ns/entry | Isolated accumulator clear |
|---:|---|---:|---:|---:|
| 100,000 | `w20000x` | 3.50 µs | 3.2 % | 2.3 µs (66 %) |
| 100,000 | `w20000x w25000x w29000x` | 4.10 µs | 8.9 % | 2.3 µs (56 %) |
| 100,000 | `w1x` | 1.23 ms | 98 % | 2.3 µs (0.2 %) |
| 500,000 | `w20000x` | 13.50 µs | 8.4 % | 9.6 µs (71 %) |
| 500,000 | `w20000x w25000x w29000x` | 21.40 µs | 13.0 % | 9.6 µs (45 %) |
| 500,000 | `w1x` | 6.42 ms | 94 % | 9.6 µs (0.1 %) |

The 12.6 ns per entry is the figure the repository carries from an earlier session at 1,000,000
documents; it is not re-measured here. Across these runs the head row implies **11.3–13.4 ns** per
entry (5.40–6.42 ms over 477,361 entries), so the share is the right order of magnitude and not a
precise fraction. The clear column is an isolated `Array.Clear` of the ordinal-space-sized `byte[]`
that `ScoreAccumulator.Rent` hands the accumulating pass, best of seven; it is a bracket, not the
clear's marginal cost inside a search.

**What the numbers say.** On the two queries the scale lane prices at 500,000 documents, a block
bound skips **0.0 %** and **0.5 %** of the posting entries. The reason is visible in the lane's own
density column: the rare terms occupy about one entry per 128-ordinal window (96.6 % and 100 % of
their windows hold a single entry), so there is nothing inside a window to clear; and in the
one-term query every one of the 90 candidates has the same score, because the term occurs once in
each of them, so no document is strictly below tenth place and no bound that respects the id
tie-break may skip one. The term-level bound does better on the three-term query — 64 of 220
contributions, a 3.44× ceiling on the weight arithmetic — but it reads every entry: a MaxScore pass
would save arithmetic, not reads.

The third query is a single head term, where windows hold 122 entries and the bound skips **96.5 %**
of the postings. That is the one place in this lane with a real ceiling: **28.55×** on the postings
and the weight, at a measured p50 of **5.40–6.42 ms**. The 477,361 entries account for essentially
the whole of that p50, so the pass is postings-bound and the bound has something to win. Whether it is
worth W7 depends on a question this lane does not answer — how much of real traffic is head-term
queries — and the scale-lane table, which is the published tail-latency row, contains neither this
query nor any other head term.

**The fixed cost pruning cannot touch, and the one it could.** Every accumulating search rents and
clears a byte array as long as the ordinal space: 9.1–9.6 µs isolated at 500,000 documents, 69–71 %
and 45–47 % of the two tail queries' p50 across the runs above, against postings shares of 8.4–8.7 %
and 13.0–14.4 %. A pruning pass keeps that clear. A document-at-a-time traversal — which is what WAND and MaxScore are — would not need the
corpus-sized accumulator at all, because it sums one document at a time and keeps only the page
window; but that is a property of changing the traversal, not of the bound, and this lane does not
measure it. For the tail rows the traversal is the larger question, and the bound is not.

**What is not measured.** The traversal's bookkeeping — pivot and cursor comparisons, the binary
searches a skip performs, heap updates, allocation — so neither ceiling is an end-to-end prediction.
The cost of building the bounds, in memory or in a segment. The segment and store index paths: only
`InMemoryTextIndex` is measured. P99, concurrency, and query mixing. Queries with phrases, filters,
expansions or several head terms. Other analyzers, `k1`, `b`, `Limit`, or corpus sizes. Document
lengths are exactly 50 tokens for every document in this corpus, so the length half of the bound is a
constant and the bound is as tight as the term-frequency distribution allows; a corpus with variable
lengths gives a looser bound and a lower skipped share, so the 96.5 % head figure is not an estimate
for another corpus. The one-term tail's 0.0 % holds for the queries this lane runs, whose rare term
occurs at most once per document; a tail term with repeated occurrences in some documents does have a
threshold above its common contribution and can be pruned.

## Segment lane (`segment-wand`): what a block bound can skip on a real segment

The `wand` lane measures flat arrays and says the segment path is not measured. This lane reads the
real block headers a segment stores, computes the same BM25 bound per block, and counts the entries a
traversal could skip against the engine's final top-10 threshold. It also prices the two things a
segment traversal needs: the block headers themselves, and a bound at the eight-block granularity of
one skip-table entry.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- segment-wand 100000
```

**What it reports.** Per query and per term: document frequency, blocks, entries per block, one-entry
blocks, and the per-block bound. Then the **per-block ceiling** (entries in a block whose bound is
below the final threshold) and the **superblock ceiling** (the same test over the eight consecutive
blocks one skip-table entry spans, using their maximum bound). Finally, the cost of walking the first
term's headers versus decoding every entry, and the array and mapped engines on the same query. The
array and mapped pages are compared bit for bit.

**A 100,000-document run, indicative only** (Zipf 1.07, 50 tokens/document, BM25 k1=1.5, b=0.75,
`Limit: 10`; one host, one run):

| Query | Entries | Blocks | Per-block ceiling | 8-block ceiling | Headers / full decode | Array p50 / mapped p50 |
|---|---:|---:|---:|---:|---:|---:|
| one head term (`w1x`) | 95,402 | 782 | **98.3 %** | **87.7 %** | 26.9 µs / 180.7 µs | 1.74 ms / 1.94 ms |
| one tail term | 9 | 9 | 0.0 % | 0.0 % | 0.6 µs / 0.7 µs | 3.5 µs / 8.1 µs |
| three tail terms | 29 | 29 | 0.0 % | 0.0 % | 0.6 µs / 0.7 µs | 7.1 µs / 18.2 µs |

The tail rows have no full page or only one-entry blocks, so there is nothing to prune. The head row
is where the question lives: **98.3 % of the entries sit in a block whose bound cannot reach the
page**, and **87.7 %** sit in an eight-block group that could be skipped together if the skip entry
carried a bound. But the full decode is 180.7 µs of a 1.74 ms search, about **10 %**; pruning every
entry it can would therefore save at most that order of magnitude, before the traversal's own cursor,
pivot and heap bookkeeping. The mapped engine is 1.11× the array one here, consistent with the store
lane; the tail ratio is not meaningful at these microsecond scales.

**What it does not measure.** The traversal itself. A real block-max WAND or MaxScore has a pivot,
cursors, a heap and a threshold that grows from zero; this lane takes the final threshold, so its
numbers are a **ceiling**. It also does not measure a format whose skip entry carries a bound — that
is the experiment the 8-block column is meant to justify, not a result it reports. The bounds are read
through the array source, which is fine for the format but not for a cold mapping.

## Sparse lane (`sparse-wand`): the pruning ceiling for learned-sparse vectors

The question this lane answers is whether a block-max traversal over sparse vectors has anything to
skip. It builds the layout a sparse index would store — one `(ordinal, weight)` array per term,
postings in document order — and, for each query, computes the **ceiling**: for each window of `n`
ordinals, the largest score any document in it could reach from the query's terms,
`Σ_t w_q(t) · max_{d ∈ window} w_d(t)`. An entry in a window whose bound is below the query's final
top-10 threshold is skippable by *some* traversal; a real WAND starts from a threshold of zero and
therefore realizes less. A low ceiling is conclusive, a high one only opens the next question.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- sparse-wand 50000 4 128
```

**The corpus is synthetic, and the shape is the point.** A SPLADE encoding needs a model this
repository does not ship, so the lane generates the shape a SPLADE model produces: 50,000 documents,
a 30,000-term vocabulary, each document drawing 200–300 terms from a Zipf popularity and keeping the
distinct ones (**173 postings per document**, the 100–200 positive terms of a real vector), weights
skewed to the low end. Queries draw their terms **by document frequency** — the regime an LLM's
expansion lands in — and the keyword shape is the control.

**The ceiling, by window size** (50,000 documents, 3 queries per shape, mean of the three):

| Window | Expanded query (40 terms, weights 0.5–3) | Keyword query (10 terms, unit weights) |
|---|---:|---:|
| 128 ordinals — what `PostingBlocks` writes | **0.0 %** | **0.0 %** |
| 32 | 0.0 % | 12.2 % (26.7 / 4.1 / 5.8) |
| 8 | 12.2 % (7.9 / 16.8 / 12.3) | 84.4 % (93.1 / 77.3 / 82.8) |

**Why 128 gives nothing, structurally.** The bound is `(number of query terms present in the
window) × (the window's maximum weight for each)`. A head term has entries in *every* window, and the
maximum of ~50 draws from its weight distribution is close to the term's global maximum in every
one of them — so the sum over forty such terms sits roughly an order of magnitude above the top-10
threshold, in every window, for every query. Shrinking the window shrinks each maximum, which is why
the ceiling recovers as the window does: at eight ordinals the "block" bound is effectively a
per-document bound.

**What this rules out, and what it does not.** It rules out the cheapest version of the idea — keep
the 128-ordinal format and add a block-max traversal — for the expanded-query regime: the ceiling is
zero, so no traversal can beat the exhaustive pass there, and the exhaustive pass itself costs
0.6–1.4 ms per query on these postings (2–4 ns per entry). It does **not** measure a format with
eight-document blocks, nor impact-ordered lists, nor the gains that come from removing the
dictionary-of-dictionaries the current `SparseTextSearchEngine` searches: that layout change is
where the order-of-magnitude is, and this lane shows the postings arithmetic is already cheap enough
that a traversal's bookkeeping would have to be nearly free to pay for itself on forty-term queries.

**What the lane does not measure.** The traversal's own cost (cursors, pivots, heap, block headers),
the cost of building the bounds, quantized weights, and any real corpus. The ceilings are on entries,
not on time.

## Sparse document-order lane (`sparse-block`): the ceiling on real learned-sparse vectors

The synthetic lane above draws every document from the same global popularity, so every window
looks alike and document order cannot matter. `sparse-block` reads a real SPLADE vector set —
the `docs.tsv` / `queries.tsv` produced by `bench/LexiSharp.Eval/sparse/encode_splade.py` — lays
the documents out in a chosen order, and measures the same strictly-below-top-10-threshold ceiling
across a span sweep. It is a harness lane: no public surface is added.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- sparse-block \
  --vectors bench/LexiSharp.Eval/data/sparse-vectors --corpus nfcorpus \
  --spans 8,16,32,64,128,256
```

Four orders are compared: `insertion` (corpus order, the control), `dominant` (documents grouped
by their highest-weighted term), `simhash` (documents sorted by a 64-bit weighted SimHash, so a
similar leading bit prefix shares windows) and `cluster` (a sparse k-means with K ≈ N / 64, five
iterations, documents ordered by cluster then dominant term — the trained counterpart BMP names as
part of its gain, measured offline in the lane). The reported ceiling is the share of a query's
posting entries that sit in a window whose summed upper bound is strictly below the query's final
top-10 score, over the queries whose threshold is positive. The threshold is the final one, not the
zero a traversal starts with, so the figure is an upper bound on what WAND, block-max WAND or BMP
could realize; the ordering comparison asks whether document clustering changes the bound before any
traversal is built.

**Measured on NFCorpus, SPLADE-v3 (fp32 ONNX, 256-token truncation, top-256 terms, vectors written
by `sparse/encode_splade.py`).** The vector set holds 3,633 documents, 17,606 terms and 843,766
postings (232.3 terms per document); all 3,237 queries have 25.7 in-vocabulary terms on average and
a positive top-10 threshold. The ceiling is computed over 39,341,819 query-term entries, and the
k-means order took 0.58 s for the corpus.

| Window | insertion | dominant | simhash | k-means cluster |
|---|---:|---:|---:|---:|
| 8 ordinals | 82.2 % | 81.6 % | 77.2 % | **82.7 %** |
| 16 | 59.6 % | 56.9 % | 49.1 % | **63.0 %** |
| 32 | 32.3 % | 29.1 % | 22.5 % | **38.0 %** |
| 64 | 12.4 % | 10.9 % | 7.6 % | **17.0 %** |
| 128 — `PostingBlocks`'s span | 3.7 % | 3.3 % | 2.2 % | **5.2 %** |
| 256 | 1.0 % | 1.0 % | 0.6 % | **1.3 %** |

**What the real distribution says.** The synthetic lane's 0 % at 128 ordinals for a 40-term query
did not transfer: on real SPLADE queries (25.7 terms) the same window has 3.7 % headroom in corpus
order and 5.2 % under k-means, and the smaller windows the BMP line uses open much more — 32–38 %
at 32 ordinals and 82.7 % at 8. Clustering documents by their sparse vectors raises the ceiling at
every reported span over insertion order (by 0.5–4.6 points, or +40 % relative at 128); a cheap
dominant-term order and weighted SimHash do not. That is a ceiling, not a traversal: WAND starts at
threshold zero, a real BMP traversal pays bookkeeping, and this is one corpus. The next step is a
BMP-like traversal over these document blocks (and the CIFF interchange for comparison against
PISA/BMP), not a change to the segment posting format.

## Sparse BMP traversal (`sparse-bmp`): the realized traversal on real SPLADE

`sparse-bmp` is the ready-to-run side of the ceiling above: a BMP-style exact traversal over
document blocks. It builds block-max structures either dense (`term × block`) or sparse (per-term
CSR of block ids and maxima), computes every block upper bound with the same query-weight times
block-max dot product, orders blocks through a 256-bucket sort of the bound, scores documents of
visited blocks through the forward sparse vectors, and stops when the top-k min-heap threshold
exceeds the next safe bound (alpha = 1 is exact; alpha < 1 is the paper's approximate stop). Impact
quantization maps the largest document weight to 255 (absent/rounded to zero stays 0). The lane
validates every exact result against an exhaustive forward scan with the same precision and
tie-break (document id).

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- sparse-bmp \
  --vectors bench/LexiSharp.Eval/data/sparse-vectors --corpus nfcorpus \
  --sizes 8,32,128 --orders insertion,cluster --precision float,uint8 \
  --layout dense,sparse
```

**Measured on NFCorpus SPLADE-v3** (the same 3,633 documents and 323 judged test queries as the
ceiling lane; nDCG@10 exponential, top-10; timings on one host, indicative):

| Exhaustive forward scan | nDCG@10 | p50 | total |
|---|---:|---:|---:|
| float | 0.3596 | 1.482 ms | 808.8 ms |
| uint8 | 0.3594 | 1.767 ms | 591.8 ms |

| Order | Window | Visited blocks | Scored docs | Exact | float p50 / total | uint8 p50 / total |
|---|---|---:|---:|---|---:|---:|
| insertion | 8 | 9.4 % | 9.4 % | yes | 0.110 ms / 60.1 ms | 0.108 ms / 58.5 ms |
| insertion | 32 | 51.9 % | 51.9 % | yes | 0.697 ms / 241.7 ms | 0.752 ms / 252.9 ms |
| insertion | 128 | 91.8 % | 92.2 % | yes | 1.410 ms / 442.0 ms | 1.482 ms / 475.7 ms |
| cluster | 8 | 8.8 % | 8.8 % | yes | 0.138 ms / 60.3 ms | 0.120 ms / 53.2 ms |
| cluster | 32 | 44.6 % | 44.7 % | yes | 0.743 ms / 255.8 ms | 0.687 ms / 231.0 ms |
| cluster | 128 | 87.3 % | 88.0 % | yes | 1.528 ms / 483.6 ms | 1.507 ms / 461.8 ms |

**What it shows.** The traversal is exact on every query (0 mismatches on all rows), and the
8-document blocks realize the ceiling: only 9.4 % of blocks and documents are scored, cutting
p50 from 1.482 ms to 0.110 ms on float (about 13×) and from 1.767 ms to 0.108 ms on uint8 (about
16×). At 32 documents realizable pruning is much lower (51.9 % visited, ~2×), and at 128
documents the traversal is barely ahead of exhaustive (91.8 % visited, ~1×) — the ceiling's
3.7 % headroom is not enough to pay for the traversal on this corpus. Cluster ordering reduces
visited blocks at every span (8.8 vs 9.4 %, 44.6 vs 51.9 %, 87.3 vs 91.8 %) but does not reduce
p50 consistently in this scalar lane. Quantization costs almost no ranking quality (nDCG@10
0.3596 → 0.3594, top-10 Jaccard 0.990) and cuts the dense block-max arrays 4× (32 MB → 8 MB at
window 8); uint8 is not uniformly faster than float here because the lane scores documents
scalar-wise, while production BMP buys its speed from SIMD int8 arithmetic and a sparse
block-max layout.

**Sparse block-max layout.** `--layout sparse` replaces the dense `term × blocks` table with
per-term CSR arrays (term offsets, int block ids, maxima), and the query upper-bound pass walks
only the occupied `(term, block)` entries. On the same NFCorpus run (quiet host, 323 queries):

| Window | Precision | Dense KiB | Sparse KiB | Dense build | Sparse build | p50 dense → sparse (insertion, uint8) |
|---|---|---:|---:|---:|---:|---|
| 8 | float | 31,292 | **4,325** | 24.3 ms | 43.2 ms | — |
| 8 | uint8 | 7,823 | **2,720** | 10.5 ms | 25.4 ms | 0.108 → 0.102 ms |
| 32 | float | 7,840 | **2,781** | 11.8 ms | 20.1 ms | — |
| 32 | uint8 | 1,960 | **1,759** | 7.0 ms | 21.7 ms | 0.752 → 0.735 ms |
| 128 | float | 1,994 | **1,500** | 9.0 ms | 14.2 ms | — |
| 128 | uint8 | 499 | 962 | 4.5 ms | 32.7 ms | 1.482 → 1.417 ms |

At blocks of 8 the sparse layout is **7.2× smaller for float and 2.9× smaller for uint8** (at 32:
2.8× and 1.1×); at 128 uint8 it is 2× larger because the dense table has only 29 blocks while
every sparse entry still pays an int block id — 128 is the one regime where dense is the better
layout. Query p50 is essentially unchanged at 8 (document scoring dominates) and slightly lower
at 32 (0.752 → 0.735 ms insertion, 0.687 → 0.671 ms cluster), while sparse build costs 2–7× more
here despite a stamped dense scratch array per block (per-term lists and CSR flattening remain);
the next gain is sorting block entries into per-term ranges instead of per-term lists, and
packing block ids below 32 bits. Exactness stays 0 mismatches for both layouts at every row.

**CIFF exchange.** `--ciff-out <file>` writes the quantized index as CIFF v1 protobuf
(delimited `Header` / `PostingsList` / `DocRecord` messages; 8-bit impacts in `tf`, d-gap
docids; 5.3 MB for NFCorpus, 0.34 s) and `--ciff-in <file>` re-imports it (`.gz` works too).
The imported run reproduces the uint8 numbers with 0 mismatches at 8/32/128 and 0.3594
nDCG@10. The codec follows `osirrc/ciff`'s proto and import conventions in BCL only.

**External BMP validation.** The `bmp` Python wheel (`pip install bmp`, the pisa-engine/BMP
bindings) was installed in the gitignored `data/sparse-venv` and fed the exported CIFF directly:
`ciff2bmp(ciff_file=..., output=..., bsize=b)` read the header (17,598 postings lists, 3,633
docs, 455 blocks at `b=8`), converted in 0.33 s to a 15.7 MiB `.bmp` index, and `Searcher.search`
on the 323 judged queries returned 10 documents per query with nDCG@10 **0.3601** (`b=8`) /
0.3599 (`b=32`) / 0.3604 (`b=128`), against the C# lane's 0.3594 for the same quantized vectors.
The small gap is the Python binding's query-weight quantization (max 32) versus the lane's raw
float query weights; `Searcher.search` p50 includes PyO3/Python call overhead (0.62 ms at `b=8`)
and is not comparable to the C# p50 table. `compress_range=True` also ran (12.8 MiB at `b=8`,
same nDCG). **PISA `ciff2pisa` 0.3.1 validation:** built from `github.com/pisa-engine/ciff`
(Rust, default toolchain) and fed the NFCorpus, SciFact and ArguAna CIFF exports (`sparse-bmp
--ciff-out`, b=8, uint8): it accepted all three (NFCorpus 17,606 postings lists / 3,633 docs /
840,285 terms; SciFact 18,829 / 5,183 / 1,245,766; ArguAna 22,995 / 8,674 / 2,139,565), generated
PISA `.docs/.freqs/.sizes` and lexicons without error. Querying PISA itself is deliberately left
out of the comparison protocol: CIFF stores SPLADE impacts in `tf` and LexiSharp's sparse lane
scores raw dot products, while PISA scores BM25/QLD/PL2 over `tf` and document lengths, so a direct
nDCG comparison would compare two different scoring functions (and PISA's tokenizer does not match
SPLADE subword terms). PISA validates the **format**; external **ranking** validation stays with the
BMP wheel on NFCorpus, where the scorer semantics match and the 0.3601 vs 0.3594 agreement is
recorded above. Reproduce with the
committed helper after `pip install bmp` in the gitignored sparse venv:

```bash
bench/LexiSharp.Eval/data/sparse-venv/bin/python \
  bench/LexiSharp.Eval/sparse/validate_ciff_with_bmp.py \
  --ciff /tmp/opencode/nfcorpus-sparse.ciff \
  --vectors bench/LexiSharp.Eval/data/sparse-vectors \
  --data bench/LexiSharp.Eval/data --corpus nfcorpus --sizes 8,32,128
```

### Replication — SciFact

SciFact's SPLADE-v3 vectors (same model, truncate 256, top-256) hold 5,183 documents,
18,829 terms and 1,249,966 postings (241.2/document); its 1,109 queries carry 132.6 terms on
average (judged subset: 300). The ceiling lane over all 1,109 queries, 100,084,243 query-term
entries, positive top-10 threshold on every query:

| Window | insertion | dominant | simhash | k-means cluster |
|---|---:|---:|---:|---:|
| 8 | 22.0 % | 29.9 % | 24.3 % | **39.7 %** |
| 16 | 2.7 % | 5.0 % | 3.3 % | **13.5 %** |
| 32 | 0.2 % | 0.5 % | 0.3 % | **2.9 %** |
| 64 | 0.0 % | 0.1 % | 0.0 % | **0.4 %** |
| 128 / 256 | 0.0 % | 0.0 % | 0.0 % | 0.0 % |

Here the document clustering matters far more than on NFCorpus at the only window with real
headroom: **+17.7 points at 8** (22.0 → 39.7 %) and +10.8 at 16, but the headroom collapses above
32 because a 132-term query touches almost every block and the summed bound stays loose. The
same corpus also shows the clustering lever is worth more with long queries (22.0 → 39.7 % at
8 documents), and no clustering rescues the 128-window BMP format.

`sparse-bmp` on the 300 judged queries (exhaustive float nDCG@10 0.7083, uint8 0.7082; top-10
quantization Jaccard 0.990; exact 0 mismatches on every row):

| Order | Window | Visited blocks | dense float p50 / total | dense uint8 p50 / total | sparse uint8 p50 / total |
|---|---|---:|---:|---:|---:|
| insertion | 8 | 65.2 % | 3.133 ms / 950.9 ms | 2.328 ms / 631.6 ms | 1.839 ms / 509.3 ms |
| insertion | 32 | 99.2 % | 2.809 ms / 905.6 ms | 2.495 ms / 762.3 ms | 2.657 ms / 824.8 ms |
| insertion | 128 | 100.0 % | 2.285 ms / 699.9 ms | 2.268 ms / 703.2 ms | 2.245 ms / 694.7 ms |
| cluster | 8 | **41.9 %** | 1.392 ms / 418.4 ms | 1.501 ms / 486.6 ms | **1.271 ms / 397.1 ms** |
| cluster | 32 | 91.9 % | 2.926 ms / 864.4 ms | 2.497 ms / 763.4 ms | 2.628 ms / 789.3 ms |
| cluster | 128 | 99.9 % | 2.850 ms / 876.7 ms | 2.443 ms / 772.9 ms | 2.471 ms / 758.7 ms |

Exhaustive p50 was 2.390 ms (float) and 3.391 ms (uint8). On long queries the realized traversal
pays **only with clustering at 8-document blocks** — cluster/8 visits 41.9 % of blocks and reaches
1.271 ms uint8 (2.7× the exhaustive p50), while insertion/8 visits 65.2 % and is slower than the
exhaustive float scan (3.133 vs 2.390 ms) because scoring savings do not cover the traversal.
At 32 and 128 the visited share is 92–100 % and nothing is gained. The sparse layout is also
faster for the bound pass at 8 under these 132-term queries: insertion/uint8 p50 2.328 → 1.839 ms,
cluster/uint8 1.501 → 1.271 ms. Sparse memory at 8 is 47,661 → 7,338 KiB (float, 6.5×) and
11,915 → 4,601 KiB (uint8, 2.6×); at 128 uint8 dense still wins (754 vs 1,497 KiB).

**External BMP on SciFact: a limitation of that implementation, not the CIFF file.** `ciff2bmp`
accepted the SciFact CIFF export (5,183 documents, 18,813 postings lists, 24.6 MiB at `b=8`,
0.25 s) and returned 10 documents per query, but `Searcher.search` nDCG@10 read **0.5027**
against 0.7082 here. The Rust BMP source stores impact scores and block bounds in `u16`
(`TopKHeap<u16>`, `compute_upper_bounds -> Vec<u16>`, `block_score -> Vec<u16>`) and the Python
binding quantizes query weights to 32; with 132-term SciFact queries the summed product overflows
the 16-bit score budget, whereas NFCorpus's 25-term queries (scores ~4,000) stay below 65,535
and match (0.3601 vs 0.3594). This is why the external nDCG check is quoted on NFCorpus and the
SciFact figures above are the C# lane's own.

### Replication — ArguAna

SPLADE-v3 vectors (same encoder, truncate 256, top-256): 8,674 documents, 22,995 terms,
2,144,638 postings (247.2/document), 1,406 queries (248 in-vocabulary terms per query on the
300-query judged slice used for the lanes). `sparse-block` ceiling at 8/32/128 documents:
insertion **69.9 / 3.9 / 0.0 %**, k-means cluster **66.3 / 4.0 / 0.0 %** (clustering does not help
at 8 on this corpus). `sparse-bmp` sparse layout, cluster order, 300 judged queries: b=8 visits
26.2 % of blocks, p50 **1.065 ms float / 1.026 ms uint8** against exhaustive **3.748 / 4.414 ms**,
nDCG@10 0.3576 float / 0.3587 uint8, top-10 overlap 0.997 quantization, **0 mismatches**, 1.000
float overlap; b=32 visits 93.8 % and is slower than exhaustive (4.5 / 4.4 ms), so only small
blocks pay here. `sparse-planner` on 1,406 queries: posting fold p50 **0.798 ms**, bm8 **2.377 ms**,
bm32 **2.704 ms**; the posting fold is the oracle winner on 1,404/1,406 queries. `SparseBlockMax
SearchEngine` with `Auto` therefore chooses the posting fallback on b=8/32 (p50 **0.827 / 0.826 ms**
against 0.730 ms for the dedicated `SparseTextSearchEngine`, **0 mismatches, maxΔscore 0**): the
adaptive plan validates on a third real corpus, with ~13 % fallback overhead rather than a 3×
block-max regression. `ciff2pisa` remains an external check (binary not installed locally).

## Public block-max engine (`sparse-block-max`): the shipped class on real vectors

The lanes above measure prototypes and ceilings. `sparse-block-max` builds the public
`SparseBlockMaxSearchEngine` through its real constructor and compares it on the same vector set
with the exhaustive `SparseTextSearchEngine` in the same process:

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- sparse-block-max \
  --vectors bench/LexiSharp.Eval/data/sparse-vectors --corpus nfcorpus \
  --sizes 8,32,128 --orders insertion,cluster --precision float,uint8 --plan auto
```

The lane defaults to `--plan blockmax` to reproduce the pure-traversal figures below; pass
`--plan auto` for the engine's default adaptive plan (or `--plan posting` for the exhaustive fold).

The engine is an immutable snapshot built from `SparseIndexEntry` vectors. It stores term-major
postings plus a sparse per-term CSR of block ids, block maxima and the posting range of each block;
it never allocates a dense `term × block` table. A query computes each block's upper bound from the
CSR entries of its terms, visits blocks in descending bound order (256 buckets), and folds only the
matching query-term postings inside visited blocks, stopping when the current `Offset + Limit`
window threshold dominates the next bound. Metadata filters and exclusions are gated before a
posting is folded. `Float32` is the exact default; `Uint8` quantizes document weights to `0..255`
relative to the corpus maximum and returns scores in that quantized scale.

`SparseBlockMaxOptions.Plan` selects the execution plan. `Auto` (the default) uses a calibrated
O(query terms) cost estimate to choose between the block-max traversal above and an exhaustive
inverted posting fold (`PostingFold`) when a long, broad query would pay more for term-block setup
than for folding its postings directly; both plans return the same pages and scores. `BlockMax`
forces the pure traversal (the table below was measured with it); `PostingFold` forces the inverted
fold. The estimate reads only layout counts (query terms, postings and term-block entries) and
never touches a document or the provider. On the same hand-off measurement, SciFact b=8 fell from
**1.106 ms to 0.357 ms p50** (`Auto`) against **0.305 ms** for the dedicated `SparseTextSearchEngine`
(0 mismatches, maxΔscore 0), while NFCorpus stayed at **0.081–0.098 ms** p50 across b=8/32/128.
A synthetic third corpus (2,500 documents, 4,000 terms, 60 queries across Q 8–120) kept 0
mismatches and selected the block plan without regression. A block size outside the calibrated
8/32/128 keeps `BlockMax` under `Auto`.

**Measured on this host under concurrent build load — indicative, not a quiet benchmark host.**
NFCorpus (3,633 documents, 323 judged queries): the reference `SparseTextSearchEngine` had build
0.35 s, p50 0.138 ms. Public rows (p50 ms, ordered top-10 mismatches against the reference,
max score difference for Float32):

| Order | Window | Float32 p50 | Uint8 p50 | Ordered mismatches |
|---|---|---:|---:|---:|
| insertion | 8 | 0.152 | 0.135 | 0 F32 / 77 U8 |
| insertion | 32 | 0.166 | 0.157 | 0 F32 / 77 U8 |
| insertion | 128 | 0.185 | 0.159 | 0 F32 / 77 U8 |
| cluster | 8 | 0.146 | 0.160 | 0 F32 / 77 U8 |
| cluster | 32 | 0.103 | 0.145 | 0 F32 / 77 U8 |
| cluster | 128 | 0.165 | 0.129 | 0 F32 / 77 U8 |

Every Float32 row matched the reference page exactly (`maxΔscore 0`); every Uint8 row had mean
top-10 set overlap 99.0 %. Cluster builds took roughly 0.7–2.0 s under load against 0.2–0.4 s for
insertion (quiet runs measured ~0.6–0.8 s vs ~0.13–0.25 s), because the sparse k-means centroid
arrays and order assignment are paid once.

SciFact (5,183 documents, 300 judged queries): reference build 0.66 s, p50 0.487 ms. Cluster b=8/32/
128 read **1.087 / 0.873 / 0.426 ms** Float32 and **1.029 / 0.908 / 0.784 ms** Uint8, with 0
Float32 mismatches and 55 Uint8 ordered mismatches at 99.0 % overlap. Insertion b=8 was 1.741 ms
float / 1.706 ms uint8; b=128 was 0.753 / 0.471 ms.

**What this says, and what it does not.** The public class preserves the lane's gains against an
exhaustive *forward* scan (NFCorpus's ~0.10–0.15 ms is roughly an order of magnitude below the
exhaustive forward lane's 1.48 ms), and adds no measurable class overhead that changes that
picture. It is
**not** uniformly faster than the shipped `SparseTextSearchEngine`: that engine already folds only
query-term postings through an inverted index, and on SciFact's long, common-term queries it stays
faster than block-max at small windows because block-bound entry setup (tens of thousands of
term-block entries per query at b=8) outweighs the skipped postings. Larger blocks cut that setup
and bring SciFact b=128 close to the reference, while NFCorpus short queries see the block-max win
at b=8. Choose by query length and corpus: `SparseTextSearchEngine` for long broad queries,
`SparseBlockMaxSearchEngine` when the small-window traversal is wanted (and for its immutable
snapshot/quantized options). Limitations: one shared host, no SIMD scoring, no concurrent writes
(the engine is immutable), and Uint8 scores are in quantized units, not the original weight scale.

## Sparse durable layout lane (`sparse-store`): LXSP v1 block-max round-trip

`SparseIndexStorage` serializes the canonical sparse entries and, for the block-max engine, its
immutable snapshot (`DocumentOrder`, sparse term-block CSR, postings and `quantizationMaxWeight`).
`sparse-store` writes the real SPLADE vector sets to LXSP in memory, reloads them through the
restored-layout constructor (no re-clustering, no re-quantization) and compares pages/scores with
the fresh engine:

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- sparse-store \
  --vectors bench/LexiSharp.Eval/data/sparse-vectors --corpus nfcorpus \
  --sizes 8,32 --precision float,uint8
```

One shared-host run (bytes are exact; timings indicative):

| Corpus | Config | Bytes | Build | Save | Load | Query fresh / restored | Mismatches |
|---|---|---:|---:|---:|---:|---:|---:|
| NFCorpus | b=8 float | 13,552,901 | 641 ms | 97 ms | 111 ms | 0.103 / 0.102 ms | 0 |
| NFCorpus | b=8 uint8 | 9,396,252 | 648 ms | 70 ms | 57 ms | 0.097 / 0.092 ms | 0 |
| NFCorpus | b=32 float | 11,109,725 | 495 ms | 74 ms | 70 ms | 0.088 / 0.086 ms | 0 |
| NFCorpus | b=32 uint8 | 7,572,519 | 522 ms | 48 ms | 49 ms | 0.080 / 0.077 ms | 0 |
| SciFact | b=8 float | 20,214,851 | 1,236 ms | 144 ms | 129 ms | 0.376 / 0.374 ms | 0 |
| SciFact | b=8 uint8 | 13,996,415 | 971 ms | 103 ms | 98 ms | 0.500 / 0.501 ms | 0 |
| SciFact | b=32 float | 16,442,183 | 957 ms | 96 ms | 89 ms | 0.388 / 0.386 ms | 0 |
| SciFact | b=32 uint8 | 11,176,850 | 976 ms | 69 ms | 47 ms | 0.490 / 0.491 ms | 0 |

Loading the stored layout is **5–20× faster than rebuilding the snapshot** (the clustered k-means
build dominates), and restored pages/scores match fresh ones with 0 mismatches for both precisions.
The file is uncompressed; uint8 cuts bytes by ~30 % on this corpus, and the format stores full
documents plus both postings and block-max arrays. Limits: in-memory byte arrays, no mmap/lazy
section reads yet, no fuzz mutation suite for the block-max payload, and the serializer is still
internal (no public API decision until these figures and a corruption suite are reviewed).

## Cursor lane (`cursor`): a tail query's p50, p99 and allocation

The accumulating pass walks the posting lists term at a time and folds them into a buffer as long as
the ordinal space. That buffer is rented from `ArrayPool` and its recorded-flags array is cleared
before every search, so the search pays a cost proportional to the **corpus** before it reads a
posting. The alternative is a document-at-a-time traversal: one cursor per query term, the smallest
current ordinal is scored, and the score goes straight into the top-`k` window — no corpus-sized
buffer, and nothing to clear.

```bash
# 10,000 and 100,000 documents, the scale lane's default sizes
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- cursor
# one size at a time; 500,000 needs about 3.2 GB of managed heap
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- cursor 500000
# add one query per document-frequency target, which is how the density threshold was fitted
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- cursor 100000 --sweep
```

**What it measures.** The same corpus, the same three queries and the same five-second warm-up as
the scale lane: one tail term (`w20000x`), three tail terms (`w20000x w25000x w29000x`) and one head
term (`w1x`), at `Limit: 10`. Each query reports `min`, `p50`, `p99` and `mean` over 1,000 / 300 /
100 individual searches at 10,000 / 100,000 / 500,000 documents, the allocation per search from
`GC.GetAllocatedBytesForCurrentThread` over a separate loop of the same length, and the isolated
`Array.Clear` of an ordinal-space-sized `byte[]` beside it. It is a `Stopwatch` in a plain process,
not a BenchmarkDotNet report.

**How the cursor pass decided (2026-10-26 measurement below).** It was not a threshold guess: the
pass removed a fixed cost that grew with the corpus and added a per-document cost that grew with
the query's reach, so it won on sparse queries and lost on dense ones. The engine then took it
when the query's summed document frequency was at most `ordinalSpace / 200` **and** the index could
lend its posting arrays as arrays (`IPostingArrayIndex`; `InMemoryTextIndex` always can, and a
committed store can when it was opened with `decodedCacheEntries`). An index that cannot — a store
without the decoded-postings cache, an expanding or context-enriching decorator, a multi-segment
chain with an overlay — keeps the accumulator; the pass declines and nothing changes. `--sweep`
measures the crossing: one term near each document frequency in `10, 25, 50, 250, 500, 1,000,
2,500, 5,000, 20,000`, timed through the pass the engine chooses — `--both` adds the other pass on
the same query so the losing side of the crossing is visible too. **That rule was refitted on
2026-12-16** after generation stamps removed the accumulator's corpus-sized clear; see [the refit
below](#the-traversal-visits-only-the-blocks-its-postings-occupy).

**Measured on 2026-10-26**, Manjaro Linux, Intel Core i7-8850H (12 logical processors), .NET 10.0.13,
`ServerGC=True`, 15 GiB of RAM, one index per size in its own process, **on a quiet host**: the
one-minute load was 0.5–1.5 before every run and no process other than the lane held a core. The
builds were run **alternating** — baseline, after, after, baseline — so each side is two runs and the
latency columns are their mean; `p50` is the lane's own, no BenchmarkDotNet outlier removal. The lane
prints, per row, which pass the engine's own decision selects (`per-document`, `accumulator` or
`cursor`) and asserts it against the allocation that pass adds: the same query is run through an
engine forced to each accumulating pass, and the default engine's bytes per search must equal the one
the label names. A cursor row's clear share prints a dash, because it rents no accumulator to clear.
The before column is the library at `3eedf42` — the tree the lane commit sits on, before the cursor
pass existed; the after column is the tree this page describes. The 1,000,000 rows are the exception
and are marked as such below: both their columns are forced passes on this build.

| Documents | Query | df sum | Pass | Before p50 | After p50 | Before p99 | After p99 | Before alloc | After alloc |
|---:|---|---:|---|---:|---:|---:|---:|---:|---:|
| 10,000 | one tail term | 1 | per-document | 0.40 µs | 0.40 µs | — | — | 840 B | 840 B |
| 10,000 | three tail terms | 2 | per-document | 1.00 µs | 1.00 µs | — | — | 1,160 B | 1,160 B |
| 10,000 | one head term | 9,525 | accumulator | 131.5 µs | 134.5 µs | — | — | 672 B | 672 B |
| 100,000 | one tail term | 9 | cursor | 3.35 µs | **1.00 µs** | 4.40 µs | 2.30 µs | 648 B | 832 B |
| 100,000 | three tail terms | 29 | cursor | 4.10 µs | **2.20 µs** | 4.95 µs | 2.85 µs | 688 B | 1,008 B |
| 100,000 | one head term | 95,402 | accumulator | 1.24 ms | 1.28 ms | 1.42 ms | 1.38 ms | 672 B | 672 B |
| 500,000 | one tail term | 90 | cursor | 13.15 µs | **4.40 µs** | 15.15 µs | 5.05 µs | 672 B | 856 B |
| 500,000 | three tail terms | 220 | cursor | 19.85 µs | **7.85 µs** | 29.85 µs | 14.00 µs | 688 B | 1,008 B |
| 500,000 | one head term | 477,361 | accumulator | 5.19 ms | 5.24 ms | 5.75 ms | 5.49 ms | 672 B | 672 B |
| 1,000,000 | one tail term | 152 | cursor | 24.60 µs | **6.35 µs** | — | 9.40 µs | 672 B | 856 B |
| 1,000,000 | three tail terms | 389 | cursor | 36.15 µs | **12.50 µs** | — | 23.95 µs | 688 B | 1,008 B |
| 1,000,000 | one head term | 954,943 | accumulator | — | 10.78 ms | — | 11.38 ms | 672 B | 672 B |

**The 1,000,000 rows are not a checkout of `3eedf42`.** They are two runs of this build on
2026-10-29, with the accumulator forced for the before column and the cursor pass forced for the
after one, alternated inside one loop, and each cell is the mean of the two (the spread was
6.30–6.40 µs, 12.30–12.70 µs, and 10.05–11.51 ms for the head). The before `p99` is not tabled
because the lane prints a `p50` for a forced pass and no distribution behind it. The pre-change build
took the accumulator for every one of these queries because the cursor pass did not exist, which is
what makes the forced reading its equivalent; the head row has no before column because both builds
take that pass there, so the pair would be the same code twice. A same-day control at 100,000
documents reproduced the published after column exactly on the three-term query (2.20 µs) and the head
row without inflation (1.18 ms against 1.24–1.28 published); its one-term row read a 1.00 µs minimum
and a 1.50 µs median, which is the resolution of a one-microsecond measurement rather than a shifted
pass. That row is left as measured rather than re-taken. **The two tail queries are denser here than
at 500,000** — df 152 and 389 against 90 and 220 — because the generated vocabulary is held at 30,000
terms while the corpus doubles, so part of the 3.9× and 2.9× this row shows over the 500,000 row's
2.99× and 2.53× is density rather than size.

The two 10,000-document tail rows are below the accumulation floor (8 posting entries), so both
builds take the per-document loop and the cursor pass was never in play; the head row is dense and
stays on the accumulator at every size. The 10,000-document p99s are not tabled: the head's moved
between 181.6 and 323.0 µs across runs whose `p50` stayed at 131–135 µs, which is the host rather
than the pass. **The head rows are therefore the same code path in both builds**, and the differences
there (1.24 → 1.28 ms at 100,000, 5.19 → 5.24 ms at 500,000) are not attributed: the allocation is
identical and no mechanism for them was established.

The isolated clear the cursor pass removes is **2.2–2.4 µs at 100,000, 9.0–9.4 µs at 500,000 and
18.9–19.9 µs at 1,000,000** — 69–71 % of the one-term `p50` and 47–56 % of the three-term one before
the change at 100,000 and 500,000, and **79 % and 54 %** at 1,000,000. After it, the tail `p50` is
below the isolated clear at every size — by 3.1× at 1,000,000, where the clear alone is longer than
the whole search — which is what a search that does not clear a corpus-sized buffer looks like. The
allocation rises by **184 B** on a one-term query and **320 B** on a three-term one: a weight per
term, a `PostingArrays` per term, a cursor array and the sink object — O(query) bytes, against a
corpus-sized buffer that is rented (and was cleared) before. The per-term tables and the cursor
array have since been pooled and stack-allocated, so what the pass adds now is the sink and the
page; see [the block walk](#the-traversal-visits-only-the-blocks-its-postings-occupy).

### The traversal visits only the blocks its postings occupy

The block-at-a-time walk was still a walk of the *ordinal space*: it started at ordinal 0 and stepped
one 64-document block at a time to the end of the corpus, clearing the block's 64 score slots and 64
presence flags before discovering that a tail query holds nothing in most of them. At 10,000
documents that is 157 blocks for a query reaching ten; at 100,000 it is 1,563, and the cost grew with
the corpus while the postings did not.

The walk now asks its cursors where the next posting is, jumps to that posting's block, and tracks
presence in a 64-bit word rather than a flag span. A block costs a store to start and a
trailing-zero walk to emit, whatever its width, and the slots it does not touch are never cleared —
which is what makes the per-query cost follow the entries it reads instead of the blocks they span.
What the sink is offered is unchanged, document for document and in the same ascending ordinal order,
so the summation order, the ties and the page stay the ones the parity tests assert.

| Corpus | Query | df | Before `p50` | After `p50` | Before alloc | After alloc |
|---:|---|---:|---:|---:|---:|---:|
| 10,000 | `w3000x` | 10 | 15.54 µs | **1.94 µs** | 408 B | **264 B** |
| 10,000 | `w1000x` | 33 | 17.40 µs | **2.65 µs** | 408 B | **264 B** |
| 100,000 | `w20000x` | 9 | 106.64 µs | **1.64 µs** | 408 B | **264 B** |
| 100,000 | `w10000x` | 26 | 112.45 µs | **2.49 µs** | 408 B | **264 B** |
| 100,000 | `w3000x` | 111 | 126.54 µs | **8.30 µs** | 408 B | **264 B** |
| 100,000 | `w1000x` | 367 | 137.00 µs | **19.67 µs** | 408 B | **264 B** |

Measured 2026-12-16 on this host, alternating the two builds at a one-minute load of 1.2–2.5: the
before column is `a8e3861`, the after column this tree, both through `SearchInto` at `Limit: 10` with
the allocation from `GC.GetAllocatedBytesForCurrentThread` over 5,000 warmed calls and the `p50` of
seven timed rounds (20,000 calls a round at 10,000 documents, 2,000 at 100,000). A second pass at
load 12.3 read the same allocations and the same margins on the minima (15.94 → 2.21 µs at 10,000 /
df 10, 113.52 → 2.94 µs at 100,000 / df 9). The df 1 and df 3 queries are left out because both
builds take the per-document loop below the accumulation floor and read 512 B and ~1 µs either way —
the control that what moved is the traversal, not the page. The gap widens with the corpus (8.4× at
10,000 / df 10, 67× at 100,000 / df 9) because the walk this removes is the one that grew with it;
the 144 B the cursor query no longer allocates are the per-term weight and posting-array tables and
the cursor array.

The lane's own `--sweep --both` labels each row with the pass the engine takes and its `df`, so the
current build's cursor rows are the ones this table's after column measures; reproducing the before
column means checking out `a8e3861` and alternating the two builds, which the lane cannot do by
itself. The `DocumentAtATimeTests` cases pin the traversal itself — postings in the first block, on
both sides of a block boundary, in a middle block and in the partial last one — so a block skipped
past or revisited fails there rather than only in a lane.

**What it does not move — and the refit that followed.** The density cap fitted in October
(`df <= N/200`) was measured against an accumulator that cleared a corpus-sized buffer before every
search. Generation stamps removed that clear on 2026-11-03, so the crossing table above describes a
pass combination that no longer exists. Re-measured 2026-12-16 on this host with both passes forced
on one build and timed in alternating batches through `SearchInto` at `Limit: 10`, the accumulator
is ahead at every measured reach at or above the accumulation floor at 100,000 documents (cursor
1.14× at df 10 to 1.49× at df 250) and at 500,000 (1.13× at df 1,000 to 1.43× at df 2,505), and at
10,000 documents everywhere except df 10, where the cursor pass reads 0.91×. The lane's
`--sweep --both` through `Search` reads the same shape. The cap is therefore no longer a density
rule: the divisor is now 20,000, the same scaling as the accumulation floor, so the cursor pass is
taken only at the sparsest reach that takes an accumulating pass at all — and, below 160,000
documents where the cap sits under the floor of eight, not taken at all. A sparse query at or below
500,000 documents now takes the accumulator, which the lane's forced readings put 1.13–1.49× ahead
of the cursor pass at those reaches; the lane prints no `DISAGREES` row at 100,000 documents after
the change. What is not measured is any corpus above 500,000 documents, where the accumulator's
three corpus-sized arrays (16 bytes an ordinal) outgrow the processor cache and the crossing may
reappear; the floor-shaped cap leaves the pass in place at the sparsest reaches for that case.
`ScoringPassSelectionTests` pins the selection rule itself.

**The host is part of the measurement.** A run of the same after build while another session's SPLADE
encoder held about 590 % CPU (load 7.6) read **1.80 / 6.10 µs** at 100,000 with the cursor pass's
allocation (832 / 1,008 B) against 1.00 / 2.20 µs on the quiet host. The pass did not change — the
corpus and the reach decide it, not the load — the latency did, by 1.8× and 2.8×. That is why the
table records the load it was taken at and why the lane asserts and prints the pass: a contended run
and a different traversal look the same in a `p50` column and not in an allocation column.

**The density crossing, measured with `--sweep`** (the baseline build against the build that carries
the cursor pass, alternating them; the shipped build takes the cursor pass only at or below the cap,
so the losing rows are the reason the cap exists):

| Documents | Last reach that won | Before → After | First reach that lost | Before → After | Cap (`df <= N/200`) |
|---:|---:|---|---:|---|---:|
| 25,000 | 250 | 12.10 → 11.60 µs | 1,005 | 36.50 → 38.70 µs | 125 |
| 50,000 | 250 | 11.30 → 9.90 µs | 5,014 | 144.60 → 107.30 µs | 250 |
| 100,000 | 250 | 11.00 → 10.00 µs | 1,002 | 45.00 → 48.80 µs | 500 |
| 500,000 | 1,000 | 57.90 → 50.60 µs | 5,006 | 143.80 → 155.00 µs | 2,500 |

The 10,000-document row is not in this table: it was measured again with both passes timed on one
build, and its df 50 point is a tie rather than a win, so it belongs to the interval below. The four
rows here have not been re-measured that way.

The 50,000 row's losing point is the doubtful one: the baseline's `p50` there was 144.6 µs against a
minimum of 82.0, while the cursor pass read 107.3 against 105.5, so the relative order of the medians
rests on a noisy baseline. **Not measured:** the exact crossing between each pair of points, and any
corpus size other than those four; the cap is set inside the interval at every measured size, not on
a fitted curve.

**Both passes on one build, alternated (`--both`).** The table above alternates two *builds*, so at a
row where both of them take the same pass, the difference between its two numbers is drift and not a
pass — which is what the 50,000-document row's note says in other words. `--both` times the
accumulator and the cursor pass on the same index, the same query and the same session, one of each
per iteration, so a scheduler hiccup or a collection moves all the readings together instead of
charging itself to one of them. Every reading below is three runs on 2026-10-28, on the host named
above at a one-minute load of 2.5-2.9; the rows above were taken at 0.5-1.5, which is part of why
their margin is larger than these.

| corpus | the cursor pass wins by | tie | the accumulator wins by |
|---|---|---|---|
| Zipf, 10,000 documents | 1.12× at df 10 | df 25 (1.05-1.10×) and df 50 (1.00-1.04×) | 1.09-1.11× at df 250, 1.18-1.32× from df 1,000 |
| ArguAna, 8,674 real documents | 1.40× at df 10, 1.08-1.17× at df 25 | df 50 (1.00-1.05×) | 1.13-1.18× at df 250, 1.17-1.28× from df 1,003 |
| TREC-COVID, 171,332 real documents | 8.67-10.20× at df 10, 3.39-3.65× at df 50, 1.23× at df 500 | df 1,000 (1.00-1.01×), df 2,500 (1.09×) | 1.13× at df 4,993, 1.14-1.18× at df 19,901 |
| Quora, 522,931 real documents | 5.68-5.95× at df 50, 2.00-2.04× at df 250, 1.53-1.55× at df 500, 1.16-1.19× at df 1,002 | df 2,493 (1.02-1.05×) | 1.08-1.15× at df 4,984, 1.17-1.21× at df 18,802 |

The crossing is an **interval, 25 < df < 250, and it is the same interval on both small corpora**, with
the tie at df 50. The rule caps at `ordinalSpace / 200` — 50 at 10,000 documents and 43 on ArguAna — so
it sits inside that interval on a corpus whose document lengths run from 0 to 1,014 tokens (p50 64,
mean 85.9, p95 268) where the synthetic one holds every document at exactly 50. **The divisor
therefore transfers, and nothing in the rule changed.** The 10,000-document row this table used to
carry read 2.80 → 2.50 µs at df 50, a 1.12× win for the cursor pass; the two-pass instrument reads
that point as a tie (cursor 2.70-2.80 µs against accumulator 2.70-2.90 µs over three runs), so the
row is withdrawn and replaced by the interval above.

**It moves up with the corpus, at the rate the divisor encodes.** Four sizes, two of them real
corpora the quality table does not score:

| corpus | documents | the clear | the crossing | the cap (`N/200`) |
|---|---:|---:|---|---:|
| Zipf 1.07 | 10,000 | 0.10 µs | 25 < df < 250 | 50 |
| ArguAna, real | 8,674 | 0.10 µs | 25 < df < 250 | 43 |
| TREC-COVID, real | 171,332 | 4.6 µs | df 1,000-2,500 | 856 |
| Quora, real | 522,931 | 9.3-9.6 µs | df 2,500-4,984 | 2,614 |

The crossing grows with the ordinal space and the cap follows it, which is the whole claim the divisor
makes. At Quora's 522,931 documents the cursor pass wins 5.68-5.95× at df 50, 2.00-2.04× at df 250,
1.53-1.55× at df 500 and 1.16-1.19× at df 1,002; the two **tie at df 2,493** and the accumulator wins
1.08-1.15× at df 4,984 and 1.17-1.21× at df 18,802. The cap of 2,614 lands between that tie and the
row where the accumulator is ahead, so the engine gives up the pass within one row of the point where
it stops helping — and the most it forgoes is a few percent. The clear is **9.3-9.6 µs** there, the
same as the synthetic 500,000 row's 9.0-9.4, and the tail is where it shows: a fifty-document query
costs 1.8-1.9 µs under the cursor pass against 10.8-11.3 µs under the accumulator.

TREC-COVID, at 171,332 real biomedical abstracts over 211,708 terms — lengths 0 to 18,964 tokens, p50
21, mean 105.5 — puts the crossing at df 1,000-2,500 with a clear of 4.6 µs, 21 % of a df 1,000
query's 21.8 µs, and the cursor pass 8.7-10.2× ahead on a ten-document query. Two runs each, at load
1.22-1.60, every row within 5 % of its twin.

What that does not say: **both real corpora have degenerate lengths** — TREC-COVID's p50 is 21 tokens
beside a maximum of 18,964, and Quora is a corpus of questions, p50 9, mean 10.9, maximum 215. Neither
is typical web text, and the length half of BM25's contribution is what a different distribution would
move. The clear is one byte an ordinal, so at 1,000,000 real documents the fixed cost would be twice
Quora's and the crossing would sit higher again; that size is not measured on real text. The four
build-alternating rows above are not re-measured, and the interval is wide everywhere: the measurement
says the cap is inside it, not that 200 is the best divisor in it.

```bash
# the real corpora, sweep only: a real vocabulary has no w1x, so the fixed shapes are skipped
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- cursor --corpus arguana --sweep --both
# fetched once and md5-pinned in the lane; 74 MB and 16 MB
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- cursor --corpus trec-covid --sweep --both
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- cursor --corpus quora --sweep --both
```



**Not the same answer as pruning.** Block-max WAND skips posting entries; this pass reads the ones the
crossing allows it to and changes the traversal instead. On the tail queries the pruning lane measures
0.0 % and 0.5 % skipped, so there is nothing for a bound to win there, and the head term's 96.5 %
skipped share is a different question. The two are complementary and neither subsumes the other.

**What is not measured.** Phrases, required/prohibited operators, field scopes and expansions: those
queries decline the accumulating pass entirely and keep the per-document loop, so they are untouched
here. *This* section measures the plain tail query and the head term at `Limit: 10`, with the default
BM25, `k1 = 1.5`, `b = 0.75`, the default tokenizer and the in-memory index. Filters and facets were
checked for parity and are not timed. The segment-backed store path was checked for parity (a
committed store opened with `decodedCacheEntries` lends its arrays; one without the cache falls back to
the accumulator and serves the same page) and is timed in the [store lane](#store-lane-store-what-the-deployable-path-costs-per-query)
below. P99 under concurrency, query mixing, other analyzers, other scorers, other `Limit` values and
corpora above 1,000,000 documents are not measured in this lane.

## Store lane (`store`): what the deployable path costs per query

Every latency above is measured on `InMemoryTextIndex`, built in the process that times it. That is the
right instrument for comparing scorers and scoring passes, and it is not the path a service runs: a
corpus that survives a restart lives in `SegmentedTextIndex`, and what a deployment needs to know is
what a query costs **after a reopen**.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- store 100000
```

Four configurations over the same 100,000-document Zipf corpus and the same three queries as the cursor
lane: the in-memory index, the store opened as an array, the same with a 200,000-entry decoded-postings
cache, and the store mapped. Two runs on 2026-10-29 at a one-minute load of 1.4-1.5, every p50 within
5 % of its twin.

**Write, commit, reopen.** Building the in-memory index takes **4.5-4.7 s**. Writing the same documents
into a store is **1.2-1.3 s** of overlay plus **0.82 s** of commit, which lands **57.5 MB** in one
segment file. Opening that segment takes **24-29 ms** — about **170×** less than building it — and that
is what the durability story is worth: a restart re-reads 57.5 MB instead of re-tokenising the corpus.

**Write-path allocation, profiled on the 20,000 x 124-token / 100,000-term shape (journal disabled).**
`GC.GetAllocatedBytesForCurrentThread` is deterministic here; wall times were measured on the same
host and are only indicative because the host is shared. Several passes cut the overlay build and the
commit:

| Operation | Before | After | What moved |
|---|---:|---:|---|
| `store.Index` | 170.13 MB | **133.2 MB** (-36.9 MB, -21.7 %) | reusable touched scratch (-20.3 MB), postings merged into the term entry instead of a second dictionary (-7.7 MB), then term-level positions/postings arrays pooled on growth (-8.8 to -9.0 MB); the body is tokenized once instead of twice and fields twice instead of three times |
| `Commit` (index already built) | 136.20 MB | **62.82 MB** (-73.4 MB, -53.9 %) | array mode adopts the segment bytes it just wrote rather than `File.ReadAllBytes`ing them again (-57.9 MB); flush resolution passes spans to the segment/overlay instead of materializing 200,000 term strings (-8.0 MB); the overlay-only vocabulary is sorted from one array and the writer sorts that array in place instead of building two 100,000-entry lists (-5.0 MB); array mode reuses the flush index and the writer drops its duplicate length and term-offset arrays (-2.5 MB) |

The overlay's new `PooledList<T>` keeps 4- and 8-element arrays plain (a rare term pays no more than
the list it replaced) and returns arrays of 16 elements and up to `ArrayPool` on growth, or when a term
is removed from the overlay. A single fresh build reads 133.34 MB and a second build in the same
process reuses pooled arrays down to 133.16 MB; the old exact figure was 142.16 MB after the first
write-path pass, so the list-growth reallocation was ~9 MB of the 142 MB.

The vocabulary copy was the next-largest piece of the commit's overhead above the 57.89 MB segment:
`CollectDistinctTerms` used to sort an overlay-terms list, insert every key into a growing merge list
and then copy that list to an array, and `SegmentWriter.Plan` copied that array into another growing
list. Sorting one array directly and sorting the flush source's one-shot array in place takes
`Commit` from 70.33 MB to **65.34 MB** (-5.0 MB, -7.1 %); the segment stays byte-identical.
The remaining commit overhead above the segment is now mostly arrays the writer needs while building
it. Array mode without a decoded cache now keeps the `SegmentTextIndex` the flush already built over
the same bytes instead of opening a second id map and 20,000 id strings (the chain passes its tokenizer
to the flush), and `SegmentWriter.Build` uses the plan's postings lengths directly and computes each
term-table offset by walking the known entry sizes, dropping two 100,000-int arrays: **65.34 → 62.82 MB**
(-2.5 MB, -3.9 %), leaving 4.93 MB above the 57.89 MB segment.

The segment is byte-for-byte the same size, **57,887,222 B**. Warm timings moved in the same direction
but stayed host-bound: `Index` read ~1.6-2.0 s before against ~1.0-1.6 s after, and warm `Commit` read
~475-492 ms against ~434-461 ms. `SegmentSourceMode.Mapped` still maps the file, since it does not hold
the array in the first place.

| query | in-memory | store, array | store, array + cache | store, mapped |
|---|---:|---:|---:|---:|
| one tail term (df 9) | 1.00 µs | 6.30 µs | **3.20 µs** | 12.90 µs |
| three tail terms (df 29) | 2.20 µs | 10.20 µs | **6.25 µs** | 27.70 µs |
| one head term (df 95,402) | 1.20 ms | 1.66 ms | **1.32 ms** | 1.90 ms |

The store is **3.2× to 6.3×** the in-memory index on a tail query and **1.1× to 1.6×** on a head term,
depending on how it is opened. The cache is not a small win on the tail: it is what lets the
document-at-a-time cursor pass run at all, since a store without one cannot lend flat posting arrays. At
10,000 documents the same row reads 2.40 µs with and without the cache, and the reason is the
accumulation floor rather than the cache — that corpus's tail query has one posting entry, below the
eight the accumulating path needs, so neither configuration reaches either pass.

**Mapping is not a constant multiplier.** `docs/indexing.md` records 1.10-1.14× for the mapped mode
against the array one. This lane reads **2.0×** on the 1 µs tail query and **1.14×** on the 1.2 ms head
query: a mapped read is an OS call and a page fault per block, which is the whole cost of a query that
takes a microsecond and a rounding on one that takes a millisecond. The multiplier belongs with the
query, not with the mode.

**Re-measured after the fetch buffer became per thread** (`3f5e1f5`, 2026-11-02), because that fix
changed what the mapped path does per block. Two runs read 12.80 / 27.40 µs and 1.87 ms mapped against
the 12.90 / 27.70 µs and 1.90 ms above, so a fix that removed a wrong answer under concurrency cost the
mapped mode nothing at this resolution.

**A store search allocates 6.6-7.8 KB per query against 0.7-1.0 KB in memory**, and that is the page
rather than the index: the store decodes the documents it returns, while the in-memory index hands back
objects it already holds. Reading the two allocation columns as one comparison would compare what a
response costs to build against what it costs to borrow.

**The cache's budget is a cliff, and until 2026-11-02 it was a cliff with a 3.8 MB bill.** The lane's
cache holds 200,000 posting entries per segment, which covers the head term of a 100,000-document corpus
(95,402 entries) and not that of a 500,000-document one (477,361):

| query | in-memory | store, array | store, array + cache | store, mapped |
|---|---:|---:|---:|---:|
| one tail term (df 90) | 4.50 µs | 19.90 µs | **8.40 µs** | 44.60 µs |
| three tail terms (df 220) | 8.10 µs | 35.80 µs | **13.50 µs** | 93.60 µs |
| one head term (df 477,361) | 5.55 ms | 8.03 ms | 7.97 ms | 9.13 ms |

The tail still halves, because the cache is what lets the cursor pass run, and the head stops
benefiting, which is what a budget that cannot cover it should look like. What it looked like before the
fix was worse in two ways. `SegmentTextIndex` allocated `int[df]` twice before asking the cache whether
it could keep the result, so the head query allocated **3,825,832 bytes a search** — 3.8 MB in the large
object heap, 562× the 6,808 the same query costs without a cache. And the accumulation path returned as
soon as the cache declined, so the term contributed **nothing** and the page came back empty; the lane's
own "returned no document" check is what found it. Both are fixed — the budget is checked before the
allocation, and a declined term falls through to the block walk — and `CursorPassParityTests` now pins
the page against the in-memory index with a cache too small to hold the term, so neither returns
silently.

The 500,000 latencies above are one run at a one-minute load of about 10, with another session building
on the same host, so they are inflated and the columns were not measured alternately; the allocation
figures and the empty page are exact and do not depend on the host.

**What is not measured.** One corpus (Zipf, 50-token documents), one host, `Limit: 10`, the default
BM25 and tokenizer, and the write with the journal disabled — the journal's per-write cost under each
flush policy is `docs/indexing.md`'s table, measured by `StoreWriteBenchmarks`. Concurrency is the
`concurrency` lane's subject and is measured on the in-memory index; the store under 1/2/4/8 callers is
not measured. Nor are the overlay's read path (`Add` before `Commit`), `Merge`, a store whose segment
does not fit the page cache, or any corpus larger than 100,000 documents — other than the 500,000 row
above, which was taken once and is marked as contended.

**Block-bound pruning was built, measured, and removed.** `SearchOptions.PruneByBlockBound` let the
document-at-a-time pass skip a document whose summed block bounds could not reach the page; it was
correct — the same page for seven scorers at three page sizes on both indexes — and it was removed on
2026-11-03 after the measurements below, because on no shape did it beat the pass the engine already
chooses. The figures stay here as the record, and the pruning lane above stays as the instrument that
priced the skips in entries before any of it was written.

| shape, depth 100 | accumulator | cursor pass | cursor pass + prune |
|---|---:|---:|---:|
| 100,000 docs, 20 mixed terms | **2.45 ms** | 8.33 ms | 4.84 ms (−42 %) |
| Quora, 522,931 docs, 20 mixed terms | **8.08 ms** | 34.28 ms | 19.89 ms (−42 %) |
| 500,000 docs, 20 mixed terms | **12.13 ms** | 44.01 ms | 16.09 ms (−63 %) |
| TREC-COVID, 171,332 docs, 20 mixed terms | **3.96 ms** | 14.73 ms | 15.10 ms |
| 100,000 docs, 10 heaviest terms | **3.62 ms** | 9.70 ms | 19.17 ms (+98 %) |
| 500,000 docs, 10 heaviest terms | **17.50 ms** | 44.67 ms | 86.38 ms (+93 %) |

**What the numbers establish.** A pivot — order the live terms by their current ordinal, accumulate
their window bounds until the pile can reach the page, skip everything before that ordinal — does what
the technique promises on a query of mixed terms: **42 % off the pass at 100,000 and at 522,931
documents, 63 % at 500,000**. It loses on a query of heavy terms, where the pile crosses on the first
term and nothing can be skipped, and there the ordering costs twice the pass. And the pass it
accelerates is **2.5-4.3× behind the accumulator** on every row, so even the 63 % ends **1.33× behind
the accumulator at 500,000** — the engine's choice, on every shape measured.

**Why it cannot win here, in one sentence per reason.** The accumulator folds ten posting lists once
into a rented buffer; the document-at-a-time pass pays a per-document scan instead, and pruning has to
recover 3× before it recovers anything. The bounds have no slack: all-heavy terms sum far above any
document's score, a mixed query's one heavy term dominates the sum, and a tail query's candidates tie
exactly at the top of the page, where the tie-break forbids skipping. And what a skip saves here is
arithmetic, not I/O — the postings are already flat arrays or decoded into the cache — so a skipped
document buys nanoseconds while the pivot costs as much as scoring one.

**A controller was tried and rejected, five ways**: barren pivots at 32 and 4 096, entries skipped per
pivot at three thresholds, and the fraction of pivots crossing on the first term at 75 % and 50 %. Each
either kept both shapes or disabled both — a heavy query skips short ranges occasionally and crosses
late often enough to look mixed. Nothing cheap separates "twice as slow" from "42 % faster"; running
the query twice would, and that pays the loss to learn it.

The cursor lane keeps `--wide K`, `--mixed K` and `--depth N`, which measure the passes themselves and
are how the table above was taken; the `wand` lane keeps counting the entries a block bound could skip.
What does not exist is a way to ask the engine to prune, because there is no shape in this repository
where that would be the better request.

## Dense quantisation lane (`quantize`)

`InMemoryVectorSearchEngine` holds its vectors in one contiguous float32 block: 384 components is
1,536 B per document, or about 1.5 GB at 1,000,000 documents. `InMemoryVectorSearchOptions` can store
the same rows as signed bytes plus one scale per row instead, and scan them in the quantised domain;
this lane measures what that costs in ranking and what it saves in memory and time. It is a direct
run rather than a BenchmarkDotNet class for the scale lane's reason: the block it measures is the
thing being built, and a job that rebuilt it per invocation would measure the build. One engine per
representation is built per size, timed, and released before the next is built.

```bash
# the three smaller sizes in the table below
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- quantize --sizes 10000,100000,500000 --queries 200
# the 1,000,000 row, which is opt-in for the memory it holds
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- quantize --sizes 1000000 --queries 200
# the default lane: the three smaller sizes, 200 queries
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- quantize
```

The lane reads the cached `multilingual-e5-small` vectors the evaluation harness writes
(`bench/LexiSharp.Eval/data/<corpus>/e5-small.docs.bin`, `.queries.bin` and `.json`, produced by any
`--dense` run). With no cache it falls back to a deterministic Gaussian pool and says so in its
header; the rows below are from the cache.

**Representation.** Symmetric per-vector int8: `scale = max|v| / 127` and `qᵢ = round(vᵢ / scale)`
clamped to `[-127, 127]`, so the largest component of each row uses the full range and the stored row
is `scale · q`. The float32 block is not retained beside it. Two decisions worth naming:

- **The norm is recomputed in the quantised domain**, `Σqᵢ²`, accumulated once at insert over the
  integer components. The float vector's norm is *not* carried: it is the length of a vector the
  scan never reads, and dividing by it would make the quantised cosine of a document with itself
  less than 1 while leaving the vectors unchanged.
  `TheQuantizedCosineAgainstItsOwnStoredVectorIsOne` pins it. The stored quantity is the integer sum
  rather than `scale²·Σqᵢ²` because the per-vector scale is a common factor of the dot product and
  of the norm — it cancels — and a row whose components sit near the bottom of the float range would
  otherwise underflow its own squared norm to zero and silently stop matching.
- **The scale is still stored**, because it is what defines the dequantised row `Export` hands back
  and what keeps a re-imported corpus on the same components.

**Corpus and query set.** The real pool is the three caches the harness has on this host: ArguAna
(8,674 documents, 1,406 queries), NFCorpus (3,633, 3,237) and SciFact (5,183, 1,109) — 17,490
document vectors and 5,752 query vectors, all 384-dimensional unit vectors.

- **10,000 documents, real.** The first 10,000 pooled document vectors (ArguAna's 8,674, then
  NFCorpus's first 1,326).
- **100,000, 500,000 and 1,000,000 documents, synthetic.** No cached corpus here is larger than
  ArguAna's 8,674 documents, so a larger real corpus is not available without encoding one. Those
  rows are drawn from a **64-cluster Gaussian fitted to the real pool**: k-means centers, each
  document a draw around its center with that cluster's RMS residual, renormalized. The fit preserves
  the concentration of the real embedding distribution rather than assuming isotropic random
  directions, which is what makes the quantisation error comparable; it is still a fitted corpus, not
  a retrieval result, and the lane labels the column.
- **Queries: 200 real query vectors at every size**, the first 200 in the pool (ArguAna's), at
  `Limit: 10`. Recall@10 is the overlap between the int8 top 10 and the float32 top 10 for the same
  query on the same vectors.
- Both engines receive the vectors through `Import`, the stored-vector path, so no encoder runs and
  no ONNX session is in the measurement. Each is warmed for five seconds of wall time on the same
  calls that are timed, then 200 searches are timed individually.

**Measured on 2026-10-26**, on Manjaro Linux, Intel Core i7-8850H (12 logical processors),
.NET 10.0.13, `ServerGC=True`, 15 GiB of RAM. The six rows at 10,000–500,000 documents are two runs
of the first command (A, then B), taken while other sessions were building on the host, load average
3.2–3.3. The two 1,000,000-document rows are two runs of the second command after those sessions'
encoders had finished: load average 1.9 and 2.5 at the start of the two runs, 2.5 and 3.1 at the
end. Recall and the byte counts are deterministic and identical across all four runs; the timing
columns are each run's own.

A third 1,000,000-document run, started while two SPLADE encoders with 6 threads each were loading
the machine (load average 16–22 on the 12 logical processors), read p50 **286.5 / 171.2 ms** — 2.8×
and 2.9× the quiet values — with the same recall and the same byte counts. The latency columns are
read at the load stated for them; the recall and memory columns are not.

| Documents | Corpus | Representation | Engine B/vector | Payload B/vector | recall@10 | p50 (A / B) | mean (A / B) | ns/document (A / B) |
|---:|---|---|---:|---:|---:|---:|---:|---:|
| 10,000 | real | float32 | 2,635 | 1,540 | — | 1.00 / 0.84 ms | 1.02 / 0.87 ms | 101.7 / 86.6 |
| 10,000 | real | int8 | 754 | 392 | 0.9885 | 0.49 / 0.51 ms | 0.50 / 0.54 ms | 49.8 / 53.5 |
| 100,000 | synthetic | float32 | 2,117 | 1,540 | — | 9.12 / 9.24 ms | 9.18 / 9.79 ms | 91.8 / 97.9 |
| 100,000 | synthetic | int8 | 612 | 392 | 0.9735 | 5.57 / 5.72 ms | 5.61 / 5.79 ms | 56.1 / 57.9 |
| 500,000 | synthetic | float32 | 1,699 | 1,540 | — | 46.13 / 45.55 ms | 48.58 / 45.89 ms | 97.2 / 91.8 |
| 500,000 | synthetic | int8 | 495 | 392 | 0.9710 | 28.91 / 27.86 ms | 29.24 / 29.63 ms | 58.5 / 59.3 |
| 1,000,000 | synthetic | float32 | 1,701 | 1,540 | — | 103.93 / 102.97 ms | 104.52 / 103.38 ms | 104.5 / 103.4 |
| 1,000,000 | synthetic | int8 | 498 | 392 | 0.9755 | 59.75 / 59.79 ms | 59.99 / 60.18 ms | 60.0 / 60.2 |

**What the columns mean.**

- **Payload B/vector** is the layout's cost per stored row: `4·dimension + 4` for float32 (components
  plus the cached squared norm) and `dimension + 4 + 4` for int8 (components, scale, squared norm).
  At 384 dimensions that is **1,540 B against 392 B, a factor of 3.93** — a quarter of the payload,
  less the two scalars that do not shrink.
- **Engine B/vector** is the measured managed-heap delta of building the engine, divided by the
  document count: `GC.GetTotalMemory(forceFullCollection: true)` before and after the `Import`, with
  the corpus and the `SearchDocument` array allocated before the first reading so they are outside
  the delta. It is larger than the payload at 10,000 and 100,000 documents because the slot block
  doubles from 16 and the measured figure includes that slack (131,072 slots for 100,000 documents is
  31 % slack; 524,288 for 500,000 and 1,048,576 for 1,000,000 are 4.9 %) plus the per-slot document
  array and the two dictionaries keyed by document id, which cost the same in both representations.
  The measured ratio is therefore **3.4–3.5×** rather than 3.93×, and a corpus that lands just under
  a power of two gets the larger ending.
- **recall@10** is the fraction of the float page's slots the int8 page reproduces. On the real
  10,000-document row it is **0.9885**; on the fitted corpora it is **0.9735**, **0.9710** and
  **0.9755** at 100,000, 500,000 and 1,000,000. More documents means more near-ties for quantisation
  to reorder, but the three fitted points are not monotone in size and none of them is a trend line
  for a real corpus: the only real point is at 10,000.
- **ns/document** divides the total measured milliseconds by documents × queries. It is the scan's
  per-candidate cost, and it is what the latency difference actually is: 87–105 ns for float32
  against 50–60 ns for int8, a little over half at every size (1.6× at 500,000, 1.7× at 1,000,000).
  The int8 row moves a quarter of the bytes in about half the time, so the scan is **not
  memory-bandwidth-bound at these sizes**: the widening (`sbyte → short → int`), the conversion to
  float and the multiply cost more per element than the float32 path's two-chained FMA, and a kernel
  built for integer dot products would have more headroom. That is not measured here, and the
  **1.6–2.0×** p50 ratio is what this kernel reads.

**What this changes about the default.** Nothing. `InMemoryVectorSearchOptions.Quantization`
defaults to `VectorQuantization.None`, the float32 block and its scan are the code path they were,
and `VectorQuantizationTests` pins the default engine's `Export` to the provider's vectors exactly.
Quantisation is opt-in because a 1–3 % loss of the float page is a property of the model and the
corpus: 0.9885 on `multilingual-e5-small` is a measurement of this model on this corpus, not a
tolerance for another one.

**What the 1,000,000 row costs to take.** It is opt-in because of the memory, and that memory is
measured: across the two runs the host's used total peaked at **9.5 GiB of its 15 GiB**, and
**5.7 GiB** stayed available. The engine's managed heap is 1,701 B per vector for float32 and 498 B
for int8, so at 1,000,000 documents the block is **1.70 GB against 498 MB**, a ratio of 3.4× rather
than the payload's 3.93×. The lane holds the corpus, one engine and the `SearchDocument` array at
once and releases each size before building the next.

**Not measured.** Other embedding models, other dimensions (only 384 was measured; a smaller dimension
pays proportionally more for the scale and norm, a larger one less), dot-product rather than cosine
(the engine is cosine-only), ANN indexes, structured filters, `MinimumScore`, concurrency, and any
query set but the 200 ArguAna ones named above. The latency columns are `p50` and `mean` over 200
searches; no percentile beyond that, no distribution, and the six smaller rows were taken on a shared
host at the load stated above. The memory figure is managed heap only — no native, JIT, thread or
GC-structure memory — and the per-vector dictionaries are included at their measured cost, not
divided out.

## Concurrency lane (`concurrency`): one index at 1, 2, 4 and 8 callers

Every other timing on this page is single-threaded. `ConcurrentSearchTests` establishes that
concurrent read-only searches return what a lone search returns; it says nothing about throughput or
tail latency. The concurrency lane is the measurement for the question a server asks: one read-only
index, several callers, and what the opt-in `SynchronizedTextSearchEngine`'s read lock costs when the
wrapped and unwrapped engines are measured against each other in the same session.

```bash
# five interleaved runs per row — the measurement below
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- concurrency --runs 5
# the default is three runs per row
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- concurrency
```

A plain `dotnet run --project bench/LexiSharp.Benchmarks -c Release` still runs the BenchmarkDotNet
suite and nothing else.

**Corpus, queries and method.**

- One `InMemoryTextIndex` built from `CorpusFactory.CreateZipfDocuments(100_000, 50, 30_000)` — Zipf
  exponent 1.07, 50 words per document, a 30,000-term vocabulary — and one `RankedTextSearchEngine`
  over it with the default tokenizer and `Bm25Scorer`. Every worker searches that same instance.
- Three queries are issued round-robin 1:1:1, so the mix is not only the cheap case:

  | shape | text | `df` | hits at `Limit: 10` |
  |---|---:|---:|---:|
  | `tail-1` | `w20000x` | 9 | 9 |
  | `tail-3` | `w20000x w25000x w29000x` | 29 (sum) | 10 |
  | `head-1` | `w1x` | 95,402 | 10 |

  The head query is in 95.4 % of the corpus and costs about a millisecond; the two tail queries cost
  microseconds.
- Each shape — one engine kind at one caller count — is warmed for **five seconds of wall time**, not
  a call count, because tiered compilation promotes the search chain at roughly 0.5–0.7 s on this
  host; the scale lane's section above records the measurement that established it. Workers are
  dedicated threads released from a gate together, not pool threads.
- Each run is a **2 s timing pass plus a separate 1 s allocation pass**. Throughput is completed
  searches divided by the wall time from gate release to the last worker's exit; p50 and p99 are
  nearest-rank over every call the run made; allocation per search sums each worker's
  `GC.GetAllocatedBytesForCurrentThread` delta and divides by the calls, after 64 unpriced calls per
  worker so the pooled score buffers are in place.
- Five runs per row. Raw and synchronized alternate within a run number and the order flips on every
  run, so neither side is always measured second. The per-call interval contains two
  `Stopwatch.GetTimestamp()` reads and no correction is applied.

**Host, and how quiet it was.** Measured on 2026-10-25 starting 22:16 local time: Manjaro Linux,
Intel Core i7-8850H (6 physical cores, 12 logical processors), .NET 10.0.13, `ServerGC=True`,
latency mode `Interactive`, 15.2 GiB of RAM. `vmstat` read the host 90 % idle immediately before the
run; the 1-minute load average was **1.9 at the start and 5.7 at the end**, the latter including this
lane's own eight worker threads. `ps` showed no other agent's build or test process running at the
start of the pass. A second
five-run pass eight minutes earlier read 2,867 / 5,562 / 9,490 / 12,329 searches/s for the four raw
rows — **within 2 %** of the table below in both directions. An earlier pass made while another
session's test suite was running read 1,952 searches/s at one caller raw against 2,841 here, 31 %
low; it is not used. The absolute rates are this host's and this hour's; the raw/synchronized
comparison is what the interleaving buys, and the spread is stated with every row.

**Measured — median of five runs, min–max across those runs in parentheses:**

| callers | engine | throughput (searches/s) | mix p50 | mix p99 | allocation/search |
|---:|---|---:|---:|---:|---:|
| 1 | raw | 2,841 (2,765–2,872) | 4.73 µs (4.61–4.94) | 1.34 ms (1.29–1.80) | 669 B |
| 1 | synchronized | 2,858 (2,818–2,875) | 4.69 µs (4.46–4.82) | 1.35 ms (1.29–1.42) | 669 B |
| 2 | raw | 5,630 (5,606–5,667) | 4.58 µs (4.49–4.67) | 1.39 ms (1.34–1.57) | 669 B |
| 2 | synchronized | 5,634 (5,553–5,666) | 4.74 µs (4.56–4.84) | 1.39 ms (1.36–1.53) | 669 B |
| 4 | raw | 9,636 (9,290–10,312) | 5.70 µs (5.28–6.02) | 1.66 ms (1.57–1.80) | 669 B |
| 4 | synchronized | 9,603 (9,309–9,630) | 5.78 µs (5.68–6.13) | 1.69 ms (1.59–1.93) | 669 B |
| 8 | raw | 12,068 (11,768–12,346) | 9.54 µs (9.36–9.66) | 2.75 ms (2.74–2.77) | 669 B |
| 8 | synchronized | 12,279 (12,007–12,419) | 9.58 µs (9.49–9.62) | 2.77 ms (2.74–2.78) | 669 B |

The allocation column is the five-run median; the per-run range is 669–673 B on every row.

`synchronized / raw`, as the ratio of the five-run medians with the per-run ratio range beside it:

| callers | throughput | mix p50 | mix p99 |
|---:|---:|---:|---:|
| 1 | 1.006× (0.992–1.028) | 0.990× (0.933–1.017) | 1.006× (0.764–1.058) |
| 2 | 1.001× (0.990–1.006) | 1.035× (1.013–1.061) | 1.001× (0.934–1.024) |
| 4 | 0.997× (0.934–1.037) | 1.014× (0.944–1.092) | 1.019× (0.939–1.126) |
| 8 | 1.017× (0.973–1.046) | 1.004× (0.982–1.019) | 1.007× (0.997–1.009) |

Per query, median of the five run `p50` / `p99` values:

| callers | engine | `tail-1` p50 / p99 | `tail-3` p50 / p99 | `head-1` p50 / p99 |
|---:|---|---:|---:|---:|
| 1 | raw | 3.74 / 21.74 µs | 4.43 / 19.04 µs | 1.02 / 1.48 ms |
| 1 | synchronized | 3.71 / 20.97 µs | 4.34 / 21.27 µs | 1.01 / 1.53 ms |
| 2 | raw | 3.77 / 13.28 µs | 4.44 / 15.33 µs | 1.02 / 1.77 ms |
| 2 | synchronized | 3.87 / 14.92 µs | 4.53 / 14.16 µs | 1.01 / 1.66 ms |
| 4 | raw | 4.50 / 21.35 µs | 5.34 / 22.78 µs | 1.18 / 1.92 ms |
| 4 | synchronized | 4.57 / 23.48 µs | 5.41 / 25.54 µs | 1.19 / 1.95 ms |
| 8 | raw | 7.65 / 17.16 µs | 8.67 / 17.00 µs | 1.56 / 2.77 ms |
| 8 | synchronized | 7.63 / 16.71 µs | 8.28 / 17.61 µs | 1.51 / 2.80 ms |

**What the rows say.**

- **The read lock is at the edge of this lane's resolution, and no direction is established.**
  Throughput is at parity at every caller count — the medians are 0.997×–1.017×, and every per-run
  range includes 1.0. The mix p99 medians are 1.001×–1.019×, and those ranges include 1.0 too, though
  one four-caller p99 run reached 1.126×, so the median statement is not a bound on the tail. The
  one per-run range that excludes 1.0 is the mix **p50 at two callers**: 1.013×–1.061×, a 3.5 %
  median increase. The same comparison is 1 % *lower* at one caller and 0.4 % higher at eight, so it
  does not describe a fixed cost that survives the caller count, and it is left as this host's
  drift rather than promoted to a finding. The honest bound is that, on the median, the read pair
  costs at most a few percent of a 4–10 µs tail call here, which confirms the conclusion the type's
  remarks state while making the measurement reproducible.
- **Throughput scales sublinearly, and the head query is why.** Relative to one caller, the raw rows
  read 1.98× at two callers, 3.39× at four and 4.25× at eight. The `head-1` p50 rises from 1.02 ms at
  one caller to 1.18 ms at four and 1.56 ms at eight, and the tail p50s roughly double, because
  eight workers on six physical cores are sharing the same execution units and memory bandwidth; the
  lane measures callers, not cores.
- **The mix p99 is the head query's tail, not the tail queries'.** Because the mix is 1:1:1, the 99th
  percentile of all calls falls inside the head distribution; the per-query table is what separates
  them. Per-query p99 across caller counts is noisy in both directions (13.3–23.5 µs for `tail-1`
  across the eight rows) and is not a scaling curve; read the mix row for load and the per-query
  p50 rows for shape.
- **Allocation is 669 B/search in every row.** Both engines and all four caller counts read the same
  five-run median, with a 669–673 B per-run range: the wrapper adds no measurable allocation, and the
  engine's rented score buffers return to `ArrayPool` rather than being charged per call. The 669 B is
  the returned page and the query's fixed cost, not index memory; this lane does not re-measure the
  index's retained bytes, which the scale lane reports separately.
- **The four-caller row's spread is larger than any difference in it.** Its raw throughput spans
  9,290–10,312 searches/s around a 9,636 median, while the synchronized median is 9,603; the per-run
  throughput ratio ranges 0.934–1.037. No direction is claimed there. The same caveat applies to the
  one-caller p99 ratio (0.764–1.058), whose low end is one raw run at 1.80 ms against a 1.34 ms
  median.

**What this lane does not measure.** Other machines, other core counts and NUMA placement; the
effect of SMT or CPU affinity; write concurrency — `Add`, `Remove`, `Clear` or `Index` while readers
search, which is the case `SynchronizedTextSearchEngine`'s write-lock remarks describe and this lane
does not touch; `AtomicEngineReference`'s swap path; filtered queries; other analyzers and scorers;
corpora other than 100,000 documents; sustained load beyond a two-second window; GC pause
attribution; and any latency statistic beyond p50 and p99 (no p99.9, max or full distribution).
`SearchOptions.Trace` and `SearchOptions.Costs` are also outside it: both are mutable per-request
collectors that a concurrent caller must give one instance per search (see
[observability](observability.md#per-query-cost-sheet-searchcosts)), and the lane attaches neither.
Correctness under concurrency is `ConcurrentSearchTests`'s job, not this lane's.

**The same callers against the store a deployment runs.** `--store` swaps the `InMemoryTextIndex` for a
committed `SegmentedTextIndex` opened with a 500,000-entry decoded cache, and `--mapped` opens it as a
mapping instead of an array; the corpus, the query mix, the worker loop and the warm-up are the ones
above. One run per row on 2026-11-03 at a one-minute load of 3-5, so these are single readings and not
the five-run medians the table above uses:

| callers | store, array | store, mapped |
|---:|---:|---:|
| 1 | 3,041/s, mix p50 7.36 µs | 2,906/s, 17.13 µs |
| 2 | 5,884/s, 7.73 µs | 5,117/s, 23.78 µs |
| 4 | 10,553/s, 8.55 µs | 9,410/s, 21.64 µs |
| 8 | 12,315/s, 13.99 µs | 11,291/s, 53.58 µs |

Throughput rises **4.1×** across eight callers against the eight it would take to be free, and the mix's
median grows 1.9× (array) and 3.1× (mapped) from one caller to eight. Allocation per search is 7,176 B
in every row and both modes, which is the page decode measured in the [store lane](#store-lane-store-what-the-deployable-path-costs-per-query)
and not a concurrency cost. Mapping costs 2.3× the array's median at one caller, the same direction the
store lane measures on a tail query and for the same reason: a mapped read is an OS call and a page
fault per block, which a cheap query feels and a millisecond query does not. The `sync` wrapper stays
within 3 % of raw in every row, as it does above: with no writers it is a read lock that never has to
wait for anything.

**What this does not establish.** It exercises concurrent searches through a mapped store — the path
whose fetch buffer became per thread on 2026-11-02 — but it does **not** verify the pages those searches
returned; the deterministic test for that is `SegmentReaderConcurrencyTests`, which drives the copy step
through a barrier rather than hoping for a schedule. A wrong answer would not fail this lane.

## PostgreSQL lane (`postgres`): what a search costs on stock PostgreSQL

The quality table in [evaluation](evaluation.md#the-sql-backends-on-the-same-corpora) says which
backend ranks better; this lane says what a search costs on the one that has to run where
`pg_search` cannot be installed. Same two BEIR corpora, same test queries, one process, one thread,
a page of 10, the engine's own pooled `NpgsqlDataSource` warmed, and a PostgreSQL 16 server in a
container on the same host.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- postgres \
  --dataset nfcorpus,scifact \
  --connection "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=lexisharp"
```

Measured 2026-11-16 on an 8-core Linux host, .NET 10.0.14, two passes over every query, p50/p95/p99
by nearest rank. The index is built once per corpus and shared by every row; the rows are
interleaved per query, so a gate budget does not inherit the previous row's cache state or its GC.

| corpus (documents) | engine | index | stats build | p50 | p95 | p99 | mean | q/s |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| NFCorpus (3,633) | `ts_rank_cd`, all terms | 3.3 s | — | 0.9 ms | 1.8 ms | 3.4 ms | 1.0 ms | 982 |
| NFCorpus | `ts_rank_cd`, any term | | — | 6.6 ms | 100.9 ms | 136.7 ms | 28.3 ms | 35 |
| NFCorpus | BM25, gate 250 | | 268 ms | 5.0 ms | 17.6 ms | 25.3 ms | 7.0 ms | 143 |
| NFCorpus | BM25, gate 500 | | 224 ms | 7.0 ms | 28.4 ms | 38.9 ms | 10.5 ms | 95 |
| NFCorpus | BM25, gate 1,000 (default) | | 210 ms | 10.0 ms | 55.2 ms | 66.0 ms | 17.8 ms | 56 |
| NFCorpus | BM25, no gate | | 227 ms | 25.7 ms | 148.1 ms | 177.3 ms | 50.0 ms | 20 |
| SciFact (5,183) | `ts_rank_cd`, all terms | 6.5 s | — | 0.8 ms | 2.6 ms | 3.8 ms | 1.1 ms | 936 |
| SciFact | `ts_rank_cd`, any term | | — | 219.3 ms | 498.4 ms | 649.9 ms | 239.5 ms | 4 |
| SciFact | BM25, gate 250 | | 450 ms | 15.7 ms | 36.6 ms | 51.5 ms | 17.8 ms | 56 |
| SciFact | BM25, gate 500 | | 384 ms | 31.4 ms | 68.7 ms | 88.1 ms | 34.3 ms | 29 |
| SciFact | BM25, gate 1,000 (default) | | 387 ms | 58.8 ms | 119.8 ms | 153.0 ms | 63.9 ms | 16 |
| SciFact | BM25, no gate | | 434 ms | 265.0 ms | 531.8 ms | 734.3 ms | 284.4 ms | 4 |

What the table says, and what it does not:

- **The candidate selection dominates, not the BM25 arithmetic.** On SciFact the lexical
  `any term` row alone is 219 ms: a thirteen-term query matches almost the whole corpus, and
  `ts_rank_cd` is computed for every match. The BM25 row without a gate is 265 ms.
- **The rare-term gate removes that scan.** It generates candidates from the query's rarest terms,
  by ascending document frequency while their summed document frequency stays inside the budget
  (1,000 rows by default), and scores them with the whole query. On SciFact that is 265 ms → 59 ms
  at the default budget and 16 ms at 250; on NFCorpus 25.7 → 10.0 ms. It also recovers the exact
  ranking's nDCG on both corpora, which the ungated pool does not
  ([backends](backends.md#bm25-over-stock-postgresql-postgresbm25searchengine)).
- **The pool is mostly a fallback knob now.** With the gate on, the pool rarely binds; the gate's
  budget is the cost control that matters. With the gate off, the pool is what truncates, and on
  SciFact that truncation is 0.10 nDCG@10.
- **`stats build` is not a search.** It is the `ts_stat` walk a `PostgresBm25SearchEngine` pays on
  its first search after a write, measured by calling `RefreshStatistics()` explicitly. A write and
  a search in a tight loop pays ~200-450 ms per corpus of this size.
- **It is not a speed comparison with `pg_search`.** That engine answers from its own inverted
  index instead of ranking a candidate set inside PostgreSQL, which is why it exists. This lane
  measures the portable path; the extension is the one to measure when it can be installed.
- **The gate is a recall bound.** Both corpora are scientific and entity-rich, which is its best
  case; a rare term that is a false friend can gate out relevant documents. `--backend-gate off`
  measures that on another corpus.

Two reads make the BM25 rows what they are: the candidate query ranks ids and carries one
`tsvector` per candidate, and the page's documents are fetched afterwards; the per-candidate
`tsvector` reader keeps only the query's terms and counts every position for the length without
allocating the skipped strings. Before those two changes, NFCorpus's pool-1,000 row read 26.9 ms
p50 / 63.7 ms mean (and the first, uncontended run read 45 ms / 112 ms). `--keep` leaves the table
in place for `EXPLAIN`; the plan that mattered was a sort spilling to disk because the candidate
rows carried content and jsonb.

## Prepared statements (`prepare`): what naming the statement buys

Binding a value as a parameter and preparing a statement are different things. Npgsql binds every
value either way; without `Max Auto Prepare` the statement is unnamed and the server parses it on
each execution. This lane asks the only question that matters for the connection string: does
preparing it buy anything on these engines?

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- prepare \
  --connection "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=lexisharp" \
  --dataset nfcorpus,scifact --queries 300 --passes 4
```

Two tables over the same corpus, the same 300 queries, one connection with `Max Auto Prepare=0` and
one with `20;Auto Prepare Min Usages=1`; four interleaved passes. The lane checks that the two
configurations return the same ids and scores on the warm-up queries before timing anything, so a
plan flip is a failure rather than a quiet part of the delta. p50, one host, three runs:

| corpus | plain p50 | prepared p50 | prepared / plain |
|---|---:|---:|---:|
| NFCorpus (3,633 documents) | 0.965-1.013 ms | 0.956-0.988 ms | −2.5 % to −0.1 % |
| SciFact (5,183 documents) | 2.272-2.274 ms | 2.298-2.309 ms | +1.0 % to +1.6 % |

**The effect is inside the run-to-run drift, and its sign flips with the corpus.** On NFCorpus the
prepared connection is up to 2.5 % ahead on the median; on SciFact it is 1.0-1.6 % behind. Parsing
and planning are a small share of a query that already scores thousands of rows, so the setting is
not where this engine's cost is. The repository therefore chooses no setting: `Max Auto Prepare` is
the caller's connection-string option, and this lane is what to run before turning it on.

What would make it pay is a workload where parse/plan is a larger share than it is here — a very
cheap query on a small corpus, or a selective filter — and those rows do not exist. The equality
check covers the generic-plan risk on these two corpora; a corpus whose plan depends on parameter
values needs its own run, because the check can only see a ranking that changed, not the plan that
would change it at another size. Not measured: filters, the vector and sparse engines (their
statement text differs), `Limit` other than 10, and any server but the one on this host.

## Tokenizer (`TokenizerBenchmarks`)

Tokenizing the same text under different normalizations. The `Ratio` column is only
meaningful within the `Tokenize*` rows — the `Normalize*` methods operate on a much smaller
input:

| Method               | Mean          | Error        | StdDev        | Ratio | Allocated |
|--------------------- |--------------:|-------------:|--------------:|------:|----------:|
| TokenizeDefaultAscii |  97,527.99 ns | 1,822.854 ns |  2,995.002 ns | 1.000 | 138,616 B |
| TokenizeAccented     | 470,094.28 ns | 9,327.037 ns | 15,324.590 ns | 4.824 | 329,824 B |
| TokenizeMixedUnicode | 214,949.24 ns | 4,275.402 ns |  7,709.432 ns | 2.206 |  97,096 B |
| NormalizeAsciiOnly   |      32.69 ns |     0.678 ns |      0.696 ns | 0.000 |         - |
| NormalizeAccented    |     943.57 ns |    18.918 ns |     46.406 ns | 0.010 |     648 B |

Read at this scale (roughly): ASCII-only input tokenizes ~5× faster than input requiring
accent removal, and allocations scale accordingly. Absolute numbers will differ on any other
machine.

## Vocabulary lane (`prefix-expansion`): a prefix range against the whole-vocabulary walk

A prefix atom asks the index for the terms starting with its base. An index that only enumerates its
vocabulary answers by walking every term; one that keeps it ordered answers by range. The in-memory
index maintains an ordered set as terms are added and removed; this lane measures that range against
the same vocabulary with no range capability.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- prefix-expansion 200000
```

**A 200,000-term run, one host, indicative:**

| Prefix | Matches | First query in the process | Warm query | Whole-vocabulary walk |
|---|---:|---:|---:|---:|
| `term1999` | 64 | 6.5 ms (JIT) | 36.2 µs | 5.1 ms |
| `term19999` | 10 | 44.4 µs | 4.0 µs | 5.1 ms |
| `term199999` | 1 | 13.1 µs | 1.8 µs | 5.1 ms |

The first row is JIT, not a data-structure build: the ordered set is maintained during indexing, so
a write between two queries costs an insertion, not a re-sort. A high-fanout B+tree would reduce the
pointer chasing inside the ordered set; the measurable change here is that the vocabulary walk is
gone.

**Fuzzy atoms use a trie**, built on the first fuzzy query and kept current by add/remove. The same
run, with the trie's build included:

| Atom | Matches | First query (build + query) | Warm query | Whole-vocabulary walk |
|---|---:|---:|---:|---:|
| `term199999~` | 47 | 115 ms | 57.5 µs | 17–88 ms |
| `term19999~` | 47 | 0.15 ms | 71.3 µs | 17.3 ms |

The build was about **110 ms and 46 MiB allocated** for 200,000 terms. A single fuzzy atom pays
that once and is slower than the walk on that first query; several atoms, or a process that serves
more than one fuzzy query, amortize it. The trie's row prunes a subtree when every cell is above the
budget, which is why the warm query follows the matches rather than the vocabulary.

The cost above is extrapolated, not measured: the trie holds a node per character, so the ceiling
grows with the vocabulary rather than with the matches. The index therefore **declines the trie above
250,000 terms** and the resolver falls back to the walk. That threshold is the measured 200,000-term
cost with headroom, not a memory measurement at the cap.

The same lane at **1,000,000 terms** fills that gap from the other side. The index builds in 3.1 s;
no trie is built, and an atom costs **87–89 ms** through the walk, against 57–71 µs for a warm trie
at 200,000. So a million-term vocabulary keeps the bounded fallback rather than a structure whose
build and memory were never measured at that size. The prefix range still answers in **3.9–44.7 µs**,
against **27.4–28.3 ms** for the walk.

**What it does not measure.** Ingestion, concurrent writes, or the resolver's per-atom cap. It is a
`Stopwatch` in a plain process, not a BenchmarkDotNet report; read the direction and the cold/warm
split, not the last digit.

## Bound tightness lane (`bound-tightness`): how much of the upper bound a query reaches

A scorer's theoretical upper bound is valid by construction — it sums each term's independent
maximum — but it need not be tight. A bound far above every real score is still safe and still
rescales a query as a whole; it says little about the query's best document. This lane measures
**`oracleMax / UpperBound`**, where `oracleMax` is the highest score over every matching document.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- bound-tightness
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- bound-tightness nfcorpus scifact --query-limit 100
```

The queries are the corpora's judged test queries, searched as literal text (`ParseQuerySyntax`
off), because the engine declines a bound for syntax. The `bounded` column is the number of queries
whose bound was answered; the rest are queries with no positive term, an absent vocabulary term, or
an empty result. **No row reported a score above its bound** after the TF-IDF defect below was
fixed.

| Corpus | Scorer | Queries | p50 | p90 | min | mean | < 0.5 | < 0.8 |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| NFCorpus | BM25 | 298 | 72.8% | 100.0% | 21.0% | 69.9% | 83 | 167 |
| NFCorpus | BM25+ | 298 | 81.4% | 100.0% | 24.5% | 73.8% | 62 | 140 |
| NFCorpus | BM25L | 298 | 77.4% | 100.0% | 22.8% | 71.8% | 74 | 158 |
| NFCorpus | TF-IDF | 298 | 61.4% | 100.0% | 22.2% | 67.4% | 102 | 189 |
| SciFact | BM25 | 300 | 43.2% | 65.2% | 16.6% | 45.0% | 201 | 299 |
| SciFact | BM25+ | 300 | 49.2% | 70.4% | 18.1% | 50.4% | 157 | 296 |
| SciFact | BM25L | 300 | 46.6% | 67.7% | 17.3% | 48.0% | 177 | 298 |
| SciFact | TF-IDF | 300 | 37.1% | 51.1% | 17.7% | 38.0% | 265 | 300 |

The width matters more than the corpus. Deliberately wide queries — the most frequent vocabulary
terms, one query per width — show a bound that is nearly reached with five terms and mostly slack
with fifty:

| Terms | NFCorpus | SciFact |
|---:|---:|---:|
| 5 | 89.3% | 91.4% |
| 10 | 74.3% | 76.9% |
| 25 | 51.9% | 49.7% |
| 50 | 36.3% | 31.6% |

So the bound is a good divisor on NFCorpus's short queries (the median uses 73% of it) and a weak
one on SciFact (the median uses 43%, and 201 of 300 queries use less than half). That is the shape
behind the modest measured gain of `UpperBoundScoreNormalizer`: it moves each query by a different
factor, but on two thirds of SciFact the factor is largely a rescale. The ranking is unchanged
either way; only the hybrid's fusion weight sees the difference.

**What it does not measure.** One analyzer (the default, no stemming or stop list) and the BM25
family; the dense and sparse engines have no query bound, so they are absent. `oracleMax` costs a
search over every matching document, which is why this is a lane: the real search only touches
candidates. The lane reports no quality metric — the hybrid normalizer comparison in
[pipelines.md](pipelines.md) is where the +0.0130 SciFact figure comes from.

## Vocabulary memory lane (`vocabulary-memory`): index, ordered set and trie bytes at scale

Three structures were measured at 200,000 but not at the million terms the deployment question
names: the index itself, the ordered vocabulary set, and the fuzzy trie that is deliberately not
built above 250,000. This lane measures all three with `GC.GetTotalMemory(true)`, one size per
process, and forces the trie build so the ceiling can be read rather than guessed.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- vocabulary-memory 200000 1000000
```

| Terms | Index build | Index heap | Per term | Ordered set | Per term | Trie build | Trie | Per term |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 200,000 | 791 ms | 206.9 MiB | 1,085 B | 9.1 MiB | 48 B | 80 ms | 36.2 MiB | 190 B |
| 1,000,000 | 2.30 s | 999.2 MiB | 1,048 B | 45.6 MiB | 48 B | 373 ms | 180.8 MiB | 190 B |

Both structures are linear, which is the useful part: the ordered set is **48 B/term** at both
sizes, and the trie is **190 B/term**. There is no hidden superlinear growth to design around.

- **The ordered set needs no replacement.** 45.6 MiB of nodes at a million terms, over strings the
  index already owns. The B+tree idea was a hypothesis about node overhead; it is 48 bytes.
- **The 250,000 cap holds the trie at ~46 MiB.** At a million terms the trie would cost 181 MiB and
  373 ms to build. A warm atom is ~57 µs against 87–89 ms for the walk, so the build pays back after
  about five fuzzy atoms — but the 181 MiB is paid by every process, including the many that never
  send a fuzzy query. The cap stays; a host that knows it will serve many fuzzy atoms can raise
  `FuzzyTrieTermLimit` explicitly, and now knows what it buys.

**What it does not measure.** The corpus is one term per document, which keeps the vocabulary exact
but makes the index's per-term figure a per-document overhead as much as a vocabulary one; the
ordered-set and trie columns are the clean ones. `GC.GetTotalMemory(true)` includes everything the
process retains, and the collector is concurrent, so read bytes per term and the direction between
sizes, not the last digit.

### Lexical filter pushdown (`OrdinalEligibility`)

`RankedTextSearchEngine` evaluates legacy filters, expression filters, exclusions and facets from
one request-scoped `OrdinalEligibility` cache instead of decoding every candidate at finish. The
same cache is handed to supported accumulation and cursor folds through default interface
overloads (`AccumulateGated`/`AccumulateResolvedGated`/`TryAccumulate*Gated`/`TryScore*Gated`):
in-memory, segment, segment-chain and overlay postings of rejected documents are skipped before
weight computation and score accumulation, while exclusion sets short-circuit through `IdAt`
before decoding a segment document. Unsupported index/plan/decorator implementations keep the old
fold and the finish gate, so results remain identical; a query with no filters and no exclusions
rents no cache and takes the unchanged path. Parity and no-regression coverage:
`AccumulateFilteredQueriesTests`, `CursorPassParityTests`, `ScoringPassSelectionTests`,
`FilteredSearchAllocationTests`, segment chain/overlay tests and `QueryPlanParityTests`.

A selectivity sweep lane (`filter-selectivity`, 5,000 synthetic documents, 100 queries, five runs
per query on a shared host) was run before and after the pushdown (commit `6f4187a` vs current).
p50 in µs:

| Filter | before | after |
|---|---:|---:|
| no filter | 244.6 | 176.2 |
| 100 % | 585.5 | 626.3 |
| 10 % | 206.2 | 214.2 |
| 1 % | 204.6 | 196.8 |
| 0.1 % | 183.8 | 173.9 |

The same lane in `segment` mode (`... -- filter-selectivity 5000 100 segment`) exposes the case the
in-memory snapshot hides: reading a segment needs document decoding for gates. p50 before → after:
no filter 431.1 → 430.4 µs, 100 % 2,561.6 → **1,748.5**, 10 % 1,079.7 → **973.8**, 1 % 898.2 →
876.5, 0.1 % 867.8 → **499.6**.

Verdict: the in-memory contender is dominated by the filter predicate (~450 µs at 100 %) and its
no-filter rows move with host noise; the segment sweep shows a real reduction at high selectivity
(100 %/10 %) and at 0.1 % (fewer document decodes), no net loss, and unchanged no-filter latency.
The pushdown is kept with the fallback for implementations that cannot push; reproduce with
`dotnet run --project bench/LexiSharp.Benchmarks -c Release -- filter-selectivity` (append `segment`).

## Sparse engine lane (`sparse-engine`): where a learned-sparse query spends its time

The `sparse-wand` lane measures a contiguous layout and says the shipped engine's
dictionary-of-dictionaries is where the order of magnitude is. This lane measures the engine itself,
through `Import`, so a layout change has a before and an after on the same synthetic corpus.

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- sparse-engine 50000 173
```

**Query shapes, not one average.** The lane separates the fixed cost from the posting work: 40
**absent** terms (no postings, so the term dictionary is the only thing touched), 40 **tail** terms
with a few hundred postings each, and **1 / 10 / 40 / 100 head** terms — the union a real expansion
reaches. The corpus is synthetic: 50,000 documents, 173 distinct terms each, a 30,000-term Zipf
popularity, weights skewed low. It is the SPLADE shape, not a measurement of SPLADE.

**A 50,000-document run, one host, indicative:**

| Query | p50 | Allocation/search |
|---|---:|---:|
| 40 absent terms | 4.1 µs | 864 B |
| 40 tail terms | 439 µs | 1,392 B |
| 1 head term | 50 µs | 1,384 B |
| 10 head terms | 223 µs | 1,392 B |
| 40 head terms | 655 µs | 1,392 B |
| 100 head terms | 1.35 ms | 1,392 B |

**The dictionary is not where the query time goes.** Forty absent terms cost 4 µs: the fixed setup
plus 40 dictionary misses. The time then scales with the postings the query reaches — 10 head terms
cost 223 µs, 100 cost 1.35 ms — so the remaining cost is the posting walk, the ordinal-indexed
`ScoreAccumulator` writes, and the top-`k` scan over the union. That is why the layout change below
replaced the **document-id** dictionary in the inner loop, not the term dictionary: the latter is
40 lookups per query, while the former was one hash per posting entry.

**Before and after the layout change**, 10,000 documents / 40 head terms, same generated query set:
**~800 µs and 390 KB per search** in the dictionary-of-dictionaries, **~98 µs and 1.4 KB** with
contiguous postings and an ordinal accumulator — about **8× faster and 280× less allocation**. At
50,000 documents the old layout reads 3.4–5.3 ms and 1.8 MB per search (random head-40 draws), against
0.53–0.65 ms and 1.4 KB for the fixed head-40 shape above; the two query draws are not identical, so
read that row as a direction, not a ratio. Import at 50,000 documents falls from ~4.0 s to ~2.4 s.

**Where the import's bytes went (`--import-only`).** The lane can stop after the build and report
the import's wall time, its process CPU and its managed allocation. At 50,000 documents /
8,650,000 postings, two ablations put the cost in one place:

| Import does | Allocated | Per document | Cost |
|---|---:|---:|---:|
| bookkeeping only | 9.2 MB | 183 B | 0.04–0.14 s wall |
| postings only (vector not copied) | 266.2 MB | 5,324 B | 1.7–3.8 s wall |
| dictionary copy + postings (before) | 775.8 MB | 15,516 B | 3.3–5.0 s CPU |
| aligned arrays, doubling postings | 371.6 MB | 7,431 B | 2.9–3.9 s CPU |
| aligned arrays, exact posting sizing | **200.4 MB** | **4,008 B** | **2.6–2.7 s CPU** |
| dense term ids, one string lookup per posting | **165.5 MB** | **3,310 B** | **2.2–2.4 s wall / 2.6–2.8 s CPU** |

The per-document dictionary copy was a second `Dictionary<string,float>` per document, re-hashing
all 173 terms only to filter invalid weights and to own the vector. The engine now stores each
vector as two aligned arrays (`string[]` / `float[]`), filtering during that copy; `Export`
materializes the dictionaries on demand. The public `SparseIndexEntry` shape is unchanged, and the
copy still means a caller's dictionary cannot alias the engine.

The postings were the remaining allocation (~257 MB, plus ~105 MB for the arrays): each list grew
by doubling from four entries and copied its contents on the way to its final size. `Import` now
counts the valid postings per term in a first pass and allocates each list once at that size. The
counting pass is a second walk over the same 8.65 M terms, and it is cheaper than the copies it
avoids: **371.6 → 200.4 MB** and **2.9–3.9 → 2.6–2.7 s** CPU. What remains is the vectors
(~104 MB), the exact postings (~69 MB) and the index's bookkeeping (~9 MB). CPU is process CPU on
this host, wall time on a shared one, so read the ranges and the deterministic byte counts, not the
last digit.

The next pass gave each distinct term a dense id (`term → id`, `id → term`) and replaced the
stored `string[]` with an `int[]`. Import resolves every term once while it filters and copies the
vectors, increments a `List<int>` count instead of re-hashing the string into a second dictionary,
then appends each posting through the id; the old path hashed every term twice (counting and
`AddVector`), 17.3 M lookups for the 50k x 173 shape. On the same host, before → after, three warm
runs each: **200.6 → 165.5 MB** (-35.1 MB, mostly the 8-byte string references becoming 4-byte ids)
and **2.42–2.49 → 2.16–2.38 s** wall (**2.86–2.92 → 2.59–2.84 s** CPU). A stale id cannot leak into a
removed term: import defers pruning dead terms until all entries are stored, and public removal
frees an id only after the last posting that referenced it is gone. `Export` recovers the names
from the dense table, so the public entry shape and term order are unchanged.

**Removal at the same size (`--remove`).** The old removal scanned each posting list to close the
gap: O(df) per term, and df is what the vocabulary density decides. On 1,000,000 documents × 50
terms (50,000,000 postings), removing evenly spaced documents:

| Vocabulary | Mean df | Before | After |
|---:|---:|---:|---:|
| 30,000 | 1,667 | 324 µs/doc | **40 µs/doc** |
| 1,000 | 50,000 | 2.09 ms/doc | **62 µs/doc** |
| 100 | 500,000 | 16.07 ms/doc | **40 µs/doc** |
| 100, 10% of the corpus | 500,000 | ~27 min (extrapolated) | **100,000 docs in 0.98 s** (9.8 µs/doc) |

The larger the lists, the larger the win, which is the point: the old cost grew with df and the new
one does not. Removal now:

- **binary-searches** the ordinal, because import appends ascending ordinals and keeps the list
  sorted (O(log df));
- **tombstones** the weight instead of moving the tail; search skips a non-positive weight, and only
  a list that has tombstones takes that branch — a query over an untouched corpus runs the old loop;
- **compacts** a list once fewer than half its entries are live, into arrays sized exactly to the
  survivors, so tombstones do not accumulate and the amortized cost stays constant;
- falls back to the linear scan for a list whose freed ordinal was reused by `Add` and appended out
  of order. That is correct, rare, and no slower than the old behavior.

Search after removing 10% of 50,000 documents is unchanged within noise: head-40 604 µs against
641 µs, head-100 1.25 ms against 1.31 ms — with 10% fewer postings to visit.

**Filters and exclusions before scoring (`--filters`).** `SparseTextSearchEngine` used to score
every posting of a matching term and check `SearchOptions.Filters` / `ExcludedDocumentIds` only on
the finished candidates. When either is present it now builds one ordinal eligibility array per
query, skips ineligible postings in `FoldEntry`, and never accumulates a score for a rejected
document; an unfiltered query rents no array and takes the same loop as before. The `--filters`
switch on this lane adds the sweep below (synthetic or real corpus, metadata field `bucket =
document % 1000`, numeric greater-than thresholds). On this host, 100 test queries at `Limit = 10`
with the precomputed SPLADE-v3 vectors from `bench/LexiSharp.Eval/data/sparse-vectors` (no encoder
timed), p50 latency before → after in ms:

| Selectivity | NFCorpus (3,633 docs) | SciFact (5,183 docs) |
|---|---:|---:|
| no filter (control) | 0.252 → 0.243 | 1.174 → 1.170 |
| 100 % | 2.908 → 2.950 | 2.239 → 1.601 |
| 10 % | 1.884 → **0.676** | 2.132 → **1.235** |
| 1 % | 1.192 → **0.657** | 1.367 → **1.215** |
| 0.1 % | 0.661 → 0.645 | 1.299 → 1.106 |

**What it costs and what it does not buy.** The filter expression itself is most of the 100 % row:
building the eligibility array evaluates `PassesFilters` for every ordinal once, just as the old
finish loop evaluated it for every scored candidate, and the shared threshold/numeric parse
dominates both. The win is that postings of rejected documents are no longer folded or written to
the accumulator, so it grows as selectivity falls — roughly 2–3× at 10 % and 1–2× at 1 % on these
two corpora, flattening to parity at 0.1 % where the array pass is already cheap and the scan is
smaller. It is not extended to the lexical `RankedTextSearchEngine` accumulation plans here: those
fold postings without materializing documents and gating a plan per posting would decode them;
the cursor/accumulator filter checks stay where they are. Results, scores, tie-breaks, offsets and
`MinimumScore` are identical; tests are in `SparseFilterBeforeScoringTests`.

**What this lane does not measure.** The provider (ONNX inference is outside the engine),
concurrent searches, or rebuilds under mutation; the SPLADE filter table above loaded a precomputed
vector set rather than running the lane's model-free encoder. Removal is measured on one thread;
`Import` and `Remove` are documented as not thread-safe. The allocation figure is managed heap on
the calling thread, not RSS.


## Similarity (`LevenshteinBenchmarks`)

| Method                  | Mean     | Error     | StdDev    | Allocated |
|------------------------ |---------:|----------:|----------:|----------:|
| DistanceAgainstVocabulary | 1.320 us | 0.0204 us | 0.0191 us |         - |
| DistanceSimilarPairs      | 1.456 us | 0.0289 us | 0.0682 us |         - |

## Classification (`ClassificationBenchmarks`)

Synthetic in-memory classifiers (no external data or network), one `MediumRun` on the machine
above. The tree rows use 10 000 documents of 30 tokens over 5 random categories; the divider runs
on the first 2 000 because its per-node profile search is the expensive part. The categories are
random, so the tree rows price the builder, not its accuracy:

| Method              | Mean          | Error       | StdDev      | Allocated   |
|-------------------- |--------------:|------------:|------------:|------------:|
| TrainClassifier     |   1,683.26 us |   15.17 us |    22.23 us |   1571.28 KB |
| PredictText         |       9.81 us |    0.27 us |     0.38 us |     10.63 KB |
| TrainDecisionTree   |  36,160.00 us |  760.00 us | 1,114.00 us |     22.37 MB |
| PredictDecisionTree |       3.95 us |    0.12 us |     0.17 us |      5.45 KB |
| DivideCorpus        |   5,651.00 us |  138.80 us |   203.40 us |       4.7 MB |

The tree's training cost is the split search, not prediction: every node walks its documents and
their features once, and the scratch buffers are reused across nodes. The allocation is the corpus
the builder retains while it walks — the default text source materializes a feature set per
document, and the tree holds those until the build ends. Prediction is a root-to-leaf walk over
the document's feature set, which is why it reads below the Naive Bayes `Predict` row even though
the model is larger.

The table is one `MediumRun` on an idle machine. Against the build before the integer-id refactor,
the tree's training reads **36.2 ms instead of 53.2 ms** and allocates **22.37 MB instead of
33.9 MB**; the intermediate integer-id pass read 43.6 ms, and carrying those ids into the item
pass plus pooling the flat arrays removed the second hash and the per-run allocations. Prediction
reads **3.95 µs instead of 4.51 µs** and allocates 5.45 KB instead of 7.13 KB.

The tree's remaining per-training allocation was its own working set: `List<PendingItem>`,
`List<TrainingItem>`, the per-document candidate counts, and — the largest — two fresh item lists
for every split, which made each depth allocate a corpus-sized array again. Those buffers are now
rented from `ArrayPool` (the pending array is cleared before return because it holds the feature
sets) and the single-use count array is gone. On the 10,000-document / 30-token corpus above,
using `GC.GetAllocatedBytesForCurrentThread` and the same options, one tree falls from
**14.71 MB to 12.74 MB**, and a 10-tree forest (default 30 % feature subset) from **29.49 MB to
16.15 MB** — of which **12.33 MB** is the feature source materialized once. After the first tree,
the forest's per-tree increment falls from **~1.61 MB to ~0.28 MB**. Timings on the same noisy
host are only indicative: median 10-tree training reads ~150 ms before against ~140 ms after,
while prediction and the trained model are unchanged. The pool is warm after the first call, so
the deterministic byte counts are the figure to read.

**Canonical text feature names.** `TextFeatureSource` now keeps a direct-mapped cache of normalized
term strings: 4,096 slots, terms longer than 64 characters bypass it, and the slot only ever holds an
immutable string, so concurrent readers are safe without a lock and the retention is bounded in both
entries and characters. On the same 10,000-document / 30-token / 38-word corpus, using
`GC.GetAllocatedBytesForCurrentThread` against the pre-cache build:

| Operation | Before | After | Change |
|---|---:|---:|---:|
| `TextFeatureSource.FeaturesOf` (binary, 10k docs) | 12.70 MB | **5.31 MB** | -7.40 MB (-58 %) |
| `TextFeatureSource.FeaturesOf` (counts, 10k docs) | 17.74 MB | **10.34 MB** | -7.40 MB (-42 %) |
| `TrainDecisionTree` (10k docs, depth 6) | 13.12 MB | **5.72 MB** | -7.40 MB (-56 %) |
| `LinearClassifier.Train` (10k docs, 5 epochs) | 16.99 MB | **9.59 MB** | -7.40 MB (-44 %) |
| `LinearClassifier.Predict` (3-term text) | 960 B | **856 B** | -104 B |

The 7.40 MB saved in every training figure is the same one: the ~17 unique terms per document had
been materialized as fresh strings for each document even though only 38 distinct spellings existed.
Warm wall times on the shared host were flat to slightly lower (`FeaturesOf` ~72 → ~67 ms,
`TrainDecisionTree` ~65-78 → ~53-62 ms, linear training ~102-122 → ~88-117 ms), so the deterministic
allocation drop is the claim, not a latency ratio.

The divider got the same integer-id treatment. Every feature is resolved to an id once, the ids
are reordered so that ordinal name order is integer order (the split tie-break stays the same),
and the node walk, the postings and the score are integer loops over flat arrays instead of
string-keyed dictionaries and one list per candidate. `DivideCorpus` reads **5.65 ms instead of
9.58 ms**. Its allocation reads **4.7 MB**, against **6.7 MB** before this optimization series and
**4.5 MB** for the immediately preceding build; that count is dominated by the feature source
rather than the divider, since every call still tokenizes the text into a feature set per document.
A direct `GC.GetAllocatedBytesForCurrentThread` measurement of the divide itself on 10 000
documents reads **24.97 MB against 28.56 MB** per call, so the integer pass does remove a tenth of
what the algorithm allocates; on the 2 000-document benchmark the tokenizer hides it. The divider
was compared with the previous implementation on 10 000 documents of 30 tokens: identical node for
node, down to every question, separation, balance, child weight, cluster size and top-feature list.

### 1.2.0 additions — allocation, not latency

The components added in 1.2.0 sit on the prediction path, so they were measured the same way the
search path is: `GC.GetAllocatedBytesForCurrentThread`, after warm-up, per call, on the machine at
the top of this page (Release, .NET 10.0.14). These are not BenchmarkDotNet runs and the columns
price allocation only. The measurement is pinned by
`HotPathAllocationTests.NewComponentsStayWithinTheirAllocationBudgets`; run
`dotnet test --filter FullyQualifiedName~HotPathAllocationTests` to reproduce.

| What | Before | After |
|---|---:|---:|
| `LanguageAwareTokenizer.DetectFrenchEnglish` | 16,600 B | **0 B** |
| `LanguageAwareTokenizer.Tokenize` (French text) | 18,568 B | **1,968 B** |
| `LanguageAwareTokenizer.Tokenize` (English text) | 17,568 B | **1,104 B** |
| `VocabularyOverlapGate.Predict` | 3,008 B | **2,512 B** |
| `CorrectingTextClassifier.Predict` (a correction) | 4,488 B | **3,840 B** |
| `CorrectingTextClassifier.Predict` (no correction) | 2,832 B | **2,528 B** |
| `TemporalPrior.Prior` | 1,480 B | **0 B** |
| `ConformalClassifier.PredictSet` | 2,360 B | **2,336 B** |
| `EntityExtractor.Extract` | 4,096 B | **1,240 B** |
| `BlendTextClassifier.Explain` | 6,176 B | **5,656 B** |
| `RetrievalMetrics.NdcgAtK`, 30 judged docs, k = 10 | 3,793 B | **120 B** |
| `DamerauLevenshteinTermCorrector.Correct`, 2 000 terms | 758,867 B | **1,128 B** |

**The language detector was a dictionary of substrings.** It lowercased the whole text, built a
`new string(text.Where(char.IsLetter).ToArray())`, then allocated a `string` for every 2-gram and
3-gram and inserted them into a `Dictionary<string,double>` — about 4 000 strings for the 2 000
letters the profile analyses — and recomputed the reference profile's norm on every call. It now
folds each character as it scans, packs a bigram or trigram into one `ulong`, and counts in an
open-addressing table rented from `ArrayPool`; the reference profiles store the same packed keys
and their norms are computed once at type initialization. Both profiles are scored in the same pass
over that table. Detection is allocation-free. An indicative warm-loop stopwatch read on the same
host (seven rounds after warm-up, not a BenchmarkDotNet measurement) is **3.1 µs/op against 20.7
µs/op** on the French sentence and **2.6 µs/op against 12.6 µs/op** on the English one. What
remains in the `Tokenize` rows is the token list and the term strings the tokenizer must return.

**The temporal prior rebuilt the same dictionary per prediction.** `Prior(instant)` called
`Probabilities`, which allocated a `Dictionary<string,double>` and then a LINQ `Select`/`ToList`
over it, producing a fresh `TextEvidence` object per category on every call. The buckets that
clear `MinSupport` are now computed once at construction and returned as a read-only view, so a
prediction over a date allocates nothing.

**Entity extraction sorted with LINQ and deduplicated quadratically.** `OrderBy(...).ThenBy(...)`
plus a `deduped.Any(...)` per candidate, and `Regex.Matches` materialized a `Match` per hit. The
list is sorted in place — stable insertion sort up to 64 matches, a pooled keyed sort above that,
so a pathological text does not go quadratic — overlap is decided against the last accepted end
only (the accepted spans are sorted and disjoint), and `Regex.EnumerateMatches` yields `ValueMatch`
structs. A text with a URL, a path and a domain falls from 4.1 KB to 1.2 KB.

**The explain path called an O(vocabulary) `TermWeight` once per token.** `NaiveBayesClassifier`
recomputed the class's total count by summing every term count in the class, for every token the
blend asked about: O(tokens × vocabulary) with no allocation to show it. The total is already held
as `_classTokenCounts`, the denominator the class prior uses, so `TermWeight` is one dictionary
lookup and the training path did not gain a counter. `BlendTextClassifier.Explain` also stopped
building a `Distinct` set plus two dictionaries, and deduplicates through its accumulator.

**The Damerau-Levenshtein corrector allocated a matrix per vocabulary term.** `Correct` walked the
whole vocabulary calling a method that allocated `new int[a.Length + 1, b.Length + 1]` for every
candidate, and its "is the term in the vocabulary" test was a LINQ `Contains` over a `List`. The
distance now uses three rows (stack for short terms, pooled otherwise), skips candidates whose
length differs by more than `MaxDistance`, and membership is a `HashSet` lookup. On 2 000 terms the
call allocates 1.1 KB instead of 758.9 KB. The corrector predates 1.2.0, but
`CorrectingTextClassifier` is what puts it on this path per unknown token.

**Tuning loops no longer allocate a list per query.** `Bm25Tuner` and `FusionWeightTuner` built a
`List<string>` of document ids per query through `Select(...).ToList()`, and the fusion tuner's
coordinate-descent probe allocated a `TuningPoint`, a per-query array and a weight clone for every
golden-section evaluation. The id buffer is reused across queries and the mean-nDCG probe returns a
`double`, so a refinement run allocates the grid points it keeps rather than one record per probe.

The metric those loops call was copying and sorting the whole relevance map per query.
`RetrievalMetrics.NdcgAtK` now uses a normal ordinal dictionary in place instead of copying it,
and selects the top-k relevance levels with a bounded min-heap on a `stackalloc`/pooled span
instead of `OrderByDescending` over every value. On a 30-document judged map at k = 10 the call
falls from 3,793 B to 120 B per query; the remainder is the boxed enumerator of the dictionary's
values interface, not the metric's own buffers. The
values are unchanged: the same levels are summed in descending order, so every existing nDCG
assertion still holds.

The allocation figures do not price latency, and some of the changes are CPU wins rather than
allocation wins. `TermWeight` drops a factor of the vocabulary: with 20 000 terms in a class it
reads **~43 ns instead of ~18 µs** per call, because the old shape summed every count. The
corrector drops a matrix allocation and a string comparison per candidate. The language detector
trades a per-call dictionary for a pooled table pass — no GC pressure, but not free: it clears and
walks up to 8 192 slots for a 2 000-letter text. Those two timings are warm-loop stopwatch reads,
not BenchmarkDotNet measurements, and are indicative only.

**The low-level shape.** Where the data allowed it, these paths now work on spans instead of
strings: `ReadOnlySpan<char>` for the detector's text, the corrector's token slice and case
inspection, `MemoryExtensions.Contains` for the identifier separators, and `string.Create` to
rebuild a corrected token without an intermediate concatenation. Storage that fits on the stack is
`stackalloc` (three Damerau rows up to 127 characters, the 32-byte SHA-256 digest and its 64
characters of hex, the nDCG top-k buffer up to 256 levels); storage that can be longer is rented
from `ArrayPool` and returned. No hand-written `Vector128`/`Vector256` kernel was added, because
none of these loops is vector-shaped: they are dictionary probes, hash-table inserts, edit-distance
rows and string comparisons, not element-wise arithmetic over flat arrays. The vectorized work that
does exist on these paths is the runtime's — `SearchValues<char>` for the French accent markers and
the tokenizer's word scan (which the span overload now reaches without materialising the text),
`text.Contains(..., OrdinalIgnoreCase)` for the function words, `SearchValues<char>` for the
identifier separators, `Span.Clear` for the n-gram table,
`Encoding.UTF8` for the cache key, `SHA256.HashData` for the digest, `Convert.TryToHexString` for
the key, and the regex engine for entity matches.

**What the trade is.** The temporal prior now retains one `TextEvidence` per category per bucket
that clears support — up to 56 buckets × categories — instead of rebuilding them per call; a prior
over thousands of categories therefore keeps megabytes alive. The language detector rents and
clears a pooled n-gram table (8 192 slots for a 2 000-letter text) instead of allocating a
dictionary: no GC, but the pass is real, and it is still 6–14× faster than the old detector. The
nDCG call still boxes the dictionary's values enumerator (120 B); removing that would mean
duplicating the metric for concrete collection types. `VocabularyOverlapGate`, `CorrectingTextClassifier`
and `ConformalClassifier.PredictSet` fall only 1–16 % because the inner classifier and the tokenizer
dominate; the change removes the decorator's own churn, not the model's. `BlendTextClassifier.Explain`
falls 8 % for the same reason, and its real win is the CPU-side O(1) `TermWeight`. The tuners allocate
less per query and per probe, but the search dominates their wall time. Those are the places where
the gain is bounded rather than dramatic.

## Nearest neighbours (`NearestNeighborClassificationBenchmarks`)

Synthetic in-memory corpus: 2 000 documents of 20 tokens over 5 categories, 16 queries per
invocation, one `MediumRun` on the machine above. The corpus draws from 38 words, so every term
sits in most documents; the lexical rows therefore price the scan fallback, not the postings path.
The table prices the work and the memory the store retains, not a throughput a sharded index would
report.

| Method | Mean | Error | StdDev | Allocated |
|---|---:|---:|---:|---:|
| TrainBm25 | 3.801 ms | 0.037 ms | 0.055 ms | 3 386.96 KB |
| PredictBm25K5 | 0.939 ms | 0.013 ms | 0.019 ms | 22.38 KB |
| PredictBm25K25 | 1.068 ms | 0.013 ms | 0.020 ms | 28.88 KB |
| TrainDense | 4.191 ms | 0.111 ms | 0.159 ms | 6 743.51 KB |
| PredictDenseK5 | 1.367 ms | 0.015 ms | 0.022 ms | 31 KB |

The prediction rows are 16 queries, so the BM25 scan costs about 0.06 ms per query and the dense
256-dim path about 0.09 ms at 2 000 stored documents. The lexical store also carries a postings
index: on the 20 Newsgroups subject pin, where the terms are selective, it walks the postings and
the predict phase reads **310 ms instead of 857 ms** for the 3 761 test queries; this synthetic
38-word corpus is the broad-query case, so it takes the scan and stays close to the scan-only
reading. The dense store caches each vector's norm and computes the query norm once per prediction,
so a pair is one dot product instead of three passes; training pays the one norm pass per stored
document. The bounded top-k buffer keeps a prediction at a few tens of KB instead of one entry per
stored document; the store itself is the memory. K = 25 reads slightly above K = 5 because the
larger buffer is the only difference the scan sees at this size.

## Incremental centroids (`CentroidIncrementalBenchmarks`)

2 000 documents of 384 dimensions over 20 categories, one `MediumRun`. `Train` is the full pass;
`LearnThenUnlearn` is one add and one exact removal of the same document.

| Method | Mean | Error | StdDev | Allocated |
|---|---:|---:|---:|---:|
| Train | 850.114 us | 1.986 us | 1.858 us | 108 832 B |
| Predict | 2.143 us | 0.022 us | 0.020 us | 584 B |
| LearnThenUnlearn | 1.422 us | 0.015 us | 0.014 us | 0 B |

One `Learn`/`Unlearn` pair is about 600× cheaper than the full training pass and allocates
nothing: it adds or subtracts one vector and one count. It is a correction, not a retrain — the
centroid of the touched category changes, the other categories do not move unless the global mean
is centered on.

## Blends (`BlendBenchmarks`)

Eight categories, two and three trained lanes, and a candidate source, one `MediumRun`.

| Method | Mean | Error | StdDev | Allocated |
|---|---:|---:|---:|---:|
| TwoLanes | 787.7 ns | 11.52 ns | 16.89 ns | 576 B |
| ThreeLanes | 978.1 ns | 7.85 ns | 11.51 ns | 744 B |
| TwoLanesWithCandidate | 907.3 ns | 15.42 ns | 21.62 ns | 704 B |

A third lane costs about 0.19 µs and 168 B; a candidate source costs about 0.12 µs and 128 B. The
prediction's dictionaries, trained-category set and ranking buffer are now rented per thread and
reset for the next call, so the blend's working state allocates nothing per prediction; only the
result page and the fixed lanes' own `Take(...).ToArray()` remain. A nested blend gets a second
instance rather than clearing its caller's.

## Behavioural gate (`lexisharp verify`)

Not a benchmark, and the distinction matters. `verify` replays the reference corpus against a
committed baseline and fails when any ranking or metric moves — a regression test made of retrieval
outputs:

```bash
dotnet run --project bench/LexiSharp.Cli -c Release -- verify bench/reference-corpus/corpus \
    --queries bench/reference-corpus/queries.json --qrels bench/reference-corpus/qrels.tsv \
    --configs bm25,bm25-semantic,bm25f,bm25+,bm25l,bm25-proximity-full --top-k 5 \
    --against bench/reference-corpus/golden/rankings.txt
```

It runs in the `core` CI job and gates the build, which no benchmark here does and none ever should.
It covers six configurations, four of which are there specifically to put a scorer's *default*
parameters through a real ranking — see the reference corpus README for the config list and for what
this still cannot catch.
It is worth running before trusting any number in this file: a baseline only means something if the
code still reproduces it. See the
[reference corpus README](https://github.com/manuc66/LexiSharp/blob/main/bench/reference-corpus/README.md#the-golden-master).

## Allocation regression pins

`PerformanceRegressionPinsTests` pins the recent indexing, classification, parser, sparse-import and
store-write allocation drops with `GC.GetAllocatedBytesForCurrentThread`, warmed and on single-thread
synthetic corpora. The figures are **bytes allocated**, not latency; the test is the refusal to let a
paid-for allocation reduction come back. Each budget leaves roughly 20-40 % headroom above the
measured value and stays below the pre-optimization shape, so the test is deterministic rather than
host-sensitive. The older tokenizer, phrase/required/prohibited parser rows, search path and large
store budgets remain in `QueryAllocationBreakdownTests`, `HotPathAllocationTests` and
`StoreCostTests`; only the shapes not already covered are pinned here.

| Pin in `PerformanceRegressionPinsTests` | Corpus / call | Measured | Budget |
|---|---|---:|---:|
| `InMemoryIndexBuildStaysWithinItsBudget` | 2,000 x 40 tokens, 5,000-term vocabulary | 13,469,277 B | 18,000,000 B |
| `TextFeatureSourceStaysWithinItsBudgets` (binary) | 2,000 x 30 tokens, 38-word vocabulary | 526 B/doc | 720 B/doc |
| `TextFeatureSourceStaysWithinItsBudgets` (counts) | same corpus, `emitTermFrequency: true` | 1,029 B/doc | 1,420 B/doc |
| `DecisionTreeTrainingStaysWithinItsBudget` | depth 6, same 2,000-document corpus | 1,211,096 B | 1,700,000 B |
| `LinearClassifierTrainingStaysWithinItsBudget` | 5 epochs, same 2,000-document corpus | 1,956,368 B | 2,700,000 B |
| `RemainingQueryParseShapesStayWithinTheirBudgets` | plain / phrase+free / two phrases / mixed operators / prefix | 248 / 400 / 480 / 448 / 368 B | 350 / 540 / 640 / 600 / 500 B |
| `SparseImportStaysWithinItsBudget` | 500 documents x 20 terms, 100,000-term vocabulary | 1,348,128 B | 1,750,000 B |
| `StoreWritePathStaysWithinItsBudgets` | `Index` and `Commit`, 1,000 x 30 tokens | 2,017,560 B / 758,968 B | 2,450,000 B / 1,020,000 B |

The pre-pass shapes these guard are the ones documented above: the index build, `FeaturesOf`,
decision-tree and linear-training rows in the classification and indexing sections, the parser and
store rows in their lanes, and the dense-id sparse import row. Reproduce just these pins with:

```bash
dotnet test tests/LexiSharp.Tests/LexiSharp.Tests.csproj -c Release \
    --filter FullyQualifiedName~PerformanceRegressionPinsTests
```

## Reproduce

```bash
dotnet run --project bench/LexiSharp.Benchmarks -c Release
# search-only subset (fast):
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- --filter '*Search*'
# the term-at-a-time crossover, both loops on the same query:
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- --filter '*ScoringPath*'
# where a query's bytes go, component by component:
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- --filter '*QueryAllocationBreakdown*'
# index build and tail-query cost per corpus size (see the scale lane above):
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- scale
# tail-query p50/p99, allocation and the cursor pass's density crossing (see the cursor lane above):
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- cursor 100000 --sweep --both
# the many-terms and deep-page shapes the passes are compared on (see the cursor lane above):
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- cursor 100000 --mixed 20 --depth 100 --both
# the path a deployment runs: write, commit, reopen and query the same corpus (see the store lane above):
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- store 100000
# posting entries a block bound can skip, per query and corpus size (see the pruning lane above):
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- wand 100000
# the same ceiling on real SPLADE vectors under document orderings and block spans (see the sparse lanes above):
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- sparse-block \
  --vectors bench/LexiSharp.Eval/data/sparse-vectors --corpus nfcorpus --spans 8,16,32,64,128,256
# the BMP-style exact traversal on the same vectors, with CIFF export/import:
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- sparse-bmp \
  --vectors bench/LexiSharp.Eval/data/sparse-vectors --corpus nfcorpus \
  --sizes 8,32,128 --orders insertion,cluster --precision float,uint8
# stock-PostgreSQL index, statistics and query latency, per engine and pool size (see the PostgreSQL lane above):
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- postgres --dataset nfcorpus,scifact \
  --connection "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=lexisharp"
# what naming the statement buys: Max Auto Prepare 0 against 20, same corpus and queries (see the prepare lane above):
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- prepare --dataset nfcorpus,scifact \
  --connection "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=lexisharp"
# one shared index at 1/2/4/8 callers, raw and synchronized (see the concurrency lane above):
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- concurrency --runs 5
# the same callers against a committed store, array and mapped (see the concurrency lane above):
dotnet run --project bench/LexiSharp.Benchmarks -c Release -- concurrency --runs 5 --store --mapped
```

The three-corpus-size crossover above is **not** a report from this project: a 1,000,000-document
index needs 7.1 GB resident and 57 s to build in that harness, which is not something a CI job
should do on every push. The [scale lane](#scale-lane-scale-index-build-and-tail-queries-per-corpus-size)
is the in-project command that reaches the size; it reports build time, retained bytes and
tail-query latency, not the fixed-cost / per-posting-entry fit the table above is made of, so the
two are not interchangeable. Its 1,000,000-document size is opt-in and was not run in the session
that measured the 10,000- and 100,000-document rows documented there.

Reports land in `BenchmarkDotNet.Artifacts/results/` (CSV, HTML, GitHub-flavored markdown).
For stable numbers use the default (non-`ShortRun`) job configuration and publish the full
report, not a summary.