using LexiSharp.Core;
using LexiSharp.Indexing;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Model-based fuzz of the in-memory dense engine against a brute-force cosine ranking: mutations,
/// query-embedding cache invalidation, filters, exclusions, thresholds, pagination and
/// export/import.
/// </summary>
public sealed class VectorSearchFuzzerTests
{
    private sealed class DeterministicEmbeddingProvider : IEmbeddingProvider
    {
        public int Dimension => 8;

        public Task<ReadOnlyMemory<float>> GetTextEmbeddingAsync(
            string text,
            EmbeddingUse use,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<ReadOnlyMemory<float>>(Vector(text));

        public static float[] Vector(string text)
        {
            uint hash = 2166136261;
            foreach (char c in text)
            {
                hash ^= c;
                hash *= 16777619;
            }

            var rng = new Random(unchecked((int)hash));
            var vector = new float[8];
            for (int i = 0; i < vector.Length; i++)
                vector[i] = (float)(rng.NextDouble() * 2 - 1);

            return vector;
        }
    }

    private static readonly string[] Words = { "alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta" };
    private static readonly string[] Queries = { "alpha beta", "gamma", "delta epsilon", "unmatched" };

    [Fact]
    public void VectorSearch_MatchesBruteForceAfterMutationsFiltersAndPagination()
    {
        var rng = new Random(8675309);
        var provider = new DeterministicEmbeddingProvider();
        var knownIds = Enumerable.Range(0, 12).Select(i => $"d{i}").ToArray();

        for (int seed = 0; seed < 40; seed++)
        {
            var engine = new InMemoryVectorSearchEngine(provider);
            var live = new Dictionary<string, SearchDocument>(StringComparer.Ordinal);

            for (int step = 0; step < 14; step++)
            {
                double roll = rng.NextDouble();

                if (roll < 0.05)
                {
                    engine.Clear();
                    live.Clear();
                }
                else if (roll < 0.65)
                {
                    string id = knownIds[rng.Next(knownIds.Length)];
                    if (live.ContainsKey(id) && rng.NextDouble() < 0.5)
                        id = $"extra-{step}";

                    var parts = new List<string> { id };
                    int length = rng.Next(0, 6);
                    for (int t = 0; t < length; t++)
                        parts.Add(Words[rng.Next(Words.Length)]);

                    var document = new SearchDocument(
                        id,
                        string.Join(' ', parts),
                        new Dictionary<string, string> { ["category"] = rng.Next(2).ToString() });
                    engine.Add(document);
                    live[id] = document;
                }
                else if (live.Count > 0)
                {
                    string[] ids = live.Keys.ToArray();
                    string id = ids[rng.Next(ids.Length)];
                    Assert.True(engine.Remove(id), $"seed={seed} step={step}: Remove('{id}') returned false");
                    live.Remove(id);
                }

                // Search after every mutation so a stale query-embedding cache or slot reuse is
                // caught immediately.
                foreach (string query in Queries)
                {
                    int limit = rng.Next(0, live.Count + 3);
                    int offset = rng.Next(0, live.Count + 3);
                    var categoryFilter = rng.Next(3) == 0
                        ? new MetadataFilter("category", MetadataFilterOperator.Equal, rng.Next(2).ToString())
                        : null;
                    var excluded = rng.Next(4) == 0
                        ? live.Keys.Where(_ => rng.NextDouble() < 0.3).ToHashSet(StringComparer.Ordinal)
                        : null;
                    double minimumScore = rng.Next(3) switch { 0 => 0, 1 => 0.5, _ => double.NegativeInfinity };
                    var options = new SearchOptions(
                        Limit: limit,
                        MinimumScore: minimumScore,
                        Filters: categoryFilter is null ? null : [categoryFilter],
                        Offset: offset,
                        ExcludedDocumentIds: excluded,
                        ParseQuerySyntax: false);

                    IReadOnlyList<SearchResult> expected = BruteForce(
                        live, query, categoryFilter, excluded, minimumScore, offset, limit);
                    IReadOnlyList<SearchResult> actual = engine.Search(query, options);

                    Assert.True(
                        expected.Count == actual.Count,
                        $"seed={seed} step={step} query='{query}' limit={limit} offset={offset}: count {expected.Count} != {actual.Count}");
                    for (int i = 0; i < expected.Count; i++)
                    {
                        Assert.True(
                            expected[i].DocumentId == actual[i].DocumentId,
                            $"seed={seed} step={step} query='{query}' at {i}: expected '{expected[i].DocumentId}' got '{actual[i].DocumentId}'");
                        Assert.True(
                            Math.Abs(expected[i].Score - actual[i].Score) <= 2e-6,
                            $"seed={seed} step={step} query='{query}' at {i} '{actual[i].DocumentId}': score {expected[i].Score:R} != {actual[i].Score:R}");
                    }
                }
            }

            // Export/import must preserve rankings without re-embedding.
            var imported = new InMemoryVectorSearchEngine(provider);
            imported.Import(engine.Export());
            foreach (string query in Queries)
            {
                var original = engine.Search(query, new SearchOptions(Limit: 20, ParseQuerySyntax: false));
                var copy = imported.Search(query, new SearchOptions(Limit: 20, ParseQuerySyntax: false));
                Assert.True(original.Count == copy.Count, $"seed={seed} export/import count differs");
                for (int i = 0; i < original.Count; i++)
                {
                    Assert.Equal(original[i].DocumentId, copy[i].DocumentId);
                    Assert.True(Math.Abs(original[i].Score - copy[i].Score) <= 1e-6);
                }
            }
        }
    }

    private static IReadOnlyList<SearchResult> BruteForce(
        Dictionary<string, SearchDocument> live,
        string query,
        MetadataFilter? filter,
        HashSet<string>? excluded,
        double minimumScore,
        int offset,
        int limit)
    {
        float[] queryVector = DeterministicEmbeddingProvider.Vector(query);
        double queryNorm = Math.Sqrt(queryVector.Sum(x => (double)x * x));
        if (queryNorm == 0 || limit <= 0)
            return [];

        var scored = new List<SearchResult>();

        foreach (var document in live.Values)
        {
            if (filter is not null &&
                !(document.Fields is not null
                  && document.Fields.TryGetValue(filter.Field, out string? value)
                  && value == filter.Value))
            {
                continue;
            }

            if (excluded is not null && excluded.Contains(document.Id))
                continue;

            float[] docVector = DeterministicEmbeddingProvider.Vector(document.Text);
            double docNorm = Math.Sqrt(docVector.Sum(x => (double)x * x));
            if (docNorm == 0)
                continue;

            double dot = 0;
            for (int i = 0; i < docVector.Length; i++)
                dot += (double)queryVector[i] * docVector[i];

            double score = dot / (queryNorm * docNorm);
            if (!(score > 0) || score < minimumScore)
                continue;

            scored.Add(new SearchResult(document.Id, score, document));
        }

        return scored
            .OrderByDescending(result => result.Score)
            .ThenBy(result => result.DocumentId, StringComparer.Ordinal)
            .Skip(offset)
            .Take(limit)
            .ToArray();
    }
}
