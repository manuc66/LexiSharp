using LexiSharp.Onnx;
using Xunit;

namespace LexiSharp.Tests;

public sealed class OnnxInferenceSchedulerTests
{
    [Fact]
    public async Task CanceledQueuedWork_CompletesBeforeTheBusyWorkerIsReleased()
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

            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));

            using var cancellation = new CancellationTokenSource();
            Task<int> queued = scheduler.EnqueueAsync(
                () =>
                {
                    Interlocked.Increment(ref canceledWorkCalls);
                    return 2;
                },
                cancellation.Token);

            cancellation.Cancel();

            Task winner = await Task.WhenAny(queued, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.Same(queued, winner);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);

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
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));

            Task<int> queued = scheduler.EnqueueAsync(() => 2, CancellationToken.None);

            using var cancellation = new CancellationTokenSource();
            Task<int> waiting = scheduler.EnqueueAsync(() => 3, cancellation.Token);
            cancellation.Cancel();

            Task winner = await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.Same(waiting, winner);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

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
