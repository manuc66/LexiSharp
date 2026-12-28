---
title: Building an inverted index
nav_order: 3
description: >-
  The in-memory inverted index and its statistics, named text fields, tokenization
  and stemming, and binary persistence of a whole corpus.
---

# Building an inverted index

What the core does with your text before anything is ranked: an inverted index over
normalized terms, corpus statistics, optional named fields per document, a configurable
tokenizer, and binary persistence.

- **`InMemoryTextIndex`** — an inverted index with term positions, document frequencies,
  corpus statistics and incremental `Add`/`Remove`, plus a statistics snapshot
  (`GetStatistics`: documents, vocabulary, tokens, average length, vocabulary richness).
- **Named fields** — a document's `TextFields` are indexed as named fields, and the index
  answers per-field term frequency, field length, average field length and field document
  frequency. The **flat** statistics stay the union of every field, so a plain BM25 query
  still finds a term that only occurs in a title, and a single-field document is
  unaffected. See [Multi-field documents](#multi-field-documents).
- **Chunking** — `ITextChunker` cuts loaded documents into citable chunks (your chunker, or the
  shipped sentence-grouping reference), with source spans stamped on each chunk document. See
  [Chunking loaded documents](#chunking-loaded-documents).
- **Configurable tokenizer** — Unicode NFKD normalization and diacritics removal,
  lowercasing, optional stop-word removal, optional n-grams, and a pluggable `IStemmer`
  seam, with `PorterStemmer` (English) and `FrenchStemmer` (French) shipped in the core,
  neither with a dependency, both opt-in. See
  [Tokenizer customization](#tokenizer-customization).
- **Persistence** — `LexiSharp.MessagePack` saves and reloads a whole corpus, tokenizer
  configuration included. See
  [Index persistence](indexing.md#index-persistence-lexisharpmessagepack).

## Multi-field documents

A document is not only one blob of text. Give it named text sections and the index tracks each one
separately, which is what a field-weighted ranking needs:

```csharp
using LexiSharp.Core;
using LexiSharp.Indexing;

var index = new InMemoryTextIndex();

index.Index(new[]
{
    new SearchDocument(
        Id: "1",
        Text: "the article body goes on at some length about indexing",
        TextFields: new Dictionary<string, string>
        {
            ["title"] = "a guide to search ranking",
            ["summary"] = "an introduction",
        }),
});
```

Two views of the same data, and the distinction is the whole design:

| | `TermFrequency` / `DocumentLength` / `DocumentFrequency` | `FieldTermFrequency` / `FieldLength` / `FieldDocumentFrequency` / `FieldTermPositions`, on `IFieldStatisticsIndex` |
|---|---|---|
| Sees | the **union** of every field | one named field |
| Answers | "does this document match, and how long is it" | "how much of the match is in the title" |
| `b` normalizes against | the whole document | the field, against `AverageFieldLength(field)` |

Because the flat view is the union, **a field-only term is still findable**. With the document above,
a plain `new Bm25Scorer()` over `index` matches `ranking` even though it never appears in
`SearchDocument.Text` — no separate index or query path is needed to make a description searchable.
A document with no `TextFields` indexes exactly as before.

```csharp
// The flat view, field-unaware.
index.TermFrequency("1", "ranking");            // 1
index.DocumentLength("1");                      // body + title + summary

// The per-field view, for a field-weighted scorer to be written against.
index.Fields;                                    // ["", "summary", "title"] — default first, then ordinal
index.FieldTermFrequency("1", "title", "guide"); // 1
index.FieldLength("1", "title");                 // title tokens only
index.AverageFieldLength("title");               // over every document declaring that field
index.FieldDocumentFrequency("title", "ranking");
index.FieldTermPositions("1", "title", "guide"); // [the position inside the title's own run]
```

`TextFields.Default` is the empty string — it names the document's main `Text`, and it is the
reserved default field. `Fields` always lists it first, then the named ones in ordinal order, so the
sequence is stable and safe to assert on. A blank (whitespace-only) field name is rejected, since it
could not be told apart from the default.

**A quoted phrase matches inside one field and never bridges two.** Field tokens are indexed after
the main text with a gap, so `"body guide"` cannot match across the boundary while `"a guide"`
still matches inside the title. A phrase scoped to a field (`title:"a guide"`) reads
`FieldTermPositions` instead of the document-wide positions, so a phrase satisfied in the body
cannot stand in for one asked for in the title even when both words also occur in the title.
`FieldTermPositions` has a default implementation that throws `NotSupportedException`: an index
written before the member existed keeps compiling and answering the counts, and a scoped phrase
over it fails by name rather than checking the wrong positions.

**On the typed facade**, `TextFields` defaults to the document's own `SearchDocument.TextFields`
when you index `SearchDocument` directly, and is otherwise yours to set:

```csharp
var index = new LexiSharpIndex<Product>(o =>
{
    o.Id = p => p.Sku;
    o.Text = p => p.Description;
    o.TextFields = p => new Dictionary<string, string> { ["name"] = p.Name };
});

// index.TextIndex is the ITextIndex behind the searches, so a field-aware scorer can be built
// over the very same index instead of a second one you have to keep in step by hand.
```

**What this is not.** The per-field statistics are a capability, not a universal surface: an index
that tracks them implements `IFieldStatisticsIndex`, and a field-weighted scorer
(`Bm25FScorer`) refuses a corpus that does not, by name — `NotSupportedException` naming the
index, not a silent `0`, which would make a field-weighted ranking quietly wrong with no error to
show for it. Only `InMemoryTextIndex` and the index decorators wrapping one
(`ExpansionTextIndex`, `ContextEnrichingIndex`) track fields; the PostgreSQL and ParadeDB backends
implement `ITextSearchEngine` and are unaffected by the `ITextIndex` additions.

**A field present but empty still counts.** A document that declares a title tokenizing to nothing
is included in `AverageFieldLength(title)`, so the average reflects the documents that *have* the
field rather than only the ones that filled it.

**Loading a title from a source.** `MarkdownLoadOptions.TextFieldNames` names the front-matter keys
to promote to text fields, and `LoadedDocument.ToSearchDocument()` carries them through:

```csharp
var documents = MarkdownLoader.LoadDirectory(
    "notes/", new MarkdownLoadOptions { TextFieldNames = ["title"] });
```

It defaults to none, on purpose: front matter is mostly metadata — a date, a status, an author id —
and promoting all of it would make those values match queries. A promoted key is **in addition to**
the document field it already was, so the title stays filterable and facetable *and* becomes
searchable. On the reference corpus this is worth a lot to plain BM25: nDCG@5 goes from **0.8359 to
0.8751**, because before this a markdown document's title was not indexed at all. The committed
golden master was re-recorded in the same change, and `verify` fails loudly without it.

## Context enrichment

A chunk that only says *"the benefit rose 12%"* does not say of which company or which year — and
a search engine only matches the words it is given. `IChunkContextEnricher` is the seam for
rewriting a document's **searchable text before it is indexed** so the corpus that is scored can
carry context the document does not spell out, while the caller's original document stays what
results, highlighting and facets display:

```csharp
using LexiSharp.Core;
using LexiSharp.Indexing;

IChunkContextEnricher enricher = new FieldPrefixContextEnricher(["title", "year"]);

var index = new ContextEnrichingIndex(new InMemoryTextIndex(), enricher);

index.Add(new SearchDocument(
    Id: "1",
    Text: "the benefit rose 12%",
    Fields: new Dictionary<string, string> { ["title"] = "acme annual report", ["year"] = "2024" }));
```

`ContextEnrichingIndex` keeps **two texts per document**. What is *scored* is the enriched text:
the postings, term/document frequencies, document lengths and vocabulary below it all describe
`"acme annual report 2024 the benefit rose 12%"`. What is *displayed* is the caller's original:
`Documents`, `TryGetDocument` and every `SearchResult.Document` carry `"the benefit rose 12%"`
untouched. A search for `acme` reaches the chunk while the result still shows the source text.

The enricher is a consumer-provided seam, like `IEmbeddingProvider` and `ICrossEncoderScorer`:
`FieldPrefixContextEnricher` (above) is the deterministic, model-free case, and a context-injection
LLM is the other one. LexiSharp never runs such a model itself, and `Enrich` is synchronous — a
model-backed implementation blocks on its async work, the same trade-off the PostgreSQL engines
make. Enrichment runs once per `Add`/`Index`, never at search time; a failing enricher fails the
index operation, because indexing the raw text when enrichment was asked for would change what is
scored silently. An enricher that changes the document id is rejected.

On the typed facade, set it on the options:

```csharp
var index = new LexiSharpIndex<Product>(o =>
{
    o.Id = p => p.Sku;
    o.Text = p => p.Description;
    o.ContextEnricher = new FieldPrefixContextEnricher(["tags"]);
});
```

**What this is not.** The enricher itself does not chunk: a `SearchDocument` is the unit of
indexed text, and the enricher rewrites each unit rather than splitting it — chunking is the
separate upstream stage in [Chunking loaded documents](#chunking-loaded-documents), and the two
compose (chunk first, then enrich each chunk). It does not change what is displayed: the
raw document is what highlighting runs over, so a term that exists only in the enriched text is
searchable but not highlighted. And it does not reach the embedding-backed engines
(`PostgresVectorSearchEngine`, the in-memory dense engine), which read `SearchDocument` directly
and do not share the `ITextIndex` this decorator wraps — enriching those corpora is the caller's
job at the embedding call site.

`ContextEnrichingIndex` composes with `ExpansionTextIndex`: wrapping one in the other applies
enrichment first and expansion second, so the expander sees the text the enricher produced.

## Tokenizer customization

```csharp
using LexiSharp.Linguistics;

var tokenizer = new Tokenizer(new TokenizerOptions
{
    RemoveStopWords = true,       // English list, or provide StopWords.Create(...)
    NGramMax = 2,                 // produce unigrams + bigrams
    Stemmer = new PorterStemmer(), // English stemming, shipped; null (default) = no stemming
});
```

`WordJoiners` keeps a configured character inside a word when a word character sits on both
sides, so an identifier like `foo-bar` stays one term instead of becoming `foo` and `bar`. It is
off by default and takes the characters themselves:

```csharp
var tokenizer = new Tokenizer(new TokenizerOptions
{
    WordJoiners = "-_.",   // foo-bar, snake_case and data.worldbank.org stay single terms
});
```

A trailing separator still ends the word (`hello.` tokenizes to `hello`). Use it for identifiers,
version strings and file names. When whether a character joins depends on its neighbours — a comma
joining digits but not letters, a colon the opposite — use `WordSegmentation` instead; `WordJoiners`
is the flat form. The option has been available since **0.7.0** and its cost is not measured: the
boundary scan can no longer take the bulk ASCII skip, so measure throughput if you enable it on a
large index.

`PorterStemmer` implements the frozen Porter algorithm (Porter, 1980) in the core package, with
no dependency: it stems only English, and only the ASCII lowercase terms the tokenizer produces.
It is **opt-in** — `Stemmer` stays `null` by default — because it is English-only (a default
would change terms for every other language) and because a stemmed index can only be reloaded
with the same stemmer. Conformance is pinned against the algorithm author's own reference
vocabulary (23,531 words). Porter describes the algorithm as "slightly inferior to the Snowball
English or Porter2 stemmer", and it over-stems by design (`relate` and `relational` both become
`relat`, `engine` becomes `engin`), so measure it on your own data before turning it on:

| BM25 nDCG@10, `LexiSharp.Eval` | no stemming | `--stem porter` | BEIR BM25 |
|---|---|---|---|
| NFCorpus (323 queries)              | 0.308 | **0.322** | 0.325 |
| SciFact (300 queries)               | 0.662 | **0.687** | 0.665 |
| ArguAna (1406 queries)              | 0.320 | 0.308 | 0.315 |

It helps on two corpora and is mixed on the third (ArguAna: BM25 0.320 → 0.308, QL 0.302 → 0.312),
so it stays opt-in: ArguAna's whole-argument
queries are nearly all content words, the case where over-stemming has most to lose. Full tables
for every config are in
[the eval harness README](https://github.com/manuc66/LexiSharp/blob/main/bench/LexiSharp.Eval/README.md); reproduce with
`dotnet run --project bench/LexiSharp.Eval -- --stem porter`. For another language, implement
`IStemmer` (or take Snowball) and pass it the same way — or use `FrenchStemmer`, below.

### French stemming and stop words

`FrenchStemmer` is the other stemmer shipped in the core, and it takes the same slot:

```csharp
using LexiSharp.Linguistics;

var tokenizer = new Tokenizer(new TokenizerOptions
{
    RemoveStopWords = true,
    StopWords = StopWords.French,
    Stemmer = new FrenchStemmer(),
});
```

It implements the Snowball French algorithm, written from the project's published source
(`algorithms/french.sbl`) and pinned against its published vocabulary: **every one of 21,653
reference words stems to its reference output**, word for word, in `FrenchStemmerTests`. That is
the same standard `PorterStemmer` is held to and is what makes the name honest — a stemmer that
cannot be checked against a reference can only claim to be *a* stemmer.

`StopWords.French` is the 154-word list published with that stemmer, verbatim including its
deliberate omissions: the source leaves `été`, `son`, `est`, `as` and `avions` out because each
is a homonym of an ordinary content word, and dropping them would remove content from an index to
remove function words. It is one list rather than a choice of two, because nothing in this
repository's French measurement depends on the list's size the way `StopWords.EnglishFunction`
does.

Two things worth knowing before enabling either:

- **It is not idempotent.** Stemming the output again can change it — 1843 of the 21653 reference
  outputs are not fixed points of the algorithm (`abréviations` → `abrévi` → `abrev`), because a
  second pass runs rules the first pass put the word within reach of. That is a property of the
  algorithm, not a defect of this implementation, and it is why no idempotency test exists.
- **Its effect on retrieval is not measured here.** No French corpus is part of the evaluation
  harness, so nothing claims an nDCG figure for it. The English numbers above are English
  measurements and say nothing about French — measure it on your own data before turning it on.
  What *is* measured is what the analysis does to the vocabulary, which is a mechanism rather than
  a ranking: over the algorithm's 21,653-word reference vocabulary it folds **21,653 distinct
  words onto 9,926 stems** (−54.2 %), with **3,964 stems shared by more than one word** and the
  largest group holding 29. That is both halves of what stemming can do to a search at once —
  match an inflection to its base form, and conflate two words that are not the same word — and
  which of them dominates is exactly what a retrieval measurement would have to say.

Both are opt-in for the same reason `PorterStemmer` is: a default stemmer would silently change
terms for every corpus that never asked for one, and an index can only be reloaded with the
stemmer that produced it.

### Language support: built in, opt-in, and honest limits

LexiSharp's analyzer is a **Unicode word scanner**, not a language-specific dictionary segmenter.
That is enough for Latin-script retrieval and for reproducing the reference English analysis, and
it is not the same thing as supporting every language. The table is the answer to « do you support
language X? »: it says what is shipped rather than answering yes or no.

| Language / script | What is shipped | What to know |
|---|---|---|
| **English** | Default `Tokenizer` (Unicode words, lowercase, diacritics folded), `PorterStemmer`, `StopWords.English` (default when removal is on), `StopWords.EnglishFunction` (the 33-word reference list), `StopWords.Terrier` (the 733-word Terrier 5.11 list for Terrier comparisons), opt-in possessive strip | The `uax29` configuration plus the published arithmetic reproduces the reference English term count **exactly** (zero-token multiset difference against Lucene 10.5.2 on NFCorpus and SciFact). Stemming is opt-in and corpus-dependent: Porter improves NFCorpus/SciFact and loses on ArguAna (see above). `WordSegmentation.UnicodeWordBoundaries` keeps `.`/`:`/`,` joining conditions that a flat joiner cannot express. |
| **French** | `FrenchStemmer` (Snowball algorithm, pinned on 21,653 words), `StopWords.French` (154 words), same Unicode scanner/folding | Stemming folds 21,653 words onto 9,926 stems, but **no French retrieval corpus is in this repository's harness**; enable it by measurement, not by assumption. |
| **Other Latin-script languages** | Unicode letter/digit scanning, case mapping and diacritic folding (default `FoldDiacritics = true`), `FoldTurkishDottedI` for the Turkish dotted capital I, `IStemmer`/`StopWords.Create` for your own language | No stemmer or stop-word list is shipped beyond English/French. Folding accented spellings raises the folded term's document frequency; measure whether that helps your language. |
| **Chinese / Japanese / Korean** | Unicode-script rules measured against Lucene's `WordBreak` data: Han ideographs and Hiragana as one code point per term, Katakana runs, emoji/combining-mark handling | **No dictionary word segmentation** (no Chinese/Japanese morphological tokenizer). Under `WordSegmentation.UnicodeWordBoundaries` standalone one-code-point terms (symbols, emoji, Han ideographs, Hiragana) are kept regardless of `KeepSingleCharTerms`; that option still filters ordinary one-character word tokens (for example a one-letter tail chunk). Kana/emoji/marks matched the reference on 84 probe strings; a production search in these languages should bring its own segmenter behind `ITokenizer`. |
| **Thai / Lao / Khmer** | Same Unicode scanner (no space-separated default assumptions) | Complex-context word boundaries are **not yet probed** against the reference and no dictionary segmenter ships. Treat as unsupported until measured; bring a segmenter as `ITokenizer`. |
| **Any language** | `LanguageAwareTokenizer` can pick one of two tokenizers per document; `SynonymTokenizer`; `SynonymMap`; `IStemmer`; `NGram` options; `SymbolTerms`/`WordJoiners` | `LanguageAwareTokenizer.FrenchEnglish` is the only built-in language detector and it is a cheap n-gram heuristic, not a language identifier. Markers match as whole words, so « le », « les chats » and sentence-initial function words are classified without relying on surrounding spaces; a long unaccented content word on its own (e.g. `deploiement`) can still fall to the default language, so short queries and Latin-script neighbours remain where detection is least reliable. Prefer an explicit language/script choice or a custom detector when a wrong pick would tokenize the query differently from the index. |

Two ordering facts worth keeping when building a multilingual index:

- **Segmentation precedes normalization** so every emitted `TokenSpan` still addresses the source
  text; `TextHighlighter` highlights the range and reports normalized terms. A normalization step
  that changes token length does not move the span. Strip possessives **before** testing the stop
  list (`it's` must be removed as `it's`, not survive and then become `it`); both switches are in
  `TokenizerOptions`.
- **One index has one tokenizer configuration** (or the `LanguageAwareTokenizer` decorator). An
  index written with one analyzer can only reload with that analyzer; a query tokenized with
  different rules than the document is a different vocabulary, not a ranking comparison.
- **Explicit query language.** `LanguageAwareTokenizer.TokenizerFor("fr")` returns the configured
  French (or default) branch without heuristics, and `SearchOptions.QueryTokenizer` applies that
  tokenizer to one query in `RankedTextSearchEngine` (parsing, literal/span paths, candidate
  estimation and bounds), leaving the index and every other search unchanged. This handles an
  unaccented French query such as `deploiement` without adding marker lists; passing `null` keeps
  the existing heuristic behavior exactly. Decorators that rewrite a query before forwarding it
  keep their own tokenizer.

### Sentences

`SentenceSplitter` reports where each sentence sits in a text, as a `SentenceSpan` with
`Start`/`Length`/`End` and a `Slice` that returns the source characters:

```csharp
using LexiSharp.Linguistics;

foreach (SentenceSpan sentence in SentenceSplitter.Default.Split(abstractText))
    Console.WriteLine(sentence.Slice(abstractText));
```

Spans rather than strings, because the three callers that need sentences also need to know where
they are: a highlight that marks the matching sentence, a snippet that shows the sentence around a
match, and an extractive summary that keeps the source offsets. A string-returning splitter makes
all three search the text again for what they already had.

The rules are conservative in one direction. A terminator (`. ! ? … 。 ！ ？ ؟ । ॥`) followed by
whitespace or the end of the text closes a sentence, and the terminator plus any closing quote or
bracket belongs to it. A period that does not — an abbreviation (`Dr.`, `etc.`), a single-letter
initial (`J. Smith`), a dotted initialism (`U.S.`), a decimal (`3.14`) or a domain name
(`example.com`) — does not split. When two readings are plausible the splitter **does not split**:
an under-split sentence is a coarser snippet, an over-split one is a fragment that reads as broken
text.

The built-in abbreviation list is English and French and is a starting point, not a lexicon;
`SentenceSplitterOptions.Abbreviations` replaces it. Two behaviours follow from the same choice and
are worth knowing before relying on it:

- **A single line break is whitespace, not a boundary.** Hard-wrapped prose and line-oriented logs
  both exist and the two readings conflict; a caller with one sentence per line splits the lines
  first. A blank line is a boundary.
- **A list marker is a sentence end.** `1.` followed by a capital splits; no rule distinguishes it
  from a sentence ending on a number without a lexicon.

The splitter is immutable and safe for concurrent use. It allocates the result list and nothing per
character — the sentences are slices of the caller's text.

### Character n-grams

`CharNGramTokenizer` is a decorator for counting models: it expands every term the wrapped
tokenizer emits into the term itself plus its character n-grams (3–5 by default, each term padded
with a space on both sides so word-edge grams are distinct), so a misspelling still shares most of
its features with the trained form instead of falling out of vocabulary:

```csharp
using LexiSharp.Classification;
using LexiSharp.Linguistics;

var classifier = new NaiveBayesClassifier(new CharNGramTokenizer());
```

Tune it through `CharNGramTokenizerOptions` (`NGramMin`/`NGramMax`, `IncludeOriginalTerm`,
`PadWords`). Two limits are structural. It implements `ITokenizer` and deliberately not
`ISpanTokenizer`: a gram is not a slice of the source at a word position, and overlapping grams
fed to highlighting or phrase matching would corrupt both, so index and search with the unwrapped
tokenizer and wrap only what a classifier counts. And the benefit is model-dependent, measured
rather than assumed: on a 5,000/2,000 split of 20 Newsgroups (subject and body) the wrapping
moved Naive Bayes from 0.680 to 0.707 accuracy clean (124 documents fixed against 69 broken,
McNemar χ² = 15.7) and held it under synthetic typos, while the same wrapping moved the linear
classifier from 0.748 down to 0.720. It also costs several times the tokens, and training and
prediction cost follows. Measure it on your corpus either way.

### Near-duplicate documents

`NearDuplicateDetector` groups documents whose token shingles are near-identical, before they
distort an index's document frequencies or leak across a train/test split:

```csharp
using LexiSharp.Core;

var detector = new NearDuplicateDetector();   // 128 hashes, 3-token shingles, seed 7
IReadOnlyList<NearDuplicateGroup> groups = detector.FindGroups(documents, threshold: 0.8);
```

Each document becomes a set of hashed shingles of consecutive tokens; its MinHash signature keeps
the minimum of 128 seeded hash functions over that set, and `MinHashSignature.EstimateJaccard`
reads the similarity estimate from the agreeing fraction (standard error about
`sqrt(J(1−J)/128)`). `FindGroups` uses LSH bands only to generate candidate pairs and confirms
each one with the **exact** Jaccard similarity of the shingle sets, so the estimate decides
nothing. Groups are transitive — A matching B and B matching C is one group even if A and C do
not match — documents with no tokens never group, and ids must be non-empty and unique. The
permutation coefficients come from a SplitMix64 generator seeded by `MinHashOptions.Seed`, so
signatures are reproducible across runtimes; pass the same `ITokenizer` the documents were
indexed or trained with, because signatures are only comparable within one term space
(`MinHashOptions.Tokenizer`).

## Chunking loaded documents

Retrieval over passages needs the passages first. `ITextChunker` is the seam — the caller cuts,
LexiSharp indexes what it is given — and `DocumentChunking` applies any chunker to loaded
documents, which is the whole folder path in one stage:

```csharp
using LexiSharp.Core;
using LexiSharp.Sources;

ITextChunker chunker = new SentenceTextChunker(budget: 1200);   // or your own

var chunks = DocumentChunking.ToSearchDocuments(
    MarkdownLoader.LoadDirectory("./notes/"), chunker);   // same for TextFileLoader / JsonDocumentsLoader

engine.Index(chunks);   // chunk ids: "notes/a.md#0", "notes/a.md#1", ...
```

Each chunk document carries the source's fields, category and text fields, plus the provenance
that makes a hit citable: `source` (the source document id), `chunk_index`, and `chunk_start` /
`chunk_length` — the chunk's span in the source text, in the same UTF-16 convention as
`SentenceSpan`. A hit therefore answers "which passage, from which file, at which offset" without
a second lookup. Chunking is deliberately a stage over `LoadedDocument` rather than an overload
on each loader, so one helper serves every loader; a caller who already has chunks skips it and
indexes their own documents directly.

**Which implementation LexiSharp takes on its own shoulders.** `SentenceTextChunker` is a
recursive grouper over units the library already splits — paragraphs, then the sentences
`SentenceSplitter` reports in them, then clauses, words and finally characters — into chunks
within a budget (characters by default, or your own measure when one is supplied
(`measure: text => myTokenCounter.Count(text)`, the same seam the packer uses, so a token
budget needs no tokenizer of LexiSharp's)), each chunk a verbatim slice of the source. That is
the whole owned behaviour, chosen because the alternatives each import an owner LexiSharp does
not have: a token-aware chunker would need a tokenizer (whose model's?), a semantic one
embeddings, a PDF parser a format. Three consequences follow and are worth knowing:

- **Chunks never straddle a paragraph boundary, and the budget yields down the hierarchy only
  as far as it must.** A paragraph that fits is its own chunk however small; a larger one is
  grouped by sentences; a sentence larger still falls back to clauses (`, ; :`), then words,
  then a hard character split for one giant word. A pathological single-sentence document
  (logs, legal text) therefore still chunks within budget instead of producing one enormous
  chunk, while ordinary prose never sees below the sentence level.
- **Overlap is opt-in, off by default.** `overlapSentences: 1` re-seeds each sentence-group
  chunk with the previous chunk's last sentence — within the same paragraph only — trading
  duplicated text (index size, and a packer that must not merge it back) against boundary
  recall. The default partition duplicates nothing.
- **Markdown structure is a separate, opt-in chunker.** `MarkdownTextChunker` makes headings
  hard boundaries (a chunk never crosses a section, the heading starts its section's first
  chunk verbatim, lines inside ``` fences are never headings) and delegates the grouping
  inside each section to an inner chunker — `SentenceTextChunker` by default, or yours. It is
  line-based, not a markdown parser: setext headings are not recognized.

The default budget of 1200 (characters, absent a measure) is an unmeasured starting point, not
a recommendation — nothing in this repository's evaluation was measured against it, so tune it
on your own corpus, in characters or in your model's tokens.

**Line and code chunkers.** `LineTextChunker` groups whole consecutive lines up to a character
budget and splits only an overlong line, never cutting a UTF-16 surrogate pair; `CodeTextChunker`
starts a new chunk at lines that look like declarations (C#, Java/Kotlin, JS/TS, Python, Rust,
Go, Ruby/PHP) and falls back to line grouping when it recognizes none. Both preserve verbatim
spans, so citations keep `source`/`chunk_start`/`chunk_length`. The CLI workspace loader uses
`CodeTextChunker` for source files and `MarkdownTextChunker` for Markdown; `MarkdownLoadOptions`
and `TextFileLoadOptions` also expose `ExcludedDirectories` and gitignore-style
`ExcludedPatterns` for skipping build output and local files.

**Bringing your own chunks.** Implement `ITextChunker` — three lines for a paragraph splitter —
and `DocumentChunking` honours it as-is (ids, spans and text all yours; synthesize text instead
of slicing and set `Start = -1` to say so). The helper enforces the contract it documents: a
chunker returning null, a chunk for the wrong document, or a duplicated index is rejected by
name rather than indexed into colliding chunk ids. A caller whose chunks come from another
pipeline entirely (a PDF extractor, a fixed-window producer) needs no chunker at all: index the
chunks as documents, stamp the same `source`/`chunk_*` fields if citations should carry spans,
and packing works on the hits either way
([Packing ranked hits into a context budget](pipelines.md#packing-ranked-hits-into-a-context-budget)).
The context a chunk loses at its boundaries has two mitigations, composable: contextual
enrichment at index time (above), and expanding hits back to their parent at packing time
([Retrieve small, pack big](pipelines.md#retrieve-small-pack-big)).

### Truncation, logs and what to embed in a RAG pipeline

The embedding model is a consumer's: LexiSharp's `IEmbeddingProvider` takes text and returns a
vector, and cannot know the model's token limit or its truncation rule. Two consequences are worth
handling at the boundary where LexiSharp cannot:

- **Check the provider's truncation and choose which end you keep.** Many sentence-embedding
  exports silently keep the first N tokens and discard the tail. That is right for an abstract or
  a product page and wrong for a stack trace or a log line, where the error signature sits at the
  **end**; an over-limit document that loses its tail is indexed as a confident vector for the
  wrong text. Extract the error signature before embedding, summarise a long document first, or
  cut the tail on purpose with your own `ITextChunker`.
- **Do not embed serialised JSON or metadata envelopes.** Keys, IDs, punctuation and numeric flags
  become tokens in the vector; put a document's title/body in the embedded text and keep metadata
  in `Fields`/`Category` so it is a filterable predicate rather than vector noise. Filter with
  `SearchOptions.Filters` (the in-memory vector engine applies predicates before paying the cosine
  scan; PostgreSQL pushes them into SQL), then rank semantically on the surviving candidates.

A tail-preserving chunker is a small implementation behind the existing seam. A single chunk keeps
provenance as a verbatim slice; long logs can return several slices by adapting the same body:

```csharp
using LexiSharp.Core;

public sealed class TailTextChunker(int maxCharacters) : ITextChunker
{
    public string Name => $"tail({maxCharacters})";

    public IReadOnlyList<TextChunk> Chunk(string documentId, string text)
    {
        if (maxCharacters <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCharacters));
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<TextChunk>();

        int start = Math.Max(0, text.Length - maxCharacters);
        return new[] { new TextChunk(documentId, 0, text[start..], start, text.Length - start) };
    }
}
```

This is a seam example, not a shipped semantic chunker: it keeps one tail and does not split it
into windows.

LexiSharp owns the mechanical pieces around that boundary — `ITextChunker` and
`DocumentChunking` with `source`/`chunk_*` provenance, `ContextPacker` under a character or
caller-supplied token budget, `QueryWindowCompressor` to keep only query-relevant windows, and
`ParentExpandingContextPacker` to replace a hit by its parent when the full context matters. It
does not choose a semantic splitter, combine several chunkings of the same document, or merge
overlapping chunks back together: those are the caller's policy. If two chunkings are worth
comparing, index them as two engines (or stamp distinct document ids) and fuse or compare their
pages with `HybridTextSearchEngine`/`BenchmarkComparer` rather than silently overwriting one
view's ids.

## Index persistence (`LexiSharp.MessagePack`)

Save and reload an `InMemoryTextIndex` as compact, LZ4-compressed MessagePack binary —
documents (id, text, fields, category) **and tokenizer configuration**:

```csharp
// install once:  dotnet add package LexiSharp.MessagePack
using LexiSharp.MessagePack;

MessagePackTextIndexPersistence.Save(index, "corpus.bin");
var reloaded = MessagePackTextIndexPersistence.Load("corpus.bin"); // identical statistics, no re-indexing
```

A `Tokenizer` (stop words, n-grams, single-char terms) is reconstructed automatically. A custom
`ITokenizer` is not currently serialized: hand the same implementation to `Load` — a type-name
check protects against rebuilding with the wrong pipeline. Stemmed tokenizers likewise require
the original tokenizer at load time (stemmers are not currently serializable).

The same package persists a sparse engine through `MessagePackSparseIndexPersistence`: the
stored corpus is the documents **plus their learned weights**, so reloading bypasses the model —
only queries need the `ISparseEmbeddingProvider` again:

```csharp
MessagePackSparseIndexPersistence.Save(sparseEngine, "splade.bin");
var reloaded = MessagePackSparseIndexPersistence.Load("splade.bin", mySplade); // exact same search scores
```

### A segmented store: writes over an immutable index

`InMemoryTextIndex` holds the whole corpus in memory and mutates it in place. A search server that
must serve while it writes, or that must restart without re-tokenizing, needs the corpus on disk as
immutable segments — and the writes to land somewhere a reader can still see them. `SegmentedTextIndex`
is that: a directory of segments, a live overlay for the writes, and tombstones for the deletions.

```csharp
using LexiSharp.Indexing;

var store = new SegmentedTextIndex("./corpus");   // opens, or creates an empty store

store.Add(new SearchDocument("42", "the article body goes on about indexing"));
store.Remove("17");                                // a tombstone, not a rewrite

store.Commit();                                    // overlay + tombstones → one segment on disk
```

The page a query serves is the same page `InMemoryTextIndex` serves for the same corpus, bit for bit.
That is the property the whole design rests on, and it is what makes a segment a storage engine rather
than a second answer to the same question.

Four things a caller has to know, and each one is a consequence of a measurement:

- **A deletion removes a document from results and from `Count`, and touches nothing else.** The corpus
  statistics — `StatisticDocumentCount`, `AverageDocumentLength`, `DocumentFrequency` — describe the
  segments as they were written and stay frozen. This is not an oversight: BM25's inverse document
  frequency reads `N` and its length normalisation reads the average, so any statistic a deletion moved
  would move every score on the index. Measured on the same deletions over the same segment, a frozen
  statistic left 0 of 401 scores unchanged and a corrected one moved all 401. A merge is the point at
  which the statistics are rewritten and the scores move with them.
- **A tombstone costs 1.18× a head query at 10 ‰ deleted, and less from there.** The fold tests it per
  posting entry; the tax falls as the deletion rate rises, because a skipped posting is a `Record` the
  accumulator never does. `ShouldMerge()` reports when the count has passed 1 % of the live documents,
  which is where most of that tax sits. A merge of 40,000 documents — 100,000-term vocabulary, 124
  tokens each, writing a 108 MB segment — costs about 0.9 s and 126 MB allocated, so it is a batch
  operation a caller schedules.
- **A write is visible to the very next search, and survives a crash.** Adding a document is a
  tokenization and a dictionary write, not a segment write; an overlay of 1,000 documents reads at
  1.02× the same documents committed into a segment. Every write is also appended to a **write-ahead
  journal** (`journal.wal`, beside the segments) and replayed when the store opens, so a crash loses
  only the entries the flush policy has not forced to the device. `Commit()` is the second, stronger
  point: it writes one segment to a temporary file, **flushes it to the device**, then renames it into
  place. The file's contents therefore cannot be torn by a power loss; the directory entry is not
  fsynced (no portable API), so which of the rename and the cleanup the filesystem keeps is its own
  choice — a crash costs at most the commit, never a corpus of zeros.
- **A commit interrupted between its rename and its cleanup opens the newest generation only.** The
  successor is the flush of everything live at commit time, so the replaced file is a subset of it;
  chaining both would return every shared document twice and bring back the ones the commit deleted.
  A directory left with a temporary segment and no readable generation is **refused**, because opening
  it as a new store would report an empty corpus instead of a lost one — unless the journal holds
  entries, in which case those entries are the corpus and the store replays them. The mapped-mode commit of that
  path is **unverified on Windows**: Windows refuses to delete a file while a mapping is open, and
  every CI job here runs on Ubuntu. On Windows, dispose a mapped store before committing it.
- **Merging returns a new index rather than mutating this one.** A search in flight reads the segments,
  their bases and the length array, and a write between those reads would fold half the old chain and
  half the new one. Swapping the reference an engine holds is the pattern `AtomicEngineReference`
  publishes for exactly this.

The tokenizer must be the one the segments were written with: the dictionary holds normalized terms,
so a lookup is by the normalized form. Mutations are not safe to interleave with a search in flight —
apply them from one thread, the same contract `InMemoryTextIndex` documents.

### One writer, many readers, and refreshing

Opening a store acquires an exclusive cross-process writer lock (`store.lock`). A second open
while that lock is held becomes a **read-only view** automatically: its `IsReadOnly` is true,
reads and `Refresh()` work, and every write or commit throws `InvalidOperationException`. Use
`SegmentedTextIndex.OpenReader(...)` to request a read-only view explicitly even when no writer is
active.

Readers hold a best-effort lease under `.leases/` while open. A commit that replaces the old
segment keeps the previous generation on disk while any reader lease is active, and cleans old
generations on a later commit once the readers have gone (a stale generation is harmless: opening
always reads the newest one). `Refresh()` reloads the newest committed segment and any journal
entries above its marker without reopening the directory:

```csharp
using var reader = SegmentedTextIndex.OpenReader("./corpus");
using var writer = new SegmentedTextIndex("./corpus"); // same directory, one writer

writer.Add(new SearchDocument("doc", "alpha"));
using var committed = writer.Commit();

if (reader.Refresh())
    Assert.True(reader.Contains("doc"));
```

A commit releases its writer lock before returning the new store; the store returned by
`Commit()`/`Merge()` acquires the lock again on its next write, so open readers and discarded
commit results do not hold a directory locked forever.

### How a store opens its segments

A store opens the segments already in its directory in one of two modes, and the choice is a measured
trade rather than a matter of taste:

```csharp
using var store = new SegmentedTextIndex("./corpus", mode: SegmentSourceMode.Mapped);
```

| | `Array` (default) | `Mapped` |
|---|---|---|
| opening, 40 k / 200 k documents | 6425 / 49307 µs | 6644 / 46991 µs |
| search | 1.00× | **1.10-1.14×** |
| heap per open, 40 k / 200 k | 15.3 / 75.9 MB | 3.2 / 15.9 MB |

Opening is at parity — a mapped source does *not* open slower, which corrects an earlier figure taken
on a loaded host. What mapping saves is the segment's own bytes, about 300 a document, and that saving
is what matters once a segment is large enough that its copy into memory stops the store fitting. What
it costs is a multiplier on every query and a lifetime: a mapped store holds a view over a file and
must be disposed, after which it is unusable. An `Array` store holds nothing that needs releasing. The
multiplier above was measured on queries of about a millisecond; on the microsecond tail queries the
[store lane](benchmarks.md#store-lane-store-what-the-deployable-path-costs-per-query) reads **2.0×**
for the same choice, so what mapping costs belongs with the query and not with the mode.

A segment stores the whole document — its id, its text, its metadata fields, its category and its text
fields — so a document reads back as the document that was written.

Each term's postings carry their **positions**, so a phrase or proximity query reads them instead of
re-tokenizing the document: `GetTermPositions` seeks the entry and decodes it. The positions are the
third plane of the posting block, and they cost about 15% of a segment on the measured corpus — against
a segment that is already 72% document text. A segment written before this format is refused by the
reader rather than misread.

The term dictionary also carries, per term, the **largest frequency** and the **smallest document
length** among the documents holding it. They are aggregated by the same pass that sizes the posting
blocks, so they cost two integers per term rather than a second walk. A segment answers them from the
dictionary; the in-memory index computes them with the flat posting copy it already builds for
scoring. A scorer uses the pair to bound its contribution for a query without a second walk of the
postings; the bound is what `UpperBoundScoreNormalizer` divides by, and the same arithmetic is what a
pruned block traversal would compare against its threshold. The pair is conservative rather than exact — its two figures can
come from two different documents — which is what makes it a bound rather than a guess.

### The write-ahead journal

A store opened and written to keeps **one file of what changed** rather than a corpus per write. Opening
it replays those entries over the newest segment, so a process that ends without a commit costs at most
the tail the flush policy has not forced to the device. Opening is a **read**: a corpus replica on a
read-only mount opens, replays and answers queries, and the first write is what asks the directory for
write access.

```csharp
using var store = new SegmentedTextIndex("./corpus");          // journal on, flushed in groups
using var durable = new SegmentedTextIndex("./corpus", journal: new JournalOptions
{
    Flush = JournalFlushPolicy.PerWrite,                       // or OnCommit, or Grouped (default)
    MaxRecords = 100,                                          // grouped: entries per flush
    MaxDelay = TimeSpan.FromMilliseconds(50),                  // grouped: time before a flush
});
```

Three policies, and what a power loss reaches back through:

| policy | what a crash costs | what it costs to write |
|---|---|---|
| `Grouped` (default) | the last `MaxRecords` entries, or `MaxDelay` | one device flush per group |
| `PerWrite` | nothing already returned | a device flush per write |
| `OnCommit` | everything since the last commit | nothing beyond the write itself |

The grouped bound is checked on append and on dispose, so it bounds a **stream** of writes: a writer
that stops stops with its last flushed entry, and `FlushJournal()` closes the window at a cadence of
your own — after a request, before answering a client. `OnCommit` reaches the operating system as each
write happens, which survives a process crash but not a power loss.

Two consequences worth knowing. The segment records the last journal entry it contains, so a replay
stops at what the commit already holds rather than applying a write twice — re-indexing a document is
not idempotent, it tombstones the old ordinal and adds a new one. And a directory holds **one journal
and one writer**: `Commit` and `Merge` return the store that owns the journal, and the store they
replaced refuses further writes. A store opened with `JournalOptions.Disabled` writes no journal and
loses its overlay on a crash before the next commit — the behaviour of a corpus assembled as one batch —
and it **refuses to open** a directory whose journal holds entries it would otherwise have to ignore,
rather than serving a corpus that is missing them.

Each record frames itself with a length, a checksum of that length, its payload and a checksum of the
payload. The two checksums separate the two failures a journal meets. A **torn tail** — the record a
crash interrupted — cannot present a whole frame, so opening reports what it found in
`TruncatedJournalBytes` and the first write cuts the file back to a boundary before appending; the
report is there because the alternative is a store that opens, answers, and is quietly missing the tail
of its last write. A **damaged** record — length or payload that does not match its checksum — makes the
store refuse to open rather than replay an operation it cannot vouch for. The length has its own
checksum because a corrupted length is indistinguishable from an interrupted write by framing alone,
and reading it as a tear would drop every record after it in silence.

The journal grows until a commit truncates it, and opening replays what it holds at about the cost of
adding each document once (58 µs measured); a store that never commits pays that on every open, so the
commit still has a cadence to choose — the journal makes it a choice rather than the only durability
point.

**What an `Add` costs under each policy.** `StoreWriteBenchmarks` prices one `Add` for each policy over
500 documents cut from its own 20,000-document, 124-token, 100,000-term corpus, in a directory of its
own per invocation. The rows write on this host's ext4 root rather than under `/tmp`, which is a tmpfs
here and where a device flush is nearly free. Each row runs in its own process with `--job medium`, so
a row's iterations are not interleaved with another policy's:

| policy | pass 1, mean µs per `Add` | pass 2, mean µs per `Add` | pass 3, mean µs per `Add` |
|---|---:|---:|---:|
| `Disabled` | 81.0 | 39.3 | 43.0 |
| `OnCommit` | 70.9 | 49.4 | 52.6 |
| `Grouped` (default) | 120.5 | 91.7 | 91.4 |
| `PerWrite` | 3224 | 3672 | 3679 |

The three columns are the same command at 20:59, 21:04 and 21:13, on a host shared with other builds,
and they are all here because the disagreement is part of the method: `PerWrite`, which waits on the
device, spans 3.22-3.68 ms (12 %), while the rows that compute span 39-81 µs (`Disabled`, 2.1×),
49-71 µs (`OnCommit`) and 91-121 µs (`Grouped`, 1.3×). The two later passes agree within 10 % on every
row; the first is the outlier, reading 32-106 % higher on the three CPU-bound rows and 12 % lower on
`PerWrite`. What is stable across all three is the ordering and the gap *inside* a pass. `OnCommit` is
within about 10 µs of `Disabled` — the append and the page-cache write, at this row's resolution.
`Grouped` is 39-50 µs above `OnCommit` for five flushes over 500 documents. `PerWrite` is 3.15-3.63 ms
above `OnCommit`.

The journal's own measurement gives a 1 KiB entry at **0.5 µs** appended, **3.1 ms** flushed and
**33 µs** with one flush per hundred entries (3.1 ms / 94), from a journal-level harness without the
store around it. The store-level rows reproduce the flush and the grouping: the grouped run flushes
five times where `PerWrite` flushes five hundred times. They put the grouped cost above what that
figure says: 39-50 µs per `Add`, i.e. 3.9-5.0 ms per flushed group of a hundred records, against
3.15-3.63 ms for the single-record flush the same pass pays. In the two passes that agree, the group
is 3.9-4.2 ms against 3.6 ms. The group's flush carries a hundred records' text rather than one
record's, and these rows do not separate the flush syscall from the bytes it writes back. Read the
33 µs as the journal-level amortised flush and 39-50 µs as what an end-to-end `Add` pays for it.

**Not measured.** Three things these numbers do not cover. **Concurrent writers** — the journal is
single-writer by contract, and a shared append path is a different design, not a tuning of this one. A
**journal long enough for the open scan to matter**: the open reads every record to validate it and
then reads them again to replay them, and a million entries is the size at which that would show; the
largest journal measured here is the 20,000-entry one, whose open took 93 ms. And **device-flush latency
on another disk**: the 3.1 ms strict figure is one NVMe host, and it is the number the grouped default
exists to divide rather than a constant to carry between machines.

```bash
dotnet build bench/LexiSharp.Benchmarks -c Release

for policy in Disabled Grouped OnCommit PerWrite; do
  dotnet bench/LexiSharp.Benchmarks/bin/Release/net10.0/LexiSharp.Benchmarks.dll \
    --filter "*AddWithJournal$policy*" --job medium
done
```

The rows write into `bin/Release/net10.0/journal-bench-*`, deleted by the benchmark's cleanup. Run
them from a checkout on a real filesystem: on this host `/tmp` is a tmpfs, and a flush row measured
there prices a device it never touched.

Not measured by these rows: a device power loss — they flush, and nothing cuts the power; Windows; any
filesystem other than this host's ext4/NVMe; and the replay at open, which the 58 µs above measures and
these rows do not. The 500-document count makes a `Grouped` run five flushes and a `PerWrite`
invocation under two seconds. A longer run would amortise the per-invocation directory and journal
creation over more documents; those are inside the invocation and the rows include them without
separating them.

### The store through the typed facade

`LexiSharpIndex<T>` can be a store instead of an in-memory index, so the same typed API gains
persistence without the caller touching `SegmentedTextIndex`:

```csharp
using var search = new LexiSharpIndex<Article>(o =>
{
    o.Id = a => a.Id;
    o.Text = a => a.Body;
    o.Directory = "./corpus";                 // a SegmentedTextIndex, not an InMemoryTextIndex
    o.Load = id => repository.Get(id);        // id → document, for a store reopened without re-adding
});

search.AddRange(articles);
search.Commit();                              // the pending writes become one segment on disk
```

`Commit()` and `Merge()` each replace the store with a new one and rebuild the search pipeline around
it, because a store returns a new instance rather than mutating the old. `Search` reads the current
pipeline, so it always sees the committed corpus; `Engine` and `TextIndex` report the current instances
too, and a caller that captured either before a commit must read it again. A
`SegmentSourceMode.Mapped` index holds views over its segment files and must be disposed.

Two combinations a store cannot serve, refused rather than silently degraded: an index-time
`TermExpander` (its expansion writes through an in-memory base index, so the terms would never reach
disk), and a field-weighted scorer (a store keeps no per-field statistics — its `TextFields` are
searchable by a plain query but `BM25F` over it would read absent statistics). A reopened store does
not hold the caller's documents, so `Load` maps an id back to a `TDocument`; it defaults to the index's
own document when `TDocument` is `SearchDocument`.


Save and reload an `InMemoryTextIndex` as compact, LZ4-compressed MessagePack binary —
documents (id, text, fields, category) **and** tokenizer configuration:

```csharp
// install once:  dotnet add package LexiSharp.MessagePack
using LexiSharp.MessagePack;

MessagePackTextIndexPersistence.Save(index, "corpus.bin");
var reloaded = MessagePackTextIndexPersistence.Load("corpus.bin"); // identical statistics, no re-indexing
```

A `Tokenizer` (stop words, n-grams, single-char terms) is reconstructed automatically. A custom
`ITokenizer` is not currently serialized: hand the same implementation to `Load` — a type-name
check protects against rebuilding with the wrong pipeline. Stemmed tokenizers likewise require
the original tokenizer at load time (stemmers are not currently serializable).

The same package persists a sparse engine through `MessagePackSparseIndexPersistence`: the
stored corpus is the documents **plus their learned weights**, so reloading bypasses the model —
only queries need the `ISparseEmbeddingProvider` again:

```csharp
MessagePackSparseIndexPersistence.Save(sparseEngine, "splade.bin");
var reloaded = MessagePackSparseIndexPersistence.Load("splade.bin", mySplade); // exact same search scores
```
