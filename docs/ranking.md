---
title: BM25 and ranking functions
nav_order: 5
description: >-
  BM25 and its variants — BM25+, BM25L, BM25F, BM25VA — plus spread-tf, TF-IDF, query
  likelihood and boolean scorers, composing scorers into a weighted sum, score boosting,
  proximity, query-term reweighting, and per-term score explanations.
---

# BM25 and ranking functions

Ranking is a strategy object: `ITextScorer` reads the index and returns a score, and the
engine does everything else. Swap the scorer, keep the index.

- **`Bm25Scorer`** — Okapi BM25, with ready-made `Bm25Parameters` profiles (`Balanced`,
  `Aggressive`, `Conservative`).
- **`Bm25Reranker`** — standalone BM25 over any shortlist of texts or `SearchResult`s, with
  no index required; optional `Bm25CorpusStatistics` reuse, raw-string `RankTopK`, async
  overloads and per-term `IRerankerExplainer` signals.
- **`TfIdfScorer`** — TF-IDF.
- **`QueryLikelihoodScorer`** — probabilistic language model (Jelinek-Mercer smoothing).
- **`BooleanScorer`** — exact AND/OR filter.
- **`Bm25PlusScorer` / `Bm25LScorer`** — the published BM25+ (Lv & Zhai 2011) and BM25L
  (Lv et al. 2006) variants, each with a lower bound `delta` on the term frequency.
  `Bm25PlusParameterTuner` / `Bm25LParameterTuner` search that `delta` alongside
  `(k1, b)`.
- **`Bm25FScorer`** — the same `ITextSearchEngine` contract over documents that declare
  `TextFields`: per-field weights, per-field length normalization, an explainable
  per-term breakdown. Requires an index that tracks fields.
- **`Bm25VaScorer`** — BM25VA, BM25 with **verboseness** normalization: `b` interpolates
  between document verboseness (`|d| / distinct terms`) and length, with `b = 1` exactly
  BM25 and `b = 0` length-free. Measured at fixed points, it does not beat tuned BM25 on the
  three corpora here and costs far more per query — see the section below.

## Auto-tuning and calibration

- **`Bm25Tuner`** — grid-searches `k1` and `b` on a labelled validation set and reports
  the best configuration with its mean nDCG@k and a paired-bootstrap 95 % confidence
  interval. Replaces the hand-tuned defaults with a corpus-specific profile and tells you
  whether the gain is real (the interval does not contain zero).
- **`CalibrationMetrics`** — Expected Calibration Error (ECE), Maximum Calibration Error
  (MCE) and Brier score with reliability bins and bootstrap CI. Measures how well a
  scorer's outputs match observed frequencies.
- **`CalibratedBm25Scorer`** — wraps a `Bm25Scorer` and maps raw scores to calibrated
  probabilities via Platt scaling (logistic regression), fitted with `CalibratedBm25Scorer.Fit`
  on a labelled validation set. Implements `IScoreExplainer` by delegating to the inner scorer.
- **`SpreadBm25Scorer`** — BM25 whose term frequency is the number of **distinct windows** holding
  the term (`α` blends it with the raw count; `α = 0` is exactly BM25). Measured as an interaction
  with `b`: it does not replace length normalization and moves nDCG by at most 0.002.
- **Score boosting** — `BoostedTextSearchEngine` applies **signed** adjustments
  (multiplicative factor and/or additive offset) per result, without touching the engine
  underneath.
- **`WeightedCompositeScorer`** — a scorer built out of scorers: the weighted sum of their
  scores in one pass, in one scale. Negative weights make a part a penalty, which is how
  **`DocumentLengthRatioScorer`** (`|D| / avgdl`) becomes a length prior.
- **`WindowBm25Scorer`** — scores a document by its **best window** rather than its whole text,
  over one or more widths. The window is a way of counting term frequencies; the document is
  still the returned unit.

**The measurements are not all flattering, and publishing them is the point.** Each of the
three measured sections below ends with what it actually scored on the corpora tried here:
tuned on their own `δ`, the BM25 variants **tie** a tuned BM25 on the reference corpus and
NFCorpus and edge it by 0.002–0.004 on SciFact; tuned BM25F **beats** a tuned BM25 on ArguAna
and SciFact and **trails** it on NFCorpus and the reference corpus, and on the full query set its
tuner reports `WeightingHelped = false` on every corpus it has been run on, so the field weight is
never what moves those margins (on a held-out half it reports `true`, by less than a thousandth
except on ArguAna's 0.002 — see
[Evaluation](evaluation.md#held-out-measurement---heldout)); proximity is neutral at quarter strength
and negative at full strength. Every one of those full-set margins is in-sample, an upper bound
rather than a result to quote; the held-out cells are measured on queries the tuner did not see. On
these corpora, fitting parameters is worth more than adding a scorer — see [Evaluation](evaluation.md).

## Conventions, not mathematics

`Bm25Scorer`'s constructor takes three arguments that are not part of the formula. Each exists
because a published figure or a recorded run was produced under one of them and not the other, so
each is an option and each defaults to this library's own convention. Passing one is how you
reproduce a *specific* figure, not how you get a better one — and none of them is recommended for
ordinary use.

| | default | what it changes |
|---|---|---|
| `saturationConstant: false` | `true` | whether the numerator carries `k1 + 1` or 1. It scales every score of a query by the same factor, so it cannot change a ranking — but a score is what gets compared. |
| `arithmetic: Bm25Arithmetic.SinglePrecision` | `Double` | computes per-term contributions and a reciprocal table in `float` rather than `double`. Narrower, and slower: the table is 256 entries rebuilt whenever the corpus's average length moves. |
| `ITextIndex.StatisticDocumentCount` | `Count` | which documents the `N` of the idf counts. Default is every indexed document; the value is the number carrying the field, which is what the reference implementation uses. On ArguAna they differ by one — the corpus holds a document with no term at all — and that one document made every idf on the corpus wrong. |

`StatisticDocumentCount` is a default-implemented member of `ITextIndex`, so an existing index
implementation keeps compiling and keeps its current behaviour. It matters for the four scorers
that build an idf — `Bm25Scorer`, `Bm25PlusScorer`, `Bm25LScorer`, `Bm25FScorer`, `TfIdfScorer`,
`BooleanScorer` and `ProximityReranker` all read it.

### Two more, which are not on the table

Two switches a bit-for-bit comparison needs are **internal**, reachable by the evaluation harness
and nothing else, and they are absent from the table above on purpose. Both are things a public
option should not be, for different reasons.

`DocumentLengthQuantization` does not report a length more or less precisely — it reports a
*different quantity*. `OneByte` stores a length the way an index storing one byte per document
does, which is what makes a 149-term and a 151-term document score identically under BM25 length
normalization. Nothing at a call site says which of the two quantities it is comparing against, so
a public option here would let a caller build a dependency on a unit whose meaning depends on how
the index was constructed. That surfaces as a wrong number rather than as a compile error.

`ScoreRounding` is not arithmetic at all: it rounds returned scores to four decimals and walks down
each run of near-equal scores by a millionth, which is what one reference does before writing a run
file. It is lossy by construction — it merges scores differing by less than half a ten-thousandth,
and it makes one document's returned score depend on which others came back beside it, so the same
query against the same index reports two different scores at two different page sizes. An option
named `ScoreRounding` invites the belief that it affects presentation; it does not, because a metric
measured on a rounded run measures a different ranking function. It is reached through a method
rather than a constructor parameter for the same reason: naming the call is the signal that
something other than searching is being asked for.

With `saturationConstant: false`, single precision, reference statistics and the rounding, this
library reads **0.3970** on ArguAna against the published **0.3970**, equal to four decimals once the
run file is read by `trec_eval`'s tie-break (score descending, then document number descending).
Scored in the engine's own order the same ranking reads 0.4005; the difference is the order inside an
exact score tie, not the ranking. The bit-level raw-score comparison this paragraph used to report for
all 15,466 (query, document) pairs is withdrawn: the figure it belonged to is not what the documented
configuration measures, and equal scores do not by themselves settle an aggregate that depends on the
reader's tie order. See [Evaluation](evaluation.md).

## BM25 variants

Two published single-field variants of BM25, both behind the same `ITextSearchEngine` contract, both
with an `IScoreExplainer` breakdown, a query plan, and a `delta` lower bound on the term frequency.

**BM25+** (Lv & Zhai 2011) adds a floor δ to the whole term weight — **outside** the fraction:

```
norm(t,d) = 1 − b + b·|d|/avgdl
score(q,d) = Σ_t  idf(t) · ( tf(t,d)·(k1 + 1) / (tf(t,d) + k1·norm(t,d)) + δ )
```

**BM25L** (Lv, *When documents are very long, BM25 fails!*, SIGIR 2011) compresses the term frequency
and uses **the compressed value in the denominator too**:

```
ctd(t,d) = tf(t,d) / norm(t,d)
score(q,d) = Σ_t  idf(t) · (k1 + 1)·(ctd(t,d) + δ) / (k1 + ctd(t,d) + δ)
```

**Both variants degenerate to `Bm25Scorer` at `delta = 0`** — trivially for BM25+, whose δ is
additive, and not obviously for BM25L, which is [shown below](#tuning-delta-and-what-it-does-to-the-comparison).
A test asserts the BM25+ equality bit for bit, but it **cannot** see where δ sits, since a formula
that shifted `tf` by δ inside the fraction would satisfy it too. `Bm25PlusAddsDeltaOutsideTheFraction`
is the test that discriminates, and `Bm25LUsesTheCompressedDenominatorNotBm25s` does the same job
for BM25L against BM25's denominator.

One departure for BM25+: read literally, `idf(t)·δ` applies even to terms the document lacks, so the
paper's model scores non-matching documents above zero. Reference implementations handle that by
computing and subtracting a non-occurrence term (`bm25s` does exactly this). That conflicts with the
« score 0 means no match » convention, so this implementation only sums over terms the document
actually has. BM25L needs no such accommodation — its term weight is already 0 at `tf = 0`.

### Tuning `delta`, and what it does to the comparison

`Bm25ParameterTuner` searches `(k1, b)`. It cannot search `δ`, because it does not know about it —
which left the variant tables below reading as a verdict on the formula when they were mostly a
verdict on one number. `Bm25PlusParameterTuner` and `Bm25LParameterTuner` search the full
`k1 × b × delta` product (125 points by default, five times BM25's cost, which is why the run is
capped and the count reported rather than the grid silently trimmed):

```csharp
var plus = new Bm25PlusParameterTuner(index, validationQueries).Tune(topK: 10, metric: TuningMetric.Ndcg);
new Bm25PlusScorer(plus.K1, plus.B, plus.Delta);   // plus.DeltaHelped: did the bound earn its place?

var l = new Bm25LParameterTuner(index, validationQueries).Tune(topK: 10, metric: TuningMetric.Ndcg);
new Bm25LScorer(l.K1, l.B, l.Delta);
```

**Both variants degenerate to BM25 at `delta = 0`**, which is what makes the two tables
comparable. BM25+'s is obvious — the bound is additive. BM25L's is not: its denominator carries
the compressed frequency where BM25's carries the raw one, which looks like a difference until you
notice the compression is on the numerator too, so it cancels:

```
ctd / (k1 + ctd) = (tf / norm) / (k1 + tf / norm) = tf / (k1·norm + tf)      ... BM25's term weight
```

So `delta = 0` is plain BM25, term for term, and a `delta = 0` grid returns
`Bm25ParameterTuner`'s own winner and score. That is asserted, not argued:
`AZeroDeltaGridReproducesTheBm25ParameterTunerExactly` runs all three tuners over the same grids
and compares. It is also why `delta = 0` is in the default grid — it is the baseline, and without
it `DeltaHelped` has nothing to measure against and reports `UnflooredMetricScore = NaN`.

### The measurement

| Config | reference (nDCG@5) | NFCorpus (nDCG@10) | SciFact (nDCG@10) |
|---|---|---|---|
| BM25 (default) | 0.8751 | 0.308 | 0.662 |
| BM25 (tuned) | **0.8978** | **0.311** | 0.664 |
| BM25+ (δ=1.0) | 0.8978 | 0.302 | 0.656 |
| BM25+ (tuned) | **0.8978** | **0.311** | 0.666 |
| BM25L (δ=0.5) | 0.8978 | 0.305 | 0.655 |
| BM25L (tuned) | **0.8978** | **0.311** | 0.668 |

Bold marks the best nDCG in each column, not a verdict. **Tuned, the variants win on one corpus out
of three, by 0.002–0.004.** Read the `delta` the harness prints rather than the score column alone:

| Corpus | Tuned BM25 | Tuned BM25+ | Tuned BM25L | `DeltaHelped` |
|---|---|---|---|---|
| reference | 0.8978 | 0.8978 (δ=0) | 0.8978 (δ=0) | false, both |
| NFCorpus | 0.311 | 0.311 (δ=0) | 0.311 (δ=0) | false, both |
| SciFact | 0.664 | 0.666 (δ=0.25) | 0.668 (δ=0.25) | **true, both** |

On NFCorpus all three tuners independently select the *same* parameters — `k1 = 2, b = 0.5,
delta = 0` — and reach 0.311 to the digit, so those three rows are not three results, they are one
result reported three times. That is the degeneracy above showing up at corpus scale: the δ search,
run over 125 points, chooses δ = 0 and hands back BM25.

**On the reference corpus δ is not merely unhelpful, it is inert.** Of the 125 configurations, 46
(BM25+) and 52 (BM25L) tie at the maximum, and among the tied set *every* δ from 0 to 1 appears —
so `δ = 0` is what the deterministic tie-break reached, not a preference. BM25's own search is
unambiguous by comparison: 1 of its 25 points wins. The 22-query reference corpus cannot tell these
formulas apart at all, which is worth knowing before reading its 0.8978 as a verdict on anything.

**SciFact is the only corpus where δ wins, and +0.002 / +0.004 is not a result to quote.** The
harness prints each variant's own unfloored score next to it, and on SciFact that baseline reads
**0.664 — exactly `BM25 tuned`'s score**, which is the degeneracy confirmed at corpus scale: two
independent 125-point searches, both landing on `δ = 0.25` over `k1 = 2, b = 1`. So the margin is
attributable to δ and not to searching more `(k1, b)` points, since both searches cover the same 25
pairs. What it is not is a fair number: 300 queries, binary relevance, fitted in-sample on those
same 300 queries, best-of-125. A 0.004 lead under those conditions is an upper bound. Treat it as
« δ was not obviously harmful here », not as evidence the formula helps.

**ArguAna is the corpus that was missing, and the grid has now been run there.** It is also where
the untuned variants do worst: at a fixed paper δ, BM25+ scores 0.269 and BM25L 0.276 against
BM25's 0.320 — about 15 % relative, the same order as the figure 9bb7c92 retracted, but on a
different corpus and with nothing mis-transcribed. The 125-point search over its 1,406 queries now
exists, and **both tuners choose δ = 0**: their tuned rows are the tuned BM25's 0.363 at the same
k1=2, b=1. So the gap is closed by *removing* the bound rather than by finding a better one, which
is the same answer as the reference corpus and NFCorpus and the opposite of SciFact's +0.004. Two
caveats stand over that row: k1=2 and b=1 are both at the edge of the grid, so the optimum may lie
outside it, and on this corpus the tuner's internal candidate scoring disagrees with the score the
chosen row reports — see [the harness README](https://github.com/manuc66/LexiSharp/blob/main/bench/LexiSharp.Eval/README.md#results-arguana-k10-1406-test-queries).
The four tuners take an optional `SearchOptions` template, so a run can fit its candidates under the
convention it reports with (`--tune-search-options` in the harness); the row above was fitted through
the tuners' default reading and has not been re-fitted that way.

**Reading the tables against an unfitted number.** A +0.017 here comes from comparing BM25+ at a
*default* `δ` against BM25 at a *fitted* `(k1, b)` — 0.8978 against 0.8812. The gap is the unfitted
`δ`, not the formula: with `δ` searched, the variants converge onto tuned BM25 exactly on the reference
corpus and on NFCorpus, and are worth +0.004 on SciFact. The 0.8812 it compares against comes from a run
whose tuners optimized **F1@k**, which is flat on the reference corpus (0.3588 for all six
configurations) — so the "tuned" BM25 has no signal to fit and the tie-break hands it the first grid
point. The BEIR harness tunes on nDCG; the CLI takes `--metric` so a tuned row's objective is stated
rather than assumed. Every tuned number on this page is fitted on **nDCG**, the metric it is reported
in.

`DeltaHelped` is the part worth keeping: it is how you find out on *your* corpus whether `δ` is
doing anything, without a table. Two corpora report `false` and one reports `true` by 0.004, all
fitted on their own evaluation queries. The bound is neither a free win nor a loss on these corpora
— which is a real answer, and the one to re-derive on your data rather than inherit.

## BM25VA (verboseness-normalized BM25)

`Bm25VaScorer` is Okapi BM25 whose normalization is shared between document length and
**verboseness** — the average number of times a term is repeated in the document,
`v_d = |d| / |T_d|` (Lipani, Lupu and Hanbury, 2015, *Verboseness Fission for BM25 Document Length
Normalization*):

```
K_d = k1 · ((1 − b) · v̂_d + b · |d| / avgdl),   v̂_d = v_d / E_D[v_d]
```

`b` keeps its name but not its meaning: in this scorer **`b = 1` is exactly `Bm25Scorer`** and
**`b = 0` normalizes by verboseness alone**, so document length leaves the ranking entirely.
There is no “no normalization” corner — a caller who reads `b = 0` the BM25 way is reading it
backwards. `Bm25VaScorerTests.AtBOneIsExactlyBm25` pins the degeneration to the bit, and the
harness prints a `BM25 (b=1) [control]` row beside the scorer so the identity is visible at corpus
scale rather than only in a unit test.

**The measurement.** `--bm25va` adds fixed operating points; `--tune-bm25va` fits `(k1, b)` on
the same validation queries as the tuned BM25 row. nDCG@10, in-sample, one run:

| Corpus | BM25 (b=0.75) | BM25 tuned | VA b=0.5 | VA tuned `(k1, b)` | VA b=0 | Queries |
|---|---|---|---|---|---|---|
| NFCorpus | 0.308 | 0.311 | 0.310 | **0.311** `(2, 0.25)` | 0.305 | 323 |
| SciFact | 0.662 | 0.664 | 0.665 | **0.665** `(1.5, 0.5)` | 0.655 | 300 |
| ArguAna | 0.320 | 0.363¹ | 0.299 | not fitted² | 0.200 | 1,406 |

¹ Published in [Evaluation](evaluation.md#tuning-bm25-bm25f-bm25-and-bm25l), different run.
² 25 search passes over 1,406 long queries, each already the slowest row in the table; the fixed
points lose 0.021 against the untuned row and 0.064 against the published tuned one, so the fit
was not paid for.

**The fitted `b` is interior, and it changes nothing.** On NFCorpus the search chooses
`b = 0.25` — 75 % verboseness, 25 % length — and reads 0.311, exactly tuned BM25's figure. On
SciFact it chooses `b = 0.5` and reads 0.665 against 0.664, **+0.001**; recall@10 moves the other
way, 0.778 against 0.789. So the point of the section is neither “verboseness wins” nor “the model
is refuted”: at a corpus-chosen `b`, the statistic reorders documents and does not improve the
metric beyond the noise the tuned row already carries. Verboseness alone (`b = 0`) loses on all
three corpora, and loses most where documents are long.

The blend at a fixed `b = 0.5` behaves the same as the fitted point on the two short-query
corpora (+0.002 and +0.003 over untuned BM25). On ArguAna it loses 0.021 to the untuned row and
0.064 to the published tuned one — the only corpus here where the extra statistic is clearly
harmful rather than neutral.

**Cost, and why it is not a drop-in.** Verboseness is not stored by any shipped index, so the
scorer computes it once per index and caches it against `Count` and `CorpusTokenCount`; scoring
then does a dictionary lookup per candidate. The scorer declines the term-at-a-time and
posting-array passes because those carry a term frequency and a length, and verboseness is
neither, so a query that reaches most of the corpus is scored document by document. On ArguAna
that is **55 s at `--jobs 8` against BM25's 0.5 s** — a hundred times the clock for a row that
lost 0.021. The cost is stated here because it is part of the result: a future version that
carries verboseness through the posting arrays would make the row cheap, not better.

## Spread-tf (BM25 over distinct windows)

`SpreadBm25Scorer` replaces BM25's term frequency with a spatial spread: the number of distinct,
non-overlapping windows of width `W` that contain the term, blended with the raw count as
`tf_eff = tf^(1 − α) · spread^α`. `α = 0` is **exactly** `Bm25Scorer` (the control the tests pin to
the bit); `α = 1` is the spread alone. The length normalization and the rest of the formula are
BM25's, unchanged.

**The hypothesis, and the one it is tested against.** BM25 counts a term ten times in one paragraph
as ten pieces of evidence. If the spatial statistic is the better one, it should also make length
normalization (`b`) less necessary: a spread already knows that a long document is not automatically
a better match. That interaction — not the fixed-`b` score — is what the scorer exists to measure.

nDCG@10, in-sample, `--no-tuned`, window 8:

| Corpus | BM25 (b=0.75) | spread α=0, b=0 / 0.5 / 1 | spread α=1, b=0 / 0.5 / 1 |
|---|---|---|---|
| NFCorpus | 0.308 | 0.304 / 0.310 / 0.306 | 0.305 / 0.310 / 0.307 |
| SciFact | 0.662 | 0.641 / 0.661 / 0.664 | 0.642 / 0.662 / 0.663 |
| ArguAna | 0.320 | 0.144 / 0.278 / 0.353 | 0.143 / 0.277 / 0.355 |

**The hypothesis is refuted.** At `α = 1`, `b = 0` is still far below `b = 1` on every corpus —
0.143 against 0.355 on ArguAna, 0.642 against 0.663 on SciFact — so the spread does **not** replace
length normalization. It also barely moves the metric at a fixed `b`: across the nine `(α, b, corpus)`
pairs the difference is −0.001 to +0.002. Length normalization is doing more than discounting
repetition, and the spatial statistic does not address the rest: a long document is more likely to
cover ground the query asks about, and a per-term spread cannot see that.

**Cost.** Positions per candidate, and no term-at-a-time or posting-array pass, so the scorer walks
documents: on ArguAna a row costs 58–77 s at `--jobs 8` against BM25's 1 s. The `α = 0` rows skip the
positions read entirely, which is why the control costs what BM25 costs rather than the spread's
price.

## BM25F (field-weighted BM25)

`Bm25FScorer` ranks a document that has *fields*. The term frequencies of the fields are summed
with a weight each, and the length normalization is taken over **the fields that contain the term**
— so a term living only in a short title is not penalized for the length of a long body it never
appears in. That is the real difference from running `Bm25Scorer` over the flattened text.

```csharp
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;

var index = new InMemoryTextIndex();
index.Index(new[]
{
    new SearchDocument(
        Id: "1",
        Text: "the body is long and rambles on at some considerable length about many things",
        TextFields: new Dictionary<string, string> { ["title"] = "ranking" }),
});

// A weight per field. A field left out keeps the neutral weight of 1, so an unset map means
// « treat every field equally », not « search the main text only ». A weight of 0 removes the
// field from the ranking entirely.
var engine = new RankedTextSearchEngine(
    index, new Bm25FScorer(fieldWeights: new Dictionary<string, double> { ["title"] = 2.0 }));

engine.Search("ranking");
```

Or from a preset, chaining weights:

```csharp
var scorer = new Bm25FScorer(Bm25FParameters.Balanced.WithWeight("title", 2.0));
```

`Bm25FScorer` implements `IScoreExplainer` (a per-term breakdown whose reported total equals the
score), `ITermOverlapScorer` (a document sharing no query term scores exactly `0`, so the engine
keeps its candidate fast path) and `IQueryPlannableScorer` (a planned search is bit-identical to an
unplanned one — both are asserted in the test suite).

**The formula** is BM25F as given in Robertson, Zaragoza & Taylor, *New formal models of BM25*
(2004), with two departures stated in the source so the behaviour is unambiguous: a single `b` for
all fields where the paper allows one `b_f` per field, and `k1` unrescaled by field count. The
`idf` is the document-level one, the same as `Bm25Scorer`'s.

**Retrieval quality, measured on all three BEIR corpora the harness supports** (nDCG@10; full
tables in [the eval harness README](https://github.com/manuc66/LexiSharp/blob/main/bench/LexiSharp.Eval/README.md)):

| Config | NFCorpus | SciFact | ArguAna |
|---|---|---|---|
| BM25 (k1=1.5, b=0.75) | 0.308 | 0.662 | 0.320 |
| BM25 (tuned in-sample, oracle) | 0.311 | 0.664 | — |
| BM25F (unweighted) | 0.296 | 0.662 | **0.379** |
| BM25F (title 2.0) | 0.296 | **0.665** | **0.379** |
| BM25F (title 4.0) | 0.296 | 0.664 | 0.375 |
| BEIR's published BM25 | 0.325 | 0.665 | 0.315 |

ArguAna was run with `--no-tuned` (its grid search is the dominant cost); NFCorpus 323 judged
queries, SciFact 300, ArguAna 1406. BM25's own row reproduces the numbers this README already
quoted for the same harness, which is the cross-check that the title-field change below left plain
BM25 untouched.

**What tuning shows the rows above were worth.** The rows compare *default* parameters against each
other, and on the reference corpus tuning prices those defaults:

```
Config                       nDCG@5      MAP@5      MRR@10        R@5
BM25                         0.8751     0.7841     0.9015     0.8409
BM25 (tuned)                 0.8978     0.8144     0.9318     0.8409
BM25F                        0.8189     0.7386     0.8561     0.7955
BM25F (tuned, no weights)    0.8867     0.7955     0.9091     0.8409
```

All tuned rows here are fitted on **nDCG@5**, the metric they are reported in
(`--metric ndcg`).

**Tuned BM25F does not beat a tuned BM25 on the reference corpus — it trails it by 0.011**, and the
un-tuned gap was BM25F's defaults (k1=1.2) being a worse fit for a 42-document corpus than BM25's
(k1=1.5), not a per-field length term doing something useful. Read those two tuned rows as fitted on
nDCG@5: fitting on **F1@5**, which is flat on this corpus (0.3588 for every configuration), leaves the
tuner no signal to fit and hands both the first grid point, which puts them equal at 0.8812 and hides
the loss. So the comparison stands on the nDCG-fitted rows, and its sign depends on the corpus:
BM25F tuned **leads** BM25 tuned by 0.034 on ArguAna (0.397 against 0.363), by 0.004 on SciFact,
**trails** it by 0.002 on NFCorpus and by 0.011 on the reference corpus. On the full query set its
tuner leaves the title weight at 1.0 every time, so `WeightingHelped = false` and the margin is the
single-field BM25F score at the fitted `(k1, b)`, not a per-field term. The full-set fits have never
shown the weighting itself helping. On a held-out half the tuner does find a positive margin —
`true` on all three corpora, below the printed precision on NFCorpus and SciFact and 0.002 on
ArguAna, where it picks `title=3` — and the withheld cells put it at −0.001, −0.001 and +0.077
against untuned BM25; that +0.077 is the whole fitted configuration, not the weight alone. See
[Evaluation](evaluation.md#held-out-measurement---heldout).

**What the tuner adds is the negative answer, which is the useful one.** `Bm25FParameterTuner` reports
`WeightingHelped = false` on the reference corpus: it searched the title weight and could not beat
leaving it neutral. That is the same conclusion the hand-picked weights reached, arrived at by
search instead of by guessing — and it is the instrument to re-run on your own corpus. The other
standing finding is unchanged: the title weight itself moves nDCG@10 by at most 0.003 across nine
corpus/weight combinations, and on ArguAna the heaviest weight was worse than none.

Full tables are in [the eval harness README](https://github.com/manuc66/LexiSharp/blob/main/bench/LexiSharp.Eval/README.md); reproduce the reference
corpus numbers with `--configs bm25,bm25-tuned,bm25f,bm25f-title,bm25f-tuned --top-k 5`.

The reference corpus moves the same way, and for a boring reason. Indexing its titles (see below)
lifts plain BM25 from 0.8359 to 0.8751 nDCG@5, while BM25F sits at 0.8189 and its title-2.0 variant
at 0.8248 — the weighting helps BM25F by 0.006 there and still does not reach BM25.

What *is* verified about the scorer, rather than inferred: the arithmetic, the term-overlap
contract, the plan parity, the explanation summing back to the score, and a test that a long body
the term never appears in does *not* change the score under BM25F while it does under
`Bm25Scorer`.

## Composing scorers (`WeightedCompositeScorer`)

A scorer can be built out of scorers: the weighted sum of their scores, `Σ wᵢ · componentᵢ`,
computed in one pass over one candidate set.

```csharp
var scorer = new WeightedCompositeScorer(
    (new Bm25Scorer(),                     1.0),
    (new DocumentLengthRatioScorer(),     -0.2));   // a length prior: long documents lose
```

**Not the same tool as the weighted merger.** `WeightedScoreResultMerger` blends scores *across*
finished rankings and normalizes each list by its own maximum first. That is right for fusing
sources whose scores are not commensurable — a `ts_rank` and a cosine similarity — and wrong for
composing one score out of parts of itself, because a per-list maximum makes the blend depend on how
many documents each list happened to return. Here the weights are the only knob and every part is
in one scale.

**Weights may be negative, and half of what a composite is for depends on it.** A negative weight
is how a part becomes a penalty. The weighted merger refuses negative weights because it blends
non-negative normalized similarities, where a negative weight has no reading; both types say so, and
only non-finite weights are rejected here.

**A zero weight removes the part**, and the part is not called at all — not to save the call, but
because `0 × NaN` is `NaN` and a part that answers with a non-finite score must not be able to
poison a weight saying it does not participate. A composite whose weights are all zero matches
nothing.

**A non-finite part score propagates**, and the engine rejects the document. Dropping the part
instead would produce a score computed from a subset of the components — a plausible-looking wrong
number, harder to notice than a document that is simply missing.

### The length prior, and how it differs from `b`

`DocumentLengthRatioScorer` returns `|D| / avgdl`: one for an average document, above one for a
long one. Weighted negatively it is a length prior. Two properties make it a component rather than a
ranker:

- **It is not a scorer alone.** It reads no query term and matches nothing; used by itself it ranks
  documents by length. Give it a negative weight inside a score that does the matching.
- **Its unit is always the document.** Both figures are the index's `DocumentLength` and
  `AverageDocumentLength`, so the ratio means the same thing in every configuration reading the same
  index — which is what makes it usable as a fixed term across an A/B. An index built over windows is
  a different index with its own average length, and a prior measured against it answers a different
  question than the same prior measured against whole documents.

BM25's `b` lengthens the saturation factor for a long document, which damps a query term *in a
document that matched*, in proportion to how much that term occurred. This term is a property of the
document alone: it is added to every document's score, matching or not, and it does not scale with
any term. Two documents that matched identically can therefore be ranked differently by it, which is
what a prior does and what a normalization does not.

### What the engine cannot do for a composite

A prior part scores a document sharing **no** query term, because a length is a property of the
document whatever the query asked for. Such a document gets a non-zero total and **can reach the
page**. The composite therefore does not claim `ITermOverlapScorer` — the engine cannot skip
non-matching candidates on its behalf, and scans the corpus when nothing else narrows the set. Two
ways to keep the result set clean, both the caller's call: keep a matching part's weight above the
priors', or compose inside a cascade stage so the candidates arrive from a retrieval stage that
already decided what matched.

No quality or latency figure is quoted for either type: neither has been measured on a corpus here.

## Scoring a document by its best window (`WindowBm25Scorer`)

A window here is a way of counting term frequencies, not a separate indexed unit: the document is
returned whole, keeps its id and is ranked against other documents. Nothing here chunks anything,
and the caller need not have chunked anything.

For a window `w` of width `s`,

```
score(w) = Σ_t idf(t) · tf_w(t) · (k1 + 1) / (tf_w(t) + k1)
```

and the document's score is the largest such value over every window of every requested width. There
is **no length normalization** in that formula, and the omission is the point: a window's length is
its own width by construction, so a term's damping inside it is decided by how many times the term
occurs in those `s` positions and by nothing else. Score a document by its best passage and length
stops being what ranks it — if you want length to count, put it back as a term of its own, with a
weight you chose.

```csharp
var scorer = new WindowBm25Scorer([32, 128], stride: 16, k1: 1.2);
```

**The whole document is the same scorer.** `includeWholeDocument: true` scores the document as one
window, where every `tf_w` is the document's term frequency and the normalization is 1 — which is
BM25 with `b = 0`, exactly. `WindowBm25ScorerTests` asserts the equality to the bit over a hand-built
corpus and `WindowBm25ScorerPropertiesTests` over five hundred generated ones, so a
windowed-versus-whole comparison made through this type compares one scorer against itself and the
difference is the windowing and nothing else.

**Combined with widths, that flag decides nothing.** Not approximately: the score is the whole
document's, exactly, and the widths are inert. The cause is the formula above rather than the sweep.
A term's contribution is `tf·(k1+1)/(tf + k1)`, which rises with `tf` for every `k1 > 0`; the whole
document holds at least as many occurrences of every query term as any window of it does; so it
dominates each window term by term, and a maximum over a set that contains it can only be itself. At
`k1 = 0` every term contributes its idf once whatever `tf` is, and the whole document still holds
every term present anywhere in it, so the tie is exact there too. Measured on this type over 78,800
(query, document) pairs at `k1` = 0, 0.4, 1.5, 2.4 and 13.0, the gap between
`new WindowBm25Scorer([w], stride, includeWholeDocument: true)` and
`new WindowBm25Scorer(includeWholeDocument: true)` is zero, while the same scorer with the flag off
differs by up to 394. `WindowBm25ScorerTests` asserts it.

So there is no multi-scale sweep to be had from this type, and a caller who wants one — a maximum over
windows *and* the whole document, which is the shape a sliding-window scan usually wants — does not
get it. The same arithmetic constrains a fusion built on a span contract: for any component monotone
in term frequency, a span set containing the whole document makes the maximum the global score, so a
document's score is its global one and the locality half of the sum computes nothing. A global
component belongs in the weighted sum as a term of its own, outside the maximum.

**What it costs.** One merged pass over the positions that actually match, then one window sweep per
width, per candidate. It never takes the term-at-a-time accumulation pass — that pass scores by
ordinal from a per-term weight and carries no positions, and counting frequencies per window needs
the document in hand — so an engine serving it walks the candidate set document by document. That is
a price, not a defect, and it is the reason the topology this scorer belongs to is a cascade:
retrieval over a shortlist, then this on the shortlist.

**Still a term-overlap scorer.** A document sharing no query term has no position inside any window,
so the score is `0` and the engine may skip it. Composed inside a
`WeightedCompositeScorer` next to a component that scores non-matching documents, that promise
belongs to the composite instead — see above.

**Measured, and not reproducible from this repository.** The harness that produced the figures below
lives outside it, so nothing here can be re-derived by a command in this tree; that is stated once and
not repeated per number. What follows is what it should be read as: an indication of the shape of the
effect on two corpora, not a figure to quote.

*Protocol.* Two corpora of long documents, 400 queries each, tokenized as lowercase word tokens so
that the harness and the type agree on segmentation. The dev/test split is the parity of the sampled
query order, and **the width is chosen on dev and read on test** — reading the best row's test column
is selection over the set the interval is computed on, and it inflates the delta by 0.005 to 0.011.
Intervals are 95 % bootstrap over queries.

| corpus | documents | mean terms/document | width chosen on dev | Δ nDCG@10 | 95 % |
|---|---|---|---|---|---|
| `qmsum` (meeting transcripts) | 197 | 9,271 | 1 024 at stride 0 | **+0.1414** | [+0.0920, +0.1887] |
| `qmsum` | 197 | 9 271 | 512 at stride w/4 | +0.1507 | [+0.1005, +0.1978] |
| `narrativeqa` (book-length narrative) | 355 | 52 862 | 2 048 at stride 0 | +0.0030 | [−0.0193, +0.0257] |
| `narrativeqa` | 355 | 52 862 | 2 048 at stride w/4 | +0.0101 | [−0.0095, +0.0303] |

Those are this type against its own whole-document counterpart — `includeWholeDocument` at `b = 0` —
which is the honest within-family comparison, and **on the second corpus it is nothing**: no width
excluded zero, and the development split's deltas were positive at every width while the test split's
were negative or zero at every width. The same code, the same defaults, the same protocol. A width
cannot tell you which corpus you have, which is why the sweep is the caller's to run.

**The baseline decides which number you are reading.** `b = 0` is a weak scorer: whole-document BM25 at
`b = 0` scores 0.7184 on `qmsum`, where a whole-document BM25 tuned on the same dev split
(`k1 = 1.6, b = 1.0`, an interior optimum) scores 0.8321. Measured against *that* baseline — a
re-implementation of the same formula at the type's conventions, `k1` selected independently per side —
the gain is:

| corpus | Δ nDCG@10 against the tuned baseline | 95 % |
|---|---|---|
| `qmsum` at 512 | +0.0348 | [+0.0032, +0.0667] |
| `narrativeqa` at 512 | **−0.0363** | [−0.0655, −0.0087] |

Those two rows hold one arm's `k1` fixed and tune the other's, which is the asymmetry that produced
them: the windowed arm ran at an effective `k1` of 0.3 to 0.5 against the whole document's 1.2, so some
of what they report is a retuned saturation constant rather than locality. Tuning both arms over a
15 × 7 `(k1, b)` grid on the same development split, at the type's conventions throughout, gives:

| corpus | whole-document `(k1, b)` chosen on dev | windowed `(k1, width, stride)` chosen on dev | Δ nDCG@10 | 95 % |
|---|---|---|---|---|
| `qmsum` | `k1 = 2.4, b = 0.75` | `k1 = 0.4, w = 512, stride w/4` | **+0.0413** | [+0.0060, +0.0794] |
| `narrativeqa` | `k1 = 13.0, b = 0.9` | `k1 = 2.4, w = 2048, stride w/4` | **−0.0198** | [−0.0409, −0.0007] |

Both whole-document optima are interior — `qmsum` peaks at `k1 = 2.4` and falls away on both sides at
every `b` tried, `narrativeqa` at `k1 = 13.0` — so the negative is not an under-tuned baseline. Note
the distance between the two arms' chosen `k1`: a window with no length term saturates earlier than a
whole text does, and that difference is large enough to reverse a sign, which is why holding one `k1`
across both arms measures it instead of locality.

**Neither row is a property of windowing, and the grid says so.** Over the 180 windowed
configurations swept against the tuned baseline, read on test:

| | median Δ | cells positive | dev-selected Δ | best cell on test |
|---|---|---|---|---|
| `qmsum` | **−0.0028** | 48 % of 180 | +0.0413 | +0.0489 |
| `narrativeqa` | **−0.0466** | **0 % of 180** | −0.0198 | −0.0198 |

On `qmsum` the cell the development split picked is very nearly the best cell in the grid, and the
grid's median is a small negative number: one configuration beat a tuned baseline and its
neighbourhood did not. On `narrativeqa` not one of the 180 configurations is positive, the
dev-selected one *is* the best of them, and the width profile improves monotonically out to 2 048 and
is still negative. Read the corpus that pays as a configuration that measured well on that corpus.

**Which queries it pays on.** Read against the same tuned baselines inside strata, the delta tracks
query length on both corpora, and does not track document length consistently:

| | `qmsum` | `narrativeqa` |
|---|---|---|
| shortest tercile of distinct query terms | +0.061 [+0.001, +0.125] | +0.020 [−0.007, +0.049] |
| longest tercile | −0.030 [−0.084, +0.023] | −0.030 [−0.071, +0.005] |
| corr(Δ, query length) | −0.72 | −0.75 |
| corr(Δ, judged-document length) | −0.84 | **+0.30** |

The document-length correlation changes sign between the two corpora, which is not what a moderator
looks like; on `qmsum` the short documents carry the short questions, so its shortest-quartile result is
a query-length result. Of the eight cells across both corpora, one — `qmsum`'s shortest quartile of
judged-document length, **+0.130 [+0.060, +0.205]** — has an interval excluding zero. A window holding
512 tokens cannot co-locate a 119-term query, and these are the two facts on either side of it.

So a caller who has already tuned `Bm25Scorer` should expect far less than +0.141, and on
book-length narrative should expect a loss. That is the figure that answers "should I adopt this
instead of tuning what I have", and it is the one to plan against.

**The stride is half the decision.** The type's default makes windows abut; a stride of a quarter width
overlaps them four deep, which is worth +0.151 instead of +0.141 at a narrower width. It also decides
whether a narrow window is unusable or merely useless: at 16 terms against a stride of a quarter width
the delta is +0.005 [−0.045, +0.053], and at the default stride −0.022 [−0.070, +0.025]. Neither is
the −0.20 an earlier re-implementation reported at that width, which was its fixed-count candidate
generator and not the width.

**The identity was checked here, at this document length.** `includeWholeDocument` and
`Bm25Scorer(k1, b: 0)` agreed to the bit — maximum absolute difference 0 — over all 78,800
(query, document) pairs on both corpora, and a Python re-implementation of the same formula reproduced
every score to 4 × 10⁻¹⁴ at the stride that dump was written at.

That figure was previously given as 1.7 × 10⁻⁶, read against a dump taken at a stride of a quarter
width — which is not the stride the dump holds. At `w/4` the same arithmetic diverges from it by up
to 30, the size of a score rather than of a rounding error, and the windows that do match are those
whose start happens to be a multiple of the width. The 1.7 × 10⁻⁶ was a `float32` prefix-sum floor
that did not apply: prefix counts are exact integers below 2²⁴, so the only difference left is the
order of the double summations. A second dump, written explicitly at `w/4`, agrees to 9 × 10⁻¹⁴ over
all 78,800 pairs, and each dump now carries its stride in its filename. This mattered because the
`stride w/4` result had never been cross-checked against the type at that stride. The generated tests
establish the identity; these establish it where a window is a decision rather than a formality.

## Score boosting (`BoostedTextSearchEngine`)

Wrap any engine to boost or damp its ranking without changing the engine. The boost is a
function of the whole result, so it can read the score, the document metadata or external
data (a closure over your own store):

```csharp
ITextSearchEngine boosted = new BoostedTextSearchEngine(baseEngine,
    result =>
    {
        double factor = 1.0;
        if (result.Document.Category == "priority")
            factor = 2.0;                                  // up-weighted metadata
        if (result.Document.Fields.TryGetValue("stale", out _))
            factor *= 0.5;                                 // damp old matches

        return new ScoreBoost(Multiply: factor, Add: -0.5); // factor and/or offset, signed
    });
```

Writes are forwarded to the inner engine; `Search` applies `score * Multiply + Add` to every
candidate, then re-sorts and re-applies `Limit`/`MinimumScore`. A plain double is accepted as
a multiplicative factor (`result => 2.0`). Positive boosts (factor &gt; 1, positive offset) and
negative ones (factor in (0, 1) damp, negative offset penalty) are equally expressible; factor 0
drops the document entirely. The decorator requests more candidates than the final limit
(`maxCandidates`, default 50) so boosted documents can surface.

## Learning from past choices (`QueryFeedbackHistory`)

A ranking function reads the query and the corpus. Sometimes the answer depends on something the
text does not carry — an internal name for a recurring obligation, an abbreviation only the people
who use it know. The evidence for it is what was chosen last time, and that evidence is already
in application logs.

`QueryFeedbackHistory` holds which document each query resolved to, and `FeedbackAwareTextSearchEngine`
consults it on every search:

```csharp
using LexiSharp.Ranking;

var history = new QueryFeedbackHistory();
var engine   = new FeedbackAwareTextSearchEngine(baseEngine, history, maxBoost: 5.0);

// On every query the user answers, record the choice.
engine.Learn(userQuery, selectedDocumentId);

var results = engine.Search(userQuery);
```

Two ways to read the history: `GetAssociations` is the exact lookup for a repeated query, and
`GetFuzzyAssociations` scores every recorded query by term overlap — intersection over the longer
of the two term sets — so a differently-worded query still reaches the document it led to before.
Recorded documents carry a strength from how often they were chosen under that query; a query
sharing no terms with the recorded one contributes nothing. Across several similar queries, a
document keeps its strongest positive association — many loosely similar queries cannot add up to
outrank the query that matched it exactly — while negative rewards accumulate separately and can
cancel that positive evidence.

The engine adds that strength to the primary score, bounded by `maxBoost`, then re-sorts. The bonus
is additive by default; `FeedbackBoostMode.Multiplicative` makes `maxBoost` a relative change
(`0.5` is at most +50 % at full strength), so the same setting does not depend on the scale of the
underlying scorer. A `candidatePool` over-fetches from the inner engine and cuts the page after the
boost, so a document beyond the caller's `Limit` can still enter it; without a pool, the history
only promotes among what the primary ranking already returned. The pool path also applies
`Offset` and `MinimumScore` to the boosted ranking rather than to the inner one. That is what lets
this compose with a boosted or hybrid engine rather than replace one.

`Snapshot` and `Restore` persist the history with its counters intact — a query answered five
times is stored as five, not as one.

### Recency: each choice decays on its own clock

The default history keeps every click forever, normalized by the strongest document under the
query. To let old choices fade, construct it with a `RecencyPolicy`:

```csharp
using LexiSharp.Adaptive;
using LexiSharp.Ranking;

var history = new QueryFeedbackHistory(
    tokenizer: null,
    new RecencyPolicy(
        halfLife: TimeSpan.FromDays(30),
        maxAge: TimeSpan.FromDays(365)));

// Each interaction carries the instant it happened.
history.Record("quarterly report", "doc-1", reward: 1.0, at: observedAt);

// Each read carries the instant to evaluate at.
var associations = history.GetAssociations("quarterly report", now);
```

Every `(query, document)` pair owns `(x, last_at)`: a signed accumulated reward already decayed to
its own `last_at`. `Record(..., at)` decays `x` by `2^(-(at - last_at) / halfLife)`, adds the
reward (negative is still a rejection), and advances `last_at`; adding another document to the same
query does not refresh it. A read projects `x` to `now` and exposes

`Strength = sign(x) · (1 - 2^-|x|)`

in `[-1, 1]`. There is **no** per-query max division in this mode: a query never used for months
actually loses its strength, including a query with only one document, and the same holds in
`GetFuzzyAssociationScores`, where old associations compete on absolute strength with fresh ones.
`MaxAge` expires each pair on its own clock.

The price is an explicit scale: one fresh click is `0.5`, two are `0.75`, and a half-life of
silence halves the mass (not the already-saturated strength). Tune `maxBoost` for that scale if you
drive the engine with it. The mode is opt-in; the constructor without a policy keeps the historical
additive, max-normalized `Strength` unchanged.

Instants are caller-supplied, not read from a hidden clock. For a given pair, `at` must not run
backwards (`ArgumentOutOfRangeException`); a read before that pair's last observation sees its mass
at the last observation rather than amplifying it. Untimed members (`Record(query, doc)`,
`GetAssociations(query)`, fuzzy reads without `now`, `Snapshot()`, `Restore(entries)`) throw on a
decaying history. Use `SnapshotTimed()` / `RestoreTimed(entries)` to persist the masses and their
instants; `Restore(entries, at)` adopts an old untimed snapshot at a single chosen instant. The
`Seed` overloads also accept instants.

`FeedbackAwareTextSearchEngine` carries the instant through `Search(query, now, ...)` and the
`Learn(query, documentId, at)` overloads (with reward and single-channel variants);
`FeedbackAwareTextSearchEngine<TPayload>` takes `Search(query, now, options, payload)` and
`Learn(payload, query, documentId, at)`. A non-decaying history ignores the instant, so the same
call site serves both modes. Calling an untimed member while any selected history decays throws
`InvalidOperationException` before mutating any channel.

`QueryFeedbackHistory` is thread-safe: reads take a shared lock and may run concurrently, while
`Record`, `Seed`, `Forget` and `Restore` take the exclusive writer lock. `Snapshot` returns
detached dictionaries, so a caller can serialise it after the lock is released; `SnapshotTimed`
already returns copied tuples. The history implements `IDisposable` to release its lock.

### When the history belongs to a user

One history per engine is the right shape when the history is about the corpus — a set of canonical
documents, a deployment's preferred terms. It is the wrong shape when it is about who is asking:
a history shared across users is evidence about none of them in particular, and serving someone the
choices of strangers promotes documents they did not shape.

`FeedbackAwareTextSearchEngine<TPayload>` takes a selector instead of a history, so one engine
serves many:

```csharp
internal sealed record Viewer(string Id);

var engine = new FeedbackAwareTextSearchEngine<Viewer>(
    baseEngine,
    viewer => histories.TryGetValue(viewer?.Id ?? "", out var h) ? h : null,
    maxBoost: 5.0,
    requirePayload: true);

// Learn against the viewer who made the choice, not "the" user.
if (engine.Learn(viewer, query, chosenDocumentId))
    await SaveAsync(histories[viewer.Id]);

var results = engine.Search(query, options, viewer);
```

The selector returning `null` means this search has no history — a viewer who has answered
nothing — and the search is served unchanged. That is different from a payload that never arrived,
and `requirePayload` distinguishes them the same way it does on `BoostedTextSearchEngine`: a search
that lost its viewer would otherwise come back unboosted, and unboosted still looks plausible.

`Learn` returns `false` when the selector mapped the payload to no history, so the caller learns
that the choice was not recorded rather than assuming it was.

### Cost

`GetFuzzyAssociations` walks every recorded query, so its cost is proportional to the size of the
history, not the depth of the index. A recorded query's terms are computed once when it is
recorded — the tokenizer belongs to the history and cannot change — so a search does not tokenize
them again. Measured over a 2 000-query history: 3454 µs per query before that, 1283 µs after, and
the gap widens with the history. Past that size the walk is the thing to measure before assuming
the channel is cheap; `GetAssociations`, an exact lookup keyed on the whole query, does not walk.

### What the channel is worth, measured

On SciFact (5,183 documents, 300 judged test queries, BM25 at `k1 = 1.5, b = 0.75`), with the
history built from the first 150 queries and read on the second 150, `maxBoost: 5.0` and
`minSimilarity: 0.3`. The recorded choice is the judged-relevant document the base engine ranks
**lowest** — the result a click would have to correct:

| recorded history | held-out nDCG@10 | Δ | held-out queries an association reached | improved / worse |
|---|---:|---:|---:|---:|
| 0 | 0.6297 | — | 0 / 150 | 0 / 0 |
| 10 | 0.6297 | +0.0000 | 4 / 150 | 0 / 0 |
| 25 | 0.6297 | +0.0000 | 5 / 150 | 0 / 0 |
| 50 | 0.6330 | +0.0033 | 9 / 150 | 1 / 0 |
| 100 | 0.6330 | +0.0033 | 25 / 150 | 1 / 0 |
| 150 | 0.6339 | +0.0042 | 31 / 150 | 2 / 0 |

What the channel is worth is the other case: **one association per query, for that query** — the
query repeated with its choice recorded — is **0.6891 against 0.6297, +0.0595, with 30 queries
improved and none made worse**.

So "from how many associations" has two answers and only one of them is about counting. A query's
own association pays immediately; associations between *different* queries — the fuzzy path — reach
a fifth of the held-out queries at 150 recorded queries and move the metric by 0.004. The history
is worth having for the queries it has seen, and is nearly inert for the ones it has not.

The limits are the measurement's: one corpus, one scorer configuration, binary relevance, choices
that are judged-relevant documents rather than real clicks (which are sometimes wrong), and a
file-order split. The `CalibrationMeasurementTests.FeedbackHistory_Associations_OnSciFact` test
reproduces the table with `dotnet test --filter`.

#### Decaying feedback, measured

The corpus has no timestamps, so this measurement assigns synthetic ages to test the mechanism,
not to claim a field result. On SciFact, same BM25 index and held-out 150 queries:

- **Scale calibration.** One fresh association per test query, read at the same instant, with a
  decayed `halfLife: 30d` and `maxBoost: 10` reads **0.6891** — identical to the historical mode's
  `0.6891` at `maxBoost: 5`, because a fresh decayed click has strength 0.5 instead of 1.0.
- **Stale versus fresh.** The 73/150 held-out queries whose base top-1 is wrong get ten unit
  clicks on that wrong document 180 days before `now`, then one unit click on the lowest-ranked
  relevant document at `now`. Base nDCG@10 on that subset is **0.2550**; full test is **0.6297**.

| history mode | subset nDCG@10 | Δ subset | improved / worse | full nDCG@10 | Δ full |
|---|---:|---:|---:|---:|---:|
| undecayed, `maxBoost: 5` | 0.2668 | +0.0118 | +8 / -0 | 0.6354 | +0.0058 |
| decayed, `H = 7d`, `maxBoost: 10` | 0.3753 | +0.1203 | +28 / -0 | 0.6882 | +0.0586 |
| decayed, `H = 30d`, `maxBoost: 10` | 0.3753 | +0.1203 | +28 / -0 | 0.6882 | +0.0586 |
| decayed, `H = 90d`, `maxBoost: 10` | 0.2944 | +0.0394 | +19 / -0 | 0.6488 | +0.0192 |
| decayed, `H = 365d`, `maxBoost: 10` | 0.2944 | +0.0394 | +19 / -0 | 0.6488 | +0.0192 |
| control: `H = 30d`, no age gap | 0.2944 | +0.0394 | +19 / -0 | 0.6488 | +0.0192 |

With a half-life shorter than the gap (7d or 30d) the stale mass is weak enough that the fresh
correction wins; at 90d or 365d the ten old clicks 180 days later still outweigh one fresh click,
so the gain falls back. The control — same decaying policy and both batches recorded at `now` —
matches the 90d row: the gain comes from the age gap, not from the saturation curve alone. The
measurement is one corpus, synthetic ages, synthetic "wrong old choice" clicks, and a fixed
`maxBoost` scale; it says the mechanism behaves as intended, not what a real click log would gain.
`CalibrationMeasurementTests.FeedbackHistory_Decay_OnSciFact` reproduces it with
`dotnet test --filter`.

## Boosting on the search, not only on the document

`BoostedTextSearchEngine`'s boost sees one candidate. That is enough for a decision the document
settles — its field weights, its category, its age — and not enough for one the *ranking* settles,
which is the decision that matters when a boost is a correction rather than a preference.

`BoostedTextSearchEngine<TPayload>` widens what the boost is told. It receives a
`BoostContext<TPayload>` carrying the query as issued, the inner engine's own pre-boost ranking,
the confidence of each candidate, and the caller's payload:

```csharp
using LexiSharp.Core;

// Fires only when the base ranking is close. TopConfidence is the WinnerMargin gap to the
// runner-up: near 1 is a clear winner, near 0 is a near-tie.
var engine = new BoostedTextSearchEngine<CallerContext>(
    inner,
    (context, candidate) =>
        context.TopConfidence < 0.2 && candidate.DocumentId == "b"
            ? new ScoreBoost(Add: 50)
            : ScoreBoost.None());

var results = engine.Search(query, options, new CallerContext(user, DateTimeOffset.UtcNow));
```

The context is built once per search and shared by every candidate, so a check on the whole ranking
is evaluated once per query rather than once per document. `ScoreBoost.None()` is what a boost
returns when it declines — **not** `default(ScoreBoost)`, which is all zeroes and therefore
*excludes* the document. That distinction is called out on `ScoreBoost` because the two read alike
and mean opposites.

`BoostContext<TPayload>` is a class, not a `readonly record struct`. It is handed to the boost once
per candidate, so a struct would be copied on each of those calls — and a copy cannot hold the
memoized confidence array, which would then be rebuilt per candidate instead of per query. At four
reference fields the struct form is also not free: 32 bytes copied per candidate call against 48
bytes of allocation for one instance per query.

The confidences are computed on first read rather than at construction, so a boost that reads only
the payload never pays for the walk. On a 500-document corpus at `maxCandidates: 50`: the
candidate-only `BoostedTextSearchEngine` allocates 8928 B/search, a contextual boost reading only
`Payload` the same 8928 B, and one reading `TopConfidence` 9776 B.

The payload-less overload passes `null`, and the boost sees
`context.PayloadSupplied == false`. A caller holding a plain `ITextSearchEngine` cannot reach the
payload at all, so a boost that is *built* on it stops applying without any sign — the results
still look plausible. For a boost that cannot work without one:

```csharp
var engine = new BoostedTextSearchEngine<CallerContext>(
    inner,
    (context, candidate) => /* ... */,
    requirePayload: true);
```

The payload-less `Search` then throws, naming the engine and the interface it cannot reach. It
throws after the empty-request check and before the inner engine runs, so a request that could
never produce results still returns an empty page and a misrouted call costs nothing. Leave the
flag off for a boost that reads only the ranking, which needs no payload and must keep working
through the plain `ITextSearchEngine` surface.

`BoostContext.TopScore` is a raw score on the inner engine's scale — BM25, a dense similarity, a
fusion score. A `Ranking.CalibratedScoreConfidence` fitted on one of those says nothing about
another, so a gate comparing it against a fitted threshold has to re-fit when the pipeline's
engine changes. `TopConfidence` is the scale-invariant alternative, relative to the result set
rather than a probability. `docs/observability.md` has the two composed.

### Measured: the example boost is not safe

`CalibrationMeasurementTests.ContextualBoost_Regressions_OnSciFact` runs the title-match boost this
section uses as its example (`ScoreBoost(1.5, 0)`, any query term appearing in the title) over
SciFact's 300 judged queries: base nDCG@10 **0.6623**, blind **0.0996** with **222 of 300** queries
worse, and gated on `TopConfidence < 0.5` **0.2056** with **187** worse. The gate removes 35 of the
regressions and leaves 187: a ×1.5 multiplier on a term that happens to appear in a title is a
different ranking, not a correction of one, and no amount of context makes it a correction.

That is a measurement of *that* boost, not of the seam. A boost that is a real correction — a fact
about the document the ranking cannot see, or a choice the user made — is what the context exists
for, and it has to be measured on the data it corrects; the section's own advice to gate on the
ranking's uncertainty is necessary and not sufficient.

### Where the payload goes, and why it is not in `SearchOptions`

`TPayload` is the caller's per-search state, reaching the boost as `context.Payload`. It is
deliberately not a property of `SearchOptions`: that record has value equality and a serializable
shape, and a caller-defined value among its properties would put both at the mercy of whatever
`Equals` that type implements. The payload travels as a separate argument instead.

When a boost needs more than one concept — user *and* date, say — that is a `record` the caller
owns, not a shape this library has to guess at:

```csharp
internal sealed record CallerContext(string User, DateTimeOffset Now, string? ExperimentArm);
```

### Finding out whether an engine accepts one

The generic engine implements `IContextualSearchEngine<TPayload>`, an optional capability in the
same family as `IFacetedSearchEngine` or `IDetailedSearchEngine`. Code holding a plain
`ITextSearchEngine` cannot tell from the type whether a payload will be honoured, so it tests:

```csharp
var results = engine is IContextualSearchEngine<CallerContext> contextual
    ? contextual.Search(query, options, userContext)
    : engine.Search(query, options);
```

The payload type is the interface's type parameter rather than `object`, so a
`BoostedTextSearchEngine<CallerContext>` answers to `IContextualSearchEngine<CallerContext>` and
nothing else: handing it the wrong state does not compile. The plain
`Search(query, options)` overload still exists and passes `default`, which is what lets an unaware
pipeline run the engine at all — without the state it had the means to use.

`BoostedTextSearchEngine` (no type parameter) is the original, candidate-only form and is
unchanged. It forwards to the generic one, so there is one ranking implementation.

## Proximity

BM25 scores a document by *how often* the query terms occur and is blind to *where*. `quick fox` in
« the quick brown fox jumps over the lazy dog » scores exactly what it scores when the two words sit
in the same sentence. `ProximityReranker` is the second stage that notices the difference, using the
term positions the index already stores.

It is a **reranker**, not a scorer, on purpose: it refines a shortlist the first stage already deemed
relevant, and never promotes a document the first stage rejected. The first stage does the recall
work; this only reorders.

The measure is the **minimum window**. With `n` distinct query terms, `W` is the smallest number of
consecutive positions containing an occurrence of each, and `tightness = n / W` — `1.0` when the
terms are contiguous, smaller as they spread. Two shapes turn that into a score, and they are **not**
interchangeable:

```csharp
// Damp: multiply. Can only lower a score, down to the floor at worst.
new ProximityReranker(index, tokenizer, strength: 1.0, mode: ProximityMode.Damp, floor: 0.5)

// Boost: add strength × Σ idf(t) × tightness. The proximity term lives on its own scale,
// so it can only raise a score and never demotes on distance alone.
new ProximityReranker(index, tokenizer, strength: 1.0, mode: ProximityMode.Boost)
```

`strength = 0` is a no-op in both, and so is a `floor` of 1. A single-term query is always a no-op,
and a candidate missing one of the query terms is **left untouched** — whether it should match every
query term is the first-stage scorer's judgement, not this one's. Field boundaries count as distance,
since separate field runs are separated by a position gap.

**The floor is not a knob, it is a bug fix.** The obvious decay `1 - strength × (1 - n/W)` is
unbounded: two terms 81 positions apart in a 100-token document give `n/W ≈ 0.025`, a 97.5 % penalty,
and at opposite ends of a 10 000-token document `n/W ≈ 0.0002`. That punishes a document for being
*long*, when « are these terms near each other? » is a relative question. The first version had no
floor and cost 0.15 nDCG@5 on the reference corpus. The unit tests did not catch it, because they
asserted that an adjacent match outranks a spread one — which holds just as happily under a 2 %
penalty as under a 97 % one.
`TheDampPenaltyIsBoundedRegardlessOfDocumentLength` pins it.

**And the measurement:**

| Config | reference (nDCG@5) | NFCorpus (nDCG@10) | SciFact (nDCG@10) |
|---|---|---|---|
| BM25 | 0.8751 | 0.308 | 0.662 |
| BM25 (tuned) | 0.8978 | 0.311 | 0.664 |
| proximity, damp s=0.25 | 0.8751 | 0.308 | 0.660 |
| proximity, damp s=1 | 0.8583 | 0.302 | 0.653 |
| proximity, boost s=1 | 0.8751 | 0.308 | 0.662 |

**Damp loses, by 0.017 — against 0.152 for the unbounded decay this replaced**, so most of what that
larger penalty measured was the bug rather than the idea. Boost stays neutral: it moves scores without
moving the ranking, and on NFCorpus it is a hair better on MRR (0.519 vs 0.516) at identical nDCG.

The likely reason neither helps: nDCG@10 here is decided by whether the right document makes the top
ten at all, and BM25's term-frequency signal already orders that set well, so proximity only
reshuffles documents whose scores are already close. The gains it is credited with in the literature
come from exact-phrase tasks and from a tuned phrase *clause* as a separate scoring term, not from
one global strength applied after the fact.

So: **do not assume proximity helps.** It ships because the arithmetic is specified, tested, and
cheap to evaluate on your own corpus — `--configs bm25,bm25-proximity,bm25-proximity-boost`. It is
the right tool when a spread-out match really is a weaker match, which is a property of your data.

## Standalone BM25 reranking over any shortlist

`Bm25Reranker` brings the same BM25 arithmetic and per-term explanation to shortlists that
never went through a LexiSharp index — candidates from EF Core, a vector store, a remote
search API or a language model. It is both an `IReranker` over `SearchResult`s and a raw-text
ranker returning each match's original index:

```csharp
using LexiSharp.Ranking;

// A reranker can be dropped straight into a pipeline over SearchResults.
IReranker reranker = new Bm25Reranker();

// Or rank arbitrary strings, with or without wrapping them in a SearchResult.
var ranked = reranker.RankTopK("refresh token rotation", candidates, topK: 5);
// ranked[i].Index -> original position in `candidates`
// ranked[i].Text  -> original text
// ranked[i].Score -> BM25 score

var asyncRanked = await reranker.RankTopKAsync("refresh token rotation", candidateStream, topK: 5);
```

**Where the statistics come from matters.** With no `Bm25CorpusStatistics` argument the
candidate list is treated as its own corpus: document frequencies and average length describe
the shortlist, which is self-contained and can be useful for arbitrary standalone texts, but
makes IDF depend on which candidates happen to be present. When the shortlist is a slice of a
larger collection, build one snapshot from the full corpus and pass it to the constructor:

```csharp
var statistics = await Bm25CorpusStatistics.CreateAsync(
    corpusTexts, tokenizer, cancellationToken);
var reranker = new Bm25Reranker(statistics: statistics, tokenizer: tokenizer);
```

Use the same tokenizer for the snapshot and the reranker, or the terms will not line up. The
snapshot counts every document (including empty ones) and divides the token total by that
count, matching the index defaults. Query terms are deduplicated; candidates with no matching
query term score `0` and are omitted, non-finite scores are dropped, `minimumScore` filters and
the incoming order settles ties. Only `SearchDocument.Text` is scored for `SearchResult`
candidates; `TextFields` are ignored, so this is single-field BM25 rather than BM25F. The
scores match a default `Bm25Scorer` over the same corpus statistics.

`Bm25Reranker` also implements `IRerankerExplainer`: an explanation decomposes the score into
one signal per matched query term (`bm25:<term>`) and reports the rank before and after.

## Query-term reweighting

BM25 sums one contribution per query term, each weighted by its idf. A co-occurrence graph learned
over a sliding window says which query terms habitually travel together, and
`CoOccurrenceQueryTermWeighter` turns that into one weight per term;
`ReweightingTextSearchEngine` applies it without changing which terms the query has:

```csharp
PmiTermExpander graph = PmiTermExpander.LearnFrom(corpus, tokenizer);

var weighter = new CoOccurrenceQueryTermWeighter(
    graph, strength: 0.25,
    mode: QueryTermWeightingMode.Centrality,
    minimumQueryTerms: 30);

ITextSearchEngine engine = new ReweightingTextSearchEngine(
    index, new Bm25Scorer(1.5, 0.75), weighter, tokenizer);
```

For a query `Q` and a term `t`, `relation(t) = Σ_{u ∈ Q, u ≠ t} max(0, PPMI(t, u))`, and the
weight is `1 / (1 + strength · relation(t))` for
`QueryTermWeightingMode.Redundancy` or `1 + strength · relation(t)` for
`QueryTermWeightingMode.Centrality`, normalized so the most important
term carries `1`. `strength = 0` is the no-op control. The two modes are opposite readings of the
same statistic and are **not** interchangeable:

- **Redundancy** treats a term tied to the rest of the query as a concept the query already
  contains, and damps it.
- **Centrality** treats the same term as the query's core, and promotes it; an isolated term is
  more likely to be noise.

A weight is a property of one query, so the decorator rebuilds the scorer per search: the prototype
is never mutated and concurrent searches cannot see each other's weights. Queries carrying `"`,
`*` or `~` pass through untouched, because their terms are not the tokenizer's terms.

**The measurement.** nDCG@10, in-sample, `--no-tuned`, one learned graph per corpus:

| Corpus | BM25 | Redundancy (0.25 / 0.5 / 1) | Centrality (0.25 / 0.5 / 1) |
|---|---|---|---|
| NFCorpus (323 q) | 0.308 | 0.308 / 0.301 / — | 0.296 / 0.291 / 0.288 |
| SciFact (300 q) | 0.662 | 0.617 / 0.548 / — | 0.616 / 0.602 / 0.596 |
| ArguAna (1 406 q) | 0.320 | 0.238 / 0.226 / 0.219 | **0.328 / 0.328 / 0.327** |

One cell is positive: **centrality on ArguAna, +0.008**, stable across the three strengths. Every
other cell is negative, and on the two short-query corpora the loss at the mildest strength is
0.012 and 0.046. The reading follows the query lengths: with a handful of terms, the graph's
relation is estimated from almost nothing and the reweighting overrides an idf that already
separated the terms; with a whole argument as the query, the relation is measured from many terms
and promoting the core helps a little.

**The floor makes it safe.** `minimumQueryTerms` declines the estimate below a number of distinct
query terms, and 30 is the line these three corpora put it at:

| Corpus | BM25 | Centrality 0.25 | Centrality 0.25, floor 30 |
|---|---|---|---|
| NFCorpus | 0.308 | 0.296 | **0.308** |
| SciFact | 0.662 | 0.616 | **0.662** |
| ArguAna | 0.320 | **0.328** | **0.328** |

With the floor the two short-query corpora are scored exactly as BM25 — the weighter is a no-op on
every one of their queries — while ArguAna keeps the 0.008. The rule is not free: it says « only
apply this where the query is long enough to estimate the relation », and 30 is a property of these
corpora rather than a constant. But it turns a corpus-dependent loss into an opt-in that does not
hurt the cases the estimate cannot serve.

**The gain overlaps with the tuned length term.** The reweighting rows can be measured at the
run's reference operating point (`--reference-bm25`), and on ArguAna the same weighter against
`b = 1` reads:

| ArguAna | BM25 | + centrality 0.25 | + centrality 0.5 |
|---|---|---|---|
| `b = 0.75` | 0.320 | **0.328** | **0.328** |
| `b = 1` (reference) | 0.353 | 0.354 | 0.355 |

**+0.001 / +0.002**, not +0.008. The two changes push in the same direction — the tuned `b = 1`
already removes the length penalty the graph was partly compensating for — so the effect is not
additive, and a tuned engine keeps a thousandth of it. The 0.008 is a property of the untuned
operating point, not a gain to promise on top of tuning.

**This is not the published method.** Aklouche, Bounhas and Slimani (2019/2021) derive a
discriminative-power weight from a co-occurrence graph and report significant gains on
long-query TREC collections; the two modes here are the two readings of that statistic, not a
reproduction of their formula. What the table establishes is narrower and useful: **the direction
matters, the effect is corpus-dependent, and only a long-query corpus shows a gain** — which is
why the feature is opt-in and measured per corpus.

**Cost.** Learning the graph is one pass over the corpus (`PmiTermExpander.LearnFrom`), measured at
4–8 s on these corpora. Reweighting itself is per query and cheap: on ArguAna, a row costs about
3 s at `--jobs 8` against BM25's 0.9 s, because the scorer still uses the ordinary BM25 paths —
unlike BM25VA, nothing here declines them.

## Saturating a repeated query term (`SaturatingQueryTermWeighter`)

BM25 saturates a term's occurrences in the **document** with `k1`. The **query** side is linear:
a word the caller wrote five times counts five times. That is a fine reading of a three-word query
and a poor one of a paragraph, where a prompt or a generated expansion repeats a concept and the
repetition is accidentally worth as much as a deliberate mention.

`SaturatingQueryTermWeighter` applies the matching curve to the query side:

```csharp
ITextSearchEngine engine = new ReweightingTextSearchEngine(
    index,
    new Bm25Scorer(),
    new SaturatingQueryTermWeighter(k3: 8),   // the default constant
    Tokenizer.Default);
```

A term written `qtf` times weighs `(k3 + 1) · qtf / (k3 + qtf)` — at `k3 = 8`, twice is `1.8×`
once, ten times is `5×`, and the ratio converges to `k3 + 1 = 9×` however long the query gets. The
weights are **relative**: they are normalized so the heaviest term carries `1`, which leaves every
score of a query multiplied by the same constant — the ranking is what changes, not the scale.
`k3 = 0` returns `1` for every term and is the no-op control; a query whose terms all occur once
returns an empty map and is ranked by the prototype scorer, at no cost.

**Use it with `QueryTermWeighting.Distinct`** (the `Bm25Scorer` default). `QueryFrequency` also
multiplies a term's idf by its count, so the two together count the repetition twice;
`SaturatingQueryTermWeighter` is the *saturating* alternative to that setting, not an addition to
it. Custom weights — an agent's own expansion weights, a learned query encoder — need no weighter at
all: `IWeightedQueryScorer.WithTermWeights` is the seam underneath, applied to a scorer copy for
one query. Only `Bm25Scorer` consumes weights today, so the variants without per-query weights
(BM25+, BM25L, BM25VA) cannot be driven by it.

**The measurement.** nDCG@10, `--no-tuned`, default analysis, `k1 = 1.5`, `b = 0.75`, the BM25 row
this repository pins:

| Corpus | BM25 | k3=0 (control) | k3=4 | k3=8 | k3=16 |
|---|---:|---:|---:|---:|---:|
| ArguAna (1 406 q) | 0.320 | 0.320 | 0.343 | **0.346** | **0.346** |
| FiQA-2018 (648 q) | 0.232 | 0.232 | 0.234 | **0.234** | 0.233 |
| NFCorpus (323 q) | 0.308 | 0.308 | 0.308 | 0.307 | 0.307 |
| SciFact (300 q) | 0.662 | 0.662 | 0.662 | 0.662 | 0.662 |

**+0.026 on ArguAna, +0.002 on FiQA, −0.001 and 0 elsewhere.** The reading is the query length,
and it is the same reading the co-occurrence weighter gets one section above: ArguAna's queries are
whole arguments, so their content words repeat and the query side has something to saturate;
NFCorpus's and SciFact's are keyword strings that almost never repeat, so the weighter is the
identity and the rows are the control row to the last digit of the metric. FiQA sits in between —
real questions, a repetition here and there — and reads a thousandth of a point up, with R@10 moving
0.298 → 0.304. `k3 = 8` and `k3 = 16` are equal on ArguAna, so the default is not a constant fitted
to that corpus — the curve is already flat there. The wall column does not move (0.8 s for BM25,
0.5 s for the saturated row on ArguAna at `--jobs 7`): this changes one multiplication per query
term, not the scoring path.

**What this is not.** It is not a measurement of a model-generated query workload: BEIR's queries
are human-written, and ArguAna's repetition is rhetorical rather than prompt-induced. It establishes
that the saturating reading is worth more than the linear one where repetition exists, and free
where it does not — which is the property a pipeline that feeds LLM expansions into the lexical
engine needs. A workload with real HyDE expansions can be measured with the same flag:
`--query-saturation 0,4,8` on the harness.

## Explainable scoring and BM25 tuning

Audit any ranking decision term by term, then let the corpus pick its own parameters. The
explainers cover the additive scorers — BM25, TF-IDF and query likelihood
(`QueryLikelihoodScorer` also exposes the collection-model contribution of query terms the
document does not contain); a pure filter like `BooleanScorer` has no additive breakdown and
`Explain` returns `null` for it:

```csharp
var engine = new RankedTextSearchEngine(index, new TfIdfScorer());
ScoreExplanation? why = engine.Explain("doc-1", "search engine");
// why.Terms -> per-term TF, IDF and score contribution; why.LengthRatio, why.Parameters...

var bm25 = new RankedTextSearchEngine(index, new Bm25Scorer());
ScoreExplanation? whyBm25 = bm25.Explain("doc-1", "search engine");

var tuner = new Bm25ParameterTuner(index, validationQueries: [
    new Bm25ValidationQuery("search engine", ["doc-1", "doc-7"]),
    new Bm25ValidationQuery("fuzzy matching", ["doc-3"]),
]);
Bm25TuningResult tuning = tuner.Tune(topK: 5);          // grid search over k1 x b
var tunedEngine = new RankedTextSearchEngine(index, new Bm25Scorer(tuning.Parameters));
```

Each validation query lists the relevant document ids; candidates are judged with
`Precision@k`, `Recall@k`, `F1@k` (default) or `nDCG@k` (`RetrievalMetrics`), averaged over the
set. The index is never mutated; `tuning.Grid` exposes every evaluated `(k1, b)` point.

There are four tuners, and picking the right one is the whole point:

| Tuner | Searches | Cost | Reports |
|---|---|---|---|
| `Bm25ParameterTuner` | `k1 × b` | 25 points | `Bm25TuningResult` |
| `Bm25VaParameterTuner` | `k1 × b` | 25 points | `Bm25VaTuningResult` — a winner at `b = 1` is BM25, i.e. verboseness bought nothing |
| `Bm25FParameterTuner` | `(k1, b)`, then field weights | 25 + Π weights | `WeightingHelped` |
| `Bm25PlusParameterTuner` | `k1 × b × delta` | 125 points | `DeltaHelped` |
| `Bm25LParameterTuner` | `k1 × b × delta` | 125 points | `DeltaHelped` |

Two properties are shared by all of them and are worth knowing before you read a result. **The
result is an oracle**: the best of N configurations is fitted and scored on the same queries, so it
is an upper bound, and the bound loosens as N grows — 125 points fit more noise than 25. **The
`delta = 0` slice of either variant tuner is a BM25 search**, so a variant's `UnflooredMetricScore`
can be read directly against a `Bm25ParameterTuner` result on the same grids. Score a winner on a
held-out set before believing its margin.

`Bm25VaParameterTuner` has a third property of its own: its `b` axis is **not** BM25's, so a winner
at `b = 1` is the search collapsing onto `Bm25Scorer` and saying the verboseness component bought
nothing. Read the winning `b`, not only the score. On the three corpora measured here the fitted
`b` was interior (0.25 and 0.5) and the score tied or beat tuned BM25 by 0.001 — a changed
operating point, not a better ranking.
