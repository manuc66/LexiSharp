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
    /// <see cref="WorkRunsOnTheDedicatedWorkerThreadNotTheThreadPool"/> pins that; what can still be
    /// slow is a ThreadPool continuation on a loaded CI runner, where the pool injects threads at
    /// about one per second once it is saturated. These tests therefore never await: every wait is
    /// a blocking handle on the test's own thread, so a starved pool cannot turn a correct run into
    /// a timeout. The guard only has to separate "eventually" from "never".
    /// </remarks>
    private static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Waits for a task without needing a ThreadPool thread to resume the test.</summary>
    private static void AwaitCompletion(Task task, string because) =>
        Assert.True(((IAsyncResult)task).AsyncWaitHandle.WaitOne(HangTimeout), because);

    [Fact]
    public void WorkRunsOnTheDedicatedWorkerThreadNotTheThreadPool()
    {
        // The regression this pins: an async worker loop returns its dedicated thread at the
        // first await, so every item then runs as a ThreadPool continuation and a saturated pool
        // delays inference by seconds - on CI it was thirty. An item buffered before the worker
        // parks would hide that, so the assertion is on the thread, not on the timing.
        using var scheduler = new OnnxInferenceScheduler(1, 1);
        using var started = new ManualResetEventSlim(false);
        bool ranOnThePool = true;

        _ = scheduler.EnqueueAsync(
            () =>
            {
                ranOnThePool = Thread.CurrentThread.IsThreadPoolThread;
                started.Set();
                return 1;
            },
            CancellationToken.None);

        Assert.True(started.Wait(HangTimeout), "the item never ran");
        Assert.False(ranOnThePool);
    }

    [Fact]
    public void CanceledQueuedWork_CompletesBeforeTheBusyWorkerIsReleased()
    {
        var scheduler = new OnnxInferenceScheduler(1, 1);
        using var started = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        int canceledWorkCalls = 0;

        try
        {
            Task<int> first = scheduler.EnqueueAsync(
                () =>
                {
                    started.Set();
                    release.Wait();
                    return 1;
                },
                CancellationToken.None);

            Assert.True(started.Wait(HangTimeout), "the busy worker never started");

            using var cancellation = new CancellationTokenSource();
            Task<int> queued = scheduler.EnqueueAsync(
                () =>
                {
                    Interlocked.Increment(ref canceledWorkCalls);
                    return 2;
                },
                cancellation.Token);

            cancellation.Cancel();

            AwaitCompletion(queued, "the canceled item did not complete");
            Assert.True(queued.IsCanceled);

            // The point of the test: the canceled item completed while the worker was still busy,
            // not when it was finally freed to discard it.
            Assert.False(first.IsCompleted);
            Assert.False(release.IsSet);

            release.Set();
            AwaitCompletion(first, "the busy worker never completed");
        }
        finally
        {
            release.Set();
            scheduler.Dispose();
        }

        Assert.Equal(0, canceledWorkCalls);
    }

    [Fact]
    public void CancellationWhileWaitingForQueueCapacity_CompletesPromptly()
    {
        var scheduler = new OnnxInferenceScheduler(1, 1);
        using var started = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        try
        {
            Task<int> first = scheduler.EnqueueAsync(
                () =>
                {
                    started.Set();
                    release.Wait();
                    return 1;
                },
                CancellationToken.None);
            Assert.True(started.Wait(HangTimeout), "the busy worker never started");

            Task<int> queued = scheduler.EnqueueAsync(() => 2, CancellationToken.None);

            using var cancellation = new CancellationTokenSource();
            Task<int> waiting = scheduler.EnqueueAsync(() => 3, cancellation.Token);
            cancellation.Cancel();

            AwaitCompletion(waiting, "the waiting item did not complete");
            Assert.True(waiting.IsCanceled);

            // The third call never got a queue slot because the second one held it; its
            // cancellation must not wait for the worker to drain the queue.
            Assert.False(first.IsCompleted);
            Assert.False(queued.IsCompleted);
            Assert.False(release.IsSet);

            release.Set();
            AwaitCompletion(first, "the busy worker never completed");
            AwaitCompletion(queued, "the queued item never completed");
        }
        finally
        {
            release.Set();
            scheduler.Dispose();
        }
    }
}
