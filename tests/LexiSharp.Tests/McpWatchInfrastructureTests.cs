using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Cli;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Tests for the cross-process lock and the directory watch wiring that FsCheck's pure
/// properties cannot reach and that Stryker showed were under-covered.
/// </summary>
[Collection("segment-cli")]
public sealed class McpWatchInfrastructureTests
{
    [Fact]
    public void StoreLockIsReentrantOnOneThreadAndExclusiveAcrossThreads()
    {
        using var store = TempDirectory.Create("lexisharp-lock");
        string path = Path.Combine(store.Path, "nested", "store");
        using var acquired = new ManualResetEventSlim(false);
        using var secondAcquired = new ManualResetEventSlim(false);
        Thread contender;

        StoreLock outer = StoreLock.Acquire(path);

        try
        {
            using (StoreLock.Acquire(path))
            {
                Assert.True(File.Exists(Path.Combine(path, "watch.lock")));
            }

            contender = new Thread(() =>
            {
                using (StoreLock.Acquire(path))
                    acquired.Set();
            });
            contender.Start();

            Thread.Sleep(150);
            Assert.False(acquired.IsSet, "a second thread acquired the lock while it was held");
        }
        finally
        {
            outer.Dispose();
        }

        Assert.True(acquired.Wait(TimeSpan.FromSeconds(3)));
        contender.Join(TimeSpan.FromSeconds(3));

        // A fresh acquisition after nested release must not inherit a stale re-entrancy depth.
        using (StoreLock.Acquire(path))
        {
            var second = new Thread(() =>
            {
                using (StoreLock.Acquire(path))
                    secondAcquired.Set();
            });
            second.Start();

            Thread.Sleep(150);
            Assert.False(secondAcquired.IsSet, "a stale re-entrancy depth leaked across acquisitions");
        }

        Assert.True(secondAcquired.Wait(TimeSpan.FromSeconds(3)));
    }

    private sealed class FakeStoreWatcher : IStoreWatcher
    {
        public event FileSystemEventHandler? Changed;
        public event FileSystemEventHandler? Created;
        public event FileSystemEventHandler? Deleted;
        public event RenamedEventHandler? Renamed;
        public event ErrorEventHandler? Error;

        public bool EnableRaisingEvents { get; set; }
        public bool Disposed { get; private set; }

        public int SubscriberCount =>
            (Changed?.GetInvocationList().Length ?? 0)
            + (Created?.GetInvocationList().Length ?? 0)
            + (Deleted?.GetInvocationList().Length ?? 0)
            + (Renamed?.GetInvocationList().Length ?? 0)
            + (Error?.GetInvocationList().Length ?? 0);

        public void RaiseChanged(string path, string watchPath) =>
            Changed?.Invoke(this, new FileSystemEventArgs(WatcherChangeTypes.Changed, watchPath, path));

        public void RaiseError(Exception exception) =>
            Error?.Invoke(this, new ErrorEventArgs(exception));

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void WatchSetup_ConfiguresDirectoryAndStoreOSBoundary()
    {
        WatchSetup directory = WatchSetup.ForDirectory("/corpus");
        Assert.Equal("/corpus", directory.WatchPath);
        Assert.Equal("*", directory.Filter);
        Assert.True(directory.IncludeSubdirectories);
        Assert.Equal(64 * 1024, directory.BufferSize);
        Assert.True(directory.Filters.HasFlag(NotifyFilters.FileName));
        Assert.True(directory.Filters.HasFlag(NotifyFilters.DirectoryName));
        Assert.True(directory.Filters.HasFlag(NotifyFilters.LastWrite));
        Assert.True(directory.Filters.HasFlag(NotifyFilters.Size));

        WatchSetup store = WatchSetup.ForStore("/store/store.json");
        Assert.Equal("/store", store.WatchPath);
        Assert.Equal("store.json", store.Filter);
        Assert.False(store.IncludeSubdirectories);
        Assert.True(store.Filters.HasFlag(NotifyFilters.FileName));
        Assert.True(store.Filters.HasFlag(NotifyFilters.LastWrite));
        Assert.True(store.Filters.HasFlag(NotifyFilters.Size));
        Assert.False(store.Filters.HasFlag(NotifyFilters.DirectoryName));
    }

    [Property(MaxTest = 100)]
    public Property WatchFilters_IgnoresOnlyTheStoreDirectory() =>
        Prop.ForAll(
            Arb.From(
                from prefix in Gen.Elements("", "sub", "docs")
                from leaf in Gen.Elements("a.md", "store.json", "files.json")
                from hidden in Gen.Choose(0, 1)
                select (Prefix: prefix, Leaf: leaf, Hidden: hidden == 1)),
            sample =>
            {
                string watchPath = "/corpus";
                string ignored = ".lexisharp";
                string path = sample.Hidden
                    ? Path.Combine(watchPath, ignored, sample.Prefix, sample.Leaf)
                    : Path.Combine(watchPath, sample.Prefix, sample.Leaf);

                Assert.Equal(sample.Hidden, WatchFilters.ShouldIgnore(watchPath, ignored, path));
                Assert.False(WatchFilters.ShouldIgnore(watchPath, null, path));
                return true;
            });

    [Fact]
    public void StoreWatcherErrorForcesRescanAndDisposeClosesTheWatcher()
    {
        using var corpus = TempDirectory.Create("lexisharp-fake-watch");
        string store = Path.Combine(corpus.Path, ".lexisharp");
        Directory.CreateDirectory(store);
        var fake = new FakeStoreWatcher();
        int calls = 0;
        int Sync() => Interlocked.Increment(ref calls);
        var previousError = Console.Error;
        var errorLog = new StringWriter();
        Console.SetError(errorLog);

        try
        {
            using (McpCorpusReloader.ForTest(corpus.Path, store, ".lexisharp", Sync, _ => fake))
            {
                Assert.True(fake.EnableRaisingEvents);
                Assert.True(fake.SubscriberCount >= 5, "all watcher events must be subscribed");

                fake.RaiseChanged(Path.Combine(".lexisharp", "store.json"), corpus.Path);
                Thread.Sleep(500);
                Assert.Equal(0, Volatile.Read(ref calls));

                fake.RaiseError(new IOException("buffer overflow"));
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                while (Volatile.Read(ref calls) == 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(50);
                Assert.True(Volatile.Read(ref calls) > 0, "a watcher error must force a rescan; stderr: " + errorLog);
            }

            Assert.True(fake.Disposed);
        }
        finally
        {
            Console.SetError(previousError);
        }
    }

    [Fact]
    public async Task DirectoryWatchIgnoresTheStoreDirectoryAndStopsOnDispose()
    {
        using var corpus = TempDirectory.Create("lexisharp-watch-corpus");
        string store = Path.Combine(corpus.Path, ".lexisharp");
        Directory.CreateDirectory(store);
        File.WriteAllText(Path.Combine(corpus.Path, "initial.md"), "# Initial\n\n note AlphaRareToken\n");

        int calls = 0;
        int callsAfterDispose = 0;
        TextWriter previousOut = Console.Out;
        TextWriter previousError = Console.Error;
        var sink = new StringWriter();

        try
        {
            Console.SetOut(sink);
            Console.SetError(sink);

            using (McpCorpusReloader.ForTest(corpus.Path, store, ".lexisharp", () => ++calls))
            {
                await Task.Delay(200);
                File.WriteAllText(Path.Combine(store, "store.json"), "{\"LastVersion\":1}");
                await Task.Delay(600);
                Assert.Equal(0, calls);

                File.WriteAllText(Path.Combine(corpus.Path, "added.md"), "# Added\n\n note BetaRareToken\n");

                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);

                while (calls == 0 && DateTime.UtcNow < deadline)
                    await Task.Delay(50);

                Assert.True(calls > 0, "a corpus file change did not trigger the watch callback");
                callsAfterDispose = calls;
            }

            await Task.Delay(600);
            Assert.Equal(callsAfterDispose, calls);
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }
}
