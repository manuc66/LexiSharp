using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LexiSharp.Core;
using LexiSharp.Indexing;
using Xunit;

namespace LexiSharp.Tests;

/// <summary>
/// The segment format is written and read by two different pieces of code, and nothing else pins
/// that they agree: the examples around it write a corpus, open it, and check a handful of values.
/// This asks the question for every corpus in the generator's range - documents, terms, term
/// frequencies, document frequencies and the average length must survive the round trip.
/// </summary>
public class SegmentRoundTripPropertiesTests
{
    private static readonly string[] Vocabulary = ["alpha", "beta", "gamma", "delta"];

    private static Gen<string> Text() =>
        from length in Gen.Choose(0, 8)
        select string.Join(
            ' ',
            Enumerable.Range(0, length).Select(_ => Vocabulary[Random.Shared.Next(Vocabulary.Length)]));

    private static readonly Arbitrary<SearchDocument[]> Corpora =
        Arb.From(
            from first in Text()
            from second in Text()
            from third in Text()
            select new[]
            {
                new SearchDocument(
                    "1", first, new Dictionary<string, string> { ["title"] = "engine" }, "tech"),
                new SearchDocument("2", second),
                new SearchDocument("3", third, Category: "food"),
            });

    [Property(MaxTest = 100)]
    public Property Segment_RoundTripsDocumentsTermsAndStatistics() =>
        Prop.ForAll(Corpora, documents =>
        {
            var index = new InMemoryTextIndex();
            index.Index(documents);

            var restored = new SegmentTextIndex(SegmentWriter.Write(index));

            if (restored.Count != index.Count
                || Math.Abs(restored.AverageDocumentLength - index.AverageDocumentLength) > 1e-12)
            {
                return false;
            }

            foreach (var document in index.Documents)
            {
                var after = restored.Documents.Single(candidate => candidate.Id == document.Id);

                if (after.Text != document.Text
                    || after.Category != document.Category
                    || (after.Fields is null) != (document.Fields is null)
                    || (document.Fields is not null && !document.Fields.SequenceEqual(after.Fields!)))
                {
                    return false;
                }

                foreach (string term in Vocabulary)
                {
                    if (restored.TermFrequency(document.Id, term)
                        != index.TermFrequency(document.Id, term))
                    {
                        return false;
                    }
                }
            }

            foreach (string term in Vocabulary)
            {
                if (restored.DocumentFrequency(term) != index.DocumentFrequency(term))
                {
                    return false;
                }
            }

            return true;
        });
}
