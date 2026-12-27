namespace LexiSharp.Core;

/// <summary>A graph fact with its source document and optional validity window.</summary>
public sealed record SourcedGraphFact(
    EntityTriplet Fact,
    string SourceDocumentId,
    DateTimeOffset? ValidFrom = null,
    DateTimeOffset? ValidUntil = null)
{
    /// <summary>Whether this fact is valid at <paramref name="instant"/>.</summary>
    public bool ActiveAt(DateTimeOffset instant) =>
        (ValidFrom is null || ValidFrom <= instant) && (ValidUntil is null || instant <= ValidUntil);
}

/// <summary>Optional bridge capability returning facts with provenance and validity.</summary>
public interface IProvenanceGraphBridge : IKnowledgeGraphBridge
{
    /// <summary>
    /// Returns sourced facts around <paramref name="entities"/> optionally restricted to
    /// <paramref name="asOf"/>; an implementation may return the broader set and let the caller
    /// filter, while a null instant asks for all facts.
    /// </summary>
    Task<IReadOnlyList<SourcedGraphFact>> QuerySourcedFactsAsync(
        IReadOnlyCollection<string> entities,
        DateTimeOffset? asOf = null,
        int maxHops = 2,
        CancellationToken cancellationToken = default);
}

/// <summary>Graph facts with provenance returned beside the unchanged search page.</summary>
public sealed record SourcedGraphResults(
    IReadOnlyList<SearchResult> Results,
    IReadOnlyList<SourcedGraphFact> Facts,
    IReadOnlyList<string> CommunitySummaries);
