using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using LexiSharp.Classification;
using LexiSharp.Core;
using LexiSharp.Eval;
using Xunit;

namespace LexiSharp.Tests;

public class ClassificationEvalTests
{
    [Fact]
    public void ParseMessage_DropsHeadersAndKeepsSubjectAndBody()
    {
        const string raw =
            "From: someone@example.com\n" +
            "Subject: Re: the subject\n" +
            "Newsgroups: alt.atheism\n" +
            "\n" +
            "The body.\n";

        string text = TwentyNewsgroups.ParseMessage(raw);

        Assert.Equal("Re: the subject\nThe body.", text);
        Assert.DoesNotContain("From:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Newsgroups:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseMessage_WithoutSubject_ReturnsTheBody()
    {
        const string raw = "From: someone@example.com\n\nBody only\n";

        Assert.Equal("Body only", TwentyNewsgroups.ParseMessage(raw));
    }

    [Fact]
    public void ParseMessage_NormalizesCrLf()
    {
        const string raw = "Subject: title\r\n\r\nbody\r\n";

        Assert.Equal("title\nbody", TwentyNewsgroups.ParseMessage(raw));
    }

    [Fact]
    public void ParseMessage_SubjectOnly_DropsTheBody()
    {
        const string raw = "Subject: Re: the subject\n\nA long body that must not reach the model.\n";

        Assert.Equal(
            "Re: the subject",
            TwentyNewsgroups.ParseMessage(raw, ClassificationTextMode.SubjectOnly));
    }

    [Fact]
    public void ParseMessage_SubjectOnly_WithoutSubject_IsEmpty()
    {
        const string raw = "From: someone@example.com\n\nBody only\n";

        Assert.Equal(
            string.Empty,
            TwentyNewsgroups.ParseMessage(raw, ClassificationTextMode.SubjectOnly));
    }

    [Fact]
    public void Extract_WritesTheArchiveEntries()
    {
        string root = Path.Combine(Path.GetTempPath(), "lexisharp-20ng-" + Guid.NewGuid().ToString("N"));
        string archive = Path.Combine(root, "sample.tar.gz");
        string destination = Path.Combine(root, "out");

        try
        {
            Directory.CreateDirectory(root);
            string source = Path.Combine(root, "source.txt");
            File.WriteAllText(source, "hello");

            using (FileStream file = File.Create(archive))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            using (var writer = new TarWriter(gzip, TarEntryFormat.Pax))
                writer.WriteEntry(source, "corpus/category/1");

            TwentyNewsgroups.Extract(archive, destination);

            Assert.Equal("hello", File.ReadAllText(Path.Combine(destination, "corpus", "category", "1")));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Extract_RejectsAnEntryThatEscapesTheDestination()
    {
        string root = Path.Combine(Path.GetTempPath(), "lexisharp-20ng-" + Guid.NewGuid().ToString("N"));
        string archive = Path.Combine(root, "sample.tar.gz");
        string destination = Path.Combine(root, "out");

        try
        {
            Directory.CreateDirectory(root);
            string source = Path.Combine(root, "source.txt");
            File.WriteAllText(source, "escape");

            using (FileStream file = File.Create(archive))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            using (var writer = new TarWriter(gzip, TarEntryFormat.Pax))
                writer.WriteEntry(source, "../escape.txt");

            Assert.Throws<InvalidOperationException>(() => TwentyNewsgroups.Extract(archive, destination));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Score_ComputesAccuracyAndMacroF1()
    {
        var test = new[]
        {
            new ClassificationDocument("1", "a", "A"),
            new ClassificationDocument("2", "b", "B"),
            new ClassificationDocument("3", "c", "B"),
        };
        string?[] predictions = { "A", "A", "B" };

        var metrics = ClassificationEvaluation.Score(
            "test",
            test,
            predictions,
            averageQuestions: double.NaN,
            TimeSpan.Zero,
            TimeSpan.Zero);

        Assert.Equal(3, metrics.Documents);
        Assert.Equal(2.0 / 3.0, metrics.Accuracy, precision: 10);
        Assert.Equal(2.0 / 3.0, metrics.MacroF1, precision: 10);
        Assert.True(double.IsNaN(metrics.AverageQuestions));
    }

    [Fact]
    public void Score_ComputesPerClassF1AndAStablePredictionHash()
    {
        var test = new[]
        {
            new ClassificationDocument("1", "a", "A"),
            new ClassificationDocument("2", "b", "B"),
            new ClassificationDocument("3", "c", "B"),
        };
        string?[] predictions = { "A", "A", "B" };

        var metrics = ClassificationEvaluation.Score(
            "test",
            test,
            predictions,
            averageQuestions: double.NaN,
            TimeSpan.Zero,
            TimeSpan.Zero);

        Assert.Equal(2.0 / 3.0, metrics.PerClassF1["A"], precision: 10);
        Assert.Equal(2.0 / 3.0, metrics.PerClassF1["B"], precision: 10);
        Assert.Equal(metrics.PredictionHash, ClassificationEvaluation.HashPredictions(test, predictions));
        Assert.NotEqual(
            metrics.PredictionHash,
            ClassificationEvaluation.HashPredictions(test, new string?[] { "A", "B", "B" }));
    }

    [Fact]
    public void McNemar_WithNoDiscordance_ReturnsOne()
    {
        var test = new[]
        {
            new ClassificationDocument("1", "a", "A"),
            new ClassificationDocument("2", "b", "B"),
        };
        string?[] predictions = { "A", "B" };

        var result = ClassificationEvaluation.McNemar(
            test, predictions, predictions, "baseline", "candidate");

        Assert.Equal(0, result.BaselineOnly);
        Assert.Equal(0, result.CandidateOnly);
        Assert.Equal(1.0, result.PValue, precision: 12);
    }

    [Fact]
    public void McNemar_WithABaselineOnlyAdvantage_ReturnsASmallP()
    {
        var test = new List<ClassificationDocument>();
        var baseline = new List<string?>();
        var candidate = new List<string?>();

        for (int i = 0; i < 10; i++)
        {
            test.Add(new ClassificationDocument($"d{i}", "x", "A"));
            baseline.Add("A");
            candidate.Add("B");
        }

        var result = ClassificationEvaluation.McNemar(
            test, baseline, candidate, "baseline", "candidate");

        Assert.Equal(10, result.BaselineOnly);
        Assert.Equal(0, result.CandidateOnly);
        Assert.True(result.PValue < 0.01);
    }

    [Fact]
    public void Score_OnPerfectPredictions_ReadsOne()
    {
        var test = new[]
        {
            new ClassificationDocument("1", "a", "A"),
            new ClassificationDocument("2", "b", "B"),
        };
        string?[] predictions = { "A", "B" };

        var metrics = ClassificationEvaluation.Score(
            "test",
            test,
            predictions,
            averageQuestions: 2,
            TimeSpan.Zero,
            TimeSpan.Zero);

        Assert.Equal(1.0, metrics.Accuracy, precision: 10);
        Assert.Equal(1.0, metrics.MacroF1, precision: 10);
    }

    [Fact]
    public void Bootstrap_IsReproducibleAndBracketsThePointEstimate()
    {
        var test = new List<ClassificationDocument>();
        var predictions = new List<string?>();

        for (int i = 0; i < 100; i++)
        {
            test.Add(new ClassificationDocument($"d{i}", "x", i % 2 == 0 ? "A" : "B"));
            predictions.Add(i % 10 == 0 ? "B" : test[i].Category);
        }

        var first = ClassificationStatistics.Bootstrap(test, predictions);
        var second = ClassificationStatistics.Bootstrap(test, predictions);

        Assert.Equal(first, second);
        Assert.True(first.Accuracy.Lower <= 0.9);
        Assert.True(first.Accuracy.Upper >= 0.9);
        Assert.True(first.MacroF1.Lower <= first.MacroF1.Upper);
    }

    [Fact]
    public void Bootstrap_OnPerfectPredictions_IsExactlyOne()
    {
        var test = new[]
        {
            new ClassificationDocument("1", "a", "A"),
            new ClassificationDocument("2", "b", "B"),
            new ClassificationDocument("3", "c", "B"),
        };
        string?[] predictions = { "A", "B", "B" };

        var intervals = ClassificationStatistics.Bootstrap(test, predictions);

        Assert.Equal(1.0, intervals.Accuracy.Lower);
        Assert.Equal(1.0, intervals.Accuracy.Upper);
        Assert.Equal(1.0, intervals.MacroF1.Lower);
        Assert.Equal(1.0, intervals.MacroF1.Upper);
    }

    [Fact]
    public void Bootstrap_WithMismatchedCounts_Throws()
    {
        var test = new[] { new ClassificationDocument("1", "a", "A") };

        Assert.Throws<ArgumentException>(
            () => ClassificationStatistics.Bootstrap(test, Array.Empty<string?>()));
    }

    [Fact]
    public void CrossValidate_OnSeparableData_ReadsOne()
    {
        var train = new List<ClassificationDocument>();

        for (int i = 0; i < 20; i++)
        {
            train.Add(new ClassificationDocument($"a{i}", "alpha alpha", "A"));
            train.Add(new ClassificationDocument($"b{i}", "beta beta", "B"));
        }

        var metrics = ClassificationEvaluation.CrossValidate(
            "Naive Bayes", train, 5, () => new NaiveBayesClassifier());

        Assert.Equal(5, metrics.Folds);
        Assert.Equal(1.0, metrics.AccuracyMean, precision: 10);
        Assert.Equal(0.0, metrics.AccuracyStd, precision: 10);
        Assert.Equal(1.0, metrics.MacroF1Mean, precision: 10);
    }

    [Fact]
    public void CrossValidate_WithFewerThanTwoFolds_Throws()
    {
        var train = new[] { new ClassificationDocument("1", "a", "A") };

        Assert.Throws<ArgumentOutOfRangeException>(() => ClassificationEvaluation.CrossValidate(
            "Naive Bayes", train, 1, () => new NaiveBayesClassifier()));
    }

    [Fact]
    public void Coverage_RecommendsThePrecisionLeaderWithinTheTarget()
    {
        var test = new List<ClassificationDocument>();
        var probabilities = new Dictionary<string, double>(StringComparer.Ordinal);

        for (int i = 0; i < 8; i++)
        {
            test.Add(new ClassificationDocument($"c{i}", $"c{i}", "A"));
            probabilities[$"c{i}"] = 0.9;
        }

        test.Add(new ClassificationDocument("c8", "c8", "A"));
        probabilities["c8"] = 0.4;
        test.Add(new ClassificationDocument("w", "w", "A"));
        probabilities["w"] = 0.4;

        IReadOnlyList<ClassificationResult> Predict(string text) =>
            new[] { new ClassificationResult(text == "w" ? "B" : "A", probabilities[text]) };

        var report = ClassificationEvaluation.MeasureCoverage(
            "test", test, Predict, minimumCoverage: 0.5);

        Assert.Equal(0.9, report.Recommended.Threshold, precision: 12);
        Assert.Equal(0.8, report.Recommended.Coverage, precision: 12);
        Assert.Equal(1.0, report.Recommended.Precision, precision: 12);
        Assert.Equal(11, report.Points.Count);

        CoveragePoint atNine = report.Points.Single(point => point.Threshold == 0.9);
        Assert.Equal(0.8, atNine.Coverage, precision: 12);
        Assert.Equal(1.0, atNine.Precision, precision: 12);

        CoveragePoint atFour = report.Points.Single(point => point.Threshold == 0.4);
        Assert.Equal(1.0, atFour.Coverage, precision: 12);
        Assert.Equal(0.9, atFour.Precision, precision: 12);

        for (int i = 1; i < report.Points.Count; i++)
            Assert.True(report.Points[i].Coverage <= report.Points[i - 1].Coverage);
    }

    [Fact]
    public void Coverage_WithAHigherTarget_TakesTheWiderThreshold()
    {
        var test = new List<ClassificationDocument>();
        var probabilities = new Dictionary<string, double>(StringComparer.Ordinal);

        for (int i = 0; i < 8; i++)
        {
            test.Add(new ClassificationDocument($"c{i}", $"c{i}", "A"));
            probabilities[$"c{i}"] = 0.9;
        }

        test.Add(new ClassificationDocument("c8", "c8", "A"));
        probabilities["c8"] = 0.4;
        test.Add(new ClassificationDocument("w", "w", "A"));
        probabilities["w"] = 0.4;

        IReadOnlyList<ClassificationResult> Predict(string text) =>
            new[] { new ClassificationResult(text == "w" ? "B" : "A", probabilities[text]) };

        var report = ClassificationEvaluation.MeasureCoverage(
            "test", test, Predict, minimumCoverage: 0.85);

        Assert.Equal(0.4, report.Recommended.Threshold, precision: 12);
        Assert.Equal(1.0, report.Recommended.Coverage, precision: 12);
        Assert.Equal(0.9, report.Recommended.Precision, precision: 12);
    }

    [Fact]
    public void Coverage_WithAnEmptySplit_ReturnsAnEmptyPoint()
    {
        var report = ClassificationEvaluation.MeasureCoverage(
            "test",
            Array.Empty<ClassificationDocument>(),
            _ => Array.Empty<ClassificationResult>());

        Assert.Equal(0, report.Recommended.Total);
        Assert.Equal(0, report.Recommended.Covered);
    }

    [Fact]
    public void Coverage_WithAnInvalidTarget_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ClassificationEvaluation.MeasureCoverage(
            "test",
            Array.Empty<ClassificationDocument>(),
            _ => Array.Empty<ClassificationResult>(),
            minimumCoverage: 1.5));
    }

    [Fact]
    public void Score_WithTheWrongPredictionCount_Throws()
    {
        var test = new[] { new ClassificationDocument("1", "a", "A") };
        string?[] predictions = Array.Empty<string?>();

        Assert.Throws<ArgumentException>(() => ClassificationEvaluation.Score(
            "test",
            test,
            predictions,
            averageQuestions: double.NaN,
            TimeSpan.Zero,
            TimeSpan.Zero));
    }

    [Fact]
    public void ParseTimestamp_ReadsTheDateHeaderAsUtc()
    {
        const string raw =
            "From: someone@example.com\n" +
            "Date: Mon, 15 Jan 1996 12:34:56 -0500\n" +
            "Subject: title\n" +
            "\n" +
            "Body.\n";

        DateTimeOffset? timestamp = TwentyNewsgroups.ParseTimestamp(raw);

        Assert.NotNull(timestamp);
        Assert.Equal(new DateTimeOffset(1996, 1, 15, 17, 34, 56, TimeSpan.Zero), timestamp);
        Assert.DoesNotContain("Date:", TwentyNewsgroups.ParseMessage(raw), StringComparison.Ordinal);
    }

    [Fact]
    public void ParseTimestamp_WithoutAValidDate_ReturnsNull()
    {
        Assert.Null(TwentyNewsgroups.ParseTimestamp("Subject: title\n\nBody\n"));
        Assert.Null(TwentyNewsgroups.ParseTimestamp("Date: not a date\n\nBody\n"));
    }

    [Fact]
    public void ChronologicalHoldOut_KeepsTheLatestDocumentsPerCategoryInValidation()
    {
        DateTimeOffset start = new(1996, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var documents = new List<ClassificationDocument>();

        for (int i = 0; i < 10; i++)
        {
            documents.Add(new ClassificationDocument(
                $"a{i}", "alpha", "A", start.AddDays(i)));
            documents.Add(new ClassificationDocument(
                $"b{i}", "beta", "B", start.AddDays(20 - i)));
        }

        ClassificationSplit split = ClassificationEvaluation.ChronologicalHoldOut(documents, 0.2);

        Assert.Equal(16, split.Fit.Count);
        Assert.Equal(4, split.Validation.Count);
        Assert.Contains(split.Validation, document => document.Id == "a9");
        Assert.Contains(split.Validation, document => document.Id == "a8");
        Assert.Contains(split.Validation, document => document.Id == "b1");
        Assert.Contains(split.Validation, document => document.Id == "b0");
        Assert.DoesNotContain(split.Validation, document => document.Id == "a0");
        Assert.DoesNotContain(split.Validation, document => document.Id == "b9");
    }

    [Fact]
    public void ChronologicalHoldOut_WithoutTimestamps_ThrowsInsteadOfFallingBackToOrder()
    {
        var documents = new[]
        {
            new ClassificationDocument("a", "alpha", "A"),
            new ClassificationDocument("b", "alpha", "A"),
            new ClassificationDocument("c", "beta", "B"),
            new ClassificationDocument("d", "beta", "B"),
        };

        Assert.Throws<InvalidOperationException>(
            () => ClassificationEvaluation.ChronologicalHoldOut(documents, 0.5));
    }

    [Fact]
    public void ArticleOrderHoldOut_KeepsTheLargestArticleIdsPerCategoryInValidation()
    {
        var documents = new[]
        {
            new ClassificationDocument("A/10", "alpha", "A"),
            new ClassificationDocument("A/40", "alpha", "A"),
            new ClassificationDocument("A/20", "alpha", "A"),
            new ClassificationDocument("A/30", "alpha", "A"),
            new ClassificationDocument("B/9", "beta", "B"),
            new ClassificationDocument("B/1", "beta", "B"),
            new ClassificationDocument("B/5", "beta", "B"),
            new ClassificationDocument("B/7", "beta", "B"),
        };

        ClassificationSplit split = ClassificationEvaluation.ArticleOrderHoldOut(documents, 0.5);

        Assert.Equal(4, split.Fit.Count);
        Assert.Equal(4, split.Validation.Count);
        Assert.Equal(
            ["A/30", "A/40", "B/7", "B/9"],
            split.Validation.Select(d => d.Id).OrderBy(id => id, StringComparer.Ordinal));
    }
}
