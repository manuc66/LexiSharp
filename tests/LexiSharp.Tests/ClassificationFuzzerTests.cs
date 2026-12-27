using LexiSharp.Classification;
using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Model-based fuzz of incremental classification: any sequence of Learn/Unlearn operations that
/// leaves the same multiset of documents as a fresh Train must produce the same predictions,
/// ranking, vocabulary overlap and selected terms.
/// </summary>
public sealed class ClassificationFuzzerTests
{
    private static readonly string[] Terms =
        { "alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta" };

    private static readonly NaiveBayesOptions[] OptionSets =
    {
        new(),
        new() { IdfMode = IdfMode.DocumentCount },
        new() { IdfMode = IdfMode.ClassCount },
        new() { Alpha = 0.25 },
        new() { Alpha = 50.0 },
        new() { SmoothPriors = true },
        new() { SkipOutOfVocabularyTokens = true },
        new() { Temperature = 0.5 },
        new() { Temperature = 4.0 },
        new() { Complement = true },
        new() { Complement = true, IdfMode = IdfMode.DocumentCount },
        new()
        {
            Complement = true, IdfMode = IdfMode.ClassCount, Alpha = 2.0,
            SmoothPriors = true, SkipOutOfVocabularyTokens = true, Temperature = 0.75,
        },
        new() { ClassSpecific = true },
        new() { ClassSpecific = true, ClassSpecificThreshold = 100.0 },
        new() { ClassSpecific = true, ClassSpecificThreshold = 0.0, IdfMode = IdfMode.DocumentCount },
        new() { ClassSpecific = true, SmoothPriors = true, Alpha = 0.5, Temperature = 0.75 },
    };

    [Fact]
    public void LearnAndUnlearn_StayEquivalentToFreshTrain()
    {
        var rng = new Random(424242);

        for (int seed = 0; seed < 150; seed++)
        {
            NaiveBayesOptions options = OptionSets[rng.Next(OptionSets.Length)];
            var classifier = new NaiveBayesClassifier(options: options);
            var live = new List<SearchDocument>();
            var id = 0;

            for (int step = 0; step < 18; step++)
            {
                if (live.Count > 0 && rng.NextDouble() < 0.35)
                {
                    int index = rng.Next(live.Count);
                    SearchDocument retracted = live[index];
                    classifier.Unlearn(retracted);
                    live.RemoveAt(index);
                }
                else
                {
                    string[] categories = { "A", "B", "C" };
                    int termCount = rng.Next(0, 5);
                    var tokens = new List<string>(termCount);
                    for (int t = 0; t < termCount; t++)
                        tokens.Add(Terms[rng.Next(Terms.Length)]);

                    var document = new SearchDocument(
                        $"d{id++}",
                        string.Join(' ', tokens),
                        Category: categories[rng.Next(categories.Length)]);
                    classifier.Learn(document);
                    live.Add(document);
                }

                var fresh = new NaiveBayesClassifier(options: options);
                fresh.Train(live);

                foreach (string category in new[] { "A", "B", "C" })
                {
                    var expectedTerms = fresh.SelectedTerms(category);
                    var actualTerms = classifier.SelectedTerms(category);
                    Assert.True(
                        expectedTerms.SetEquals(actualTerms),
                        $"seed={seed} step={step} category={category} options=({Describe(options)}): " +
                        $"selected terms [{string.Join(",", expectedTerms.Order())}] != [{string.Join(",", actualTerms.Order())}]");
                }

                foreach (string query in new[]
                         {
                             "alpha", "beta gamma", "zeta zeta delta", "unknown term",
                             "", "alpha beta gamma delta epsilon zeta eta theta",
                         })
                {
                    var expected = fresh.Predict(query, limit: 10);
                    var actual = classifier.Predict(query, limit: 10);

                    string detail = $"docs=[{string.Join("; ", live.Select(d => d.Category + ":" + d.Text))}] " +
                        $"expected=[{string.Join(", ", expected.Select(r => r.Category + "=" + r.Probability.ToString("R")))}] " +
                        $"actual=[{string.Join(", ", actual.Select(r => r.Category + "=" + r.Probability.ToString("R")))}]";

                    Assert.True(
                        expected.Count == actual.Count,
                        $"seed={seed} step={step} query='{query}' options=({Describe(options)}): count {expected.Count} != {actual.Count} {detail}");

                    for (int i = 0; i < expected.Count; i++)
                    {
                        Assert.True(
                            expected[i].Category == actual[i].Category,
                            $"seed={seed} step={step} query='{query}' rank={i} options=({Describe(options)}): " +
                            $"category {expected[i].Category} != {actual[i].Category} {detail}");
                        Assert.True(
                            Math.Abs(expected[i].Probability - actual[i].Probability) <= 1e-10,
                            $"seed={seed} step={step} query='{query}' rank={i} options=({Describe(options)}): " +
                            $"probability {expected[i].Probability:R} != {actual[i].Probability:R} {detail}");
                    }
                }
            }
        }
    }

    private static string Describe(NaiveBayesOptions options) =>
        $"Idf={options.IdfMode}, Alpha={options.Alpha}, SmoothPriors={options.SmoothPriors}, " +
        $"SkipOov={options.SkipOutOfVocabularyTokens}, Temp={options.Temperature}, " +
        $"Complement={options.Complement}, ClassSpecific={options.ClassSpecific}, " +
        $"Threshold={options.ClassSpecificThreshold}";
}
