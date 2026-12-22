# LexiSharp.RagDemo — a model-free RAG path over a folder of notes

One runnable pipeline, folder to packed context, with every stage behind its seam:

```text
MarkdownLoader.LoadDirectory(notes/)
  -> DocumentChunking.ToSearchDocuments(documents, chunker)   (SentenceTextChunker)
  -> retrieve over chunks: BM25 (RankedTextSearchEngine), dense vectors
     (InMemoryVectorSearchEngine), or both fused (HybridTextSearchEngine, RRF)
  -> MMR diversity rerank (MaximalMarginalRelevanceReranker over hashing vectors)
  -> pack under a character budget (ContextPacker)
     and, for comparison, expanded to parents (ParentExpandingContextPacker)
```

No download and no network by default: retrieval is BM25, the MMR vectors come from the
deterministic `HashingEmbeddingProvider`, and budgets are character counts. Pass `--model <dir>`
with a local Model2Vec checkpoint to switch both retrieval and the MMR vectors to
`LexiSharp.StaticEmbeddings`: `--mode hybrid` (the default with a model) fuses BM25 and the dense
Cosine lane by Reciprocal Rank Fusion, `--mode dense` uses the embeddings alone, and `--mode
lexical` keeps BM25 only. Pure managed code, still no network. Swap any stage behind its interface
(`ITextChunker`, `IEmbeddingProvider`, `IContextPacker`) for a real one — your chunker, your
embedder, your token counter as `Measure`, your generation model after the pack.

## Run it

```bash
dotnet run --project samples/LexiSharp.RagDemo
```

With no arguments it loads the bundled `notes/` (three markdown files with front matter),
chunks them, and runs three demo queries. For each query it prints the ranked chunk hits and
the same hits packed two ways under the same budget — chunk passages with character-span
citations, and parent documents expanded from the sample's own ledger — so the
precision-for-context trade is visible in one screen of output.

```bash
dotnet run --project samples/LexiSharp.RagDemo -- --dir ./my-notes --query "pump vibration"
dotnet run --project samples/LexiSharp.RagDemo -- --budget 300 --chunk-budget 80 --query "mulch"
```

- `--dir <path>` — folder of `.md`/`.markdown`/`.mdx` files (hidden paths skipped, ids are
  forward-slash relative paths).
- `--query <text>` — repeatable; defaults to three queries over the bundled notes.
- `--budget <characters>` — packing budget (default 600).
- `--chunk-budget <characters>` — `SentenceTextChunker` budget (default 160).
- `--model <dir>` — Model2Vec checkpoint folder for retrieval and the MMR vectors; omitted, the
  deterministic hashing embedder is used and retrieval stays lexical.
- `--mode lexical|dense|hybrid` — retrieval lane: BM25, static embeddings alone, or BM25 + static
  embeddings by RRF. Defaults to `lexical` without `--model` and `hybrid` with it; `dense` and
  `hybrid` require `--model`.

## Reading the stages

`Program.cs` is the sample: argument validation first (fail before indexing, as the web demo
does), then the five stages in order, each a few lines and commented where it swaps. The
chunking stage stamps every chunk document with `source`, `chunk_index`, `chunk_start` and
`chunk_length`, which is what makes the printed citations possible; the expansion stage reads
`source` back through the caller-held ledger — the library keeps no document store of its own.

The guides argue the stages; this sample only wires them:

- [Chunking loaded documents](../../docs/indexing.md#chunking-loaded-documents)
- [Packing ranked hits into a context budget](../../docs/pipelines.md#packing-ranked-hits-into-a-context-budget)
- [Retrieve small, pack big](../../docs/pipelines.md#retrieve-small-pack-big)
