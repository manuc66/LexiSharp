using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Cli;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// The watch loop's scheduling and lock-depth decisions are pure functions, so their invariants
/// are checked as properties over arbitrary states instead of timing-dependent sleeps.
/// </summary>
public class WatchSchedulerPropertiesTests
{
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Fallback = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HashVerification = TimeSpan.FromMinutes(1);

    private static WatchTick Tick(WatchScheduleState state, DateTime now, bool isStore) =>
        WatchScheduler.Tick(state, now, isStore, Poll, Debounce, Fallback, HashVerification);

    private static Gen<WatchScheduleState> State() =>
        from dirty in Gen.Choose(0, 1)
        from manifestChanged in Gen.Choose(0, 1)
        from fallbackOffset in Gen.Choose(-10, 100)
        from hashOffset in Gen.Choose(-10, 1200)
        from hasDeadline in Gen.Choose(0, 1)
        from deadlineOffset in Gen.Choose(0, 40)
        select new WatchScheduleState(
            Dirty: dirty == 1,
            ManifestChanged: manifestChanged == 1,
            NextFallback: Origin.AddSeconds(fallbackOffset),
            NextHashVerification: Origin.AddSeconds(hashOffset),
            CoalesceDeadline: hasDeadline == 1 ? Origin.AddMilliseconds(deadlineOffset * 100) : null);

    [Property(MaxTest = 100)]
    public Property Tick_NeverBusySpins() =>
        Prop.ForAll(Arb.From(State()), state =>
        {
            foreach (bool isStore in new[] { false, true })
            {
                WatchTick tick = Tick(state, Origin, isStore);

                if (tick.Decision == WatchDecision.Wait && tick.Delay != Poll)
                    return false;

                if (tick.Decision == WatchDecision.Coalesce && tick.Delay <= TimeSpan.Zero)
                    return false;

                if (tick.Decision == WatchDecision.Sync && tick.Delay != TimeSpan.Zero)
                    return false;
            }

            return true;
        });

    [Property(MaxTest = 100)]
    public Property ContinuousDirtyCannotStarveSync() =>
        Prop.ForAll(Arb.From(Gen.Choose(0, 50)), initialOffsetMs =>
        {
            DateTime now = Origin;
            var state = new WatchScheduleState(
                Dirty: true,
                ManifestChanged: false,
                NextFallback: now + Fallback,
                NextHashVerification: now + HashVerification,
                CoalesceDeadline: initialOffsetMs == 0 ? null : now.AddMilliseconds(initialOffsetMs));
            DateTime triggeredAt = now;

            for (int i = 0; i < 40; i++)
            {
                WatchTick tick = Tick(state with { Dirty = true }, now, isStore: false);
                state = tick.NextState;

                if (tick.Decision == WatchDecision.Sync)
                    return now - triggeredAt <= Debounce + Poll;

                now += Poll;
            }

            return false;
        });

    [Property(MaxTest = 100)]
    public Property AnyTriggerEventuallySyncs() =>
        Prop.ForAll(
            Arb.From(from state in State() from isStore in Gen.Choose(0, 1) select (State: state, IsStore: isStore == 1)),
            sample =>
            {
                if (!sample.State.Dirty && !(sample.IsStore && sample.State.ManifestChanged))
                    return true;

                DateTime now = Origin;
                DateTime expectedDeadline = sample.State.CoalesceDeadline ?? Origin + Debounce;
                WatchScheduleState state = sample.State with
                {
                    NextFallback = Origin + Fallback,
                    NextHashVerification = Origin + HashVerification,
                };

                for (int i = 0; i < 60; i++)
                {
                    WatchTick tick = Tick(state, now, sample.IsStore);
                    state = tick.NextState;

                    if (tick.Decision == WatchDecision.Sync)
                        return now - Origin <= expectedDeadline - Origin + Poll;

                    now += Poll;
                }

                return false;
            });

    [Property(MaxTest = 100)]
    public Property AfterSyncIdleTicksWaitUntilNewTrigger() =>
        Prop.ForAll(
            Arb.From(from state in State() from isStore in Gen.Choose(0, 1) select (State: state, IsStore: isStore == 1)),
            sample =>
            {
                DateTime now = Origin;
                WatchScheduleState state = sample.State with
                {
                    Dirty = true,
                    NextFallback = Origin + Fallback,
                    NextHashVerification = Origin + HashVerification,
                };
                bool synced = false;

                for (int i = 0; i < 60; i++)
                {
                    WatchTick tick = Tick(state, now, sample.IsStore);
                    state = tick.NextState;

                    if (tick.Decision == WatchDecision.Sync)
                    {
                        synced = true;
                        break;
                    }

                    now += Poll;
                }

                if (!synced)
                    return false;

                // No new event and fallback rescheduled: a stale trigger or deadline would cause
                // an immediate duplicate sync.
                WatchScheduleState idle = state with
                {
                    Dirty = false,
                    ManifestChanged = false,
                    NextFallback = now + Fallback,
                    NextHashVerification = now + HashVerification,
                };

                return Tick(idle, now, sample.IsStore).Decision == WatchDecision.Wait;
            });

    [Property(MaxTest = 100)]
    public Property PendingDebounceSyncsEvenWhenNoFurtherEventsArrive() =>
        Prop.ForAll(
            Arb.From(from state in State() from isStore in Gen.Choose(0, 1) select (State: state, IsStore: isStore == 1)),
            sample =>
            {
                DateTime now = Origin;
                WatchScheduleState state = sample.State with
                {
                    NextFallback = Origin + Fallback,
                    NextHashVerification = Origin + HashVerification,
                    Dirty = true,
                };

                WatchTick first = Tick(state, now, sample.IsStore);

                if (first.Decision == WatchDecision.Sync)
                    return true;

                DateTime deadline = first.NextState.CoalesceDeadline!.Value;

                for (int i = 0; i < 80; i++)
                {
                    WatchTick tick = Tick(first.NextState, now, sample.IsStore);
                    first = tick;

                    if (tick.Decision == WatchDecision.Sync)
                        return now <= deadline + Poll;

                    now += Poll;
                }

                return false;
            });

    [Fact]
    public void DirectoryFallbackFiresWithoutEventsAndSchedulesHashVerification()
    {
        var state = new WatchScheduleState(false, false, Origin, Origin, null);
        WatchTick first = Tick(state, Origin, isStore: false);
        Assert.Equal(WatchDecision.Coalesce, first.Decision);

        WatchTick tick = Tick(first.NextState, Origin + Debounce, isStore: false);
        Assert.Equal(WatchDecision.Sync, tick.Decision);
        Assert.True(tick.VerifyHashes);
        Assert.Equal(Origin + Debounce + HashVerification, tick.NextState.NextHashVerification);
        Assert.Equal(Origin + Debounce + Fallback, tick.NextState.NextFallback);

        WatchTick quiet = Tick(
            first.NextState with { NextHashVerification = Origin + HashVerification },
            Origin + Debounce,
            isStore: false);
        Assert.Equal(WatchDecision.Sync, quiet.Decision);
        Assert.False(quiet.VerifyHashes);
    }

    [Fact]
    public void StoreModeIgnoresFallbackAndHashVerification()
    {
        var state = new WatchScheduleState(false, false, Origin, Origin, null);
        WatchTick tick = Tick(state, Origin, isStore: true);
        Assert.Equal(WatchDecision.Wait, tick.Decision);
        Assert.False(tick.VerifyHashes);

        WatchTick changed = Tick(state with { ManifestChanged = true }, Origin, isStore: true);
        Assert.Equal(WatchDecision.Coalesce, changed.Decision);
        Assert.False(changed.VerifyHashes);

        WatchTick applied = Tick(changed.NextState, Origin + Debounce, isStore: true);
        Assert.Equal(WatchDecision.Sync, applied.Decision);
    }

    [Property(MaxTest = 100)]
    public Property StoreLockDepths_TrackNestedAcquisitionsAndBalancedReleases() =>
        Prop.ForAll(
            Arb.From(
                from count in Gen.Choose(1, 30)
                from pathIndex in Gen.ArrayOf(Gen.Choose(0, 1), count)
                from enter in Gen.ArrayOf(Gen.Choose(0, 1), count)
                select (PathIndex: pathIndex, Enter: enter)),
            sample =>
            {
                string[] paths = ["a", "b"];
                var depths = new Dictionary<string, int>(StringComparer.Ordinal);
                var open = new Stack<(string Path, bool Reentrant)>();
                var expected = new Dictionary<string, int>(StringComparer.Ordinal);

                for (int i = 0; i < sample.PathIndex.Length; i++)
                {
                    string path = paths[sample.PathIndex[i]];

                    if (sample.Enter[i] == 1)
                    {
                        bool wasOpen = expected.TryGetValue(path, out int current) && current > 0;
                        bool reentrant = StoreLockDepths.TryEnter(depths, path);

                        if (reentrant != wasOpen)
                            return false;

                        expected[path] = current + 1;
                        open.Push((path, reentrant));
                    }
                    else if (open.Count > 0)
                    {
                        (string releasedPath, bool reentrant) = open.Pop();
                        StoreLockDepths.Leave(depths, releasedPath, reentrant);
                        expected[releasedPath]--;

                        if (expected[releasedPath] == 0)
                            expected.Remove(releasedPath);
                    }

                    foreach (string candidate in paths)
                    {
                        int wanted = expected.TryGetValue(candidate, out int value) ? value : 0;
                        int actual = StoreLockDepths.Depth(depths, candidate);

                        if (actual != wanted || actual < 0)
                            return false;
                    }
                }

                while (open.Count > 0)
                {
                    (string releasedPath, bool reentrant) = open.Pop();
                    StoreLockDepths.Leave(depths, releasedPath, reentrant);
                }

                return StoreLockDepths.Depth(depths, "a") == 0
                    && StoreLockDepths.Depth(depths, "b") == 0;
            });
}
