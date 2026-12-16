using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using Xunit;

namespace LexiSharp.Tests;

public sealed class FeatureSelectorTests
{
    private static readonly SearchDocument[] Corpus =
    {
        new("a1", "apple banana common", Category: "Fruit"),
        new("a2", "apple banana common", Category: "Fruit"),
        new("a3", "apple fruit common", Category: "Fruit"),
        new("b1", "car truck common", Category: "Vehicle"),
        new("b2", "car truck common", Category: "Vehicle"),
        new("b3", "car engine common", Category: "Vehicle"),
    };

    [Fact]
    public void Select_KeepsTheTermsThatConcentrateInACategory()
    {
        FeatureSelection selection = FeatureSelector.Select(Corpus, new FeatureSelectionOptions { MaxTerms = 2 });

        Assert.Equal(new HashSet<string>(StringComparer.Ordinal) { "apple", "car" }, selection.Terms);
        Assert.Equal(2, selection.Scores.Count);
        Assert.True(selection.Scores["apple"] > 0);
        Assert.True(selection.Scores["apple"] >= selection.Scores["car"]);
        Assert.DoesNotContain("common", selection.Terms);
    }

    [Fact]
    public void Select_BreaksScoreTiesByOrdinalTermOrder()
    {
        // apple and car are perfectly symmetric in this corpus, so the ordinal-first term wins.
        FeatureSelection selection = FeatureSelector.Select(Corpus, new FeatureSelectionOptions { MaxTerms = 1 });

        Assert.Equal(new HashSet<string>(StringComparer.Ordinal) { "apple" }, selection.Terms);
    }

    [Fact]
    public void Select_WithADocumentFrequencyFloor_ExcludesRareTerms()
    {
        FeatureSelection selection = FeatureSelector.Select(
            Corpus,
            new FeatureSelectionOptions { MaxTerms = 100, MinDocumentFrequency = 3 });

        Assert.Equal(new HashSet<string>(StringComparer.Ordinal) { "apple", "car", "common" }, selection.Terms);
    }

    [Fact]
    public void Select_WithACapAboveTheVocabulary_KeepsEveryEligibleTerm()
    {
        FeatureSelection selection = FeatureSelector.Select(Corpus, new FeatureSelectionOptions { MaxTerms = 10_000 });

        Assert.Equal(7, selection.Terms.Count);
    }

    [Fact]
    public void Select_IsDeterministic()
    {
        FeatureSelection first = FeatureSelector.Select(Corpus, new FeatureSelectionOptions { MaxTerms = 3 });
        FeatureSelection second = FeatureSelector.Select(Corpus, new FeatureSelectionOptions { MaxTerms = 3 });

        Assert.Equal(first.Terms, second.Terms);
        Assert.Equal(first.Scores, second.Scores);
    }

    [Fact]
    public void Select_OfAnEmptyCorpus_Throws()
    {
        Assert.Throws<ArgumentException>(() => FeatureSelector.Select(Array.Empty<SearchDocument>()));
    }

    [Fact]
    public void Select_OfAnUnlabelledDocument_Throws()
    {
        Assert.Throws<ArgumentException>(() => FeatureSelector.Select(new[]
        {
            new SearchDocument("1", "apple banana"),
        }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public void Select_WithANonPositiveTermCap_Throws(int maxTerms)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FeatureSelector.Select(Corpus, new FeatureSelectionOptions { MaxTerms = maxTerms }));
    }

    [Fact]
    public void FilterDocuments_KeepsOnlySelectedTokensAndPreservesTheRest()
    {
        FeatureSelection selection = FeatureSelector.Select(Corpus, new FeatureSelectionOptions { MaxTerms = 2 });

        IReadOnlyList<SearchDocument> filtered = FeatureSelector.FilterDocuments(selection, Corpus);

        Assert.Equal(6, filtered.Count);
        Assert.Equal("apple", filtered[0].Text);
        Assert.Equal("a1", filtered[0].Id);
        Assert.Equal("Fruit", filtered[0].Category);
        Assert.Equal("car", filtered[3].Text);
        Assert.Equal("Vehicle", filtered[3].Category);
    }

    [Fact]
    public void FilterText_KeepsSelectedTokensInReadingOrder()
    {
        FeatureSelection selection = FeatureSelector.Select(Corpus, new FeatureSelectionOptions { MaxTerms = 2 });

        Assert.Equal("car apple", FeatureSelector.FilterText(selection, "the car and an apple"));
        Assert.Equal("", FeatureSelector.FilterText(selection, "nothing selected here"));
    }

    [Fact]
    public void FilterText_WithTheSelectionTokenizer_UsesItsTermSpace()
    {
        var tokenizer = new Tokenizer(new TokenizerOptions { NGramMin = 2, NGramMax = 2 });
        FeatureSelection selection = FeatureSelector.Select(
            Corpus,
            new FeatureSelectionOptions { MaxTerms = 2, Tokenizer = tokenizer });

        string filtered = FeatureSelector.FilterText(selection, "apple banana", tokenizer);

        Assert.Equal(2, filtered.Split(' ').Length);
    }

    [Fact]
    public void AClassifierTrainedOnAFilteredCorpus_ReadsFilteredPredictions()
    {
        SearchDocument[] train =
        {
            new("b1", "invoice payment billing statement", Category: "Billing"),
            new("b2", "invoice payment billing refund", Category: "Billing"),
            new("b3", "invoice amount billing due", Category: "Billing"),
            new("s1", "delivery shipping parcel tracking", Category: "Shipping"),
            new("s2", "delivery shipping parcel courier", Category: "Shipping"),
            new("s3", "delivery amount shipping arrived", Category: "Shipping"),
        };

        FeatureSelection selection = FeatureSelector.Select(train, new FeatureSelectionOptions { MaxTerms = 6 });
        IReadOnlyList<SearchDocument> filteredTrain = FeatureSelector.FilterDocuments(selection, train);

        var model = new NaiveBayesClassifier();
        model.Train(filteredTrain);

        Assert.Equal("Billing", model.PredictBest(FeatureSelector.FilterText(selection, "my invoice please")));
        Assert.Equal("Shipping", model.PredictBest(FeatureSelector.FilterText(selection, "where is my parcel")));
    }
}
