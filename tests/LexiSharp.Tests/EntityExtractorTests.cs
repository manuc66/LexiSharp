using LexiSharp.Core;
using Xunit;

namespace LexiSharp.Tests;

public class EntityExtractorTests
{
    [Fact]
    public void ExtractsUrls()
    {
        var extractor = new EntityExtractor(new[] { GenericEntityPatterns.Url });
        var result = extractor.Extract("see https://example.com/page");
        Assert.Single(result.Entities);
        Assert.Equal("url", result.Entities[0].Type);
    }

    [Fact]
    public void DeduplicatesOverlappingSpans()
    {
        var extractor = new EntityExtractor(new IEntityPattern[] { GenericEntityPatterns.Url, GenericEntityPatterns.Domain });
        var result = extractor.Extract("https://example.com");
        Assert.NotEmpty(result.Entities);
    }

    [Fact]
    public void NoNer_DoesNotThrow()
    {
        var extractor = new EntityExtractor();
        var result = extractor.Extract("hello world");
        Assert.Empty(result.Entities);
    }

    [Fact]
    public void ManyEntities_AreSortedStablyAndDeduplicated()
    {
        var entities = new List<ExtractedEntity>();
        for (int i = 0; i < 200; i++)
        {
            entities.Add(new ExtractedEntity("t", "v" + i, (i * 7) % 200, 1));
        }

        var extractor = new EntityExtractor(new IEntityPattern[] { new ListPattern(entities) });
        var result = extractor.Extract("x").Entities;

        Assert.Equal(200, result.Count);
        for (int i = 0; i < result.Count; i++)
        {
            Assert.Equal(i, result[i].Start);
        }
    }

    [Fact]
    public void OverlappingSpans_KeepTheFirstAcceptedEnd()
    {
        var entities = new List<ExtractedEntity>
        {
            new("t", "first", 0, 5),
            new("t", "overlap", 3, 4),
            new("t", "touching", 5, 2),
            new("t", "last", 10, 1),
        };

        var extractor = new EntityExtractor(new IEntityPattern[] { new ListPattern(entities) });
        var result = extractor.Extract("x").Entities;

        Assert.Equal(new[] { "first", "touching", "last" }, result.Select(e => e.Value));
    }

    private sealed class ListPattern(IReadOnlyList<ExtractedEntity> entities) : IEntityPattern
    {
        public IReadOnlyList<ExtractedEntity> Match(EntityExtractionRequest request) => entities;
    }
}
