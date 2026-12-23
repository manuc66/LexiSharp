---
title: In-browser demo (WASM)
nav_order: 16
# The BCL-only demo is deployed at /wasm/ by .github/workflows/docs.yml. This
# page embeds it, so it cannot live at the same path: `permalink: pretty` would
# otherwise give the page /wasm/ from its filename and the copy would overwrite
# it (or, before the workflow was fixed, fail to write there at all).
permalink: /wasm-demo/
description: >-
  LexiSharp's BCL-only core compiled to WebAssembly: BM25 search runs entirely
  in the browser, with no server and no uploaded documents.
---

# In-browser demo (WASM)

The core of LexiSharp is BCL-only, so it compiles to WebAssembly. This page hosts a small
proof: an in-memory inverted index, BM25 and a cosine comparison run **entirely in the
browser**, with no search API and no document leaving the tab. The corpus and the document
vectors are static files, and the page says which is which.

[Open the in-browser demo]({{ site.baseurl }}/wasm/){: .btn .btn-primary }

<iframe
  src="{{ site.baseurl }}/wasm/"
  title="LexiSharp in-browser search"
  style="width:100%; height:760px; border:1px solid #d6dbe3; border-radius:12px; margin-top:16px;"
  loading="lazy"></iframe>

## What it covers

- `InMemoryTextIndex` and `RankedTextSearchEngine`
- BM25 scoring
- the demo's 32-document corpus (26 English documents plus 6 multilingual examples), fetched once from static JSON files and indexed in the tab
- "similar documents" over precomputed embeddings, ranked by cosine in the tab
- `Explain` — the engine's own term-by-term BM25 breakdown behind "why" on every result
- optionally, a Model2Vec checkpoint loaded and executed with `LexiSharp.StaticEmbeddings` in the
  tab, adding `dense` and `hybrid` (BM25 + static RRF) retrieval and live "similar" vectors

## What is precomputed, and what is not

Two files are fetched once and then used locally:

| File | Produced by | Runs in the tab |
|---|---|---|
| `corpus.json` | `samples/LexiSharp.Demo/corpus.json` — embedded by the server demo, copied to `wwwroot` for the browser | BM25 indexing and search |
| `multilingual-corpus.json` | six French/German/Spanish/Italian/Portuguese documents in the WASM demo | trying the multilingual checkpoint in the tab |
| `embeddings.json` | `scripts/generate-embeddings.py`, with **BAAI/bge-small-en-v1.5** (MIT, 384 dimensions) | loading the vectors and computing cosine |

By default the embedding model is **not** downloaded, loaded or executed by the page. The vectors
were computed offline, once, and the "similar" panel names the model next to the results. That is
the honest boundary of the default page: BM25 works for any query, while "similar documents" is
limited to the 26 documents whose vectors were generated.

### Loading a checkpoint in the tab

No checkpoint ships with this site. The page's panel has two pinned Hugging Face buttons:
**Load potion-base-8M from Hugging Face** (`/wasm/?model=hf`) downloads `minishlab/potion-base-8M`
at commit `bf8b056651a2c21b8d2565580b8569da283cab23`, and **Load blink-multilingual-64M-int8 from
Hugging Face** (`/wasm/?model=hf-multilingual`) downloads `minishlab/blink-multilingual-64M-int8`
at commit `6221f95907a4522e78e9e7663ec65bf86edcffa7`. Hugging Face serves the files with CORS
headers, so the ~29 MiB English checkpoint or the ~72 MiB multilingual one reaches the browser from
its CDN without a LexiSharp server in between; pinning the commits keeps the bytes, and the
`EmbeddingSignature`, stable across visits. Downloads stream with visible progress and are stored
in the browser's Cache Storage, so a later visit reads them from the cache; served folders stream
with progress too.

A Model2Vec folder (`config.json`, `tokenizer.json` or `vocab.txt`, `model.safetensors`) can also
be deployed under `/wasm/models/` and opened as `/wasm/?model=models/<name>`, or the same files can
be picked from disk in the page's panel. The same loader handles the multilingual tokenizer
pipelines (Unigram, WordLevel, metaspace and precompiled normalizers) for served or picked
checkpoints as well. In every case the tab reads the bytes, builds the tokenizer and calls
`StaticEmbeddingModel.FromBytes`, then tokenizes, pools and compares vectors itself: the corpus is
embedded in the tab, the precomputed "similar" vectors are replaced with live ones, and the
`dense` and `hybrid` retrieval lanes join BM25. The status line reports the measured download
size, download time, parse time and corpus-embedding time of the visit, with MiB units. Both
checkpoints are opt-in downloads rather than the default.

In a local headless Chromium run on 2026-12-23, `/wasm/?model=hf` fetched 29.5 MiB in 2.4 s, parsed
the checkpoint in 1.5 s and embedded the then-26 documents in 31 ms. On the same day,
`/wasm/?model=hf-multilingual` with the 32-document corpus fetched 72.1 MiB (network-dependent;
between 6.5 s and 16.5 s across local runs), reported parse stages (`Parsing tokenizer…`,
`Loading weights…`) and, on a fresh profile, parsed the checkpoint in **1.7 s** and embedded the 32
documents in 51 ms. A second visit read the cached 72.1 MiB, decoded the cached parsed-tokenizer
snapshot and cached WebCrypto signature, parsed in **10.9 ms**, embedded the 32 documents in 35 ms
and finished end to end in **2.3 s** including framework load. The browser computes the exact
`safetensors` SHA-256 portion of the `EmbeddingSignature` with `crypto.subtle.digest` over the
cached Blob, and caches the binary tokenizer snapshot produced by the first parse. The int8
weights stay compact in the tab instead of being widened to a 244 MiB float array, and the
safetensors buffer is read in place rather than copied. The corpus's accented documents also
exercise the browser normalization fallback in the core tokenizer, since Blazor WebAssembly does
not provide `string.Normalize`. Those figures describe those runs (the page prints its own live
timings), not a spec.

## What it does not cover

- the segment store (it needs a writable file system)
- PostgreSQL / ParadeDB backends
- ONNX Runtime
- embedding without supplying a checkpoint: the default page runs BM25 and cosine over precomputed
  vectors, no model
- ASP.NET Core hosting
- the classification and evaluation panels of the server demo

The server demo in `samples/LexiSharp.Demo` remains the full showcase.
