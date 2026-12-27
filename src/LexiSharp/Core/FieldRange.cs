namespace LexiSharp.Core;

/// <summary>
/// A range constraint over a structured document field, produced by the query syntax
/// (<c>year:[2020 TO 2024]</c>, <c>year:&gt;=2020</c>).
/// </summary>
/// <param name="Field">The field name the constraint applies to.</param>
/// <param name="Lower">Inclusive or exclusive lower bound, or <c>null</c> when open.</param>
/// <param name="Upper">Inclusive or exclusive upper bound, or <c>null</c> when open.</param>
/// <param name="IncludeLower">Whether a value equal to <paramref name="Lower"/> is in range.</param>
/// <param name="IncludeUpper">Whether a value equal to <paramref name="Upper"/> is in range.</param>
public sealed record FieldRange(
    string Field,
    string? Lower,
    string? Upper,
    bool IncludeLower = true,
    bool IncludeUpper = true)
{
    /// <summary>
    /// The <c>+</c>/<c>-</c> operator that qualified the range; <see cref="QueryTermOperator.None"/>
    /// is the normal positive gate.
    /// </summary>
    public QueryTermOperator Operator { get; init; } = QueryTermOperator.None;

    /// <summary>
    /// Whether <paramref name="document"/> carries the field and its value falls inside the range.
    /// </summary>
    /// <remarks>
    /// Bounds compare numerically when both the document value and the bound parse as numbers
    /// (invariant culture), and ordinally otherwise — the same rule as <see cref="MetadataFilter"/>.
    /// A document without the field never matches.
    /// </remarks>
    public bool Matches(SearchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (document.Fields is null || !document.Fields.TryGetValue(Field, out string? value))
            return false;

        if (Lower is { } lower)
        {
            int comparison = MetadataFilter.CompareValues(value, lower);

            if (IncludeLower ? comparison < 0 : comparison <= 0)
                return false;
        }

        if (Upper is { } upper)
        {
            int comparison = MetadataFilter.CompareValues(value, upper);

            if (IncludeUpper ? comparison > 0 : comparison >= 0)
                return false;
        }

        return true;
    }
}
