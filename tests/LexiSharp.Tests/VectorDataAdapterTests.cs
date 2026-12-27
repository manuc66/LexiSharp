using System.Runtime.CompilerServices;
using LexiSharp.VectorData;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.VectorData;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Exercises the Microsoft.Extensions.VectorData adapter over LexiSharp: attribute mapping,
/// CRUD, dense/lexical/hybrid search, filters, collections and lifecycle.
/// </summary>
public sealed class VectorDataAdapterTests
{
    private static ReadOnlyMemory<float> Vec(params float[] values) => new(values);

    private sealed class Article
    {
        [VectorStoreKey]
        public string Id { get; set; } = string.Empty;

        [VectorStoreData(IsFullTextIndexed = true)]
        public string Title { get; set; } = string.Empty;

        [VectorStoreData]
        public string Category { get; set; } = string.Empty;

        [VectorStoreData]
        public int Year { get; set; }

        [VectorStoreData]
        public string[] Tags { get; set; } = [];

        [VectorStoreVector(3)]
        public ReadOnlyMemory<float> Vector { get; set; }
    }

    private sealed class MultiVectorRecord
    {
        [VectorStoreKey]
        public string Id { get; set; } = string.Empty;

        [VectorStoreData(IsFullTextIndexed = true)]
        public string Text { get; set; } = string.Empty;

        [VectorStoreVector(2)]
        public float[]? TextVector { get; set; }

        [VectorStoreVector(2, DistanceFunction = DistanceFunction.CosineDistance)]
        public ReadOnlyMemory<float> ImageVector { get; set; }
    }

    private sealed class TwoTextFieldsRecord
    {
        [VectorStoreKey]
        public string Id { get; set; } = string.Empty;

        [VectorStoreData(IsFullTextIndexed = true)]
        public string Title { get; set; } = string.Empty;

        [VectorStoreData(IsFullTextIndexed = true)]
        public string Body { get; set; } = string.Empty;

        [VectorStoreVector(2)]
        public ReadOnlyMemory<float> Vector { get; set; }
    }

    private sealed class DotProductRecord
    {
        [VectorStoreKey]
        public int Id { get; set; }

        [VectorStoreData(IsFullTextIndexed = true)]
        public string Text { get; set; } = string.Empty;

        [VectorStoreVector(2, DistanceFunction = DistanceFunction.DotProductSimilarity)]
        public ReadOnlyMemory<float> Vector { get; set; }
    }

    private sealed class EuclideanRecord
    {
        [VectorStoreKey]
        public string Id { get; set; } = string.Empty;

        [VectorStoreData(IsFullTextIndexed = true)]
        public string Text { get; set; } = string.Empty;

        [VectorStoreVector(2, DistanceFunction = DistanceFunction.EuclideanDistance)]
        public ReadOnlyMemory<float> Vector { get; set; }
    }

    private sealed class EmbeddingRecord
    {
        [VectorStoreKey]
        public string Id { get; set; } = string.Empty;

        [VectorStoreData(IsFullTextIndexed = true)]
        public string Text { get; set; } = string.Empty;

        [VectorStoreVector(2)]
        public Embedding<float>? Vector { get; set; }
    }

    private sealed class NoKeyRecord
    {
        [VectorStoreData]
        public string Text { get; set; } = string.Empty;

        [VectorStoreVector(2)]
        public ReadOnlyMemory<float> Vector { get; set; }
    }

    private sealed class NoVectorRecord
    {
        [VectorStoreKey]
        public string Id { get; set; } = string.Empty;

        [VectorStoreData]
        public string Text { get; set; } = string.Empty;
    }

    private sealed class ScalarVectorRecord
    {
        [VectorStoreKey]
        public string Id { get; set; } = string.Empty;

        [VectorStoreData]
        public string Text { get; set; } = string.Empty;

        [VectorStoreVector(2)]
        public string BadVector { get; set; } = string.Empty;
    }

    private sealed class FakeEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly Func<string, ReadOnlyMemory<float>> _map;

        public FakeEmbeddingGenerator(Func<string, ReadOnlyMemory<float>> map) => _map = map;

        public int Calls { get; private set; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> inputs,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var embeddings = new GeneratedEmbeddings<Embedding<float>>();

            foreach (string input in inputs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Calls++;
                embeddings.Add(new Embedding<float>(_map(input)));
            }

            return Task.FromResult(embeddings);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    private static Article[] SampleArticles() =>
    [
        new Article
        {
            Id = "a",
            Title = "Neural search engines",
            Category = "article",
            Year = 2024,
            Tags = ["nlp", "search"],
            Vector = Vec(1, 0, 0),
        },
        new Article
        {
            Id = "b",
            Title = "Cooking pasta at home",
            Category = "recipe",
            Year = 2022,
            Tags = ["food"],
            Vector = Vec(0, 1, 0),
        },
        new Article
        {
            Id = "c",
            Title = "Search ranking with BM25",
            Category = "article",
            Year = 2025,
            Tags = ["search", "ranking"],
            Vector = Vec(0.8f, 0.6f, 0),
        },
    ];

    [Fact]
    public async Task UpsertGetReplaceAndDelete_RoundTripRecordsAndVectors()
    {
        using var store = new LexiSharpVectorStore();
        LexiSharpVectorStoreCollection<string, Article> collection = store.GetCollection<string, Article>("articles");
        Assert.Equal("articles", collection.Name);

        foreach (Article article in SampleArticles())
            await collection.UpsertAsync(article);

        Article? withoutVector = await collection.GetAsync("a");
        Assert.NotNull(withoutVector);
        Assert.Equal("Neural search engines", withoutVector.Title);
        Assert.Equal("article", withoutVector.Category);
        Assert.Equal(2024, withoutVector.Year);
        Assert.Equal(["nlp", "search"], withoutVector.Tags);
        Assert.True(withoutVector.Vector.IsEmpty);

        Article? withVector = await collection.GetAsync("a", new RecordRetrievalOptions { IncludeVectors = true });
        Assert.NotNull(withVector);
        Assert.Equal(Vec(1, 0, 0), withVector.Vector);

        Assert.Null(await collection.GetAsync("missing"));

        var batch = new List<Article>();

        await foreach (Article item in collection.GetAsync(["c", "missing", "a"]))
            batch.Add(item);

        Assert.Equal(["c", "a"], batch.Select(item => item.Id));
        Assert.All(batch, item => Assert.True(item.Vector.IsEmpty));

        var replacement = new Article
        {
            Id = "a",
            Title = "Neural search engines, second edition",
            Category = "book",
            Year = 2026,
            Tags = ["nlp"],
            Vector = Vec(0, 0, 1),
        };
        await collection.UpsertAsync(replacement);

        Article? replaced = await collection.GetAsync("a", new RecordRetrievalOptions { IncludeVectors = true });
        Assert.Equal("Neural search engines, second edition", replaced!.Title);
        Assert.Equal(Vec(0, 0, 1), replaced.Vector);

        await collection.DeleteAsync("b");
        Assert.Null(await collection.GetAsync("b"));
        await collection.DeleteAsync("does-not-exist");

        await collection.DeleteAsync(["a", "missing", "c"]);
        Assert.Null(await collection.GetAsync("a"));
        Assert.Null(await collection.GetAsync("c"));
    }

    [Fact]
    public async Task BatchUpsert_AndDynamicCollection_Work()
    {
        using var store = new LexiSharpVectorStore();
        LexiSharpVectorStoreCollection<string, Article> collection = store.GetCollection<string, Article>("batch");
        await collection.UpsertAsync(SampleArticles());
        Assert.Equal(3, await CountAsync(collection.GetAsync(article => article.Category != "none", int.MaxValue)));

        var definition = new VectorStoreCollectionDefinition
        {
            Properties =
            {
                new VectorStoreKeyProperty("id", typeof(string)),
                new VectorStoreDataProperty("kind", typeof(string)) { IsFullTextIndexed = true },
                new VectorStoreDataProperty("rank", typeof(int)),
                new VectorStoreVectorProperty("embedding", typeof(ReadOnlyMemory<float>), 2),
            },
        };

        LexiSharpVectorStoreCollection<object, Dictionary<string, object?>> dynamic =
            store.GetDynamicCollection("dynamic", definition);

        await dynamic.UpsertAsync(new Dictionary<string, object?>
        {
            ["id"] = "d1",
            ["kind"] = "alpha",
            ["rank"] = 7,
            ["embedding"] = Vec(1, 0),
        });
        await dynamic.UpsertAsync(new Dictionary<string, object?>
        {
            ["id"] = "d2",
            ["kind"] = "beta",
            ["rank"] = 3,
            ["embedding"] = Vec(0, 1),
        });

        Dictionary<string, object?>? record = await dynamic.GetAsync("d1", new RecordRetrievalOptions { IncludeVectors = true });
        Assert.NotNull(record);
        Assert.Equal("alpha", record["kind"]);
        Assert.Equal(7, record["rank"]);
        Assert.Equal(Vec(1, 0), Assert.IsAssignableFrom<ReadOnlyMemory<float>>(record["embedding"]));

        List<VectorSearchResult<Dictionary<string, object?>>> hits = [];
        await foreach (VectorSearchResult<Dictionary<string, object?>> hit in dynamic.SearchAsync(
            Vec(1, 0),
            2,
            new VectorSearchOptions<Dictionary<string, object?>> { IncludeVectors = true }))
        {
            hits.Add(hit);
        }

        Assert.Equal(["d1", "d2"], hits.Select(hit => (string)hit.Record["id"]!));
        Assert.Equal(1d, hits[0].Score!.Value, 5);
        Assert.True(hits[0].Record.ContainsKey("embedding"));
    }

    private static async Task<int> CountAsync<T>(IAsyncEnumerable<T> source)
    {
        int count = 0;

        await foreach (T _ in source)
            count++;

        return count;
    }

    [Fact]
    public async Task DenseSearch_OrdersByCosineSimilarityHonorsOptionsAndClearsVectors()
    {
        using var store = new LexiSharpVectorStore();
        LexiSharpVectorStoreCollection<string, Article> collection = store.GetCollection<string, Article>("dense");
        await collection.UpsertAsync(SampleArticles());

        List<VectorSearchResult<Article>> hits = [];
        await foreach (VectorSearchResult<Article> hit in collection.SearchAsync(Vec(1, 0, 0), 10))
            hits.Add(hit);

        Assert.Equal(["a", "c", "b"], hits.Select(hit => hit.Record.Id));
        Assert.Equal(1d, hits[0].Score!.Value, 5);
        Assert.Equal(0.8d, hits[1].Score!.Value, 5);
        Assert.Equal(0d, hits[2].Score!.Value, 5);
        Assert.All(hits, hit => Assert.True(hit.Record.Vector.IsEmpty));

        List<VectorSearchResult<Article>> withVectors = [];
        await foreach (VectorSearchResult<Article> hit in collection.SearchAsync(
            Vec(1, 0, 0),
            1,
            new VectorSearchOptions<Article> { IncludeVectors = true }))
        {
            withVectors.Add(hit);
        }

        VectorSearchResult<Article> only = Assert.Single(withVectors);
        Assert.Equal("a", only.Record.Id);
        Assert.Equal(Vec(1, 0, 0), only.Record.Vector);

        var skipped = new List<string>();
        await foreach (VectorSearchResult<Article> hit in collection.SearchAsync(
            Vec(1, 0, 0),
            1,
            new VectorSearchOptions<Article> { Skip = 1 }))
        {
            skipped.Add(hit.Record.Id);
        }

        Assert.Equal(["c"], skipped);

        var filtered = new List<string>();
        await foreach (VectorSearchResult<Article> hit in collection.SearchAsync(
            Vec(1, 0, 0),
            10,
            new VectorSearchOptions<Article> { Filter = article => article.Category == "article" && article.Year > 2024 }))
        {
            filtered.Add(hit.Record.Id);
        }

        Assert.Equal(["c"], filtered);

        var thresholded = new List<string>();
        await foreach (VectorSearchResult<Article> hit in collection.SearchAsync(
            Vec(1, 0, 0),
            10,
            new VectorSearchOptions<Article> { ScoreThreshold = 0.5 }))
        {
            thresholded.Add(hit.Record.Id);
        }

        Assert.Equal(["a", "c"], thresholded);

        Assert.Empty(await CollectAsync(collection.SearchAsync(Vec(1, 0, 0), 0)));
    }

    private static async Task<List<T>> CollectAsync<T>(IAsyncEnumerable<T> source)
    {
        var items = new List<T>();

        await foreach (T item in source)
            items.Add(item);

        return items;
    }

    [Fact]
    public async Task DenseSearch_SupportsVectorPropertySelectionAndDistanceFunctions()
    {
        using var store = new LexiSharpVectorStore();
        LexiSharpVectorStoreCollection<string, MultiVectorRecord> multi =
            store.GetCollection<string, MultiVectorRecord>("multi");
        await multi.UpsertAsync(new MultiVectorRecord
        {
            Id = "one",
            Text = "one",
            TextVector = [1, 0],
            ImageVector = Vec(0, 1),
        });
        await multi.UpsertAsync(new MultiVectorRecord
        {
            Id = "two",
            Text = "two",
            TextVector = [0, 1],
            ImageVector = Vec(1, 0),
        });

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(multi.SearchAsync(Vec(1, 0), 1)));

        var textHits = await CollectAsync(multi.SearchAsync(
            Vec(1, 0),
            2,
            new VectorSearchOptions<MultiVectorRecord>
            {
                VectorProperty = record => record.TextVector!,
                IncludeVectors = true,
            }));

        Assert.Equal(["one", "two"], textHits.Select(hit => hit.Record.Id));
        Assert.Equal(new[] { 1f, 0f }, textHits[0].Record.TextVector!);

        var imageHits = await CollectAsync(multi.SearchAsync(
            Vec(1, 0),
            2,
            new VectorSearchOptions<MultiVectorRecord> { VectorProperty = record => record.ImageVector }));

        Assert.Equal(["two", "one"], imageHits.Select(hit => hit.Record.Id));
        Assert.Equal(0d, imageHits[0].Score!.Value, 5);
        Assert.Equal(1d, imageHits[1].Score!.Value, 5);

        var imageWithoutVectors = await CollectAsync(multi.SearchAsync(
            Vec(1, 0),
            1,
            new VectorSearchOptions<MultiVectorRecord> { VectorProperty = record => record.ImageVector }));
        Assert.Null(imageWithoutVectors[0].Record.TextVector);

        LexiSharpVectorStoreCollection<int, DotProductRecord> dot =
            store.GetCollection<int, DotProductRecord>("dot");
        await dot.UpsertAsync(new DotProductRecord { Id = 1, Text = "one", Vector = Vec(1, 2) });
        await dot.UpsertAsync(new DotProductRecord { Id = 2, Text = "two", Vector = Vec(1, 1) });

        var dotHits = await CollectAsync(dot.SearchAsync(Vec(1, 1), 2));
        Assert.Equal([1, 2], dotHits.Select(hit => hit.Record.Id));
        Assert.Equal(3d, dotHits[0].Score!.Value, 5);

        var dotThreshold = await CollectAsync(dot.SearchAsync(
            Vec(1, 1),
            2,
            new VectorSearchOptions<DotProductRecord> { ScoreThreshold = 2.5 }));
        Assert.Single(dotThreshold);

        LexiSharpVectorStoreCollection<string, EuclideanRecord> euclid =
            store.GetCollection<string, EuclideanRecord>("euclid");
        await euclid.UpsertAsync(new EuclideanRecord { Id = "near", Text = "near", Vector = Vec(1, 0) });
        await euclid.UpsertAsync(new EuclideanRecord { Id = "far", Text = "far", Vector = Vec(3, 0) });

        var euclidHits = await CollectAsync(euclid.SearchAsync(Vec(1, 0), 2));
        Assert.Equal(["near", "far"], euclidHits.Select(hit => hit.Record.Id));
        Assert.Equal(0d, euclidHits[0].Score!.Value, 5);
        Assert.Equal(2d, euclidHits[1].Score!.Value, 5);

        var euclidThreshold = await CollectAsync(euclid.SearchAsync(
            Vec(1, 0),
            2,
            new VectorSearchOptions<EuclideanRecord> { ScoreThreshold = 1 }));
        Assert.Single(euclidThreshold);
        Assert.Equal("near", euclidThreshold[0].Record.Id);
    }

    [Fact]
    public async Task FilteredGet_HonorsFilterTopSkipOrderByAndIncludeVectors()
    {
        using var store = new LexiSharpVectorStore();
        LexiSharpVectorStoreCollection<string, Article> collection = store.GetCollection<string, Article>("filtered");
        await collection.UpsertAsync(SampleArticles());

        var all = await CollectAsync(collection.GetAsync(
            article => article.Category == "article",
            int.MaxValue));
        Assert.Equal(["a", "c"], all.Select(item => item.Id));

        var tagged = await CollectAsync(collection.GetAsync(
            article => article.Tags.Contains("search"),
            10));
        Assert.Equal(["a", "c"], tagged.Select(item => item.Id));
        Assert.All(tagged, item => Assert.True(item.Vector.IsEmpty));

        var anyTag = await CollectAsync(collection.GetAsync(
            article => article.Tags.Any(tag => tag == "ranking"),
            10));
        Assert.Equal(["c"], anyTag.Select(item => item.Id));

        var recent = await CollectAsync(collection.GetAsync(
            article => article.Year > 2023 && article.Category != "recipe",
            10,
            new FilteredRecordRetrievalOptions<Article>
            {
                OrderBy = order => order.Descending(article => article.Year),
                IncludeVectors = true,
            }));

        Assert.Equal(["c", "a"], recent.Select(item => item.Id));
        Assert.All(recent, item => Assert.False(item.Vector.IsEmpty));

        var paged = await CollectAsync(collection.GetAsync(
            article => article.Category != "none",
            10,
            new FilteredRecordRetrievalOptions<Article>
            {
                Skip = 1,
                OrderBy = order => order.Ascending(article => article.Year),
            }));

        Assert.Equal(["a", "c"], paged.Select(item => item.Id));

        Assert.Empty(await CollectAsync(collection.GetAsync(article => true, 0)));
        Assert.Empty(await CollectAsync(collection.GetAsync(article => true, 10, new FilteredRecordRetrievalOptions<Article> { Skip = 100 })));
    }

    [Fact]
    public async Task EmbeddingGenerator_GeneratesMissingVectorsAndTextQueries()
    {
        var generator = new FakeEmbeddingGenerator(text => text.Contains("neural", StringComparison.OrdinalIgnoreCase)
            ? Vec(1, 0, 0)
            : text.Contains("cooking", StringComparison.OrdinalIgnoreCase)
                ? Vec(0, 1, 0)
                : Vec(0, 0, 1));

        using var store = new LexiSharpVectorStore(generator);
        LexiSharpVectorStoreCollection<string, Article> collection = store.GetCollection<string, Article>("embedded");

        await collection.UpsertAsync(new Article { Id = "a", Title = "Neural search", Category = "article" });
        int callsAfterUpsert = generator.Calls;
        Assert.Equal(1, callsAfterUpsert);

        Article? stored = await collection.GetAsync("a", new RecordRetrievalOptions { IncludeVectors = true });
        Assert.Equal(Vec(1, 0, 0), stored!.Vector);

        var hits = await CollectAsync(collection.SearchAsync("porridge", 5));
        Assert.Equal(["a"], hits.Select(hit => hit.Record.Id));
        Assert.Equal(callsAfterUpsert + 1, generator.Calls);

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await CollectAsync(collection.SearchAsync(123, 1)));

        Assert.Single(hits);
    }

    [Fact]
    public async Task HybridSearch_FusesLexicalAndDenseAndHonorsOptions()
    {
        using var store = new LexiSharpVectorStore();
        LexiSharpVectorStoreCollection<string, Article> collection = store.GetCollection<string, Article>("hybrid");
        await collection.UpsertAsync(new Article
        {
            Id = "dense-only",
            Title = "Unrelated heading",
            Category = "article",
            Vector = Vec(1, 0, 0),
        });
        await collection.UpsertAsync(new Article
        {
            Id = "lexical-only",
            Title = "neural search engines",
            Category = "article",
            Vector = Vec(0, 1, 0),
        });
        await collection.UpsertAsync(new Article
        {
            Id = "both",
            Title = "neural search engines",
            Category = "book",
            Vector = Vec(1, 0, 0),
        });

        var hits = await CollectAsync(collection.HybridSearchAsync(Vec(1, 0, 0), ["neural"], 2));
        Assert.Equal(["both", "dense-only"], hits.Select(hit => hit.Record.Id));
        Assert.True(hits[0].Score > hits[1].Score);

        var filtered = await CollectAsync(collection.HybridSearchAsync(
            Vec(1, 0, 0),
            ["neural"],
            10,
            new HybridSearchOptions<Article> { Filter = article => article.Category == "article" }));
        Assert.Equal(["dense-only", "lexical-only"], filtered.Select(hit => hit.Record.Id).Order());

        var skipped = await CollectAsync(collection.HybridSearchAsync(
            Vec(1, 0, 0),
            ["neural"],
            1,
            new HybridSearchOptions<Article> { Skip = 1 }));
        Assert.Equal(["dense-only"], skipped.Select(hit => hit.Record.Id));

        var thresholded = await CollectAsync(collection.HybridSearchAsync(
            Vec(1, 0, 0),
            ["neural"],
            10,
            new HybridSearchOptions<Article> { ScoreThreshold = 0.0325 }));
        Assert.Equal(["both"], thresholded.Select(hit => hit.Record.Id));

        Assert.Empty(await CollectAsync(collection.HybridSearchAsync(Vec(1, 0, 0), ["neural"], 0)));

        IKeywordHybridSearchable<Article> searchable = collection;
        var viaInterface = await CollectAsync(searchable.HybridSearchAsync(Vec(1, 0, 0), ["neural"], 10));
        Assert.Equal(3, viaInterface.Count);
    }

    [Fact]
    public async Task HybridSearch_RequiresAndAppliesAdditionalPropertyWhenMultipleTextFields()
    {
        using var store = new LexiSharpVectorStore();
        LexiSharpVectorStoreCollection<string, TwoTextFieldsRecord> collection =
            store.GetCollection<string, TwoTextFieldsRecord>("two-fields");

        await collection.UpsertAsync(new TwoTextFieldsRecord
        {
            Id = "title-hit",
            Title = "neural search",
            Body = "cooking",
            Vector = Vec(0, 1),
        });
        await collection.UpsertAsync(new TwoTextFieldsRecord
        {
            Id = "body-hit",
            Title = "cooking",
            Body = "neural search",
            Vector = Vec(0, 1),
        });

        IAsyncEnumerable<VectorSearchResult<TwoTextFieldsRecord>> withoutField =
            collection.HybridSearchAsync(Vec(1, 0), ["neural"], 10);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(withoutField));

        var titleHits = await CollectAsync(collection.HybridSearchAsync(
            Vec(1, 0),
            ["neural"],
            10,
            new HybridSearchOptions<TwoTextFieldsRecord> { AdditionalProperty = record => record.Title }));
        Assert.Equal("title-hit", titleHits[0].Record.Id);
        Assert.True(titleHits[0].Score > titleHits[1].Score);

        var bodyHits = await CollectAsync(collection.HybridSearchAsync(
            Vec(1, 0),
            ["neural"],
            10,
            new HybridSearchOptions<TwoTextFieldsRecord> { AdditionalProperty = record => record.Body }));
        Assert.Equal("body-hit", bodyHits[0].Record.Id);
        Assert.True(bodyHits[0].Score > bodyHits[1].Score);

        IAsyncEnumerable<VectorSearchResult<TwoTextFieldsRecord>> invalidProperty =
            collection.HybridSearchAsync(
                Vec(1, 0),
                ["neural"],
                10,
                new HybridSearchOptions<TwoTextFieldsRecord> { AdditionalProperty = record => record.Vector });
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(invalidProperty));
    }

    [Fact]
    public async Task HybridSearch_WithTextInputUsesEmbeddingGeneratorAndKeywords()
    {
        var generator = new FakeEmbeddingGenerator(_ => Vec(1, 0, 0));
        using var store = new LexiSharpVectorStore(generator);
        LexiSharpVectorStoreCollection<string, Article> collection = store.GetCollection<string, Article>("hybrid-text");
        await collection.UpsertAsync(new Article { Id = "a", Title = "neural", Vector = Vec(1, 0, 0) });
        await collection.UpsertAsync(new Article { Id = "b", Title = "pasta", Vector = Vec(0, 1, 0) });

        var hits = await CollectAsync(collection.HybridSearchAsync("pasta", ["neural"], 10));
        Assert.Equal(["a", "b"], hits.Select(hit => hit.Record.Id));
        Assert.Equal(1, generator.Calls);
    }

    [Fact]
    public async Task Collections_LifecycleExistsListAndDispose()
    {
        using var store = new LexiSharpVectorStore();
        Assert.False(await store.CollectionExistsAsync("c1"));

        LexiSharpVectorStoreCollection<string, Article> first = store.GetCollection<string, Article>("c1");
        Assert.Same(first, store.GetCollection<string, Article>("c1"));
        Assert.False(await first.CollectionExistsAsync());
        Assert.Empty(await CollectAsync(store.ListCollectionNamesAsync()));

        await first.EnsureCollectionExistsAsync();
        Assert.True(await first.CollectionExistsAsync());
        Assert.True(await store.CollectionExistsAsync("c1"));
        Assert.Equal(["c1"], await CollectAsync(store.ListCollectionNamesAsync()));

        await first.UpsertAsync(new Article { Id = "a", Title = "x", Vector = Vec(1, 0, 0) });
        await first.EnsureCollectionDeletedAsync();
        Assert.False(await first.CollectionExistsAsync());
        Assert.False(await store.CollectionExistsAsync("c1"));
        Assert.Null(await first.GetAsync("a"));

        await first.UpsertAsync(new Article { Id = "b", Title = "y", Vector = Vec(0, 1, 0) });
        Assert.True(await store.CollectionExistsAsync("c1"));
        await store.EnsureCollectionDeletedAsync("c1");
        Assert.False(await store.CollectionExistsAsync("c1"));

        LexiSharpVectorStoreCollection<string, Article> fresh = store.GetCollection<string, Article>("c1");
        Assert.NotSame(first, fresh);
        Assert.False(await fresh.CollectionExistsAsync());
        Assert.Null(await fresh.GetAsync("b"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first.CollectionExistsAsync());

        Assert.Throws<InvalidOperationException>(() => store.GetCollection<string, TwoTextFieldsRecord>("c1"));

        first.Dispose();
        first.Dispose();

        store.Dispose();
        Assert.Throws<ObjectDisposedException>(() => store.GetCollection<string, Article>("c1"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => store.CollectionExistsAsync("c1"));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await CollectAsync(store.ListCollectionNamesAsync()));
    }

    [Fact]
    public async Task CollectionDefinitionEmbeddingGeneratorAndVectorPropertyTypes()
    {
        var generator = new FakeEmbeddingGenerator(_ => Vec(1, 0));
        using var store = new LexiSharpVectorStore();
        var definition = new VectorStoreCollectionDefinition { EmbeddingGenerator = generator };

        LexiSharpVectorStoreCollection<string, MultiVectorRecord> multi =
            store.GetCollection<string, MultiVectorRecord>("generated-multi", definition);
        await multi.UpsertAsync(new MultiVectorRecord { Id = "m", Text = "generated text" });
        Assert.Equal(2, generator.Calls);

        MultiVectorRecord? stored = await multi.GetAsync(
            "m",
            new RecordRetrievalOptions { IncludeVectors = true });
        Assert.NotNull(stored);
        Assert.Equal(new[] { 1f, 0f }, stored.TextVector);
        Assert.Equal(Vec(1, 0), stored.ImageVector);

        var hits = await CollectAsync(multi.SearchAsync(
            Vec(1, 0),
            1,
            new VectorSearchOptions<MultiVectorRecord>
            {
                VectorProperty = record => record.TextVector!,
                IncludeVectors = true,
            }));
        Assert.Equal(new[] { 1f, 0f }, hits[0].Record.TextVector);

        LexiSharpVectorStoreCollection<string, EmbeddingRecord> embeddings =
            store.GetCollection<string, EmbeddingRecord>("embedding-records");
        await embeddings.UpsertAsync(new EmbeddingRecord
        {
            Id = "e",
            Text = "text",
            Vector = new Embedding<float>(Vec(0, 1)),
        });

        EmbeddingRecord? without = await embeddings.GetAsync("e");
        Assert.Null(without!.Vector);

        EmbeddingRecord? with = await embeddings.GetAsync(
            "e",
            new RecordRetrievalOptions { IncludeVectors = true });
        Assert.Equal(Vec(0, 1), with!.Vector!.Vector);

        var embeddingHits = await CollectAsync(embeddings.SearchAsync(
            new Embedding<float>(Vec(0, 1)),
            1,
            new VectorSearchOptions<EmbeddingRecord> { IncludeVectors = true }));
        Assert.Equal("e", embeddingHits[0].Record.Id);
        Assert.Equal(Vec(0, 1), embeddingHits[0].Record.Vector!.Vector);
    }

    [Fact]
    public async Task GetServiceReturnsStoreCollectionAndEmbeddingGenerator()
    {
        var generator = new FakeEmbeddingGenerator(_ => Vec(1, 0, 0));
        using var store = new LexiSharpVectorStore(generator);
        LexiSharpVectorStoreCollection<string, Article> collection = store.GetCollection<string, Article>("services");

        Assert.Same(store, store.GetService(typeof(LexiSharpVectorStore)));
        Assert.Same(store, store.GetService(typeof(VectorStore)));
        Assert.Same(generator, store.GetService(typeof(IEmbeddingGenerator<string, Embedding<float>>)));
        Assert.Null(store.GetService(typeof(string)));

        Assert.Same(collection, collection.GetService(typeof(LexiSharpVectorStoreCollection<string, Article>)));
        Assert.Same(collection, collection.GetService(typeof(VectorStoreCollection<string, Article>)));
        Assert.Same(generator, collection.GetService(typeof(IEmbeddingGenerator<string, Embedding<float>>)));
        Assert.Null(collection.GetService(typeof(string)));
        Assert.Throws<ArgumentNullException>(() => collection.GetService(null!));
        Assert.Throws<ArgumentNullException>(() => store.GetService(null!));
    }

    [Fact]
    public async Task StoredRecordsAreSnapshotsAndDisposedHandlesCanBeReplaced()
    {
        using var store = new LexiSharpVectorStore();
        LexiSharpVectorStoreCollection<string, Article> collection = store.GetCollection<string, Article>("snapshots");
        var article = new Article { Id = "a", Title = "original", Category = "article", Vector = Vec(1, 0, 0) };
        await collection.UpsertAsync(article);

        article.Title = "mutated after upsert";
        Article? stored = await collection.GetAsync("a");
        Assert.Equal("original", stored!.Title);

        stored.Title = "mutated read";
        Article? reread = await collection.GetAsync("a");
        Assert.Equal("original", reread!.Title);

        collection.Dispose();
        LexiSharpVectorStoreCollection<string, Article> replacement =
            store.GetCollection<string, Article>("snapshots");
        Assert.NotSame(collection, replacement);
        Assert.Null(await replacement.GetAsync("a"));
        Assert.False(await replacement.CollectionExistsAsync());
    }

    [Fact]
    public async Task SchemaValidation_RejectsMissingKeyOrVectorAndInvalidAttributes()
    {
        using var store = new LexiSharpVectorStore();
        Assert.Throws<InvalidOperationException>(() => store.GetCollection<string, NoKeyRecord>("no-key"));
        Assert.Throws<InvalidOperationException>(() => store.GetCollection<string, NoVectorRecord>("no-vector"));
        Assert.Throws<InvalidOperationException>(() => store.GetDynamicCollection("no-definition"));

        var scalar = store.GetCollection<string, ScalarVectorRecord>("scalar");
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await scalar.UpsertAsync(new ScalarVectorRecord { Id = "x", Text = "x", BadVector = "not a vector" }));
    }

    [Fact]
    public async Task Validation_RejectsBadVectorsInputsAndArguments()
    {
        using var store = new LexiSharpVectorStore();
        LexiSharpVectorStoreCollection<string, Article> collection = store.GetCollection<string, Article>("validation");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await collection.UpsertAsync(new Article { Id = "bad-dims", Title = "x", Vector = Vec(1, 0) }));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await collection.UpsertAsync(new Article { Id = "nan", Title = "x", Vector = Vec(float.NaN, 0, 0) }));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await collection.UpsertAsync(new Article { Id = "missing", Title = "no vector" }));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await collection.UpsertAsync((Article)null!));

        await collection.UpsertAsync(new Article { Id = "good", Title = "good", Vector = Vec(1, 0, 0) });

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(collection.SearchAsync(Vec(1, 0), 1)));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(collection.SearchAsync(Vec(float.NaN, 0, 0), 1)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await CollectAsync(collection.SearchAsync(Vec(1, 0, 0), -1)));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(collection.SearchAsync("text", 1)));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CollectAsync(collection.HybridSearchAsync(Vec(1, 0, 0), ["neural"], 1, new HybridSearchOptions<Article> { AdditionalProperty = record => record.Vector })));
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await collection.GetAsync((string)null!));
    }
}
