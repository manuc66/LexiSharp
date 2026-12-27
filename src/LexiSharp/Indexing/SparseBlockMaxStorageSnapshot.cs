using LexiSharp.Core;

namespace LexiSharp.Indexing;

/// <summary>In-memory snapshot of a built block-max layout, enough to restore without clustering.</summary>
internal sealed class SparseBlockMaxStorageSnapshot
{
    public required SearchDocument[] Documents { get; init; }
    public required string[] TermNames { get; init; }
    public required int[] Order { get; init; }
    public required SparseBlockMaxOptions Options { get; init; }
    public required double QuantizationMaxWeight { get; init; }
    public required int BlockCount { get; init; }
    public required int[] PostingOffsets { get; init; }
    public required int[] PostingPositions { get; init; }
    public required float[]? PostingFloatWeights { get; init; }
    public required byte[]? PostingByteWeights { get; init; }
    public required int[] BlockOffsets { get; init; }
    public required int[] BlockIds { get; init; }
    public required int[] BlockPostingStarts { get; init; }
    public required float[]? FloatMaxima { get; init; }
    public required byte[]? ByteMaxima { get; init; }
}
