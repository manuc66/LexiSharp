namespace LexiSharp.Core;

/// <summary>Knobs for an <see cref="IContextPacker"/>: how much context, measured how.</summary>
/// <remarks>
/// <para>
/// <see cref="Budget"/> is deliberately unitless until <see cref="Measure"/> says what a unit
/// is: with no measure the unit is the UTF-16 character, with a caller's measure it is whatever
/// that measure counts — typically the target model's tokens. LexiSharp ships no model's
/// tokenizer, so the budget's unit is the caller's decision, stated here rather than assumed.
/// </para>
/// <para>
/// The record itself rejects nothing, following the other options records in the library; the
/// consuming packer validates (a negative <see cref="Budget"/> is refused when packing).
/// </para>
/// </remarks>
/// <param name="Budget">
/// Total measure of the included hits' texts. Separators between them are not counted.
/// Must be non-negative when packing; <c>0</c> packs nothing.
/// </param>
/// <param name="Measure">
/// Counts one hit's text in budget units. Null (the default) counts characters
/// (<c>text.Length</c>). A measure that throws propagates its exception; one that returns a
/// negative cost is rejected by the packer.
/// </param>
/// <param name="Separator">Text joining the included hits in the packed context. Default: a blank line.</param>
public sealed record ContextPackOptions(
    int Budget,
    Func<string, int>? Measure = null,
    string Separator = "\n\n");
