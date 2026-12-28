---
title: Documents (OfficeIMO)
nav_order: 20
description: >-
  Extract PDF, Office, email and other documents into LexiSharp chunks through the CLI
  and MCP, using the embedded OfficeIMO.Reader adapter.
---

# Documents with OfficeIMO

Document extraction is a **CLI/MCP feature**, not a separate NuGet package: the
`LexiSharp.Cli` tool embeds a thin adapter over
[OfficeIMO.Reader](https://www.nuget.org/packages/OfficeIMO.Reader.All/) and turns a folder of
documents into `SearchDocument` chunks ready for the same index, store and MCP server as code
and Markdown.

```bash
dotnet tool install -g LexiSharp.Cli
lexisharp search ./knowledge --documents --query "clause de résiliation"
lexisharp segment build ./knowledge --documents
lexisharp segment sync ./knowledge --documents
lexisharp mcp ./knowledge --documents
```

Library consumers who want document extraction in-process use OfficeIMO.Reader directly and map
the extracted chunks to `SearchDocument` with the same provenance fields; `LexiSharp` itself
stays BCL-only with no Office dependency.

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
`MaxTokens` (default 200) and overlap (default 20). The default extension set covers PDF,
Word, Excel, PowerPoint, OpenDocument, RTF, EPUB/MOBI/FB2, iWork, Visio, OneNote, XPS, DjVu,
CHM, email stores and messages, calendars/contacts, HTML/MHTML, CSV/TSV, LaTeX/AsciiDoc/DocBook,
notebooks, subtitles and publisher/project/access files. Plain text, Markdown and source code
stay with the core loaders.

## Store behavior

The `segment` manifest records that the store includes documents, so a later `segment sync`
without the flag keeps extracting them. A store target refuses `--documents` on `search` and
`mcp`: rebuild it with `segment build --documents` instead.

## Limits and failures

- Extraction runs in-process with OfficeIMO's safe-ingestion bounds (input bytes, nesting,
  table rows, chunk counts) and does not launch a process or network client.
- A file that is encrypted, malformed or yields no text is reported as a failure (and on
  stderr from the CLI) instead of aborting the scan.
- Text follows each format's logical order, which is not always the original reading order.
- Scanned images and image-only PDFs are not OCR'd unless the host adds an OCR provider.
- The CLI tool pulls OfficeIMO's parser packages; the core library does not, and the CLI is
  not marked AOT-compatible.
