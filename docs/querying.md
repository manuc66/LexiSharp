---
title: "Querying: filters, facets, highlighting"
nav_order: 4
description: >-
  Metadata filters, pagination, phrase queries, highlighting, prefix and fuzzy
  terms, regular expressions, field ranges, synonyms, suggestions and facets,
  through the span-first API.
---

# Querying: filters, facets, highlighting

The query side: what a query string may contain, and what comes back with the results.
Every feature below is honored by the stock engine; the SQL backends support a subset and
say so in the notes (`NotSupportedException` rather than a silent no-op — see
[Backends](backends.md)).

- **Metadata filters** — declarative, AND-composed predicates over document fields
  (`equal`, `not-equal`, `contains`, numeric-or-ordinal greater/less than) applied before
  scoring. See [Metadata filters](#metadata-filters).
- **Pagination** — `SearchOptions.Offset` cuts any window `[Offset, Offset + Limit)` of the
  ranking, honored by the stock engine, the boost/rerank decorators, the hybrid merger and
  every SQL backend. `SearchOptions.Sort` / `SearchAfter` add field sorting and cursor pages,
  and `SearchOptions.Distinct` collapses matches per field value.
- **Phrase queries** — a double-quoted segment must appear at consecutive positions while
  the free terms around it keep scoring. See [Phrase queries](#phrase-queries).
- **Required & prohibited terms** — a leading `+` on a whitespace-delimited token requires it,
  a leading `-` excludes every document containing it. See
  [Required and prohibited terms](#required-and-prohibited-terms).
- **Field scopes** — `title:term` and `title:"a phrase"` match in one field only, and score from
  that field's statistics; `+`/`-` combine with them. A prefix is a field only when the name is a
  field of the corpus. See [Field scopes](#field-scopes).
- **Highlighting** — `TextHighlighter` wraps query matches in the original text or returns
  word-snapped snippets, driven by the tokenizer's span mode. See
  [Highlighting](#highlighting).
- **Prefix, fuzzy & wildcards** — `neural*`, `catt~` / `catt~N`, `mach?ne` and `m*ne` expand
  against the index vocabulary at search time, with an optional selective mode. See
  [Prefix and fuzzy queries](#prefix-and-fuzzy-queries) and [Wildcards](#wildcards).
- **Regular expressions** — `/mach.*/` matches whole vocabulary terms, optionally scoped and
  qualified. See [Regular-expression queries](#regular-expression-queries).
- **Field ranges** — `year:[2020 TO 2024]`, `year:{2020 TO 2024}` and `year:>=2020` gate
  documents on structured field values. See
  [Field ranges and comparisons](#field-ranges-and-comparisons).
- **Query suggestions** — `LexiSharpIndex<T>.Suggest` and `SuggestTerms` expose multi-word
  "did you mean" corrections and prefix autocomplete without changing a search. See
  [Query suggestions](#query-suggestions).
- **Synonyms** — `SynonymMap` applies one-way rewrites and bidirectional groups to free
  query terms, one level deep. See [Synonyms](#synonyms).
- **Facets** — `SearchWithFacets` returns the ranked page plus value counts per requested
  field over the whole match set, `SearchFacetValues` searches within facet values, and
  `SearchWithNumericFacets` adds half-open numeric ranges or a histogram with min/max stats.
  See [Facets](#facets).
- **Span-first API** — every text entry point has a `ReadOnlySpan<char>` overload, so a
  query in a buffer need not be copied into a `string`. See
  [Span-first API](#span-first-api).

## Metadata filters

Gate the corpus with structured predicates over `SearchDocument.Fields` — every filter must
hold (AND), and filtering happens before scoring:

```csharp
var options = new SearchOptions(
    Limit: 10,
    Filters:
    [
        new MetadataFilter("kind", MetadataFilterOperator.Equal, "article"),
        new MetadataFilter("year", MetadataFilterOperator.GreaterThan, "2023"),
        new MetadataFilter("tags", MetadataFilterOperator.Contains, "nlp"),
    ]);

var results = engine.Search("vector search", options);
```

Comparisons are culture-invariant; greater/less-than go numeric when both sides parse as
numbers, otherwise ordinal. Documents missing a field fail everything except `NotEqual`.
Every backend honors the same contract: the in-memory engines evaluate the predicate before
scoring, and the PostgreSQL backends (lexical, fuzzy, vector, sparse) push it down as a
parameterized predicate over the `fields jsonb` column. ParadeDB's custom planner rejects those
predicate shapes next to its BM25 operator, so it filters in C# over the whole match set instead
(same semantics, no pushdown).

### Filter strings and expressions

`FilterExpression` is a boolean tree over `SearchDocument.Fields`: comparisons, field ranges and
`AND` / `OR` / `NOT`. Assign it to `SearchOptions.Filter`; it is combined with `Filters` by AND:

```csharp
FilterExpression filter = FilterString.Parse(
    "kind = \"article\" AND (year >= 2023 OR draft != \"true\")");

var results = engine.Search("ranking", new SearchOptions { Filter = filter });
```

`FilterString.Parse` accepts conditions joined by `AND`, `OR` and `NOT`, with parentheses;
precedence is `NOT`, then `AND`, then `OR`. Operators are `=`, `!=`, `>`, `>=`, `<`, `<=`,
`CONTAINS` and `field EXISTS`. Values may be unquoted words or single/double quoted strings with
backslash escapes; `FilterString.Print` writes a deterministic canonical form and rejects invalid
syntax with a positioned `FormatException`. A `MetadataFilter` list remains supported through
`SearchOptions.Filters`.

For typed code, `FilterExpression.For<T>` translates a small lambda subset — `&&`, `||`, `!`,
comparisons, null checks, `string.Contains`, collection `Contains` and `Any` with an equality or
`Contains` element predicate — into the same tree:

```csharp
FilterExpression filter = FilterExpression.For<Product>(
    p => p.Kind == "article"
        && p.Year >= 2023
        && p.Title.Contains("machine")
        && p.Tags.Any(tag => tag == "nlp" || tag.Contains("search"))
        && p.Note == null,
    new Dictionary<string, string>
    {
        ["Kind"] = "kind",
        ["Year"] = "year",
        ["Title"] = "title",
        ["Tags"] = "tags",
        ["Note"] = "note",
    });
```

Without the field-name map, property paths (`Kind`, `Address.City`) are used as field names.
`== null` / `!= null` test field presence; collection membership reads the field as
`FieldType.StringArray` with `|` as default delimiter, and an optional third argument
(`arrayDelimiters`) maps a path or field name to another delimiter.

## Pagination

`SearchOptions.Offset` cuts the page `[Offset, Offset + Limit)` out of a working window of
`Offset + Limit` entries, and the window is capped at the corpus size (`WindowFor`), so a page
past the end comes back empty instead of asking an engine for more than it holds. The cost of a
request follows the **window**, not the page: measured on a 16 000-document corpus, `limit=10`
takes 1–3 ms and `offset=15990&limit=10` takes 1.9 s for the same ten rows, because the window
an engine fills is the size of the corpus. Deep paging is what that buys.

Two consequences worth knowing before wiring `Offset` to a request field:

- The ASP.NET Core endpoint bounds it — `limit` at most 100, `offset` at most 10 000
  (`LexiSharpSearchEndpoint.MaxLimit`/`MaxOffset`), a larger request refused with `400`.
- An in-process caller offering user-chosen offsets is choosing the same trade. Filling the
  window costs time proportional to its size per candidate that enters it, so the bound on what
  a request may ask for is the only thing between a query string and that cost.

`LexiSharpIndex<T>.Search(query, options, cancellationToken)` stops the ranking when the token
is cancelled; the mapped endpoint passes `RequestAborted` through it.

## Sorting and search-after

Set `SearchOptions.Sort` (an init property) to order matches by fields instead of relevance:

```csharp
var options = new SearchOptions
{
    Sort = [new SortField("year", SortDirection.Descending), new SortField("kind")],
};

var first = ((ISortedSearchEngine)engine).SearchSorted("machine", options with { Limit = 20 });

if (first.NextCursor is not null)
{
    var second = ((ISortedSearchEngine)engine).SearchSorted(
        "machine",
        options with { Limit = 20, SearchAfter = first.NextCursor });
}
```

Field values compare numerically when both sides parse as numbers (invariant culture) and
ordinally otherwise; missing fields sort last regardless of direction, and ties break by ordinal
document id. `Search` also honours `Sort` and `SearchAfter` (returning the page only), while
`SearchSorted` adds `SearchPage.NextCursor`. The cursor requires `Sort`, a zero `Offset`, and must
come from the same sort shape. Query gates, filters, facets and minimum score still apply.

### Distinct results

Set `SearchOptions.Distinct` to a field name to keep at most one result per value of that field:

```csharp
var results = engine.Search("fast car", new SearchOptions
{
    Distinct = "sku",
    Sort = [new SortField("price")],
});
```

The first document for each value in ranking (or `Sort`) order survives; documents that do not
carry the field are not collapsed. `Offset`/`Limit` cut the page after collapsing, so pages do
not repeat a value. Facet counts still cover the whole match set, independently of `Distinct`.
A blank field name is rejected with `ArgumentException`.

## Strict query syntax

`QueryParser.ParseStrict` reads the same query language as `QueryParser.Parse`, but rejects
malformed syntax with a `QueryParseException` carrying `Line`, `Column` and `Position` rather
than treating the broken part as plain text. It is intended for queries built by programs, query
builders or LLMs:

```csharp
try
{
    ParsedQuery parsed = QueryParser.ParseStrict(
        "title:\"machine learning\" +year:>=2023 -draft",
        tokenizer,
        knownFields);
}
catch (QueryParseException error)
{
    // error.Line, error.Column, error.Position, error.Message
}
```

Strict mode rejects unterminated or empty quoted phrases, dangling or repeated `+`/`-`
operators, malformed ranges (`year:[2020 2024]`, `year:[2020 TO 2024`), missing comparison
values, invalid regular expressions, malformed wildcard/prefix atoms and fuzzy counts outside
`0..2`. When a field vocabulary is supplied, every `name:` prefix must name a known field;
without one, colons stay ordinary text as in the permissive parser. Valid queries produce the
same `ParsedQuery` as `QueryParser.Parse`.

## Phrase queries

Quote a segment of the query to require its terms at consecutive document positions:

```csharp
var results = engine.Search("neural \"machine learning\"", new SearchOptions(Limit: 10));
```

Parsing happens before tokenization (`QueryParser`): double quotes are otherwise an ordinary
separator for the tokenizer. In a mixed query the phrase is a hard corpus gate while the free
terms around it only contribute to scoring — a document that matches the phrase comes back
even if it lacks every free term, and a document that only has the free terms never does.
Several quoted segments are AND-ed. A query made solely of empty quotes matches nothing.
Phrase checks assume a plain token stream: n-gram tokenizers emit overlapping tokens and
break the consecutive-position guarantee.

The SQL backends honor the same syntax natively: PostgreSQL through
`websearch_to_tsquery`, ParadeDB through the `###` phrase operator (on that backend only
phrases shape the match set when quotes are present — free terms stay out of `WHERE`, exactly
mirroring the stock engine's scoring-only role for them). An engine without phrase support
(fuzzy, vector, sparse) rejects a quoted query with `NotSupportedException` rather than
ignoring the quotes.

## Required and prohibited terms

Put `+` or `-` immediately before a whitespace-delimited token to require it or exclude it.
The token may be a word, a quoted phrase, or a prefix/fuzzy atom:

```csharp
engine.Search("+apple");                 // only documents containing "apple"
engine.Search("apple -tart");            // "apple" scores; a document containing "tart" is out
engine.Search("+apple -tart");           // both gates
engine.Search("+\"machine learning\"");  // the quoted phrase must be adjacent
engine.Search("-catt~2");                // no near-variant of "catt" may occur
engine.Search("+neural*");               // at least one term starting with "neural" must occur
```

**Grammar.** The operator is the first character of a whitespace-delimited token, and it must
touch what it qualifies: `+term`, `-term*`, `-"a phrase"`. A `-` anywhere else is ordinary
text, so `e-mail`, `well-being` and `foo-bar` tokenize exactly as they do without the query
language, and `+ machine` is a bare `+` token (which tokenizes to nothing) followed by an
unqualified term. When a token starts with several operator characters the first one decides:
`++a` and `+-a` mean `+a`, `--a` and `-+a` mean `-a`. A qualifier on a segment that produces no
terms — `-""`, or `+a` where the tokenizer drops the single character — is dropped with that
segment and imposes no constraint; a query whose only content is such a token has no term to
match, so it returns nothing, the same as any other query with no terms. A token that tokenizes
to several terms is used whole: `+foo-bar` requires both `foo` and `bar`, and `-foo-bar` excludes
a document containing either.

**What the operators do.** Both are gates checked before any relevance math:

- A **required** atom must be present: every literal term of the token, at least one term
  matched by a `+` prefix/fuzzy expansion, or the whole phrase for `+"..."`. A required term
  then scores exactly as the same term written without `+`, so `+apple +red` ranks on both
  terms, not on a constant.
- A **prohibited** atom must be absent: any document where it occurs is dropped whatever it
  would have scored, and its terms contribute nothing to the score.
- A query made **only of prohibited atoms** is the complement of its gate: every surviving
  document scores `1.0`, so the configured tie-break — not relevance — orders the page. A
  `MinimumScore` above `1` removes them all, which is the explicit way to say "I wanted a
  ranking signal, not a filter".
- A query made **only of required atoms** with no free term scores on exactly those terms.

Required and prohibited words are taken literally: the synonym map rewrites free query terms
only, and never a `+`/`-` term. `QueryParser.Parse` exposes the split as
`RequiredTerms`/`ProhibitedTerms`, `RequiredPhrases`/`ProhibitedPhrases` and
`QueryExpansion.Operator`; `ParsedQuery.AllTerms` — the scoring input, and what highlighting
uses — contains the required terms and omits the prohibited ones.

`SearchOptions.ParseQuerySyntax` decides whether any of this is read. It defaults to `true`.
With it set to `false`, `-term` is literal text in which the tokenizer treats `-` as a
separator, so the query searches `term`. That is the path for a corpus of prose that contains
leading hyphens, in the same way it is the path for prose that contains quotation marks.

### Which engines honor the operators

`RankedTextSearchEngine` implements both. Every other backend declares the features it
supports through `IQuerySyntaxSupport.SupportedQueryFeatures`, and using an operator a backend
does not declare raises `NotSupportedException` before any query runs — never a silent
retrieval of documents containing the term that was supposed to be excluded.
`ParseQuerySyntax: false` opts out of that check along with the rest of the query language: the
raw text is then that backend's own grammar to read.

| Engine | Query syntax |
|---|---|
| `RankedTextSearchEngine` | phrases, prefix/fuzzy, required and prohibited terms; field scopes when its scorer and index declare them (see [Which engines honor field scopes](#which-engines-honor-field-scopes)) |
| `PostgresTextSearchEngine`, `PostgresBm25SearchEngine`, `ParadeDBTextSearchEngine` | phrases |
| `PostgresFuzzySearchEngine`, `PostgresVectorSearchEngine`, `PostgresSparseSearchEngine`, `InMemoryVectorSearchEngine`, `SparseTextSearchEngine` | plain queries only |

The SQL backends are declared unsupported rather than approximated: the lexical engine forwards
its query text to `websearch_to_tsquery`, which has its own grammar, and the ParadeDB engine
forwards it to `pg_search`; neither would honor this grammar on the terms this library
tokenizes. A `+`/`-` query against them is refused, and the message names the missing feature.

## Field scopes

Put a field name and a colon immediately before an atom to match that atom in one field only:

```csharp
engine.Search("title:obsidian");             // "obsidian" must be in the title
engine.Search("title:\"machine learning\""); // the phrase, at consecutive title positions
engine.Search("+title:obsidian");            // required: the document must have it in the title
engine.Search("-title:draft");               // excluded if the title contains "draft"
engine.Search("title:obsid*");               // prefix expansion, resolved inside the title
```

A scoped atom is the same atom with a field attached. It **scores from that field's statistics**:
`tf` is the term's frequency in the field, the length correction uses the field's length and
corpus average, and the document frequency is the field's own (`FieldDocumentFrequency`). The
inverse document frequency keeps the corpus-wide document count `N`, so a term that appears in
few titles is worth more than the same term appearing in many bodies — which is what asking for
title evidence means. The scorer's configured weight for the field still applies: a scoped term
is field evidence, and the weight says what that evidence is worth in this corpus.

A scoped term joins the score of the unscoped terms rather than replacing them, so
`title:obsidian notes` ranks on the title match plus the free term. As with an unscoped free
term, a scoped one is **not** a hard gate: a document that matches only the free term still comes
back. It behaves as a gate when it is the only positive content (nothing else scores), and it is
one explicitly with `+`.

**Grammar.** The prefix must be the first thing in a whitespace-delimited token after an optional
leading `+`/`-`, it must name a field the query knows about (see below), and it must touch what it
scopes: `title:term`, `title:"a phrase"`, `+title:term`, `-title:"a phrase"`, `title:term*`,
`title:term~2`. `title: term`, a bare `title:`, `title:-term` and `"title:term"` (inside quotes)
are ordinary text. Field names are matched exactly as the index spells them — ordinal, so
`Title:term` is not `title:term` unless the index has a `Title` field. The name is the text before
the **first** colon, so a field whose own name contains a colon cannot be addressed by a prefix (a
name with whitespace is equally out of reach); `Fields` will report it, and it remains searchable
unscoped. A scoped token that tokenizes to no term is dropped with its scope, exactly as a vacuous
`+` atom is.

**The colon is the dangerous character, and the rule is the field vocabulary.** A name before a
colon is a scope only when it is a *known field*: the corpus's own `IReadOnlyTextIndex.Fields` by
default, or `SearchOptions.KnownFields` when the caller declares the vocabulary. So `http://x`,
`12:30` and `key:value` remain the tokens they always were on a corpus whose fields are, say,
`title` and `body`. If a corpus really has a field called `key`, then `key:value` **is** a scope —
the rule is the name, not the shape — and a field named `http` would make `http://x` one. That is
why the vocabulary is explicit rather than guessed from `\w+:`.

A scoped phrase must appear at **consecutive positions inside its field**. Positions are read
through `IFieldStatisticsIndex.FieldTermPositions`, which returns the term's occurrences inside
the field's own run of the document position space; a phrase satisfied in the body cannot stand in
for one scoped to the title, even when both words are also somewhere in the title.

**Unknown names fail loudly.** A prefix that parses as a scope but names a field the index does
not have raises `NotSupportedException` naming the field and the index's fields, rather than
returning nothing — a typo and a corpus with no match are different answers. A name the caller
did not declare stays text, as above.

**Escape hatch.** `ParseQuerySyntax: false` turns the whole grammar off, colons included: the
query is then exactly `ITokenizer.Tokenize(query)`, so `title:obsidian` searches `title` and
`obsidian` as two ordinary terms. That is the setting for a corpus of prose in which a colon
prefix is a label rather than a query.

### Which engines honor field scopes

`RankedTextSearchEngine` honors them when **both** parts can: its scorer implements
`IFieldScopedScorer` (the built-in `Bm25FScorer` does) and its index implements
`IFieldStatisticsIndex` (`InMemoryTextIndex`, and the decorators that wrap one, do). The engine
declares `QueryFeatures.FieldScopes` in exactly that configuration and refuses a scoped query
otherwise, before scoring anything, naming the missing capability. An index that tracks the
statistics but not per-field positions answers a scoped single term and throws
`NotSupportedException` for a scoped phrase; `InMemoryTextIndex` answers both.

| Engine | Field scopes |
|---|---|
| `RankedTextSearchEngine` + `Bm25FScorer` over an `IFieldStatisticsIndex` | yes |
| `RankedTextSearchEngine` + any other scorer, or over an index without field statistics | refused |
| `PostgresTextSearchEngine`, `PostgresBm25SearchEngine`, `ParadeDBTextSearchEngine` | refused when `KnownFields` is set; otherwise the prefix is text |
| `PostgresFuzzySearchEngine`, `PostgresVectorSearchEngine`, `PostgresSparseSearchEngine`, `InMemoryVectorSearchEngine`, `SparseTextSearchEngine` | refused when `KnownFields` is set; otherwise the prefix is text |

The SQL backends have no field model in their table (the text is one `tsvector`/`pg_search`
column), so they do not map the syntax; a caller who sets `SearchOptions.KnownFields` gets a
refusal that names the missing feature instead of a query forwarded as text. Without that set the
engine has no way to distinguish `title:foo` from a word before a colon — which is the colon rule's
whole point — so the text goes to the backend's own grammar unchanged.

`Explain` refuses a field-scoped query (`NotSupportedException`): a `ScoreExplanation` has no field
per contribution, and a total that silently omitted the scoped part would not be the score the
search ranked on. `ParsedQuery.ScopedTerms`, `ScopedPhrases` and their required/prohibited
siblings expose the split; `FieldScopedTerm` and `FieldScopedPhrase` are the shapes.

## Highlighting

Mark where a query matched inside a document — same normalization as the index, so hits land
on token boundaries even when the source text differs in case or accents:

```csharp
using LexiSharp.Highlighting;

var terms = Tokenizer.Default.Tokenize(query);   // or QueryParser.Parse(query, tokenizer).AllTerms

string marked = TextHighlighter.HighlightFull(document.Text, terms, Tokenizer.Default);
// "The <em>quick</em> brown fox jumps over the lazy dog"

IReadOnlyList<HighlightSnippet> snippets = TextHighlighter.Highlight(
    document.Text, terms, Tokenizer.Default,
    new HighlightOptions { MaxSnippets = 2, Padding = 30 });
```

Matching goes through the tokenizer's span mode (`ISpanTokenizer.TokenizeWithSpans`, built
into `Tokenizer`): each normalized term carries its `[Start, Length)` offsets into the source,
so the query must be tokenized with the same tokenizer. Nearby matches cluster into one
snippet, windows snap outward to word boundaries, and overlapping ranges (n-gram tokenizers)
merge before tagging.

### The output is markup

Both methods return the `<em>`/`</em>` tags around the document's **own characters, copied
exactly**. That is fine wherever the text is not interpreted — a console, a log, a desktop
control — and it is not fine in a web page: a document containing `<img src=x onerror=...>`
reaches the page as an element, and `&` is read as the start of an entity. The document is
data the service holds, which a corpus loader does not get to assume the page wrote.

```csharp
new HighlightOptions { EscapeHtml = true }
```

encodes the document's characters and leaves the tags as written, so the result can be inserted
into an element's content as-is. It is off by default, because the default output is pinned by
consumers that render it somewhere trusted, and because encoding is a decision about a context
the highlighter cannot see. It encodes element content only: a tag the caller supplies, and a
document used inside an attribute value or a URL, remain the caller's to escape.

`LexiSharpIndex<T>.Search(..., new LexiSharpQueryOptions { Highlight = true, HighlightOptions = ... })`
reaches the same option through the facade; `LexiSharpHit<T>.HighlightedText` is markup for the
same reason. The ASP.NET Core endpoint turns it on for every request: its output is for a page, and
the query string cannot opt out (`LexiSharpSearchEndpoint`).


## Prefix and fuzzy queries

Suffix a free-text atom to expand it against the index vocabulary at search time:

```csharp
engine.Search("neural*");    // every indexed term starting with "neural"
engine.Search("catt~");      // within 1 edit: "cat", "cats", "catt", ...
engine.Search("catt~2");     // within 2 edits (count clamped to 0–2)
```

Wildcards use `?` for exactly one character and `*` for any run of characters inside a word:
`mach?ne`, `m*ing`, `*ing`. A single trailing `*` keeps the prefix meaning above, and a trailing
`?` in ordinary prose stays punctuation. The pattern is matched against the whole normalized
term, shares the 64-term and 32-atom caps below, and is declared through
`QueryFeatures.Expansions`.

Expansion is a stock-engine feature: the atom's base is tokenized first, then matched against
an `IVocabularyIndex` (`InMemoryTextIndex` implements it), keeping at most 64 terms per atom —
highest document frequency first, then ordinal order. An index without vocabulary support
falls back to the atom's literal base term, i.e. the behavior of a query without operators.
Operators are only recognized when suffixed to word characters, never inside quoted phrases
(a `"machine*"` phrase stays literal). They are a LexiSharp query syntax, so an engine that does
not interpret them rejects such a query with `NotSupportedException` instead of silently treating
the operator as plain text — `IQuerySyntaxSupport.SupportedQueryFeatures` exposes each engine's
supported matrix (`RankedTextSearchEngine`: phrases, expansions, required and prohibited terms,
field scopes, regexes and ranges; PostgreSQL lexical and ParadeDB: phrases;
fuzzy/vector/sparse: plain queries only). See
[Which engines honor the operators](#which-engines-honor-the-operators).

### What an atom costs

A fuzzy atom is resolved by comparing its base against every term the index knows, so the atom
count is what makes an expansion query expensive: measured on a 200 000-term vocabulary, one
fuzzy atom costs 71 ms and two hundred cost 4.3 s, whether or not anything matches. Two rules
bound that:

- **One walk per distinct atom.** `catt~` written ten times resolves once and hands the same
  terms to every occurrence; `+catt~`, `-catt~` and `catt~` share that walk too, because the
  operator decides what the atom gates on, not what it resolves to.
- **At most `RankedTextSearchEngine.MaxExpansionAtoms` (32) distinct atoms per query.** A query
  asking for more is refused with `ArgumentException` rather than truncated — an atom dropped
  silently is a query that searched for something else. `LexiSharpIndex`'s `EnableFuzzy` option
  rewrites every plain term into an atom, so a long query on a fuzzy index is bounded by the same
  number.

Prefix atoms are cheap on an index that implements `IVocabularyPrefixIndex`. The in-memory index
keeps its vocabulary in code-unit order as terms are added and removed — an `O(log V)` update, not a
rebuild — and answers a prefix as an ordered range. On a 200,000-term corpus:

| Prefix | Matches | First query in the process | Warm query | Whole-vocabulary walk |
|---|---:|---:|---:|---:|
| `term1999` | 64 | 6.5 ms (JIT) | 36.2 µs | 5.1 ms |
| `term19999` | 10 | 44.4 µs | 4.0 µs | 5.1 ms |
| `term199999` | 1 | 13.1 µs | 1.8 µs | 5.1 ms |

The first row includes one-time JIT, not a data-structure build: the ordered set is maintained
during indexing, and a write between two queries costs an insertion rather than a re-sort. A
high-fanout B+tree would reduce the pointer chasing inside the ordered set further; the point here
is that the vocabulary walk is gone.

Fuzzy atoms get the same treatment on the in-memory index: the first one builds a trie over the
vocabulary, and a Levenshtein row per visited prefix prunes a subtree once every cell is above the
budget. On the same 200,000-term corpus:

| Atom | Matches | First query in the process | Warm query | Whole-vocabulary walk |
|---|---:|---:|---:|---:|
| `term199999~` | 47 | 115 ms (the build) | 57.5 µs | 17–88 ms |
| `term19999~` | 47 | 0.15 ms | 71.3 µs | 17.3 ms |

The build was measured at **110 ms and 46 MiB allocated** for 200,000 terms. A single fuzzy atom
therefore pays more than the walk once; a query with several atoms, or a process that serves more
than one fuzzy query, amortizes it. The tree is kept current by `Add`/`Remove` after it exists (a
removal clears the terminal flag and keeps the path). **Above 250,000 terms the trie is not built**:
the node-per-character cost grows with the vocabulary rather than with the matches, so the resolver
uses the bounded walk instead. An index that does not implement `IVocabularyFuzzyIndex` — the
PostgreSQL backends, a segment, a decorator, or an in-memory index above the cap — still compares its
base against every term, which is the cost the 32-atom cap bounds.


## Wildcards

A free-text token containing `?` or `*` expands against the vocabulary, matching the whole
normalized term:

```csharp
engine.Search("mach?ne");   // machine, machane, ...
engine.Search("m*ing");     // mining, morning, ...
engine.Search("*ing");      // every term ending in "ing"
engine.Search("title:m*ne"); // scoped, like any other atom
```

A single trailing `*` (`neural*`) remains the prefix operator and a lone trailing `?` (`what?`)
is ordinary punctuation. Wildcards accept the leading `+`/`-` operators and share the expansion
caps (64 terms per atom, 32 distinct atoms per query). The feature is covered by
`QueryFeatures.Expansions`.

## Regular-expression queries

A token of the form `/pattern/` expands against the index vocabulary: it matches every term the
regular expression matches **as a whole term**, then scores those terms like a disjunction. A
pattern that is invalid, or uses a construct unsupported by the non-backtracking engine, remains
ordinary text rather than making the search throw. Slashes inside the pattern are escaped as
`\/`.

```csharp
engine.Search("/^mach.*/");                 // machine, machinery, ...
engine.Search("title:/^machine/");          // scoped to the title field
engine.Search("+/^machine/ -/^manual/");    // required / prohibited regex atoms
```

Regex atoms share the expansion cap (64 terms per atom, highest document frequency first) and the
32-atom query budget with prefix and fuzzy atoms. Like those atoms they are refused by engines
whose `SupportedQueryFeatures` does not include `QueryFeatures.RegexQueries`.

## Field ranges and comparisons

Ranges gate documents by a field in `SearchDocument.Fields`; they need no field statistics and
do not affect the score. A range is always scoped to a known field (declare metadata field names
through `SearchOptions.KnownFields` when they are not searchable text fields):

```csharp
engine.Search("year:[2020 TO 2024]");   // inclusive bounds
engine.Search("year:{2020 TO 2024}");   // exclusive bounds
engine.Search("year:>=2023");           // comparisons: >=, >, <=, <
engine.Search("year:[2020 TO *]");      // * is an open bound
engine.Search("machine year:>=2023");   // combined with scoring terms
```

Bounds compare numerically when both the stored value and the bound parse as numbers (invariant
culture), ordinally otherwise, matching `MetadataFilter`. They are gates: a query made only of
ranges scores its surviving documents at `1.0`, and a leading `-` excludes documents whose field
falls in the range. The feature is declared through `QueryFeatures.RangeQueries`.

## Synonyms

Register synonym edges once, then every free query term pulls in its direct synonyms:

```csharp
using LexiSharp.Linguistics;

var synonyms = new SynonymMap()
    .Add("car", "auto")                       // one-way: "car" also searches "auto"
    .Add("nyc", "new york")                   // one source word, several target words
    .AddEquivalent("new york", "nyc")
    .AddEquivalent("auto", "automobile");     // bidirectional group

ITextSearchEngine engine = new RankedTextSearchEngine(
    new InMemoryTextIndex(),
    new Bm25Scorer(),
    synonyms: synonyms);
```

Entries are tokenized with the engine's tokenizer at construction and each must reduce to at
least one term (otherwise the constructor throws). Entries may be multi-word phrases; a source
phrase matches adjacent free query terms, longest source first, and its target terms are added
to the scoring query. Expansion is one level deep and non-transitive — a synonym's own synonyms
are never pulled in — and applies to free terms only: quoted phrases stay literal. Like the
prefix/fuzzy operators, this is a stock-engine feature; the SQL backends do not currently
rewrite queries. `SynonymTokenizer`, the index-time canonicalizer, still accepts single-term
entries only.

## Facets

Get value counts for UI refinements alongside the ranked page:

```csharp
using LexiSharp.Core;

IFacetedSearchEngine engine = new RankedTextSearchEngine(index, new Bm25Scorer());

FacetedSearchResult page = engine.SearchWithFacets(
    "fast car",
    new SearchOptions(Limit: 10),
    facetFields: ["kind", "lang"]);

foreach (var bucket in page.Buckets)
    foreach (var value in bucket.Values)          // count desc, then value ordinal
        Console.WriteLine($"{bucket.Field}={value.Value}: {value.Count}");
```

`Results` is identical to `Search` for the same arguments. Counts cover every document that
passes the metadata filters, the phrase gates and the score thresholds — the whole match set —
independently of `Offset`/`Limit` (and `Distinct`), which only cut `Results`. A document missing a
field does not count for it (faceting reads `Fields` only, not `Category`), and fields no matching
document carries are omitted from `Buckets`. Each bucket exposes `DistinctCount` (the number of
distinct values before any value limit). Currently stock-engine only.

### Facet value search

To search within a facet's values (counted over the whole match set, ignoring paging):

```csharp
IReadOnlyList<FacetValue> values = ((IFacetedSearchEngine)engine).SearchFacetValues(
    "machine",
    "kind",
    text: "art",
    limit: 20,
    sortBy: FacetSort.Alpha);
```

`FacetValueSearch.Match(values, text, limit, sortBy)` applies the same rules to counts already in
hand and returns the limited list; `FacetValueSearch.Search` returns a `FacetValueSearchResult`
with `Values`, `TotalMatched` (matching values before the limit), `TotalValues` (all distinct
facet values) and `HasMore`. The interface and typed facade expose the same page through
`SearchFacetValuesPage`. Matching normalizes case and accents, accepts whole-value prefixes,
matches words by prefix, and allows `0`/`1`/`2` edits by input-word length (up to 4/5–8/9+
characters). The default order is `FacetSort.Alpha`; `FacetSort.Count` orders by document count
then value.

### Numeric ranges and histograms

String facets count distinct values; a price or a year needs buckets. `SearchWithNumericFacets`
takes the same search and the same string facets, plus numeric requests over `Fields`:

```csharp
FacetedSearchResult page = engine.SearchWithNumericFacets(
    "fast car",
    new SearchOptions(Limit: 10),
    facetFields: ["kind"],
    numericFacets:
    [
        NumericFacetRequest.Ranges("price", [0, 10, 50, 100]),  // [0,10) [10,50) [50,100)
        NumericFacetRequest.Histogram("year", 5),               // 5 buckets, min..max of the matches
    ]);

foreach (var bucket in page.NumericBuckets)
    foreach (var range in bucket.Ranges)
        Console.WriteLine($"{bucket.Field} [{range.From}, {range.To}) = {range.Count}");
```

**The boundary rule.** A range includes its lower boundary and excludes its upper one: a value
equal to `From` is counted, a value equal to `To` is not — it belongs to the range that starts
there, if the boundaries put one there. Values below the first boundary or at or above the last
one are in no range, which is what choosing the boundaries means; the reported ranges show what
is covered.

**Histograms** derive their boundaries from the match set — the smallest and largest parseable
values — and split that span into equal-width buckets. The last bucket is closed at the top
(`UpperInclusive` is `true`, `[from, to]`) so the largest value is counted; every other bucket,
and every explicit range, is `[from, to)`. When every value is identical the width is zero and
the facet reports one bucket whose `From` equals its `To`, counting every value. A histogram of
`n` buckets reports `n` ranges whenever at least one value parses; a bucket count larger than the
number of distinct values leaves the extra ranges empty rather than dropping them.

**Parsing.** A value is read with `double.TryParse`, `NumberStyles.Any`, invariant culture — the
same parse `MetadataFilter` uses for its numeric comparisons — and must be finite. A document
missing the field does not count, exactly as for the string facets. A value that does not parse
(`n/a`, `NaN`, `Infinity`) is **not** placed in a range: it is counted in
`NumericFacetBucket.UnparseableCount` instead, and the string facet on the same field still
lists it. `MetadataFilter` falls back to an ordinal string comparison for such a value, because
a filter still has to answer `year > 2023` on a field holding the odd non-number; a range facet
cannot, because its edges are numbers and a non-number has no position among them.

Each `NumericFacetBucket` also reports `Min` and `Max` over every finite parseable value in the
whole match set (both `null` when none parsed), independent of the requested ranges and
histogram boundaries.

Counts cover the whole match set independently of `Offset`/`Limit`, and `Results` is identical
to `Search`. String facets are unchanged — a `SearchWithFacets` call leaves `NumericBuckets`
empty — and `SearchWithNumericFacets` is opt-in: an engine that implements the string facets but
not this one throws `NotSupportedException` rather than returning buckets that look like a
match set where nothing parsed. Currently stock-engine only.

## Query statistics: what the corpus says about your terms

A result page cannot tell you whether a query was too narrow or too broad: ten hits out of a page
budget of ten looks the same whether the corpus held eleven matches or eleven thousand. The
statistics behind those hits can:

```csharp
IReadOnlyList<QueryTermStatistic> terms = index.DescribeQuery("distributed consensus");

foreach (var term in terms)
    Console.WriteLine(
        $"{term.Term}: df={term.DocumentFrequency}/{term.DocumentCount} " +
        $"share={term.DocumentShare:P1} idf={term.InverseDocumentFrequency:0.###}");
```

Nothing is scored: one parse of the query and one vocabulary walk per distinct term, so this is
the cheap question to ask before spending a query on an agent's guess. The figures are:

| Member | Meaning |
| --- | --- |
| `DocumentFrequency` | documents whose text carries the term; `0` means the corpus has never seen it |
| `DocumentCount` | the corpus's `N` — the same one the scorer's idf divides by |
| `DocumentShare` | `df / N`; scorer-independent, and the number to compare across corpora |
| `InverseDocumentFrequency` | the **active scorer's** idf, or `null` when it has none |
| `IsAbsent` | `df == 0`, the one verdict among the measurements |

`InverseDocumentFrequency` is the scorer's own value, not a library-wide convention: BM25 reports
`ln(1 + (N − df + 0.5) / (df + 0.5))`, TF-IDF its smoothed `log((N + 1) / (df + 1)) + 1`, and a
query-likelihood scorer reports nothing at all rather than a number it does not compute. For a
corpus fact that does not depend on which scorer is wired, read `DocumentShare`. The value agrees
with `Explain`'s per-term `InverseDocumentFrequency` for the same term, by test.

The terms are the ones a search would **score**: the query language is parsed, prefixes, fuzzy
atoms and synonyms are resolved against the vocabulary, and prohibited (`-term`) atoms are
excluded — they gate rather than score. Field-scoped atoms (`title:term`) are excluded as well,
because their frequency would be the field's and a `QueryTermStatistic` has no field to name.
A repeated term is described once. On the facade,
`LexiSharpIndex<T>.DescribeQuery` describes the query **as written**, without the fuzzy rewriting
`EnableFuzzy` adds to a search: one term expanded to its vocabulary neighbourhood would answer a
question the caller did not ask.

Over HTTP, the two agent-facing additions are opt-in query-string parameters:

```
GET /search?q=distributed+consensus&stats=true&facets=kind,lang
```

- `stats=true` adds `terms` to the JSON body — one entry per term, in reading order.
- `facets=kind,lang` adds `facets`, the same buckets `SearchWithFacets` returns, counted over the
  whole match set rather than the page. Comma-separated, trimmed, duplicates collapsed, at most
  eight fields (`LexiSharpSearchEndpoint.MaxFacetFields`, a larger request refused with `400`).

Neither changes the ranking or the page. A request that asks for neither gets exactly the payload
it got before the options existed — the properties are omitted, not `null`.

## Query suggestions

Two read-only suggestions sit beside the search API and never mutate the index:

```csharp
var suggestions = index.Suggest("machin lerning");  // "did you mean" multi-word corrections
var completions = index.SuggestTerms("mach");       // prefix autocomplete, highest doc frequency first
```

`QuerySuggester` combines per-word edit-distance candidates with a bounded beam search, ranks
them by edit penalty and term document frequency, and reports the corrected text plus each
`TokenCorrection` with its source offsets. By default only out-of-vocabulary words are corrected;
`QuerySuggestionOptions.Mode = QuerySuggestionMode.Popular` also proposes a known word when a
candidate is at least `PopularFactor` times more frequent. `TermSuggester` uses the index's
ordered prefix range when available and falls back to the vocabulary scan. Both can also be
constructed directly over any `ITextIndex` that implements `IVocabularyIndex`.

## Search tool schema

`LexiSharpIndex<T>.CreateSearchTool()` exposes the index as a JSON-schema-described tool for an
LLM or programmatic tool runner. The input schema is generated from the mapping: facet, filter,
sort and distinct enums come from the metadata fields declared in `SearchToolOptions.Fields`, or
from the `Fields` keys of the indexed documents when no explicit list is given:

```csharp
var tool = index.CreateSearchTool(new SearchToolOptions
{
    Name = "search_docs",
    FieldDescriptions = new Dictionary<string, string> { ["kind"] = "article kind" },
});

string descriptorJson = tool.Schema.ToJson(); // { name, description, inputSchema }
LexiSharpSearchPage<MyDocument> page = tool.Invoke("""
    {
      "query": "neural search",
      "filter": "kind = \"article\" AND year >= 2023",
      "facets": ["kind"],
      "numeric_facets": [{"field": "year", "buckets": 5}],
      "sort": [{"field": "year", "direction": "descending"}],
      "limit": 10
    }
    """);

foreach (var hit in page.Results)
    Console.WriteLine($"{hit.DocumentId}: {hit.Score:0.###}");
```

The tool accepts `query` (required), `limit`, `offset`, `minimum_score`, `highlight`, `filter`,
`facets`, `numeric_facets` (histogram `buckets` or explicit `boundaries`), `sort`
(`field` + `direction` `ascending`/`descending`), `distinct` and `search_after`. Invocation
rejects unknown, duplicate or wrongly typed arguments with a path-qualified `ArgumentException`.
`Invoke` returns the same `LexiSharpSearchPage<TDocument>` as `LexiSharpIndex<T>.SearchPage`
(`Results`, `Buckets`, `NumericBuckets`, `NextCursor`). The schema advertises at most 16 string
facets per call.

The typed facade also exposes the underlying options directly through init properties on
`LexiSharpQueryOptions` (`Filter`, `Sort`, `SearchAfter`, `Distinct`); `SearchPage` returns the
page plus buckets and cursor in one call.

## Query JSON

`QueryRequest` is the JSON-friendly request envelope: raw query text, a filter string or structured
filter tree, sorting, cursor paging, distinct collapsing, string/numeric facets, paging and the
query-syntax flag. `QueryJson` reads and writes it in a versioned, deterministic canonical form;
`ToSearchOptions` converts it, and the `Search`/`SearchWithFacets` extensions on an engine run it
directly:

```csharp
var request = QueryJson.Read("""
    {
      "v": 1,
      "q": "machine -draft",
      "filter": "year >= 2023",
      "where": {
        "kind": "and",
        "operands": [
          { "kind": "comparison", "field": "kind", "op": "=", "value": "article" },
          { "kind": "not", "operand": { "kind": "exists", "field": "draft" } }
        ]
      },
      "sort": [{ "field": "year", "direction": "descending" }, { "field": "kind" }],
      "facets": ["kind"],
      "numericFacets": [
        { "kind": "histogram", "field": "year", "buckets": 5 },
        { "kind": "ranges", "field": "price", "boundaries": [0, 10, 50] }
      ],
      "distinct": "sku",
      "limit": 20,
      "offset": 5
    }
    """);

IReadOnlyList<SearchResult> hits = engine.Search(request);
FacetedSearchResult faceted = ((IFacetedSearchEngine)engine).SearchWithFacets(request);
string canonical = QueryJson.Write(request);
```

The document accepts `v` (required, `1`), `q`, `filter`, `where`, `sort`, `searchAfter`,
`distinct`, `facets`, `numericFacets`, `limit`, `offset` and `parseQuerySyntax`. `where` is a
polymorphic `QueryFilter` tree discriminated by `kind` (`comparison`, `range`, `exists`, `and`,
`or`, `not`); `numericFacets` items are polymorphic `NumericFacetSpec` values discriminated by
`kind` (`histogram` with `buckets`, or `ranges` with `boundaries`). Both are serialized through
`JsonSubTypes.Text.Json`'s AOT source generator. When both `filter` and `where` are present they
combine by AND. Defaults are omitted when written, unknown properties and wrong types are rejected
with the path in the message, and the filter string is normalized through `FilterString`. Reading
a canonical document and writing it back produces the same bytes.

## Span-first API

The text entry points accept `ReadOnlySpan<char>`, so a query already living in a buffer need
not be copied into a `string` first:

```csharp
ReadOnlySpan<char> query = buffer.AsSpan(offset, length);

var parsed = QueryParser.Parse(query, Tokenizer.Default);
IReadOnlyList<SearchResult> hits = engine.Search(query, new SearchOptions(Limit: 10));
FacetedSearchResult page = engine.SearchWithFacets(query, facetFields: ["kind"]);
ScoreExplanation? why = engine.Explain("doc-1", query);
```

When the caller owns the result buffer, `SearchInto` writes the ranked page directly into
it and returns the number of rows written, so the page array is not allocated per query:

```csharp
var page = new SearchResult[10];
int count = engine.SearchInto(query, page, new SearchOptions(Limit: 10));
foreach (var hit in page.AsSpan(0, count))
    Console.WriteLine($"{hit.DocumentId}: {hit.Score:0.###}");
```

The returned rows are identical to `Search`; a page larger than the destination is truncated to
its length. Built-in in-process engines write directly into the buffer, while the default
interface implementation forwards to `Search` and copies, keeping custom engines source-compatible.

Every overload is equivalent to its `string` counterpart. `Tokenizer` runs the same pipeline
directly over the span (SIMD ASCII runs, rune decoding only on the non-ASCII path); other
implementers fall back to the default interface method, which copies the span and forwards. A
`null` literal still binds to the `string` overload, so the span path is null-free.
