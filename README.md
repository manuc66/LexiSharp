<p align="center">
  <img src="https://raw.githubusercontent.com/manuc66/LexiSharp/main/docs/images/icon-512.png" alt="LexiSharp" width="112">
</p>

# LexiSharp

[![CI](https://github.com/manuc66/lexisharp/actions/workflows/ci.yml/badge.svg)](https://github.com/manuc66/lexisharp/actions/workflows/ci.yml)
[![CodeQL](https://github.com/manuc66/lexisharp/actions/workflows/codeql.yml/badge.svg)](https://github.com/manuc66/lexisharp/actions/workflows/codeql.yml)
[![codecov](https://codecov.io/gh/manuc66/lexisharp/graph/badge.svg)](https://codecov.io/gh/manuc66/lexisharp)
[![SonarCloud quality gate](https://img.shields.io/sonar/quality_gate/manuc66_lexisharp?server=https://sonarcloud.io)](https://sonarcloud.io/summary/new_code?id=manuc66_lexisharp)
[![NuGet](https://badgen.net/nuget/v/LexiSharp)](https://www.nuget.org/packages/LexiSharp/)
[![Docs](https://img.shields.io/badge/docs-manuc66.github.io/LexiSharp-blue)](https://manuc66.github.io/LexiSharp/)
[![Ask DeepWiki](https://img.shields.io/badge/Ask-DeepWiki-6E56CF)](https://deepwiki.com/manuc66/LexiSharp)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

**Search and retrieval for .NET — BM25, rank fusion and reranking in composable pipelines.**

In-memory inverted index, four ranking strategies and their BM25 variants, rank fusion,
reranking, IR metrics and end-to-end search traces. The core references **no NuGet package at
all** (BCL only). PostgreSQL, ASP.NET Core and MessagePack are separate, optional packages, and
your models stay in your application behind a seam you implement.

- **Nothing to host.** No vector database, no embedding API, no native library.
- **Explainable ranking.** Every stage writes a `SearchTrace` (score in/out); `Explain` breaks a
  scorer down to its per-term contributions.
- **Composition, not configuration.** Index, scorer and engine are separate interfaces; hybrid
  retrieval and reranking are decorators over the same `ITextSearchEngine`.
- **Measured, not asserted.** The plain BM25 scorer is checked against published BEIR figures and
  re-checked by a workflow on every relevant push and weekly.

📖 **[Documentation →](https://manuc66.github.io/LexiSharp/)** — guide, reference, and every
measurement with the command that reproduces it.

## Quick start

```bash
dotnet add package LexiSharp
```

```csharp
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;

ITextSearchEngine engine = new RankedTextSearchEngine(
    new InMemoryTextIndex(), new Bm25Scorer());

engine.Index(new[]
{
    new SearchDocument("1", "The search engine uses BM25 to rank the results"),
    new SearchDocument("2", "TF-IDF is a classic method of textual search"),
    new SearchDocument("3", "Italian cuisine is renowned in Rome"),
});

foreach (var r in engine.Search("textual search"))
    Console.WriteLine($"{r.DocumentId} - {r.Score:0.###}: {r.Document.Text}");
```

Hybrid retrieval and reranking are stages wrapping each other — see
[pipelines](docs/pipelines.md) and [getting started](docs/getting-started.md).

## Does it work?

nDCG@10 on three public BEIR corpora, with analysis, BM25 parameters and metric convention
aligned to the published figures:

| Corpus | LexiSharp | Published |
|---|---:|---:|
| NFCorpus | 0.3218 | 0.3218 |
| SciFact | 0.6789 | 0.6789 |
| ArguAna | 0.3970 | 0.3970 |

Point estimates; the harness also reports paired-bootstrap 95 % CIs (`--bootstrap`, 10 000
resamples, Holm correction) so a reader can tell whether a gap is real or noise — on a
323/300/1 406-query corpus the IC of the difference between two systems typically spans
±0.005 to ±0.01. Under the library's own default analysis and parameters the same scorer reads
0.308 / 0.662 / 0.320 — the difference is configuration, not ranking. Corpora are
md5-verified; numbers are pinned and re-checked by the `Pinned reference` workflow.

Full tables, CIs, backends and reproducibility:
[evaluation →](docs/evaluation.md).

## See it running

```bash
dotnet run --project samples/LexiSharp.Demo    # → http://localhost:5000
dotnet run --project samples/LexiSharp.RagDemo # folder → chunk → search → rerank → packed context, in the terminal
```

Five retrieval strategies over one corpus, compared live — BM25, corpus-derived semantic
expansion, dense hashing embeddings, RRF fusion and a term-overlap rerank — with per-lane
latency, highlighting and a click-through "why did this rank here?" panel. No model, no external
service.

![Demo screenshot](https://raw.githubusercontent.com/manuc66/LexiSharp/main/docs/images/demo.png)

`--corpus nfcorpus|scifact|arguana` runs the same lanes over a BEIR corpus. Details:
[getting started →](docs/getting-started.md#reference-demo-sampleslexisharpdemo).
`LexiSharp.RagDemo` is the same ideas as a console pipeline over a folder of your own markdown
notes, ending in a budgeted, citable context — details in its
[README](https://github.com/manuc66/LexiSharp/tree/main/samples/LexiSharp.RagDemo).

## Packages

| Package | What it adds |
|---|---|
| `LexiSharp` | Core: index, scorers, fusion, reranking, metrics, traces — no dependencies |
| `LexiSharp.Postgres` | tsvector · BM25 without an extension · pgvector · sparsevec · pg_trgm · pg_search (Tantivy) BM25 |
| `LexiSharp.Onnx` | Local ONNX embeddings and cross-encoder reranking (no model shipped) |
| `LexiSharp.StaticEmbeddings` | Model2Vec static embeddings in pure managed code — BCL tokenizer, safetensors reader, mean pooling, WASM-safe (no model shipped) |
| `LexiSharp.MessagePack` | Binary persistence for the in-memory index |
| `LexiSharp.AspNetCore` | `GET`/`POST /search` and `GET`/`POST /context` minimal-API endpoints over `LexiSharpIndex<T>` |
| `LexiSharp.VectorData` | `Microsoft.Extensions.VectorData` adapter: `VectorStore` / `VectorStoreCollection` over `LexiSharpIndex<T>` with dense, BM25 and RRF hybrid search |
| `LexiSharp.OfficeIMO` | Document loader backed by OfficeIMO.Reader: PDF, Word, Excel, PowerPoint, OpenDocument, ebooks, email, HTML and more into cited chunks |
| `LexiSharp.Cli` | `dotnet tool`: workspace code and document search (`--documents`), persistent sync/watch store, dual-level MCP (`lexisharp mcp`) with cited `context`, benchmark configs |

Text analysis (lexical similarity, keyword extraction, Naive Bayes, decision tree, ensemble,
linear classifier): [text analysis →](docs/text-analysis.md).

## Limits (short version)

- **net10.0**, **1.0.0**: the public API is stable within a major version. Breaking changes
  require a major release, additions are minor and fixes are patches. Pin a major version and
  read the [changelog](CHANGELOG.md).
- ArguAna reads 0.3970 against 0.3970 published, equal to four decimals on a run file read by
  `trec_eval`; the 0.4005 an earlier version reported was the same ranking under the engine's own
  tie-break inside an exact score tie. An earlier ArguAna figure was withdrawn and is not
  reproducible by any code path.
- Not every engine/scorer/reranker/merger combination is tested; treat unusual pairings as
  supported but unproven until tested on your data.
- The stock-PostgreSQL BM25 re-ranks a bounded candidate pool (1,000 by default): the pool bounds
  recall, and on SciFact it costs 0.10 nDCG@10 against the exact ranking. `CandidatePool = 0`
  removes the bound. The rare-term gate is on by default and is what makes the path usable: it
  reads ~59 ms p50 on a 5,000-document corpus with 13-term queries, against ~265 ms with the gate
  off. It is a recall bound — a document holding none of the query's rare terms cannot be returned
  — measured on two scientific corpora and FiQA, where the default budget costs ~0.014 nDCG@10;
  `--backend-gate-budget` is the lever there. The ParadeDB engine needs `pg_search`, which no
  major managed service lets you install; the `tsvector`, BM25 and `pg_trgm` engines do not.
- SQL backends are measured on ranking for the engines that rank on their own; sparse and fuzzy
  engines are covered by integration tests only.

Full list with measurements: [scope and limits →](docs/reference.md#scope-and-limits).

## Development

```bash
dotnet build LexiSharp.slnx
dotnet test tests/LexiSharp.Tests
dotnet run --project bench/LexiSharp.Eval -c Release -- --verify-reference   # quality gate
```

The retrieval quality gate replays every pinned configuration on the three BEIR corpora and exits
non-zero on drift (downloads corpora on first run). Benchmarks and the behavioural gate:
[reference →](docs/reference.md#building--testing),
[benchmarks →](docs/benchmarks.md).

## License

MIT — see [LICENSE](LICENSE). The ParadeDB `pg_search` extension used by the BM25 backend is
licensed separately, under AGPL-3.