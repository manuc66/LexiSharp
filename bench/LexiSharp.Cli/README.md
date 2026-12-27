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

The directory is scanned and indexed in memory, then searched; nothing is written. Text files and
Markdown are read, and `--analyzer default|english` picks the tokenizer. With `--model <dir>` the
folder scan is also embedded with a local Model2Vec checkpoint; `--mode` picks the lane: `hybrid`
(default with a model) fuses BM25 and static embeddings by reciprocal rank fusion, `dense` uses the
static embeddings alone, and `lexical` stays BM25 only. Without a model only `lexical` is
available. `--model` is refused against a segment store, which holds no document text to embed.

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

## Serve a corpus over MCP

```bash
lexisharp mcp ./docs                                  # lexical only (BM25)
lexisharp mcp ./docs --model ./models/potion-base-8M  # hybrid: BM25 + static embeddings
```

`lexisharp mcp` speaks Model Context Protocol over stdin/stdout (newline-delimited JSON-RPC
2.0); diagnostics go to stderr. It exposes `search` (BM25, or hybrid RRF when `--model` is
given; lexical mode supports filters, structured `where`, sorting, cursors, `distinct` and
facets), `context` (cited passages packed under a character budget in one call, with optional
`filter`/`where`), `fetch`,
`explain` (per-term BM25 and per-lane contributions), `facets`, `facet_values`, `stats`, and —
with a model — `similar` over the dense lane. `--model` takes a Model2Vec checkpoint folder
(`config.json`, `tokenizer.json`/`vocab.txt`, `model.safetensors`); `--top-k` sets the default
result count (1–100, default 10) and `--analyzer default|english` picks the lexical tokenizer.
Point an MCP client's server command at `lexisharp` with arguments `["mcp", "./docs"]`.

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
the checkpoint directory through `--model <dir>`. `benchmark --configs bm25 --run out.trec` writes
the selected configuration's ranking as a TREC run file, readable by `trec_eval`, PyTerrier or
`lexisharp score-run`. `lexisharp benchmark --help` lists every option and every configuration name.

## Source and documentation

- [The library](https://github.com/manuc66/LexiSharp)
- [Documentation](https://manuc66.github.io/LexiSharp/)
- [Evaluation harness and metrics](https://github.com/manuc66/LexiSharp/blob/main/docs/evaluation.md)

MIT.
