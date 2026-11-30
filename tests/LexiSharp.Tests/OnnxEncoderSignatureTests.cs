using LexiSharp.Onnx;
using Xunit;

namespace LexiSharp.Tests;

public sealed class OnnxEncoderSignatureTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private static OnnxTextEncoderOptions Options(
        string model = "tiny-encoder.onnx",
        string outputName = "last_hidden_state",
        string queryPrefix = "",
        string passagePrefix = "") =>
        new()
        {
            ModelPath = Fixture(model),
            Tokenizer = new BertWordPieceTokenizer(Fixture("vocab.txt")),
            OutputName = outputName,
            QueryPrefix = queryPrefix,
            PassagePrefix = passagePrefix,
        };

    [Fact]
    public void EmbeddingSignature_DoesNotCollideWhenPrefixesContainDelimiters()
    {
        using var first = new OnnxTextEncoder(Options(queryPrefix: "a|b", passagePrefix: "c"));
        using var second = new OnnxTextEncoder(Options(queryPrefix: "a", passagePrefix: "b|c"));

        Assert.NotEqual(first.EmbeddingSignature, second.EmbeddingSignature);
    }

    [Fact]
    public void EmbeddingSignature_IncludesSelectedOutputName()
    {
        using var tokenLevel = new OnnxTextEncoder(Options("tiny-encoder-two-outputs.onnx", "last_hidden_state"));
        using var alternate = new OnnxTextEncoder(Options("tiny-encoder-two-outputs.onnx", "alternate_hidden_state"));

        Assert.NotEqual(tokenLevel.EmbeddingSignature, alternate.EmbeddingSignature);
        Assert.Equal(
            tokenLevel.GetTextEmbedding("hello").ToArray(),
            alternate.GetTextEmbedding("hello").ToArray());
    }

    [Fact]
    public void EmbeddingSignature_IsStableForEquivalentConfiguration()
    {
        using var first = new OnnxTextEncoder(Options(queryPrefix: "query: ", passagePrefix: "passage: "));
        using var second = new OnnxTextEncoder(Options(queryPrefix: "query: ", passagePrefix: "passage: "));

        Assert.Equal(first.EmbeddingSignature, second.EmbeddingSignature);
    }
}
