using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class SuggestionTests
{
    private static InMemoryTextIndex Corpus(params string[] texts)
    {
        var index = new InMemoryTextIndex();

        for (int i = 0; i < texts.Length; i++)
            index.Add(new SearchDocument("d" + i, texts[i]));

        return index;
    }

    [Fact]
    public void Suggest_CorrectsSeveralUnknownWordsAndReportsOffsets()
    {
        var index = Corpus("machine learning", "machine translation", "deep learning");
        var suggester = new QuerySuggester(index);

        var suggestions = suggester.Suggest("machin lerning");
        var suggestion = suggestions[0];

        Assert.Equal("machine learning", suggestion.Text);
        Assert.Equal(2, suggestion.Edits);
        Assert.Equal(2, suggestion.Corrections.Count);
        Assert.Equal("machin", suggestion.Corrections[0].Original);
        Assert.Equal("machine", suggestion.Corrections[0].Replacement);
        Assert.Equal(0, suggestion.Corrections[0].StartOffset);
        Assert.Equal(6, suggestion.Corrections[0].EndOffset);
        Assert.Equal("lerning", suggestion.Corrections[1].Original);
        Assert.Equal("learning", suggestion.Corrections[1].Replacement);
        Assert.Equal(7, suggestion.Corrections[1].StartOffset);
        Assert.Equal(14, suggestion.Corrections[1].EndOffset);
    }

    [Fact]
    public void Suggest_LeavesAKnownQueryAlone()
    {
        var index = Corpus("machine learning", "machine translation");

        Assert.Empty(new QuerySuggester(index).Suggest("machine learning"));
    }

    [Fact]
    public void Suggest_RanksFrequentCandidatesBeforeRareOnes()
    {
        var index = Corpus("cat", "cat", "cat", "cut");
        var options = new QuerySuggestionOptions
        {
            OneEditMinLength = 3,
            PreservePrefixLength = 0,
            MaxSuggestions = 2,
        };

        var suggestions = new QuerySuggester(index).Suggest("cot", options);

        Assert.Equal(2, suggestions.Count);
        Assert.Equal("cat", suggestions[0].Text);
        Assert.Equal("cut", suggestions[1].Text);
    }

    [Fact]
    public void Suggest_UsesOrdinalOrderAsTheTieBreak()
    {
        var index = Corpus("cat", "bat");
        var options = new QuerySuggestionOptions
        {
            OneEditMinLength = 3,
            PreservePrefixLength = 0,
            MaxSuggestions = 1,
        };

        var suggestion = Assert.Single(new QuerySuggester(index).Suggest("kat", options));

        Assert.Equal("bat", suggestion.Text);
    }

    [Fact]
    public void Suggest_RespectsMinLengthAndEditBudget()
    {
        var index = Corpus("cat", "cart");

        Assert.Empty(new QuerySuggester(index).Suggest("kat"));
        Assert.Empty(new QuerySuggester(index).Suggest("zzzzzz"));
        Assert.NotEmpty(new QuerySuggester(index).Suggest("kat", new QuerySuggestionOptions
        {
            OneEditMinLength = 3,
            PreservePrefixLength = 0,
        }));
    }

    [Fact]
    public void Suggest_PopularModeCorrectsAKnownWordToAMuchFrequentOne()
    {
        var texts = new List<string> { "cot" };
        for (int i = 0; i < 20; i++)
            texts.Add("coat");
        var index = Corpus(texts.ToArray());
        var options = new QuerySuggestionOptions
        {
            Mode = QuerySuggestionMode.Popular,
            OneEditMinLength = 3,
            PopularFactor = 10,
        };
        var suggester = new QuerySuggester(index);

        Assert.Empty(suggester.Suggest("cot"));
        var suggestion = Assert.Single(suggester.Suggest("cot", options));
        Assert.Equal("coat", suggestion.Text);
        Assert.Single(suggestion.Corrections);

        Assert.Empty(suggester.Suggest("cot", options with { PopularFactor = 25 }));
    }

    [Fact]
    public void Suggest_UsesACustomCorrectorWhenProvided()
    {
        var index = Corpus("machine");
        var corrector = new FixedCorrector(("machine", 1.0));
        var suggester = new QuerySuggester(index, corrector: corrector);

        var suggestion = Assert.Single(suggester.Suggest("machin"));

        Assert.Equal("machine", suggestion.Text);
    }

    [Fact]
    public void Suggest_InvalidOptionsThrow()
    {
        var index = Corpus("machine");
        var suggester = new QuerySuggester(index);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            suggester.Suggest("machin", new QuerySuggestionOptions { MaxSuggestions = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            suggester.Suggest("machin", new QuerySuggestionOptions { MaxEdits = 9 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            suggester.Suggest("machin", new QuerySuggestionOptions { BeamWidth = 0 }));
    }

    [Fact]
    public void TypedIndex_ExposesSuggestions()
    {
        var index = new LexiSharpIndex<Document>(o =>
        {
            o.Id = d => d.Id;
            o.Text = d => d.Text;
        });

        index.Add(new Document("1", "machine learning"));

        var suggestion = index.Suggest("machin lerning")[0];

        Assert.Equal("machine learning", suggestion.Text);
    }

    [Fact]
    public void SuggestTerms_ReturnsPrefixMatchesByFrequency()
    {
        var index = Corpus("carpet", "carpet", "carpet", "car", "car", "cart", "cat");
        var suggester = new TermSuggester(index);

        var terms = suggester.Suggest("car");

        Assert.Equal(
            ["carpet", "car", "cart"],
            terms.Select(term => term.Term));
        Assert.Equal(3, terms[0].DocumentFrequency);
    }

    [Fact]
    public void SuggestTerms_NormalizesThePrefixAndHonorsLimits()
    {
        var index = Corpus("carpet", "car", "cart", "cat");
        var suggester = new TermSuggester(index);

        Assert.Equal(["car", "carpet"], suggester.Suggest("CAR", max: 2).Select(term => term.Term));
        Assert.Equal(["carpet"], suggester.Suggest("CARP").Select(term => term.Term));
        Assert.Empty(suggester.Suggest("car", minPrefixLength: 4));
        Assert.Empty(suggester.Suggest("car", max: 0));
        Assert.Empty(suggester.Suggest("zzz"));
    }

    [Fact]
    public void SuggestTerms_WorksOnSegmentedStore()
    {
        string directory = Path.Combine(Path.GetTempPath(), "lexisharp-suggest-" + Guid.NewGuid().ToString("N"));

        try
        {
            using var store = new SegmentedTextIndex(directory, Tokenizer.Default);
            store.Add(new SearchDocument("1", "carpet carpet carpet"));
            store.Add(new SearchDocument("2", "car cart cat"));
            using var committed = store.Commit();

            var terms = new TermSuggester(committed).Suggest("car");

            Assert.Equal(["car", "carpet", "cart"], terms.Select(term => term.Term));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TypedIndex_ExposesTermSuggestions()
    {
        var index = new LexiSharpIndex<Document>(o =>
        {
            o.Id = d => d.Id;
            o.Text = d => d.Text;
        });

        index.Add(new Document("1", "carpet carpet"));
        index.Add(new Document("2", "car"));
        index.Add(new Document("3", "carpet"));

        Assert.Equal(["carpet", "car"], index.SuggestTerms("car").Select(term => term.Term));
    }

    private sealed class FixedCorrector(params (string Term, double Weight)[] candidates) : ITermCorrector
    {
        public string Name => "fixed";

        public IReadOnlyList<(string Term, double Weight)> Correct(string term) => candidates;
    }

    private sealed record Document(string Id, string Text);
}
