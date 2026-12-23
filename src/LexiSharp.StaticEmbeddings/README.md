# LexiSharp.StaticEmbeddings

Model2Vec static embeddings for LexiSharp in pure managed code — no native library, no GPU, no
network service, and no model shipped in the package.

```bash
dotnet add package LexiSharp.StaticEmbeddings
```

## What it does

A Model2Vec checkpoint maps words to a small embedding matrix and encodes a text as the mean of
its token vectors. That is cheap enough to run inline in a .NET process (or in WebAssembly) and
gives semantic similarity without loading a transformer. This package reads the checkpoint and
implements the seams the core already defines:

| Type | Implements | Use |
|---|---|---|
| `StaticEmbeddingModel` | `IEmbeddingProvider`, `IBatchEmbeddingProvider`, `ITokenEmbeddingProvider`, `IEmbeddingSignatureProvider` | Dense retrieval, MMR, MaxSim, `lexisharp mcp --model` |
| `StaticEmbeddingTokenizer` | — | Hugging Face `tokenizer.json` pipelines (WordPiece, WordLevel, Unigram) or a `vocab.txt` fallback |
| `StaticEmbeddingModelOptions` | — | Override `normalize` / `max_length` from `config.json` |

Supported checkpoint data: `model.safetensors` with `embeddings` in `F32`, `F16` or `I8`, optional
`weights` (`F32`/`F16`/`F64`) and `mapping` (`I64`/`I32`); `config.json` (`normalize`, `max_length`);
`tokenizer.json` with `BertNormalizer`, `Sequence`, `Precompiled`, `Replace`, `Strip`, `Lowercase`
and Unicode normalizers; `BertPreTokenizer`, `Whitespace`, `WhitespaceSplit`, `Metaspace`,
`FixedLength` and `Sequence` pre-tokenizers; `WordPiece`, `WordLevel` and `Unigram` models with
`added_tokens` (`single_word`, `lstrip`, `rstrip`, `normalized`); or a `vocab.txt` fallback.
`F16` and `I8` embedding matrices stay compact in memory (2 and 1 byte per value) and are widened
per token when pooled. The standard `tokenizer.json` layout is parsed with `Utf8JsonReader`
directly from UTF-8, with frozen Unicode category tables matching `tokenizers` 0.21.4, and the
Unigram trie is built without per-token byte arrays.

## Usage

```csharp
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.StaticEmbeddings;

var model = new StaticEmbeddingModel("models/potion-base-8M");

ITextSearchEngine dense = new InMemoryVectorSearchEngine(model);
dense.Add(new SearchDocument("doc-1", "oauth access token renewal"));

var results = dense.Search("refresh credentials");
```

### Loading a checkpoint without a file system (WebAssembly)

A WebAssembly tab cannot read a checkpoint directory: fetch or read the files yourself and load
the model from their bytes.

```csharp
using System.Text;
using LexiSharp.StaticEmbeddings;

byte[] weights = await http.GetByteArrayAsync("models/potion-base-8M/model.safetensors");
byte[] config = await http.GetByteArrayAsync("models/potion-base-8M/config.json");
byte[] tokenizerJson = await http.GetByteArrayAsync("models/potion-base-8M/tokenizer.json");

var tokenizer = StaticEmbeddingTokenizer.FromJson(Encoding.UTF8.GetString(tokenizerJson));
var model = StaticEmbeddingModel.FromBytes(weights, config, tokenizer);
```

`FromBytes` produces the same properties, embeddings and `EmbeddingSignature` as a directory load
of the same files. Use `StaticEmbeddingTokenizer.FromVocabulary` for a `vocab.txt` checkpoint.
`samples/LexiSharp.WasmDemo` does exactly this behind its Hugging Face button / `?model=hf`, a
served `?model=<dir>` folder and a file picker.

The tokenizer follows the Model2Vec reference pipeline: added tokens matched before and after
normalization, the checkpoint's normalizer and pre-tokenizer chain, its model (greedy WordPiece,
whole-piece WordLevel or Unigram Viterbi with unknown-score and byte fallback), the reference
character pre-truncation rule, token truncation and removal of unknown tokens. That covers the
English `potion-base-8M` BERT WordPiece checkpoints and multilingual checkpoints such as
`potion-multilingual-128M` (SentencePiece precompiled normalizer, metaspace and Unigram) or
`blink-multilingual-64M` (BERT WordPiece with fixed-length pre-tokenization and added tokens);
sparse `shimmer` checkpoints are not dense Model2Vec matrices and are not loaded. Pooling averages
the per-token vectors (optionally scaled by `weights`, remapped by `mapping`), divides by the
token count and L2-normalizes when `normalize` is enabled. Embeddings match Model2Vec's reference
output within floating-point tolerance.

The package uses only the BCL and `LexiSharp`, carries `IsAotCompatible`, and is safe for
WebAssembly. No model is bundled — download a Model2Vec checkpoint (for example
`minishlab/potion-base-8M`, MIT) into a local folder and pass that folder to the constructor.

MIT.
