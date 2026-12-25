---
title: Classification and text analysis
nav_order: 8
description: >-
  Lexical similarity, keyword extraction and Naive Bayes classification, in the
  same dependency-free core package.
---

# Classification and text analysis

Three things you often need next to a search box, none of which is a ranking function:
near-duplicate detection, keyword extraction, and classification. All of them are in the
core package and none of them needs an index — except where a corpus makes the result
better.

- **Lexical similarity** (`LexiSharp.Similarity`) — pairwise token-set measures (Jaccard,
  Sørensen–Dice) over the library tokenizer, a `pg_trgm`-style character trigram similarity,
  and a rolling Levenshtein edit distance.
- **Keyword extraction** (`LexiSharp.Keywords`) — a corpus-backed **TF-IDF** extractor
  (demotes corpus-frequent words) and a graph-based **TextRank** extractor (weighted
  co-occurrence graph + PageRank), both deterministic and tokenizer-configurable.
- **Classification** (`LexiSharp.Classification`) — multinomial Naive Bayes with Laplace
  smoothing, or Complement Naive Bayes for imbalanced labels, behind a dedicated
  `ITextClassifier` interface, with incremental `Learn`/`Unlearn` for labelled documents that
  arrive over time. A nearest-centroid classifier reads vectors from an `IEmbeddingProvider`
  (E5, MiniLM, an HTTP endpoint — LexiSharp never runs the model), a nearest-neighbour classifier
  ranks terms with BM25 or vectors with cosine, and `FusedTextClassifier`/`BlendTextClassifier`
  combine the posteriors — two lanes, or any number with candidate and prior evidence.

## Lexical similarity and keyword extraction

Pairwise similarity for near-duplicate detection and record de-duplication — token-set
measures over the library tokenizer, `pg_trgm`-style trigrams, and Levenshtein:

```csharp
using LexiSharp.Similarity;

bool duplicate = LexicalSimilarity.Jaccard(stored, incoming) > 0.5;
double fuzzy   = LexicalSimilarity.Trigram("kubernetes cluster", "kubernetes clusters");
int edits      = LevenshteinDistance.Distance("kitten", "sitting"); // 3
```

Keyword extraction pulls the representative terms out of a text. TF-IDF becomes corpus-aware
when built over an `ITextIndex`; TextRank needs no corpus at all:

```csharp
using LexiSharp.Keywords;

IKeywordExtractor tags = new TfIdfKeywordExtractor(someIndex, StopWordTokenizer);
IKeywordExtractor graph = new TextRankKeywordExtractor(StopWordTokenizer); // co-occurrence + PageRank

foreach (var keyword in graph.Extract(document.Text, topN: 5))
    Console.WriteLine($"{keyword.Term}: {keyword.Score:F3}");
```

## Classification

```csharp
using LexiSharp.Classification;

var classifier = new NaiveBayesClassifier();
classifier.Train(trainingDocuments); // requires a non-null SearchDocument.Category

foreach (var prediction in classifier.Predict("i cannot connect to the internet"))
    Console.WriteLine($"{prediction.Category}: {prediction.Probability:P}");
```

The classifier is a `IWeightedPredictor` too (`classifier is IWeightedPredictor`): a
spell-corrected token can carry less evidence than an exact match by passing
`WeightedToken`s directly. `Predict`/`PredictBest` accept a set of `excludedCategories` to
hide hot categories at runtime without retraining (probabilities renormalize over the rest).

### Fuzzy-Pattern Tsetlin Machine

`FuzzyPatternTsetlinClassifier` is an experimental, dependency-free classifier that learns
propositional clauses with Tsetlin automata instead of gradients (the Fuzzy-Pattern Tsetlin
Machine of Hnilov, 2025). Each category has positive and negative clauses, so its vote is
signed and other categories can suppress weak matches; it reads Boolean feature presence, votes
with fuzzy clause matches,
supports `Explain` and a readable `Describe()` / `Clauses` view, and trains deterministically for
a seed:

```csharp
var tsetlin = new FuzzyPatternTsetlinClassifier();
tsetlin.Train(trainingDocuments);

string? category = tsetlin.PredictBest("cannot connect to the internet");
ClassificationExplanation? why = tsetlin.Explain("cannot connect to the internet");
Console.WriteLine(tsetlin.Describe()); // category clauses as feature AND NOT feature rules
```

Options control the clause pool (`ClausesPerClass`), epochs, vote margin (`VoteMargin`),
specificity, clause-size cap, fuzzy failure tolerance, vocabulary cap (`MaxFeatures`, selected by
chi-square association) and softmax `Temperature`. The defaults are an untuned starting point for
small corpora, not a 20 Newsgroups leaderboard entry; tune them on your data. On the full
validation holdout (`classification-tsetlin --per-class 0`) the current defaults — 128 clauses,
margin 14 and strict clauses (`MaxFuzzyFailures = 1`) — read **0.6596 ± 0.0137** accuracy over
five seeds, against Naive Bayes 0.8179, the linear classifier 0.8951 and the greedy decision
tree 0.3618. A probability average of those five seeds reads **0.7154** at five times the
training cost. Do not quote a single lucky seed or pick hyperparameters on the test split; use
the default validation split and report the seed mean, reserving `--test` for a frozen
configuration. The trained clauses and options are saved and loaded by
`ClassificationModelSerializer` (`LoadFuzzyPatternTsetlin` or the generic `Load`).
`FeedbackCandidateLimit` (default `0`, exhaustive scans) opts into a sparse feedback prototype
that updates only present features, included literals and the top frequent candidates; measured
on the earlier 32-clause fuzzy default it read 0.3498 ± 0.0368 against 0.5056 ± 0.0241, so it
stays opt-in for scale experiments. Shuffling non-target categories improved the earlier
32-clause validation from 0.4793 ± 0.0355 to 0.5056 ± 0.0241; ordering features by chi-square
score and making empty clauses vote during feedback regressed and were discarded.
`classification-collaboration` compares the lanes together on the validation holdout (weights
and gates tuned on an inner holdout): over five seeds Naive Bayes reads 0.8179, FPTM 0.6596,
their blend 0.8301, the linear classifier 0.8951, the linear+FPTM blend 0.8977 and the NB→FPTM
fallback gate 0.8198 (NB coverage 0.963). Exact McNemar per seed: Blend vs NB p =
0.0022/0.0086/0.1686/0.0022/0.0642 (3 of 5 below 0.05); BlendLin vs Linear p =
0.4583/0.7552/0.7011/0.0351/0.8388 (only one seed, mean +0.0026); Gate vs NB never below 0.2.
The linear+FPTM gain is not demonstrated and costs the FPTM training; the linear classifier
remains the practical choice, with the FPTM as a complementary/interprettable lane. A capacity
sweep beyond the default did not help: `C256/T50/LF1` read 0.6358 ± 0.0214 over three seeds
against 0.6596 ± 0.0137 for `C128/T14/LF1`; a minimum document-frequency filter was equal up to
5 and degraded at 10–20.

### Canonical Tsetlin Machine

`TsetlinMachineClassifier` is the classic pairwise Tsetlin Machine (Granmo, 2018) matching the
reference `pyTsetlinMachine` implementation, alongside the fuzzy variant above. Each category
owns `ClausesPerClass` clauses whose even indexes vote positively and odd indexes negatively; a
clause votes only when every included literal matches (the Boolean feature, or its negation).
Feedback is pairwise: each labelled example updates its own category and one random negative
category with 8-bit Tsetlin automata, Type I/Ia/Ib/II feedback and the reference bit-packed state
layout (initial state 127). Vocabulary selection, feature presence, `Explain`, `Clauses`,
`Describe`, deterministic seeding and model persistence match the FPTM surface.

```csharp
var tm = new TsetlinMachineClassifier(); // defaults: 256 clauses, T=50, specificity 32, L=8
tm.Train(trainingDocuments);

string? category = tm.PredictBest("cannot connect to the internet");
Console.WriteLine(tm.Describe());
```

On the same validation holdout and 512 chi-square features
(`classification-tsetlin --engine tm --per-class 0 --seeds 7,11,42,99,123`) the defaults read
**0.6913 ± 0.0216** over five seeds (seed 7: 0.6959), against **0.6596 ± 0.0137** for the FPTM
default and **0.6948** for `pyTsetlinMachine` on the same exported matrix — the port reached
parity with the reference. A probability-average ensemble of the five seeds reads **0.7183**
(FPTM ensemble 0.7154); the linear classifier is still higher at **0.8951**. The
`classification-tsetlin` benchmark selects the implementation with `--engine fptm` (default) or
`--engine tm`; `--test` remains locked until a configuration is frozen on validation.
All benchmark commands default to the full validation split (`--per-class 0`); `--per-class
100` is an explicit fast smoke split only and is not used for reference measurements.

### Memory versus accuracy

`classification-memory` measures the validation accuracy/memory trade-off at equal feature
counts (512, 1024, 2048, 4096) over three seeds. It tests the linear classifier with a top-k
chi-square vocabulary and with deterministic feature hashing, plus the Tsetlin Machine with its
dense automaton state and with a sparse compressed inference representation that stores only
the included literals of each clause (varint-encoded, after training). The compressed
representation reproduces the dense predictions exactly on every seed and feature count.
These rows match feature counts, **not serialized byte sizes**: at 512 features Linear is
97.8 KiB while TM is 57.2 KiB (seed-7 library format), so the curve does not say who wins at an
exact 57 KiB budget; Linear was not pruned or quantized to that size.

| Features | Linear top-k acc (size) | Linear hash acc (size) | TM acc | TM dense | TM compressed |
|---:|---:|---:|---:|---:|---:|
| 512 | 0.7670 ± 0.0024 (97.8 KiB) | 0.5889 ± 0.0024 (97.1 KiB) | 0.6779 ± 0.0157 | 5.00 MiB | 57.2 KiB |
| 1024 | **0.8197 ± 0.0010 (194.9 KiB)** | 0.7122 ± 0.0035 (193.6 KiB) | 0.6818 ± 0.0204 | 10.00 MiB | 70.4 KiB |
| 2048 | **0.8507 ± 0.0030 (388.9 KiB)** | 0.7937 ± 0.0057 (387.6 KiB) | 0.6883 ± 0.0118 | 20.00 MiB | 89.1 KiB |
| 4096 | 0.8751 ± 0.0031 (777.1 KiB) | 0.8252 ± 0.0057 (775.6 KiB) | 0.6682 ± 0.0016 | 40.00 MiB | 118.3 KiB |

The Tsetlin Machine never reaches 0.80, even at 40 MiB of dense training state or 4096
features; its serialized model is **~90× to ~346× smaller** than the dense state (about 6–7
included literals per non-empty clause; TM serialized sizes are from the library format on seed
7), but compression buys deployment memory, not accuracy.
Linear reaches 0.80 at 1024 features (~195 KiB) and 0.85 at 2048 features (~389 KiB) with top-k
selection; hashing only reaches 0.80 at 4096 features (~776 KiB) and never 0.85. For a
0.80/0.85 target this corpus therefore needs between ~0.2 MiB and ~0.4 MiB of linear-model
state; the Tsetlin model needs less memory at deployment but cannot reach those accuracies.

`TsetlinMachineClassifier` now keeps the sparse inference form in the library itself: after
training it compacts the bit-packed automaton state to the included literals of each clause
(and drops the dense array), and `ClassificationModelSerializer` writes that sparse form as
kind 10 with delta-varint literals; dense kind-9 files from earlier builds remain readable and
are compacted on load. The dense state is only needed while training.

### What the Tsetlin clauses learn

`classification-clauses` inspects the learned clauses and their activation on validation
(seed 7, default TM). Of 5,120 clauses, 5,103 are non-empty (17 empty, 0.3%); a non-empty
clause carries **6.85 literals on average** (max 16), but **83.4% of the literal references
are negated** (5,802 positive vs 29,155 negated). There are no contradictory clauses, only 31
exact duplicate clauses within a class and 167 clause signatures shared across classes; the
mean Jaccard overlap of literal sets between categories is **0.654**. On the 1,697 validation
documents, 4,904 of 5,103 non-empty clauses activate at least once (199 never activate), and a
document matches on average 175.5 clauses summed across all 20 categories.

Per category, positive votes are rare (0.78–4.99 matches per document) against many negative
votes (2.53–16.84), so every category's vote is dominated by negated literals and distinctions
come from relative vote depth. Recall ranges from 0.400 (`talk.politics.misc`) and 0.420
(`comp.graphics`) to 0.910 (`sci.crypt`) and 0.889 (`rec.sport.hockey`). Only **52.0%** of the
top-10 positive Linear features per category appear in any TM clause for that category (49.5%
as positive literals; 104/200 and 99/200). The clauses are therefore sparse and logically
readable, but far from compact discriminative rules: they overlap heavily across classes,
rely mostly on absence literals, and miss about half of Linear's strongest positive terms. The
representation overlap does not translate into behavioral redundancy: binary activation
correlations over the validation documents are mostly near zero across classes (mean r = 0.006
same polarity, 0.009 opposite; at most 0.5% of pairs have |r| >= 0.5). Within a class,
same-polarity clause pairs have mean r = 0.086 and 4.2% with |r| >= 0.5 (2.7% >= 0.8);
opposite-polarity pairs are slightly negative (mean -0.014) with only 0.2% above |r| 0.5.
Shared literals thus lead to different document behavior, not wholesale duplicate or cancelling
clauses.

### Parameter sensitivity

On the same validation holdout, seed 7, varying one TM parameter at a time from the default
(`C=256, T=50, s=32`, accuracy 0.6959):

| Clauses | Accuracy | | Margin T | Accuracy | | Specificity s | Accuracy |
|---:|---:|---|---:|---:|---|---:|---:|
| 64 | 0.6376 | | 20 | 0.6836 | | 8 | 0.6688 |
| 128 | 0.6777 | | 35 | 0.6853 | | 16 | 0.6747 |
| 256 | 0.6959 | | 50 | 0.6959 | | 32 | 0.6959 |
| 512 | 0.6995 | | 80 | 0.6788 | | 64 | 0.6594 |

The defaults sit at or near the local optimum. `C=512` looks slightly better at seed 7; over
five seeds it reads 0.7000 ± 0.0081 vs 0.6913 ± 0.0216 for the default `C=256`, but the paired
direction is mixed (better on 3 seeds, worse on 1, tied on 1), so the default stays `C=256`
until a paired test supports a change.

### Ablating negated literals

`TsetlinMachineOptions.AllowNegatedLiterals` and `MaxNegatedLiteralsPerClause` control whether
negated literals can enter a clause during learning; `classification-tsetlin
--no-negated-literals` / `--max-negated-literals K` exposes them. On validation (seeds 7, 11,
42; the same-seed default reads 0.6779, five-seed default 0.6913):

| Setting | Accuracy (3 seeds) | Clauses seed 7 | Avg literals | Negated literals |
|---|---:|---|---:|---:|
| Default | **0.6779** | 5,103 non-empty | 6.85 | 29,155 (83.4%) |
| No negated literals | 0.5724 | 5,086 non-empty | 2.44 | 0 |
| Max 1 negated/clause | 0.5441 | — | — | — |
| Max 2 negated/clause | 0.5413 | — | — | — |
| Max 4 negated/clause | 0.5669 | 5,114 non-empty | 5.80 | 17,827 (60.0%) |

Removing or capping negation collapses accuracy by **10–14 points**: negated literals are not
parasitic noise, they carry essential exclusion evidence. The hypothesis that their dominance
alone explains the TM's moderate accuracy is not supported; at the same time the policy keeps
the standard default (`AllowNegatedLiterals=true`, no cap).

### Pure Linear + TM pair

`classification-pair` measures only Linear and the TM: blend mode/weight is selected on an
inner holdout of the fit split, and the outer validation holdout is read once per seed (official
test never evaluated). Over five seeds: Linear **0.8928**, TM **0.6913**, pair **0.8954**,
oracle (one of the two is right) **0.9221**. The TM is right on 24.9–30.9% of Linear's errors
(45–55 documents per seed), but the inner-selected probability blend fixes only 5–24 of them
while breaking 2–16 Linear-correct predictions (net +2 to +8 documents, +0.0026 mean); exact
McNemar Pair vs Linear p = 0.2649/0.8238/0.2682/0.4531/0.8388, never significant. The pair's
disagreement count is 476–558 documents per seed. Complementarity exists in the oracle, but a
simple Linear+TM blend does not harvest it.

`classification-pair-meta` tests whether a richer regularized logistic meta-model can: its
features are the 20 Linear and 20 TM log-probabilities, optional raw probabilities, top-1/top-2
margins, confidence, entropy and disagreement; base predictions on the fit split are 3-fold
out-of-fold, the meta L2/raw-probability choice is selected on a stratified split of those OOF
predictions, and the outer validation is read once per seed. Over five seeds the meta reads
**0.8919** against **0.8928** for Linear alone (mean change -0.0008; seed 7: 0.8963 vs 0.8951,
McNemar p = 0.9007; seed 99: 0.8810 vs 0.8898, p = 0.1876; none significant).

The 4-way error matrix explains why. Aggregated over five seeds:

| Group | Documents | Mean Linear confidence | Mean TM confidence | Meta correct |
|---|---:|---:|---:|---:|
| Both right | 5,617 | 0.953 | 0.964 | 99.9% |
| Linear-only | 1,958 | 0.864 | 0.694 | 91.6% |
| TM-only | 249 | 0.611 | 0.873 | 48.6% |
| Both wrong | 661 | 0.582 | 0.724 | 6.6% |

The meta-model catches only 48.6% of the TM-only group where the TM is right and more confident,
while it breaks 8.4% of the Linear-only group; the two effects nearly cancel. The TM is also
overconfident in the both-wrong group (0.724 mean confidence, 6.6% meta success), so its
confidence is not a reliable gate. On seed 7 the TM fixes are concentrated in
`comp.os.ms-windows.misc` (12), `talk.religion.misc` (7) and `sci.electronics` (6), while its
breaks are concentrated in `comp.graphics` (37), `talk.politics.misc` (37) and `comp.windows.x`
(32): conditional reliability differs by category, which a global probability/logit meta-model
does not capture. The rich meta-model is another negative result: **no gain is demonstrated
with these features** against Linear. This is not a claim that no exploitability exists: the
oracle keeps a +2.7 to +3.2 pt potential, and calibration/conditional gating were tested next.

The same command now also prints the verification controls the meta-model needs. The simple
disagreement rule accuracies are **overall accuracies over all validation documents**, not
discordant-only denominators: choosing TM whenever the two models disagree reads **0.6913**
(equivalent to TM alone), choosing the higher-confidence model **0.8378**, and the higher-margin
model **0.8374**, against **0.8919** for the rich meta and **0.8928** for Linear. Per-category
deltas use the same documents and identical denominators for Linear and the meta (accumulated
in one document loop), but with 20 categories and repeated seeds they are a descriptive
hypothesis rather than a multiple-comparison-corrected result: worst are
`comp.sys.ibm.pc.hardware` -13 docs (-2.92 pt) and `comp.graphics` -7 (-1.59 pt); best are
`talk.religion.misc` +15 (+5.26 pt), `talk.politics.misc` +5 (+1.43 pt) and
`comp.os.ms-windows.misc` +4 (+0.91 pt).

OOF integrity is checked on every seed: the 9,603 fit documents partition into folds
3,207/3,202/3,194, with **zero index overlap**, **zero document-ID collisions** between train
and evaluation, **zero missing predictions**, and zero fit/validation ID overlap. Each fold
constructs fresh `LinearClassifier` and `TsetlinMachineClassifier` instances and passes only
that fold's training documents to `Train`, so each fold fits its own vocabulary
(`MinDocumentFrequency = 2` for Linear, chi-square selection for TM) and any optional IDF or
numeric standardization inside `Train`; with the frozen Linear defaults `IdfWeighting` and
`StandardizeNumericFeatures` are off, so no IDF or scaler is learned. None of these artifacts
ever sees the held-out fold or the outer validation documents.
Serialization replay is also exact on all 1,697 outer-validation documents on every seed: after
`Save` then `Load`, Linear and Tsetlin Machine predictions and probabilities have **zero
mismatches** (serialized sizes: Linear 9,366,023 B, TM 58–59 KB). `classification-pair-meta`
returns a non-zero exit code if any audit fails.

The disagreement gate (`classification-disagreement-gate`) is trained only on OOF
disagreements between Linear and TM, with a binary L2-regularized logistic model over calibrated
confidences, margins, entropies, interaction terms and predicted-class indicators (selected on
OOF CV among margin-only, margins+Linear class and margins+both classes); temperatures,
hyperparameters and threshold are fitted on OOF only, and the outer validation is read once per
seed. On outer validation the discordant counts and potential are:

| Seed | b: Linear-only | c: TM-only | both wrong | discordant | Oracle gain = +c | always-TM net = c-b |
|---:|---:|---:|---:|---:|---:|---:|
| 7 | 393 | 55 | 80 | 528 | +55 | -338 |
| 11 | 420 | 46 | 90 | 556 | +46 | -374 |
| 42 | 435 | 45 | 78 | 558 | +45 | -390 |
| 99 | 350 | 52 | 74 | 476 | +52 | -298 |
| 123 | 360 | 51 | 80 | 491 | +51 | -309 |

So the realistic oracle gain over Linear is only +45 to +55 documents (~+2.7 to +3.2 pt), and
always choosing TM on disagreements loses ~300–390 documents. The OOF-selected gate (always
`BothClasses`, L2 = 0.01, threshold 0.30–0.45) has OOF CV precision 0.496–0.567 at 6–11%
coverage, but on outer validation its precision falls to **0.319–0.456** (below the 50%
reference) at 7.8–13.8% coverage. Per seed outer corrections/regressions are 29/32, 15/20,
26/19, 16/12, 15/19; net gains are -3, -5, +7, +4, -4 documents. Mean gate accuracy is
**0.8926 ± 0.0052** vs Linear **0.8928 ± 0.0031** (mean gain -0.00014, t-based 95% interval
[-0.0041, +0.0038]; McNemar p = 0.7982/0.4996/0.3713/0.5716/0.6076, 0/5 significant). Under the
pre-written stopping rule (mean gain >= +0.003 with a 95% grouped-bootstrap interval above
zero), the gate **fails: stop and keep Linear alone** for this pair. OOF temperatures show the
TM is strongly overconfident (T ≈ 3.6–3.9) and Linear already close to calibrated (T ≈ 1.07);
calibration of features does not rescue outer transfer. The bootstrap resamples document
indices, keeping the five seed predictions for the same document together, and checks that the
mask-derived mean gain equals the seed-mean gain on exactly the same documents. Because this
validation split has now guided several decisions (rich meta, gate features, stop), it is a
**development set**; the official test remains reserved for a single evaluation of a frozen
configuration. The documented conclusion is narrower than "TM cannot complement Linear":
with this representation, training procedure and gate, the selection signal did not
generalize; the gate track is closed and Linear remains the reference.

Three results are kept separate: (1) **Linear vs TM** — Linear is clearly stronger
(0.8928 vs 0.6913 validation, ~9.4 MB vs ~58 KB serialized); (2) **sparse TM compression** —
a successful technical contribution (dense 5–40 MiB to 57–118 KiB sparse, exact predictions
verified); (3) **Linear + TM gate** — no demonstrated gain and insufficient generalization
(oracle +2.7 to +3.2 pt, measured gate ~0). The 9.4 MB / 58 KB serialized ratio alone does not
prove TM is the best small-budget compromise: Linear was not pruned or quantized to ~58 KB.
The memory/accuracy curve is the controlled comparison: Linear top-k at 512 features is
97.8 KiB for 0.7670 ± 0.0024, while TM at 512 features is ~57 KiB for 0.6779 ± 0.0157; the
ratio shows compression, not a small-budget accuracy win.

The fast `--per-class 100` split (1,700 fit / 300 validation, 15 documents per category)
disagrees sharply with the full split and is not used for conclusions: over seeds 7 and 11
the gate gain is -0.0483 = **-29 net documents over 600** (-14 and -15 per seed). The pair
audit confirms this is not a pairing bug: mask net equals declared `corrections - regressions`
(-14/-15), and the target is computed on the same documents. The observed divergence is consistent with a combination
of estimation variance from the much smaller fit split and a distribution shift between OOF
and outer disagreement features; the fast split alone does not prove which factor dominates.
Base models are much weaker (Linear 0.8050, TM 0.5567 vs 0.8928/0.6913 on full), discordant
docs are 46.5% of outer validation (vs 31.1% full), and the gate threshold fitted on OOF CV
selects only 8–10% of OOF discordants but 34–43% of outer discordants, with precision
0.16–0.17. On the full split the OOF/outer coverage shift is small (6–11% to
7.8–13.8%) and the gate result is the near-zero reported above.

A stacking experiment (`classification-stacking`) combines Naive Bayes, Linear and the TM with
a multinomial logistic meta-model over their probabilities. Base predictions on the fit split
are produced out-of-fold (3 folds), meta hyperparameters (raw vs log probabilities, L2) are
chosen by 3-fold cross-validation on those out-of-fold predictions, and the outer validation
holdout is read once per seed; the test split is never evaluated. Over five seeds the stacker reads
**0.9038 ± 0.0027** against **0.8951** for Linear alone (mean gain +0.0088, better on 5/5
seeds); exact McNemar per seed gives p = 0.3425/0.0183/0.0869/0.0119/0.1550 (2 of 5 below
0.05, 190 wins vs 116 losses). The oracle where any of the three base models is right is
0.9482, so the gain is real but modest and not yet uniformly significant at the 0.05 level;
the meta-model chose raw probabilities with L2 in 0.01–0.1. Linear remains the simple default.

Adding a static word-embedding lane to that stacker did not help on the same validation
holdout. With `--embedding-model` pointing at Model2Vec `potion-base-8M` (256 dimensions, mean
of static token vectors), the centroid trained on those vectors reads **0.6847** alone (below
TM 0.6913 and far below Linear 0.8951). With it as a fourth lane the stacker reads
**0.9028 ± 0.0016** against 0.9038 ± 0.0027 without it — mean change -0.0011 — with McNemar
p = 0.3203/0.0396/0.1619/0.0925/0.1619. The oracle over all four models rises from 0.9482 to
0.9610, so static embeddings carry some complementary signal, but this simple meta-model does
not convert it into accuracy; averaging word vectors still loses the exact-term evidence that
Linear already uses.

### Declining to answer

`Predict` always returns a distribution — the model has a prior whether or not it has seen the
input. Text that shares no token with the training vocabulary is therefore still classified, and
the number it comes back with is not a probability of anything.

Under Laplace smoothing an unseen token contributes `log(alpha / (N_c + alpha*V))` to class `c`,
where `N_c` is that class's token count and `V` the shared vocabulary. The class with **less**
training text has the smaller denominator and so gains the most evidence: a paragraph of words the
model has never seen reads as evidence for whichever class was trained on the least, and the
confidence *rises* with the amount of text the model cannot interpret. On a 7-document/3-document
split, French prose sharing no token returns the minority class at `0.97`, and nonsense at `0.88`.

The case with no tokens at all — an empty string, whitespace — is different and quieter. The
likelihood contributes nothing, so the answer is exactly the class prior: `0.70` on that split.
Correct arithmetic, and still not an answer to "what is this text".

```csharp
var strict = new NaiveBayesClassifier(
    options: new NaiveBayesOptions { AbstainWithoutVocabularyOverlap = true });

var results = strict.Predict(frenchProse);   // empty — no shared token to answer from
var best   = strict.PredictBest(frenchProse); // null
```

The option is off by default, so no existing caller's numbers move. It declines to report the
scores above rather than correcting them; `SkipOutOfVocabularyTokens` is the separate knob that
stops unseen tokens contributing evidence in the first place, and it does not abstain either —
an input with nothing left to contribute still falls through to the prior.

To decide *without* paying for a prediction, or to fall back to something other than nothing:

```csharp
if (classifier.HasAnyVocabularyOverlap(input))
    return classifier.PredictBest(input) is { } category ? category : fallback;
return fallback;   // unseen text: say so, do not guess from the prior
```

`HasAnyVocabularyOverlap` tokenizes with the model's own tokenizer, so it agrees with `Predict`,
and a text that tokenizes to nothing reports no overlap — which is the intent. Reinforced terms
count as vocabulary even though the corpus never carried them: `Reinforce` writes to a ledger and
a term the corpus never saw still contributes evidence there at full weight, so abstaining on such
an input would discard feedback the user gave explicitly. An untrained model reports no overlap for
anything, since it has no vocabulary.

### Incremental learning

`NaiveBayesClassifier` is also an `IIncrementalTextClassifier` (`classifier is
IIncrementalTextClassifier`), for labelled documents that arrive over time:

```csharp
// Adding one document. A model built this way is indistinguishable from one handed the whole
// corpus: same vocabulary, same per-class term counts, same document frequencies, same priors.
classifier.Learn(new SearchDocument("9", "package never arrived", Category: "Shipping"));

// Retracting one. Exactly undoes a Learn of the same document, and retires the category once its
// last document is gone — so a model can be built up and taken back down without ever retraining.
classifier.Unlearn(document);
```

Parity with `Train` is the contract, and it is tested under all twelve `NaiveBayesOptions`
combinations rather than only the defaults, because parity that holds only on the defaults is not
parity. Learning the same document twice weighs twice as much, matching two copies in the corpus.

`Unlearn` is arithmetic, not bookkeeping: it removes one document from the category and subtracts
that text's contribution, and it does not check that the text was ever learned. Tracking which
documents went in would cost memory proportional to the corpus, where the model itself is
proportional to the vocabulary. So unlearning something never seen is well-defined rather than an
error — the class loses a document of prior and nothing else, because there is nothing else to
subtract. Callers who mean "retract exactly what I added" should track it themselves; callers who
mean "this category has one document fewer" can just call it.

`Train` must not overlap any `Predict`; concurrent `Predict` calls are safe. `Learn` and `Unlearn`
are mutations and are not safe alongside either.

### What incremental learning costs

Measured on 12 logical processors, 10 000 documents of 30 tokens each over 5 categories, medians
of 7 rounds.

| Operation | Cost |
|---|---|
| `Train` 10 000 documents from cold | 67.9 ms |
| `Learn` the same 10 000 onto a warm model, 1st pass | 49.6 ms (0.730x) |
| `Learn` the same 10 000 onto a warm model, 2nd pass | 48.5 ms (0.713x) |
| one `Learn` | 0.90 µs |

The incremental pass is *cheaper* than the batch it replaces, which is the point: `Learn` does not
build a vocabulary set alongside the counts the way `Train` does, it derives the vocabulary size
from the counts already there. One `Learn` is ~75 000x cheaper than one retrain on this corpus,
which is the entire argument for having it.
## What the incremental and reinforced members cost

Measured on 12 logical processors, 10 000 documents of 30 tokens each over 5 categories, medians of
7 rounds.

| Operation | Cost |
|---|---|
| `Train` 10 000 documents from cold | 67.9 ms |
| `Learn` the same 10 000 onto a warm model, 1st pass | 49.6 ms (0.730x) |
| `Learn` the same 10 000 onto a warm model, 2nd pass | 48.5 ms (0.713x) |
| one `Learn` | 0.90 µs |

The incremental pass is *cheaper* than the batch it replaces, which is the point: `Learn` does not
build a vocabulary set alongside the counts the way `Train` does, it derives the vocabulary size
from the counts already there. One `Learn` is ~75 000x cheaper than one retrain on this corpus,
which is the entire argument for having it.

Concurrency, 2 s windows with 8 readers and 2 writers (one on the reinforcement ledger, one calling
`Learn`/`Unlearn`):

| | Reads | Failures |
|---|---|---|
| unwrapped, run 1 | 5 188 591 | 8 (0.00 %) |
| unwrapped, run 2 | 6 826 690 | 6 659 (0.10 %) |
| unwrapped, run 3 | 6 657 330 | 667 (0.01 %) |
| wrapped, 3 runs | ~2.6 M | 0 |

The bare failure counts are erratic because a race only sometimes lands, and they will not
reproduce on other hardware; the qualitative result will. Read-path cost of the lock came out at
0.986x / 1.051x / 1.057x / 0.975x / 1.043x across five runs — straddling 1.0, so the uncontended
read lock is not measurably expensive here, though it is not free either. Those figures predate the
async-capable gate that replaced `ReaderWriterLockSlim`; the new gate has not been re-measured, so
read them as an order of magnitude.

### Prediction and mutation at the same time

The models keep their single-writer contract; the synchronization is opt-in, so a single-threaded
caller pays nothing. Wrap the model once, at the point where requests and feedback can overlap, and
send every call through the wrapper:

```csharp
using var safe = new SynchronizedTextClassifier(classifier);

// Request threads:
var best = safe.PredictBest(text);

// Feedback threads:
safe.Learn(new SearchDocument("9", "package never arrived", Category: "Shipping"));
safe.Reinforce(text, category);

// The async surface is covered by the same lock:
var asyncBest = await safe.PredictAsync(text);
await safe.LearnAsync(new SearchDocument("10", "refund requested", Category: "Billing"));
```

The wrapper takes a read lock for `Predict`/`PredictBest`/`PredictAsync`, so readers overlap, and a
write lock for `Train`/`Learn`/`Unlearn`/`Reinforce`/… and their async counterparts. A writer waits
for the predictions already in flight and blocks new ones for the duration of the write. The async
members are available when the wrapped model implements `IAsyncTextClassifier` (the centroid and
nearest-neighbour classifiers do); a synchronous model throws `NotSupportedException` naming the
type instead of silently blocking. `SupportsIncrementalAsync` separately reports whether
`LearnAsync`/`UnlearnAsync` exist, and an async call cancelled while it waits for the lock leaves
the queue instead of waiting behind a long writer.

If a retrain is frequent enough that waiting is a problem, build a fresh model off-lock and publish
it atomically instead:

```csharp
var reference = new AtomicClassifierReference(trained);

// Request thread — capture once per prediction:
var model = reference.Current;
var best = model.PredictBest(text);

// Retrain thread — build first, then swap:
var next = new NaiveBayesClassifier();
next.Train(newCorpus);
var displaced = reference.Swap(next); // do not mutate or dispose it: a reader may still hold it
```

Do not clone the model for every `Learn`: one `Learn` is under a microsecond, while copying the
corpus or the vocabulary is orders of magnitude larger. The snapshot path is for retraining, which
already builds a new model, and it assumes a single writer owns the swaps.

Two things stay outside the wrapper: `ClassificationModelSerializer.Save`, which needs a quiescent
or snapshot model, and the generic models (`LinearClassifier<TItem>`, `CentroidClassifier<TItem>`,
the question trees), which do not implement `ITextClassifier`. Calling those directly on the
wrapped instance bypasses the lock; use a snapshot, or the same external synchronization. Wrap the
model once: two wrappers around the same instance have two independent locks, and wrapping a blend
while also wrapping its lanes nests locks rather than ordering them. The gate is not reentrant — a
callback that calls back into the same wrapper can deadlock — and the synchronous members block a
thread, so do not mix blocking `Predict` calls on a capped thread pool with an async writer that
awaits I/O; use the async surface end-to-end there.

## Centroids over embeddings

Naive Bayes classifies on terms. A **centroid classifier** classifies on vectors: one mean per
category, ranked by cosine similarity, with a softmax over the cosines as the posterior. It shares
no token with the input, so it can recognise a paraphrase the lexical model never saw — and it is
weaker on rare identifiers and exact spellings, which is why the two are available together.

The text wrapper takes an `IEmbeddingProvider`; LexiSharp does not run the model. With the
`LexiSharp.Onnx` package, an E5 export is the intended path:

```csharp
using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Onnx;

int unknown = new SentencePieceOnnxTokenizer("e5/sentencepiece.bpe.model").UnknownId;

var tokenizer = new SentencePieceOnnxTokenizer("e5/sentencepiece.bpe.model", new()
{
    IdMap = id => id == unknown ? 3 : id + 1, // the Xenova E5 export's own mapping
    PrefixId = 0,
    SuffixId = 2,
});

using var e5 = new OnnxTextEncoder(new OnnxTextEncoderOptions
{
    ModelPath = "e5/model.onnx",
    Tokenizer = tokenizer,
    Pooling = OnnxPooling.Mean,
    Normalize = true,
    QueryPrefix = "query: ",
    PassagePrefix = "passage: ",
});

var classifier = new CentroidClassifier(e5);
classifier.Train(trainingDocuments);          // requires a non-null SearchDocument.Category
var category = classifier.PredictBest("the package never arrived");
```

Centroid classification is **symmetric** — the labelled examples and the text being classified
play the same role — so the default is `EmbeddingUse.Query` on both sides; E5's model card
recommends its query prefix for symmetric tasks. Set `CentroidClassifierOptions.TrainingUse` and
`PredictionUse` to `Passage` when your model expects its passage convention on the examples
instead. Train and predict on the same side: mixing the two embeds the centroids and the input in
different spaces.

The generic `CentroidClassifier<TItem>` takes a vector and a label from the caller, so the same
model classifies a window title, a time bucket or an image descriptor:

```csharp
var generic = new CentroidClassifier<Observation>(
    observation => observation.Vector,
    observation => observation.Category);
```

### Blending it with Naive Bayes

`FusedTextClassifier` trains both models and blends their posteriors:
`(1 - w) · P(lexical) + w · P(centroid)`. `w` is the centroid model's weight and must be tuned on
a validation split; the class blends probabilities, it does not calibrate them.

```csharp
var fused = new FusedTextClassifier(
    new NaiveBayesClassifier(),
    new CentroidClassifier(e5),
    secondWeight: 0.95); // measured on short 20 Newsgroups subjects; tune on your validation split

fused.Train(trainingDocuments);
var category = fused.PredictBest("the package never arrived");
```

The two models need not know the same categories: a category only one of them holds enters the
blend with a zero contribution from the other, and the result is renormalized. Ties are ordered by
category name, so the output is deterministic.

### More than two lanes, and evidence that was never trained

`BlendTextClassifier` takes any number of trained lanes and two optional kinds of evidence:

```csharp
var blend = new BlendTextClassifier(
    new[]
    {
        new TextClassifierLane(nb, 0.8),
        new TextClassifierLane(centroid, 0.2),
    },
    candidates: new[] { new CandidateLane(new JiraKeySource(), 1.0) },
    priors: new[] { new PriorLane(new RecentSubjectSource(), 0.5) });

blend.Train(trainingDocuments);
var category = blend.PredictBest("see PROJ-42, like the ticket next door");
```

A candidate source (`ICandidateTextSource`) may introduce a category no model learned: the text
names `PROJ-42`, so `PROJ-42` enters the blend with its own normalized mass and can win. A prior
source (`ITextPriorSource`) can only shift a category a trained lane already produced; its score
is a **log** multiplier, so two sources compose by adding their bonuses. A prior does not apply to
a category a candidate source injected. The rules are deliberate: evidence
introduces, a prior reweights. Weights are tuned on validation like any other blend weight, and a
probability average is still not a calibration. The Jira regex, the neighbour subjects and the
recency term are the caller's domain and stay outside `LexiSharp.Classification`.

`BlendTextClassifier` is itself an `IIncrementalTextClassifier`: `Learn` and `Unlearn` reach every
lane. The lanes are checked before the first mutation, so a blend that contains a non-incremental
model refuses the call instead of leaving half of its lanes updated. A document that belongs to a
request, not to the configured sources, uses the `BlendContext` overload:

```csharp
var context = new BlendContext
{
    Candidates = new[] { new TextEvidence("PROJ-42", 2.0) },
    Priors = new[] { new TextEvidence("Support", Math.Log(1.5)) },
};

var category = blend.PredictBestWithContext("see PROJ-42", context);
```

The context is read once and never stored, so two calls cannot leak evidence into each other and a
caller does not rebuild the whole blend for every query. Its candidates introduce categories the
same way a configured source does; its priors only shift categories a trained lane produced.

Candidate scores are normalized within each source or context, so the **absolute** amount of
evidence is discarded. Two neighbours that agree do not weigh more than one unless the caller folds
the agreement into `CandidateWeight` — for example by scaling it by the sum of the evidence. A fixed
weight is right when every positive candidate means the same thing; a sum-scaled weight is right
when five agreeing neighbours should outvote one. The choice is a validation decision, and a wrong
one can cost several points.

### Position priors from observed texts

`LeadingTokenPrior` and `TrailingTokenPrior` are two built-in `ITextPriorSource` implementations.
They count which categories the first (or last) tokens of a text were assigned to in past
observations and return `log P(category | tokens at that end)` with Dirichlet smoothing:

```csharp
var leading = new LeadingTokenPrior(new[]
{
    new ObservedText("shipping label not printed", "Support"),
    new ObservedText("shipping label missing", "Support"),
    new ObservedText("invoice total is wrong", "Billing"),
});

var blend = new BlendTextClassifier(
    [new TextClassifierLane(model, 1)],
    priors: [new PriorLane(leading, 0.5)]); // tune 0.5 on a validation split

blend.Train(trainingDocuments);
```

`ObservedText` carries only a text and the category it received. The two sources are immutable and
safe for concurrent prediction; `LeadingTokenPrior.Empty` and `TrailingTokenPrior.Empty` are
neutral. Because prior bonuses add in log space, using both ends is two lanes, not a special mode:

```csharp
priors: [new PriorLane(leading, 0.5), new PriorLane(trailing, 0.5)]
```

`PriorWeightTuner` fits those weights instead of leaving them to guesswork. It takes an already
trained classifier, the sources, and validation texts with their actual categories; it searches a
grid that includes zero, so a source that does not help is dropped. Pass a fitted
`TemperatureCalibrator` to tune the weights **after** calibration, on a different validation slice
from the one used for the temperature:

```csharp
var weights = PriorWeightTuner.Fit(
    calibrated,
    [leading, trailing],
    validation.Select(item => new PriorValidationSample(item.Text, item.Category)),
    temperature);

var blend = new BlendTextClassifier(
    [new TextClassifierLane(calibrated, 1)],
    priors: weights.Weights.Select((weight, i) =>
        new PriorLane(i == 0 ? leading : trailing, weight)).ToArray());
```

The token count and the smoothing are constructor options (`tokenCount: 3`, `alpha: 1.0` by
default). A token never seen with a category contributes only the smoothing term, so an unknown
text is neutral rather than abrupt.

**What the measurement actually showed.** On ChaosNLI (1,514 SNLI and 1,599 MNLI examples, each
re-judged by 100 people), scoring against the human *distribution* rather than the majority label,
the priors gave small but consistent gains on top of a dense E5 baseline (SNLI cross-entropy
`1.0266 → 1.0132`, JSD `0.3443 → 0.3317`) and on top of a DeBERTa cross-encoder (SNLI cross-entropy
`1.1805 → 1.1248`, JSD `0.2474 → 0.2389`). The decisive control was a single temperature fitted on
the same validation slice: it reduced cross-entropy from `1.1805` to `0.7920` on SNLI and from
`1.7826` to `0.9862` on MNLI, **far more than either position prior**.

So: calibrate first, then tune the prior. `CalibratedClassifier` and `TemperatureCalibrator` are
the first thing to try when a model's probabilities disagree with human judgments. The residual
gain is real, though smaller: applying a leading or trailing prior **after** the temperature moved
SNLI cross-entropy `0.7920 → 0.7614` and KL `0.2366 → 0.2061`, and MNLI cross-entropy
`0.9862 → 0.9553` and KL `0.2474 → 0.2165`. Inverting the prior degraded both corpora sharply, so
the direction is doing work. The original motivation — modelling human cognitive biases — is a
metaphor here: the module reads tokens at one end of the text, and it says nothing about why an
annotator chose a label.

#### Where this sits in the literature

These references support the **shape** of the design above. None of them describes
`LeadingTokenPrior` itself, and none reports the residual-gain figures measured here.

- **Predicting the human distribution instead of the majority label.** ChaosNLI re-annotates
  4,645 NLI examples 100 times each and publishes `label_dist`
  ([Nie, Zhou & Bansal, EMNLP 2020](https://arxiv.org/abs/2010.03532)). Distributed NLI makes that
  target explicit as a task and measures models with JSD and `KL(human ‖ model)`
  ([Zhou, Nie & Bansal, Findings of ACL 2022](https://aclanthology.org/2022.findings-acl.79/)).
- **Calibration as the first fix.** Temperature scaling is the one-parameter post-hoc method that
  reliably fixes overconfident softmax probabilities without changing the ranking
  ([Guo et al., ICML 2017](https://arxiv.org/abs/1706.04599)). Distributed NLI independently lists
  *re-calibration*, deep ensembles and MC dropout as the methods that improve distribution
  estimation over a vanilla BERT baseline — which is why the residual gain above is reported only
  **after** calibration.
- **Disagreement is structure, not noise.** CrowdTruth's seven myths of human annotation
  ([Aroyo & Welty, 2015](https://ojs.aaai.org/index.php/aimagazine/article/view/2564)), *Looking
  Beyond the Majority Vote* ([Davani et al., TACL 2022](https://aclanthology.org/2022.tacl-1.6/)),
  and the *Disagreement Deconvolution* ([Gordon et al., CHI 2021](https://dl.acm.org/doi/abs/10.1145/3411764.3445423)).
  The field's survey and dataset catalogue are
  [Uma et al., JAIR 2021](https://www.jair.org/index.php/jair/article/view/12752),
  [Plank, EMNLP 2022](https://arxiv.org/abs/2211.02570) and
  [awesome-human-label-variation](https://github.com/mainlp/awesome-human-label-variation).
- **Effects of position in textual judgment.** Primacy and recency effects are documented for
  label choice in prompted models ([Wang et al., EMNLP 2023](https://aclanthology.org/2023.emnlp-main.8/))
  and for where relevant information sits in a context (Liu et al., *Lost in the Middle*, TACL
  2023). Our module is not a replication of those results: it reads the first or last tokens of a
  training text as a cheap categorical cue, not the order of options in a prompt.
- **What is not documented here.** A named `log P(category | tokens at one end)` prior source,
  tuned by log-loss after a temperature, and the specific SNLI/MNLI gains quoted above. Those are
  an engineering composition of the pieces cited above plus local measurements; treat them as
  evidence about this baseline and these corpora, not as a published result. The original
  cognitive-bias framing was an exploration aid, not a claim supported by this literature.

### What the centroids cost and how they read

Training is one pass over the vectors plus the mean and the centroid norms; prediction is one
dot product per category against those cached norms — no term lookup, no vocabulary. The model
holds `categories × dimension` floats, so an E5-small model over 20 categories is about 31 KB.

Measured on the **subject-only** split of 20 Newsgroups (6,577 train / 3,761 test after the same
deduplication the lexical lane uses), with `multilingual-e5-small` from Xenova's ONNX export in
its int8 form (384 dimensions, 64 tokens, query prefix on both sides), temperature `0.1`, and the
blend weight selected on 987 held-out training documents:

| Method | Accuracy | Macro-F1 |
|---|---:|---:|
| Naive Bayes | 0.5624 | 0.5293 |
| Centroid (E5) | 0.5621 | 0.5413 |
| Fusion (`w = 0.95`) | **0.6240** | **0.5942** |

The lexical baseline reproduces the subject-only figure published for the lexical lane, so the
split is the same one. The interesting part is where the weight lands: `0.95` means the centroid
makes the decision and Naive Bayes breaks its near-ties. The blend is not a 50/50 average — at
`w = 0.75` it reads 0.5807 / 0.5481, at `w = 0.50` 0.5674 / 0.5337 — because the centroid's
softmax at temperature `0.1` is sharp, and a small lexical term is enough to move a
close second place without letting the lexical model's own errors dominate. Reproduce with:

```bash
dotnet run --project bench/LexiSharp.Eval -c Release -- classification-centroid \
  --data /path/to/data --model /path/to/e5-export --text subject --max-seq 64
```

The model is external: the command reads `onnx/model.onnx` (or `model.onnx`) and
`sentencepiece.bpe.model` under `--model`. This is one corpus, one split, one seed and one
temperature; `--text full` runs the long-message configuration, where the lexical model is at its
strongest and the blend's gain is not claimed here.

### Learning a centroid one document at a time

`CentroidClassifier` is an `IIncrementalTextClassifier`. `Learn(document)` adds the document's
vector, its document count and its contribution to the corpus mean; `Unlearn(document)` removes
them and retires a category that loses its last document. The arithmetic is exact with a
deterministic provider, and learning a corpus one document at a time is indistinguishable from
`Train` on the whole corpus — the same parity contract `NaiveBayesClassifier` has. The model is
persisted, sums and global mean included, through `ClassificationModelSerializer`; the embedding
provider is not stored, exactly as the tokenizer is not, so load it with the same provider.

An empty vector means "no embedding": `Train`, `Learn` and `Unlearn` skip that item, and
`Predict` returns nothing for it. It is not a zero vector, so a provider can decline a text without
a sentinel value or a dimension trick.

`CenterOnGlobalMean` subtracts the corpus mean from every centroid and from the query before the
cosine. It can change the ranking when a large shared direction dominates the raw cosine, and it
changes the cosine scale, so the temperature and a fused model's weight have to be tuned again.
It is **off by default and its effect is not measured here**; run `classification-centroid --center`
with your export before turning it on.

What this still does not do: there are no class priors (a frequent category is not favoured), and
there is no calibration between the two models. The temperature changes confidence, never the
cosine ranking.
## Nearest neighbours: BM25 or cosine

`NearestNeighborClassifier` is the non-parametric option: it stores the labelled documents and
lets the closest ones vote. The lexical constructor ranks with the same Okapi BM25 formula as the
search engine; the dense constructor stores one vector per document and ranks by cosine.

```csharp
var lexical = new NearestNeighborClassifier(options: new NearestNeighborOptions
{
    K = 5,
    Vote = NeighborVote.Score,
    Bm25 = Bm25Parameters.Balanced,
});
lexical.Train(documents);

var dense = new NearestNeighborClassifier(e5, new NearestNeighborOptions
{
    K = 10,
    Vote = NeighborVote.Temperature,
    Temperature = 0.1,
});
dense.Train(documents);
```

`Vote` decides what a neighbour contributes: `Score` uses its non-negative similarity, `Rank`
uses `1 / (rank + 1)` and ignores the scale, and `Temperature` applies a softmax to cosine
similarities. The chosen neighbours are aggregated by category into a normalized distribution;
excluded categories are filtered **before** the top-k cut, so an excluded neighbour does not
consume a place. Ties are ordinal. `Learn` adds one document and `Unlearn` removes it by
`SearchDocument.Id`; duplicate ids are rejected, and unlearning an id the model does not hold is a
no-op.

On the dense path an empty vector means "no embedding": training and `Learn` skip the document and
`Predict` returns nothing. On the lexical path an empty text is simply a document with no terms.
The lexical path carries a postings index: a selective query scores only the documents that contain
its terms, while a query whose terms sit in most of the corpus falls back to a scan of the sorted
per-document term frequencies. Both compute the same BM25 score, so the hybrid changes cost, not
ranking. The dense path is an exact O(N × dim) scan and the dense store holds N × dim floats.
Neither path uses an ANN, and this model has no persistence in v1; the centroid remains the
O(categories × dim) alternative. On the
subject-only 20 Newsgroups split, BM25 KNN selected `K = 3` on a 15 % validation slice and read
**0.5073 / 0.4890** on test, against Naive Bayes's **0.5624 / 0.5293**; McNemar says Naive Bayes
is better (**p = 1.29e-12**, 318 documents KNN fixes against 525 it breaks). The run is pinned in
`reference/classification-20news-subject-knn.json`, so the loss is reproducible rather than
hidden. The dense path needs an E5 export and is not measured here.

## Measuring what a model relies on

A coefficient list says what a model **is**. `PermutationImportance` says what it **uses**: it
moves one term's presence to another set of documents — keeping the document frequency — and
measures how far the score falls. That works on every classifier here, including the ones with no
per-term weight at all (a forest, a blend). On a dense model the term is measured through the
embedding, so the number describes the pair rather than the vector space.

```csharp
using LexiSharp.Classification;

var report = PermutationImportance.Compute(
    classifier,                       // already trained
    labelledCorpus,
    new PermutationImportanceOptions
    {
        Tokenizer = tokenizer,        // the one the model was trained with
        MaxTerms = 20,                // automatic selection: most frequent first
        Repeats = 5,                  // permutations per term
        Metric = PermutationMetric.Accuracy,
    });

foreach (var term in report.Terms.Take(5))
    Console.WriteLine($"{term.Term}: {term.Importance:0.###} (df {term.DocumentFrequency})");
```

It is a permutation, not a deletion: deleting a term also changes the corpus's vocabulary and
length statistics, and the drop would then mix importance with corpus size. A permuted document is
rebuilt from its token stream with the term removed or appended, so the model sees exactly the
intended tokens — punctuation is not preserved, and a tokenizer whose normalization is not
idempotent is measured together with the model.

Four things to read carefully:

- **A term carried by every document (or by none) cannot be permuted.** Its importance is exactly
  `0`, which means *this pass could not test it*, not *the model ignores it*. The automatic
  selection skips those terms; an explicit `Terms` list reports them.
- **The tokenizer is the caller's.** A model does not expose its tokenizer, so a pass run with a
  different one measures a different model.
- **Cost** is `terms × repeats` full prediction passes over the corpus, plus one baseline. Only the
  documents whose presence actually changed are rebuilt and re-predicted.
- **No interval.** The mean over repeats is a point estimate; repeats are not independent draws
  from a sampling distribution. Use it to rank terms, not to claim a significance.

## Cross-validation

`CrossValidator` is the k-fold loop the evaluation harness runs, available to a caller: a fresh
model per fold, trained on the fold's training set and scored on the held-out one.

```csharp
var report = CrossValidator.Evaluate(
    () => new NaiveBayesClassifier(),   // called once per fold; must return an untrained model
    labelledCorpus,
    new CrossValidationOptions { Folds = 5, Stratified = true, Seed = 7 });

Console.WriteLine($"{report.MeanAccuracy:P1} ± {report.AccuracyStandardDeviation:P1}");
```

The split is deterministic for a seed and stratified by default: each category is dealt across the
folds one item at a time, so every fold keeps the corpus proportions and a rare category does not
land entirely in one test set. `Split` is public on its own when you want the folds without the
scoring.

Two limits, both structural:

- **The standard deviation is not a confidence interval.** The folds share training documents, so
  their errors are correlated and the spread understates the uncertainty of the mean. A paired
  comparison of two models belongs on the same folds — `SignificanceTests` already ships McNemar
  and a paired bootstrap for that.
- **A category missing from a fold's training set cannot be predicted there.** Those rows are
  scored as errors, not dropped: that is what a held-out fold actually did. Stratification keeps it
  rare, and it is the reason a rare category in a small corpus can only be measured honestly on
  several folds' worth of data.

## Selecting terms before training

`FeatureSelector` keeps the terms worth training on, ranked by chi-square association with a
category, and filters a corpus — and later, prediction texts — down to them. It is
model-agnostic, so it serves the classifiers that have no vocabulary control of their own, and
it produces a smaller model either way:

```csharp
using LexiSharp.Classification;

FeatureSelection selection = FeatureSelector.Select(
    trainCorpus,
    new FeatureSelectionOptions { MaxTerms = 5000 });

var model = new NaiveBayesClassifier();
model.Train(FeatureSelector.FilterDocuments(selection, trainCorpus));

string prediction = model.PredictBest(FeatureSelector.FilterText(selection, rawText))!;
```

A term's score is the maximum over categories of the chi-square statistic of its
document-presence table, so it earns its place by concentrating in *some* category rather than by
being frequent; ties break by ordinal term order. `MinDocumentFrequency` excludes hapax terms
before scoring. Filtering rebuilds a text from its surviving tokens joined by spaces, so
punctuation is not preserved, and the tokenizer matters: pass the same one to `Select`, to
`FilterDocuments` and to `FilterText`, because a selection is a vocabulary in one term space.

Measured on a 5,000-training / 2,000-test split of 20 Newsgroups (subject and body, default
tokenizer), keeping the top 5,000 of 74,646 terms moved Naive Bayes from 0.680 to 0.735 accuracy
(McNemar χ² = 39.1) and the linear classifier from 0.748 to 0.766 (χ² = 4.4) — the same direction
for both models, from a vocabulary fifteen times smaller. Two alternatives measured worse and are
not shipped: mutual information matched chi-square on Naive Bayes (0.734) but moved the linear
model backwards (0.731), and pruning by document frequency reached only 0.722 / 0.704. The 5,000
is that split's answer, not a constant: choose the count by cross-validation on your corpus, and
compute the selection on the training corpus only — selecting on documents you later score leaks
their labels into the vocabulary.

## Question trees: classification and corpus division

`NaiveBayesClassifier` is a linear model over terms. Two question-tree builders sit beside it, and
neither knows what a term is: both read an `IFeatureSource<TItem>`, so the same tree can classify on
text, on bucketed time, on transitions, on derived flags — or on all of them at once through
`CompositeFeatureSource<TItem>`. The core sees features and weights, never a domain.

### Supervised: the most discriminative question first

```csharp
var classifier = new DecisionTreeClassifier();
classifier.Train(documents);                       // SearchDocument.Category

classifier.PredictBest("i cannot connect to the internet");
classifier.Explain("i cannot connect to the internet");
// contains "delivery" no -> contains "internet" yes -> Support
```

At each node the tree scores every candidate feature by information gain (or gain ratio, or
Gini), keeps the best positive one, and recurses. The first question is therefore the one that
separates the labels most. Ties are broken by ordinal feature order, so a corpus always produces
the same tree.

A question can carry a cost. `QuestionCost` maps a feature name to a positive number, and the
split score is divided by it, so a cheap question that is almost as discriminative wins over an
expensive one; the chosen split's `DecisionSplitMetrics.Cost` reports what it cost. The option is
passed through to every tree in the forest.

The tree can also decline. `MinLeafProbability` makes `Predict` and `PredictBest` return nothing
when the winning probability is below it, and `MinLeafSupport` does the same when the reached
leaf's summed weight is too small. `Explain` still returns the path and the leaf, so a caller can
see why the answer was withheld. The forest has `MinProbability` on its averaged distribution.

`ClassWeights` multiplies each document's sample weight by its category, so a majority class no
longer dominates the impurity or the leaves; a weight of zero removes the category. The same
option is passed to every tree in the forest.

A feature can be present, absent, or unknown. `FeatureSet.State` reports which; the binary
questions answer no for both absent and unknown, so the tree never silently reads a missing value
as a known false. `UnknownIndicatorSource` turns each unknown feature into an explicit
`unknown:<name>` feature, so a model that only asks binary questions can learn the difference
between "absent" and "could not tell"; the models stay binary. When an item's other dimensions
must not be trusted — the « generic » or « excluded » case — `MaskedFeatureSource` suppresses the
inner source and reports only the mask's features, so the tree learns a separate branch instead of
mixing the flag with the text.

The tree keeps a correction ledger. `Reinforce(text, category, weight)` adds signed mass to the
leaf the text reaches, `Unreinforce` removes it exactly, and `ForgetReinforcement` clears the
ledger; no retrain, and the tree structure is untouched. `Explain` shows the adjusted leaf, so the
path and the corrected distribution agree. `Train` clears the ledger, because the leaves it
replaced are gone.

`Explain` returns the questions a text answered and the leaf it reached; `Describe` renders the
whole tree. On the nine-document Support/Billing/Shipping corpus used by the tests:

```
contains "delivery"
  yes: -> Shipping (2)
  no:  contains "internet"
    yes: -> Support (2)
    no:  contains "invoice"
      yes: -> Billing (2)
      no:  -> Billing (3)
```

A leaf's `Probabilities` is the smoothed label mix of the training documents that reached it. It
is not a calibrated posterior: text whose features are all unknown still follows the false
branches to a leaf and gets an answer, and no abstention option is offered here. `Predict` and
`PredictBest` take the same `excludedCategories` set as Naive Bayes and renormalize over the rest.

### When the label matters more than the path: the forest

A single tree is the explainable model. On sparse text it is not the accurate one: measured on
20 Newsgroups, one tree reaches **0.446** accuracy against Naive Bayes's **0.757**. The forest is
the accuracy answer — bootstrap samples and random feature subsets, averaged — and it deliberately
has no `Explain`, because an ensemble's answer is not one path. It is a **bagged ensemble with a
global feature subset per tree**, not Breiman's per-split `sqrt(p)` sampling; it has no
out-of-bag estimate and no feature importance.

```csharp
var forest = new RandomForestClassifier(new RandomForestOptions
{
    Trees = 25,
    MaxDepth = 30,
    FeatureSubsetFraction = 0.5,
    Criterion = SplitCriterion.Gini,
});
forest.Train(documents);
forest.PredictBest("i cannot connect to the internet");
```

The same measurement puts the forest at **0.662** accuracy / **0.658** macro-F1, so it recovers
most of the single tree's gap but does not close it. The command and the pinned figures are in
[Evaluation](evaluation.md#classification-on-20-newsgroups).

### When the label is the point: the linear model

The frozen reference record is [linear-baseline-freeze.md](linear-baseline-freeze.md)
(tag `linear-baseline-freeze-2026-12-25`): frozen defaults, final full-train retraining rule and
the single official test-read protocol.

`LinearClassifier` is multinomial logistic regression over the same `IFeatureSource`, trained with
stochastic AdaGrad and a deterministic shuffle: per-example gradients of softmax cross-entropy
with an L2 penalty on weights (not biases), as described in the LinearClassifier XML remarks. It has no path, but it sees every feature at once and its
coefficients are readable through `TopFeatures`. On 20 Newsgroups it reads **0.8085** accuracy /
**0.8027** macro-F1 against Naive Bayes's **0.7573 / 0.7289**, the forest's **0.6621 / 0.6584**
and the tree's **0.4457 / 0.4945**. The three are not competitors: the tree explains, the forest
ensembles, the linear model decides. That ordering is a long-document result: on the same split
with only the `Subject` line (`--text subject`), the linear model reads **0.5533 / 0.5295** and
Naive Bayes **0.5624 / 0.5293** — the lead is gone and McNemar cannot separate them (p = 0.16).
Measure the baseline on short text before assuming the linear model is the answer.

```csharp
var linear = new LinearClassifier(new LinearClassifierOptions
{
    Epochs = 20,
    LearningRate = 0.1,
    L2 = 1e-4,
    MinDocumentFrequency = 2,
});
linear.Train(documents);
linear.PredictBest("i cannot connect to the internet");
linear.TopFeatures("Support", count: 5);
```

Three operations are deliberately separate. **Training** (`Train`) fits the coefficients by
minimizing multinomial softmax cross-entropy with the L2 penalty using stochastic AdaGrad
(per-example gradients, deterministic epoch shuffle). **Online correction** (`Learn`/`Unlearn`,
`Reinforce`/`Unreinforce`, `ForgetReinforcement`) is an additive adjustment of logits kept in a
separate ledger; it is not incremental optimization and never rewrites the trained weights.
**Probability recalibration** (`TemperatureCalibrator` / `CalibratedClassifier`) fits a
temperature on held-out data and leaves the weights and the ranking unchanged.

`Learn(text, category)` folds one labelled document into a correction ledger and returns a token;
`Unlearn(token)` removes exactly that contribution, without retraining the coefficients. It also
accepts a category the model never trained on: the category becomes **virtual**, scored with
`UnseenCategoryBias` (default `0`) plus the ledger mass on features already in the vocabulary. A
virtual category has no trained coefficient, so `TopFeatures` returns an empty list for it. The
limit is structural: a category whose terms are all outside the vocabulary cannot be learned
without a retrain, because there is nothing in the feature space to carry the mass.
`CorrectionWeight` sets how strongly one `Learn` moves the model; it is separate from
`LearningRate` (the AdaGrad step of `Train`) and from the per-item sample weight. `Train` clears
every virtual category and both ledgers. On a subject-only experiment that held five categories
out of training, virtual learning read **0.2918** on the held-out stream against **0.2884** for a
retrain every 50 documents, at 21 ms against 2 213 ms; the first occurrence of a new label is still
never predicted, because the model has not seen it yet. The command and the pin are in
[Evaluation](evaluation.md#a-category-that-was-never-in-the-training-set).

Two scaling knobs exist and both default off. `IdfWeighting` downweights binary features by
`log(1 + N/df)`; on 20NG it **loses** — 0.7753 accuracy / 0.7682 macro-F1 against 0.8085 / 0.8027
without — so it stays off. `TextFeatureSource(emitTermFrequency: true)` makes each term a
`FeatureKind.Count` feature, and `IdfWeighting` then applies `(1 + log(tf)) * idf`; that sublinear
TF-IDF also loses on 20NG — 0.7757 / 0.7676 — so binary presence remains the default.
`StandardizeNumericFeatures` z-scores numeric features so an hour and a frequency reach the model
on the same scale; it is unit-tested on a 1000–2100 corpus and not measured on 20NG, which has no
numeric features.

### Calibration

None of the distributions above is calibrated. `TemperatureCalibrator` fits one temperature on a
validation set by minimizing log-loss; it preserves the ranking — the argmax is the same at every
positive temperature — and softens or sharpens the confidence. `CalibratedClassifier.Fit(model,
validation)` wraps a trained classifier with the fitted temperature, so `PredictBest` is unchanged
and `Predict` reports the calibrated distribution. On 20 Newsgroups the linear model reads
**T = 1.04**, log-loss **0.7741 → 0.7650**, Brier **0.2855 → 0.2855** — its softmax was already
close. The forest's averaged probabilities are underconfident: **T = 0.35**, log-loss
**1.8156 → 1.2785**, Brier **0.6713 → 0.4701**. The tree's **T = 0.87** does not transfer — its
test loss is slightly worse — because a leaf's smoothed mix is structurally overconfident, not a
one-parameter error. One parameter cannot repair a model that is systematically wrong, and a
temperature fitted on one corpus need not transfer to another: measure log-loss on held-out data
after applying it.

The linear model has the same correction loop as the tree. `Reinforce(text, category, weight)`
adds signed mass to the item's features for the category, `Unreinforce` removes it exactly,
`ForgetReinforcement` clears the ledger, and `Train` clears it too. The correction is applied to
the logit with the same feature value the model uses (IDF or standardized), so it generalizes to
other items sharing the feature; an item with no feature in the vocabulary has no effect.
`TopFeatures` reports the training coefficients, not the ledger.

### Persisting a trained model

```csharp
using (var file = File.Create("classifier.lxcl"))
    ClassificationModelSerializer.Save(linear, file);

using (var file = File.OpenRead("classifier.lxcl"))
{
    var loaded = ClassificationModelSerializer.LoadLinear(file);
    loaded.PredictBest("i cannot connect to the internet");
}
```

The format is versioned binary (`LXCL`, version 3) and carries the trained state: the tree's
questions and leaf smoothing, the forest's trees, the linear model's coefficients and virtual
categories, or the centroid's sums, counts and global mean, plus the vocabulary, the prediction
options and the correction ledger. Older versions are refused rather than guessed. `Load` dispatches on the stored kind and returns an
`ITextClassifier`; the typed loaders return the concrete type, so `Explain`, `TopFeatures` and
`Reinforce` survive the round trip. A version mismatch, the wrong kind, a bad magic or a truncated
file throws instead of guessing, and the stored feature-space hash is verified against the loaded
vocabulary.

The one thing the file cannot carry is the tokenizer, the embedding provider or the feature source
— a delegate is not data. Load with the same source and provider configuration you trained with,
or the same text maps to different features. The hash identifies the vocabulary for your own
bookkeeping; it cannot detect a source that changed while keeping the same names. A
nearest-neighbour model and a blend are not persisted: the first stores its corpus, and the second
is a graph of models and evidence sources. Save the lanes individually and rebuild the blend.

### Online updates

`Learn(document)` folds one labelled document into the model and returns a `long` token;
`Unlearn(token)` removes exactly that contribution and returns `false` for an unknown token. On the
tree the document changes the distribution of the leaf it reaches; on the linear model it adds
signed mass on its known features for its category. Neither rebuilds the structure or the
coefficients: this is an exact correction on top of a trained model, not a retrain, and `Train`
clears both ledgers.

```csharp
long token = linear.Learn("i cannot connect", "Support");
// ...
linear.Unlearn(token);   // the exact contribution is gone
```

Measured on the 20 Newsgroups train split (11 300 documents, tuned configuration), learning 2 260
documents one by one took **0.43 s** for the tree and **0.63 s** for the linear model; unlearning
them took **0.02 s** and **0.58 s**. A full retrain of the 11 300 in the same run took **14.1 s**
and **25.7 s**. At a few thousand documents a retrain is therefore affordable — seconds, not
minutes — but an online update is roughly one to two orders of magnitude cheaper. The two are not
interchangeable: `Learn` corrects the reached leaf or the feature logits and does not restructure
the tree or re-optimize the coefficients, so measure the accuracy you need rather than assuming
`Learn` equals `Train`.

### Recency and sample weights

A classifier can weight a training document, and the weight is the caller's policy: the core sees a
number, not a clock. `RecencyPolicy` turns an age into that number.

```csharp
using LexiSharp.Adaptive;

var policy = new RecencyPolicy(
    halfLife: TimeSpan.FromDays(10),
    maxAge: TimeSpan.FromDays(30));

var model = new LinearClassifier(
    tokenizer: null,
    options: null,
    weightOf: document => policy.Weight(trainingNow, timestamps[document.Id]));

model.Train(documents);
```

The weight halves every half-life and is `0` past `MaxAge`: a sample outside the window must not be
trained on. The optional `occurrences` argument damps a repeatedly seen item; the first occurrence
has full weight, the eighth (with the default saturation of 7) has half.

`LinearClassifier`, `DecisionTreeClassifier` and `RandomForestClassifier` expose the same
three-argument overloads. The existing two-argument constructors keep their binary signatures; the
delegate is not persisted, because the trained coefficients already carry the weights. A model
saved and loaded with `ClassificationModelSerializer` predicts the same without the delegate.

For a model that cannot consume a fractional weight (Naive Bayes, a centroid, a nearest neighbour),
`SampleWeightMode.Quantized` and `SampleWeighting.Expand` produce whole copies. That is an
approximation: it inflates the document counts and interacts with priors and `Unlearn`. Prefer the
exact weight when the model supports it. The full adaptive layer — memory, calibration, decision
and preferences — is in [adaptive feedback](adaptive-feedback.md).

### Unsupervised: dividing a corpus

```csharp
var division = new CorpusDivider().Divide(documents);
Console.WriteLine(division.Describe());
```

There are no labels. For each candidate feature, the items that carry it and the items that do not
become two weighted presence profiles, and the score is the balance-weighted mean squared
difference between them — the between-group variance of binary features, with the candidate's own
profile excluded so the score is about the rest. A rare feature that isolates one item scores low
because the balance factor is low; a feature every item carries scores zero.

`CorpusDivision.Clusters` lists the terminal regions in tree order, each with its document ids,
its top features by document frequency × idf, its depth and its summed weight.

### Several dimensions, and weights

A feature is an opaque name. Time is a bucket name or a number, a transition is a pair name, a
process is an identifier, and "generic" or "excluded" is another name; the caller's source decides.
A feature may also carry a number: the tree then scores thresholds over the values in the node, so
`hour >= 14` is a question it can learn — and it places 13 and 17 by the same inequality, which a
bucket named `hour:14` would not. A missing value answers no, so an item whose source could not
provide the value takes the false branch rather than being read as zero.

```csharp
IFeatureSource<Observation> features = new DelegateFeatureSource<Observation>(
    o => new FeatureSet(
        new[] { "term" },
        new Dictionary<string, double> { ["hour"] = o.Hour }));
```

Compose the dimensions with `CompositeFeatureSource<TItem>`:

```csharp
var features = new CompositeFeatureSource<Observation>(
    new DelegateFeatureSource<Observation>(o => new[] { $"bucket:{o.Bucket}" }),
    new DelegateFeatureSource<Observation>(o => o.IsGeneric ? new[] { "generic" } : Array.Empty<string>()));

var tree = new DecisionTreeClassifier<Observation>(
    features,
    o => o.Category,
    weightOf: o => Math.Pow(0.5, o.Age.TotalDays / halfLife.TotalDays));
```

The third argument is the whole half-life story. The core does not know what an age is: it knows
a non-negative sample weight, and every gain, impurity, leaf distribution and cluster profile is
weighted by it. A half-life is the caller's policy, computed once per item. The same argument
exists on `CorpusDivider<TItem>`.

### What it is not

- **Greedy, not optimal.** Finding the smallest tree that separates a labelled corpus is NP-hard.
  The builder takes the best split at each node; a corpus whose labels depend on an exclusive-or of
  two features has zero gain at the root and is not split at all.
- **Not calibrated.** A leaf distribution is a smoothed training mix, and the linear model's
  softmax is a distribution over labels, not a calibrated probability of correctness. Measure
  before thresholding either.
- **Measured on one public corpus, and the linear model wins.** On 20 Newsgroups the single tree
  reads 0.446 accuracy / 0.494 macro-F1, the forest 0.662 / 0.658, Naive Bayes 0.757 / 0.729, and
  `LinearClassifier` **0.8085 / 0.8027**. The tree and forest are explainability/ensemble options;
  the linear model is the accuracy one. The command and the pin are in
  [Evaluation](evaluation.md#classification-on-20-newsgroups), and the figures are one machine and
  one tokenizer, not a promise about your labels.
- **Bounded search.** The divider scores at most `MaxCandidateTerms` features per node over at most
  `MaxVocabularyTerms` profile features, both by decreasing document frequency. A discriminative
  feature outside the cap is not considered. The supervised tree has no such cap and scores every
  feature above `MinDocumentFrequency`.
