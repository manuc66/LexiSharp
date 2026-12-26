using LexiSharp.Adaptive;
using LexiSharp.Ranking;
using Xunit;

namespace LexiSharp.Tests;

public class QueryFeedbackHistoryThreadSafetyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private static QueryFeedbackHistory Decaying() =>
        new(
            tokenizer: null,
            new RecencyPolicy(TimeSpan.FromDays(10), TimeSpan.FromDays(365)));

    [Fact]
    public async Task ConcurrentRecords_OnSameDecayingPair_DoNotLoseUpdates()
    {
        using var history = Decaying();
        const int writers = 4;
        const int perWriter = 400;

        var tasks = Enumerable.Range(0, writers)
            .Select(_ => Task.Run(() =>
            {
                for (int i = 0; i < perWriter; i++)
                    history.Record("quarterly report", "doc-1", 1.0, T0);
            }))
            .ToArray();

        await Task.WhenAll(tasks);

        var snapshot = history.SnapshotTimed();
        Assert.Single(snapshot);
        Assert.Equal(writers * perWriter, snapshot[0].Weight, 9);
        Assert.Equal(T0, snapshot[0].At);
    }

    [Fact]
    public async Task ConcurrentRecords_OnSamePair_DoNotLoseUpdates()
    {
        using var history = new QueryFeedbackHistory();
        const int writers = 4;
        const int perWriter = 400;

        var tasks = Enumerable.Range(0, writers)
            .Select(_ => Task.Run(() =>
            {
                for (int i = 0; i < perWriter; i++)
                    history.Record("quarterly report", "doc-1");
            }))
            .ToArray();

        await Task.WhenAll(tasks);

        var snapshot = history.Snapshot();
        Assert.Single(snapshot);
        Assert.Equal(writers * perWriter, snapshot[0].DocumentWeights["doc-1"], 9);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentReadersAndWriters_DoNotThrow(bool decaying)
    {
        using QueryFeedbackHistory history = decaying ? Decaying() : new QueryFeedbackHistory();

        void Record(string query, string documentId)
        {
            if (decaying)
                history.Record(query, documentId, T0);
            else
                history.Record(query, documentId);
        }

        Record("shared query", "seed-doc");

        const int writerCount = 4;
        const int readerCount = 4;
        const int writerIterations = 80;
        const int readerIterations = 100;

        var writers = Enumerable.Range(0, writerCount)
            .Select(w => Task.Run(() =>
            {
                for (int i = 0; i < writerIterations; i++)
                {
                    string query = $"shared query writer {w} item {i}";
                    string document = $"doc-{w}-{i}";

                    Record(query, document);

                    if (i % 5 == 0)
                        history.Forget(query);
                }
            }))
            .ToArray();

        var readers = Enumerable.Range(0, readerCount)
            .Select(reader => Task.Run(() =>
            {
                var now = T0 + TimeSpan.FromDays(1);

                for (int i = 0; i < readerIterations; i++)
                {
                    if (decaying)
                    {
                        _ = history.GetAssociations("shared query", now);
                        _ = history.GetFuzzyAssociationScores("shared query writer", now, minSimilarity: 0.01);
                        _ = history.GetFuzzyAssociations("shared query", now, minSimilarity: 0.01);
                        _ = history.SnapshotTimed();
                    }
                    else
                    {
                        _ = history.GetAssociations("shared query");
                        _ = history.GetFuzzyAssociationScores("shared query writer", minSimilarity: 0.01);
                        _ = history.GetFuzzyAssociations("shared query", minSimilarity: 0.01);
                        _ = history.Snapshot();
                    }

                    _ = history.Count;
                }
            }))
            .ToArray();

        await Task.WhenAll(writers.Concat(readers));

        var associations = decaying
            ? history.GetAssociations("shared query", T0 + TimeSpan.FromDays(1))
            : history.GetAssociations("shared query");

        Assert.Single(associations);
        Assert.Equal("seed-doc", associations[0].DocumentId);
    }

    [Fact]
    public void Snapshot_ReturnsDetachedCopies()
    {
        using var history = new QueryFeedbackHistory();
        history.Record("quarterly report", "doc-1");

        var snapshot = history.Snapshot();
        var weights = snapshot[0].DocumentWeights;

        history.Record("quarterly report", "doc-1");

        // The live dictionary is not exposed: a snapshot stays at the state captured under the lock.
        Assert.Equal(1.0, weights["doc-1"], 12);
        Assert.Equal(2.0, history.Snapshot()[0].DocumentWeights["doc-1"], 12);
    }

    [Fact]
    public void Dispose_ThenMembersThrowObjectDisposedException_AndDisposeIsIdempotent()
    {
        var history = Decaying();
        history.Record("quarterly report", "doc-1", T0);

        history.Dispose();
        history.Dispose();

        var entries = Array.Empty<(string Query, IReadOnlyDictionary<string, double> DocumentWeights)>();
        var timed = Array.Empty<(string Query, string DocumentId, double Weight, DateTimeOffset At)>();

        Assert.Throws<ObjectDisposedException>(() => history.Record("q", "doc"));
        Assert.Throws<ObjectDisposedException>(() => history.Record("q", "doc", T0));
        Assert.Throws<ObjectDisposedException>(() => history.Record("q", "doc", 1.0, T0));
        Assert.Throws<ObjectDisposedException>(() => history.Seed(new[] { ("q", "doc", T0) }));
        Assert.Throws<ObjectDisposedException>(() => history.Forget("q"));
        Assert.Throws<ObjectDisposedException>(() => history.GetAssociations("q"));
        Assert.Throws<ObjectDisposedException>(() => history.GetAssociations("q", T0));
        Assert.Throws<ObjectDisposedException>(() => history.GetFuzzyAssociations("q"));
        Assert.Throws<ObjectDisposedException>(() => history.GetFuzzyAssociations("q", T0));
        Assert.Throws<ObjectDisposedException>(() => history.GetFuzzyAssociationScores("q"));
        Assert.Throws<ObjectDisposedException>(() => history.GetFuzzyAssociationScores("q", T0));
        Assert.Throws<ObjectDisposedException>(() => history.Snapshot());
        Assert.Throws<ObjectDisposedException>(() => history.SnapshotTimed());
        Assert.Throws<ObjectDisposedException>(() => history.Restore(entries));
        Assert.Throws<ObjectDisposedException>(() => history.Restore(entries, T0));
        Assert.Throws<ObjectDisposedException>(() => history.RestoreTimed(timed));
        Assert.Throws<ObjectDisposedException>(() => _ = history.Count);
    }
}
