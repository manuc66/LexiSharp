namespace LexiSharp.AspNetCore;

using Microsoft.AspNetCore.Mvc;

/// <summary>
/// Query-string parameters of a <see cref="LexiSharpContextEndpoint"/> request, bound by
/// ASP.NET Core model binding.
/// </summary>
public sealed record LexiSharpContextParameters
{
    /// <summary>The raw search query. Maps to the <c>q</c> query-string parameter.</summary>
    [FromQuery(Name = "q")]
    public string Query { get; init; } = string.Empty;

    /// <summary>
    /// Maximum size of the packed context in characters. Defaults to
    /// <see cref="LexiSharpContextEndpoint.DefaultBudget"/> and is at most
    /// <see cref="LexiSharpContextEndpoint.MaxBudget"/>.
    /// </summary>
    public int Budget { get; init; } = LexiSharpContextEndpoint.DefaultBudget;

    /// <summary>
    /// Maximum number of ranked candidate passages considered for the pack. Defaults to
    /// <see cref="LexiSharpContextEndpoint.DefaultTopK"/> and is at most
    /// <see cref="LexiSharpContextEndpoint.MaxTopK"/>.
    /// </summary>
    public int TopK { get; init; } = LexiSharpContextEndpoint.DefaultTopK;
}
