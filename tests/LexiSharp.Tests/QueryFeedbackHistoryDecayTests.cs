using LexiSharp.Adaptive;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class QueryFeedbackHistoryDecayTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan HalfLife = TimeSpan.FromDays(10);

    private static QueryFeedbackHistory Decaying(
        TimeSpan? halfLife = null,
        TimeSpan? maxAge = null) =>
        new(
            tokenizer: null,
            new RecencyPolicy(halfLife ?? HalfLife, maxAge ?? Timeout.InfiniteTimeSpan));

    private static double Saturate(double mass) =>
        mass == 0 ? 0 : Math.Sign(mass) * (1.0 - Math.Pow(2.0, -Math.Abs(mass)));

    private static double StrengthAt(QueryFeedbackHistory history, string query, DateTimeOffset now)
    {
        var associations = history.GetAssociations(query, now);
        Assert.Single(associations);
        return associations[0].Strength;
    }

    [Fact]
    public void FreshClick_IsHalfStrength_AndHalvesEveryHalfLife()
    {
        var history = Decaying();

        history.Record("q", "doc", T0);

        Assert.Equal(Saturate(1.0), StrengthAt(history, "q", T0), 12);
        Assert.Equal(Saturate(0.5), StrengthAt(history, "q", T0 + HalfLife), 12);
        Assert.Equal(Saturate(0.25), StrengthAt(history, "q", T0 + (HalfLife * 2)), 12);
    }

    [Fact]
    public void NoHitsAcrossSeveralHalfLives_KeepsDecaying()
    {
        var history = Decaying(maxAge: TimeSpan.FromDays(365));

        history.Record("q", "doc", T0);

        double atTwo = StrengthAt(history, "q", T0 + (HalfLife * 2));
        double atTen = StrengthAt(history, "q", T0 + (HalfLife * 10));

        Assert.Equal(Saturate(0.25), atTwo, 12);
        Assert.Equal(Saturate(1.0 / 1024.0), atTen, 12);
        Assert.True(atTen > 0);
        Assert.True(atTen < atTwo);
    }

    [Fact]
    public void MaxAge_ExpiresEachPair_EvenWhenASiblingDocumentWasRefreshed()
    {
        var history = Decaying(maxAge: TimeSpan.FromDays(15));

        history.Record("q", "old", T0);
        history.Record("q", "new", T0 + TimeSpan.FromDays(10));

        // At 15 days the old pair is still inside MaxAge (the policy expires only strictly beyond it).
        var atBoundary = history.GetAssociations("q", T0 + TimeSpan.FromDays(15));
        Assert.Equal(2, atBoundary.Count);
        Assert.Contains(atBoundary, a => a.DocumentId == "old");

        var expired = history.GetAssociations("q", T0 + TimeSpan.FromDays(15) + TimeSpan.FromTicks(1));

        // The new pairing refreshed only its own clock; the old document's age stays 15d+1tick.
        Assert.Single(expired);
        Assert.Equal("new", expired[0].DocumentId);
        Assert.Equal(Saturate(Math.Pow(0.5, 5.0 / 10.0)), expired[0].Strength, 12);
    }

    [Fact]
    public void RecordOnAnotherDocument_DoesNotRefreshTheFirstPairsMass()
    {
        var history = Decaying();

        history.Record("q", "old", T0);
        history.Record("q", "new", T0 + HalfLife);

        var now = T0 + HalfLife;
        var associations = history.GetAssociations("q", now);

        Assert.Equal(2, associations.Count);
        Assert.Equal("new", associations[0].DocumentId);
        Assert.Equal(Saturate(1.0), associations[0].Strength, 12);
        Assert.Equal("old", associations[1].DocumentId);
        Assert.Equal(Saturate(0.5), associations[1].Strength, 12);

        // The stored state proves the old mass was not decayed and re-normalized by the sibling event.
        var snapshot = history.SnapshotTimed();
        Assert.Contains(snapshot, p => p.DocumentId == "old" && p.Weight == 1.0 && p.At == T0);
        Assert.Contains(snapshot, p => p.DocumentId == "new" && p.Weight == 1.0 && p.At == now);
    }

    [Fact]
    public void TenOldClicksVersusOneRecentClick_TheRecentClickWins()
    {
        var history = Decaying(halfLife: TimeSpan.FromDays(30));

        for (int i = 0; i < 10; i++)
            history.Record("quarterly report", "old-doc", 1.0, T0);

        var recent = T0 + TimeSpan.FromDays(180); // six half-lives
        history.Record("quarterly report", "new-doc", 1.0, recent);

        var associations = history.GetAssociations("quarterly report", recent);

        Assert.Equal("new-doc", associations[0].DocumentId);
        Assert.Equal(Saturate(1.0), associations[0].Strength, 12);
        Assert.Equal("old-doc", associations[1].DocumentId);
        Assert.Equal(Saturate(10.0 * Math.Pow(2.0, -6.0)), associations[1].Strength, 12);
        Assert.True(associations[0].Strength > associations[1].Strength);
    }

    [Fact]
    public void SignedMass_DecaysAcceptanceAndRejectionOnTheirOwnClocks()
    {
        var history = Decaying();

        history.Record("q", "doc", 1.0, T0);
        history.Record("q", "doc", -1.0, T0 + HalfLife);

        // 1 * 0.5 + (-1) = -0.5 at the second event; then -0.25 one half-life later.
        Assert.Equal(Saturate(-0.5), StrengthAt(history, "q", T0 + HalfLife), 12);
        Assert.Equal(Saturate(-0.25), StrengthAt(history, "q", T0 + (HalfLife * 2)), 12);

        var snapshot = history.SnapshotTimed();
        Assert.Single(snapshot);
        Assert.Equal(-0.5, snapshot[0].Weight, 12);
        Assert.Equal(T0 + HalfLife, snapshot[0].At);
    }

    [Fact]
    public void IsolatedOldQuery_DecaysInGetAssociations_InsteadOfStayingAtOne()
    {
        var history = Decaying();

        history.Record("single old query", "old-doc", T0);

        double strength = StrengthAt(history, "single old query", T0 + (HalfLife * 3));

        Assert.Equal(Saturate(0.125), strength, 12);
        Assert.True(strength < 0.1);
    }

    [Fact]
    public void FuzzyRead_UsesAbsoluteStrengths_NotThePerQueryMaximum()
    {
        var history = Decaying();

        history.Record("weekly sync", "old-doc", T0);

        var fresh = T0 + (HalfLife * 3);
        history.Record("weekly sync report", "fresh-doc", fresh);

        var scores = history.GetFuzzyAssociationScores("weekly sync report", fresh, minSimilarity: 0.1);

        // Similarity 2/3 for the old query, whose single document would have kept ratio 1 under
        // per-query max normalization. Its strength now carries the full age decay.
        Assert.Equal((2.0 / 3.0) * Saturate(0.125), scores["old-doc"], 12);
        Assert.Equal(Saturate(1.0), scores["fresh-doc"], 12);
        Assert.True(scores["old-doc"] < scores["fresh-doc"]);

        var ordered = history.GetFuzzyAssociations("weekly sync report", fresh, minSimilarity: 0.1);
        Assert.Equal("fresh-doc", ordered[0].DocumentId);
    }

    [Fact]
    public void FuzzyNegativeAssociation_DecaysTowardZero()
    {
        var history = Decaying();

        history.Record("weekly sync", "bad-doc", -2.0, T0);

        var atRecord = history.GetFuzzyAssociationScores("weekly sync", T0, minSimilarity: 0.1);
        var atHalfLife = history.GetFuzzyAssociationScores("weekly sync", T0 + HalfLife, minSimilarity: 0.1);
        var atTwo = history.GetFuzzyAssociationScores("weekly sync", T0 + (HalfLife * 2), minSimilarity: 0.1);

        Assert.Equal(Saturate(-2.0), atRecord["bad-doc"], 12);
        Assert.Equal(Saturate(-1.0), atHalfLife["bad-doc"], 12);
        Assert.Equal(Saturate(-0.5), atTwo["bad-doc"], 12);
        Assert.True(atRecord["bad-doc"] < atHalfLife["bad-doc"]);
        Assert.True(atHalfLife["bad-doc"] < atTwo["bad-doc"]);
    }

    [Fact]
    public void FuzzyScores_WithOnlyDocumentIds_OmitsOtherDocumentsInDecayMode()
    {
        var history = Decaying();

        history.Record("weekly sync", "keep", T0);
        history.Record("weekly sync", "drop", T0);

        var scores = history.GetFuzzyAssociationScores(
            "weekly sync",
            T0 + HalfLife,
            minSimilarity: 0.1,
            onlyDocumentIds: new HashSet<string> { "keep" });

        Assert.Single(scores);
        Assert.Equal(Saturate(0.5), scores["keep"], 12);
    }

    [Fact]
    public void SnapshotTimed_RoundTripsInstantsAndAges()
    {
        var original = Decaying();

        original.Record("q", "a", 2.0, T0);
        original.Record("q", "b", -1.0, T0 + TimeSpan.FromDays(3));

        var restored = Decaying();
        restored.RestoreTimed(original.SnapshotTimed());

        var now = T0 + TimeSpan.FromDays(15);
        var expected = original.GetAssociations("q", now);
        var actual = restored.GetAssociations("q", now);

        Assert.Equal(expected.Count, actual.Count);

        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].DocumentId, actual[i].DocumentId);
            Assert.Equal(expected[i].Strength, actual[i].Strength, 12);
        }

        // A later record continues from the restored mass and its own instant.
        restored.Record("q", "a", 1.0, now);

        var snapshot = restored.SnapshotTimed();
        var a = Assert.Single(snapshot, p => p.DocumentId == "a");
        double expectedMass = (2.0 * Math.Pow(2.0, -15.0 / 10.0)) + 1.0;
        Assert.Equal(expectedMass, a.Weight, 12);
        Assert.Equal(now, a.At);
    }

    [Fact]
    public void RestoreUntimed_IntoDecayingHistory_AssignsTheGivenInstant()
    {
        var source = new QueryFeedbackHistory();
        source.Record("q", "a");
        source.Record("q", "a");
        source.Record("q", "b");

        var restored = Decaying();
        restored.Restore(source.Snapshot(), T0);

        var atT0 = restored.GetAssociations("q", T0);
        Assert.Equal(2, atT0.Count);
        Assert.Equal("a", atT0[0].DocumentId);
        Assert.Equal(Saturate(2.0), atT0[0].Strength, 12);
        Assert.Equal(Saturate(1.0), atT0[1].Strength, 12);

        var atHalfLife = restored.GetAssociations("q", T0 + HalfLife);
        Assert.Equal(Saturate(1.0), atHalfLife[0].Strength, 12);
        Assert.Equal(Saturate(0.5), atHalfLife[1].Strength, 12);
    }

    [Fact]
    public void UntimedMembers_ThrowOnDecayingHistory_AndPointAtTimedOnes()
    {
        var history = Decaying();

        Assert.Throws<InvalidOperationException>(() => history.Record("q", "doc"));
        Assert.Throws<InvalidOperationException>(() => history.GetAssociations("q"));
        Assert.Throws<InvalidOperationException>(() => history.GetFuzzyAssociations("q"));
        Assert.Throws<InvalidOperationException>(() => history.GetFuzzyAssociationScores("q"));
        Assert.Throws<InvalidOperationException>(() => history.Snapshot());
        Assert.Throws<InvalidOperationException>(() => history.Restore(
            Array.Empty<(string Query, IReadOnlyDictionary<string, double> DocumentWeights)>()));
    }

    [Fact]
    public void TimedSnapshotMembers_ThrowOnNonDecayingHistory()
    {
        var history = new QueryFeedbackHistory();

        Assert.Null(history.DecayPolicy);
        Assert.Throws<InvalidOperationException>(() => history.SnapshotTimed());
        Assert.Throws<InvalidOperationException>(() => history.RestoreTimed(
            Array.Empty<(string Query, string DocumentId, double Weight, DateTimeOffset At)>()));
    }

    [Fact]
    public void TimestampedRecord_OnNonDecayingHistory_IgnoresTheInstant()
    {
        var history = new QueryFeedbackHistory();

        history.Record("q", "doc", 1.0, T0 + TimeSpan.FromDays(100));
        history.Record("q", "doc", 2.0, T0 - TimeSpan.FromDays(100));

        // The historical mode has no clock: timestamped writes still only accumulate, and a
        // timestamped read ignores now.
        var atT0 = history.GetAssociations("q", T0);
        Assert.Single(atT0);
        Assert.Equal(1.0, atT0[0].Strength, 12);

        var snapshot = history.Snapshot();
        Assert.Equal(3.0, snapshot[0].DocumentWeights["doc"], 12);
    }

    [Fact]
    public void TimestampedReadsAndRestore_OnNonDecayingHistory_IgnoreInstant()
    {
        var history = new QueryFeedbackHistory();
        history.Record("quarterly report", "doc", 3.0, T0);

        var later = T0.AddYears(100);

        var associations = history.GetAssociations("quarterly report", later);
        Assert.Single(associations);
        Assert.Equal(1.0, associations[0].Strength, 12);

        var scores = history.GetFuzzyAssociationScores("quarterly report", later);
        Assert.Equal(1.0, scores["doc"], 12);

        var fuzzy = history.GetFuzzyAssociations("quarterly report", later);
        Assert.Single(fuzzy);

        history.Restore(history.Snapshot(), later);
        Assert.Equal(1.0, history.GetAssociations("quarterly report")[0].Strength, 12);
    }

    [Fact]
    public void BackwardRecordInstant_ForSamePair_IsRejected_ButOtherPairsMayBeOlder()
    {
        var history = Decaying();

        history.Record("q", "doc", T0);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            history.Record("q", "doc", 1.0, T0 - TimeSpan.FromTicks(1)));

        // Different pairs have independent clocks.
        history.Record("q", "other", T0 - TimeSpan.FromDays(5));
        history.Record("another query", "doc", T0 - TimeSpan.FromDays(5));

        Assert.Equal(2, history.GetAssociations("q", T0).Count);
        Assert.Single(history.GetAssociations("another query", T0));
    }

    [Fact]
    public void ReadBeforeLastObservation_SeesMassAtLastUpdate_WithoutAmplifying()
    {
        var history = Decaying();

        history.Record("q", "doc", T0);
        history.Record("q", "doc", 1.0, T0 + HalfLife); // 0.5 + 1 = 1.5 at T0 + H

        var earlier = history.GetAssociations("q", T0);

        Assert.Single(earlier);
        Assert.Equal(Saturate(1.5), earlier[0].Strength, 12);
    }

    [Fact]
    public void Seed_WithInstants_RecordsEachPairOnItsOwnClock()
    {
        var history = Decaying();

        history.Seed(new[]
        {
            ("q", "unit", T0),
        });
        history.Seed(new[]
        {
            ("q", "weighted", 2.0, T0 + HalfLife),
        });

        var associations = history.GetAssociations("q", T0 + HalfLife);

        Assert.Equal(2, associations.Count);
        Assert.Equal("weighted", associations[0].DocumentId);
        Assert.Equal(Saturate(2.0), associations[0].Strength, 12);
        Assert.Equal("unit", associations[1].DocumentId);
        Assert.Equal(Saturate(0.5), associations[1].Strength, 12);
    }

    [Fact]
    public void Forget_RemovesDecayingAssociation()
    {
        var history = Decaying();
        history.Record("q", "doc", T0);

        history.Forget("q");

        Assert.Empty(history.GetAssociations("q", T0));
        Assert.Equal(0, history.Count);
    }

    [Fact]
    public void RestoreTimed_WithAnInvalidEntry_LeavesTheExistingHistoryIntact()
    {
        QueryFeedbackHistory history = Decaying();
        history.Record("old query", "doc", T0);

        Assert.Throws<ArgumentOutOfRangeException>(() => history.RestoreTimed(new[]
        {
            ("new query", "x", double.NaN, T0),
        }));

        Assert.Single(history.GetAssociations("old query", T0));
        Assert.Empty(history.GetAssociations("new query", T0));
    }

    [Fact]
    public void TimedFuzzyReads_RejectNaNMinSimilarity()
    {
        QueryFeedbackHistory history = Decaying();
        history.Record("weekly sync", "doc", T0);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => history.GetFuzzyAssociations("weekly sync", T0, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => history.GetFuzzyAssociationScores("weekly sync", T0, double.NaN));
    }

    [Fact]
    public void Constructor_NullDecay_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new QueryFeedbackHistory(tokenizer: null, decay: null!));
    }

    [Fact]
    public void DecayPolicy_ExposesConfiguredPolicy()
    {
        var policy = new RecencyPolicy(HalfLife, TimeSpan.FromDays(30));

        var history = new QueryFeedbackHistory(tokenizer: null, policy);

        Assert.Same(policy, history.DecayPolicy);
    }
}
