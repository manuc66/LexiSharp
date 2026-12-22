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
| `StaticEmbeddingTokenizer` | — | BERT WordPiece tokenization from `tokenizer.json` or `vocab.txt` |
| `StaticEmbeddingModelOptions` | — | Override `normalize` / `max_length` from `config.json` |

Supported checkpoint data: `model.safetensors` with `embeddings` in `F32`, `F16` or `I8`, optional
`weights` (`F32`/`F16`) and `mapping` (`I64`/`I32`); `config.json` (`normalize`, `max_length`);
`tokenizer.json` with `BertNormalizer`, `BertPreTokenizer` and `WordPiece`, or a `vocab.txt`
fallback.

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

The tokenizer follows the Model2Vec reference pipeline: literal added special tokens, BERT
normalization (control removal, CJK spacing, lowercasing and diacritic stripping), whitespace and
punctuation pre-tokenization, greedy WordPiece, the reference character pre-truncation rule,
token truncation and removal of unknown tokens. Pooling averages the per-token vectors
(optionally scaled by `weights`, remapped by `mapping`), divides by the token count and
L2-normalizes when `normalize` is enabled. Embeddings match Model2Vec's reference output within
floating-point tolerance.

The package uses only the BCL and `LexiSharp`, carries `IsAotCompatible`, and is safe for
WebAssembly. No model is bundled — download a Model2Vec checkpoint (for example
`minishlab/potion-base-8M`, MIT) into a local folder and pass that folder to the constructor.

MIT.
