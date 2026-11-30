using System.Text.Json;
using LexiSharp.Core;

namespace LexiSharp.Demo;

/// <summary>
/// A small, hand-written corpus about authentication, information retrieval and databases,
/// padded with off-topic documents. It is dense in vocabulary overlaps so that corpus-derived
/// semantic expansion has something to learn, while the distractors prove it does not fire
/// everywhere.
/// </summary>
/// <remarks>
/// The documents live in <c>samples/LexiSharp.Demo/corpus.json</c>, which is also served as a
/// static file by the browser demo. That file is the source of truth: this class embeds it in the
/// server assembly and maps it to <see cref="SearchDocument"/>, so a document is edited in one
/// place and both hosts see it. Until the services move to a shared library, this is what keeps
/// the two demos on the same corpus.
/// </remarks>
public static class DemoCorpus
{
    /// <summary>The built-in corpus's own evaluation queries and relevance judgements.</summary>
    public static readonly IReadOnlyList<DemoCorpusQuery> EvaluationQueries =
    [
        new("refresh token", new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["auth-refresh"] = 1,
            ["auth-session"] = 1,
        }),
        new("short lived credential", new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["auth-jwt"] = 1,
            ["auth-login"] = 1,
        }),
        new("ranking quality", new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["ir-eval"] = 1,
            ["ir-bm25"] = 1,
        }),
        new("session expiry", new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["auth-session"] = 1,
            ["auth-refresh"] = 1,
        }),
        new("embeddings", new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["db-pgvector"] = 1,
            ["ir-splade"] = 1,
        }),
        new("inverted index", new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["ir-inverted"] = 1,
            ["db-postgres"] = 1,
        }),
    ];

    /// <summary>Ready-to-use queries for the demo's suggestion chips.</summary>
    public static readonly IReadOnlyList<string> SampleQueries =
        EvaluationQueries.Select(query => query.Text).ToArray();

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Builds the indexed documents (title and category as structured fields).</summary>
    public static IReadOnlyList<SearchDocument> Build() =>
        Load().Select(entry => new SearchDocument(
            entry.Id,
            entry.Text,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["title"] = entry.Title,
                ["category"] = entry.Category,
            },
            entry.Category)).ToList();

    private static List<CorpusEntry> Load()
    {
        using Stream stream = typeof(DemoCorpus).Assembly.GetManifestResourceStream("LexiSharp.Demo.corpus.json")
            ?? throw new InvalidOperationException(
                "The embedded corpus.json is missing. Check the EmbeddedResource item in LexiSharp.Demo.csproj.");

        return JsonSerializer.Deserialize<List<CorpusEntry>>(stream, JsonOptions)
            ?? throw new InvalidOperationException("corpus.json is empty.");
    }

    /// <summary>One row of <c>corpus.json</c>; the shape the browser demo's JavaScript sees too.</summary>
    private sealed record CorpusEntry(string Id, string Title, string Category, string Text);
}
