using LexiSharp.Core;
using LexiSharp.Indexing;
using LexiSharp.MessagePack;
using SharpFuzz;

string target = args.Length > 0 ? args[0] : "messagepack";

switch (target)
{
    case "messagepack":
        // The persisted index is a file read from disk, and the loader documents exactly two
        // refusals - InvalidOperationException for a payload that is not an index,
        // NotSupportedException for a version this build does not read. Anything else, including a
        // hang or an allocation the file declares, is a finding.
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

        var index = new InMemoryTextIndex();
        index.Index(new[]
        {
            new SearchDocument("1", "the search engine uses bm25 to rank results"),
            new SearchDocument("2", "italian cuisine pasta in rome"),
        });
        MessagePackTextIndexPersistence.Save(index, args[1]);
        return 0;

    default:
        Console.Error.WriteLine($"unknown target '{target}'; expected messagepack or seed-messagepack");
        return 2;
}

return 0;
