using LexiSharp.Onnx;
using Xunit;

namespace LexiSharp.Tests;

public sealed class OnnxInferenceSchedulerTests
{
    /// <summary>
    /// How long a scheduling step may take before the test calls it a hang.
    /// </summary>
    /// <remarks>
    /// This is not a latency budget. The scheduler parks its worker on the channel with
    /// <c>await</c>, so every item it runs is a continuation that needs a ThreadPool thread, and
    /// on a CI runner that pool also carries the rest of this suite. A continuation queued behind
    /// other work can wait seconds for a thread, which is why the previous form failed for load
    /// rather than for behaviour: <c>started.Wait(5s)</c> returned false on #123 and #129, and a
    /// cancellation lost a race against <c>Task.Delay(1s)</c> on main. The timeout here only has
    /// to separate "eventually" from "never"; the ordering assertions below are what pin the
    /// contract.
    /// </remarks>
    private static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(30);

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
