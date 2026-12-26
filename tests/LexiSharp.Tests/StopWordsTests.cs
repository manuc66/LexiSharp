using System.Security.Cryptography;
using System.Text;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public class StopWordsTests
{
    [Fact]
    public void English_ContainsCommonFunctionWords()
    {
        foreach (var word in new[] { "the", "and", "of", "you", "is", "that" })
            Assert.Contains(word, StopWords.English);
    }

    [Fact]
    public void English_ExcludesContentWords()
    {
        foreach (var word in new[] { "engine", "neural", "retrieval", "kitten" })
            Assert.DoesNotContain(word, StopWords.English);
    }

    [Fact]
    public void English_IsCaseSensitive()
    {
        // The built-in list is an Ordinal set of lowercase words, matching the normalized
        // terms produced by the tokenizer.
        Assert.DoesNotContain("The", StopWords.English);
        Assert.Contains("the", StopWords.English);
    }

    [Fact]
    public void EnglishFunction_HasTheConventionalThirtyThreeWords()
    {
        // The exact contents matter: a list that silently gained or lost a word would produce a
        // different index, and an index built from it would no longer be comparable with the
        // published BM25 measurements the set exists for. The count is the cheap guard.
        Assert.Equal(33, StopWords.EnglishFunction.Count);

        foreach (var word in new[] { "a", "an", "and", "the", "with", "will", "not", "such" })
            Assert.Contains(word, StopWords.EnglishFunction);
    }

    [Fact]
    public void EnglishFunction_KeepsWordsTheTokenizerWouldOtherwiseDrop()
    {
        // "i" survives the conventional English stop list and must survive here too, or a
        // single-character term goes missing from the index for a reason that has nothing to do
        // with stop words.
        Assert.DoesNotContain("i", StopWords.EnglishFunction);

        // A subset of the larger list, so a caller can reason about the difference in one step.
        Assert.True(StopWords.EnglishFunction.IsProperSubsetOf(StopWords.English));
    }

    [Fact]
    public void EnglishFunction_IsNotTheDefault()
    {
        // Changing the default list would invalidate every recorded baseline in this repository.
        Assert.NotSame(StopWords.English, StopWords.EnglishFunction);
        Assert.True(StopWords.English.Count > StopWords.EnglishFunction.Count);
    }

    [Fact]
    public void Terrier_HasTheSevenHundredThirtyThreeWordList()
    {
        Assert.Equal(733, StopWords.Terrier.Count);

        foreach (var word in new[] { "what", "how", "does", "have", "been", "about", "much", "information" })
            Assert.Contains(word, StopWords.Terrier);

        foreach (var word in new[] { "coronavirus", "covid", "origin", "retrieval" })
            Assert.DoesNotContain(word, StopWords.Terrier);

        // Pins every word rather than just the count: the digest is over the sorted set joined by
        // newlines, so reordering the source does not move it but adding or dropping a word does.
        string digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(
            string.Join("\n", StopWords.Terrier.OrderBy(word => word, StringComparer.Ordinal))))).ToLowerInvariant();
        Assert.Equal("eba8a492e8bfb488e1d133faa6dc7337", digest);
    }

    [Fact]
    public void Terrier_IsNotEnglishFunction_AndDiffersOnWill()
    {
        // 32 of the 33 Lucene function words are in the Terrier list; Terrier's list omits "will".
        Assert.NotSame(StopWords.Terrier, StopWords.EnglishFunction);
        Assert.Equal(32, StopWords.EnglishFunction.Count(StopWords.Terrier.Contains));
        Assert.Equal(new[] { "will" }, StopWords.EnglishFunction.Except(StopWords.Terrier).ToArray());
    }

    [Fact]
    public void Terrier_RemovesQuestionWordsThatEnglishFunctionKeeps()
    {
        var terrierOptions = new TokenizerOptions
        {
            Stemmer = new PorterStemmer(),
            RemoveStopWords = true,
            StopWords = StopWords.Terrier,
        };
        var luceneOptions = new TokenizerOptions
        {
            Stemmer = new PorterStemmer(),
            RemoveStopWords = true,
            StopWords = StopWords.EnglishFunction,
        };

        string[] terrier = new Tokenizer(terrierOptions).Tokenize("What is the origin of COVID-19?").ToArray();
        string[] lucene = new Tokenizer(luceneOptions).Tokenize("What is the origin of COVID-19?").ToArray();

        Assert.DoesNotContain("what", terrier);
        Assert.DoesNotContain("is", terrier);
        Assert.Contains("origin", terrier);
        Assert.Contains("what", lucene);
    }

    [Fact]
    public void Create_BuildsAnOrdinalSet()
    {
        var set = StopWords.Create("foo", "bar");

        Assert.True(set.Contains("foo"));
        Assert.True(set.Contains("bar"));
        Assert.False(set.Contains("baz"));
        Assert.False(set.Contains("FOO"));
    }
}
