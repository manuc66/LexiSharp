---
title: Microsoft.Extensions.VectorData adapter
nav_order: 19
description: >-
  LexiSharp.VectorData: a Microsoft.Extensions.VectorData VectorStore and VectorStoreCollection
  over an in-process LexiSharp index, with dense search, BM25 lexical search and RRF hybrid search.
---

# Microsoft.Extensions.VectorData adapter

`LexiSharp.VectorData` is an optional integration package that implements
`Microsoft.Extensions.VectorData.Abstractions` 11.1 over a LexiSharp index. It is a separate
package; the core `LexiSharp` package has no dependency on VectorData or Microsoft.Extensions.AI.

Install it beside the core package:

```bash
dotnet add package LexiSharp.VectorData
```

## Store and collection

`LexiSharpVectorStore` is the `VectorStore`; its collections are
`LexiSharpVectorStoreCollection<TKey, TRecord>`. The store keeps collections in process for its
lifetime. An optional `IEmbeddingGenerator<string, Embedding<float>>` generates vectors for
records whose vector property is empty and embeds text queries:

```csharp
using LexiSharp.VectorData;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;

var store = new LexiSharpVectorStore(embeddingGenerator);
var collection = store.GetCollection<string, Article>("articles");

await collection.EnsureCollectionExistsAsync();
await collection.UpsertAsync(article);

Article? record = await collection.GetAsync(
    article.Id,
    new RecordRetrievalOptions { IncludeVectors = true });

await foreach (VectorSearchResult<Article> hit in collection.SearchAsync(
    "neural search",
    top: 5,
    new VectorSearchOptions<Article> { Filter = a => a.Category == "article" }))
{
    Console.WriteLine($"{hit.Record.Id}: {hit.Score:0.###}");
}
```

The embedding generator can also be supplied per collection through
`VectorStoreCollectionDefinition.EmbeddingGenerator`.

### Record mapping

| VectorData | LexiSharp |
|---|---|
| `[VectorStoreKey]` | record id (converted to invariant string) |
| `[VectorStoreData]` | metadata fields on `SearchDocument.Fields` |
| `[VectorStoreData(IsFullTextIndexed = true)]` | full-text property indexed for BM25 hybrid search |
| `[VectorStoreVector(dimensions)]` | dense vector (supplied or generated) |
| `VectorStoreCollectionDefinition` | same mapping without attributes, including dynamic `Dictionary<string, object?>` collections |

Vector properties accept `ReadOnlyMemory<float>`, `Memory<float>`, `float[]`,
`IReadOnlyList<float>`, `IEnumerable<float>` or `Embedding<float>`. A record without a
full-text attribute falls back to all string data properties; if several string properties are
present, hybrid search needs `AdditionalProperty` to select one (exactly one full-text property
is required otherwise).

`GetAsync`, `SearchAsync` and `HybridSearchAsync` return clones; vectors are cleared unless
`IncludeVectors` is `true`.

### Retrieval

- **Filtered retrieval** — `GetAsync(Expression<Func<TRecord, bool>> filter, top, options)` is
  translated through `FilterExpression.For<TRecord>` and supports `&&`, `||`, `!`, comparisons,
  null checks, string/collection `Contains` and `Any`, with `Skip`, `OrderBy` (ascending or
  descending) and `IncludeVectors`.
- **Dense search** — `SearchAsync` accepts a float vector or a string (with an embedding
  generator). All `DistanceFunction` values map to their similarity or distance score; similarity
  scores sort descending, distance scores ascending. `Filter`, `Skip`, `IncludeVectors` and
  `ScoreThreshold` (higher than threshold for similarity, lower than threshold for distance) are
  honored. Use `VectorProperty` when a record declares several vector properties.
- **Hybrid search** — `IKeywordHybridSearchable<TRecord>.HybridSearchAsync` combines dense vector
  similarity and lexical BM25 (full-text properties via `TextFields`, default `Bm25FScorer`) with
  reciprocal rank fusion. Pass `Filter`, `Skip`, `IncludeVectors`, `ScoreThreshold` (applied to
  the fused RRF score), `VectorProperty` and `AdditionalProperty` as needed.
- **Collections** — `CollectionExistsAsync`, `EnsureCollectionExistsAsync`,
  `EnsureCollectionDeletedAsync`, `ListCollectionNamesAsync` and `Dispose` manage the store and
  collections.

## Limits

- Records live in memory for the lifetime of the `LexiSharpVectorStore`; there is no persistence
  across processes.
- Record mapping uses reflection, so the package is not claimed to be Native AOT compatible.
- Vector similarity is exact linear scan over the stored vectors; there is no approximate
  nearest-neighbour index.
