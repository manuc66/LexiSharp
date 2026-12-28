---
title: Documents (OfficeIMO)
nav_order: 20
description: >-
  Extract PDF, Office, email and other documents into LexiSharp chunks with
  LexiSharp.OfficeIMO, and serve them from the CLI and MCP with citations.
---

# Documents with OfficeIMO

`LexiSharp.OfficeIMO` is the optional document loader. It wraps
[OfficeIMO.Reader](https://www.nuget.org/packages/OfficeIMO.Reader.All/) and turns a folder of
documents into `SearchDocument` chunks ready for the same index, store and MCP server as code
and Markdown.

```bash
dotnet add package LexiSharp.OfficeIMO
```

```csharp
using LexiSharp.OfficeIMO;
using LexiSharp.Core;
using LexiSharp.Indexing;

DocumentLoadResult loaded = DocumentLoader.LoadDirectory("./knowledge");

foreach (DocumentReadFailure failure in loaded.Failures)
    Console.Error.WriteLine($"skipped {failure.Path}: {failure.Message}");

var index = new InMemoryTextIndex();
index.Index(loaded.Documents);
```

## Chunks and citations

Each chunk's id is `<relative path>#<index>`. Its fields carry:

| Field | Meaning |
|---|---|
| `path`, `source` | relative path of the source file |
| `format` | lower-case extension without the dot (`pdf`, `docx`, `eml`, ...) |
| `chunk_index` | zero-based chunk order in reading order |
| `chunk_start`, `chunk_length` | span in the concatenated extracted text |
| `page` | 1-based PDF page, when known |
| `sheet`, `range` | Excel worksheet and A1 range, when known |
| `slide` | 1-based PowerPoint slide, when known |
| `heading` | heading/outline path, when known |

The text is OfficeIMO's hierarchical chunk, with section/page context included, bounded by
`DocumentLoadOptions.MaxTokens` (default 200) and overlap (default 20). The default extension
set covers PDF, Word, Excel, PowerPoint, OpenDocument, RTF, EPUB/MOBI/FB2, iWork, Visio,
OneNote, XPS, DjVu, CHM, email stores and messages, calendars/contacts, HTML/MHTML, CSV/TSV,
LaTeX/AsciiDoc/DocBook, notebooks, subtitles and publisher/project/access files. Plain
text, Markdown and source code stay with the core loaders.

## CLI and MCP

Pass `--documents` to `search`, `mcp` and the `segment` commands:

```bash
lexisharp search ./knowledge --documents --query "clause de résiliation"
lexisharp segment build ./knowledge --documents
lexisharp segment sync ./knowledge --documents
lexisharp mcp ./knowledge --documents
```

The `segment` manifest records that the store includes documents, so a later `segment sync`
without the flag keeps extracting them. A store target refuses `--documents` on `search` and
`mcp`: rebuild it with `segment build --documents` instead.

## Limits and failures

- Extraction runs in-process with OfficeIMO's safe-ingestion bounds (input bytes, nesting,
  table rows, chunk counts) and does not launch a process or network client.
- A file that is encrypted, malformed or yields no text is reported in `Failures` (and on
  stderr from the CLI) instead of aborting the scan.
- Text follows each format's logical order, which is not always the original reading order.
- Scanned images and image-only PDFs are not OCR'd unless the host adds an OCR provider.
- `LexiSharp.OfficeIMO` pulls OfficeIMO's parser packages and is not marked AOT-compatible.
