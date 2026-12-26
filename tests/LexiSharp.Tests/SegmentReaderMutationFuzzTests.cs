using LexiSharp.Core;
using LexiSharp.Indexing;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Deterministic mutation fuzz of the binary segment reader: malformed bytes may only be refused
/// with <see cref="InvalidDataException"/>; any other exception is a reader defect.
/// </summary>
public sealed class SegmentReaderMutationFuzzTests
{
    [Fact]
    public void CorruptPostingsRegion_IsRefusedWithInvalidData()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("doc", "alpha beta"));
        byte[] bytes = SegmentWriter.Write(index);
        string term = new SegmentReader(bytes).Terms.First();

        long termTable = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(32));
        int entry = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan((int)termTable));
        int termLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(entry));
        int postingsOffsetAt = entry + (2 * sizeof(int)) + termLength;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(postingsOffsetAt), int.MaxValue);

        var reader = new SegmentReader(bytes);
        Assert.Throws<InvalidDataException>(() => reader.TryFindTerm(term.AsSpan(), out _, out _));
    }

    [Fact]
    public void CorruptDictionaryCount_IsRefusedWithInvalidData()
    {
        var index = new InMemoryTextIndex();
        index.Add(new SearchDocument("doc", "alpha beta", new Dictionary<string, string> { ["k"] = "v" }));
        byte[] bytes = SegmentWriter.Write(index);

        long documentsTable = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16));
        int entry = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan((int)documentsTable));
        int at = entry;
        at += sizeof(int) + System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at));
        at += sizeof(int) + System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), int.MaxValue);

        var reader = new SegmentReader(bytes);
        Assert.Throws<InvalidDataException>(() => reader.Document(0));
    }

    [Fact]
    public void SegmentReader_OnlyRefusesCorruptBytesWithInvalidData()
    {
        var index = new InMemoryTextIndex();
        for (int i = 0; i < 30; i++)
        {
            index.Add(new SearchDocument(
                $"doc-{i}",
                $"common alpha beta gamma delta epsilon zeta token{i % 7} café 😀",
                new Dictionary<string, string> { ["category"] = i % 2 == 0 ? "a" : "b" },
                TextFields: new Dictionary<string, string> { ["title"] = $"title {i % 5}" }));
        }

        byte[] original = SegmentWriter.Write(index);
        var rng = new Random(1337);

        for (int iteration = 0; iteration < 3000; iteration++)
        {
            byte[] bytes = (byte[])original.Clone();
            int mode = rng.Next(4);

            switch (mode)
            {
                case 0:
                {
                    int flips = rng.Next(1, 8);
                    for (int f = 0; f < flips; f++)
                        bytes[rng.Next(bytes.Length)] ^= (byte)rng.Next(1, 256);
                    break;
                }
                case 1:
                {
                    int length = rng.Next(0, bytes.Length);
                    Array.Resize(ref bytes, length);
                    break;
                }
                case 2:
                {
                    int start = rng.Next(bytes.Length);
                    int length = Math.Min(bytes.Length - start, rng.Next(1, 16));
                    bytes.AsSpan(start, length).Clear();
                    break;
                }
                case 3:
                {
                    int at = rng.Next(bytes.Length);
                    bytes[at] = (byte)rng.Next(256);
                    if (rng.NextDouble() < 0.5)
                    {
                        int length = rng.Next(0, Math.Min(32, bytes.Length));
                        Array.Resize(ref bytes, length);
                    }
                    break;
                }
            }

            try
            {
                var reader = new SegmentReader(bytes);

                _ = reader.Version;
                _ = reader.DocumentCount;
                _ = reader.TermCount;
                _ = reader.JournalSequence;

                int documentProbe = Math.Min(reader.DocumentCount, 4);
                for (int d = 0; d < documentProbe; d++)
                {
                    _ = reader.DocumentLength(d);
                    _ = reader.DocumentId(d);
                    _ = reader.Document(d);
                }

                foreach (string term in new[] { "common", "alpha", "absent", "token3" })
                {
                    if (reader.TryFindTerm(term.AsSpan(), out _, out var postings))
                    {
                        int entries = 0;
                        while (postings.MoveNext() && entries++ < 1000)
                        {
                            while (postings.TryReadEntry(out _, out _) && entries++ < 1000)
                            {
                            }
                        }
                    }
                }

                foreach (string term in reader.Terms.Take(50))
                    _ = term;

                if (reader.DocumentCount > 0)
                    _ = reader.Document(0);
            }
            catch (InvalidDataException)
            {
                // Expected: corrupt bytes are refused with the documented exception.
            }
            catch (Exception exception)
            {
                Assert.Fail(
                    $"iteration={iteration} mode={mode} bytes={bytes.Length}: reader threw {exception}");
            }
        }
    }
}
