using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public sealed class TokenizerOptionsRegressionTests
{
    [Fact]
    public void CORE_009_SymbolTermsAreEmittedByFlatSegmentation()
    {
        var tokenizer = new Tokenizer(new TokenizerOptions
        {
            SymbolTerms = "©",
            KeepSingleCharTerms = true,
        });

        Assert.Equal(["a", "©", "b"], tokenizer.Tokenize("a©b"));
        Assert.Equal(-1, tokenizer.TokenizeNormalized("a©b", new NormalizedTerm[3]));
    }

    [Fact]
    public void CORE_010_CustomStopWordsAreCaseInsensitive()
    {
        var tokenizer = new Tokenizer(new TokenizerOptions
        {
            RemoveStopWords = true,
            StopWords = new HashSet<string>(StringComparer.Ordinal) { "THE" },
        });

        Assert.Equal(["cat"], tokenizer.Tokenize("THE the The cat"));
    }
}
