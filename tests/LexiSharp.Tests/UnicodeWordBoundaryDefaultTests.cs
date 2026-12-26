using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Under <see cref="WordSegmentation.UnicodeWordBoundaries"/> standalone one-code-point terms
/// (symbols, emoji, Han ideographs and Hiragana) are kept even when
/// <see cref="TokenizerOptions.KeepSingleCharTerms"/> keeps its default <c>false</c>; ordinary
/// single-character word terms still follow that option.
/// </summary>
public class UnicodeWordBoundaryDefaultTests
{
    private static Tokenizer Segmenter() => new(new TokenizerOptions
    {
        WordSegmentation = WordSegmentation.UnicodeWordBoundaries,
    });

    [Fact]
    public void Uax29KeepsSingleCharacterIdeographsAndKanaByDefault()
    {
        Assert.Equal(["東", "京"], Segmenter().Tokenize("東京"));
        Assert.Equal(["き", "ょ", "う"], Segmenter().Tokenize("きょう"));
    }

    [Fact]
    public void Uax29KeepsSingleCharacterEmojiAndSymbolsByDefault()
    {
        Assert.Equal(["👍"], Segmenter().Tokenize("👍"));
        Assert.Equal(["✔"], Segmenter().Tokenize("✔"));
    }

    [Fact]
    public void Uax29StillHonoursTheOptionForOrdinarySingleCharacterWordTerms()
    {
        Assert.Empty(Segmenter().Tokenize("a b"));

        var explicitlyOn = new Tokenizer(new TokenizerOptions
        {
            WordSegmentation = WordSegmentation.UnicodeWordBoundaries,
            KeepSingleCharTerms = true,
        });

        Assert.Equal(["a", "b"], explicitlyOn.Tokenize("a b"));
    }

    [Fact]
    public void FlatScannerKeepsTheSingleCharacterOption()
    {
        Assert.Empty(new Tokenizer().Tokenize("a b"));
        Assert.Equal(["a", "b"], new Tokenizer(new TokenizerOptions { KeepSingleCharTerms = true }).Tokenize("a b"));
    }

    [Fact]
    public void Uax29SingleCharacterSpansStayOnTheSourceCharacters()
    {
        IReadOnlyList<TokenSpan> spans = Segmenter().TokenizeWithSpans("東👍");

        Assert.Equal(["東", "👍"], spans.Select(span => span.Term));
        Assert.Equal([0, 1], spans.Select(span => span.Start));
        Assert.Equal([1, 2], spans.Select(span => span.Length));
    }
}
