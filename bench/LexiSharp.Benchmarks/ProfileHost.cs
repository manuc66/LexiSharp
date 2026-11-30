using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;

namespace LexiSharp.Benchmarks;

/// <summary>
/// A host that does nothing but the operation, so a sampler reads the work rather than the harness.
/// </summary>
/// <remarks>
/// A profile taken under BenchmarkDotNet measures the harness's forced collections, and one taken inside
/// dotnet test measures a test host's idle thread pool. Both were tried; this is the third instrument.
/// Temporary: it goes when the measurement it exists for is recorded.
/// </remarks>
internal static class ProfileHost
{
    public static void Run(int iterations)
    {
        var random = new Random(7);
        var words = new string[100_000];

        for (int i = 0; i < words.Length; i++)
            words[i] = "term" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var documents = new SearchDocument[100_000];

        for (int i = 0; i < documents.Length; i++)
        {
            var builder = new System.Text.StringBuilder(1200);

            for (int w = 0; w < 124; w++)
            {
                builder.Append(words[random.Next(words.Length)]);
                builder.Append(' ');
            }

            documents[i] = new SearchDocument(
                "doc-" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), builder.ToString());
        }

        for (int i = 0; i < iterations; i++)
            RunIteration(i, documents);
    }

    /// <summary>
    /// Runs one iteration in a private directory and releases both the store and the directory.
    /// Separated from corpus construction so the cleanup can be tested without profiling 100,000
    /// documents.
    /// </summary>
    internal static string RunIteration(int iteration, IReadOnlyList<SearchDocument> documents)
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "lexisharp-profile-" + iteration + "-" + Guid.NewGuid().ToString("N"));

        try
        {
            using var store = new SegmentedTextIndex(directory);
            store.Index(documents);

            Console.WriteLine($"iteration {iteration} done");
            return directory;
        }
        finally
        {
            // The store is disposed before deletion: a mapped segment or an open journal otherwise
            // keeps files alive on Windows and leaves the fixed profile directories behind on Unix.
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
