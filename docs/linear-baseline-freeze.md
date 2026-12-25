# Frozen Linear baseline for 20 Newsgroups

Frozen implementation: commit `41ee7ca` (2026-12-25). This record is tagged
`linear-baseline-freeze-2026-12-25`. The test split has not been read for this baseline.

## Data and split

- Dataset: 20 Newsgroups (`20news-bydate`), subject + body (`ClassificationTextMode.SubjectAndBody`),
  loaded with `TwentyNewsgroups.LoadOrDownloadAsync`, which removes exact train/test duplicates.
  That gives 11,300 deduplicated train documents and 7,525 deduplicated test documents.
- Validation reference: deterministic 15% holdout of the deduplicated train split
  (`ClassificationEvaluation.HoldOut`, seed 7) = 9,603 fit / 1,697 validation; validation accuracy
  reference = **0.8951**.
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
