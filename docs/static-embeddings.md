---
title: Static embeddings and MCP
nav_order: 18
description: >-
  Model2Vec static embeddings in pure managed code, WebAssembly-safe, and a generic
  MCP search server over any local corpus.
---

# Static embeddings and MCP

Two companion pieces that add semantic retrieval without a native dependency or a hosted
service:

- **`LexiSharp.StaticEmbeddings`** reads a [Model2Vec](https://github.com/MinishLab/model2vec)
  checkpoint and implements the core embedding seams in pure managed code. A Model2Vec model
  maps each vocabulary token to a small vector and encodes a text as the mean of its token
  vectors: cheap enough to run inline (including in WebAssembly), with no transformer, no GPU,
  no native library and no network call.
- **`lexisharp mcp`** serves any local corpus over the Model Context Protocol on stdin/stdout.
  Without a model it is a lexical BM25 server; with `--model` it adds the static-embedding
  semantic lane, hybrid Reciprocal Rank Fusion, and a `similar` tool. Its `context` tool packs
  cited passages under a character budget in one call on either lane.

No model ships in the package: download a checkpoint (for example
`minishlab/potion-base-8M`, MIT) into a local folder and point the library or the CLI at it.

```bash
dotnet add package LexiSharp.StaticEmbeddings
```

## Embeddings in code

```csharp
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.StaticEmbeddings;

var model = new StaticEmbeddingModel("models/potion-base-8M");

ITextSearchEngine dense = new InMemoryVectorSearchEngine(model);
dense.Add(new SearchDocument("doc-1", "oauth access token renewal"));

var results = dense.Search("refresh credentials");
```

`StaticEmbeddingModel` implements `IEmbeddingProvider`, `IBatchEmbeddingProvider`,
`ITokenEmbeddingProvider` and `IEmbeddingSignatureProvider`, so it plugs into
`InMemoryVectorSearchEngine`, `HybridTextSearchEngine`, MMR, MaxSim and the dense index
signature checks the same way any other provider does. `GetTokenEmbeddings` exposes the raw
per-token rows for MaxSim-style scoring.

It reads:

| File | Contents |
|---|---|
| `model.safetensors` | `embeddings` (`F32`, `F16` or `I8`), optional `weights` (`F32`/`F16`/`F64`) and `mapping` (`I64`/`I32`) |
| `config.json` | `normalize`, `max_length` |
| `tokenizer.json` | Hugging Face `tokenizers` pipelines: normalizers (`BertNormalizer`, `Sequence`, `Precompiled`, `Replace` with string or regex patterns, `Strip`, `Lowercase`, `NFC`/`NFD`/`NFKC`/`NFKD`), pre-tokenizers (`BertPreTokenizer`, `Whitespace`, `WhitespaceSplit`, `Metaspace`, `FixedLength`, `Sequence`), models (`WordPiece`, `WordLevel`, `Unigram` with byte fallback), `added_tokens` with `single_word`/`lstrip`/`rstrip`/`normalized` |
| `vocab.txt` | fallback when `tokenizer.json` is absent |

`StaticEmbeddingTokenizer` reproduces the Model2Vec reference pipeline: added tokens are extracted
leftmost-longest before normalization (and after it for `normalized` tokens), then the
checkpoint's normalizer and pre-tokenizer chain runs, then its model (greedy longest-match
WordPiece with `##` prefixes, whole-piece WordLevel, or Unigram Viterbi with its unknown-score
penalty and fused unknown runs), followed by character pre-truncation at
`max_length × median_token_length`, token truncation, and dropping unknown tokens. The standard
`tokenizer.json` layout is read with `Utf8JsonReader` directly from UTF-8 without building a DOM
for every token, and the Unigram trie is built from sorted tokens with pooled byte buffers
instead of per-token byte arrays. The single
BERT pipeline covers `potion-base-8M`; the general chain covers the multilingual checkpoints, for
example `potion-multilingual-128M` (`Precompiled` SentencePiece charsmap, `Replace`/`Strip`,
`Metaspace`, `Unigram`), `blink-multilingual-64M` (`BertNormalizer`, `Sequence` of
`BertPreTokenizer` + `FixedLength`, `WordPiece` with an added-token vocabulary) and
`potion-code-16M` (normalized added token with `single_word`/`lstrip`/`rstrip`, `F64` weights), as
well as `M2V_base_glove` (`NFKC` + `Lowercase`, `Whitespace`, `WordLevel`). The test fixtures pin
reference ids generated with Hugging Face `tokenizers` 0.21.4 for these pipelines. Sparse
`shimmer` checkpoints store CSR embedding tensors instead of a dense `embeddings` matrix and are
rejected as unsupported checkpoints.

Pooling weights each token vector, remaps it through `mapping` when present, divides by the token
count and L2-normalizes when `normalize` is enabled. Text with no known tokens yields the zero
vector, so every embedding keeps the declared `Dimension`. The embedding matrix stays in the safetensors buffer and is read
in place: `F16` and `I8` values keep their stored width (2 and 1 byte per value), and all dtypes
are converted to float per token when pooled, instead of allocating a full `float[]` copy on load.
`FromBytes` therefore keeps a reference to the supplied safetensors memory for the model's
lifetime; callers must not mutate that buffer while the model is alive.

The official `minishlab` inventory on 2026-12-23 has 27 repositories: 21 dense checkpoints whose
tokenizer parses and whose safetensors layout and dtypes are supported by this package, 4
ONNX-only repositories with no `model.safetensors`, and 2 sparse `shimmer` checkpoints
(`embeddings.indptr`/`data`/`indices`) that are not dense matrices. All 27 tokenizers parse. The
wider Hugging Face `model2vec` tag has 626 repositories, mostly derivatives of these models, and
was not audited checkpoint by checkpoint.

Unicode classification is pinned to the tables of the `unicode_categories` 0.1.1 crate used by
Hugging Face `tokenizers` 0.21.4: BERT clean-text, punctuation splitting, combining-mark stripping
and the frozen category ranges live in `TokenizerUnicodeTables.cs`, instead of following .NET 10's
newer Unicode data. A differential sweep over 1,137,156 strings covering every assigned
punctuation, separator, mark, number and letter category found zero mismatches for
`potion-multilingual-128M`, `blink-multilingual-64M` and `potion-code-16M`. The one remaining
version-bound edge is the legacy `M2V_base_glove` NFKC compatibility decomposition: a few recent
modifier letters (for example U+A7F2 or U+10783) decompose under .NET's Unicode 16 tables but not
under the older `unicode-normalization` crate, so that model can still differ there.
`scripts/check-tokenizer-parity.py` runs the same kind of differential fuzz on a supplied
`tokenizer.json` when the Python `tokenizers` package is installed.

`StaticEmbeddingModelOptions` overrides `normalize` or `max_length` from `config.json`; the
effective settings and model data are folded into `EmbeddingSignature`, so a dense index
refuses vectors from a different model or configuration. The package uses only the BCL and
`LexiSharp` and carries `IsAotCompatible`.

The benchmark runner in the core also exposes the two shapes without depending on this package:
`BenchmarkConfig.Dense(provider)` indexes the corpus with `InMemoryVectorSearchEngine`, and
`BenchmarkConfig.HybridDense(provider)` fuses BM25 and the provider with Reciprocal Rank Fusion.
Any `IEmbeddingProvider` works; pass a `StaticEmbeddingModel` for a model-free dense lane.

## Where the repository wires it

The package stays optional; each consumer takes a checkpoint directory on its own command line and
keeps its model-free default when the option is omitted. No checkpoint is bundled.

| Consumer | Option | What changes |
|---|---|---|
| `lexisharp search` | `--model <dir>` + `--mode lexical\|dense\|hybrid` | over a folder scan with a model: `hybrid` (default, BM25 + static embeddings by RRF through `HybridTextSearchEngine`), `dense` (static embeddings alone through `InMemoryVectorSearchEngine`), or `lexical` (BM25 only); refused against a segment store, which has no document text to embed |
| `lexisharp mcp` | `--model <dir>` | adds the semantic lane, `search`/`context` hybrid/weighted, `similar`, and per-lane `explain` contributions |
| `lexisharp benchmark` | `--model <dir>` | enables the `static` (`Dense <provider>`) and `hybrid-static` (`Hybrid BM25+<provider> RRF`) configurations, built through `BenchmarkConfig.Dense`/`HybridDense` |
| `bench/LexiSharp.Eval` | `--static-model <dir>` | adds the `Dense <provider>` and `Hybrid BM25+<provider> RRF` rows next to the BM25/BEIR rows, so a static model is measured on the same corpus and qrels |
| `samples/LexiSharp.RagDemo` | `--model <dir>` + `--mode lexical\|dense\|hybrid` | swaps the deterministic hashing embedder for the static model in the MMR stage and adds the dense/hybrid retrieval lanes; default is `lexical` without a model and `hybrid` with one, packing unchanged |
| `samples/LexiSharp.Demo` | `--model <dir>` | swaps the hashing embedder in the dense, hybrid, MMR and cascade lanes and in the centroid/nearest-neighbour classifiers; `/api/meta` reports the provider name, dimension and signature |
| `samples/LexiSharp.WasmDemo` | buttons, `?model=hf`, `?model=hf-multilingual`, `?model=<relative dir>`, or file picker | loads a pinned or picked checkpoint with `StaticEmbeddingModel.FromBytes` inside the tab: live vectors replace `embeddings.json`, and `dense`/`hybrid` retrieval lanes join `lexical`; without it the page stays precomputed + BM25 |

`lexisharp search`, `lexisharp benchmark`, the demos and the evaluation harness all validate the
checkpoint directory before indexing, and report a missing or malformed model as a normal error
rather than an unhandled exception.

### WebAssembly: precomputed by default, a checkpoint on demand

`samples/LexiSharp.WasmDemo` ships `wwwroot/embeddings.json` — vectors computed ahead of time —
and loads it with `HttpClient`. That remains the default: the page runs BM25 and a cosine
"similar" panel with no model download, and the repository still embeds no checkpoint.

A Blazor WebAssembly tab has no file system, so the package exposes
`StaticEmbeddingModel.FromBytes(safetensors, configJson, tokenizer)` next to the directory
constructor; it takes the same files' bytes and yields the same properties, embeddings and
`EmbeddingSignature`. The demo uses it in three ways:

- **Pinned Hugging Face downloads.** The panel's first button, or `?model=hf`, fetches
  `minishlab/potion-base-8M` at commit `bf8b056651a2c21b8d2565580b8569da283cab23`; the second
  button, or `?model=hf-multilingual`, fetches `minishlab/blink-multilingual-64M-int8` at commit
  `6221f95907a4522e78e9e7663ec65bf86edcffa7`. Both come from Hugging Face's CORS-enabled CDN
  straight into the tab. No LexiSharp server is involved; the pins keep the bytes and the
  `EmbeddingSignature` stable. The page reports the measured download, parse and embedding times.
- **Served checkpoint.** Copy a Model2Vec folder under `wwwroot/models/<name>/` (the path is
  git-ignored, so no checkpoint enters the repository) and open `?model=models/<name>`. The page
  fetches `config.json`, `tokenizer.json` (or `vocab.txt`) and `model.safetensors`, loads them in
  the tab, embeds the corpus, replaces the precomputed "similar" vectors with live ones, and offers
  the `dense` and `hybrid` (BM25 + static RRF) retrieval lanes next to `lexical` — the same three
  lanes as `lexisharp search --mode`.
- **Picked files.** The same page accepts the checkpoint files through a file input, so a local
  checkpoint can be tried without serving it. Nothing leaves the tab in any of the three cases.

The payload cost is the host's choice: `potion-base-8M` is a ~29 MiB download and
`blink-multilingual-64M-int8` is ~72 MiB (61 MiB of int8 weights plus the 11 MiB tokenizer), which
is why the default stays on the small precomputed file and no checkpoint is bundled. Pinned
downloads are streamed with progress and cached in the browser's Cache Storage, so a later visit
reads the bytes from the cache instead of Hugging Face again. The browser also caches the parsed
binary tokenizer snapshot and computes the exact `EmbeddingSignature` SHA-256 with WebCrypto over
the cached safetensors Blob: a fresh `/wasm/?model=hf-multilingual` visit parsed in 1.7 s and a
cached repeat parsed in 10.9 ms.

## Measured on the BEIR corpora

`bench/LexiSharp.Eval --static-model <dir>` was run on 2026-12-22 with
`minishlab/potion-base-8M` (Model2Vec(256), 256 dimensions, signature prefix `657A81AE74B0`),
default analysis (lowercase, diacritics stripped, no stemming, stop words kept), exponential
nDCG gains, no tuned rows, and the harness's in-memory corpus index:

```bash
dotnet run --project bench/LexiSharp.Eval -c Release -- --dataset <name> --no-tuned \
  --static-model ./models/potion-base-8M
```

| Corpus | Config | nDCG@10 | MAP@10 | MRR@10 | R@10 |
|---|---|---:|---:|---:|---:|
| NFCorpus (323 queries) | BM25 (k1=1.5, b=0.75) | 0.308 | 0.117 | 0.516 | 0.146 |
| | Dense Model2Vec(256) | 0.243 | 0.076 | 0.437 | 0.108 |
| | Hybrid BM25+Model2Vec RRF | 0.304 | 0.109 | 0.502 | 0.147 |
| SciFact (300 queries) | BM25 (k1=1.5, b=0.75) | 0.662 | 0.619 | 0.629 | 0.781 |
| | Dense Model2Vec(256) | 0.506 | 0.452 | 0.467 | 0.662 |
| | Hybrid BM25+Model2Vec RRF | 0.616 | 0.558 | 0.569 | 0.782 |
| ArguAna (1406 queries) | BM25 (k1=1.5, b=0.75) | 0.320 | 0.207 | 0.207 | 0.679 |
| | Dense Model2Vec(256) | 0.312 | 0.206 | 0.206 | 0.647 |
| | Hybrid BM25+Model2Vec RRF | 0.344 | 0.226 | 0.226 | 0.717 |

What this says, and what it does not:

- **The static dense lane alone does not replace BM25** on these corpora: it is below BM25 on all
  three, by 6.5 points nDCG@10 on NFCorpus and 15.6 points on SciFact, and only near it on
  ArguAna. The package is cheap and runs in-process, but it is a small static model, not a
  drop-in replacement for a lexical index.
- **Hybrid RRF pays on ArguAna** (0.320 → 0.344 nDCG@10, R@10 0.679 → 0.717) and is roughly flat
  on NFCorpus (0.308 → 0.304) and down on SciFact (0.662 → 0.616). This is the same lesson as the
  rest of the evaluation page: fusion helps where the two lanes disagree, and must be measured
  on your own corpus rather than assumed.
- The ONNX `multilingual-e5-small` rows in [the evaluation page](evaluation.md) are higher on
  SciFact and NFCorpus; Model2Vec trades that quality for a 29 MiB checkpoint and no native runtime
  or download at query time.
- On NFCorpus the harness flags the default-analysis index as more than 3 % away from the
  Anserini reference fingerprint, so the rows above are compared **within the same run**; they are
  not a claim against the published BEIR numbers. The relative ordering is the measurement.

## Measured on a multilingual corpus

The multilingual checkpoints were measured on 2026-12-23 on the German, Italian and Dutch splits
of [`ellamind/wikipedia-2023-11-retrieval-multilingual`](https://huggingface.co/datasets/ellamind/wikipedia-2023-11-retrieval-multilingual-corpus):
13,500 Wikipedia passages, 1,500 queries and 9 graded qrels per query (one grade 1, eight grade
0.5). The run used the same in-memory harness shape as the BEIR rows: BM25 (`k1=1.5`, `b=0.75`,
default analysis), dense embeddings of `title + " " + text` with `StaticEmbeddingModel`, RRF
hybrid, top 10, exponential nDCG gains. `blink-multilingual-64M-int8` and
`potion-multilingual-128M` are the two multilingual checkpoints compared:

| Language | Config | nDCG@10 | MAP@10 | MRR@10 | R@10 |
|---|---|---:|---:|---:|---:|
| German | BM25 | 0.659 | 0.448 | 0.959 | 0.506 |
| | Dense `potion-multilingual-128M` | 0.536 | 0.319 | 0.878 | 0.373 |
| | Hybrid BM25+potion RRF | 0.659 | 0.449 | 0.959 | 0.507 |
| | Dense `blink-multilingual-64M-int8` | 0.728 | 0.567 | 0.983 | 0.612 |
| | Hybrid BM25+blink RRF | 0.756 | 0.598 | 0.985 | 0.646 |
| Italian | BM25 | 0.666 | 0.440 | 0.965 | 0.509 |
| | Dense `potion-multilingual-128M` | 0.464 | 0.246 | 0.815 | 0.300 |
| | Hybrid BM25+potion RRF | 0.605 | 0.373 | 0.931 | 0.443 |
| | Dense `blink-multilingual-64M-int8` | 0.695 | 0.516 | 0.972 | 0.563 |
| | Hybrid BM25+blink RRF | 0.743 | 0.567 | 0.981 | 0.619 |
| Dutch | BM25 | 0.678 | 0.474 | 0.957 | 0.532 |
| | Dense `potion-multilingual-128M` | 0.504 | 0.294 | 0.835 | 0.351 |
| | Hybrid BM25+potion RRF | 0.640 | 0.433 | 0.933 | 0.493 |
| | Dense `blink-multilingual-64M-int8` | 0.693 | 0.525 | 0.958 | 0.572 |
| | Hybrid BM25+blink RRF | 0.742 | 0.581 | 0.975 | 0.628 |

What this says, and what it does not:

- **`blink-multilingual-64M-int8` beats BM25 on all three languages** (0.728 vs 0.659 nDCG@10 on
  German, 0.695 vs 0.666 on Italian, 0.693 vs 0.678 on Dutch) and RRF hybrid improves on both
  lanes everywhere (0.756, 0.743, 0.742). Its int8 weights cost almost nothing on this corpus:
  the float32 checkpoint reads 0.728227 on German against 0.728198 for int8.
- **`potion-multilingual-128M` is below BM25** on these passages (0.536, 0.464, 0.504 nDCG@10);
  hybrid is flat on German and down on Italian and Dutch. A larger checkpoint is not automatically
  a better retriever, and the 490 MiB float32 payload buys no win here.
- This is one Wikipedia-passage benchmark with synthetic-style graded qrels, not a universal
  ranking; measure on your own corpus. The dense lane is brute-force in-memory cosine, so these
  rows say nothing about ANN latency.

### Load time, memory and reference parity

The same five real checkpoints were loaded by `StaticEmbeddingModel` on 2026-12-23 (load is the
median of three runs; GC delta after a full collection and working set after load are from one
run; 25 mixed-language texts embedded; parity against Model2Vec Python 0.13.0 / `model2vec-rs`
0.6.1 on the same texts):

| Checkpoint | Dtype | Load | GC delta | Working set | 25 texts | Parity |
|---|---|---:|---:|---:|---:|---|
| `potion-multilingual-128M` | F32 | 3.1 s | 514 MiB | 682 MiB | 10.1 ms | max abs diff 7.5e-8, 0 id mismatches |
| `blink-multilingual-64M-int8` | I8 | 0.43 s | 80 MiB | 170 MiB | 5.3 ms | max abs diff 6.0e-8, 0 id mismatches |
| `blink-multilingual-64M` | F32 | 0.90 s | 263 MiB | 352 MiB | 5.7 ms | max abs diff 6.0e-8, 0 id mismatches |
| `potion-code-16M` | F32 | 0.22 s | 66 MiB | 137 MiB | 7.0 ms | max abs diff 1.5e-7, 0 id mismatches |
| `potion-code-16M-v2` | F16 | 0.14 s | 35 MiB | 104 MiB | 14.9 ms | max abs diff 1.2e-4 vs float16 output, 0 id mismatches |

The `F16` row compares against Model2Vec's float16 output (cosine ≥ 0.99999994); the other rows
compare float32 outputs. Reading the safetensors buffer in place is what keeps the working set
lower (about 682 MiB instead of 1.17 GiB for `potion-multilingual-128M`) and makes the int8
multilingual checkpoint fit a browser tab at ~61 MiB of weights instead of a 244 MiB widened
float array. `potion-multilingual-128M` load time varies with file-system cache state (2.7–4.3 s
across repeated runs, median 3.1 s).

## The MCP server

```bash
lexisharp mcp ./docs                                  # lexical (BM25)
lexisharp mcp ./docs --model ./models/potion-base-8M  # hybrid (BM25 + static embeddings)
```

The command scans the folder the same way `lexisharp search` does (Markdown and `.txt`, or an
existing store) and then reads newline-delimited JSON-RPC 2.0 messages from stdin, writing one
response frame per line to stdout. stdout carries protocol frames only; startup and error
diagnostics go to stderr. Options:

| Option | Meaning |
|---|---|
| `[<dir>]` | corpus directory, default `.` |
| `--model <dir>` | Model2Vec checkpoint folder; enables the semantic lane and the `similar` tool |
| `--analyzer default\|english` | lexical tokenizer, default `default` |
| `--top-k <n>` | default result count when a tool call omits `top_k` (1–100, default 10) |

The server implements `initialize` (protocol version negotiation over `2025-06-18`,
`2025-03-26` and `2024-11-05`), `ping`, `tools/list` and `tools/call`, and ignores
notifications. Tools:

| Tool | Arguments | Result |
|---|---|---|
| `search` | `query`; optional `top_k`, `offset`, `max_chars`, `mode` (`hybrid`/`lexical`/`semantic`, only with a model; defaults to hybrid with a model, lexical without), `filter`, `where`, `sort`, `search_after`, `distinct`, `facets`, `numeric_facets`, `parse_query_syntax` | ranked ids, scores, normalized snippets, metadata fields and — in hybrid mode — per-lane RRF contributions; lexical mode adds `facets`, `numeric_facets` and `next_cursor` |
| `context` | `query`; optional `budget` (characters, default 1200), `top_k`, `mode` (as for `search`), `filter`, `where`, `parse_query_syntax` | one-call packed context under the budget: numbered passages with source/chunk/character provenance, plus `used_chars`, `count` and `sources` metadata |
| `fetch` | `id`; optional `max_chars` (no truncation when omitted) | full document text and metadata |
| `similar` | `id` or `text` (exclusive); optional `top_k`, `max_chars` — only listed with `--model` | dense-only neighbours of a document (itself excluded) or of arbitrary text |
| `explain` | `id`, `query` | BM25 per-term breakdown (term, tf, df, idf, score) plus the lexical/semantic contributions that placed the document in the hybrid ranking |
| `facets` | `query`; optional `fields` (defaults to every metadata field in the corpus), `filter`, `where`, `numeric_facets`, `parse_query_syntax` | value counts per field and numeric ranges/min-max over the lexical matches |
| `facet_values` | `query`, `field`; optional `text`, `limit`, `sort` (`alpha`/`count`), `filter`, `where`, `parse_query_syntax` | matching facet values with counts, `total_matched`, `total_values` and `has_more` |
| `stats` | none | corpus size, analyzer, default `top_k`, whether a model is loaded, and its identity/signature |

Every successful tool call returns both a human-readable `content` text block and a
`structuredContent` object with snake_case keys. Protocol errors use the standard JSON-RPC
codes (`-32700` parse error, `-32600` invalid request, `-32601` method not found, `-32602`
invalid params, `-32603` internal error); failures during a tool's execution (for example a
missing document id) come back as a normal tool result with `isError: true` and an
`Error: ...` text block.

Example client configuration:

```json
{
  "mcpServers": {
    "lexisharp": {
      "command": "lexisharp",
      "args": ["mcp", "./docs", "--model", "./models/potion-base-8M"]
    }
  }
}
```
