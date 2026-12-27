namespace LexiSharp.Core;

/// <summary>
/// Optional capability a <see cref="IKnowledgeGraphBridge"/> can implement to answer queries that
/// mine no entity with graph-wide community summaries (a global GraphRAG question). Kept separate
/// so existing bridges and the empty-context contract for unextracted queries are unchanged.
/// </summary>
public interface IGraphOverviewProvider
{
    /// <summary>
    /// Returns community summaries relevant to a query, optionally seeded by entities. A global
    /// query passes an empty collection.
    /// </summary>
    /// <param name="entities">Seed entities, or an empty collection for a global question.</param>
    /// <param name="maxHops">Neighbourhood radius, matching the bridge call.</param>
    /// <param name="cancellationToken">Token to cancel the overview call.</param>
    Task<IReadOnlyList<string>> QueryCommunitySummariesAsync(
        IReadOnlyCollection<string> entities,
        int maxHops = 2,
        CancellationToken cancellationToken = default);
}
