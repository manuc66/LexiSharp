using System.Globalization;
using LexiSharp.Core;

namespace LexiSharp.Compression;

/// <summary>
/// The reference <see cref="IContextPacker"/>: walks the ranked hits best-first and keeps each
/// one whole while the budget lasts — the cross-hit counterpart of
/// <see cref="QueryWindowCompressor"/>, which shrinks one hit's text at a time and has no
/// notion of a page-wide budget. Stateless and safe for concurrent use.
/// </summary>
/// <remarks>
/// <para>
/// Greedy by rank, whole chunks only. A hit whose measured cost exceeds the remaining budget is
/// skipped and the scan continues, so a smaller later hit can still fill the budget; no hit is
/// ever truncated, because a partial chunk's span would cite text that is not in the context.
/// A caller who wants partial evidence compresses first (<see cref="IContextCompressor"/> per
/// hit) and packs what remains. Separators between included hits are not charged to the budget;
/// <see cref="PackedContext.TotalCost"/> is the sum of the included texts' costs alone.
/// </para>
/// <para>
/// Duplicates never spend budget twice: a repeated document id or a repeated text (exact,
/// ordinal) keeps only its first, best-ranked occurrence. Hits that carry no evidence are
/// skipped — a score of exactly <c>0</c> or non-finite (the library's "not a match"
/// convention), or blank text. What the packer deliberately does not own: re-ranking (the input
/// order stands; diversify before packing, e.g. with MMR), merging overlapping chunks from one
/// source (the packer sees chunk texts, not the source they were cut from — chunkers that
/// overlap own that join), and the budget's unit (see <see cref="ContextPackOptions.Measure"/>).
/// </para>
/// </remarks>
public sealed class ContextPacker : IContextPacker
{
    /// <inheritdoc />
    public string Name => "context-packer";

    /// <inheritdoc />
    public PackedContext Pack(IReadOnlyList<SearchResult> rankedHits, ContextPackOptions options)
    {
        ArgumentNullException.ThrowIfNull(rankedHits);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Separator);

        if (options.Budget < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.Budget, "Budget must be non-negative.");

        Func<string, int> measure = options.Measure ?? (static text => text.Length);

        var items = new List<PackedContextItem>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenTexts = new HashSet<string>(StringComparer.Ordinal);
        int totalCost = 0;

        foreach (SearchResult hit in rankedHits)
        {
            if (!double.IsFinite(hit.Score) || hit.Score == 0)
                continue;

            string text = hit.Document.Text;

            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (!seenIds.Add(hit.DocumentId) || !seenTexts.Add(text))
                continue;

            int cost = measure(text);

            if (cost < 0)
                throw new InvalidOperationException(
                    $"The cost measure returned a negative cost ({cost}) for document '{hit.DocumentId}'.");

            if (cost > options.Budget - totalCost)
                continue;

            totalCost += cost;

            (string sourceId, int? start, int? length) = Provenance(hit);
            items.Add(new PackedContextItem(hit.DocumentId, hit.Score, text, sourceId, start, length));
        }

        string joined = items.Count == 0
            ? string.Empty
            : string.Join(options.Separator, items.Select(item => item.Text));

        return new PackedContext(joined, items, totalCost, options.Budget);
    }

    /// <summary>
    /// Reads a hit's citation provenance from the chunk fields the chunking helper stamps.
    /// Absent or malformed stamps yield the hit itself as its source and no span — provenance
    /// is metadata and must never fail a pack.
    /// </summary>
    private static (string SourceDocumentId, int? Start, int? Length) Provenance(SearchResult hit)
    {
        var fields = hit.Document.Fields;
        string sourceId = hit.DocumentId;

        if (fields is not null
            && fields.TryGetValue(TextChunk.SourceField, out string? source)
            && !string.IsNullOrWhiteSpace(source))
        {
            sourceId = source;
        }

        int? start = null;
        int? length = null;

        if (fields is not null
            && fields.TryGetValue(TextChunk.ChunkStartField, out string? startText)
            && int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedStart)
            && parsedStart >= 0
            && fields.TryGetValue(TextChunk.ChunkLengthField, out string? lengthText)
            && int.TryParse(lengthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLength)
            && parsedLength >= 0)
        {
            start = parsedStart;
            length = parsedLength;
        }

        return (sourceId, start, length);
    }
}
