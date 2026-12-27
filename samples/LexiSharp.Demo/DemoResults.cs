namespace LexiSharp.Demo;

/// <summary>Everything one search returns: the query, the syntax it carried, and one entry per strategy.</summary>
public sealed record CompareResponse(
    string Query,
    IReadOnlyList<LaneResult> Lanes,
    QuerySyntaxDto Syntax);

/// <summary>What the query carried and which lanes had to fall back to plain words.</summary>
/// <param name="Detected">Detected features, for example <c>Phrases</c> or <c>None</c>.</param>
/// <param name="HasSyntax">Whether the query used any operator at all.</param>
/// <param name="PlainFallbackLanes">Lanes that searched the plain words because their engine cannot honour the syntax.</param>
public sealed record QuerySyntaxDto(
    string Detected,
    bool HasSyntax,
    IReadOnlyList<string> PlainFallbackLanes);

/// <summary>One retrieval strategy, its timing, and its ranked page.</summary>
/// <param name="SyntaxMode"><c>full</c> when the lane honoured the query syntax, <c>plain</c> when it fell back.</param>
public sealed record LaneResult(
    string Key,
    string Label,
    string Description,
    double ElapsedMs,
    IReadOnlyList<HitResult> Hits,
    string SyntaxMode);

/// <summary>One word corrected by a "did you mean" suggestion.</summary>
/// <param name="Original">The normalized query word as typed.</param>
/// <param name="Replacement">The vocabulary term that replaces it.</param>
/// <param name="StartOffset">UTF-16 start offset in the raw query, or <c>-1</c> when unavailable.</param>
/// <param name="EndOffset">UTF-16 exclusive end offset in the raw query, or <c>-1</c> when unavailable.</param>
/// <param name="Edits">Edit distance between the two words.</param>
public sealed record TokenCorrectionDto(
    string Original,
    string Replacement,
    int StartOffset,
    int EndOffset,
    int Edits);

/// <summary>One corrected query returned by <c>/api/did-you-mean</c>.</summary>
/// <param name="Text">The corrected query text.</param>
/// <param name="Score">Suggestion ranking score.</param>
/// <param name="Edits">Total edit distance over all corrected words.</param>
/// <param name="Corrections">The corrections that built the text, in query order.</param>
public sealed record QuerySuggestionDto(
    string Text,
    double Score,
    int Edits,
    IReadOnlyList<TokenCorrectionDto> Corrections);

/// <summary>One prefix-completion suggestion returned by <c>/api/suggest</c>.</summary>
/// <param name="Term">The normalized indexed term.</param>
/// <param name="DocumentFrequency">Number of documents containing the term.</param>
public sealed record TermSuggestionDto(string Term, int DocumentFrequency);

/// <summary>One ranked document inside a lane.</summary>
public sealed record HitResult(
    string Id,
    string Title,
    string Category,
    double Score,
    string Snippet,
    string Highlighted,
    IReadOnlyDictionary<string, double>? Sources);

/// <summary>A single query term's contribution to a document's score (term-mode explanation).</summary>
public sealed record TermContributionDto(
    string Term,
    double TermFrequency,
    double DocumentFrequency,
    double Idf,
    double Score);

/// <summary>One stage a document passed through, as recorded by <c>SearchTrace</c>.</summary>
public sealed record TraceStageDto(
    string Stage,
    string DocumentId,
    double Before,
    double After,
    string? Detail);

/// <summary>
/// How much the demo's lanes agree about a document, from
/// <c>LexiSharp.Core.RetrievalAgreementAnalyzer</c>. Null for lanes that have a single source and
/// therefore nothing to agree or disagree about.
/// </summary>
public sealed record AgreementDto(
    string Agreement,
    IReadOnlyDictionary<string, double> Strengths,
    IReadOnlyList<string> StrongSources,
    IReadOnlyList<string> AbsentSources);

/// <summary>
/// A unified explanation payload. <see cref="Terms"/> carries the per-term arithmetic when the
/// lane's scorer can explain itself, <see cref="Sources"/> the per-source scores of a federated
/// ranking, and <see cref="Stages"/> the full stage-by-stage chain — which is the only part
/// populated for lanes that are neither (a pure rerank, for instance).
/// </summary>
public sealed record ExplanationDto(
    string DocumentId,
    string Mode,
    string? Algorithm,
    double Total,
    int? DocumentLength,
    double? AverageDocumentLength,
    IReadOnlyList<TermContributionDto> Terms,
    IReadOnlyDictionary<string, double> Sources,
    IReadOnlyDictionary<string, double> Parameters,
    IReadOnlyList<TraceStageDto> Stages,
    AgreementDto? Agreement = null);
