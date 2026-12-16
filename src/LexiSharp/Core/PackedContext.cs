namespace LexiSharp.Core;

/// <summary>
/// The result of packing a ranked page under a budget (<see cref="IContextPacker"/>):
/// <see cref="Text"/> is the context to hand a generation model, <see cref="Items"/> says which
/// hits it was packed from, in the order they appear in the text.
/// </summary>
/// <param name="Text">
/// The included hits' texts joined by the pack's separator; empty when nothing fit.
/// </param>
/// <param name="Items">The included hits, best-first, each with its provenance for citations.</param>
/// <param name="TotalCost">
/// Sum of the included texts' measures, in the budget's unit. Separators are not counted, so a
/// pack is within <see cref="Budget"/> by its items alone.
/// </param>
/// <param name="Budget">The budget this pack was measured against, echoed for the caller.</param>
public sealed record PackedContext(
    string Text,
    IReadOnlyList<PackedContextItem> Items,
    int TotalCost,
    int Budget);
