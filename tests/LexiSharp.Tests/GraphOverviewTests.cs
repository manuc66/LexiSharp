using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class GraphOverviewTests
{
    private sealed class Bridge : IKnowledgeGraphBridge, IGraphOverviewProvider
    {
        public int OverviewCalls { get; private set; }
        public int SubGraphCalls { get; private set; }
        public IReadOnlyCollection<string>? LastEntities { get; private set; }

        public string Name => "overview";

        public Task<IReadOnlyList<EntityTriplet>> ExtractRelationsAsync(
            string text, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EntityTriplet>>([]);

        public Task<GraphContext> QuerySubGraphAsync(
            IReadOnlyCollection<string> entities, int maxHops = 2, CancellationToken cancellationToken = default)
        {
            SubGraphCalls++;
            return Task.FromResult(GraphContext.Empty);
        }

        public Task<IReadOnlyList<string>> QueryCommunitySummariesAsync(
            IReadOnlyCollection<string> entities, int maxHops = 2, CancellationToken cancellationToken = default)
        {
            OverviewCalls++;
            LastEntities = entities;
            return Task.FromResult<IReadOnlyList<string>>(["fleet maintenance summary"]);
        }
    }

    [Fact]
    public void GlobalQuestion_WithoutEntities_UsesOptionalOverviewProvider()
    {
        var inner = new RankedTextSearchEngine(new InMemoryTextIndex(), new Bm25Scorer());
        inner.Index([new SearchDocument("d1", "fleet maintenance incidents")]);
        var bridge = new Bridge();
        var engine = new GraphAwareSearchEngine(inner, bridge, maxHops: 3);

        var hydrated = engine.SearchWithGraphFacts("what are the main maintenance issues");

        Assert.Equal(["fleet maintenance summary"], hydrated.CommunitySummaries);
        Assert.Empty(hydrated.Facts);
        Assert.NotEmpty(hydrated.Results);
        Assert.Equal(1, bridge.OverviewCalls);
        Assert.Empty(bridge.LastEntities!);
        Assert.Equal(0, bridge.SubGraphCalls);

        var flat = engine.Search("what are the main maintenance issues");
        Assert.Equal(1, bridge.OverviewCalls);
        Assert.Equal(flat.Select(result => result.DocumentId), hydrated.Results.Select(result => result.DocumentId));
    }
}
