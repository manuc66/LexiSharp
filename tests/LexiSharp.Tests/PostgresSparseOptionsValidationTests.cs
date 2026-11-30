using LexiSharp.Core;
using LexiSharp.Postgres;
using Xunit;

namespace LexiSharp.Tests;

public sealed class PostgresSparseOptionsValidationTests
{
    private sealed class StubSparseProvider : ISparseEmbeddingProvider
    {
        public Task<IReadOnlyDictionary<string, float>> GetSparseEmbeddingAsync(
            string text,
            EmbeddingUse use,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, float>>(new Dictionary<string, float>());
    }

    private static PostgresSparseSearchEngine CreateEngine(int coordinate, int? dimension) =>
        new(
            "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=lexisharp;Timeout=1",
            new StubSparseProvider(),
            new PostgresSparseOptions
            {
                AutoCreateSchema = false,
                Vocabulary = new Dictionary<string, int> { ["term"] = coordinate },
                Dimension = dimension,
            });

    [Theory]
    [InlineData(5, 3)]
    [InlineData(3, 3)]
    [InlineData(-1, 3)]
    [InlineData(int.MaxValue, null)]
    public void Constructor_RejectsCoordinatesOutsideTheResolvedDimension(int coordinate, int? dimension)
    {
        Assert.Throws<ArgumentException>(() => CreateEngine(coordinate, dimension));
    }

    [Theory]
    [InlineData(2, 3)]
    [InlineData(2, null)]
    public void Constructor_AcceptsCoordinatesInsideTheResolvedDimension(int coordinate, int? dimension)
    {
        using var engine = CreateEngine(coordinate, dimension);

        Assert.NotNull(engine);
    }
}
