using System.Text;
using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.Linguistics;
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
        Console.Error.WriteLine($"unknown target '{target}'; expected query-parser, segment-reader or seed-segment");
        return 2;
}

return 0;
