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

No checkpoint ships with the repository. To run real static embeddings in the browser, copy a
Model2Vec checkpoint folder (for example `minishlab/potion-base-8M`: `config.json`,
`tokenizer.json` or `vocab.txt`, `model.safetensors`) under

```text
samples/LexiSharp.WasmDemo/wwwroot/models/potion-base-8M/
```

(the folder is git-ignored) and open `/?model=models/potion-base-8M`. The page fetches the files,
loads them with `StaticEmbeddingModel.FromBytes`, embeds the corpus in the tab and switches to the
`dense` and `hybrid` (BM25 + static RRF) retrieval lanes; `lexical` stays available. The same
three files can be picked from disk in the panel on the page, which needs no hosting setup.

Without `?model` or picked files the demo is unchanged: BM25 plus the precomputed
`embeddings.json` vectors, with no model downloaded, loaded or executed.

## Scope

This proof covers the search path only. The server demo (`samples/LexiSharp.Demo`) also
exercises classification, segment storage, persistence and the optional packages. Browser
constraints mean the following are intentionally absent here:

- PostgreSQL / ParadeDB backends
- ONNX Runtime
- the segment store (it needs a writable file system)
- ASP.NET Core hosting endpoints
