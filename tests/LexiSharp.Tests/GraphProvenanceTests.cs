using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class GraphProvenanceTests
{
    private sealed class ProvenanceBridge : IProvenanceGraphBridge
    {
        public DateTimeOffset? LastAsOf { get; private set; }
        public IReadOnlyCollection<string>? LastEntities { get; private set; }
        public int LastMaxHops { get; private set; }

        private static readonly EntityTriplet Fact = new("acme", "supplies", "pumps");

        public string Name => "provenance";

        public Task<IReadOnlyList<EntityTriplet>> ExtractRelationsAsync(
            string text, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EntityTriplet>>([Fact]);

        public Task<GraphContext> QuerySubGraphAsync(
            IReadOnlyCollection<string> entities, int maxHops = 2, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GraphContext([Fact], ["summary"]));

        public Task<IReadOnlyList<SourcedGraphFact>> QuerySourcedFactsAsync(
            IReadOnlyCollection<string> entities,
            DateTimeOffset? asOf = null,
            int maxHops = 2,
            CancellationToken cancellationToken = default)
        {
            LastEntities = entities;
            LastAsOf = asOf;
            LastMaxHops = maxHops;
            return Task.FromResult<IReadOnlyList<SourcedGraphFact>>(
            [
                new SourcedGraphFact(Fact, "d1", new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2024, 12, 31, 0, 0, 0, TimeSpan.Zero)),
                new SourcedGraphFact(Fact, "d2", new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            ]);
        }
    }

    [Fact]
    public void SourcedFacts_KeepProvenanceAndFilterByAsOf()
    {
        var inner = new RankedTextSearchEngine(new InMemoryTextIndex(), new Bm25Scorer());
        inner.Index([new SearchDocument("d1", "acme supplies pumps")]);
        var bridge = new ProvenanceBridge();
        var engine = new GraphAwareSearchEngine(inner, bridge, maxHops: 3);
        var asOf = new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);

        var result = engine.SearchWithSourcedGraphFacts("acme pumps", asOf);

        var fact = Assert.Single(result.Facts);
        Assert.Equal("d1", fact.SourceDocumentId);
        Assert.Equal("acme", fact.Fact.Subject);
        Assert.Equal(asOf, bridge.LastAsOf);
        Assert.Equal(3, bridge.LastMaxHops);
        Assert.Equal(["acme", "pumps"], bridge.LastEntities!);
        Assert.Equal("summary", Assert.Single(result.CommunitySummaries));
        Assert.NotEmpty(result.Results);
    }

    [Fact]
    public void BridgeWithoutProvenance_ReturnsNoSourcedFacts()
    {
        var inner = new RankedTextSearchEngine(new InMemoryTextIndex(), new Bm25Scorer());
        inner.Index([new SearchDocument("d1", "acme supplies pumps")]);
        var engine = new GraphAwareSearchEngine(inner, new PlainBridge());
        var expected = engine.Search("acme pumps");

        var result = engine.SearchWithSourcedGraphFacts("acme pumps");

        Assert.Equal(expected.Select(r => r.DocumentId), result.Results.Select(r => r.DocumentId));
        Assert.Empty(result.Facts);
    }

    private sealed class PlainBridge : IKnowledgeGraphBridge
    {
        public string Name => "plain";
        public Task<IReadOnlyList<EntityTriplet>> ExtractRelationsAsync(
            string text, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EntityTriplet>>([new EntityTriplet("acme", "supplies", "pumps")]);
        public Task<GraphContext> QuerySubGraphAsync(
            IReadOnlyCollection<string> entities, int maxHops = 2, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GraphContext([], []));
    }
}
