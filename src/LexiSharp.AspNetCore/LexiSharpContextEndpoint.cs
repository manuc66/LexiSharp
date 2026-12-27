using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using LexiSharp;
using LexiSharp.Compression;
using LexiSharp.Core;
using Microsoft.AspNetCore.Http;

namespace LexiSharp.AspNetCore;

/// <summary>One cited source of a <see cref="LexiSharpContextResponse"/>.</summary>
/// <param name="Cite">The citation number used in the packed context (<c>[1]</c>, <c>[2]</c>, ...).</param>
/// <param name="DocumentId">Identifier of the ranked passage (the chunk id, for chunk documents).</param>
/// <param name="SourceDocumentId">Identifier of the document the passage was cut from, or its own id.</param>
/// <param name="Score">Relevance score produced by the underlying scorer. Higher is better.</param>
public sealed record LexiSharpContextSource(
    int Cite,
    string DocumentId,
    string SourceDocumentId,
    double Score)
{
    /// <summary>
    /// Zero-based UTF-16 index of the passage in its source document, when the passage carries
    /// chunk provenance; omitted from the JSON when unknown.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Start { get; init; }

    /// <summary>
    /// Number of source characters the passage covers, when the passage carries chunk provenance;
    /// omitted from the JSON when unknown.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Length { get; init; }
}

/// <summary>The payload of a successful context response.</summary>
/// <param name="Query">The query that was searched, echoed back to the caller.</param>
/// <param name="Context">
/// The packed, numbered passages ready to hand to a generation model; empty when nothing matched
/// or nothing fit the budget.
/// </param>
/// <param name="Budget">The character budget the pack was measured against, echoed back.</param>
/// <param name="UsedCharacters">Sum of the included passages' character counts (separators excluded).</param>
/// <param name="Sources">Citations for the passages in <see cref="Context"/>, in reading order.</param>
public sealed record LexiSharpContextResponse(
    string Query,
    string Context,
    int Budget,
    int UsedCharacters,
    IReadOnlyList<LexiSharpContextSource> Sources);

/// <summary>The payload of a failed context response.</summary>
/// <param name="Field">The parameter the problem is about (e.g. <c>q</c>, <c>budget</c>, <c>topK</c>).</param>
/// <param name="Message">Human-readable description of the problem.</param>
public sealed record LexiSharpContextError(string Field, string Message);

/// <summary>
/// The testable heart of the context endpoint: an HTTP-agnostic function from an index and
/// request parameters to an <see cref="IResult"/>. It ranks with the index's configured pipeline,
/// then packs the best passages under a character budget with <see cref="ContextPacker"/> and
/// returns cited context plus source provenance.
/// </summary>
public static class LexiSharpContextEndpoint
{
    /// <summary>Default character budget when the request omits <c>budget</c>.</summary>
    public const int DefaultBudget = 1200;

    /// <summary>Largest character budget this endpoint will honor; a larger request is refused with <c>400</c>.</summary>
    public const int MaxBudget = 100_000;

    /// <summary>Default number of ranked candidates considered when the request omits <c>topK</c>.</summary>
    public const int DefaultTopK = 10;

    /// <summary>Largest <c>topK</c> this endpoint will honor; a larger request is refused with <c>400</c>.</summary>
    public const int MaxTopK = 100;

    /// <summary>Runs a context pack on the index and builds the HTTP response.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="index"/> or <paramref name="parameters"/> is null.</exception>
    public static IResult Handle<TDocument>(
        LexiSharpIndex<TDocument> index,
        LexiSharpContextParameters parameters)
        where TDocument : class =>
        Handle(index, parameters, CancellationToken.None);

    /// <summary>
    /// Runs a context pack on the index and builds the HTTP response, stopping when
    /// <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    /// <param name="index">The index to search.</param>
    /// <param name="parameters">The request parameters, already bound from the query string.</param>
    /// <param name="cancellationToken">Token observed by the search.</param>
    /// <exception cref="ArgumentNullException"><paramref name="index"/> or <paramref name="parameters"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static IResult Handle<TDocument>(
        LexiSharpIndex<TDocument> index,
        LexiSharpContextParameters parameters,
        CancellationToken cancellationToken)
        where TDocument : class
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(parameters);

        if (string.IsNullOrWhiteSpace(parameters.Query))
            return Results.BadRequest(new LexiSharpContextError("q", "The 'q' query parameter is required."));

        if (parameters.Budget < 1 || parameters.Budget > MaxBudget)
        {
            return Results.BadRequest(new LexiSharpContextError(
                "budget",
                $"The 'budget' parameter must be between 1 and {MaxBudget}; {parameters.Budget} was requested."));
        }

        if (parameters.TopK < 1 || parameters.TopK > MaxTopK)
        {
            return Results.BadRequest(new LexiSharpContextError(
                "topK",
                $"The 'topK' parameter must be between 1 and {MaxTopK}; {parameters.TopK} was requested."));
        }

        IReadOnlyList<LexiSharpHit<TDocument>> hits;

        try
        {
            hits = index.Search(
                parameters.Query,
                new LexiSharpQueryOptions(Limit: parameters.TopK),
                cancellationToken);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            // Same contract as the search endpoint: a query the engine refuses is bad input,
            // not a server fault, and retrying it cannot work.
            return Results.BadRequest(new LexiSharpContextError("q", exception.Message));
        }

        return Results.Ok(BuildResponse(index, parameters.Query, parameters.Budget, hits));
    }

    internal static LexiSharpContextResponse BuildResponse<TDocument>(
        LexiSharpIndex<TDocument> index,
        string query,
        int budget,
        IReadOnlyList<LexiSharpHit<TDocument>> hits)
        where TDocument : class
    {
        // The facade returns typed hits; the packer reads the indexed SearchDocument, which is
        // where chunk provenance fields live, from the index by id.
        var ranked = new List<SearchResult>(hits.Count);

        foreach (LexiSharpHit<TDocument> hit in hits)
        {
            if (index.TextIndex.TryGetDocument(hit.DocumentId, out SearchDocument? document))
                ranked.Add(new SearchResult(hit.DocumentId, hit.Score, document));
        }

        PackedContext packed = new ContextPacker().Pack(ranked, new ContextPackOptions(Budget: budget));
        var sources = new List<LexiSharpContextSource>(packed.Items.Count);

        for (int i = 0; i < packed.Items.Count; i++)
        {
            PackedContextItem item = packed.Items[i];
            sources.Add(new LexiSharpContextSource(
                i + 1,
                item.DocumentId,
                item.SourceDocumentId,
                item.Score)
            {
                Start = item.Start,
                Length = item.Length,
            });
        }

        return new LexiSharpContextResponse(
            query,
            RenderContext(packed),
            budget,
            packed.TotalCost,
            sources);
    }

    private static string RenderContext(PackedContext packed)
    {
        if (packed.Items.Count == 0)
            return string.Empty;

        var builder = new StringBuilder();

        for (int i = 0; i < packed.Items.Count; i++)
        {
            PackedContextItem item = packed.Items[i];

            if (i > 0)
                builder.Append("\n\n");

            builder.Append('[').Append(i + 1).Append("] ").Append(item.DocumentId);

            var details = new List<string>(3);

            if (!string.Equals(item.SourceDocumentId, item.DocumentId, StringComparison.Ordinal))
                details.Add("source: " + item.SourceDocumentId);

            if (item.Start is int start && item.Length is int length)
                details.Add($"chars {start}..{start + length}");

            details.Add("score " + item.Score.ToString("0.0000", CultureInfo.InvariantCulture));

            builder.Append(" (").Append(string.Join(", ", details)).Append(")\n").Append(item.Text);
        }

        return builder.ToString();
    }
}
