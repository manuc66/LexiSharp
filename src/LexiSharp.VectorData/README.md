# LexiSharp.VectorData

`Microsoft.Extensions.VectorData` adapter for LexiSharp: `LexiSharpVectorStore` and
`LexiSharpVectorStoreCollection<TKey, TRecord>` over `LexiSharpIndex<TRecord>`.

```csharp
using LexiSharp.VectorData;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;

var store = new LexiSharpVectorStore(embeddingGenerator);
var collection = store.GetCollection<string, Article>("articles");

await collection.EnsureCollectionExistsAsync();
await collection.UpsertAsync(article);

await foreach (var hit in collection.SearchAsync(
    "neural search",
    top: 5,
    new VectorSearchOptions<Article> { Filter = a => a.Kind == "article" }))
{
    Console.WriteLine($"{hit.Record.Id}: {hit.Score:0.###}");
}
```

Records are mapped with `[VectorStoreKey]`, `[VectorStoreData]` and `[VectorStoreVector]`.
Vectors can be supplied on the record (`ReadOnlyMemory<float>`, `float[]`, `Memory<float>` or
`Embedding<float>`) or generated from the text property through the configured
`IEmbeddingGenerator<string, Embedding<float>>`. The same collection answers lexical BM25
searches (useful through `HybridSearchAsync`) and fuses dense + lexical results with reciprocal
rank fusion. Filters written as `Expression<Func<TRecord, bool>>` are translated through
`FilterExpression.For<TRecord>` (comparisons, `&&`/`||`/`!`, null checks, `Contains`, `Any`).

This package is reflection-based for record mapping and is not marked AOT-compatible.
