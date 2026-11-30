using System.Diagnostics.CodeAnalysis;

namespace LexiSharp.Core;

/// <summary>
/// Field naming rules shared by the index and the field-aware scorers.
/// </summary>
public static class TextFields
{
    /// <summary>
    /// Name of the field holding a document's main <see cref="SearchDocument.Text"/>.
    /// </summary>
    /// <remarks>
    /// The empty string is the conventional default-field name in IR toolkits, and it cannot
    /// collide with a named <see cref="SearchDocument.TextFields"/> key: those must be non-empty,
    /// which is what <see cref="IsValidFieldName"/> checks.
    /// </remarks>
    public const string Default = "";

    /// <summary>
    /// Unused positions inserted between two token runs — the body to the first field, one field to
    /// the next — so positions belonging to different fields are never adjacent and a phrase query
    /// cannot span a field boundary.
    /// </summary>
    /// <remarks>
    /// Shared, because every index that records positions has to place fields the same way or the
    /// same document scores differently depending on which index read it. A store that recomputes
    /// positions from a document's stored text reads this constant rather than its own copy.
    /// </remarks>
    public const int PositionGap = 2;

    /// <summary>
    /// Whether a name can be used as a field. <see cref="Default"/> is the reserved default field
    /// and is valid; every other name must be non-empty, and null is never valid.
    /// </summary>
    /// <remarks>
    /// A quoted phrase matches inside a single field and never bridges two of them, so a field
    /// name has to be distinguishable from the default one to keep that guarantee.
    /// </remarks>
    public static bool IsValidFieldName([NotNullWhen(true)] string? field) =>
        field is not null && (field.Length == 0 || field.Trim().Length > 0);

    /// <summary>
    /// Validates a field name, throwing the exception callers of a <c>field</c> argument expect.
    /// </summary>
    /// <param name="field">The name to check.</param>
    /// <param name="parameterName">The parameter to name in the thrown exception.</param>
    /// <returns>The validated name, unchanged — never null when this returns.</returns>
    /// <exception cref="ArgumentException">The name is null or blank.</exception>
    public static string Validate(string? field, string parameterName)
    {
        // IsValidFieldName, not IsNullOrWhiteSpace: the default field IS the empty string, so a
        // blank check would reject the very name the interface hands out.
        if (!IsValidFieldName(field))
        {
            throw new ArgumentException(
                $"Field name must be non-blank. Use {nameof(TextFields)}.{nameof(Default)} for the " +
                "document's main text.",
                parameterName);
        }

        // IsValidFieldName is a NotNullWhen(true) predicate, so the compiler reads the null state
        // of `field` out of the branch above rather than out of a suppression here.
        return field;
    }

    /// <summary>Validates a key from a document's named text-field dictionary.</summary>
    internal static string ValidateNamed(string? field, string parameterName)
    {
        // The empty string is reserved for SearchDocument.Text. Allowing it as a dictionary key
        // makes a named run overwrite the default field's lengths, starts and term frequencies.
        if (field is { Length: 0 })
            throw new ArgumentException("Named text fields must have a non-empty name.", parameterName);

        return Validate(field, parameterName);
    }
}
