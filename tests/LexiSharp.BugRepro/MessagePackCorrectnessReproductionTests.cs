using LexiSharp.Core;
using LexiSharp.MessagePack;
using Xunit;

namespace LexiSharp.BugRepro;

public sealed class MessagePackCorrectnessReproductionTests
{
    [Fact]
    public void PG_011_MessagePackNilMustBeReportedAsInvalidOperation()
    {
        using var text = new MemoryStream([0xC0]);
        using var sparse = new MemoryStream([0xC0]);

        Assert.Throws<InvalidOperationException>(() => MessagePackTextIndexPersistence.Load(text));
        Assert.Throws<InvalidOperationException>(() => MessagePackSparseIndexPersistence.Load(sparse, new FakeSparse()));
    }

    private sealed class FakeSparse : ISparseEmbeddingProvider
    {
        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(string text, EmbeddingUse use, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, float>>(new Dictionary<string, float>());
    }
}
