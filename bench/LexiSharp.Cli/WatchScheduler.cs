namespace LexiSharp.Cli;

internal enum WatchDecision
{
    Wait,
    Coalesce,
    Sync,
}

/// <summary>Pure state of the watch loop's debounce, fallback and hash-verification schedule.</summary>
internal sealed record WatchScheduleState(
    bool Dirty,
    bool ManifestChanged,
    DateTime NextFallback,
    DateTime NextHashVerification,
    DateTime? CoalesceDeadline);

internal sealed record WatchTick(
    WatchDecision Decision,
    TimeSpan Delay,
    bool VerifyHashes,
    WatchScheduleState NextState);

/// <summary>
/// Pure decision function for the watch loop: a fixed debounce deadline coalesces bursts without
/// ever being extended by continued writes, so continuous changes cannot starve a sync. The
/// periodic fallback scan and content-hash verification are scheduled here too, with no clock,
/// filesystem or threads: all inputs are explicit.
/// </summary>
internal static class WatchScheduler
{
    internal static WatchTick Tick(
        WatchScheduleState state,
        DateTime now,
        bool isStore,
        TimeSpan pollInterval,
        TimeSpan debounce,
        TimeSpan fallbackInterval,
        TimeSpan hashVerificationInterval)
    {
        bool fallbackDue = !isStore && now >= state.NextFallback;
        bool pendingDebounce = state.CoalesceDeadline is not null;
        bool triggered = pendingDebounce
            || state.Dirty
            || (isStore && state.ManifestChanged)
            || fallbackDue;

        if (!triggered)
            return new WatchTick(WatchDecision.Wait, pollInterval, false, state with { ManifestChanged = false });

        DateTime deadline = state.CoalesceDeadline ?? now + debounce;
        bool ready = now >= deadline;
        TimeSpan delay = ready
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(Math.Min(debounce.TotalMilliseconds, (deadline - now).TotalMilliseconds));

        bool verifyHashes = ready && fallbackDue && now >= state.NextHashVerification;

        // A trigger stays pending until the deadline is reached: clearing it on Coalesce would
        // silently drop the sync and leave the server stale.
        var nextState = state with
        {
            Dirty = ready ? false : state.Dirty,
            ManifestChanged = ready ? false : state.ManifestChanged,
            CoalesceDeadline = ready ? null : deadline,
            NextFallback = ready && fallbackDue ? now + fallbackInterval : state.NextFallback,
            NextHashVerification = verifyHashes
                ? now + hashVerificationInterval
                : state.NextHashVerification,
        };

        return new WatchTick(
            ready ? WatchDecision.Sync : WatchDecision.Coalesce,
            delay,
            verifyHashes,
            nextState);
    }
}
