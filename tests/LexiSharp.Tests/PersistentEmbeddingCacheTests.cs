using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LexiSharp.Core;
using LexiSharp.Onnx;
using Xunit;

namespace LexiSharp.Tests;

public class PersistentEmbeddingCacheTests
{
    [Fact]
    public void SetTextEmbedding_IsServedByTryGetWithoutTheProvider()
    {
        var provider = new CountingProvider(4);
        string path = TempPath();

        try
        {
            using var cache = new PersistentEmbeddingCache(path, provider);
            cache.SetTextEmbedding("hello", EmbeddingUse.Passage, new float[] { 1, 0, 0, 0 });

            Assert.True(cache.TryGetTextEmbedding("hello", EmbeddingUse.Passage, out ReadOnlyMemory<float> vector));
            Assert.Equal(new[] { 1f, 0f, 0f, 0f }, vector.ToArray());
            Assert.Equal(0, provider.Calls);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TryGetTextEmbedding_DoesNotComputeAMissingText()
    {
        var provider = new CountingProvider(4);
        string path = TempPath();

        try
        {
            using var cache = new PersistentEmbeddingCache(path, provider);
            Assert.False(cache.TryGetTextEmbedding("missing", EmbeddingUse.Passage, out ReadOnlyMemory<float> vector));
            Assert.True(vector.IsEmpty);
            Assert.Equal(0, provider.Calls);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SetTextEmbedding_IsPersistedForTheNextCacheInstance()
    {
        var provider = new CountingProvider(4);
        string path = TempPath();

        try
        {
            using (var cache = new PersistentEmbeddingCache(path, provider))
            {
                cache.SetTextEmbedding("hello", EmbeddingUse.Passage, new float[] { 0, 1, 0, 0 });
            }

            using var reopened = new PersistentEmbeddingCache(path, provider);
            Assert.True(reopened.TryGetTextEmbedding("hello", EmbeddingUse.Passage, out ReadOnlyMemory<float> vector));
            Assert.Equal(new[] { 0f, 1f, 0f, 0f }, vector.ToArray());
            Assert.Equal(0, provider.Calls);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SetTextEmbedding_IsUsedByGetTextEmbeddingAsync()
    {
        var provider = new CountingProvider(4);
        string path = TempPath();

        try
        {
            using var cache = new PersistentEmbeddingCache(path, provider);
            cache.SetTextEmbedding("hello", EmbeddingUse.Query, new float[] { 0, 0, 1, 0 });

            ReadOnlyMemory<float> vector = await cache.GetTextEmbeddingAsync("hello", EmbeddingUse.Query);

            Assert.Equal(new[] { 0f, 0f, 1f, 0f }, vector.ToArray());
            Assert.Equal(0, provider.Calls);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SetTextEmbedding_UsesTheRoleAsPartOfTheKey()
    {
        var provider = new CountingProvider(4);
        string path = TempPath();

        try
        {
            using var cache = new PersistentEmbeddingCache(path, provider);
            cache.SetTextEmbedding("hello", EmbeddingUse.Passage, new float[] { 1, 0, 0, 0 });

            Assert.False(cache.TryGetTextEmbedding("hello", EmbeddingUse.Query, out _));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), "lexisharp-cache-" + Guid.NewGuid().ToString("N") + ".json");

    private sealed class CountingProvider(int dimension) : IEmbeddingProvider
    {
        public int Calls { get; private set; }

        public int Dimension => dimension;

        public Task<ReadOnlyMemory<float>> GetTextEmbeddingAsync(
            string text,
            EmbeddingUse use,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<ReadOnlyMemory<float>>(new float[dimension]);
        }
    }
}
