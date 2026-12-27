using LexiSharp.Core;
using LexiSharp.Indexing;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// Mutate a journal record's payload while keeping its framing and CRC valid: the decoder must
/// either decode a valid record or refuse it with InvalidDataException, never leak a raw stream or
/// reader exception.
/// </summary>
public sealed class JournalPayloadMutationFuzzTests
{
    [Fact]
    public void CorruptButChecksummedJournalPayload_IsRefusedAsInvalidData()
    {
        var rng = new Random(20261227);
        using var temp = TempDirectory.Create();
        string templateDirectory = Path.Combine(temp.Path, "template");
        Directory.CreateDirectory(templateDirectory);

        using (var journal = SegmentJournal.Open(
                   templateDirectory,
                   new JournalOptions { Flush = JournalFlushPolicy.OnCommit }))
        {
            journal.Append(
                JournalOperation.Add,
                new SearchDocument(
                    "doc",
                    "alpha beta",
                    new Dictionary<string, string> { ["k"] = "v" },
                    Category: "c",
                    TextFields: new Dictionary<string, string> { ["title"] = "t" }));
            journal.Append(JournalOperation.Remove, documentId: "doc");
        }

        byte[] template = File.ReadAllBytes(Path.Combine(templateDirectory, SegmentJournal.FileName));

        for (int iteration = 0; iteration < 500; iteration++)
        {
            byte[] bytes = (byte[])template.Clone();
            int at = rng.Next(bytes.Length);
            bytes[at] ^= (byte)rng.Next(1, 256);

            // Repair the record's frame so the only remaining corruption is its decoded content.
            int offset = 0;
            while (offset + 8 <= bytes.Length)
            {
                int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
                if (length < 1 || offset + 8 + length + 4 > bytes.Length)
                    break;

                uint checksum = SegmentJournal.Crc32(bytes.AsSpan(offset + 8, length));
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(
                    bytes.AsSpan(offset + 8 + length), checksum);
                offset += 8 + length + 4;
            }

            string directory = Path.Combine(temp.Path, $"case-{iteration}");
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, SegmentJournal.FileName), bytes);

            try
            {
                using var journal = SegmentJournal.Open(directory, new JournalOptions { Flush = JournalFlushPolicy.OnCommit });
                _ = journal.ReadFrom(0).ToList();
            }
            catch (InvalidDataException)
            {
                // Expected refusal of a malformed record.
            }
            catch (Exception exception)
            {
                Assert.Fail($"iteration={iteration} offset={at} bytes={bytes.Length}: threw {exception}");
            }
        }
    }
}
