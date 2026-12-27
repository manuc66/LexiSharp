namespace LexiSharp.Core;

/// <summary>
/// Controls how a search is performed and how results are returned.
/// </summary>
/// <param name="Limit">Maximum number of results to return.</param>
/// <param name="MinimumScore">Results with a score below this value are discarded.</param>
/// <param name="Filters">
/// Optional structured filters over <see cref="SearchDocument.Fields"/>; every filter must be
/// satisfied (AND) for a document to be returned. Filtering happens before scoring, so
/// unsatisfying documents cost no relevance computation at all.
/// </param>
/// <param name="Offset">
/// Number of top-ranked results to skip, for deep pagination: the returned page is the window
/// <c>[Offset, Offset + Limit)</c> of the ranking that <see cref="MinimumScore"/> and
/// <see cref="Filters"/> produce. Default: <c>0</c> (no skip). A negative offset makes the
/// request empty, like a non-positive <see cref="Limit"/>.
/// </param>
/// <param name="FuzzyOnlyOutOfVocabulary">
/// When set, a fuzzy term whose base form already exists in the index vocabulary matches its
/// exact form only — the near-variant expansion is skipped. Only genuinely out-of-vocabulary
/// words are corrected, so a correctly spelled word can no longer be degraded by unrelated
/// close variants. Default: <c>false</c> (start from the base form and add close variants).
/// </param>
/// <param name="ExcludedDocumentIds">
/// Optional set of document ids to leave out of the ranking, whatever they score. Excluded
/// documents are gated before scoring, so they cost no relevance computation. Default:
/// <c>null</c> — nothing is excluded, and the check costs one null test per candidate.
/// </param>
/// <param name="Trace">
/// Optional <see cref="SearchTrace"/> to record each ranking stage into. Default: <c>null</c> —
/// no engine records, allocates or formats anything. See <see cref="SearchTrace"/> for the bounds
/// and the truncation contract.
/// </param>
/// <param name="ParseQuerySyntax">
/// When <c>true</c> (the default), the query is read as query syntax: <c>"a phrase"</c> requires
/// positional adjacency, <c>term*</c> is a prefix and <c>term~</c> is fuzzy, a leading
/// <c>+</c>/<c>-</c> on a whitespace-delimited token makes that term, phrase or expansion
/// required or prohibited, and a <c>name:</c> prefix over a known field (see
/// <see cref="KnownFields"/>) scopes the atom to that field. When <c>false</c>, the query is
/// literal text and <c>QueryParser</c> is not consulted at all, so the terms are exactly
/// <c>ITokenizer.Tokenize(query)</c> — including for a token that starts with <c>-</c>, which is
/// then an ordinary separator, and for a colon, which is always one.
/// <para>
/// The distinction matters because a double quote is ordinary text in prose, and a query language
/// cannot tell a quotation mark from a phrase delimiter. Measured on BEIR ArguAna, where all 1,406
/// test queries are whole arguments: 138 of them contain a straight <c>"</c> — 9.8% — and each of
/// those had the quoted span turned into a mandatory phrase, after which no document but the query's
/// own could satisfy it. 91 of them returned nothing at all and 20 returned a single result, at any
/// retrieval depth. Set this to <c>false</c> for a corpus of natural-language queries; a search over
/// prose that silently drops 9.8% of its queries is not a ranking question, it is a lost query.
/// </para>
/// <para>
/// A leading <c>-</c> is the same kind of decision: it is an exclusion in the query language and
/// an ordinary hyphen in prose, so a query set that writes <c>-word</c> literally belongs on this
/// <c>false</c> path too.
/// </para>
/// </param>
/// <param name="TieBreak">
/// Two documents with the same score have no ranking between them, so something has to decide.
/// <see cref="Ranking.TieBreak.DocumentId"/> — the default — orders them by ordinal document id, which
/// is stable across machines and independent of how the corpus was loaded.
/// <see cref="Ranking.TieBreak.InsertionOrder"/> orders them by the document's ordinal — the position
/// it occupies in the index's ordinal space, which for a text index is the order documents were added;
/// use it to reproduce a system that breaks ties as documents are added, and expect the result to
/// depend on the load order rather than only on the documents. The order is the same whichever path
/// served the query and at every corpus size.
/// </param>
/// <param name="Costs">
/// Optional <see cref="SearchCosts"/> sheet to record what this query cost: the tokens it was
/// parsed into, and per stage what it processed and how long it took. Default <c>null</c> — no
/// engine reads the clock, builds a row or allocates anything.
/// <para>
/// The sheet is the caller's, handed back with the results it asked for, which is what makes two
/// configurations comparable per query rather than only in the mean. It observes and never
/// changes what a search returns.
/// </para>
/// <para>
/// Give each concurrent search its own sheet: like <see cref="SearchTrace"/>, it is a mutable
/// collector and is not thread-safe.
/// </para>
/// </param>
/// <param name="AccumulateFilteredQueries">
/// Whether a query carrying <see cref="Filters"/> is served by the term-at-a-time accumulation
/// pass rather than the per-document loop. Default <c>true</c>; set it <c>false</c> to go back to
/// the per-document loop for a filter that discards almost everything.
/// <para>Two paths that are numerically interchangeable — same terms, same summation order, same
/// score bits — price the same filter very differently. The per-document loop scores
/// <i>every surviving candidate by document id</i>, one id-keyed length lookup plus one per query
/// term, and rejects the rest before paying that. The accumulation pass scores <i>by ordinal</i>,
/// as one walk of the posting entries that exist, and applies the filter to the ordinals it
/// recorded — so it pays for the documents the filter discards and the other path does not.
/// </para>
/// <para>Sweeping a filter from keeping every document to keeping none, on all three indexed BEIR
/// corpora, the accumulation pass wins at essentially every selectivity: with the filter keeping
/// everything the per-document loop is 42x slower on arguana, 8.2x on scifact and 5.9x on
/// nfcorpus, and the margin shrinks monotonically as the filter tightens. The pass loses only where
/// the filter discards nearly everything, and there by at most 1.7x — on the two smaller corpora it
/// wins even with nothing kept, because the per-document loop still pays to walk the candidates and
/// evaluate the predicate on each.
/// </para>
/// <para><b>Not measured:</b> the crossover itself, which depends on query length and corpus shape,
/// and any corpus larger than arguana's 8,674 documents. This pass's cost is proportional to the
/// posting entries a query touches rather than to what survives the filter, so the region where it
/// loses is expected to widen as the corpus grows. A query that is broad <i>and</i> filtered down to
/// almost nothing is the case to watch; that caller sets this <c>false</c>.
/// </para>
/// <para>A filtered query is served by this pass whatever its <see cref="TieBreak"/> is. The two
/// paths produce candidates in different orders — a full scan is corpus order, the accumulation
/// pass is posting order — and they return the same page, because a tie-break other than
/// <see cref="Ranking.TieBreak.DocumentId"/> reads the document's ordinal, which both paths carry.
/// Setting this <c>false</c> is the only thing that asks for the loop.</para>
/// </param>
/// <param name="KnownFields">
/// The field names a <c>name:</c> prefix may name in the query (<c>title:term</c>,
/// <c>title:"a phrase"</c>). Default <c>null</c>: the target engine's own field list, so a prefix
/// is a scope exactly when the corpus has a field with that name — <c>http://x</c>, <c>12:30</c>
/// and <c>key:value</c> stay ordinary text unless the corpus really has a field called
/// <c>http</c>, <c>12</c> or <c>key</c>. An empty set disables field scopes; a name in the set that
/// the index does not have makes the search throw rather than quietly return nothing. Matching is
/// done with the set's own comparer; an engine's default set is ordinal, so <c>Title:</c> and
/// <c>title:</c> name two different fields.
/// <para>
/// A scoped term matches and scores from that field's statistics, and a scoped phrase must appear
/// at consecutive positions inside it. The stock engine honors the syntax only when its scorer
/// implements <see cref="IFieldScopedScorer"/> and its index implements
/// <see cref="IFieldStatisticsIndex"/>; it declares <see cref="QueryFeatures.FieldScopes"/> when
/// it does, and refuses the query otherwise. Every other backend reads this set only to refuse a
/// scope it cannot honor — a backend with no field model forwards the text unchanged when the set
/// is left <c>null</c>. <see cref="ParseQuerySyntax"/> <c>false</c> turns the whole grammar off,
/// colons included.
/// </para>
/// </param>
public sealed record SearchOptions(
    int Limit = 10,
    double MinimumScore = double.NegativeInfinity,
    IReadOnlyList<MetadataFilter>? Filters = null,
    int Offset = 0,
    bool FuzzyOnlyOutOfVocabulary = false,
    IReadOnlySet<string>? ExcludedDocumentIds = null,
    SearchTrace? Trace = null,
    bool ParseQuerySyntax = true,
    Ranking.TieBreak TieBreak = Ranking.TieBreak.DocumentId,
    bool AccumulateFilteredQueries = true,
    SearchCosts? Costs = null,
    IReadOnlySet<string>? KnownFields = null)
{
    /// <summary>
    /// The rounding a system that writes its scores down applies before it writes them, or
    /// <see cref="Ranking.ScoreRounding.None"/>.
    /// </summary>
    /// <remarks>
    /// Internal, and reachable through <see cref="WithScoreRounding"/> rather than as a constructor
    /// parameter. The reason is what it does: it rounds to four decimals and then walks down each run
    /// of near-equal scores, which is lossy by construction — it merges scores differing by less than
    /// half a ten-thousandth, and it makes one document's returned score depend on which other
    /// documents came back beside it, so the same query against the same index reports two different
    /// scores for it at two different page sizes. A public option named <c>ScoreRounding</c> invites
    /// a caller to believe it only affects presentation, and it does not: a metric measured on a
    /// rounded run measures a different ranking function. Only the evaluation harness has a reason to
    /// want it, and it is the only thing that does.
    /// </remarks>
    internal Ranking.ScoreRounding ScoreRounding { get; init; } = Ranking.ScoreRounding.None;

    /// <summary>
    /// Optional sort order over <see cref="SearchDocument.Fields"/>, instead of relevance order.
    /// Empty or <c>null</c> keeps the normal score ordering. Default <c>null</c>.
    /// </summary>
    public IReadOnlyList<SortField>? Sort { get; init; }

    /// <summary>
    /// Opaque cursor from a previous <see cref="SearchPage.NextCursor"/>; returns only matches after
    /// that key in <see cref="Sort"/> order. Requires <see cref="Sort"/> and a zero
    /// <see cref="Offset"/>. Default <c>null</c>.
    /// </summary>
    public string? SearchAfter { get; init; }

    /// <summary>Whether <see cref="Sort"/> has at least one field.</summary>
    public bool HasSort => Sort is { Count: > 0 };

    /// <summary>
    /// Optional document field whose value collapses matches to one result: only the first
    /// document for each distinct value survives, in ranking order (or in <see cref="Sort"/>
    /// order when sorting). Documents missing the field are not collapsed. Default <c>null</c>.
    /// </summary>
    public string? Distinct { get; init; }

    /// <summary>Whether <see cref="Distinct"/> is configured.</summary>
    public bool HasDistinct => Distinct is not null;

    /// <summary>
    /// Optional boolean filter expression over <see cref="SearchDocument.Fields"/>, combined with
    /// <see cref="Filters"/> by AND. Default <c>null</c>.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="Filters"/>, this supports <c>OR</c> and <c>NOT</c> trees and field
    /// ranges. Build it with <see cref="FilterExpression"/> factories,
    /// <see cref="FilterString.Parse(string)"/> or <see cref="FilterExpression.For{T}"/>.
    /// </remarks>
    public FilterExpression? Filter { get; init; }

    /// <summary>
    /// Optional tokenizer used to parse and tokenize this query only. Default <c>null</c>: the
    /// engine's own tokenizer is used, including <c>LanguageAwareTokenizer</c>'s detection fallback.
    /// </summary>
    /// <remarks>
    /// The tokenizer must produce the same vocabulary as the analyzer that indexed the documents
    /// (for example a language branch returned by
    /// <see cref="Linguistics.LanguageAwareTokenizer.TokenizerFor(string)"/>); a different analysis
    /// changes which terms match by construction. Honored by <see cref="Ranking.RankedTextSearchEngine"/>
    /// across query parsing, literal tokenization, span planning, candidate estimation and score
    /// bounds; delegates that rewrite a query before forwarding it keep their own tokenizer.
    /// </remarks>
    public LexiSharp.Linguistics.ITokenizer? QueryTokenizer { get; init; }

    /// <summary>These options with the write-down rounding applied.</summary>
    /// <remarks>
    /// A method rather than a constructor parameter, so that the ordinary call sites cannot pass it by
    /// accident. Naming the method is the signal that something other than searching is being asked
    /// for.
    /// </remarks>
    internal SearchOptions WithScoreRounding(Ranking.ScoreRounding rounding) => this with
    {
        ScoreRounding = rounding,
    };


    /// <summary>The defaults every positional parameter already has: ten hits, no floor, no offset.</summary>
    public static readonly SearchOptions Default = new();

    /// <summary>
    /// True when the request cannot produce results at all: a non-positive <see cref="Limit"/>
    /// or a negative <see cref="Offset"/>. Engines check this once before doing any work.
    /// </summary>
    public bool IsEmpty => Limit <= 0 || Offset < 0;

    /// <summary>
    /// Whether any structured filter is configured, either legacy <see cref="Filters"/> or
    /// <see cref="Filter"/>.
    /// </summary>
    public bool HasFilters => Filters is { Count: > 0 } || Filter is not null;

    /// <summary>
    /// Number of top-ranked results an engine must produce before <see cref="Offset"/> is
    /// applied: <c>Offset + Limit</c>, saturated at <see cref="int.MaxValue"/>. Engines (and
    /// decorators requesting candidate pools from inner engines) use this as their working
    /// window so the final page <c>[Offset, Offset + Limit)</c> can be cut from it.
    /// </summary>
    public int Window => Offset > int.MaxValue - Limit ? int.MaxValue : Offset + Limit;

    /// <summary>
    /// The window that is worth building for a corpus of <paramref name="documentCount"/>
    /// documents: <see cref="Window"/>, and never more than the corpus itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A window is a working set — the page is cut out of it — so it cannot usefully be larger than
    /// the corpus it is cut from. <c>Offset + Limit</c> past the last document still produces the
    /// same page, an empty one. Both numbers are a caller's to set, and a window sized at the
    /// request rather than at the corpus asks an engine to allocate for a page nobody can receive.
    /// </para>
    /// <para>
    /// What that cost, measured here: <c>Offset: int.MaxValue</c> sized the top-ranked window's entry
    /// array at 2 147 483 647 entries, which the CLR refuses outright rather than allocating —
    /// <see cref="OutOfMemoryException"/>, "Array dimensions exceeded supported range", in 14 ms,
    /// for a page that is empty either way. The minimal-API endpoint binds <c>Offset</c> from the
    /// query string, so one request reached it.
    /// </para>
    /// </remarks>
    public int WindowFor(int documentCount) =>
        Math.Min(Window, documentCount < 0 ? 0 : documentCount);

    /// <summary>
    /// Whether the document passes every configured filter and is not excluded by id. Documents
    /// always pass when neither is set.
    /// </summary>
    internal bool PassesFilters(SearchDocument document)
    {
        // Id exclusion is checked first and on its own line because it is the one gate that can be
        // set without a filter list, and this method runs once per candidate document. The null
        // test is what the overwhelmingly common case pays; the lookup is only reached by a caller
        // that asked for exclusions.
        var excluded = ExcludedDocumentIds;

        if (excluded is not null && excluded.Count > 0 && excluded.Contains(document.Id))
            return false;

        var filters = Filters;

        if (filters is not null)
        {
            // Indexed, not foreach, and this is not a style preference. `Filters` is an
            // `IReadOnlyList<MetadataFilter>`, so a foreach resolves `GetEnumerator()` *through the
            // interface*, which boxes or heap-allocates an enumerator on every call — and this method
            // is called once per candidate document, i.e. once per document in the corpus on a
            // filtered full scan. Measured on a 10,000-document corpus with one filter: 288,072 bytes
            // per search before, and 0 after, with the same result. The comment that used to sit here
            // said a LINQ `All()` would allocate per candidate; the `foreach` allocated per candidate
            // all the same, which is the kind of thing that survives because nobody measures it.
            for (int i = 0; i < filters.Count; i++)
            {
                if (!filters[i].Matches(document))
                    return false;
            }
        }

        return Filter is null || Filter.Matches(document);
    }
}
