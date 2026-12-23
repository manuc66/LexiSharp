using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using LexiSharp.Core;
using LexiSharp.Hybrid;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using LexiSharp.StaticEmbeddings;
using Xunit;

namespace LexiSharp.Tests;

public sealed class StaticEmbeddingModelTests
{
    private static string TinyFixtureDirectory =>
        Path.Combine(AppContext.BaseDirectory, "TestData", "static-embeddings", "tiny");

    private static string TinyTokenizerJson => File.ReadAllText(Path.Combine(TinyFixtureDirectory, "tokenizer.json"));

    [Fact]
    public void TinyFixtureLoadsAndReportsItsShape()
    {
        var model = new StaticEmbeddingModel(TinyFixtureDirectory);

        Assert.Equal(4, model.Dimension);
        Assert.Equal(17, model.VocabularySize);
        Assert.Equal(17, model.EmbeddedTokenCount);
        Assert.True(model.Normalize);
        Assert.Equal(32, model.MaxLength);
        Assert.Equal(5, model.Tokenizer.MedianTokenLength);
        Assert.Equal("Model2Vec(4)", model.Name);
        Assert.Equal(1, model.Tokenizer.UnknownId);
        Assert.Matches("^[0-9A-F]{64}$", model.EmbeddingSignature);
    }

    [Fact]
    public void PoolingAveragesTokenVectorsAndNormalizesTheResult()
    {
        var model = new StaticEmbeddingModel(TinyFixtureDirectory);

        AssertVector(model.GetEmbedding("hello world").Span, 0.70710678f, 0.70710678f, 0f, 0f);
        AssertVector(model.GetEmbedding("hello hello world").Span, 0.89442719f, 0.4472136f, 0f, 0f);
        AssertVector(model.GetEmbedding("renewing").Span, 0.40824829f, 0f, 0.81649658f, 0.40824829f);
        AssertVector(model.GetEmbedding("renewing", EmbeddingUse.Query).Span, 0.40824829f, 0f, 0.81649658f, 0.40824829f);
    }

    [Fact]
    public void NormalizationCanBeDisabledAndMaximumLengthOverridden()
    {
        var raw = new StaticEmbeddingModel(TinyFixtureDirectory, new StaticEmbeddingModelOptions { Normalize = false });
        Assert.False(raw.Normalize);
        AssertVector(raw.GetEmbedding("hello world").Span, 0.5f, 0.5f, 0f, 0f);
        Assert.NotEqual(new StaticEmbeddingModel(TinyFixtureDirectory).EmbeddingSignature, raw.EmbeddingSignature);

        var truncated = new StaticEmbeddingModel(TinyFixtureDirectory, new StaticEmbeddingModelOptions { MaxLength = 2 });
        Assert.Equal(2, truncated.MaxLength);
        // maxLength 2 x median 5 = 10 characters, so "a a a a a a a" keeps five tokens and then two.
        AssertVector(truncated.GetEmbedding("a a a a a a a").Span, 0f, 0f, 1f, 0f);
        Assert.Empty(truncated.Tokenizer.Tokenize(new string(' ', 9) + "hello", maxLength: 2));
        Assert.Equal([5], truncated.Tokenizer.Tokenize(new string(' ', 9) + "hello", maxLength: 3));
    }

    [Fact]
    public void EmptyOrUnknownTextYieldsAZeroVectorAndNoTokenEmbeddings()
    {
        var model = new StaticEmbeddingModel(TinyFixtureDirectory);

        foreach (string text in new[] { "", "   ", "☃☃", "[UNK]" })
        {
            AssertVector(model.GetEmbedding(text).Span, 0f, 0f, 0f, 0f);
            Assert.Empty(model.GetTokenEmbeddings(text, EmbeddingUse.Passage));
        }
    }

    [Fact]
    public void TokenEmbeddingsReturnTheRawRowsInTokenOrder()
    {
        var model = new StaticEmbeddingModel(TinyFixtureDirectory);
        IReadOnlyList<ReadOnlyMemory<float>> tokens = model.GetTokenEmbeddings("hello renewing", EmbeddingUse.Passage);

        Assert.Equal(3, tokens.Count);
        AssertVector(tokens[0].Span, 1f, 0f, 0f, 0f);
        AssertVector(tokens[1].Span, 0.5f, 0f, 0.5f, 0f);
        AssertVector(tokens[2].Span, 0f, 0f, 0.5f, 0.5f);
    }

    [Fact]
    public async Task BatchAndAsyncCallsPreserveOrderAndAgreeWithSingleEmbedding()
    {
        var model = new StaticEmbeddingModel(TinyFixtureDirectory);
        string[] texts = ["hello world", "refresh token", "", "renewing"];

        IReadOnlyList<ReadOnlyMemory<float>> batch = model.GetEmbeddings(texts, EmbeddingUse.Passage);
        IReadOnlyList<ReadOnlyMemory<float>> asyncBatch = await model.GetTextEmbeddingsAsync(texts, EmbeddingUse.Query);
        Assert.Equal(texts.Length, batch.Count);
        Assert.Equal(texts.Length, asyncBatch.Count);

        for (int i = 0; i < texts.Length; i++)
        {
            AssertVector(batch[i].Span, model.GetEmbedding(texts[i]).Span.ToArray());
            AssertVector(asyncBatch[i].Span, model.GetEmbedding(texts[i]).Span.ToArray());
            AssertVector((await model.GetTextEmbeddingAsync(texts[i], EmbeddingUse.Query)).Span,
                model.GetEmbedding(texts[i]).Span.ToArray());
        }

        Assert.Throws<OperationCanceledException>(() =>
            model.GetEmbeddings(texts, EmbeddingUse.Passage, new CancellationToken(canceled: true)));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await model.GetTextEmbeddingAsync("hello", EmbeddingUse.Query, new CancellationToken(canceled: true)));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await model.GetTextEmbeddingsAsync(texts, EmbeddingUse.Query, new CancellationToken(canceled: true)));
        Assert.Throws<ArgumentNullException>(() => model.GetEmbeddings(null!));
        Assert.Throws<ArgumentNullException>(() => model.GetEmbedding(null!));
        Assert.Throws<ArgumentNullException>(() => model.GetTokenEmbeddings(null!, EmbeddingUse.Passage));
    }

    [Fact]
    public void TokenizerMatchesTheBertWordPieceReferenceBehavior()
    {
        var tokenizer = new StaticEmbeddingModel(TinyFixtureDirectory).Tokenizer;

        Assert.Equal([5, 6], tokenizer.Tokenize("Hello, World!"));
        Assert.Equal([14], tokenizer.Tokenize("café"));
        Assert.Equal([15], tokenizer.Tokenize("İstanbul"));
        Assert.Equal([10, 12], tokenizer.Tokenize("renewing"));
        Assert.Equal([7, 12], tokenizer.Tokenize("refreshing"));
        Assert.Equal([5, 2, 6], tokenizer.Tokenize("hello[CLS]world"));
        Assert.Equal([5, 6], tokenizer.Tokenize("hello ☃ world"));
        Assert.Empty(tokenizer.Tokenize("hello☃world"));
        Assert.Empty(tokenizer.Tokenize("[cls]"));
        Assert.Equal([5], tokenizer.Tokenize(new string('a', 101) + " hello"));
        Assert.Equal([5], tokenizer.Tokenize("\t\nhello\u0000\u00ad\ufeff\r"));
    }

    [Fact]
    public void TokenizerSupportsVocabTxtFallbackAndFromVocabulary()
    {
        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);
        File.WriteAllLines(Path.Combine(temp.Path, "vocab.txt"), ["[PAD]", "[UNK]", "[CLS]", "hello", "world", "##s"]);

        StaticEmbeddingTokenizer fromDirectory = StaticEmbeddingTokenizer.FromDirectory(temp.Path);
        Assert.Equal([3, 4, 5], fromDirectory.Tokenize("hello worlds"));
        Assert.Equal([3, 2, 4], fromDirectory.Tokenize("hello [CLS] world"));
        Assert.Empty(fromDirectory.Tokenize("[cls]"));

        StaticEmbeddingTokenizer fromVocabulary = StaticEmbeddingTokenizer.FromVocabulary(["", "[UNK]", "hello", "[CLS]", "world"]);
        Assert.Equal([2, 3, 4], fromVocabulary.Tokenize("Hello [CLS] world"));
        Assert.Throws<ArgumentNullException>(() => StaticEmbeddingTokenizer.FromVocabulary(null!));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromVocabulary([]));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromVocabulary(["hello", "world"]));
    }

    [Fact]
    public void TokenizerParsesTheJsonFileAndRejectsUnsupportedPipelines()
    {
        string fixtureTokenizer = Path.Combine(TinyFixtureDirectory, "tokenizer.json");
        var fromFile = new StaticEmbeddingTokenizer(fixtureTokenizer);
        Assert.Equal(17, fromFile.VocabularySize);
        Assert.Equal([5, 6], fromFile.Tokenize("Hello world"));
        Assert.Throws<ArgumentException>(() => new StaticEmbeddingTokenizer(""));
        Assert.Throws<FileNotFoundException>(() => new StaticEmbeddingTokenizer(Path.Combine(TinyFixtureDirectory, "missing.json")));

        Assert.Throws<ArgumentException>(() => StaticEmbeddingTokenizer.FromJson(" "));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson("[]"));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson("{}"));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson("not json"));
        Assert.Throws<NotSupportedException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"normalizer":{"type":"ByteLevel"},"model":{"type":"WordPiece","unk_token":"[UNK]","vocab":{"[UNK]":0}}}"""));
        Assert.Throws<NotSupportedException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"pre_tokenizer":{"type":"ByteLevel"},"model":{"type":"WordPiece","unk_token":"[UNK]","vocab":{"[UNK]":0}}}"""));
        Assert.Throws<NotSupportedException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"model":{"type":"BPE","unk_token":"[UNK]","vocab":{"[UNK]":0}}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"model":{"type":"WordPiece","unk_token":"[UNK]","vocab":{}}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"model":{"type":"WordPiece","unk_token":"[MISSING]","vocab":{"[UNK]":0}}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"model":{"type":"WordPiece","unk_token":"[UNK]","vocab":{"[UNK]":0}},"added_tokens":[{"id":0,"content":"[UNK]","lstrip":"yes"}]}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"normalizer":{"type":"BertNormalizer","lowercase":"yes"},"model":{"type":"WordPiece","unk_token":"[UNK]","vocab":{"[UNK]":0}}}"""));
    }

    [Fact]
    public void TokenizerDirectoryErrorsAreExplicit()
    {
        Assert.Throws<ArgumentException>(() => StaticEmbeddingTokenizer.FromDirectory(""));
        Assert.Throws<DirectoryNotFoundException>(() =>
            StaticEmbeddingTokenizer.FromDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));

        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);
        Assert.Throws<FileNotFoundException>(() => StaticEmbeddingTokenizer.FromDirectory(temp.Path));
    }

    [Fact]
    public void WeightsScaleTokenVectorsWithoutChangingTheDivisor()
    {
        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);
        float[] weights = new float[17];
        Array.Fill(weights, 1f);
        weights[5] = 2f;
        weights[6] = 3f;
        byte[] tensors = WriteSafeTensors(
            Tensor("embeddings", "F32", [17, 4], TinyEmbeddingBytes()),
            Tensor("weights", "F32", [17], FloatBytes(weights)));
        WriteCheckpoint(temp.Path, """{"normalize":false,"max_length":32}""", tensors);

        var model = new StaticEmbeddingModel(temp.Path);

        AssertVector(model.GetEmbedding("hello world").Span, (2f * 1f + 3f * 0f) / 2f, (2f * 0f + 3f * 1f) / 2f, 0f, 0f);
        AssertVector(model.GetTokenEmbeddings("hello world", EmbeddingUse.Passage)[0].Span, 2f, 0f, 0f, 0f);
        AssertVector(model.GetTokenEmbeddings("hello world", EmbeddingUse.Passage)[1].Span, 0f, 3f, 0f, 0f);
    }

    [Fact]
    public void MappingRemapsVocabularyTokensOntoFewerEmbeddingRows()
    {
        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);
        long[] mapping = new long[17];
        mapping[5] = 0;
        mapping[6] = 1;
        byte[] tensors = WriteSafeTensors(
            Tensor("embeddings", "F32", [2, 4], FloatBytes(1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f)),
            Tensor("mapping", "I64", [17], Int64Bytes(mapping)));
        WriteCheckpoint(temp.Path, """{"normalize":false,"max_length":32}""", tensors);

        var model = new StaticEmbeddingModel(temp.Path);

        Assert.Equal(2, model.EmbeddedTokenCount);
        AssertVector(model.GetEmbedding("hello world").Span, 0.5f, 0.5f, 0f, 0f);
        AssertVector(model.GetEmbedding("world").Span, 0f, 1f, 0f, 0f);
    }

    [Fact]
    public void Float16AndInt8MatricesAreRead()
    {
        using var temp16 = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp16.Path);
        byte[] tensors16 = WriteSafeTensors(
            Tensor("embeddings", "F16", [17, 4], HalfBytes(TinyEmbeddingFloats())));
        WriteCheckpoint(temp16.Path, """{"normalize":true,"max_length":32}""", tensors16);
        var model16 = new StaticEmbeddingModel(temp16.Path);
        AssertVector(model16.GetEmbedding("hello world").Span, 0.7071068f, 0.7071068f, 0f, 0f);
        AssertVector(model16.GetTokenEmbeddings("hello world", EmbeddingUse.Passage)[0].Span, 1f, 0f, 0f, 0f);
        AssertVector(model16.GetTokenEmbeddings("hello world", EmbeddingUse.Passage)[1].Span, 0f, 1f, 0f, 0f);

        using var temp8 = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp8.Path);
        float[] raw = new float[17 * 4];
        raw[5 * 4] = 127f;
        raw[6 * 4 + 1] = 127f;
        byte[] int8 = new byte[17 * 4];
        for (int i = 0; i < raw.Length; i++)
            int8[i] = unchecked((byte)(sbyte)raw[i]);
        WriteCheckpoint(temp8.Path, """{"normalize":true,"max_length":32}""",
            WriteSafeTensors(Tensor("embeddings", "I8", [17, 4], int8)));
        var model8 = new StaticEmbeddingModel(temp8.Path);
        AssertVector(model8.GetEmbedding("hello world").Span, 0.7071068f, 0.7071068f, 0f, 0f);
        AssertVector(model8.GetTokenEmbeddings("hello world", EmbeddingUse.Passage)[0].Span, 127f, 0f, 0f, 0f);
        AssertVector(model8.GetTokenEmbeddings("hello world", EmbeddingUse.Passage)[1].Span, 0f, 127f, 0f, 0f);
    }

    [Fact]
    public void CompactMatricesHonorWeights()
    {
        using var temp16 = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp16.Path);
        float[] weights = new float[17];
        Array.Fill(weights, 1f);
        weights[5] = 2f;
        weights[6] = 3f;
        WriteCheckpoint(temp16.Path, """{"normalize":false,"max_length":32}""",
            WriteSafeTensors(
                Tensor("embeddings", "F16", [17, 4], HalfBytes(TinyEmbeddingFloats())),
                Tensor("weights", "F32", [17], FloatBytes(weights))));
        var model16 = new StaticEmbeddingModel(temp16.Path);
        AssertVector(model16.GetEmbedding("hello world").Span, 1f, 1.5f, 0f, 0f);
        AssertVector(model16.GetTokenEmbeddings("hello world", EmbeddingUse.Passage)[1].Span, 0f, 3f, 0f, 0f);

        using var temp8 = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp8.Path);
        float[] raw = new float[17 * 4];
        raw[5 * 4] = 127f;
        raw[6 * 4 + 1] = 127f;
        byte[] int8 = new byte[17 * 4];
        for (int i = 0; i < raw.Length; i++)
            int8[i] = unchecked((byte)(sbyte)raw[i]);
        WriteCheckpoint(temp8.Path, """{"normalize":false,"max_length":32}""",
            WriteSafeTensors(
                Tensor("embeddings", "I8", [17, 4], int8),
                Tensor("weights", "F32", [17], FloatBytes(weights))));
        var model8 = new StaticEmbeddingModel(temp8.Path);
        AssertVector(model8.GetEmbedding("hello world").Span, 127f, 190.5f, 0f, 0f);
        AssertVector(model8.GetTokenEmbeddings("hello world", EmbeddingUse.Passage)[0].Span, 254f, 0f, 0f, 0f);
    }

    [Fact]
    public void Float64WeightsAreRead()
    {
        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);
        double[] weights = new double[17];
        Array.Fill(weights, 1.0);
        weights[5] = 2.0;
        weights[6] = 3.0;
        byte[] weightBytes = new byte[weights.Length * 8];
        for (int i = 0; i < weights.Length; i++)
            BinaryPrimitives.WriteDoubleLittleEndian(weightBytes.AsSpan(i * 8, 8), weights[i]);
        byte[] tensors = WriteSafeTensors(
            Tensor("embeddings", "F32", [17, 4], TinyEmbeddingBytes()),
            Tensor("weights", "F64", [17], weightBytes));
        WriteCheckpoint(temp.Path, """{"normalize":false,"max_length":32}""", tensors);

        var model = new StaticEmbeddingModel(temp.Path);

        AssertVector(model.GetEmbedding("hello world").Span, 1f, 1.5f, 0f, 0f);
        AssertVector(model.GetTokenEmbeddings("hello world", EmbeddingUse.Passage)[1].Span, 0f, 3f, 0f, 0f);
    }

    [Fact]
    public void DirectoriesWithMappingButNoTokenizerMappingRowFailClearly()
    {
        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);
        byte[] tensors = WriteSafeTensors(
            Tensor("embeddings", "F32", [2, 4], FloatBytes(1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f)));
        WriteCheckpoint(temp.Path, """{"normalize":false,"max_length":32}""", tensors);

        Assert.Throws<InvalidDataException>(() => new StaticEmbeddingModel(temp.Path));
    }

    [Fact]
    public void MalformedCheckpointsAndOptionsFailClearly()
    {
        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);

        Assert.Throws<ArgumentException>(() => new StaticEmbeddingModel(""));
        Assert.Throws<DirectoryNotFoundException>(() => new StaticEmbeddingModel(Path.Combine(temp.Path, "missing")));
        Assert.Throws<FileNotFoundException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"normalize":true,"max_length":32}""",
            WriteSafeTensors(Tensor("embeddings", "F32", [17, 4], TinyEmbeddingBytes())));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new StaticEmbeddingModel(temp.Path, new StaticEmbeddingModelOptions { MaxLength = 0 }));

        WriteCheckpoint(temp.Path, "not json",
            WriteSafeTensors(Tensor("embeddings", "F32", [17, 4], TinyEmbeddingBytes())));
        Assert.Throws<InvalidDataException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"normalize":"yes"}""",
            WriteSafeTensors(Tensor("embeddings", "F32", [17, 4], TinyEmbeddingBytes())));
        Assert.Throws<InvalidDataException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"max_length":0}""",
            WriteSafeTensors(Tensor("embeddings", "F32", [17, 4], TinyEmbeddingBytes())));
        Assert.Throws<InvalidDataException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"normalize":true}""",
            WriteSafeTensors(Tensor("other", "F32", [1, 4], FloatBytes(1f, 0f, 0f, 0f))));
        Assert.Throws<InvalidDataException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"normalize":true}""",
            WriteSafeTensors(Tensor("embeddings", "F64", [17, 4], new byte[17 * 4 * 8])));
        Assert.Throws<NotSupportedException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"normalize":true}""",
            WriteSafeTensors(Tensor("embeddings", "F32", [17, 4], TinyEmbeddingBytes()), Tensor("weights", "F32", [3], FloatBytes(1f, 1f, 1f))));
        Assert.Throws<InvalidDataException>(() => new StaticEmbeddingModel(temp.Path));

        long[] badMapping = new long[17];
        badMapping[5] = 99;
        WriteCheckpoint(temp.Path, """{"normalize":true}""",
            WriteSafeTensors(
                Tensor("embeddings", "F32", [2, 4], FloatBytes(1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f)),
                Tensor("mapping", "I64", [17], Int64Bytes(badMapping))));
        Assert.Throws<InvalidDataException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"normalize":true}""", new byte[] { 1, 2, 3 });
        Assert.Throws<InvalidDataException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"normalize":true}""",
            WriteSafeTensors(Tensor("embeddings", "F32", [17, 4], TinyEmbeddingBytes()), Tensor("weights", "F32", [17, 1], FloatBytes(new float[17]))));
        Assert.Throws<InvalidDataException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"normalize":true}""",
            WriteSafeTensors(Tensor("embeddings", "F32", [17, 4], TinyEmbeddingBytes()), Tensor("weights", "I32", [17], FloatBytes(new float[17]))));
        Assert.Throws<NotSupportedException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"normalize":true}""",
            WriteSafeTensors(Tensor("embeddings", "F32", [17, 4], TinyEmbeddingBytes()), Tensor("mapping", "F32", [17], FloatBytes(new float[17]))));
        Assert.Throws<NotSupportedException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"normalize":true}""",
            WriteSafeTensors(Tensor("embeddings", "F32", [17, 4], FloatBytes(1f, 2f, 3f, 4f))));
        Assert.Throws<InvalidDataException>(() => new StaticEmbeddingModel(temp.Path));

        WriteCheckpoint(temp.Path, """{"normalize":true}""",
            WriteSafeTensors(Tensor("embeddings", "F32", [4], FloatBytes(1f, 2f, 3f, 4f))));
        Assert.Throws<InvalidDataException>(() => new StaticEmbeddingModel(temp.Path));
    }

    [Fact]
    public void FromBytesLoadsTheSameModelAsTheDirectory()
    {
        var fromDirectory = new StaticEmbeddingModel(TinyFixtureDirectory);
        var fromBytes = StaticEmbeddingModel.FromBytes(
            File.ReadAllBytes(Path.Combine(TinyFixtureDirectory, "model.safetensors")),
            File.ReadAllBytes(Path.Combine(TinyFixtureDirectory, "config.json")),
            StaticEmbeddingTokenizer.FromJson(TinyTokenizerJson));

        Assert.Equal(fromDirectory.Dimension, fromBytes.Dimension);
        Assert.Equal(fromDirectory.VocabularySize, fromBytes.VocabularySize);
        Assert.Equal(fromDirectory.EmbeddedTokenCount, fromBytes.EmbeddedTokenCount);
        Assert.Equal(fromDirectory.Normalize, fromBytes.Normalize);
        Assert.Equal(fromDirectory.MaxLength, fromBytes.MaxLength);
        Assert.Equal(fromDirectory.Name, fromBytes.Name);
        Assert.Equal(fromDirectory.EmbeddingSignature, fromBytes.EmbeddingSignature);
        AssertVector(fromBytes.GetEmbedding("hello world").Span, fromDirectory.GetEmbedding("hello world").Span.ToArray());
        AssertVector(fromBytes.GetEmbedding("renewing").Span, fromDirectory.GetEmbedding("renewing").Span.ToArray());
    }

    [Fact]
    public void FromBytesHonorsOptionsAndVocabularyTokenizers()
    {
        byte[] safetensors = File.ReadAllBytes(Path.Combine(TinyFixtureDirectory, "model.safetensors"));
        byte[] config = File.ReadAllBytes(Path.Combine(TinyFixtureDirectory, "config.json"));
        StaticEmbeddingTokenizer jsonTokenizer = StaticEmbeddingTokenizer.FromJson(TinyTokenizerJson);

        var raw = StaticEmbeddingModel.FromBytes(
            safetensors, config, jsonTokenizer,
            new StaticEmbeddingModelOptions { Normalize = false });

        Assert.False(raw.Normalize);
        Assert.Equal(32, raw.MaxLength);
        AssertVector(raw.GetEmbedding("hello world").Span, 0.5f, 0.5f, 0f, 0f);
        Assert.NotEqual(new StaticEmbeddingModel(TinyFixtureDirectory).EmbeddingSignature, raw.EmbeddingSignature);

        var truncated = StaticEmbeddingModel.FromBytes(
            safetensors, config, jsonTokenizer,
            new StaticEmbeddingModelOptions { MaxLength = 2 });

        Assert.Equal(2, truncated.MaxLength);
        Assert.True(truncated.Normalize);
        Assert.NotEqual(new StaticEmbeddingModel(TinyFixtureDirectory).EmbeddingSignature, truncated.EmbeddingSignature);

        StaticEmbeddingTokenizer vocabularyTokenizer = StaticEmbeddingTokenizer.FromVocabulary(
            ["[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]", "hello", "world", "refresh", "token",
             "credentials", "renew", "new", "##ing", "##s", "cafe", "istanbul", "a"]);
        var fromVocabulary = StaticEmbeddingModel.FromBytes(safetensors, config, vocabularyTokenizer);
        AssertVector(fromVocabulary.GetEmbedding("hello world").Span, 0.70710678f, 0.70710678f, 0f, 0f);
        AssertVector(fromVocabulary.GetEmbedding("renewing").Span, 0.40824829f, 0f, 0.81649658f, 0.40824829f);
        Assert.Matches("^[0-9A-F]{64}$", fromVocabulary.EmbeddingSignature);
    }

    [Fact]
    public void FromBytesRejectsNullTokenizersAndMalformedPayloads()
    {
        byte[] safetensors = File.ReadAllBytes(Path.Combine(TinyFixtureDirectory, "model.safetensors"));
        byte[] config = File.ReadAllBytes(Path.Combine(TinyFixtureDirectory, "config.json"));
        StaticEmbeddingTokenizer tokenizer = StaticEmbeddingTokenizer.FromJson(TinyTokenizerJson);

        Assert.Throws<ArgumentNullException>(() => StaticEmbeddingModel.FromBytes(safetensors, config, null!));
        Assert.Throws<InvalidDataException>(() =>
            StaticEmbeddingModel.FromBytes(ReadOnlyMemory<byte>.Empty, config, tokenizer));
        Assert.Throws<InvalidDataException>(() =>
            StaticEmbeddingModel.FromBytes(safetensors, ReadOnlyMemory<byte>.Empty, tokenizer));
        Assert.Throws<InvalidDataException>(() =>
            StaticEmbeddingModel.FromBytes(safetensors, "not json"u8.ToArray(), tokenizer));

        using var temp = new RegressionTestSupport.TemporaryDirectory();
        Directory.CreateDirectory(temp.Path);
        WriteCheckpoint(temp.Path, """{"normalize":true}""",
            WriteSafeTensors(Tensor("other", "F32", [1, 4], FloatBytes(1f, 0f, 0f, 0f))));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingModel.FromBytes(
            File.ReadAllBytes(Path.Combine(temp.Path, "model.safetensors")),
            File.ReadAllBytes(Path.Combine(temp.Path, "config.json")),
            tokenizer));
    }

    [Fact]
    public void SignatureInputsReproduceTheManagedSignature()
    {
        var model = new StaticEmbeddingModel(TinyFixtureDirectory);
        byte[] safetensors = File.ReadAllBytes(Path.Combine(TinyFixtureDirectory, "model.safetensors"));
        byte[] config = File.ReadAllBytes(Path.Combine(TinyFixtureDirectory, "config.json"));
        StaticEmbeddingTokenizer tokenizer = StaticEmbeddingTokenizer.FromJson(TinyTokenizerJson);

        (byte[] prefix, byte[] suffix) = StaticEmbeddingModel.BuildSignatureInputs(
            config, tokenizer, options: null, safetensors.Length);
        byte[] combined = new byte[prefix.Length + safetensors.Length + suffix.Length];
        prefix.CopyTo(combined, 0);
        safetensors.CopyTo(combined, prefix.Length);
        suffix.CopyTo(combined, prefix.Length + safetensors.Length);
        string signature = Convert.ToHexString(SHA256.HashData(combined));

        Assert.Equal(model.EmbeddingSignature, signature);
        StaticEmbeddingModel restored = StaticEmbeddingModel.FromBytes(
            safetensors, config, tokenizer, options: null, signature);
        Assert.Equal(signature, restored.EmbeddingSignature);
        AssertVector(restored.GetEmbedding("hello world").Span, 0.70710678f, 0.70710678f, 0f, 0f);
    }

    [Fact]
    public void SignatureIsStableAcrossLoadsAndDependsOnSettings()
    {
        var first = new StaticEmbeddingModel(TinyFixtureDirectory);
        var second = new StaticEmbeddingModel(TinyFixtureDirectory);
        Assert.Equal(first.EmbeddingSignature, second.EmbeddingSignature);

        var overridden = new StaticEmbeddingModel(TinyFixtureDirectory, new StaticEmbeddingModelOptions { MaxLength = 8 });
        Assert.NotEqual(first.EmbeddingSignature, overridden.EmbeddingSignature);
    }

    [Fact]
    public void EmbeddingModelPlugsIntoDenseAndHybridSearch()
    {
        var model = new StaticEmbeddingModel(TinyFixtureDirectory);
        var documents = new[]
        {
            new SearchDocument("a", "refresh token", new Dictionary<string, string> { ["category"] = "auth" }),
            new SearchDocument("b", "refresh credentials", new Dictionary<string, string> { ["category"] = "auth" }),
            new SearchDocument("c", "hello world", new Dictionary<string, string> { ["category"] = "cooking" }),
        };

        var dense = new InMemoryVectorSearchEngine(model);
        dense.Index(documents);
        Assert.Equal(4, dense.Dimension);
        Assert.Equal(model.EmbeddingSignature, dense.EmbeddingSignature);

        IReadOnlyList<SearchResult> results = dense.Search("refreshing", new SearchOptions(ParseQuerySyntax: false));
        Assert.Equal(["a", "b"], results.Select(result => result.DocumentId).ToArray());
        Assert.True(results[0].Score > results[1].Score);

        var tokenizer = LexiSharp.Linguistics.Tokenizer.Default;
        var index = new InMemoryTextIndex(tokenizer);
        index.Index(documents);
        var lexical = new RankedTextSearchEngine(index, new Bm25Scorer(), tokenizer);
        var hybrid = new HybridTextSearchEngine(
            new ITextSearchEngine[] { lexical, dense },
            new ReciprocalRankFusionMerger(),
            sourceNames: ["lexical", "semantic"]);

        var detailed = hybrid.SearchWithDetails("refresh token", new SearchOptions(3, ParseQuerySyntax: false));
        DetailedSearchResult top = detailed[0];
        Assert.Equal("a", top.DocumentId);
        Assert.Contains("lexical", top.Contributions.Keys);
        Assert.Contains("semantic", top.Contributions.Keys);
    }

    private static void AssertVector(ReadOnlySpan<float> actual, params float[] expected)
    {
        Assert.Equal(expected.Length, actual.Length);

        for (int i = 0; i < expected.Length; i++)
            Assert.InRange(Math.Abs(actual[i] - expected[i]), 0f, 1e-5f);
    }

    private static float[] TinyEmbeddingFloats()
    {
        string[] tokens =
        [
            "[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]",
            "hello", "world", "refresh", "token", "credentials", "renew", "new",
            "##ing", "##s", "cafe", "istanbul", "a",
        ];
        var rows = new Dictionary<string, float[]>
        {
            ["[PAD]"] = [0f, 0f, 0f, 0f],
            ["[UNK]"] = [0f, 0f, 0f, 0f],
            ["[CLS]"] = [0f, 0f, 0f, 0f],
            ["[SEP]"] = [0f, 0f, 0f, 0f],
            ["[MASK]"] = [0f, 0f, 0f, 0f],
            ["hello"] = [1f, 0f, 0f, 0f],
            ["world"] = [0f, 1f, 0f, 0f],
            ["refresh"] = [0f, 0f, 1f, 0f],
            ["token"] = [0f, 0f, 0f, 1f],
            ["credentials"] = [0.5f, 0.5f, 0f, 0f],
            ["renew"] = [0.5f, 0f, 0.5f, 0f],
            ["new"] = [1f, 1f, 0f, 0f],
            ["##ing"] = [0f, 0f, 0.5f, 0.5f],
            ["##s"] = [0.25f, 0f, 0f, 0f],
            ["cafe"] = [2f, 0f, 0f, 0f],
            ["istanbul"] = [0f, 2f, 0f, 0f],
            ["a"] = [0f, 0f, 0.25f, 0f],
        };
        var flat = new List<float>(tokens.Length * 4);

        foreach (string token in tokens)
            flat.AddRange(rows[token]);

        return flat.ToArray();
    }

    private static byte[] TinyEmbeddingBytes() => FloatBytes(TinyEmbeddingFloats());

    private static byte[] FloatBytes(params float[] values)
    {
        byte[] bytes = new byte[values.Length * 4];

        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4, 4), values[i]);

        return bytes;
    }

    private static byte[] HalfBytes(params float[] values)
    {
        byte[] bytes = new byte[values.Length * 2];

        for (int i = 0; i < values.Length; i++)
        {
            ushort bits = BitConverter.HalfToUInt16Bits((Half)values[i]);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), bits);
        }

        return bytes;
    }

    private static byte[] Int64Bytes(params long[] values)
    {
        byte[] bytes = new byte[values.Length * 8];

        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * 8, 8), values[i]);

        return bytes;
    }

    private static (string Name, string Dtype, long[] Shape, byte[] Data) Tensor(
        string name,
        string dtype,
        long[] shape,
        byte[] data) => (name, dtype, shape, data);

    private static byte[] WriteSafeTensors(params (string Name, string Dtype, long[] Shape, byte[] Data)[] tensors)
    {
        using var headerStream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(headerStream))
        {
            writer.WriteStartObject();
            long offset = 0;

            foreach (var tensor in tensors)
            {
                writer.WriteStartObject(tensor.Name);
                writer.WriteString("dtype", tensor.Dtype);
                writer.WriteStartArray("shape");

                foreach (long dimension in tensor.Shape)
                    writer.WriteNumberValue(dimension);

                writer.WriteEndArray();
                writer.WriteStartArray("data_offsets");
                writer.WriteNumberValue(offset);
                offset += tensor.Data.Length;
                writer.WriteNumberValue(offset);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        byte[] header = headerStream.ToArray();
        int padding = (8 - (header.Length % 8)) % 8;
        byte[] paddedHeader = new byte[header.Length + padding];
        header.CopyTo(paddedHeader, 0);
        Array.Fill(paddedHeader, (byte)' ', header.Length, padding);
        byte[] lengthBytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(lengthBytes, (ulong)paddedHeader.Length);

        using var body = new MemoryStream();
        body.Write(lengthBytes);
        body.Write(paddedHeader);

        foreach (var tensor in tensors)
            body.Write(tensor.Data);

        return body.ToArray();
    }

    private static void WriteCheckpoint(string directory, string configJson, byte[] safetensors, string? tokenizerJson = null)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "config.json"), configJson, utf8);
        File.WriteAllBytes(Path.Combine(directory, "model.safetensors"), safetensors);

        if (tokenizerJson is not null)
            File.WriteAllText(Path.Combine(directory, "tokenizer.json"), tokenizerJson, utf8);
        else if (!File.Exists(Path.Combine(directory, "tokenizer.json")))
            File.WriteAllText(Path.Combine(directory, "tokenizer.json"), TinyTokenizerJson, utf8);
    }
}
