using System.Text;
using LexiSharp.Core;
using LexiSharp.StaticEmbeddings;
using Xunit;

namespace LexiSharp.Tests;

public sealed class StaticEmbeddingMultilingualTests
{
    private static string FixtureRoot =>
        Path.Combine(AppContext.BaseDirectory, "TestData", "static-embeddings");

    private static string MultilingualUnigramDirectory => Path.Combine(FixtureRoot, "multilingual-unigram");

    private static string TokenizerDirectory(string name) => Path.Combine(FixtureRoot, name);

    [Fact]
    public void UnigramCheckpointWithPrecompiledNormalizerMatchesReferenceTokens()
    {
        var model = new StaticEmbeddingModel(MultilingualUnigramDirectory);

        Assert.Equal(2, model.Dimension);
        Assert.Equal(37, model.VocabularySize);
        Assert.Equal(37, model.EmbeddedTokenCount);
        Assert.True(model.Normalize);
        Assert.Equal(64, model.MaxLength);
        Assert.Equal(3, model.Tokenizer.MedianTokenLength);
        Assert.Equal(1, model.Tokenizer.UnknownId);
        Assert.Matches("^[0-9A-F]{64}$", model.EmbeddingSignature);

        var tokenizer = model.Tokenizer;
        var expectations = new (string Text, int[] Ids)[]
        {
            ("Hello, world!", [25, 3, 2, 20, 13]),
            ("  hello   world  ", [30, 20]),
            ("Café naïve résumé", [27, 5, 21, 10, 28]),
            ("l'été à Paris", [6, 8, 18, 9, 19]),
            ("①②③", [26]),
            ("㍿", [35]),
            ("[PAD] hello", [0, 30]),
            ("hello[PAD]world", [30, 0, 20]),
            ("e\u0301", [12]),
            ("x\u200by", [15, 7]),
            ("🚀 emoji", [3, 29, 32]),
            ("こんにちは世界", [33, 17]),
            ("Привет мир", [16, 24, 22]),
            ("مرحبا بالعالم", [34, 36]),
            ("a\u0000b", [4, 11]),
            ("hello\tworld\nnext", [30, 20, 23]),
        };

        foreach ((string text, int[] expected) in expectations)
            Assert.Equal(expected, tokenizer.Tokenize(text));

        Assert.Equal([25, 3, 2], tokenizer.Tokenize("Hello, world!", maxLength: 3));
        Assert.Equal([27, 5, 21], tokenizer.Tokenize("Café naïve résumé", maxLength: 3));
        Assert.Empty(tokenizer.Tokenize("Hello, world!", maxLength: 0));
    }

    [Fact]
    public void UnigramCheckpointPoolsEmbeddingsAndExposesTokenVectors()
    {
        var model = new StaticEmbeddingModel(MultilingualUnigramDirectory);
        int[] ids = [25, 3, 2, 20, 13];

        float[] expected = MeanNormalized(ids);

        AssertVector(model.GetEmbedding("Hello, world!").Span, expected);
        Assert.Equal(model.EmbeddingSignature, new StaticEmbeddingModel(MultilingualUnigramDirectory).EmbeddingSignature);

        IReadOnlyList<ReadOnlyMemory<float>> tokens = model.GetTokenEmbeddings("Hello, world!", EmbeddingUse.Passage);
        Assert.Equal(ids.Length, tokens.Count);
        AssertVector(tokens[0].Span, Row(25));
        AssertVector(tokens[4].Span, Row(13));

        var fromBytes = StaticEmbeddingModel.FromBytes(
            File.ReadAllBytes(Path.Combine(MultilingualUnigramDirectory, "model.safetensors")),
            File.ReadAllBytes(Path.Combine(MultilingualUnigramDirectory, "config.json")),
            StaticEmbeddingTokenizer.FromJson(File.ReadAllText(Path.Combine(MultilingualUnigramDirectory, "tokenizer.json"), Encoding.UTF8)));
        Assert.Equal(model.EmbeddingSignature, fromBytes.EmbeddingSignature);
        AssertVector(fromBytes.GetEmbedding("Hello, world!").Span, expected);
    }

    [Fact]
    public void WordPieceWithFixedLengthAndAddedTokensMatchesReference()
    {
        StaticEmbeddingTokenizer tokenizer = StaticEmbeddingTokenizer.FromDirectory(TokenizerDirectory("wordpiece-fixed-length"));

        Assert.Equal(69, tokenizer.VocabularySize);
        Assert.Equal(1, tokenizer.UnknownId);
        Assert.Equal(3, tokenizer.MedianTokenLength);

        Assert.Equal([29, 16, 30, 5], tokenizer.Tokenize("Hello world!"));
        Assert.Equal([64, 65], tokenizer.Tokenize("一个测试"));
        Assert.Equal([67, 66, 67, 5], tokenizer.Tokenize("abc ab abcd"));
        Assert.Equal([67, 5, 68, 8, 41], tokenizer.Tokenize("abcdefgh"));
        Assert.Equal([31, 31, 2, 34], tokenizer.Tokenize(new string('a', 10)));
        Assert.Equal([28, 36, 48, 45, 6], tokenizer.Tokenize("ÉCOLE"));
        Assert.Equal([29, 16, 0, 30, 5], tokenizer.Tokenize("hello[PAD]world"));
        Assert.Empty(tokenizer.Tokenize("☃"));
    }

    [Fact]
    public void NormalizedAddedTokensHonorSingleWordLstripAndRstrip()
    {
        StaticEmbeddingTokenizer tokenizer = StaticEmbeddingTokenizer.FromDirectory(TokenizerDirectory("wordpiece-added-flags"));

        Assert.Equal(11, tokenizer.VocabularySize);
        Assert.Equal(1, tokenizer.UnknownId);
        Assert.Equal(5, tokenizer.MedianTokenLength);

        Assert.Equal([0, 2], tokenizer.Tokenize("[PAD] hello"));
        Assert.Equal([2, 4, 5, 6, 3], tokenizer.Tokenize("hello[PAD]world"));
        Assert.Equal([2, 0, 3], tokenizer.Tokenize("hello [PAD] world"));
        Assert.Equal([2, 0, 3], tokenizer.Tokenize("hello  [PAD]  world"));
        Assert.Equal([0, 2], tokenizer.Tokenize("[pad] hello"));
        Assert.Equal([10, 4, 5, 6], tokenizer.Tokenize("x[PAD]"));
        Assert.Equal([0], tokenizer.Tokenize("[PAD]"));
        Assert.Empty(tokenizer.Tokenize("[UNK] hi"));
    }

    [Fact]
    public void WordLevelWithNfkcLowercaseAndWhitespaceMatchesReference()
    {
        StaticEmbeddingTokenizer tokenizer = StaticEmbeddingTokenizer.FromDirectory(TokenizerDirectory("wordlevel-glove"));

        Assert.Equal(16, tokenizer.VocabularySize);
        Assert.Equal(0, tokenizer.UnknownId);
        Assert.Equal(3, tokenizer.MedianTokenLength);

        Assert.Equal([1, 2, 3, 4], tokenizer.Tokenize("Hello, world!"));
        Assert.Equal([5, 6], tokenizer.Tokenize("Café 42"));
        Assert.Equal([7, 8, 9, 10], tokenizer.Tokenize("don't stop"));
        Assert.Equal([11], tokenizer.Tokenize("ﬁle"));
        Assert.Equal([14, 15], tokenizer.Tokenize("  spaced  out  "));
        Assert.Equal([12, 13], tokenizer.Tokenize("a\u00a0b"));
        Assert.Empty(tokenizer.Tokenize("☃"));
        Assert.Empty(tokenizer.Tokenize("İ"));
    }

    [Fact]
    public void UnigramByteFallbackEmitsBytePiecesForUnknownCharacters()
    {
        string json = """
            {"added_tokens":[],
             "model":{"type":"Unigram","unk_id":0,"byte_fallback":true,
              "vocab":[["<unk>",0.0],["▁",-1.0],["a",-2.0],["<0xE2>",-2.0],["<0x98>",-2.0],["<0x83>",-2.0]]}}
            """;
        StaticEmbeddingTokenizer tokenizer = StaticEmbeddingTokenizer.FromJson(json);

        Assert.Equal([3, 4, 5], tokenizer.Tokenize("☃"));
        Assert.Equal([2, 3, 4, 5, 2], tokenizer.Tokenize("a☃a"));
        Assert.Equal([2], tokenizer.Tokenize("a"));
        Assert.Equal(6, tokenizer.VocabularySize);
        Assert.Equal(0, tokenizer.UnknownId);
    }

    [Fact]
    public void MetaspaceSplitAndPrependSchemesMatchReference()
    {
        const string baseJson = """
            {"normalizer":null,"pre_tokenizer":{"type":"Metaspace","replacement":"▁","prepend_scheme":"SCHEME","split":true},
             "added_tokens":[{"id":6,"content":"[X]","normalized":false}],
             "model":{"type":"WordLevel","unk_token":"[UNK]","vocab":{"[UNK]":0,"▁hello":1,"▁world":2,"▁":3,"hello":4,"world":5,"[X]":6}}}
            """;
        StaticEmbeddingTokenizer first = StaticEmbeddingTokenizer.FromJson(baseJson.Replace("SCHEME", "first", StringComparison.Ordinal));
        StaticEmbeddingTokenizer never = StaticEmbeddingTokenizer.FromJson(baseJson.Replace("SCHEME", "never", StringComparison.Ordinal));

        Assert.Equal([1, 2], first.Tokenize("hello world"));
        Assert.Equal([1, 2], first.Tokenize(" hello world"));
        Assert.Equal([1, 3, 2], first.Tokenize("hello  world"));
        Assert.Equal([6, 4, 2], first.Tokenize("[X]hello world"));
        Assert.Equal([4, 2], never.Tokenize("hello world"));
        Assert.Equal([4], never.Tokenize("hello"));
        Assert.Equal(7, first.VocabularySize);
    }

    [Fact]
    public void WhitespaceSplitAndUnicodeNormalizersAreSupported()
    {
        StaticEmbeddingTokenizer split = StaticEmbeddingTokenizer.FromJson(
            """
            {"pre_tokenizer":{"type":"WhitespaceSplit"},
             "model":{"type":"WordLevel","unk_token":"[UNK]","vocab":{"[UNK]":0,"hello,":1,"world;":2}}}
            """);
        Assert.Equal([1, 2], split.Tokenize("hello, world;"));

        var cases = new (string Normalizer, string Input, string NormalizedToken)[]
        {
            ("NFC", "e\u0301", "é"),
            ("NFD", "é", "e\u0301"),
            ("NFKC", "ﬁ", "fi"),
            ("NFKD", "①", "1"),
        };

        const string template = """
            {"normalizer":{"type":"__NORMALIZER__"},
             "model":{"type":"WordLevel","unk_token":"[UNK]","vocab":{"[UNK]":0,"__TOKEN__":1}}}
            """;

        foreach ((string normalizer, string input, string token) in cases)
        {
            string json = template
                .Replace("__NORMALIZER__", normalizer, StringComparison.Ordinal)
                .Replace("__TOKEN__", token, StringComparison.Ordinal);
            StaticEmbeddingTokenizer tokenizer = StaticEmbeddingTokenizer.FromJson(json);
            Assert.Equal([1], tokenizer.Tokenize(input));
        }
    }

    [Fact]
    public void BertNormalizerUsesTheFrozenReferenceCategoryTables()
    {
        StaticEmbeddingTokenizer fixedLength =
            StaticEmbeddingTokenizer.FromDirectory(TokenizerDirectory("wordpiece-fixed-length"));

        // U+061D (new Arabic punctuation), U+0890/U+0891/U+08E2 (new format marks) and U+07FD
        // (new nonspacing mark) are not in the unicode_categories tables of tokenizers 0.21.4, so
        // the reference keeps them inside words instead of splitting or removing them.
        Assert.Empty(fixedLength.Tokenize("a\u061Db"));
        Assert.Empty(fixedLength.Tokenize("a\u0890b"));
        Assert.Empty(fixedLength.Tokenize("a\u0891b"));
        Assert.Empty(fixedLength.Tokenize("a\u08e2b"));
        Assert.Empty(fixedLength.Tokenize("a\u07fdb"));
        Assert.Equal([66], fixedLength.Tokenize("ab"));

        StaticEmbeddingTokenizer flags =
            StaticEmbeddingTokenizer.FromDirectory(TokenizerDirectory("wordpiece-added-flags"));
        Assert.Empty(flags.Tokenize("hello\u07fd"));
        Assert.Empty(flags.Tokenize("x\u061dhello"));
        Assert.Empty(flags.Tokenize("hello\u0890"));
        Assert.Equal([2], flags.Tokenize("hello"));
    }

    [Fact]
    public void Utf8JsonLoadMatchesStringLoadAndFingerprint()
    {
        string json = File.ReadAllText(Path.Combine(FixtureRoot, "wordpiece-fixed-length", "tokenizer.json"), Encoding.UTF8);
        StaticEmbeddingTokenizer fromString = StaticEmbeddingTokenizer.FromJson(json);
        StaticEmbeddingTokenizer fromBytes = StaticEmbeddingTokenizer.FromUtf8Json(Encoding.UTF8.GetBytes(json));

        Assert.Equal(fromString.Fingerprint, fromBytes.Fingerprint);
        Assert.Equal(fromString.MedianTokenLength, fromBytes.MedianTokenLength);
        Assert.Equal([29, 16, 30, 5], fromBytes.Tokenize("Hello world!"));
    }

    [Fact]
    public void BertCleanTextKeepsUnassignedCodePointsAndDropsPrivateUse()
    {
        const string json = """
            {"normalizer":{"type":"BertNormalizer","clean_text":true,"handle_chinese_chars":false,"strip_accents":false,"lowercase":false},
             "pre_tokenizer":{"type":"BertPreTokenizer"},
             "model":{"type":"WordPiece","unk_token":"[UNK]","vocab":{"[UNK]":0,"ab":1}}}
            """;
        StaticEmbeddingTokenizer tokenizer = StaticEmbeddingTokenizer.FromJson(json);

        Assert.Equal([1], tokenizer.Tokenize("ab"));
        Assert.Equal([1], tokenizer.Tokenize("a\uE000b"));
        Assert.Empty(tokenizer.Tokenize("a\U000A7B3Ab"));
    }

    [Theory]
    [InlineData("tiny")]
    [InlineData("multilingual-unigram")]
    [InlineData("wordpiece-fixed-length")]
    [InlineData("wordpiece-added-flags")]
    [InlineData("wordlevel-glove")]
    public void BinaryTokenizerSnapshotRoundTrips(string fixture)
    {
        string directory = Path.Combine(FixtureRoot, fixture);
        StaticEmbeddingTokenizer original = StaticEmbeddingTokenizer.FromDirectory(directory);
        byte[] snapshot = original.SerializeBinary();
        StaticEmbeddingTokenizer restored = StaticEmbeddingTokenizer.DeserializeBinary(snapshot);

        Assert.Equal(original.Fingerprint, restored.Fingerprint);
        Assert.Equal(original.VocabularySize, restored.VocabularySize);
        Assert.Equal(original.UnknownId, restored.UnknownId);
        Assert.Equal(original.MedianTokenLength, restored.MedianTokenLength);
        Assert.Equal(original.Tokenize("Hello, world! [PAD] café"), restored.Tokenize("Hello, world! [PAD] café"));
        Assert.Equal(original.Tokenize("a\u061db ①②③"), restored.Tokenize("a\u061db ①②③"));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.DeserializeBinary([1, 2, 3]));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.DeserializeBinary(snapshot[..^4]));
    }

    [Fact]
    public void ExtendedPipelinesRejectMalformedPartsAndUnsupportedConstructs()
    {
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"normalizer":{"type":"Precompiled","precompiled_charsmap":"%%%"}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"normalizer":{"type":"Precompiled","precompiled_charsmap":"AAAA"}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"normalizer":{"type":"Precompiled","precompiled_charsmap":"BAQAAA=="}}"""));
        Assert.Throws<NotSupportedException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"normalizer":{"type":"Replace","pattern":{"Regex":"(?=a)"},"content":" "}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"normalizer":{"type":"Replace","pattern":{"Regex":"["},"content":" "}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"normalizer":{"type":"Replace","pattern":{},"content":" "}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"normalizer":{"type":"Sequence","normalizers":{}}}"""));
        Assert.Throws<NotSupportedException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"normalizer":{"type":"ByteLevel"}}"""));

        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"pre_tokenizer":{"type":"FixedLength","length":0}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"pre_tokenizer":{"type":"Metaspace","replacement":"ab"}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"pre_tokenizer":{"type":"Metaspace","replacement":"▁","prepend_scheme":"sometimes"}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"pre_tokenizer":{"type":"Metaspace","replacement":"▁","add_prefix_space":false}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"pre_tokenizer":{"type":"Sequence","pretokenizers":{}}}"""));
        Assert.Throws<NotSupportedException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"pre_tokenizer":{"type":"ByteLevel"}}"""));

        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"model":{"type":"Unigram","unk_id":0,"vocab":[["x"]]}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"model":{"type":"Unigram","unk_id":2,"vocab":[["x",0.0]]}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"model":{"type":"WordLevel","unk_token":"[UNK]","vocab":{"a":0}}}"""));
        Assert.Throws<InvalidDataException>(() => StaticEmbeddingTokenizer.FromJson(
            """{"added_tokens":[{"id":0,"content":"x","lstrip":"yes"}],"model":{"type":"WordLevel","unk_token":"x","vocab":{"x":0}}}"""));
    }

    private static float[] Row(int id) => [(id + 1) / 10f, ((id % 3) + 1) / 2f];

    private static float[] MeanNormalized(int[] ids)
    {
        var mean = new float[2];

        foreach (int id in ids)
        {
            float[] row = Row(id);
            mean[0] += row[0];
            mean[1] += row[1];
        }

        mean[0] /= ids.Length;
        mean[1] /= ids.Length;
        float norm = MathF.Sqrt((mean[0] * mean[0]) + (mean[1] * mean[1]));
        mean[0] /= norm;
        mean[1] /= norm;
        return mean;
    }

    private static void AssertVector(ReadOnlySpan<float> actual, params float[] expected)
    {
        Assert.Equal(expected.Length, actual.Length);

        for (int i = 0; i < expected.Length; i++)
            Assert.InRange(Math.Abs(actual[i] - expected[i]), 0f, 1e-5f);
    }
}
