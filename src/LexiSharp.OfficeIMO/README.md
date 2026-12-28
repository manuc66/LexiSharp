# LexiSharp.OfficeIMO

Document loader for [LexiSharp](https://www.nuget.org/packages/LexiSharp/), backed by
[OfficeIMO.Reader](https://www.nuget.org/packages/OfficeIMO.Reader.All/): extract PDF, Word,
Excel, PowerPoint, OpenDocument, email, ebook, HTML, CSV and other files from a folder into
chunked `SearchDocument`s ready for the index.

```csharp
using LexiSharp.OfficeIMO;
using LexiSharp.Indexing;
using LexiSharp.Core;

DocumentLoadResult loaded = DocumentLoader.LoadDirectory("./knowledge");

foreach (DocumentReadFailure failure in loaded.Failures)
    Console.Error.WriteLine($"skipped {failure.Path}: {failure.Message}");

var index = new InMemoryTextIndex();
index.Index(loaded.Documents);
```

Each chunk is a `SearchDocument` whose id is `<relative path>#<index>`. Its fields carry
`path`, `source`, `chunk_index`, `chunk_start`, `chunk_length`, `format`, and whichever source
locations the reader recovered (`page`, `sheet`, `range`, `slide`, `heading`). The text is the
reader's hierarchical chunk with section/page context included, bounded by
`DocumentLoadOptions.MaxTokens` (default 200).

The CLI exposes the same loader with `--documents` on `search`, `mcp` and
`segment build|add|sync|watch`:

```bash
lexisharp search ./knowledge --documents --query "clause de résiliation"
lexisharp segment build ./knowledge --documents
lexisharp mcp ./knowledge --documents
```

A file that is encrypted, malformed or yields no text is reported in `Failures` instead of
aborting the folder scan. All reads run in-process with OfficeIMO's safe-ingestion bounds; no
Office installation, network client or external process is used. Scanned images are not OCR'd
unless the host adds an OCR provider. Extraction follows each format's logical order, which is
not always the original reading order; check the source location fields before treating a chunk
as complete evidence.
