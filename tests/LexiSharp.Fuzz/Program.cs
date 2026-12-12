using System.Text;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
using LexiSharp.MessagePack;
using SharpFuzz;

// First argument selects the target so one instrumented assembly can serve every corpus.
string target = args.Length > 0 ? args[0] : "query-parser";

switch (target)
{
    case "query-parser":
        // The query language is the text entry point: quotes, prefixes, fuzzy operators, field
        // scopes and operators. It is documented never to reject a query, so any exception here
        // is a finding, not an expected outcome.
        Fuzzer.OutOfProcess.Run(stream =>
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            _ = QueryParser.Parse(reader.ReadToEnd(), Tokenizer.Default);
        });
        break;

    case "segment-reader":
        // Binary format: the reader may only refuse malformed bytes with InvalidDataException.
        // Anything else that escapes is a real defect (index out of range, null reference, a
        // pathological allocation), which is exactly what the out-of-process runner isolates.
        Fuzzer.OutOfProcess.Run(stream =>
        {
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);

            try
            {
                _ = new SegmentReader(buffer.ToArray());
            }
            catch (InvalidDataException)
            {
                // Expected: the input is not a segment this build reads.
            }
        });
        break;

    case "messagepack":
        // The persisted index is the other binary entry point: files come from disk, and the
        // loader documents exactly two refusals - InvalidOperationException for a payload that is
        // not an index, NotSupportedException for a format version this build does not read.
        // Anything else, including a hang or an allocation the file declares, is a finding.
        Fuzzer.OutOfProcess.Run(stream =>
        {
            try
            {
                _ = MessagePackTextIndexPersistence.Load(stream);
            }
            catch (InvalidOperationException)
            {
                // Expected: not a valid index payload.
            }
            catch (NotSupportedException)
            {
                // Expected: a format version this build does not read.
            }
        });
        break;

    case "seed-messagepack":
        if (args.Length < 2)
        {
            Console.Error.WriteLine("seed-messagepack needs an output path");
            return 2;
        }

        var persisted = new InMemoryTextIndex();
        persisted.Index(new[]
        {
            new SearchDocument("1", "the search engine uses bm25 to rank results"),
            new SearchDocument("2", "italian cuisine pasta in rome"),
        });
        MessagePackTextIndexPersistence.Save(persisted, args[1]);
        return 0;

    case "seed-segment":
        // Writes a fresh corpus seed. Run this after a format change: random bytes never get past
        // the header, so afl-fuzz needs at least one segment it can mutate from a valid start.
        if (args.Length < 2)
        {
            Console.Error.WriteLine("seed-segment needs an output path");
            return 2;
        }

        var seedIndex = new InMemoryTextIndex();
        seedIndex.Index(new[]
        {
            new SearchDocument("1", "the search engine uses bm25 to rank results"),
            new SearchDocument("2", "italian cuisine pasta in rome"),
        });
        SegmentFile.Write(seedIndex, args[1]);
        return 0;

    default:
        Console.Error.WriteLine($"unknown target '{target}'; expected query-parser, segment-reader, messagepack, seed-segment or seed-messagepack");
        return 2;
}

return 0;
