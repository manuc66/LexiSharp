using System.Globalization;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// W2 Jalon A experiment: an in-memory sourced graph fixture measured through the unmodified
/// public GraphRAG surface, so API decisions rest on numbers rather than intuition.
/// </summary>
/// <remarks>
/// This file is test-only: it pins the baseline gaps the plan records — global questions
/// (no mined entity) carry no community summary and never query the sub-graph, returned facts
/// carry no source or validity, and temporal requests cannot exclude expired or future facts
/// because the bridge contract receives no as-of instant.
/// </remarks>
public class GraphRagExperimentTests
{
    private enum QueryKind
    {
        Local,
        Global,
        Temporal,
        Provenance,
    }

    private sealed record SourcedFact(
        EntityTriplet Fact,
        string SourceDocumentId,
        DateOnly ValidFrom,
        DateOnly? ValidUntil)
    {
        public string Key => KeyOf(Fact);

        public bool ActiveOn(DateOnly day) =>
            ValidFrom <= day && (ValidUntil is null || day <= ValidUntil.Value);
    }

    private sealed record ExperimentQuery(
        string Text,
        QueryKind Kind,
        DateOnly? AsOf,
        string[] ExpectedFactKeys,
        string? ExpectedSummaryMarker = null,
        string? ExpectedSourceDocumentId = null);

    private static string KeyOf(EntityTriplet fact) => $"{fact.Subject}|{fact.Predicate}|{fact.Object}";

    private static readonly SearchDocument[] Corpus =
    [
        new(
            "d1",
            "acme supplies pumps for the chemical plant",
            Fields: new Dictionary<string, string> { ["source"] = "d1" }),
        new(
            "d2",
            "the pumps failed after the v3 upgrade",
            Fields: new Dictionary<string, string> { ["source"] = "d2" }),
        new(
            "d3",
            "v3 supersedes v2 in the controller",
            Fields: new Dictionary<string, string> { ["source"] = "d3" }),
        new(
            "d4",
            "maintenance incidents concentrate on pump overhauls across the fleet",
            Fields: new Dictionary<string, string> { ["source"] = "d4" }),
    ];

    private static readonly SourcedFact[] Facts =
    [
        new(new EntityTriplet("acme", "supplies", "pumps"), "d1", new DateOnly(2023, 1, 1), new DateOnly(2024, 12, 31)),
        new(new EntityTriplet("acme", "supplies", "turbines"), "d2", new DateOnly(2025, 1, 1), null),
        new(new EntityTriplet("pumps", "failed_after", "v3"), "d2", new DateOnly(2024, 3, 1), new DateOnly(2024, 9, 30)),
        new(new EntityTriplet("v3", "supersedes", "v2"), "d3", new DateOnly(2024, 1, 1), null),
    ];

    private static readonly ExperimentQuery[] Queries =
    [
        new("which pumps does acme supply", QueryKind.Local, null, ["acme|supplies|pumps"]),
        new("what failed after the v3 upgrade", QueryKind.Local, null, ["pumps|failed_after|v3"]),
        new("what does v3 supersede", QueryKind.Local, null, ["v3|supersedes|v2"]),
        new("what are the main maintenance issues across the fleet", QueryKind.Global, null, [], "maintenance"),
        new("summarize fleet wide pump problems", QueryKind.Global, null, [], "fleet"),
        new("acme supply pumps in 2024", QueryKind.Temporal, new DateOnly(2024, 6, 1), ["acme|supplies|pumps", "pumps|failed_after|v3"]),
        new("pumps failed after v3 in 2025", QueryKind.Temporal, new DateOnly(2025, 6, 1), ["v3|supersedes|v2"]),
        new("acme turbines supply in 2025", QueryKind.Temporal, new DateOnly(2025, 6, 1), ["acme|supplies|turbines"]),
        new("which document states acme supplies pumps", QueryKind.Provenance, null, ["acme|supplies|pumps"], ExpectedSourceDocumentId: "d1"),
        new("which document mentions pumps failed after v3", QueryKind.Provenance, null, ["pumps|failed_after|v3"], ExpectedSourceDocumentId: "d2"),
    ];

    private static readonly Dictionary<string, string[]> EntitiesByQuery = new(StringComparer.Ordinal)
    {
        ["which pumps does acme supply"] = ["acme|supplies|pumps"],
        ["what failed after the v3 upgrade"] = ["pumps|failed_after|v3"],
        ["what does v3 supersede"] = ["v3|supersedes|v2"],
        ["acme supply pumps in 2024"] = ["acme|supplies|pumps"],
        ["pumps failed after v3 in 2025"] = ["pumps|failed_after|v3", "v3|supersedes|v2"],
        ["acme turbines supply in 2025"] = ["acme|supplies|turbines"],
        ["which document states acme supplies pumps"] = ["acme|supplies|pumps"],
        ["which document mentions pumps failed after v3"] = ["pumps|failed_after|v3"],
    };

    private static readonly string[] Summaries =
    [
        "maintenance incidents concentrate on pump overhauls",
        "fleet turbine supply moved to the 2025 plan",
    ];

    private static GraphAwareSearchEngine Engine(out SourcedGraphBridge bridge)
    {
        var ranker = new RankedTextSearchEngine(new InMemoryTextIndex(), new Bm25Scorer());
        ranker.Index(Corpus);
        bridge = new SourcedGraphBridge(Facts, Summaries);
        return new GraphAwareSearchEngine(ranker, bridge);
    }

    [Fact]
    public void Baseline_CoverageProvenanceAndTemporalLeakageAreMeasured()
    {
        GraphAwareSearchEngine engine = Engine(out SourcedGraphBridge bridge);
        var outcomes = new List<(ExperimentQuery Query, GraphHydratedResults Hydrated, int SubGraphCalls, bool ProvenanceHit)>();

        foreach (ExperimentQuery query in Queries)
        {
            int callsBefore = bridge.SubGraphCalls;
            GraphHydratedResults hydrated = engine.SearchWithGraphFacts(query.Text);
            int calls = bridge.SubGraphCalls - callsBefore;
            bool provenanceHit = query.ExpectedSourceDocumentId is { } source
                && hydrated.Results.Any(result =>
                    result.Document.Fields is { } fields
                    && fields.TryGetValue("source", out string? actual)
                    && string.Equals(actual, source, StringComparison.Ordinal));

            outcomes.Add((query, hydrated, calls, provenanceHit));
        }

        // Local questions: the current compact bridge returns at least one expected fact.
        var local = outcomes.Where(outcome => outcome.Query.Kind == QueryKind.Local).ToList();
        double localCoverage = local.Count(outcome =>
            outcome.Hydrated.Facts.Any(fact => outcome.Query.ExpectedFactKeys.Contains(KeyOf(fact)))) / (double)local.Count;
        Assert.Equal(1.0, localCoverage);

        // Global questions: no entity is mined, so the sub-graph is never asked and no summary is carried.
        var global = outcomes.Where(outcome => outcome.Query.Kind == QueryKind.Global).ToList();
        double globalCoverage = global.Count(outcome =>
        {
            ExperimentQuery query = outcome.Query;
            return query.ExpectedSummaryMarker is { } marker
                && outcome.Hydrated.CommunitySummaries.Any(summary => summary.Contains(marker, StringComparison.Ordinal));
        }) / (double)global.Count;
        Assert.Equal(0.0, globalCoverage);
        Assert.All(global, outcome => Assert.Equal(0, outcome.SubGraphCalls));
        Assert.All(global, outcome => Assert.Empty(outcome.Hydrated.CommunitySummaries));

        // Returned facts carry no source id in EntityTriplet, so fact-level provenance is structurally zero.
        Assert.All(
            typeof(EntityTriplet).GetProperties(),
            property => Assert.DoesNotContain("Source", property.Name, StringComparison.OrdinalIgnoreCase));
        var provenanceQueries = outcomes.Where(outcome => outcome.Query.Kind == QueryKind.Provenance).ToList();
        int returnedExpectedFacts = provenanceQueries.Sum(outcome =>
            outcome.Hydrated.Facts.Count(fact => outcome.Query.ExpectedFactKeys.Contains(KeyOf(fact))));
        Assert.Equal(2, returnedExpectedFacts);
        double factProvenance = 0.0 / returnedExpectedFacts;
        Assert.Equal(0.0, factProvenance);

        // Hit-level provenance already works through the document's source field.
        double hitProvenance = provenanceQueries.Count(outcome => outcome.ProvenanceHit) / (double)provenanceQueries.Count;
        Assert.Equal(1.0, hitProvenance);

        // Temporal questions: the bridge receives no as-of instant, so expired and future facts leak.
        var temporal = outcomes.Where(outcome => outcome.Query.Kind == QueryKind.Temporal).ToList();
        int temporalExact = 0;
        int leakedFacts = 0;
        int returnedFacts = 0;

        foreach (var outcome in temporal)
        {
            DateOnly asOf = outcome.Query.AsOf!.Value;
            var actual = outcome.Hydrated.Facts.Select(KeyOf).ToHashSet(StringComparer.Ordinal);
            // Leakage is measured over every returned fact that is not active on the requested day.
            if (actual.SetEquals(outcome.Query.ExpectedFactKeys))
                temporalExact++;

            foreach (EntityTriplet fact in outcome.Hydrated.Facts)
            {
                returnedFacts++;
                SourcedFact sourced = Facts.Single(candidate => KeyOf(candidate.Fact) == KeyOf(fact));

                if (!sourced.ActiveOn(asOf))
                    leakedFacts++;
            }

            Assert.NotEmpty(actual);
        }

        Assert.Equal(0, temporalExact);
        Assert.Equal(8, returnedFacts);
        Assert.Equal(4, leakedFacts);
        double temporalExactness = temporalExact / (double)temporal.Count;
        double temporalLeakage = leakedFacts / (double)returnedFacts;
        Assert.Equal(0.0, temporalExactness);
        Assert.Equal(0.5, temporalLeakage);

        // Every query that mined entities queried the bridge; global questions did not.
        Assert.Equal(outcomes.Count - global.Count, bridge.SubGraphCalls);
    }

    private sealed class SourcedGraphBridge : IKnowledgeGraphBridge
    {
        private readonly Dictionary<string, EntityTriplet> _factsByKey;
        private readonly IReadOnlyList<string> _summaries;

        public SourcedGraphBridge(IEnumerable<SourcedFact> facts, IReadOnlyList<string> summaries)
        {
            _factsByKey = facts.ToDictionary(fact => fact.Key, fact => fact.Fact, StringComparer.Ordinal);
            _summaries = summaries;
        }

        public string Name => "sourced-memory-graph";

        public int SubGraphCalls { get; private set; }

        public Task<IReadOnlyList<EntityTriplet>> ExtractRelationsAsync(
            string text,
            CancellationToken cancellationToken = default)
        {
            if (!EntitiesByQuery.TryGetValue(text, out string[]? keys))
                return Task.FromResult<IReadOnlyList<EntityTriplet>>([]);

            return Task.FromResult<IReadOnlyList<EntityTriplet>>([.. keys.Select(key => _factsByKey[key])]);
        }

        public Task<GraphContext> QuerySubGraphAsync(
            IReadOnlyCollection<string> entities,
            int maxHops = 2,
            CancellationToken cancellationToken = default)
        {
            SubGraphCalls++;
            var matched = _factsByKey.Values
                .Where(fact => entities.Contains(fact.Subject, StringComparer.Ordinal)
                    || entities.Contains(fact.Object, StringComparer.Ordinal))
                .ToList();

            return Task.FromResult(new GraphContext(matched, _summaries));
        }
    }
}
