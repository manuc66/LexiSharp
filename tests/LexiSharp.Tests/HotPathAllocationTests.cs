using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using LexiSharp.Ranking;
using Xunit;
using Xunit.Abstractions;

namespace LexiSharp.Tests;

/// <summary>
/// Allocation pins for the components added in 1.2.0. The numbers are measured with
/// <see cref="GC.GetAllocatedBytesForCurrentThread"/>, which is exact and deterministic, rather
/// than with a stopwatch, which is not.
/// </summary>
/// <remarks>
/// The budgets are per call after warm-up and include whatever the component must return. They sit
/// above the measured value with room for a runtime change, and below the pre-optimization figure
/// so a regression to the old shape fails: the language detector was 18.5 KB, the temporal prior
/// 1.5 KB, the entity extractor 4.1 KB, and the Damerau corrector allocated a matrix per vocabulary
/// term.
/// </remarks>
public class HotPathAllocationTests
{
    private readonly ITestOutputHelper _output;

    public HotPathAllocationTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void NewComponentsStayWithinTheirAllocationBudgets()
    {
        var tokenizer = Tokenizer.Default;
        var french = "Le développement de la bibliothèque est dans le dépôt avec les autres projets et les documents importants";
        var english = "The development of the library is in the repository with the other projects and the important documents";
        var languageAware = LanguageAwareTokenizer.FrenchEnglish(tokenizer, tokenizer);

        var documents = BuildDocuments();
        var naiveBayes = new NaiveBayesClassifier();
        naiveBayes.Train(documents);
        var categories = documents.Select(d => d.Category!).Distinct(StringComparer.Ordinal).ToArray();

        var vocabulary = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var document in documents)
        {
            if (!vocabulary.TryGetValue(document.Category!, out var terms))
            {
                vocabulary[document.Category!] = terms = new HashSet<string>(StringComparer.Ordinal);
            }

            terms.Add(document.Text!);
        }

        var gate = new VocabularyOverlapGate(naiveBayes, tokenizer, vocabulary);

        var correctionVocabulary = documents.Select(d => d.Text!).ToArray();
        var correcting = new CorrectingTextClassifier(
            naiveBayes, new EmptyCorrector(), correctionVocabulary, tokenizer, minimumLength: 4);
        var unknownText = "the developmnt of the librry is in the repositori with the importnt documents";

        var history = Enumerable.Range(0, 200)
            .Select(i => new ObservedAssignment(
                (DayOfWeek)(i % 7),
                i % 24,
                categories[i % categories.Length]))
            .ToArray();
        var temporal = new TemporalPrior(history, blockHours: 3, minSupport: 1);
        var instant = new DateTimeOffset(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);

        var calibration = documents.Take(40).ToArray();
        var conformal = new ConformalClassifier<NaiveBayesClassifier>(
            naiveBayes, calibration, alpha: 0.1, minCalibrationSize: 2);

        var extractor = new EntityExtractor(new[]
        {
            GenericEntityPatterns.Url,
            GenericEntityPatterns.FilePath,
            GenericEntityPatterns.Domain,
        });
        var entityText = "See https://example.com/docs/page and /home/manu/sources/file.cs and example.org";

        var blend = new BlendTextClassifier(new[] { new TextClassifierLane(naiveBayes, 1.0) }, tokenizer: tokenizer);

        var damerau = new DamerauLevenshteinTermCorrector(Enumerable.Range(0, 2000)
            .Select(i => "term" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var relevance = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int i = 0; i < 30; i++)
        {
            relevance["doc-" + i] = i % 3;
        }

        var retrieved = Enumerable.Range(0, 10)
            .Select(i => "doc-" + i)
            .ToList();

        AssertBudget("DetectFrenchEnglish", Measure(() => LanguageAwareTokenizer.DetectFrenchEnglish(french), 50), 16);
        AssertBudget("LanguageAware fr", Measure(() => languageAware.Tokenize(french), 50), 4_096);
        AssertBudget("LanguageAware en", Measure(() => languageAware.Tokenize(english), 50), 4_096);
        AssertBudget("LanguageAware span", Measure(() => languageAware.Tokenize(french.AsSpan()), 50), 4_096);
        AssertBudget("VocabularyOverlapGate.Predict", Measure(() => gate.Predict("alpha beta gamma", 3), 50), 4_096);
        AssertBudget("CorrectingTextClassifier", Measure(() => correcting.Predict(unknownText, 3), 20), 8_192);
        AssertBudget("CorrectingTextClassifier (no change)", Measure(() => correcting.Predict("alpha beta gamma", 3), 50), 4_096);
        AssertBudget("Damerau corrector (2k terms)", Measure(() => damerau.Correct("term1999x"), 10), 16_384);
        AssertBudget("TemporalPrior.Prior", Measure(() => temporal.Prior(instant), 50), 16);
        AssertBudget("ConformalClassifier.PredictSet", Measure(() => conformal.PredictSet("alpha beta gamma"), 50), 4_096);
        AssertBudget("EntityExtractor.Extract", Measure(() => extractor.Extract(entityText), 50), 3_072);
        AssertBudget("BlendTextClassifier.Explain", Measure(() => blend.Explain("alpha beta gamma"), 20), 8_192);
        AssertBudget("NaiveBayes.TermWeight", Measure(() => naiveBayes.TermWeight(categories[0], "alpha"), 100), 0);
        AssertBudget("RetrievalMetrics.NdcgAtK", Measure(() => RetrievalMetrics.NdcgAtK(retrieved, relevance, 10), 100), 256);
    }

    private void AssertBudget(string name, long allocated, long budget)
    {
        _output.WriteLine($"{name,-40}: {allocated,8} B/op (budget {budget})");
        Assert.True(
            allocated <= budget,
            $"{name} allocated {allocated} B/op, above its {budget} B/op budget.");
    }

    private static long Measure<T>(Func<T> action, int iterations)
    {
        for (int i = 0; i < Math.Max(3, iterations / 4); i++)
        {
            action();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            action();
        }

        return (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
    }

    private static SearchDocument[] BuildDocuments()
    {
        string[] words =
        [
            "alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta",
            "iota", "kappa", "lambda", "mu", "nu", "xi", "omicron", "pi",
            "rho", "sigma", "tau", "upsilon", "phi", "chi", "psi", "omega",
        ];
        string[] categories = ["A", "B", "C", "D", "E", "F", "G", "H"];

        var documents = new SearchDocument[64];
        for (int i = 0; i < documents.Length; i++)
        {
            var text = string.Join(' ', Enumerable.Range(0, 6).Select(j => words[((i * 3) + j) % words.Length]));
            documents[i] = new SearchDocument("doc-" + i, text, Category: categories[i % categories.Length]);
        }

        return documents;
    }

    private sealed class EmptyCorrector : ITermCorrector
    {
        public string Name => "empty";

        public IReadOnlyList<(string Term, double Weight)> Correct(string term) =>
            Array.Empty<(string, double)>();
    }
}
