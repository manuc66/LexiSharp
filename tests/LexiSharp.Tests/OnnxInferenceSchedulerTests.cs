using LexiSharp.Onnx;
using Xunit;

namespace LexiSharp.Tests;

public sealed class OnnxInferenceSchedulerTests
{
    /// <summary>
    /// How long a scheduling step may take before the test calls it a hang.
    /// </summary>
    /// <remarks>
    /// This is not a latency budget. The scheduler's worker is a dedicated thread, and
    /// <see cref="WorkRunsOnTheDedicatedWorkerThreadNotTheThreadPool"/> pins that; what can still
    /// be slow is the test's own continuation on a loaded CI runner, where the pool injects
    /// threads at about one per second once it is saturated. The guard only has to separate
    /// "eventually" from "never"; the ordering assertions below are what pin the contract.
    /// </remarks>
    private static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task WorkRunsOnTheDedicatedWorkerThreadNotTheThreadPool()
    {
        // The regression this pins: an async worker loop returns its dedicated thread at the
        // first await, so every item then runs as a ThreadPool continuation and a saturated pool
        // delays inference by seconds - on CI it was thirty. An item buffered before the worker
        // parks would hide that, so the assertion is on the thread, not on the timing.
        using var scheduler = new OnnxInferenceScheduler(1, 1);
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> work = scheduler.EnqueueAsync(
            () =>
            {
                observed.SetResult(Thread.CurrentThread.IsThreadPoolThread);
                return 1;
            },
            CancellationToken.None);

        Assert.False(await observed.Task.WaitAsync(HangTimeout));
        Assert.Equal(1, await work);
    }

    [Fact]
    public async Task CanceledQueuedWork_CompletesBeforeTheBusyWorkerIsReleased()
    {
        var scheduler = new OnnxInferenceScheduler(1, 1);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        int canceledWorkCalls = 0;

        try
        {
            Task<int> first = scheduler.EnqueueAsync(
                () =>
                {
                    started.SetResult(true);
                    release.Wait();
                    return 1;
                },
                CancellationToken.None);

            await started.Task.WaitAsync(HangTimeout);

            using var cancellation = new CancellationTokenSource();
            Task<int> queued = scheduler.EnqueueAsync(
                () =>
                {
                    Interlocked.Increment(ref canceledWorkCalls);
                    return 2;
                },
                cancellation.Token);

            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);

            // The point of the test: the canceled item completed while the worker was still busy,
            // not when it was finally freed to discard it.
            Assert.False(first.IsCompleted);
            Assert.False(release.IsSet);

            release.Set();
            Assert.Equal(1, await first);
        }
        finally
        {
            release.Set();
            scheduler.Dispose();
        }

        Assert.Equal(0, canceledWorkCalls);
    }

    [Fact]
    public async Task CancellationWhileWaitingForQueueCapacity_CompletesPromptly()
    {
        var scheduler = new OnnxInferenceScheduler(1, 1);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);

        try
        {
            Task<int> first = scheduler.EnqueueAsync(
                () =>
                {
                    started.SetResult(true);
                    release.Wait();
                    return 1;
                },
                CancellationToken.None);
            await started.Task.WaitAsync(HangTimeout);

            Task<int> queued = scheduler.EnqueueAsync(() => 2, CancellationToken.None);

            using var cancellation = new CancellationTokenSource();
            Task<int> waiting = scheduler.EnqueueAsync(() => 3, cancellation.Token);
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

            // The third call never got a queue slot because the second one held it; its
            // cancellation must not wait for the worker to drain the queue.
            Assert.False(first.IsCompleted);
            Assert.False(queued.IsCompleted);
            Assert.False(release.IsSet);

            release.Set();
            Assert.Equal(1, await first);
            Assert.Equal(2, await queued);
        }
        finally
        {
            release.Set();
            scheduler.Dispose();
        }
    }
}
