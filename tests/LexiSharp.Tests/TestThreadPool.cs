using System.Runtime.CompilerServices;

namespace LexiSharp.Tests;

/// <summary>
/// Raises the ThreadPool minimum for the test process.
/// </summary>
/// <remarks>
/// The suite runs thousands of tests in parallel collections, and several of them block a thread on
/// an event (the concurrency stress test, the cached-reranker rendezvous). Once the pool is
/// saturated it injects threads at about one per second, so an async continuation can wait tens of
/// seconds - which surfaced as 30-second timeouts in the scheduler tests, on tests that were only
/// waiting for a task the library had already completed.
/// <para>
/// This changes nothing for the library: the scheduler no longer needs a pool thread to wake its
/// worker, and no shipped code reads this setting. It is the test host that needs enough threads to
/// resume its own continuations, and a minimum is the cheapest way to say so.
/// </para>
/// </remarks>
internal static class TestThreadPool
{
    [ModuleInitializer]
    internal static void RaiseMinimumThreads() => ThreadPool.SetMinThreads(64, 64);
}
