using LexiSharp.Core;
using LexiSharp.Indexing;
using Xunit;

namespace LexiSharp.Tests;

public class SegmentedLockTests
{
    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "lexisharp-lock-" + Guid.NewGuid().ToString("N"));

    private static void Cleanup(string directory)
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void ASecondOpenWhileWriterIsActive_IsAReadOnlyView()
    {
        string directory = NewDirectory();

        try
        {
            using var writer = new SegmentedTextIndex(directory);
            writer.Add(new SearchDocument("a", "alpha beta"));

            using var second = new SegmentedTextIndex(directory);

            Assert.False(writer.IsReadOnly);
            Assert.True(second.IsReadOnly);
            Assert.True(second.Contains("a"));
            Assert.Throws<InvalidOperationException>(() => second.Add(new SearchDocument("b", "gamma")));
            Assert.Throws<InvalidOperationException>(() => second.Remove("a"));
            Assert.Throws<InvalidOperationException>(() => second.Clear());
            Assert.Throws<InvalidOperationException>(() => second.Commit());
            Assert.Throws<InvalidOperationException>(() => second.Merge());
        }
        finally
        {
            Cleanup(directory);
        }
    }

    [Fact]
    public void DisposingTheWriterReleasesTheLockForTheNextWriter()
    {
        string directory = NewDirectory();

        try
        {
            var writer = new SegmentedTextIndex(directory, journal: JournalOptions.Disabled);
            writer.Add(new SearchDocument("a", "alpha"));
            writer.Dispose();

            using var next = new SegmentedTextIndex(directory, journal: JournalOptions.Disabled);

            Assert.False(next.IsReadOnly);
            next.Add(new SearchDocument("b", "beta"));
            Assert.Equal(1, next.Count);
        }
        finally
        {
            Cleanup(directory);
        }
    }

    [Fact]
    public void OpenReaderIsReadOnlyAndRefreshSeesNewCommits()
    {
        string directory = NewDirectory();

        try
        {
            using var initial = new SegmentedTextIndex(directory);
            initial.Add(new SearchDocument("a", "alpha"));
            using var first = initial.Commit();

            using var reader = SegmentedTextIndex.OpenReader(directory);

            Assert.True(reader.IsReadOnly);
            Assert.Equal(1, reader.Count);
            Assert.False(reader.Refresh());

            first.Add(new SearchDocument("b", "beta"));
            using var second = first.Commit();

            Assert.True(reader.Refresh());
            Assert.Equal(2, reader.Count);
            Assert.True(reader.Contains("b"));
            Assert.False(reader.Refresh());
        }
        finally
        {
            Cleanup(directory);
        }
    }

    [Fact]
    public void ReaderLeaseKeepsReplacedSegmentsUntilTheReaderIsDisposed()
    {
        string directory = NewDirectory();

        try
        {
            using var initial = new SegmentedTextIndex(directory);
            initial.Add(new SearchDocument("a", "alpha"));
            using var first = initial.Commit();

            var reader = SegmentedTextIndex.OpenReader(directory);
            Assert.Single(Directory.GetFiles(directory, "*.lxs"));

            first.Add(new SearchDocument("b", "beta"));
            using var second = first.Commit();

            Assert.Equal(2, Directory.GetFiles(directory, "*.lxs").Length);

            reader.Dispose();

            using var cleanup = second.Commit();
            Assert.Single(Directory.GetFiles(directory, "*.lxs"));
        }
        finally
        {
            Cleanup(directory);
        }
    }

    [Fact]
    public void OpenReader_WithoutAWriter_StillWorksAndRejectsWrites()
    {
        string directory = NewDirectory();

        try
        {
            using var writer = new SegmentedTextIndex(directory, journal: JournalOptions.Disabled);
            writer.Add(new SearchDocument("a", "alpha"));
            using var committed = writer.Commit();

            using var reader = SegmentedTextIndex.OpenReader(directory, journal: JournalOptions.Disabled);

            Assert.True(reader.IsReadOnly);
            Assert.True(reader.Contains("a"));
            Assert.Throws<InvalidOperationException>(() => reader.Index([]));
        }
        finally
        {
            Cleanup(directory);
        }
    }
}
