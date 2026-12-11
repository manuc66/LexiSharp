using MessagePack;

namespace LexiSharp.MessagePack;

/// <summary>Wire format of a persisted index (versioned).</summary>
[MessagePackObject(AllowPrivate = true)]
internal sealed partial record StoredIndex(
    [property: Key(0)] int Version,
    [property: Key(1)] StoredTokenizer Tokenizer,
    [property: Key(2)] List<StoredDocument> Documents);

/// <summary>Wire format of the tokenizer configuration used to build an index.</summary>
[MessagePackObject(AllowPrivate = true)]
internal sealed partial record StoredTokenizer(
    [property: Key(0)] string TypeName,
    [property: Key(1)] bool RemoveStopWords,
    [property: Key(2)] int NGramMin,
    [property: Key(3)] int NGramMax,
    [property: Key(4)] bool KeepSingleCharTerms,
    [property: Key(5)] List<string>? CustomStopWords,
    [property: Key(6)] bool HasStemmer);

/// <summary>Wire format of a single document.</summary>
/// <remarks>
/// <c>TextFields</c> was added at format version 2. A version 1 payload simply has no such key,
/// which MessagePack decodes as a null map, so old files still load — they just carry no text
/// fields, which is exactly what they did not have.
/// </remarks>
[MessagePackObject(AllowPrivate = true)]
internal sealed partial record StoredDocument(
    [property: Key(0)] string Id,
    [property: Key(1)] string Text,
    [property: Key(2)] Dictionary<string, string>? Fields,
    [property: Key(3)] string? Category,
    [property: Key(4)] Dictionary<string, string>? TextFields);

/// <summary>Wire format of a persisted sparse engine (versioned).</summary>
[MessagePackObject(AllowPrivate = true)]
internal sealed partial record StoredSparseIndex(
    [property: Key(0)] int Version,
    [property: Key(1)] List<StoredSparseEntry> Entries);

/// <summary>Wire format of a single sparse document: the document plus its learned weights.</summary>
[MessagePackObject(AllowPrivate = true)]
internal sealed partial record StoredSparseEntry(
    [property: Key(0)] StoredDocument Document,
    [property: Key(1)] Dictionary<string, float> Weights);

internal static class StoredIndexValidation
{
    public static void Validate(StoredIndex? stored)
    {
        if (stored is null
            || stored.Tokenizer is null
            || stored.Tokenizer.TypeName is null
            || stored.Documents is null
            || stored.Documents.Any(document => !IsValidDocument(document)))
        {
            throw new InvalidOperationException("The stream does not contain a valid LexiSharp index.");
        }
    }

    public static void Validate(StoredSparseIndex? stored)
    {
        if (stored is null
            || stored.Entries is null
            || stored.Entries.Any(entry => entry is null || !IsValidDocument(entry.Document) || entry.Weights is null))
        {
            throw new InvalidOperationException("The stream does not contain a valid LexiSharp sparse index.");
        }
    }

    private static bool IsValidDocument(StoredDocument? document) =>
        document is not null && document.Id is not null && document.Text is not null;
}
