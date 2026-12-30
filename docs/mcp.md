# MCP server

LexiSharp ships an MCP server (`lexisharp mcp ...`) built on the official
`ModelContextProtocol` .NET SDK.

This page is a small **conformance contract** (what clients can rely on). The automated checks live in
`tests/LexiSharp.Tests/McpConformanceTests.cs`, `McpServerTests.cs` and `McpHttpTests.cs`.

## Transports

### stdio (default)

`lexisharp mcp [<dir>]` speaks MCP over stdin/stdout (JSON-RPC 2.0, one message per line).

- stdout is reserved for JSON-RPC frames (one JSON object per line). Diagnostics/logs go to stderr.
- One server process per agent; the index lives in that process.
- `initialize` negotiates a supported protocol version; unsupported requested versions fall back to the server default.
- Notifications (no `id` / `notifications/*`) produce no response.
- JSON-RPC errors use standard codes (`-32700` parse, `-32600` invalid request, `-32601` method not found, `-32602` invalid params).

### Streamable HTTP (`--http <url>`)

`lexisharp mcp <dir> --http http://localhost:5178` serves the same tools over MCP **Streamable HTTP**
for several agents sharing one process and one in-memory index.

- The endpoint is `/mcp` by default: `--http http://localhost:5178` serves `http://localhost:5178/mcp`.
  A path in the URL overrides it (`--http http://localhost:5178/agents/mcp` serves `/agents/mcp`).
- Bind host and port come from the URL. The server has **no authentication**: prefer a loopback address
  (`127.0.0.1` / `localhost`) unless the network is trusted, or put an authenticating reverse proxy in front.
- The HTTP transport follows the MCP Streamable HTTP contract: JSON or SSE responses with
  `Accept: application/json, text/event-stream`.
- `--watch` updates the live shared index in place; concurrent tool calls and reload mutations are
  serialized so agents never observe a partially updated index.

## Tools

Exposed (lexical mode, no model): `search`, `context`, `fetch`, `explain`, `facets`, `facet_values`, `stats`.  
With `--model`: also `similar`, and `search`/`context` accept `mode` (`hybrid|lexical|semantic`).

General invariants:
- tool success result: `{ content: [{type:"text",text:...}], structuredContent: {...}, isError: false }`
- tool-level failure (e.g. missing document): `isError: true` with an error payload/text
- invalid arguments / malformed request params: JSON-RPC `-32602`

## Argument validation (expected)

- Unknown structural field names are reported explicitly as `-32602` (not silently ignored): `facets.fields`, `facet_values.field`, `search.sort[].field`, `search.distinct`, `numeric_facets[].field`.
- Invalid structured args (`where`, `sort`, `numeric_facets`, invalid `search_after`, `search_after` without `sort`, strict `parse_query_syntax` error) are reported as `-32602`.
- A metadata filter on a field that is absent from a document is **filter semantics** (the predicate does not match), not a schema error.

## Tool notes

- `search`: returns ranked results; `count == results.length <= top_k`; snippets are bounded by `max_chars`.
- `context`: packs cited passages under `budget`; `used_chars <= budget`; `count == sources.length`; citations/sources refer to known corpus documents.
- `fetch`: returns the document text/metadata; `max_chars` truncates text.
- `explain`: returns lexical term breakdown for the requested document/query.
- `facets` / `facet_values`: count/search values over the lexical match set.
- `stats`: reports corpus/analyzer/model identity.

When changing MCP behavior, update this contract and the conformance tests together.
