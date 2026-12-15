using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public sealed class SentenceSplitterTests
{
    [Theory]
    [InlineData("", new string[0])]
    [InlineData("   \n\t ", new string[0])]
    [InlineData("One sentence", new[] { "One sentence" })]
    [InlineData("One. Two.", new[] { "One.", "Two." })]
    [InlineData("  One.   Two.  ", new[] { "One.", "Two." })]
    [InlineData("One! Two? Three.", new[] { "One!", "Two?", "Three." })]
    [InlineData("Wait... What?", new[] { "Wait...", "What?" })]
    [InlineData("Dr. Smith went home. He slept.", new[] { "Dr. Smith went home.", "He slept." })]
    [InlineData("e.g. this and that. Next.", new[] { "e.g. this and that.", "Next." })]
    [InlineData("J. R. R. Tolkien wrote it. Then.", new[] { "J. R. R. Tolkien wrote it.", "Then." })]
    [InlineData("The U.S. Army is large. It is.", new[] { "The U.S. Army is large.", "It is." })]
    [InlineData("Version 3.14 is out. Yes.", new[] { "Version 3.14 is out.", "Yes." })]
    [InlineData("Visit example.com. Then leave.", new[] { "Visit example.com.", "Then leave." })]
    [InlineData("He said \"stop.\" Then left.", new[] { "He said \"stop.\"", "Then left." })]
    [InlineData("First paragraph.\n\nSecond paragraph.", new[] { "First paragraph.", "Second paragraph." })]
    [InlineData("Hard wrapped\nline continues here.", new[] { "Hard wrapped\nline continues here." })]
    [InlineData("Été. À bientôt.", new[] { "Été.", "À bientôt." })]
    [InlineData("Ends with a period.", new[] { "Ends with a period." })]
    [InlineData("No terminator", new[] { "No terminator" })]
    public void Split_ReturnsTheSentences(string text, string[] expected)
    {
        IReadOnlyList<SentenceSpan> spans = SentenceSplitter.Default.Split(text);

        Assert.Equal(expected, spans.Select(span => span.Slice(text)).ToArray());
    }

    [Fact]
    public void Split_ProducesOrderedNonOverlappingTrimmedSpans()
    {
        const string text = "  First one.  Second one! Third one?  ";

        IReadOnlyList<SentenceSpan> spans = SentenceSplitter.Default.Split(text);

        Assert.Equal(3, spans.Count);

        for (int i = 0; i < spans.Count; i++)
        {
            Assert.True(spans[i].Length > 0);
            Assert.False(char.IsWhiteSpace(text[spans[i].Start]));
            Assert.False(char.IsWhiteSpace(text[spans[i].End - 1]));

            if (i > 0)
                Assert.True(spans[i - 1].End <= spans[i].Start);
        }
    }

    [Fact]
    public void Split_WithAConfiguredAbbreviation_DoesNotBreak()
    {
        var splitter = new SentenceSplitter(new SentenceSplitterOptions
        {
            Abbreviations = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "xyz" },
        });

        IReadOnlyList<SentenceSpan> spans = splitter.Split("Xyz. Next.");

        Assert.Single(spans);
        Assert.Equal("Xyz. Next.", spans[0].Slice("Xyz. Next."));
    }

    [Fact]
    public void Split_WithoutTheOverride_Breaks()
    {
        IReadOnlyList<SentenceSpan> spans = SentenceSplitter.Default.Split("Xyz. Next.");

        Assert.Equal(2, spans.Count);
    }

    [Fact]
    public void DefaultAbbreviations_AreExposedAndCaseInsensitive()
    {
        Assert.Contains("dr", SentenceSplitter.Default.Abbreviations);
        Assert.Contains("Mme", SentenceSplitter.Default.Abbreviations);
    }

    [Fact]
    public void Split_OfNull_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => SentenceSplitter.Default.Split((string)null!));
    }
}
