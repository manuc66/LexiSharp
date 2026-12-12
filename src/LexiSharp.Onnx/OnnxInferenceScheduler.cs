using System.Threading.Channels;

namespace LexiSharp.Onnx;

/// <summary>
/// Runs inference work on a small set of dedicated workers instead of the caller's thread. The
/// asynchronous encoder methods return immediately; the session call happens on a worker, and a
/// bounded queue provides backpressure when callers outrun the model.
/// </summary>
internal sealed class OnnxInferenceScheduler : IDisposable
{
    private readonly Channel<WorkItem> _channel;
    private readonly SemaphoreSlim _work = new(0);
    private readonly Task[] _workers;

    public OnnxInferenceScheduler(int workerCount, int queueCapacity)
    {
        _channel = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = workerCount == 1,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

        _workers = new Task[workerCount];

        // A blocking read on a LongRunning task, not an async loop: an async loop returns its
        // thread at the first await and every item then runs as a ThreadPool continuation, so a
        // busy pool (the test suite on a CI runner saturated it for over 30 seconds) delays
        // inference by seconds. The dedicated thread the comment promises is the point.
        for (int i = 0; i < workerCount; i++)
            _workers[i] = Task.Factory.StartNew(RunWorker, TaskCreationOptions.LongRunning);
    }

    public async Task<T> EnqueueAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (cancellationToken.IsCancellationRequested)
        {
            completion.TrySetCanceled(cancellationToken);
            return await completion.Task.ConfigureAwait(false);
        }

        var item = new WorkItem(
            () =>
            {
                // Cancellation completes the caller's task immediately, even while this item is
                // still queued behind a busy worker. The worker later discards it without running.
                if (cancellationToken.IsCancellationRequested || completion.Task.IsCompleted)
                {
                    completion.TrySetCanceled(cancellationToken);
                    return;
                }

                try
                {
                    completion.TrySetResult(work());
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    completion.TrySetCanceled(cancellationToken);
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            });

        // The registration belongs to the call, not to the queued item: once cancellation wakes
        // the caller we release it immediately instead of retaining the token until a worker frees up.
        using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));

        try
        {
            await _channel.Writer.WriteAsync(item, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(OnnxTextEncoder));
        }

        // The channel's own wake-up is a task, and a task completes on the ThreadPool: a worker
        // blocking on it would wait for a pool thread to hand it the item, which is the dependency
        // this class exists to avoid. The semaphore wakes the dedicated thread directly.
        _work.Release();

        return await completion.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();

        // Wake the worker so it can observe the completion; without it a worker parked on the
        // semaphore would wait forever and Task.WaitAll would never return.
        _work.Release();
        Task.WaitAll(_workers);
        _work.Dispose();
    }

    private void RunWorker()
    {
        ChannelReader<WorkItem> reader = _channel.Reader;

        // Blocking is deliberate here: this method owns a dedicated thread until the channel
        // completes, and the item it runs is a synchronous model call that would block a pool
        // thread for the same duration anyway. The semaphore, not the channel's task, is what
        // parks and wakes it - see the release in EnqueueAsync.
        while (true)
        {
            _work.Wait();

            while (reader.TryRead(out WorkItem item))
                item.Run();

            if (reader.Completion.IsCompleted)
                return;
        }
    }

    private readonly record struct WorkItem(Action Run);
}
