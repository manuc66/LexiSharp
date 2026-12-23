# LexiSharp WASM demo

A minimal Blazor WebAssembly proof that the BCL-only core of LexiSharp runs in the browser:
BM25 indexing and search happen entirely client-side, with no server API, and an optional
Model2Vec checkpoint (`LexiSharp.StaticEmbeddings`) can be loaded and executed in the tab as well.

```bash
dotnet run --project samples/LexiSharp.WasmDemo
```

The page indexes the demo corpus in memory and searches it with `RankedTextSearchEngine` and
`Bm25Scorer`; "similar" uses the precomputed vectors in `wwwroot/embeddings.json`.

## Loading a Model2Vec checkpoint in the tab

No checkpoint ships with the repository. The panel has two pinned Hugging Face buttons:

- **Load potion-base-8M from Hugging Face** (`/?model=hf`) downloads `minishlab/potion-base-8M`
  at commit `bf8b056651a2c21b8d2565580b8569da283cab23` (~29 MiB).
- **Load blink-multilingual-64M-int8 from Hugging Face** (`/?model=hf-multilingual`) downloads
  `minishlab/blink-multilingual-64M-int8` at commit
  `6221f95907a4522e78e9e7663ec65bf86edcffa7` (~72 MiB).

Both fetch `config.json`, `tokenizer.json` and `model.safetensors` directly from Hugging Face's
CORS-enabled CDN into the tab, with streaming progress, and cache the bytes in the browser's
Cache Storage for later visits. The first parse also caches a binary tokenizer snapshot and the
WebCrypto-computed embedding signature, so later visits skip both the JSON vocabulary parse and
the managed SHA-256 over the weights. The status line shows the measured download size, download
time, parse time and corpus-embedding time.

A local checkpoint folder can also be served: copy a Model2Vec folder (for example
`minishlab/potion-base-8M`) under

```text
samples/LexiSharp.WasmDemo/wwwroot/models/potion-base-8M/
```

(the folder is git-ignored) and open `/?model=models/potion-base-8M`. The same three files can be
picked from disk in the panel, which needs no hosting setup. In every case the page loads the files
with `StaticEmbeddingModel.FromBytes`, embeds the corpus in the tab and switches to the `dense` and
`hybrid` (BM25 + static RRF) retrieval lanes; `lexical` stays available.

The corpus adds six French, German, Spanish, Italian and Portuguese documents from
`wwwroot/multilingual-corpus.json` next to the English documents, with matching query chips; the
precomputed `embeddings.json` still covers the 26 English documents, while a loaded checkpoint
embeds all 32. Without a model (no button click, `?model`, or picked files) the demo is unchanged:
BM25 over the 32 documents plus the precomputed vectors, with no model downloaded, loaded or
executed.

## Scope

This proof covers the search path only. The server demo (`samples/LexiSharp.Demo`) also
exercises classification, segment storage, persistence and the optional packages. Browser
constraints mean the following are intentionally absent here:

- PostgreSQL / ParadeDB backends
- ONNX Runtime
- the segment store (it needs a writable file system)
- ASP.NET Core hosting endpoints
