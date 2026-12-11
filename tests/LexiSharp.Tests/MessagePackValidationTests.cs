using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.MessagePack;
using MessagePack;
using Xunit;

namespace LexiSharp.Tests;

public sealed class MessagePackValidationTests
{
    private sealed class StubSparseProvider : ISparseEmbeddingProvider
    {
        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(
            string text,
            EmbeddingUse use,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, float>>(new Dictionary<string, float>());
    }

    private static StoredTokenizer TokenizerState() => new(
        typeof(Tokenizer).FullName!, false, 1, 1, false, null, false);

    private static StoredDocument DocumentState() => new("d", "alpha", null, null, null);

    private static byte[] Pack<T>(T value)
    {
        using var stream = new MemoryStream();
        MessagePackSerializer.Serialize(stream, value, PermissiveOptions);
        return stream.ToArray();
    }

    /// <summary>
    /// Options for building malformed payloads.
    /// </summary>
    /// <remarks>
    /// MessagePack 4 refuses to <em>write</em> nil into a non-nullable member with the production
    /// options, which is the behaviour these fixtures need to bypass: the point is that a payload
    /// from elsewhere can carry the nil, and the load side must reject it. Validation stays on for
    /// the read, so the assertion still covers the path it names.
    /// </remarks>
    private static readonly MessagePackSerializerOptions PermissiveOptions =
        new MessagePackSerializerOptions(
            new MessagePackFormatterResolver(MessagePackFormatterFactory.Default)
            {
                ValidateNullableAnnotations = false,
            }).WithLz4BlockArray();

    [Fact]
    public void TextIndexLoad_NilPayloadThrowsInvalidOperationException()
    {
        using var stream = new MemoryStream([0xC0]);

        Assert.Throws<InvalidOperationException>(() => MessagePackTextIndexPersistence.Load(stream));
    }

    [Fact]
    public void SparseIndexLoad_NilPayloadThrowsInvalidOperationException()
    {
        using var stream = new MemoryStream([0xC0]);

        Assert.Throws<InvalidOperationException>(() =>
            MessagePackSparseIndexPersistence.Load(stream, new StubSparseProvider()));
    }

    [Fact]
    public void TextIndexLoad_NilRequiredMembersThrowInvalidOperationException()
    {
        byte[][] payloads =
        [
            Pack(new StoredIndex(2, null!, [])),
            Pack(new StoredIndex(2, TokenizerState(), null!)),
            Pack(new StoredIndex(2, TokenizerState(), [null!])),
            Pack(new StoredIndex(2, TokenizerState(), [new StoredDocument(null!, "alpha", null, null, null)])),
        ];

        foreach (byte[] payload in payloads)
        {
            using var stream = new MemoryStream(payload);
            Assert.Throws<InvalidOperationException>(() => MessagePackTextIndexPersistence.Load(stream));
        }
    }

    [Fact]
    public void SparseIndexLoad_NilRequiredMembersThrowInvalidOperationException()
    {
        byte[][] payloads =
        [
            Pack(new StoredSparseIndex(2, null!)),
            Pack(new StoredSparseIndex(2, [null!])),
            Pack(new StoredSparseIndex(2, [new StoredSparseEntry(null!, new Dictionary<string, float>())])),
            Pack(new StoredSparseIndex(2, [new StoredSparseEntry(DocumentState(), null!)])),
        ];

        foreach (byte[] payload in payloads)
        {
            using var stream = new MemoryStream(payload);
            Assert.Throws<InvalidOperationException>(() =>
                MessagePackSparseIndexPersistence.Load(stream, new StubSparseProvider()));
        }
    }
}
