# Frozen Linear baseline for 20 Newsgroups

Frozen implementation: commit `41ee7ca` (2026-12-25). This record is tagged
`linear-baseline-freeze-2026-12-25`. The test split has not been read for this baseline.

## Tag history and immutability

The tag was created on `57e5a92` (initial record) and moved **once**, on 2026-12-25, to
`c779771` before any test read, to include the verified reproduction, the five-seed mean, the
deduplication rule and the audit wording. The move changes documentation only:
`git diff --name-only 41ee7ca c779771` is exactly `CHANGELOG.md`, `docs/linear-baseline-freeze.md`
and `docs/text-analysis.md` (no source, test, benchmark or CLI file). The tag is now fixed at
`c779771` and will not move again; the note below is a post-tag documentation addendum on main.

## Reporting the single official test read

When the frozen Linear baseline is evaluated on the official test split, record in the report:
the **number of correct documents out of 7,525** and the accuracy, the **date**, the
implementation commit `41ee7ca`, and the freeze-record tag target `c779771`. The model is
retrained from scratch on all **11,300** deduplicated train documents with `Seed = 7` and the
frozen defaults above. The official test split is chronologically distinct from the training
documents, so a gap from the 0.8951 validation reference mixes at least two effects — the larger
training set (11,300 vs 9,603) and the temporal/distribution shift — and must not be read as a
pure generalization gap or a reason to tune after seeing it.

## Data and split

- Dataset: 20 Newsgroups (`20news-bydate`), subject + body (`ClassificationTextMode.SubjectAndBody`),
  loaded with `TwentyNewsgroups.LoadOrDownloadAsync`.
- Deduplication rule: `ReadSplit` reads category directories in ordinal order and files in ordinal
  order; `ParseMessage` strips headers (keeping only `Subject` and body, normalized LF) and empty
  texts are skipped. Raw counts 11,314 train / 7,532 test become **11,300 / 7,525** by hashing the
  extracted UTF-8 text with SHA-256 and keeping the first occurrence in **one shared set**: train
  duplicates are removed first, then any test document whose text hash was already seen in train
  (or earlier in test) is removed. The 7,525 test documents are therefore disjoint in exact text
  from the 11,300 train documents.
- Validation reference: deterministic 15% holdout of the deduplicated train split
  (`ClassificationEvaluation.HoldOut`, seed 7) = 9,603 fit / 1,697 validation; validation accuracy
  reference = **0.8951** (1,519 / 1,697 correct), reproduced from the frozen implementation with
  explicit `LinearClassifierOptions.Default`.
- Seed note: 0.8951 is the default seed 7. Varying only `Seed` over
  `7,11,42,99,123` gives **0.8928 ± 0.0031** (0.8951, 0.8910, 0.8969, 0.8898, 0.8910); seed 7 is
  part of the frozen defaults, not selected on the test split.
- Final official evaluation: **retrain from scratch on all 11,300 deduplicated train documents**
  (not the 9,603 fit subset), then read the 7,525-document test split once.

## Frozen model

`new LinearClassifier()` with `LinearClassifierOptions.Default`:

- `Epochs = 20`, `LearningRate = 0.1`, `L2 = 1e-4`, `MinDocumentFrequency = 2`, `Seed = 7`;
- `MinProbability = 0` (no abstention), `IdfWeighting = false`, `StandardizeNumericFeatures = false`,
  `ClassWeights = null`, `CorrectionWeight = 1`, `UnseenCategoryBias = 0`;
- feature space: default `TextFeatureSource(TextFeatureSource default tokenizer, emitTermFrequency: false, maxNgram: 1)`;
  binary presence, no stop-word removal or stemming;
- objective: multinomial softmax cross-entropy + L2 on weights (not biases), stochastic AdaGrad
  (per-example gradients, epsilon 1e-8, deterministic shuffle with seed 7);
- probabilities are uncalibrated softmax outputs; no temperature, no correction ledger.

## Reproduction from the freeze

Run from the frozen implementation commit/tag with the explicit default options: deduplicated
corpus = 11,300 train / 7,525 test; validation holdout seed 7 = 9,603 fit / 1,697 validation;
`LinearClassifier(options: LinearClassifierOptions.Default)` gives **1,519 / 1,697 = 0.8951**.

## Reproducer for the single final test read

```csharp
// Bench/Eval context: corpus.Train and corpus.Test are already deduplicated.
var corpus = await TwentyNewsgroups.LoadOrDownloadAsync(dataDir);
var model = new LinearClassifier(); // frozen defaults above, including Seed = 7
model.Train(corpus.Train.Select(document =>
    new SearchDocument(document.Id, document.Text, Category: document.Category)));

int correct = corpus.Test.Count(document =>
    string.Equals(model.PredictBest(document.Text), document.Category, StringComparison.Ordinal));
double testAccuracy = (double)correct / corpus.Test.Count;
```

The test split is read only at this final evaluation. No hyperparameter, feature policy, seed,
threshold or post-processing may be changed after seeing that number; a different model is a new
freeze with a new record and tag.

## Official test result (single read)

Read once on **2026-12-25**, from the frozen record (`c779771`, implementation `41ee7ca`) with
`LinearClassifierOptions.Default` (seed 7, 20 epochs, lr 0.1, L2 1e-4, no IDF/standardization),
retrained from scratch on all **11,300** deduplicated train documents and evaluated on all
**7,525** deduplicated test documents:

- **Correct: 6,084 / 7,525**
- **Accuracy: 0.8085 (80.85 %)**
- Train / seed / implementation / record: 11,300 / 7 / `41ee7ca` / `c779771`
- **No test document was used to choose features, parameters or post-processing**, and the test
  was predicted once. This result is recorded as-is: the gap from the 0.8951 validation reference
  mixes the larger final train set (11,300 vs 9,603) and the chronological test split; no
  adjustment was made after seeing it.
