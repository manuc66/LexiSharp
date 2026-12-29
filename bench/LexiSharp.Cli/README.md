# LexiSharp.Cli

A .NET tool for [LexiSharp](https://www.nuget.org/packages/LexiSharp/): search a corpus from the
terminal, keep it on disk, and measure a retrieval configuration.

```bash
dotnet tool install -g LexiSharp.Cli
```

## Search a directory

```bash
lexisharp search --query "rank fusion"          # the current directory
lexisharp search ./docs --query "rank fusion"   # one you name
lexisharp search ./docs --query "rank fusion" --model ./models/potion-base-8M  # + static embeddings
```

The directory is scanned and indexed in memory, then searched; nothing is written. A workspace
scan reads Markdown, plain text and common source files, honors the root `.gitignore` and
`.git/info/exclude`, and skips build/dependency directories (`--exclude <dir>` and
`--no-default-excludes` override that list). Files are ranked at file level with metadata fields
`path`, `language`, `is_test`, `line_start`, `line_end`; the workspace code profile defaults to
BM25+ with `is_test=true` files damped by 0.75 (`--test-boost 1.0` disables). Pass `--documents`
to also extract PDF, Word, Excel, PowerPoint, OpenDocument, ebook, email, HTML, CSV and other
document formats through OfficeIMO.Reader; document chunks carry `format`, `chunk_index`,
`chunk_start`, `chunk_length`, and whichever locations were recovered (`page`, `sheet`, `range`,
`slide`, `heading`). Files that cannot be parsed are reported on stderr and skipped. `--analyzer
default|english` picks the tokenizer. With `--model <dir>` the folder scan is also embedded with
a local Model2Vec checkpoint; `--mode` picks the lane: `hybrid` (default with a model) fuses BM25
and static embeddings by reciprocal rank fusion, `dense` uses the static embeddings alone, and
`lexical` stays BM25 only. Without a model only `lexical` is available. `--model` is refused
against a segment store, which holds no document text to embed.

Hits are printed for a terminal, and a corpus is not trusted to be the terminal's author: control
and format characters in a document's text, in its id, and in the query are removed before the line
is written. A file carrying `ESC[2J` — or a right-to-left override — no longer reaches the screen as
a command or as text that shows something other than what it says. The words stay; the characters
with no visible glyph do not. `segment search --json` is unchanged: that file is for a machine, and
the serializer escapes it.

When the directory holds a store, the store is searched instead of the files: the directory
itself if it is a store, else its `.lexisharp` subdirectory. The store records the analyzer it was
built with, so `--analyzer` is refused against one rather than silently reading a different index.

## Keep the corpus on disk

```bash
lexisharp segment build  ./docs                    # into ./.lexisharp
lexisharp segment build  ./docs --store ./index    # or wherever you like
lexisharp segment search ./index --query "bm25"
lexisharp segment info   ./index                   # counts, without searching
```

`segment add`, `segment remove --id <doc-id>` and `segment commit` change an existing store. The
segments outlive the process, so a restart does not re-tokenize the corpus.

For a code workspace, `segment build ./src --workspace` indexes chunked files with the code
chunker; `segment sync ./index --corpus ./src` diffs documents and incrementally adds, updates
or tombstones only what changed, and `segment watch ./index --corpus ./src` applies that sync
automatically on filesystem changes (debounced) until Ctrl+C. `--commit` compacts after a sync.
Add `--documents` to `build`, `add`, `sync` or `watch` to extract supported documents as well;
the manifest records the choice so later syncs keep loading them.

## Serve a corpus over MCP

```bash
lexisharp mcp ./docs                                  # lexical only (BM25)
lexisharp mcp ./docs --documents                      # + PDF/Office/email documents
lexisharp mcp ./docs --model ./models/potion-base-8M  # hybrid: BM25 + static embeddings
lexisharp mcp ./docs --watch                          # reload when the corpus changes
```

`lexisharp mcp` speaks Model Context Protocol over stdin/stdout (newline-delimited JSON-RPC
2.0); diagnostics go to stderr. Add `--watch` to apply incremental updates when the corpus changes:
on a folder it maintains a persistent store in `<dir>/.lexisharp` with a file signature cache
(mtime + size + periodic content hash), so only changed files are read and parsed, and a periodic
scan catches events lost by the filesystem watcher; on a store built by `segment build` and kept
current by `segment watch`, it watches `store.json` and consumes versioned id deltas left in
`delta.json` by `segment sync`. With `--model`, vectors are reused across restarts and syncs from
`embeddings.bin` (signature- and store-version-checked, orphans dropped). Only added, changed or removed documents
are re-indexed. `watch.lock` serializes store access across processes, so several MCP servers or
an external `segment watch` can share one store. A failed sync keeps serving the last good index
and retries. On a workspace it uses a dual-level index: `search` ranks
whole files (with `path`/`language`/`is_test`/line metadata and the code profile), while
`context` selects matching chunks inside those top files and returns cited passages
(`source`/`start`/`length`) under a character budget in one call. It exposes `search` (BM25+,
or hybrid RRF when `--model` is given; lexical mode supports filters, structured `where`,
sorting, cursors, `distinct` and facets), `context` (cited passages packed under a character
budget in one call, with optional `filter`/`where`), `fetch`, `explain` (per-term BM25 and
per-lane contributions), `facets`, `facet_values`, `stats`, and — with a model — `similar` over
the dense lane. `--model` takes a Model2Vec checkpoint folder (`config.json`,
`tokenizer.json`/`vocab.txt`, `model.safetensors`); `--top-k` sets the default result count
(1–100, default 10), `--analyzer default|english` picks the lexical tokenizer, `--test-boost
<factor>` overrides the workspace 0.75 test-file damping, and `--log <path>` appends one JSON
line per tool call (tool, arguments, duration_ms, result_count, is_error). Point an MCP client's
server command at `lexisharp` with arguments `["mcp", "./docs"]`.

## Measure a configuration

`benchmark` runs one or more configurations over a corpus with labelled queries and prints nDCG,
MAP, MRR and recall; `diff` compares two of them query by query, and `baseline` / `verify` record
and replay a run so that a change in the ranking is a reviewable diff. `score-run` scores a TREC
run file from another system (PyTerrier, Anserini, `trec_eval`, ...) with the same metrics and the
reader tie-break (`trec_eval`'s score-descending, document-id-descending rule).

```bash
lexisharp benchmark ./corpus --queries queries.json --qrels qrels.tsv --configs bm25,hybrid
lexisharp diff ./corpus --queries queries.json --qrels qrels.tsv --baseline bm25 --candidate hybrid
lexisharp score-run external.trec --queries queries.json --qrels qrels.tsv --top-k 10
```

`--queries` takes a JSON object `{"id": "text"}` or a TSV `id<TAB>text`; `--qrels` takes a TSV of
`qid<TAB>docid[<TAB>grade]` or the standard four-column TREC qrels `qid iteration docid grade`
(whitespace-separated; iteration ignored, negative grades non-relevant). `--configs` also accepts `static` (dense retrieval with a static
Model2Vec provider) and `hybrid-static` (BM25 + that provider by reciprocal rank fusion); both take
the checkpoint directory through `--model <dir>`. `benchmark --workspace` evaluates a code
workspace at file level; `--exclude`/`--no-default-excludes` configure its skip list,
`--chunked` adds chunk-to-source collapsing for chunk-level retrieval, and `--test-boost`
damps test files. `--onnx-model <dir>` enables `onnx-dense` and `hybrid-onnx` through
`LexiSharp.Onnx`, and `--cross-encoder <dir>` enables `bm25-rerank`, `bm25+-rerank` and
`hybrid-onnx-rerank` (plus `--onnx-seq`, `--rerank-top`). `benchmark --configs bm25 --run
out.trec` writes the selected configuration's ranking as a TREC run file, readable by
`trec_eval`, PyTerrier or `lexisharp score-run`. `lexisharp benchmark --help` lists every option
and every configuration name.

## Source and documentation

- [The library](https://github.com/manuc66/LexiSharp)
- [Documentation](https://manuc66.github.io/LexiSharp/)
- [Evaluation harness and metrics](https://github.com/manuc66/LexiSharp/blob/main/docs/evaluation.md)

MIT.
