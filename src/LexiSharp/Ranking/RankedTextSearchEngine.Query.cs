using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using LexiSharp.Core;
using LexiSharp.Linguistics;
using LexiSharp.Similarity;

namespace LexiSharp.Ranking;

public sealed partial class RankedTextSearchEngine
{
    /// <summary>
    /// The resolved form of a parsed query: the concrete scoring terms, the scoped ones, and the
    /// vocabulary matches of every required and prohibited expansion atom (one entry per atom, in
    /// query order) so the gates do not resolve the vocabulary per candidate document.
    /// </summary>
    private readonly record struct ResolvedQuery(
        IReadOnlyList<string> ScoringTerms,
        IReadOnlyList<FieldScopedTerm> ScopedTerms,
        IReadOnlyList<ScopedExpansion> RequiredScopedExpansions,
        IReadOnlyList<ScopedExpansion> ProhibitedScopedExpansions,
        IReadOnlyList<string[]> RequiredExpansionTerms,
        IReadOnlyList<string[]> ProhibitedExpansionTerms);

    /// <summary>
    /// One field-scoped expansion atom's resolved vocabulary matches, kept together with the field
    /// so the gate can ask "is any one of these in that field".
    /// </summary>
    private readonly record struct ScopedExpansion(string Field, string[] Terms);

    /// <summary>
    /// The query a search is about to run: the parsed form (for the gates), the unscoped scoring
    /// terms, the scoped scoring terms, and the resolved expansion gates. A struct, because it is
    /// built once per search and never escapes: a class here would put one allocation on the
    /// matching-nothing path that the engine's budget test pins.
    /// </summary>
    private readonly record struct PreparedQuery(
        ParsedQuery? Parsed,
        IReadOnlyList<string> Terms,
        IReadOnlyList<FieldScopedTerm> ScopedTerms,
        IReadOnlyList<string[]> RequiredExpansionTerms,
        IReadOnlyList<string[]> ProhibitedExpansionTerms,
        IReadOnlyList<ScopedExpansion> RequiredScopedExpansions,
        IReadOnlyList<ScopedExpansion> ProhibitedScopedExpansions)
    {
        public static readonly PreparedQuery Literal = new(
            null,
            Array.Empty<string>(),
            Array.Empty<FieldScopedTerm>(),
            Array.Empty<string[]>(),
            Array.Empty<string[]>(),
            Array.Empty<ScopedExpansion>(),
            Array.Empty<ScopedExpansion>());
    }

    /// <summary>
    /// Shared by <see cref="Search(string, SearchOptions?, CancellationToken)"/> and <see cref="Explain(string, string)"/>: parse the raw query, then
    /// resolve synonyms and vocabulary expansions into the concrete scoring terms. The parsed
    /// form still carries the literal phrase and operator constraints for the gates, and is null
    /// for a query that has none — a plain one, which the query language leaves alone.
    /// </summary>
    /// <remarks>
    /// The two expansion term sets are the resolved vocabulary matches of
    /// <c>+term*</c>/<c>-term*</c> atoms, one entry per atom, so a gate can ask "<i>at least one
    /// of these</i>" or "<i>none of these</i>" without resolving the vocabulary per candidate
    /// document. A scoped expansion carries its field too, in
    /// <see cref="PreparedQuery.RequiredScopedExpansions"/> and its prohibited counterpart.
    /// </remarks>
    private PreparedQuery BuildQuery(
        ReadOnlySpan<char> query,
        SearchOptions options,
        IReadOnlySet<string>? knownFields)
    {
        // The literal path skips the query language entirely, so the terms are the tokenizer's and a
        // quotation mark is a separator like any other. A leading - is ordinary text here too, and
        // so is a colon. Every downstream reader gets the same shape.
        ITokenizer queryTokenizer = options.QueryTokenizer ?? _tokenizer;

        if (!options.ParseQuerySyntax)
            return PreparedQuery.Literal with { Terms = TokenizeQueryTerms(query, queryTokenizer) };

        // A plain query is what the query language would produce for it anyway: the tokenizer's
        // terms, no phrases, no expansion atoms and no scopes. Building the ParsedQuery record to
        // say that costs 48 bytes a search, so the record is built only when there is something in
        // it. Synonyms are the one resolution a plain query still needs, and that path keeps the
        // parsed form rather than duplicating the expansion here.
        if (_synonyms is null && QueryParser.IsPlain(query, knownFields))
            return PreparedQuery.Literal with { Terms = TokenizeQueryTerms(query, queryTokenizer) };

        var parsed = QueryParser.Parse(query, queryTokenizer, knownFields);
        ValidateFieldScopes(parsed);
        var resolved = ResolveQueryTerms(parsed, options.FuzzyOnlyOutOfVocabulary);

        return new PreparedQuery(
            parsed,
            resolved.ScoringTerms,
            resolved.ScopedTerms,
            resolved.RequiredExpansionTerms,
            resolved.ProhibitedExpansionTerms,
            resolved.RequiredScopedExpansions,
            resolved.ProhibitedScopedExpansions);
    }

    /// <summary>
    /// Refuses a field-scoped query the engine cannot honor, loudly: a scorer without
    /// <see cref="IFieldScopedScorer"/>, an index without per-field statistics, or a name the index
    /// does not have. The alternative — treating the prefix as text or returning a zero score —
    /// would answer a different question than the one asked.
    /// </summary>
    private void ValidateFieldScopes(ParsedQuery parsed)
    {
        if (!parsed.HasFieldScopes)
            return;

        foreach (string field in ScopeFields(parsed))
        {
            if (!HasField(field))
            {
                throw new NotSupportedException(
                    $"{EngineName} cannot scope a query to field '{field}': the index's fields are " +
                    $"{string.Join(", ", _index.Fields)}. Check the spelling or declare the name in " +
                    $"{nameof(SearchOptions)}.{nameof(SearchOptions.KnownFields)}.");
            }
        }

        if (_fieldStatistics is null)
        {
            throw new NotSupportedException(
                $"{EngineName} cannot honor a field-scoped term: {_index.GetType().Name} does not " +
                $"implement {nameof(IFieldStatisticsIndex)}, so no field's statistics can be read. " +
                $"Build the corpus with {nameof(LexiSharp.Indexing.InMemoryTextIndex)}.");
        }

        if (_scopedScorer is null)
        {
            throw new NotSupportedException(
                $"{EngineName} cannot honor a field-scoped term: {_scorer.Name} does not implement " +
                $"{nameof(IFieldScopedScorer)}, so it cannot score one field's statistics. Use " +
                $"{nameof(Bm25FScorer)} for a field-scoped query.");
        }
    }

    /// <summary>Every field the query scopes an atom to, in first-appearance order.</summary>
    private static List<string> ScopeFields(ParsedQuery parsed)
    {
        var fields = new List<string>(2);

        void Add(string field)
        {
            for (int i = 0; i < fields.Count; i++)
            {
                if (string.Equals(fields[i], field, StringComparison.Ordinal))
                    return;
            }

            fields.Add(field);
        }

        foreach (var term in parsed.ScopedTerms)
            Add(term.Field);

        foreach (var term in parsed.ProhibitedScopedTerms)
            Add(term.Field);

        foreach (var phrase in parsed.ScopedPhrases)
            Add(phrase.Field);

        foreach (var phrase in parsed.RequiredScopedPhrases)
            Add(phrase.Field);

        foreach (var phrase in parsed.ProhibitedScopedPhrases)
            Add(phrase.Field);

        foreach (var expansion in parsed.Expansions)
        {
            if (expansion.Field is { } field)
                Add(field);
        }

        return fields;
    }

    /// <summary>Whether this index has <paramref name="field"/> (ordinal, as the index names them).</summary>
    private bool HasField(string field)
    {
        foreach (string candidate in _index.Fields)
        {
            if (string.Equals(candidate, field, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The field names the query language may read as a <c>name:</c> prefix for this search:
    /// <see cref="SearchOptions.KnownFields"/> when the caller declared one, otherwise the index's
    /// own named fields. <c>null</c> when there is no field grammar to apply — the literal path,
    /// a query with no colon (the common case, which then allocates nothing), or an index whose
    /// only field is the unnamed default.
    /// </summary>
    private IReadOnlySet<string>? KnownFieldNames(ReadOnlySpan<char> query, SearchOptions options)
    {
        if (!options.ParseQuerySyntax || query.IndexOf(':') < 0)
            return null;

        if (options.KnownFields is { } declared)
            return declared.Count > 0 ? declared : null;

        IReadOnlyCollection<string> fields = _index.Fields;

        if (fields.Count <= 1)
            return null;

        var names = new HashSet<string>(fields.Count - 1, StringComparer.Ordinal);

        foreach (string field in fields)
        {
            if (field.Length > 0)
                names.Add(field);
        }

        return names.Count == 0 ? null : names;
    }

    /// <summary>
    /// The query's terms, tokenized straight into a list sized for a query rather than for a
    /// document: the tokenizer's own list is sized for the latter and costs 184 bytes, against 120
    /// here, and this is the path that runs per search rather than per document.
    /// </summary>
    private static List<string> TokenizeQueryTerms(ReadOnlySpan<char> query, ITokenizer tokenizer)
    {
        var terms = new List<string>(8);
        tokenizer.TokenizeInto(query, terms);
        return terms;
    }

    /// <summary>
    /// The union of the unscoped scoring terms and the scoped terms' names, each once, in the
    /// order they first appear. Used for the candidate set and its reach: a scoped term's
    /// corpus-wide document frequency is an upper bound on its field's.
    /// </summary>
    private static List<string> UnionOf(
        IReadOnlyList<string> terms, IReadOnlyList<FieldScopedTerm> scopedTerms)
    {
        var union = new List<string>(terms.Count + scopedTerms.Count);
        var seen = new HashSet<string>(terms.Count + scopedTerms.Count, StringComparer.Ordinal);

        for (int i = 0; i < terms.Count; i++)
        {
            if (seen.Add(terms[i]))
                union.Add(terms[i]);
        }

        for (int i = 0; i < scopedTerms.Count; i++)
        {
            if (seen.Add(scopedTerms[i].Term))
                union.Add(scopedTerms[i].Term);
        }

        return union;
    }

    /// <summary>
    /// Resolves the literal query into concrete scoring terms: free terms gain their direct
    /// synonyms (one level, phrases stay literal, and required/prohibited terms stay literal),
    /// then prefix/fuzzy atoms expand against the index vocabulary — or fall back to their
    /// literal base term when the index cannot enumerate its vocabulary. When
    /// <paramref name="fuzzyOnlyOutOfVocabulary"/> is set, a fuzzy atom whose base term is already
    /// in the vocabulary resolves to that exact term only (no near-variant expansion), so only
    /// unknown words get corrected.
    /// </summary>
    /// <remarks>
    /// A required atom contributes its resolved terms to the score — it is a gate <i>and</i> a
    /// scoring term, exactly as the same atom without <c>+</c> — and its resolved set is returned
    /// so the presence gate can ask whether any one of them occurs. A prohibited atom contributes
    /// nothing to the score and returns only its resolved set, so the gate can ask whether any one
    /// of them occurs. The vocabulary is therefore consulted once per query, not once per
    /// candidate document.
    /// <para>
    /// A scoped atom resolves the same way, but into <see cref="ResolvedQuery.ScopedTerms"/> (or a
    /// <see cref="ScopedExpansion"/> gate), so a synonym or an expanded term never escapes the
    /// field the query asked for: scoped terms are taken literally, exactly as required and
    /// prohibited terms are.
    /// </para>
    /// </remarks>
    private ResolvedQuery ResolveQueryTerms(ParsedQuery parsed, bool fuzzyOnlyOutOfVocabulary)
    {
        if (_synonyms is null && !parsed.HasExpansions)
        {
            return new ResolvedQuery(
                parsed.AllTerms,
                parsed.ScopedTerms,
                Array.Empty<ScopedExpansion>(),
                Array.Empty<ScopedExpansion>(),
                Array.Empty<string[]>(),
                Array.Empty<string[]>());
        }

        var terms = new List<string>(parsed.AllTerms);
        var scoped = new List<FieldScopedTerm>(parsed.ScopedTerms);

        if (_synonyms is not null)
            _synonyms.Expand(terms, parsed.FreeTerms);

        List<string[]>? required = null;
        List<string[]>? prohibited = null;
        List<ScopedExpansion>? requiredScoped = null;
        List<ScopedExpansion>? prohibitedScoped = null;

        if (parsed.HasExpansions)
        {
            var expansions = new QueryExpansionResolver(_index as IVocabularyIndex, fuzzyOnlyOutOfVocabulary);
            string[][] resolvedTerms = expansions.ResolveAll(parsed.Expansions);

            for (int i = 0; i < parsed.Expansions.Count; i++)
            {
                var expansion = parsed.Expansions[i];
                string[] resolved = resolvedTerms[i];

                if (expansion.Field is { } field)
                {
                    var gate = new ScopedExpansion(field, resolved);

                    if (expansion.Operator == QueryTermOperator.Prohibited)
                    {
                        (prohibitedScoped ??= new List<ScopedExpansion>()).Add(gate);
                        continue;
                    }

                    for (int t = 0; t < resolved.Length; t++)
                        scoped.Add(new FieldScopedTerm(field, resolved[t]));

                    if (expansion.Operator == QueryTermOperator.Required)
                        (requiredScoped ??= new List<ScopedExpansion>()).Add(gate);

                    continue;
                }

                if (expansion.Operator == QueryTermOperator.Prohibited)
                {
                    (prohibited ??= new List<string[]>()).Add(resolved);
                    continue;
                }

                for (int t = 0; t < resolved.Length; t++)
                    terms.Add(resolved[t]);

                if (expansion.Operator == QueryTermOperator.Required)
                    (required ??= new List<string[]>()).Add(resolved);
            }
        }

        return new ResolvedQuery(
            terms,
            scoped,
            (IReadOnlyList<ScopedExpansion>?)requiredScoped ?? Array.Empty<ScopedExpansion>(),
            (IReadOnlyList<ScopedExpansion>?)prohibitedScoped ?? Array.Empty<ScopedExpansion>(),
            (IReadOnlyList<string[]>?)required ?? Array.Empty<string[]>(),
            (IReadOnlyList<string[]>?)prohibited ?? Array.Empty<string[]>());
    }

    /// <summary>
    /// Tokenizes every map entry with the engine tokenizer — each must yield at least one term —
    /// and builds the phrase-aware synonym table. Each source phrase may expand to one or more
    /// target phrases; expansion stays one level deep and non-transitive.
    /// </summary>
    private SynonymTable? ResolveSynonyms(SynonymMap? map)
    {
        if (map is null || map.IsEmpty)
            return null;

        var resolved = new Dictionary<string, SourceEntry>(StringComparer.Ordinal);

        void AddEdge(string[] source, string[] target)
        {
            string key = SourceKey(source);

            if (!resolved.TryGetValue(key, out SourceEntry? entry))
            {
                entry = new SourceEntry(source);
                resolved[key] = entry;
            }

            entry.Add(target);
        }

        foreach (var (source, target) in map.OneWay)
            AddEdge(RequireTerms(source), RequireTerms(target));

        foreach (var group in map.Groups)
        {
            // Every member to every other member: bidirectional by construction.
            var members = new string[group.Length][];
            for (int i = 0; i < group.Length; i++)
                members[i] = RequireTerms(group[i]);

            for (int i = 0; i < members.Length; i++)
            {
                for (int j = 0; j < members.Length; j++)
                {
                    if (i != j)
                        AddEdge(members[i], members[j]);
                }
            }
        }

        var table = new SynonymTable();

        foreach (SourceEntry entry in resolved.Values)
            table.Add(entry.Source, entry.Targets);

        return table.IsEmpty ? null : table;
    }

    private static string SourceKey(string[] source) => string.Join('\u001F', source);

    private sealed class SourceEntry(string[] source)
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly List<string[]> _targets = [];

        public string[] Source { get; } = source;

        public IReadOnlyList<string[]> Targets => _targets;

        public void Add(string[] target)
        {
            if (_seen.Add(SourceKey(target)))
                _targets.Add(target);
        }
    }

    /// <summary>Tokenizes one raw map entry; it must reduce to at least one term.</summary>
    private string[] RequireTerms(string entry)
    {
        IReadOnlyList<string> terms = _tokenizer.Tokenize(entry);

        if (terms.Count == 0)
        {
            throw new ArgumentException(
                $"Synonym entries must tokenize to at least one term, but '{entry}' produced none.",
                nameof(entry));
        }

        return terms as string[] ?? terms.ToArray();
    }
}
