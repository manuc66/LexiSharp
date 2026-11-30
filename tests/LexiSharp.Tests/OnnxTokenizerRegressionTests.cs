using LexiSharp.Onnx;
using Xunit;

namespace LexiSharp.Tests;

public sealed class OnnxTokenizerRegressionTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    [Fact]
    public void BertWordPiece_PartiallyUnknownWordEmitsOneUnknownAfterKnownPrefix()
    {
        var tokenizer = new BertWordPieceTokenizer(["[PAD]", "[UNK]", "[CLS]", "[SEP]", "play"]);

        Assert.Equal([4, 1], tokenizer.WordPieceIds("playing"));
    }

    [Fact]
    public void BertWordPiece_KeepsCompletedPiecesAndEmitsOneUnknownForRemainingSuffix()
    {
        var tokenizer = new BertWordPieceTokenizer(["[PAD]", "[UNK]", "[CLS]", "[SEP]", "un", "##play"]);

        Assert.Equal([4, 5, 1], tokenizer.WordPieceIds("unplayable"));
    }

    [Fact]
    public void BertWordPiece_KeepsGreedyPiecesWhenTheWholeWordIsKnown()
    {
        var tokenizer = new BertWordPieceTokenizer(["[PAD]", "[UNK]", "[CLS]", "[SEP]", "play", "##ing"]);

        Assert.Equal([4, 5], tokenizer.WordPieceIds("playing"));
    }

    [Fact]
    public void BertWordPiece_EmitsOneUnknownPerUnknownWord()
    {
        var tokenizer = new BertWordPieceTokenizer(["[PAD]", "[UNK]", "[CLS]", "[SEP]", "play"]);

        Assert.Equal([1, 1], tokenizer.WordPieceIds("zzzz qqqq"));
    }

    [Fact]
    public void SentencePieceFingerprint_DistinguishesDifferentIdMaps()
    {
        var plusOne = new SentencePieceOnnxTokenizer(
            Fixture("tiny-sp.model"),
            new SentencePieceOnnxTokenizerOptions { IdMap = id => id + 1 });
        var plusTwo = new SentencePieceOnnxTokenizer(
            Fixture("tiny-sp.model"),
            new SentencePieceOnnxTokenizerOptions { IdMap = id => id + 2 });

        Assert.NotEqual(plusOne.Fingerprint, plusTwo.Fingerprint);
    }

    [Fact]
    public void SentencePieceFingerprint_IsStableForEquivalentIdMaps()
    {
        var first = new SentencePieceOnnxTokenizer(
            Fixture("tiny-sp.model"),
            new SentencePieceOnnxTokenizerOptions { IdMap = id => id + 1 });
        var second = new SentencePieceOnnxTokenizer(
            Fixture("tiny-sp.model"),
            new SentencePieceOnnxTokenizerOptions { IdMap = id => id + 1 });

        Assert.Equal(first.Fingerprint, second.Fingerprint);
    }

    [Fact]
    public void SentencePieceFingerprint_DistinguishesNoMapFromAMap()
    {
        var plain = new SentencePieceOnnxTokenizer(Fixture("tiny-sp.model"));
        var mapped = new SentencePieceOnnxTokenizer(
            Fixture("tiny-sp.model"),
            new SentencePieceOnnxTokenizerOptions { IdMap = id => id });

        Assert.NotEqual(plain.Fingerprint, mapped.Fingerprint);
    }

    [Fact]
    public void SentencePieceFingerprint_IncludesPairSeparator()
    {
        var first = new SentencePieceOnnxTokenizer(
            Fixture("tiny-sp.model"),
            new SentencePieceOnnxTokenizerOptions { PairSeparatorId = 2 });
        var second = new SentencePieceOnnxTokenizer(
            Fixture("tiny-sp.model"),
            new SentencePieceOnnxTokenizerOptions { PairSeparatorId = 3 });

        Assert.NotEqual(first.Fingerprint, second.Fingerprint);
    }
}
