# Lurp CLI reference

This is the operational reference for Lurp's command-line interface. For the
product overview, see the [root README](../README.md). For the architecture, see
[ARCHITECTURE.md](ARCHITECTURE.md).

Lurp loads .NET solutions through Roslyn, stores snapshot-bound symbols,
relationships, and source spans in SQLite (`index.db`), and exposes commands
for retrieval, semantic diffing, impact analysis, context capsules,
and annotations.

## Quick Start

```
lurp --mode=index --solution=MySolution.sln --output-dir=./out
```

This creates `./out/index.db` containing all indexed symbols, edges, and source facts.

**Environment variables:** `LURP_SOLUTION_PATH` and `LURP_OUTPUT_DIR` are equivalent to `--solution=` and `--output-dir=`; see [Environment Variables](#environment-variables).

**This document describes the CLI as of <!-- generated:versions -->tool 5.0.0, schema v62, extractor 1.17.0, CLI/MCP contract v13, output schema v10<!-- /generated:versions -->.** Run `lurp --version` to compare.

`--mode=index` always indexes the entire solution named by `--solution=`; there is
no per-project or per-directory scoping flag. To point Lurp at one part of a larger
codebase, index the whole `.sln`/`.slnx` once and then query narrowly (`--mode=search`,
`--mode=context`, etc.). You cannot index a subset up front.

**MCP tool errors** return a result with `isError: true` and a message in `content[0].text`. This covers invalid arguments, snapshot mismatches, missing symbols or documents, and store failures that prevent the tool from running. Messages name plain parameters, as in `document is required.`, and omit the CLI's `ERROR:` prefix. A corrupt `index.db` gives the [unreadable-database message](#schema-version-of-the-database), which names the file and the fix. Unknown tools and malformed requests return JSON-RPC errors. A `tools/call` request whose `params` or `params.arguments` is not a JSON object is malformed and returns error `-32602` (Invalid params); `null` counts as absent. A wrong value inside `arguments` is a tool result with `isError: true`.

## Read-command options

Accepted by the read commands: <!-- generated:modes:read -->`--mode=get-source`, `--mode=outline`, `--mode=get-symbol`, `--mode=search`, `--mode=navigate`, `--mode=impact`, `--mode=query`, `--mode=context`, `--mode=get-annotations`, `--mode=diagnostics`, `--mode=grep` and `--mode=dead-candidates`<!-- /generated:modes:read -->.

<!-- generated:flags:read-options -->
| Argument | Required | Description |
|---|---|---|
| `--output=<summary\|json\|jsonl>` | No | Payload rendering (default: `json`). `summary` is a digest; `jsonl` emits nested records `{"type":"meta","meta":{...}}` followed by one `{"type":"<t>","<t>":{...}}` record per item (see the JSONL record-types table in docs/CLI_REFERENCE.md). `jsonl` is rejected for a whole capsule, whose payload is a single document. |
| `--quiet` | No | Emit only the payload: suppresses the freshness stderr line, and for `--mode=context` prints just the written capsule path instead of the capsule itself. |
| `--freshness=<auto\|hash\|off>` | No | How hard to check that the snapshot still matches the working tree (default: `auto`). `auto` compares file times with the time of the index run that last built or reused the snapshot; `auto` and `hash` also list a new source file or build input under the solution folder (outside `bin`, `obj`, `.git`) that is not in the snapshot and is newer than that run, or that sits in a directory changed after it: a `.cs` file, a file that matches a recorded `<AdditionalFiles>` or analyzer-config pattern, or a file with the extension of a recorded extra input; a recorded extra input that changed after that run is listed too; `hash` also re-hashes every tracked document; `off` skips the check. An unknown value is an error. |
| `--require-fresh` | No | Exit `1` if used with `--freshness=off`. Exit `2` if the check reports `stale` or `unknown`. |
<!-- /generated:flags:read-options -->

`--output=` applies to modes whose payload is a JSON sequence (<!-- generated:modes:output -->`outline`, `search`, `impact`, `query`, `context`, `get-annotations`, `diagnostics`, `grep` and `dead-candidates`<!-- /generated:modes:output -->).
`get-source`, `get-symbol`, and `navigate` emit a single fixed shape — raw source
bytes or one JSON document — so they accept `--freshness=`, `--require-fresh`, and
`--quiet` but reject `--output=`.

**Pagination.** Every paged response carries one `page` object; `lurp_get_source`
carries the envelope for its outline as `outline_page`:
`returned` (units on this page), `total` (or `null` when not computed exactly),
`remaining` (or `null` when `total` is `null`), `next_cursor` and `page_end`.
Pass `page.next_cursor` to `--cursor=` to get the next page. A `null`
`next_cursor` marks the last page, except for `search` over `source` or `all`,
whose overflow reports `page_end` `limit` with a null cursor (see
[`--mode=search`](#--modesearch)). A cursor is opaque: it holds the snapshot ID,
a hash of the request it belongs to and a place in the result, and a request
with other filters or another snapshot rejects it.

**Page size cap.** Every MCP read tool except `lurp_status` caps its compact JSON payload at `max_bytes`: default 40,000 UTF-8 bytes, at most 400,000. The cap applies to both `content[0].text` and `structuredContent`, which carry the same compact JSON. Paged tools fill pages to that cap; `grep`, `diagnostics`, `get-annotations`, `outline`, `diff` and `search` fit their fetched page to it and set `page.page_end` to `size` when the cap cut the page early. `lurp_get_source` and `lurp_get_symbol` cut source at the last whole line within the cap and report a continuation. When the source and the outline of `lurp_get_source` with `outline=true` do not fit together, the requested source keeps up to half of the cap, the outline gets the rest, and source lines take any bytes left over. An outline that is cut sets `outline_page.page_end` to `size`. Pass `outline_page.next_cursor` to `lurp_outline` to get the other declarations. `lurp_context` fits the capsule to `content_budget`; when the reply with its envelope is over `max_bytes`, it assembles the capsule once more at `max_bytes` minus the envelope bytes. A CLI page of `impact`, `query` or `dead-candidates` ends at its item limit or before it passes 40,000 UTF-8 bytes, whichever comes first. The CLI counts the bytes it writes: for `--output=json` the indented document and its line ending, for `--output=jsonl` every record and line ending. `--output=summary` has no byte cap. `page.page_end` says which bound ended the page: `limit`, `size`, `source_cap`, or `truncated` for a search reply whose byte cap dropped results that no cursor can resume.
On the last page, `next_cursor` and `page_end` are `null` (except the search overflow case above). Each page is one complete JSON document
(or one complete JSONL stream). When one item alone does not fit, the page still
carries that item, cut so that it fits:

- An impact page keeps one symbol and removes, in this order, `implementers`
  (`implementers_total` keeps the full count), first-page groups when
  `--include-groups` is given (`groups_truncated` is `true`), semantic causes
  (`semantic_causes_truncated` is `true`) and hop sites (`site_count` keeps the
  full count).
- A dead-candidate page cuts the candidate's `locations[]`. `declaration_count`
  and `declaration_span` keep their full values.

### JSONL record types

Each stream starts with `{"type":"meta","meta":{...}}`. Each item follows on its
own line as `{"type":"<t>","<t>":{...}}`, with the type listed below.

| Mode | First record | Item record |
|---|---|---|
| `search` | `meta` | `result` |
| `grep` | `meta` | `result` |
| `impact` | `meta` | `symbol` |
| `query` | `meta` | `item` |
| `outline` | `meta` | `declaration` |
| `diagnostics` | `meta` | `diagnostic` |
| `get-annotations` | `meta` | `annotation` |
| `dead-candidates` | `meta` | `candidate` |

### Freshness

Freshness is delivered in two tiers, because two payload shapes exist:

- **Every read mode emits a freshness signal**: a stderr line reporting `state` (`fresh`, `stale`, `unknown`) and the `method` used to determine it, plus an exit code. `--require-fresh` exits `2` when the snapshot is not fresh, so a stale read is never presented as a current one.
- **Modes whose payload is JSON additionally embed a `freshness` block** in the payload: `search`, `grep`, `impact`, `query`, `navigate`, `get-symbol --view=metadata`, `outline`, `diagnostics`, `get-annotations`, and `dead-candidates`.
- **Raw-source modes cannot carry a block**: `get-source`, and the `signature`/`body`/`declaration`/`containing-type`/`surrounding` views of `get-symbol`, write source bytes to stdout verbatim by contract (consumers pipe them to files or compilers). Their signal is the stderr line plus the exit code; `--quiet` suppresses the line, never the exit code.

The context capsule has no `freshness` block, because the capsule is also written to a file and must be the same bytes for the same snapshot. Its freshness is the stderr line and the `--require-fresh` exit code. `lurp_context` returns the capsule inside an envelope that carries `freshness`.

An MCP serve session reuses one completed cheap check for ordinary read tools instead of scanning the working tree on every call. The reuse lasts at most one second from the start of the scan. Calls inside that second report the same `checked_at_utc`, state and changed-document list; the first call after it runs a new check. `lurp_diff` reuses the check for its destination snapshot the same way. `lurp_status` and `lurp_refresh` never reuse the cached check: both check at call time (a full `lurp_status` check and its cheap fallback included), and each one clears the cached check, so the next ordinary read scans again. The cache also clears when the session pin moves, when the database file is replaced or its schema version changes, when an index run in the session ends, and when the session closes. CLI reads and the MCP write tools check on every call. Use `lurp_status` (or `lurp_refresh`) when you need an immediate check instead of the possibly up-to-one-second-old evidence an ordinary read may carry; its `checked_at_utc` shows when the check that produced the reported state actually ran.

| Key | Read | `lurp_status` | Mismatch row | Meaning |
|---|---|---|---|---|
| `state` | 1 | 1 | — | Freshness state: `fresh`, `stale`, or `unknown`. |
| `method` | 2 | 2 | — | Check method used (`stat`, `stat+hash`, `full`, or `skipped`). |
| `changed_document_count` | 3 | 6 | — | Total number of changed or missing documents, new source files, and new or changed extra build inputs detected (see `--freshness=`). |
| `changed_documents_sample` | 4 | 7 | — | Capped sample of changed document paths (`null` when `mismatches` carries rows). |
| `changed_documents_sample_truncated` | 5 | 8 | — | Whether `changed_documents_sample` was truncated to the sample cap. |
| `checked_at_utc` | 6 | 5 | — | UTC timestamp when the freshness check ran. |
| `snapshot_id` | 7 | 4 | — | Snapshot id evaluated by the freshness check. |
| `scope` | 8 | 3 | — | Check scope (`documents_only` for cheap read checks, `full` for workspace-loaded checks). |
| `is_fresh` | — | 9 | — | Boolean `true`/`false` for `fresh`/`stale`, or `null` when `state` is `unknown`. |
| `mismatches` | — | 10 | — | Capped list of full-check mismatch objects (`null` when no full check ran). |
| `mismatches_truncated` | — | 11 | — | Whether `mismatches` was truncated to `--max-mismatches` (`null` on cheap checks). |
| `mismatches_total` | — | 12 | — | Total mismatch count from the full check (`null` on cheap checks). |
| `full_check_error` | — | 13 | — | Explanation when a requested full check did not run or failed, otherwise `null`. |
| `kind` | — | — | 1 | Mismatch classification name (`MismatchKind`). |
| `description` | — | — | 2 | Human-readable summary of the mismatch. |
| `document` | — | — | 3 | Affected document path, or `null` when the mismatch is workspace-wide. |
| `detail` | — | — | 4 | Additional mismatch detail (such as hash or version transition), or `null`. |

**Exit codes**

A diagnosed command failure prints one `ERROR:` line to stderr and exits `1`. A required freshness check that reports `stale` or `unknown` exits `2`. A workspace load failure also exits `2`. If the .NET SDK is missing, `--mode=index` and `--mode=status --solution=` print `ERROR: Indexing requires a .NET SDK that can build the target solution. Install a .NET SDK, restore the solution, and retry.` and exit `2`. Read modes need only the .NET runtime. Status with `--solution=` also needs the .NET SDK. An unexpected internal failure prints one line and exits `1`. Set `LURP_DEBUG=1` or use `--verbose` with `--mode=index` to see a full stack trace.

**Null fields:** every CLI `--output=json` and `--output=jsonl` response prints every key of its mode by contract; a key with no value is `null`. A yes/no key is `true` or `false`; it is `null` only when the list or check it describes was not produced. The context capsule and the snapshot manifest are separate documents and omit null keys. MCP responses belong to the flexible LLM presentation layer rather than the strict CLI JSON schema contract (see [VERSIONING.md](../VERSIONING.md)); currently they serialize the same JSON shape, and presentation changes do not require a contract bump.

**Line-number base:** every emitted line number is **1-based**, matching the `--line=<n>` input convention. A line ends at CR, LF, CRLF, NEL (U+0085), LS (U+2028) or PS (U+2029), as in Roslyn; text that ends with a line break has a last, empty line. This covers edge locations (`impact` hops' `source_line`/`source_end_line`, `diff` `edge_location_changed` details) and declaration locations (`context` capsule `locations`).

**Declaration spans.** Outline, navigation, and symbol locations start at the first attached comment or declaration token and end on the line containing the final token. Byte offsets and end columns mark the exclusive end of the span. Outline's `signature_start_line` is the same as `start_line`, while `name_start_line` identifies the declared name. A single field or field-like event includes its type and modifiers. When several variables share a declaration, each owns only its name and initializer. An indexer uses the `this` token for its name. Use the reported line range with `get-source` or use `get-symbol --view=declaration` for the exact span.

**Column-number base:** unlike line numbers, column numbers are **not** converted to 1-based. `diagnostics`' `start_column`/`end_column` are the raw Roslyn `LinePosition.Character` values and are **0-based**. There is no CLI or MCP input that takes a column, so this only affects how you read the output.

**`--include-generated`:** accepted by <!-- generated:modes:include-generated -->`outline`, `get-symbol`, `search`, `navigate`, `query`, `context`, `diagnostics`, `grep` and `dead-candidates`<!-- /generated:modes:include-generated -->. By default, these modes exclude generated code. Lurp marks a document as generated if it is produced by a source generator, if an MSBuild target wrote it into the project's intermediate directory (for example `AssemblyInfo.cs`, `GlobalUsings.g.cs`, gRPC output or Aspire project metadata), if its name matches a case-insensitive pattern (`TemporaryGeneratedFile_*`, `*.designer.cs`, `*.generated.cs`, `*.g.cs`, `*.g.i.cs`, or `*ModelSnapshot.cs`), or if a leading single-line or multi-line comment contains `<auto-generated` or `<autogenerated` (case-sensitive). Pass the flag to include generated code. `--mode=impact` is the exception: it includes generated evidence by default and takes `--exclude-generated` to exclude it instead; its MCP parameter is the negative `exclude_generated`, because omission there means include.

**Synthesized record members:** `query`, `impact` and `context` leave out the members that the compiler writes for a record when they walk edges: `Equals`, `GetHashCode`, `ToString`, `PrintMembers`, `op_Equality`, `op_Inequality`, `{Clone}$` (the `<Clone>$` of a `with` expression) and `EqualityContract`. Each is reachable through its containing type, and `--include-generated` does not change this because it covers generated documents only. `Declares` and `Contains` edges still list them, and naming one as `--symbol` still analyzes it. Other compiler-made symbols, such as the accessors of a positional record property, stay in the results. `outline` has its own rule: it lists only declarations that have source syntax.

**Document-path base:** every `--document=<relative-path>` argument (and the matching MCP `document` property) is relative to the directory containing the `--solution=` file, **not** the repository/git root. When the solution lives in a subdirectory of the repo (e.g. `--solution=eNote/eNote.sln`), a git-root-relative path like `eNote/eNote.Tests/Foo.cs` will not resolve — pass `eNote.Tests/Foo.cs` instead. `get-source`, `context --file=` and `diagnostics --document=` fail with `ERROR: Document '...' not found in snapshot '<id>'.` on a mismatched path. `diagnostics` also accepts a path outside the snapshot when a stored diagnostic names it (`in_snapshot: false`). `diagnostics --project=` (project name) and `dead-candidates --project=` (assembly simple name) fail with `ERROR: Project '...' not found in snapshot '<id>'.` on an unknown name; `dead-candidates --document=` does not error on a mismatch — it's a filter, not a required lookup, so a wrong prefix silently returns `page.total: 0` instead of surfacing the mistake.

Completeness rows use solution-folder-relative paths. A row for a file outside the solution folder can have a `../` prefix. Source-generator output uses a stable document ID under `~generated` in its project directory. A compile item that MSBuild wrote into the project's intermediate directory uses the ID `<project dir>/~generated/<project>/msbuild/obj/<path in the intermediate directory>`. The ID does not contain the cache path, so it is the same on every machine. A compile item under `bin/`, or under `obj/` outside the intermediate directory, is excluded and counted in `excluded_document` rows.

## Modes

Every mode needs a database location: `--output-dir=<path>` (or `LURP_OUTPUT_DIR`), or else `--solution=<path>` (or `LURP_SOLUTION_PATH`), which selects the default cache location (see `--mode=index`). Without one the mode fails. The tables below leave out `--output-dir=`.

A value flag (`--name=`) given more than once is an error. The flags that take a
list may repeat: `--skip-adapter=` and `--affected-project=`.

### `--mode=index`

Index a solution and store facts in the database.

```
--mode=index --solution=<path> [--output-dir=<path>] [options]
```

<!-- generated:flags:index -->
| Argument | Required | Description |
|---|---|---|
| `--solution=<path>` | Yes, or `LURP_SOLUTION_PATH` | Path to the `.sln` or `.slnx` file. |
| `--strategy=<full\|incremental>` | No | `full`: index every document from scratch. `incremental`: re-index changed documents, their reverse-edge closure and type parts; when a document is added, deleted or edited outside member bodies, re-index its project and dependent projects. Default: `full` on first run, `incremental` on subsequent runs. `full` reuses a snapshot with the same id only when a full run built it; `full` is the definition of correctness: use it to recover a known-good index. |
| `--output-json=<path>` | No | Write the selected snapshot manifest as JSON after indexing, including when the run reuses or skips a build. This is a one-way export. |
| `--skip-adapter=<ASP.NET Core\|Dependency Injection\|MediatR\|EF Core\|Serialization\|Test>` | No | Skip a named framework adapter. May be repeated. |
| `--with-analyzers` | No | Run third-party Roslyn analyzer diagnostics during indexing. Off by default; compiler diagnostics always run. |
| `--skip-analyzers` | No | Skip running third-party Roslyn analyzer diagnostics during indexing (this is now the default; compiler diagnostics still run). |
| `--skip-diff` | No | Skip computing and persisting the semantic diff against the previous snapshot. `--mode=diff` still computes the diff live. |
| `--verbose` | No | Emit per-extractor timing lines to stderr. |
| `--force` | No | With `--strategy=full`, re-extract even when the deterministic snapshot id already exists as a completed snapshot. The existing snapshot remains readable until its replacement completes. With `--strategy=incremental` (the default after the first run), rebuild from the previous snapshot when documents change; an unchanged workspace reports no changes and skips the run. With `--strategy=full`, a pinned snapshot is not rebuilt and the run stops with an error. User annotations remain in the workspace when symbols are removed. They appear again when the symbols return. Does not bypass identity computation: an identical workspace produces the same snapshot id. |
<!-- /generated:flags:index -->

`--output-dir=<path>`: directory where `index.db` is stored. When omitted, `--solution=` (or `LURP_SOLUTION_PATH`) resolves the default cache location. See [What Lurp writes](../SECURITY.md#what-lurp-writes) for the path layout.

`--strategy=full` is the definition of correctness for the index; it rebuilds a snapshot that an incremental run built, so it is the recovery mechanism when something looks wrong.

The index summary prints two declaration counters that measure different things. `declarations_extracted_this_run` counts declaration records extracted in this run: a symbol contributes one record per distinct declaration span, so a `partial` type declared in two documents contributes two records, while conditional declarations with an identical span collapse to one. `symbols_in_snapshot` counts the distinct symbols in the snapshot, so a full index reports more extracted records than snapshot symbols when a symbol has more than one distinct span.

Lurp loads projects through MSBuild design-time builds. Those builds regenerate intermediate files, so Lurp redirects them out of the target tree. An index run does not create or change `bin/` or `obj/` files in the target tree, unless the project sets its own intermediate path (the run then reports `intermediate_redirect_not_applied`). By default the database and capsules are written to the same cache folder. If an explicit `--output-dir=` lies inside the solution directory, Lurp warns on stderr and proceeds. [What Lurp writes](../SECURITY.md#what-lurp-writes) lists every path. The guarantee is enforced for the packed tool by `TargetTreeIntegrityTests`, which hashes the fixture tree before and after it runs every CLI mode and every MCP tool, and fails if a CLI mode or an MCP tool did not succeed.

---

### `--mode=get-source`

Retrieve source text for a document.

```
--mode=get-source --document=<relative-path> --output-dir=<path> [--start-line=<n>] [--end-line=<n>] [--context-lines=<n>] [--snapshot=<id>]
```

<!-- generated:flags:get-source -->
| Argument | Required | Description |
|---|---|---|
| `--document=<relative-path>` | Yes | Relative path of the document within the solution. |
| `--start-line=<n>` | No | 1-based start line for line window (inclusive). |
| `--end-line=<n>` | No | 1-based end line for line window (inclusive). |
| `--context-lines=<n>` | No | Lines of context (symmetric expansion), at most 475. Requires `--start-line=` or `--end-line=`. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:get-source -->

Accepts the shared [read-command options](#read-command-options) except `--output=` (the source is written to stdout verbatim, so freshness is signaled on stderr and via `--require-fresh`'s exit code, never as a JSON wrapper). A `--start-line` after the last line is an error; an `--end-line` after the last line is cut to the last line. There is no CLI `--outline` flag for this mode; the MCP tool `lurp_get_source` offers an `outline` parameter instead.

The output is the document text that the index stores, not the file bytes. The index stores each document as UTF-8 without a byte order mark: it removes a UTF-8 byte order mark and converts a UTF-16 file to UTF-8. Line breaks and all other characters stay as in the file. `lurp_get_source` returns the same text.

---

### `--mode=outline`

List declarations in a document with line spans. Linked-file copies of the same span collapse to one row per span, preferring the owning project. Compiler-generated members (record `Equals`, `ToString` and similar) are not listed.

```
--mode=outline --document=<relative-path> --output-dir=<path> [--include-generated] [--limit=<n>] [--cursor=<token>] [--snapshot=<id>]
```

<!-- generated:flags:outline -->
| Argument | Required | Description |
|---|---|---|
| `--document=<relative-path>` | Yes | Relative path of the document within the solution. |
| `--include-generated` | No | Include source-generated declarations. |
| `--limit=<n>` | No | Max declarations per page (default: 100). |
| `--cursor=<token>` | No | Continue from a previous page's `page.next_cursor`. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:outline -->

Also accepts the shared [read-command options](#read-command-options). Output includes `symbol_id`, `kind`, `fully_qualified_name`, `start_line`, `end_line`, `signature_start_line`, `name_start_line`, `is_partial`, `is_generated`, and `page` for pagination. `page.total` is the total across all pages.

---

### `--mode=diagnostics`

List diagnostics captured at index time for the snapshot: compiler diagnostics, plus diagnostics from analyzers referenced by the target project (`Project.AnalyzerReferences`, e.g. built-in SDK analyzers like CA1822) when indexed with `--with-analyzers` (CLI) or `with_analyzers: true` (MCP); third-party analyzers are skipped by default. IDE-only code-style rules (e.g. IDE0005) are not included even when the target project's own build enables them (e.g. `EnforceCodeStyleInBuild` plus an `.editorconfig` severity). Roslyn's build-time compilation additionally gates `IDE0005` behind `GenerateDocumentationFile=true`, independent of anything Lurp does. **For unused-using-directive detection, query the compiler diagnostic instead: `--severity=hidden --id=CS8019`** ("Unnecessary using directive") — Roslyn emits `CS8019` only when the project generates an XML documentation file (`GenerateDocumentationFile=true`), matching the compiler build, so a default project without that setting returns no rows.

```
--mode=diagnostics --output-dir=<path> [--document=] [--project=] [--severity=<level>] [--id=] [--include-generated] [--limit=<n>] [--cursor=<token>] [--snapshot=<id>]
```

<!-- generated:flags:diagnostics -->
| Argument | Required | Description |
|---|---|---|
| `--document=<relative-path>` | No | Filter to diagnostics in this document. A path that is not in the snapshot and has no diagnostics is an error. |
| `--project=<name>` | No | Filter to diagnostics in this project (project name). A name that is not in the snapshot is an error. |
| `--severity=<Hidden\|Info\|Warning\|Error\|all>` | No | Filter by severity: Roslyn `DiagnosticSeverity` names, matched case-insensitively, or `all` for every severity including `Hidden`. When omitted, `Hidden` diagnostics are excluded. Unknown severity values are rejected with an error instead of returning an empty result. |
| `--id=<code>` | No | Filter by diagnostic ID (e.g. `CS8933`). |
| `--limit=<n>` | No | Max diagnostics per page (default: 100). |
| `--cursor=<token>` | No | Continue from a previous page's `page.next_cursor`. |
| `--include-generated` | No | Include diagnostics in files matching generated filename patterns, snapshot documents with a leading `<auto-generated` or `<autogenerated` comment, compile items that MSBuild wrote into a project's intermediate directory, and out-of-snapshot `bin/**` or `obj/**` build outputs. Default excludes them. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:diagnostics -->

Also accepts the shared [read-command options](#read-command-options). The response includes `snapshot_id`, `document`, `project`, `severity`, `id`, `include_generated`, `analyzers_skipped`, `diagnostics` (array with `project_name`, `document_path`, `in_snapshot`, `severity`, `id`, `message`, `start_line`, `start_column`, `end_line`, `end_column`), `page` for pagination, and `freshness`. `page.total` is the total across all pages. Diagnostics reflect compiler and analyzer state at index time, not re-evaluated diagnostics. See the column-number-base note above: `start_column`/`end_column` are 0-based.

An empty `--document=` counts as omitted: it filters nothing and echoes `document` as `null`, so a cursor issued without `--document=` continues a request with `--document=`. On MCP, `include_generated: null` counts as `false` and pairs with cursors issued for `false` or omitted. A non-empty document path keeps its forward-slash normalization on both surfaces.

`in_snapshot` is `true` when the diagnostic's document is one of the documents tracked by the resolved snapshot, `false` when it resolves outside that set (for example a linked file included via project reference but not itself indexed), and `null` when the diagnostic has no source location at all — a compilation-wide diagnostic (e.g. a missing required argument on the compiler invocation) that Roslyn does not attach to any document.

---

### `--mode=get-symbol`

Look up symbol metadata or source by view kind.

The signature ends before the body. A constructor body includes its `base` or `this` initializer. Properties, indexers and custom events include their accessor list and any trailing initializer in the body. Individual accessors have their own ranges. Expression bodies start at `=>`. Field, event and enum initializers start at `=`. The declaration keeps the final semicolon. Bodyless members have no body view. Older snapshots keep their stored ranges.

For a constant field or enum member, the metadata view and MCP symbol lookups include
`metadata.constant_value` when the compiler knows the value. For example,
`const int MaxCount = 4 * 5` returns `20`. Enum members use their underlying
numbers. Characters and strings use JSON strings. Booleans and finite numbers
keep their JSON types. Nonfinite numbers use `"NaN"`, `"Infinity"` or
`"-Infinity"`. A known null appears as JSON `null`. A missing key means the
snapshot has no known constant value. The same rules apply to MCP symbol lookups.

```
--mode=get-symbol --symbol=<id> --view=<kind> --output-dir=<path> [options]
```

<!-- generated:flags:get-symbol -->
| Argument | Required | Description |
|---|---|---|
| `--symbol=<id>` | Yes | The symbol to look up. Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error. |
| `--view=<metadata\|signature\|body\|declaration\|containing-type\|surrounding>` | Yes | What to return. |
| `--context-lines=<n>` | No | Lines of context for `--view=surrounding` (default: 3, at most 475). |
| `--include-generated` | No | Allow resolving a symbol whose declarations are all source-generated, and include generated declarations in source views (`--view=metadata` always lists every declaration with its own `is_generated`). |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:get-symbol -->

Accepts the shared [read-command options](#read-command-options) except `--output=`. `--view=metadata` embeds the `freshness` block in its JSON payload and a `locations` array (lines 1-based) with `declaration_count`. `declaration_count` is scoped to the requested snapshot, so a non-partial type reports `1` however many historical declarations retention still holds; a partial type reports its true multiplicity in that snapshot. The `locations` array has one entry per declaration in the snapshot, each `{ document_path, start_line, start_column, end_line, end_column, is_generated }` (lines 1-based). `--include-generated` decides only whether a symbol whose declarations are all generated resolves. `metadata` is an object with the extractor's snake_case metadata fields (for example `accessibility`, `is_static`, `return_type`). `is_destructor` is `true` on a finalizer and `implements_iserializable` is `true` on a type that implements `System.Runtime.Serialization.ISerializable`, directly or through a base type or interface; `implements_external_member` is `true` on a method, property or event that implements or overrides a member declared outside the solution (for example `IDisposable.Dispose`). Each of these three keys is missing otherwise. The five source views write source bytes verbatim, so their freshness signal is the stderr line plus `--require-fresh`'s exit code. For a primary constructor, `declaration` and `signature` print the parameter list, and `body` fails with `ERROR: Source not found for symbol '<id>' with view 'body'.` because the constructor has no body. `outline` and `navigate` give the type name as its name position.

---

### `--mode=search`

Full-text search over source text and symbols.

```
--mode=search --query=<term> --output-dir=<path> [options]
```

<!-- generated:flags:search -->
| Argument | Required | Description |
|---|---|---|
| `--query=<term>` | Yes | Search term. Symbol search ranks exact simple names, name tokens or prefixes, simple-name substrings, then containing names or fully qualified names, then external types whose simple or fully qualified name equals the term. Within each tier, production symbols sort first, with types ahead of members. `--cursor` continues the ranked list. |
| `--type=<all\|source\|symbol>` | No | Search scope (default: `all`). An unknown value is an error. |
| `--kind=<Type\|Method\|Property\|Field\|Event\|ExternalType>` | No | Filter symbol results by kind (case-insensitive). `ExternalType` is a type outside the solution that the code refers to. An unknown value is an error. |
| `--limit=<n>` | No | Max results per scope (default: 20). |
| `--snippet-tokens=<n>` | No | Tokens in the window around the first match for source snippets (default: 64). The window always holds the whole match. |
| `--cursor=<token>` | No | Continue from a previous page's `page.next_cursor` (`--type=symbol` only). The cursor continues across all symbol match tiers. |
| `--include-generated` | No | Include source-generated symbols. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:search -->

Lurp quotes the query as an FTS5 phrase. This keeps punctuation from acting as
query operators. FTS5 matches the tokens in the phrase. Use [grep](#--modegrep)
for exact punctuation matches in source text.

`page.returned` counts the results on the current page, and `page.total` is
`null` because search does not compute an exact total.

With `--type=all`, the response returns at most `--limit` source results and at most `--limit` symbol results. With `--type=source` or `--type=all`, when a searched scope has more results than the limit returned, `page.page_end` is `limit` and `page.next_cursor` stays `null`; otherwise `page_end` is `null`. Summary output ends its count line with `truncated (more results exist)` in the overflow case. Raise `--limit`, narrow the query, or re-run with `--type=symbol` to page through symbol results with a cursor. Over MCP, when the byte cap cuts a `type=source` or `type=all` page and no cursor can resume it, `page.page_end` is `truncated` and `page.next_cursor` is `null`; raise `max_bytes`, lower `limit`, or use `type=symbol` to page through symbol results.

A type outside the solution that the code refers to (for example in a `catch`, a base list or a `throw`) is a symbol result of kind `ExternalType`, with symbol ID `<docCommentId>|external`. It matches when its simple name or its fully qualified name equals the term, without regard to case, and it always comes after every declared symbol. Pass its ID to [`--mode=query`](#--modequery) to list what refers to it.

A symbol result holds `symbol_id`, `fully_qualified_name`, `kind`, `doc_comment_id`, and the first declaration as `document_path` and `start_line` (both null when the symbol has no declaration in the snapshot). The first declaration is the one with the lowest document path, then start position, among the non-generated declarations, or among all declarations when every declaration is generated. A source result holds the first match in the document text. The `snippet` window uses `--snippet-tokens` tokens (runs of letters and digits) around that match. The window always holds the whole match, even if the match uses more tokens. The `<mark>` and `</mark>` tags surround the match. The `…` character marks a cut end.

Also accepts the shared [read-command options](#read-command-options).

---

### `--mode=grep`

Literal/exact-text search over source content with per-occurrence line numbers.

```
--mode=grep --query=<term> --output-dir=<path> [options]
```

<!-- generated:flags:grep -->
| Argument | Required | Description |
|---|---|---|
| `--query=<term>` | Yes | Exact substring to find. The match is byte-exact, including punctuation and spacing. Case-sensitive by default; pass `--ignore-case` for case-insensitive. |
| `--limit=<n>` | No | Max matches per page (default: 50). |
| `--cursor=<token>` | No | Continue from a previous page's `page.next_cursor`. |
| `--ignore-case` | No | Make the search case-insensitive (default: case-sensitive). |
| `--include-generated` | No | Include source-generated documents. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:grep -->

Also accepts the shared [read-command options](#read-command-options).

Output is JSON with `snapshot_id`, `query`, `ignore_case`, `results` (array of `{ document_path, start_line, start_column, end_line, end_column, line_text }` — lines 1-based, columns 0-based), and `page` (`page.total` is the total matches across every page). Each result is one exact occurrence, ordered by `document_path` then `start_line`/`start_column`, so the same `start_line` can be passed to `get-source --start-line=` or `navigate --file= --line=` to re-resolve the location. Occurrences do not overlap: the search resumes after the end of each match, so `page.total` equals the number of replacements of a replace-all. `--ignore-case` compares the invariant upper case of each character (`OrdinalIgnoreCase`), so non-ASCII letters match.

---

### `--mode=navigate`

Resolve an indexed declaration by file and line.

```
--mode=navigate --file=<path> --line=<n> --output-dir=<path> [options]
```

<!-- generated:flags:navigate -->
| Argument | Required | Description |
|---|---|---|
| `--file=<path>` | Yes | Source file path relative to the solution root. |
| `--line=<n>` | Yes | 1-based line number in the source file. Every emitted line number is 1-based too, so a reported `start_line` feeds straight back into `--line=`. |
| `--include-generated` | No | Include source-generated declarations. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:navigate -->

Accepts the shared [read-command options](#read-command-options) except `--output=`; the JSON payload embeds the `freshness` block.

Returns the innermost declaration whose span intersects the line (equal spans: not compiler-made first, then type, constructor, other member, accessor, then the owning project's document, then symbol id), with the symbol ID, the document path and version, and the exact source span. For its name and kind, pass `target.symbol_id` to `--mode=get-symbol --view=metadata`. The `target` carries both the character offsets (`full_start`/`full_end`/`name_start`/`name_end`, the exact-span contract) and 1-based `start_line`/`end_line`; a reported `start_line` resolves to the same symbol when no other declaration on that line has a smaller span or a better rank; for the other declarations on that line (the parameter properties of a record, the accessors of a property) the answer is the one with the smaller span or the better rank.

When no indexed declaration contains the line (for example a `using` directive, a blank line, or a line after the end of the file), the payload has `target: null` and the exit code is 0, as in `lurp_navigate`. A document that is not in the snapshot is an error (exit 1).

---

### `--mode=diff`

Show semantic changes between two snapshots.

A body or initializer edit produces `body_only_changed` on the member when its semantic signature stays the same. A header comment or spacing change alone produces no such event. A containing type can also change. Editing a constant can independently produce `metadata_changed`. When comparing older unsplit declarations, the differ recovers the body from stored text. If it cannot separate the member, it reports `comparison_unavailable` and counts one skipped comparison.

```
--mode=diff --from-snapshot=<id> --to-snapshot=<id> --output-dir=<path>
```

<!-- generated:flags:diff -->
| Argument | Required | Description |
|---|---|---|
| `--from-snapshot=<id>` | Yes | Base snapshot ID. |
| `--to-snapshot=<id>` | Yes | Target snapshot ID. |
<!-- /generated:flags:diff -->

Output is JSON: `from_snapshot`, `to_snapshot`, `page`, `skipped_comparisons` and `changes[]` (`change_id`, `change_type`, `symbol_id`, `detail`, `created_at_utc`). The fields of `detail` depend on `change_type`: `edge_added` and `edge_removed` carry `source`, `target` and `kind`; `edge_location_changed` carries `source`, `target`, `kind`, `before` and `after` spans; for `attribute_changed`, an absent `attributes` key means an empty list. `--output=` is not accepted.

The CLI requires concrete snapshot IDs. It returns all changes in one response.
MCP `lurp_diff` accepts `"latest"` for either snapshot. It returns up to 100
changes per page by default. Use `limit` to set the page size. Pass
`page.next_cursor` as `cursor` to get the next page.

An MCP session computes the complete diff once for an ordered snapshot pair and
reuses it for the following pages of that pair. The reverse pair is a different
diff and computes on its own. A rebuilt or pruned snapshot, a schema change, or
a session close drops the reused result, so the next request computes again.
Each request still checks that both snapshots are readable and validates
`limit` and `cursor`, and each page still carries a current freshness value.
Cancelling a request stops the computation; no partial result is kept. The CLI
mode computes the diff on each call, as before.

---

### `--mode=impact`

Trace the impact of a changed symbol as a set of reached symbols.

```
--mode=impact --symbol=<id> --output-dir=<path> [options]
```

<!-- generated:flags:impact -->
| Argument | Required | Description |
|---|---|---|
| `--symbol=<id>` | Yes | The symbol to look up. Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error. |
| `--direction=<downstream\|upstream>` | No | Traversal direction (default: `downstream`). `downstream` follows outgoing edges (what the symbol uses); `upstream` follows incoming edges (callers, registrations and routes that reach it). Both directions exclude `Declares`, `Contains` and `TestedBy` by default. Use `--kinds=` to supply a different set. |
| `--kinds=<Inherits\|Implements\|References\|Contains\|Overrides\|Hides\|ExtensionReceiver\|Calls\|MethodGroupRef\|Constructs\|Reads\|Writes\|Returns\|Throws\|Catches\|Declares\|MayDispatchTo\|StaticallyCalls\|RoutesTo\|Registers\|Handles\|MapsTo\|TestedBy\|ReflectionTypeRef\|ReflectionMemberRef\|ReflectionNameCandidate\|ReflectionTargetUnknown>` | No | Comma-separated edge kinds to follow, matched case-insensitively. An unknown kind is rejected with an error. An empty value or an empty item (`Calls,`) is an error. Replaces the default set for the direction (see `--direction=`). |
| `--provenance=<compiler_proved\|framework_derived\|possible\|convention\|name_candidate\|runtime_unknown>` | No | Comma-separated provenance values to follow (e.g. `compiler_proved,framework_derived`). Pass `compiler_proved` to follow only compiler-verified edges: direct interface implementations, virtual/override `MayDispatchTo`, `Calls`, `MethodGroupRef`, `Constructs`, `Implements`, `Inherits`, `Overrides`. Excludes framework-derived DI (`Registers`), the name-candidate and unresolved-reflection edges (`ReflectionNameCandidate`, `ReflectionTargetUnknown`), and inherited-only dispatch edges. `framework_derived` also follows adapter-emitted edges, including middleware `Calls`/`Constructs`. Values are matched case-insensitively; an unknown value is rejected with an error. An empty value or an empty item is an error. |
| `--max-depth=<n>` | No | Maximum traversal depth (default: 3). |
| `--limit=<n>` | No | Most symbols per page (default: 50). A JSON or JSONL page also ends before it passes 40000 bytes. The response carries `page` with `returned`, `total`, `remaining`, `next_cursor` and `page_end`; `page_end` is `limit` or `size`. |
| `--cursor=<token>` | No | Continue from a previous page's `page.next_cursor`. |
| `--exclude-generated` | No | Exclude source-generated symbols and evidence from the traversal. Generated evidence is included by default, so omitting this flag keeps the inclusive result. |
| `--include-groups` | No | Include first-hop groups (at most 50 on the first page) and the group totals in the response. Off by default. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:impact -->

Also accepts the shared [read-command options](#read-command-options).

Every response carries `symbols`: the reached symbols, each with its depth, `shortest_path_count`, a `frontier` flag and a deterministic `witness_path` from the anchor. `witness_path` is `{total_steps, hop_indexes}`: `hop_indexes` names the path's hops, first hop first, as indexes into the page's `hops` table. `hops` lists each hop of the page's witness paths once, keyed by source, target and edge kind, in order of first use. For each hop, `site_count` gives the total number of sites at the edge's highest provenance. `sites` lists up to the first 20 of those sites in source order. With `--include-groups`, `groups` buckets those symbols by the first hop of their witness path, computed over *all* symbols before the page is cut; the first page carries at most 50 groups, and later pages carry none, while `group_count_total` and `groups_truncated` describe the full set. Equal groups sort by the first-hop neighbor id: the target downstream, the source upstream. Without `--include-groups` (the default), `groups`, `group_count_total` and `groups_truncated` are `null` and no group work runs. `semantic_causes` sits at the top level because it depends only on the anchor. `shortest_path_count` counts shortest symbol routes: parallel edges between two symbols (such as `Calls` and `StaticallyCalls` on a static call site) count once.

When an upstream traversal runs, the members of a type anchor are additional starting points at depth zero, whatever the edge-kind set — even when `Declares` is selected; the type's own incoming `Declares` edge then still counts as an ordinary hop to its container. When a downstream traversal excludes `Declares`, the members of a type anchor are likewise depth-zero starting points. A property or event anchor always adds its accessors as depth-zero starting points in both directions, whatever the edge-kind set. A witness can start at one of those points. For property and event accesses, a witness can cross to an accessor body while keeping the recorded endpoints and source location of each edge.

With `--direction=upstream` from an interface, virtual, abstract or override member, the first page also carries `implementers`: every member that implements or overrides the anchor, found by following outgoing `MayDispatchTo` edges to the end, so an override of a virtual implementation is listed too. An accessor anchor lists the implementers of its property or event. Each entry has `symbol_id`, `provenance`, `document` and `line` (1-based); the location is where the mapping is declared, which is the implementing member when it has a recorded mapping site, and otherwise the type whose base list maps the interface to an inherited member. Entries sort by `symbol_id`. `implementers_total` is the full count. When the page is too large, `symbols` shrinks to one first, then `implementers` is cut, so `implementers_total` can be higher than the number of entries. An eligible anchor with no implementer has an empty list. Both fields are absent on later pages, downstream, and for every other anchor; a type lists its implementers in `symbols`, through `Implements` and `Inherits`. `--provenance=`, `--kinds=` and `--max-depth=` do not filter the block, and `--exclude-generated` does.

With `--exclude-generated`, generated evidence cannot seed, bridge or extend the traversal in either direction: a symbol whose declarations are all generated is not admitted at any depth, a generated-only anchor does not resolve, and a mixed relation shows its highest visible site and grade as in [`--mode=context`](#paths-topology-and-section-order). Omitting the flag keeps the inclusive default. Over MCP the same switch is `exclude_generated: true`; omitted, `null` and `false` include. A paging cursor binds the visibility setting that issued it, so a cursor from one setting is rejected under the other.

Top-level fields: `snapshot_id`, `freshness`, `symbol_id`, `direction`, `max_depth`, `frontier_count` (reached symbols at `--max-depth` that have followable edges beyond their witness path), `group_count_total`, `groups_truncated`, `groups` (all three `null` unless `--include-groups`), `semantic_causes`, `semantic_causes_truncated`, `implementers_total` and `implementers` (only on the first upstream page of an eligible member), `page` (`returned`, `total` — reached symbols on all pages, the anchor is not included —, `remaining`, `next_cursor` and `page_end` `limit` or `size`), `hops` and `symbols`. Symbols come in depth order, then symbol ID, and the cursor pages over that order. A cursor from a 1.x or 4.1.0 build is rejected.

`--output=summary` prints a header line, then `symbols: <total> total, <returned> in this page (offset N); <frontier> at max depth`, and with `--include-groups` adds `; <groups> distinct first hop(s)` and one row per group with display names. When the response has `implementers_total`, a line `implementers: <n>` gives that count. The truncation hint follows when a cursor is present. `--output=jsonl` prints one `{"type":"meta","meta":{...}}` record (the response without `symbols`, so with the `hops` table), then one `{"type":"symbol","symbol":{...}}` record per symbol on the page. The summary lists the groups of the first page and the number of first hops that it does not list only when `--include-groups` is given.

---

### `--mode=query`

List an anchor's spans, counts and rows by direction, relation, dispatch route and node filter, without fetching source.

```
--mode=query (--symbol=<id> | --file=<path> --line=<n>) --output-dir=<path> [options]
```

<!-- generated:flags:query -->
| Argument | Required | Description |
|---|---|---|
| `--symbol=<id>` | Yes* | The symbol to look up. Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error. |
| `--file=<path>` | Yes* | Source file path (use with `--line`). |
| `--line=<n>` | Yes* | Line number in the source file. |
| `--direction=<incoming\|outgoing\|both>` | No | Selection direction: `incoming`, `outgoing` or `both`. Omit it for the anchor-only response; any other selection flag requires it. |
| `--relations=<Inherits\|Implements\|References\|Contains\|Overrides\|Hides\|ExtensionReceiver\|Calls\|MethodGroupRef\|Constructs\|Reads\|Writes\|Returns\|Throws\|Catches\|Declares\|MayDispatchTo\|StaticallyCalls\|RoutesTo\|Registers\|Handles\|MapsTo\|TestedBy\|ReflectionTypeRef\|ReflectionMemberRef\|ReflectionNameCandidate\|ReflectionTargetUnknown>` | No | Comma-separated edge kinds to list and count, matched case-insensitively. An unknown kind is rejected with an error. Default: impact traversal kinds except the `StaticallyCalls` dispatch marker (all except `Declares`, `Contains`, `TestedBy` and `StaticallyCalls`). |
| `--dispatch=<direct\|polymorphic>` | No | Comma-separated dispatch routes to keep, matched case-insensitively: `direct` keeps rows with no bridge, `polymorphic` keeps rows reached through a bridge. Default: both. |
| `--projects=<list>` | No | Comma-separated project or assembly names to keep, matched case-insensitively. An unknown name is an error listing the snapshot's projects. |
| `--exclude-tests` | No | Exclude rows whose far symbol belongs to a test project (a project that references a test framework). |
| `--name-contains=<text>` | No | Keep rows whose far symbol simple name contains this text (case-insensitive ordinal). Namespace and containing type names do not match. |
| `--scope=<label>` | No | Document-path prefix filter for mapped context rows and query rows, also recorded on the anchor as its logical scope label (default: the symbol ID on the anchor; no row filter when omitted). |
| `--group-by=<project\|relation\|dispatch_route>` | No | Comma-separated group keys, matched case-insensitively: `project`, `relation` or `dispatch_route`. Groups sort by direction and then the keys in the given order. With it, `--limit` counts groups, each group lists its counts and `rows` is null. |
| `--evidence=<none\|signature\|site_line\|member_body>` | No | Evidence to attach to listed rows: `none`, `signature`, `site_line` or `member_body` (default: `none`). `signature` and `member_body` reuse the get-symbol signature and body views; `site_line` slices the whole source lines of each listed site. |
| `--evidence-name-contains=<text>` | No | List only rows whose far symbol simple name contains this text (case-insensitive ordinal) and attach their evidence. Requires `--evidence=` other than `none`; never changes a count. |
| `--limit=<n>` | No | Most rows per page, or groups per page with `--group-by=` (default: 50, max: 500). |
| `--cursor=<token>` | No | Continue from a previous page's `page.next_cursor`. The cursor is bound to the snapshot, anchor, filters and order. |
| `--include-generated` | No | Include source-generated symbols. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:query -->

\* Either `--symbol` or both `--file` and `--line` must be provided.

Also accepts the shared [read-command options](#read-command-options).

`--symbol=` also accepts a type outside the solution that is the target of a stored relation: its `<docCommentId>|external` ID, its doc-comment ID, its doc-comment ID with an assembly identity that a site stores, or its fully qualified name. A generic type keeps its arity suffix (``System.Collections.Generic.List`1``). A declared symbol always wins over an external type. Such an anchor has `external` `true`, kind `ExternalType`, null `project` and `signature`, no `spans` and `line_count` 0; `external` is omitted for a declared anchor. It supports the anchor-only view and `--direction=incoming`; `outgoing` and `both` are errors. For example, `--symbol=T:System.Exception --direction=incoming --relations=Catches` lists the methods that catch it. Every other mode that takes `--symbol=` rejects an external type with an error that names this query.

Without `--direction=`, the response is the anchor-only view. `anchor` carries `symbol_id`, `fqn`, `kind`, `project`, `signature`, `spans` and `line_count`. `facets` has one row per direction and relation: `direction`, `relation`, `symbols`, `relationships`, `sites`, `exact` and `sites_exact`. `unresolved` reports the visible `runtime_unknown` site rows of `Registers` marker relations (`edges` self-loops and the legacy `runtime:unknown` target) in the registration scope of the anchor: `sites`, `relationships`, `unlocated`, `exact` and `by` rows of `{subject, form, sites}`. `subject` is `anchor` for a seed or its declaring type and `registering_owner` otherwise; `form` comes from `edge_sites.registration_json` (`null` for a site indexed without registration form data). A marker without site rows counts in `unlocated` and makes `exact` false. `unmodeled` lists visible `ReflectionTargetUnknown` site rows from seed sources (`source` `ReflectionTargetUnknown`, `scope` `seed`) and `binding_incompleteness.occurrence_count` for unobservable reasons in the overlapping `anchor_documents` and `caller_projects` scopes (`source` `binding_incompleteness`); each entry carries `sites`, `exact` and the contributing `reasons` (scopes are not summed). Without `--include-generated`, an entry with `source` `generated_excluded` and reason `include_generated_false` counts the distinct sites of the relationships that the scan read and left out because the far symbol or every site is generated, such as calls from Razor files: `scope` `seed` for relationships of the anchor and its members, and `dispatch` for relationships of symbols that the scan reached from there, before the receiver-type check. It covers the requested directions and relations and ignores the node filters. `exact` is false when the scan stopped at a cap or a relationship has no stored site. The relationships of members that are themselves generated are not counted. The counts, facets and their `exact` flags describe the population without generated code. `scan` reports `stop_reason`, `examined_edges`, `pending_edges` and `nodes`; `snapshot_id` and `freshness` are top-level. The walk uses the default query relations (the impact relations without the `StaticallyCalls` marker, which sits next to each `Calls`, `Reads` or `Writes` access and would count it twice) and both direct and polymorphic dispatch. Recursion and edges whose far end is a seed are not rows. Sites come from the same displayed-site rule as impact; `--include-generated` controls generated evidence for facets, markers and unmodeled sites.

With `--direction=`, the response is a selection page. `facets` is `null`; `rows` lists the page and `counts` holds `{symbols, relationships, sites}` rows of `{matched, excluded, shown, shortened, remaining, exact}`. `facets` and `counts` separate the selected population from the rows on the page: `matched` is the filtered population, `excluded` is the rows the dispatch or node filter removed, `shown` is the units in the page window before the evidence-name filter (while `rows` lists that window after the filter), `shortened` counts the rows whose evidence was cut to fit, and `remaining` is the units of the filtered population not yet shown before or on this page. A page ends at `limit` rows (`page.page_end` `limit`), before the 40,000-byte page budget (`size`), or before evidence whose distinct source documents would pass the 4,000,000-byte per-page source cap (`source_cap`); `page.page_end` is `null` on the last page. `page.next_cursor` continues after the last row on the page and is `null` on the last page. `page.total` is `null` when the scan stopped at a cap. The cursor is bound to the snapshot, resolved anchor, direction, relations, dispatch, projects, test filter, name filter, scope filter, evidence name filter, group order and generated setting; a cursor from another query is rejected with an invalid-cursor error. `--relations=` selects edge kinds (`edges.kind`), `--dispatch=` keeps `direct` rows (no bridge) or `polymorphic` rows (at least one bridge), `--scope=` keeps rows whose sites or far-symbol declarations are under that document-path prefix, and `--projects=`, `--exclude-tests` and `--name-contains=` filter the far symbol by assembly simple name, the test-project reference rule, and the simple name from `snapshot_symbols.fqn` and `symbols.symbol_id` respectively. An unknown project name is an error listing the snapshot's projects. A resumed evidence row whose next source line is larger than the byte budget drops that row's evidence; no other row loses its evidence to the budget.

With `--group-by=`, the page unit is a group: `groups` lists the page in group-key order and `rows` is `null`. Each group carries `direction`, the requested keys (`project`, `relation`, `dispatch_route`, null when not requested), `symbols` (distinct far symbols), `relationships` (distinct relationships), `sites` (distinct sites), `exact`, `sites_exact` and `rows` (empty unless `--evidence=` and `--evidence-name-contains=` select rows). A group whose listed rows exceed the page budget or contain a shortened row ends the page on that group; the cursor records the position of the group and of the last listed row inside it, and resumes the remaining rows of that group. The group key is `direction` followed by the requested keys in flag order; `--limit` counts groups. `exact` is false when that direction's scan stopped at a cap, and `sites_exact` is false when `exact` is false or a group relationship is unlocated. `counts` holds the units in the groups shown on the page, and `page.next_cursor` continues after the last group.

Each row carries `direction`, `dispatch_route`, `relation`, `provenance`, `symbol` (`{symbol_id, fqn, kind, project, signature}` from `snapshot_symbols`, `symbols` and `metadata_json.signature`), `relationship_source_id`, `relationship_target_id`, `site_count`, `unlocated`, `sites` (up to 20, 1-based lines), `evidence` and optional `shortened`. A relationship ID that equals `symbol.symbol_id` is omitted, so a missing `relationship_source_id` or `relationship_target_id` means that end is the row's symbol. A direct row carries one of the two; a row through a bridge carries both when neither end is its symbol. A relationship whose far end is a seed is not a row. `dispatch_route` is `direct` when no bridge lies on the row's path, `via_framework` for a `Handles` or `RoutesTo` bridge, `via_contract` for a `MayDispatchTo` bridge whose source member's declaring type has `type_kind` `Interface`, and `via_override` for any other `MayDispatchTo` bridge. A row reachable through several routes takes `via_contract`, then `via_override`, then `via_framework`. Rows sort by direction, route, relation, far symbol ID, relationship source ID and relationship target ID. Sites come from the same displayed-site rule as impact, and an unlocated relationship makes the site count a lower bound.

`--evidence=` selects `none` (default), `signature`, `site_line` or `member_body`. `signature` and `member_body` slice each listed row's far symbol through the same stored view ranges as `get-symbol` (`member_body` adds the body view, or a `body` evidence entry with reason `no_body` when the declaration has no body). `site_line` slices whole source lines for each listed site; a site whose document is absent from `snapshot_documents` gets an evidence entry with reason `document_not_indexed`. Spans are deduplicated across the page by `(document version, byte start, byte end)` and numbered `s1`, `s2`, ... in first-use order in the top-level `sources` table: `{id, document, start_line, end_line, text, ranges}`. Rows reference span IDs in `evidence` entries `{view, source_ids, reason, site}`. `--evidence-name-contains=` narrows the listed rows with the same simple-name rule as `--name-contains=` and never changes a count. When the first row alone does not fit the page budget, its evidence is shortened to the signature plus the first body lines; its source carries `ranges` of delivered and pending line ranges, `shortened` is `true`, and `page.next_cursor` resumes at the pending `(ResumePartIndex, ResumeLine)`. `signature` and `site_line` evidence is not shortened. When the smallest form of the first row is still over the budget, the row keeps its evidence: the CLI returns the page over the budget, and `lurp_query` returns the `max_bytes` size error, which names the bytes that the page needs. Evidence for only the listed rows is loaded, with one span statement per view and one document statement per page.

The caps apply per direction: 20,000 examined edges and 10,000 distinct nodes. When a scan stops, `scan.stop_reason` is `edge_cap` or `node_cap` (edge cap first when both apply), and the affected counts are lower bounds with `exact` or `sites_exact` false. A level with more edges than the edge cap still allows is read in part, in a fixed order (owner, relation and source for incoming; owner, target and relation for outgoing), so the rows are a real prefix and a larger hub does not list fewer rows. After `edge_cap`, `examined_edges` includes the edges read from that level and `pending_edges` counts the edges of that level that were not read; the node cap can still end the rows of that level earlier. After `node_cap`, `pending_edges` is the pre-count of the level that stopped the scan. `lurp_impact` has no scan cap and pages every direct relation of such an anchor with `max_depth` 1.

`--output=summary` prints the anchor, its spans, one line per facet or the matched/excluded/shown counts and one line per group or row, the unresolved count, one line per unmodeled source and the scan stop when one happened. `--output=jsonl` prints the `meta` record (without `rows` or `groups`) and one `item` record per row or group on the page.

---

### `--mode=context`

Assemble a context capsule for a symbol or source location.

```
--mode=context (--symbol=<id> | --file=<path> --line=<n>) --output-dir=<path> [options]
```

<!-- generated:flags:context -->
| Argument | Required | Description |
|---|---|---|
| `--symbol=<id>` | Yes* | The symbol to look up. Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error. |
| `--file=<path>` | Yes* | Source file path (use with `--line`). |
| `--line=<n>` | Yes* | Line number in the source file. |
| `--intent=<inspect\|modify\|diagnose>` | No | Intent hint for assembly (default: `inspect`). |
| `--content-budget=<n>` | No | Byte budget for capsule content: UTF-8 bytes of the compact serialized capsule (default: 24000, or 40000 when the anchor resolves to a type (from `--symbol=` or `--file=`/`--line=`) and `--content-budget=` is omitted; at most 400000). An explicit `--content-budget=` is always honored as-is unless the mandatory capsule metadata is larger, which is a size error naming the measured bytes and the budget. Mapped sections and `relevant_tests` fill round-robin in intent order; a cut section keeps its header, counts and a `continue_with` `lurp_query` request. The anchor is never dropped; its source is cut to at most half the budget only when the lists need the room. |
| `--max-hops=<n>` | No | Maximum graph hops to expand (default: 3). |
| `--scope=<label>` | No | Document-path prefix filter for mapped context rows and query rows, also recorded on the anchor as its logical scope label (default: the symbol ID on the anchor; no row filter when omitted). |
| `--affected-project=<name>` | No | Repeatable. A project affected by the change. May be repeated. |
| `--completeness-detail` | No | Emit per-document `binding_incompleteness` rows. Without it, completeness carries a deterministic reason/project rollup (`binding_incompleteness_summary`) plus the total. |
| `--include-generated` | No | Include source-generated symbols. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
| `--output=<summary\|json>` | No | Payload rendering (default: `json`). `summary` is a digest; `jsonl` is rejected — the payload is a single document. |
<!-- /generated:flags:context -->

\* Either `--symbol` or both `--file` and `--line` must be provided.

Also accepts the shared [read-command options](#read-command-options).

The former tier continuation flags (the tier and tier-limit options and the context cursor, on CLI and MCP) are removed. An old request returns an error naming `continue_with` and `lurp_query`; on MCP a retired parameter returns a tool error with `isError: true`. Each mapped section in a capsule names its own continuation in `continue_with`; pass that ready `lurp_query` request, including its cursor when it has one, to fetch the remaining rows.

Lurp writes the capsule to `<output-dir>/capsule-<sanitized-id>-<hash>.json` and prints it to stdout. Lurp shortens long symbol IDs in the file name. The `--quiet` and `--output=summary` flags change what Lurp prints to stdout.

The suffix uses the first 16 hexadecimal characters of the SHA-256 hash of the capsule request key. The key includes the resolved symbol ID, snapshot ID, intent, effective content budget, maximum hops, scope, sorted unique affected projects, `--include-generated`, and `--completeness-detail`. Equivalent requests for the same symbol and snapshot reuse the same file name.

The top-level JSON records `snapshot_id`, `tool_version`, and `output_schema_version`. Use `status` to check the file's origin. Lurp writes a sibling `.tmp` file and moves it atomically over the target. This keeps the previous file intact if the write fails and prevents readers from seeing a partial file.

#### Paths, topology and section order

`incoming_paths` and `outgoing_paths` hold witness paths, not every simple path. A capsule emits the witness path of each reached symbol that no other emitted path passes through. A path that ends at `--max-hops` with followable edges beyond it carries `truncated: true` and `truncation_reason: "max depth reached"`. For each hop, `site_count` gives the total number of sites at the edge's highest provenance and `sites` lists up to the first 20 in source order. Over the budget, incoming paths are bounded to the first three whole paths, then outgoing paths likewise, then `semantic_causes` to ten, each recorded as `summarized`. Both path directions use the default impact filter, which excludes `Declares`, `Contains` and `TestedBy`. With generated evidence excluded, path traversal uses only visible evidence.

`topology` is `null` on a gap capsule, where no symbol resolved and no topology walk ran; the field stays present. `topology.current` reports the reach before the budget trim: `incoming_symbol_count` and `outgoing_symbol_count`, `incoming_witness_path_count` and `outgoing_witness_path_count`, and `total_hop_count`.

`semantic_causes` lists the anchor's persisted semantic changes in the capsule's snapshot (`from_snapshot_id`, `to_snapshot_id`, `change_type`, `symbol_id`, `detail`) once, at the top level; paths carry none.

The mapped sections are `contracts`, `direct_callees`, `direct_callers`, `registered_implementations` and `surrounding_source`. Each is filled from `GraphQueryEngine` requests:

| Section | Engine request | Evidence |
|---|---|---|
| `contracts` | outgoing `Implements`, `Inherits`, `Overrides`; dispatch `direct`; incoming `MayDispatchTo`; dispatch `polymorphic` | `signature` |
| `direct_callers` | incoming `Calls`, `Constructs`, `MethodGroupRef`, `Reads`, `Writes`; dispatch `direct,polymorphic` (bridges through `MayDispatchTo`, `Handles`, `RoutesTo`) | `site_line` |
| `direct_callees` | outgoing `Calls`, `Constructs`, `MethodGroupRef`, `Reads`, `Writes`, `Throws`, `Catches`; dispatch `direct,polymorphic`; polymorphic rows carry `relationship: "indirect_dispatch_candidate"` | `signature` |
| `registered_implementations` | outgoing `Registers`, `Handles`, `MayDispatchTo` and incoming `Registers`, `Handles`; dispatch `direct,polymorphic`. For a member anchor, also outgoing and incoming `Registers` of its declaring type; dispatch `direct` | `site_line` |
| `surrounding_source` | for a nested type anchor, the enclosing type as anchor with outgoing `Contains`; for a top-level type anchor, the anchor itself with outgoing `Declares`; for a member anchor, its containing type with outgoing `Declares` | `signature` |

Each section is an object with `total`, `exact`, `returned`, `remaining`, `rows`, `sources` and `continue_with`. `total` is the exact row count or `null` when the scan stopped early; `remaining` is `total - returned` or `null`. `rows` are `lurp_query` rows with evidence, and `sources` holds the source spans their evidence references. A `direct_callers` row shows the source lines of each listed site, not the caller's body; to read the bodies, send the section's request to `lurp_query` with `evidence=member_body` and no `cursor`, or name the caller in `lurp_get_symbol`. `direct_callees` leaves out the `StaticallyCalls` dispatch marker, as the `lurp_query` default does, so each access is one row. `continue_with` is a list of ready `lurp_query` requests `{tool, arguments}`; when a section is cut, its arguments carry the anchor, direction, relations, dispatch, evidence, the `scope` filter when one was set, `exclude_tests` when the section excludes tests, and, when the section shows at least one row of that request, a `cursor` that continues after the last shown row and validates in `lurp_query`. With no row shown there is no `cursor`, and the request returns the first page. `registered_implementations` lists only the registrations of the declaring type itself, while the `lurp_query` request on that type also returns the registrations its members make, so that request can return more rows than `remaining`. When the scan stopped early (`exact` is `false`), `continue_with` also holds a `lurp_impact` request for the direct relations of the anchor: it has no scan cap, and it does not apply `scope` or `exclude_tests`. A cursor is bound to the snapshot, anchor, filters and order, so a re-index rejects it.

The capsule-only parts come from the persisted facts and the same request-scoped traversal graph: `anchor`, `topology`, `incoming_paths`, `outgoing_paths`, `semantic_causes`, `constraints`, `likely_change_sites`, `affected_public_surfaces`, `completeness`, `uncertainties`, `suggested_verification` and `relevant_tests`. The former second-degree section is removed; its symbols are the incoming paths of `topology`. `relevant_tests` uses `TestedBy` over the upstream walk to `--max-hops`.

Intent orders the fill of the mapped sections and `relevant_tests`. `inspect` uses `contracts`, `direct_callees`, `direct_callers`, `relevant_tests`, `registered_implementations`, `surrounding_source`; `modify` uses `contracts`, `direct_callers`, `relevant_tests`, `registered_implementations`, `direct_callees`, `surrounding_source`; `diagnose` uses `direct_callers`, `relevant_tests`, `registered_implementations`, `contracts`, `direct_callees`, `surrounding_source`. For a type anchor, `modify` places `surrounding_source` ahead of `direct_callees`: `contracts`, `direct_callers`, `relevant_tests`, `registered_implementations`, `surrounding_source`, `direct_callees`. An explicit `scope` path prefix filters mapped rows to symbols whose sites or declarations are under that path, matching `lurp_query --scope=`; `max_hops`, `include_generated`, `content_budget` and `max_bytes` apply before intent ordering. Rows are added round-robin: in each round every list, in intent order, takes its next row when that row fits. A list whose next row does not fit is closed, and the other lists go on until each is complete or closed. `contracts` shows its outgoing rows before its incoming ones. Evidence spans go through one request-scoped `DeclarationRequestCache`.

#### Capsule byte budget

`content_budget` (CLI `--content-budget=`) is a byte budget: the UTF-8 bytes of the compact serialized capsule (`ContextCapsuleJson.Serialize` with compact options), framing included. The CLI and MCP fit the capsule to the same `content_budget`, so the same request gives the same capsule on both surfaces while the MCP reply fits `max_bytes`. The MCP envelope (`snapshot_id`, `freshness` and `pinned`) does not count against `content_budget`. When the reply is over `max_bytes`, MCP assembles the capsule once more at `max_bytes` minus the envelope bytes, whether `content_budget` was given or omitted. `budget` reports the budget that was used. When `max_bytes` cannot hold the envelope, or the smallest capsule beside it, the call returns the `max_bytes` size error. Defaults are 24000 bytes for a member anchor and 40000 bytes for a type anchor; the value may not exceed 400000 and, over MCP, may not exceed `max_bytes` (default 40000), so a larger `content_budget` needs a larger `max_bytes` in the same call, and a budget smaller than the mandatory capsule metadata is a size error naming the measured bytes and the budget.

The byte unit replaces the former character-based token estimate. To migrate an old `content_budget` value, multiply it by three. The divisor 3 came from measurements on eNoteV2 capsules (whole file, characters per token): OpenAI `o200k_base` 3.82–4.02, OpenAI `cl100k_base` 3.86–4.08, DeepSeek V4.1-Flash and V3 3.17–3.51. Claude was not measured; 3 sits below every measured value, so the old estimate erred large for sizing a context window.

The envelope is reserved first: the anchor, the capsule-only parts at their cut rules, and every section header with its counts and `continue_with`. When the mandatory metadata alone exceeds the budget, the surface returns the size error naming the measured bytes. The anchor source stays whole while every list fits. When a row does not fit and the source takes more than half the budget, measured in JSON-escaped UTF-8 bytes, the source is cut to at most half, `anchor` is recorded as `summarized` and the lists are filled again. When the cut adds no more rows, the capsule keeps the whole source and the first fill, as long as they fit. When the metadata still does not fit with every list empty, the capsule bounds paths and causes, clears optional sections in this order: `inclusion_reasons` (except `omitted_tiers_*`), `affected_public_surfaces`, `likely_change_sites`, `completeness` detail then whole section, `constraints`, `topology`, `semantic_causes`, `outgoing_paths`, `incoming_paths`, `suggested_verification` from its end, `uncertainties` items from the largest group first (headers and counts stay), and the anchor source last. That last cut keeps at least the first line when it fits, and records `anchor` as `budget_exhausted` when it does not. Every cut is recorded in `omitted_tiers`. A section cut ends with `continue_with` and records `budget_exhausted`; a cut `relevant_tests` has no `continue_with` and only records `budget_exhausted`. `suggested_verification` groups entries by test project as before.

#### Reading `omitted_tiers`

`omitted_tiers` carries one terminal record per category, describing the emitted capsule. Reasons:

| Reason | Meaning |
|---|---|
| `empty` | Proved absence. For `surrounding_source`, the absence is of `Contains` children in the enclosing type for a nested type anchor, or of `Declares` members in the anchor or containing type otherwise. |
| `unresolved` | Lurp could not observe the relation. A gap capsule marks every section this way. |
| `unmodeled_construct` | `registered_implementations` is empty because an unmodeled registration form exists. It is not proof that no relation exists. |
| `scan_capped` | The scan stopped at its edge or node cap and every row it found is shown, which can be none. It is not proof that no other relation exists. `affected_public_surfaces` takes this reason when `contracts`, `direct_callers` or `registered_implementations` stopped early. |
| `summarized` | Present but bounded: bounded paths, causes cut to ten, an uncertainty list cut, or a truncated anchor source. |
| `budget_exhausted` | Bounded by budget. With rows present, they are the prefix that fit; with none, the section was fully omitted. |

For contracts, direct callees and surrounding source, Lurp checks binding loss in the anchor documents. For callers, relevant tests, registered implementations and affected public surfaces, it checks the anchor project and all projects that reference it directly or transitively. If the binding reader is unavailable, absence is `unresolved` in either scope.

A cut mapped section is recovered with its `continue_with` `lurp_query` request, following `page.next_cursor`. `inclusion_reasons["omitted_tiers_budget_exhausted"]` states this in surface-neutral terms. Sections that no continuation serves name a larger content budget. A section with `exact` `false` is recovered in full with its `lurp_impact` request, and `inclusion_reasons["omitted_tiers_scan_capped"]` states this whether the section is recorded as `scan_capped` or `budget_exhausted`. A section only shortened to fit states that it was shortened rather than dropped.

A missing section is not the same as an empty one. When the budget drops `completeness`, it is omitted from the JSON entirely rather than serialized with zeroed counts; `topology` serializes as JSON `null`. The corresponding `omitted_tiers` record is the authority.

#### Regeneration is bounded by snapshot retention

A capsule is byte-for-byte regenerable from the snapshot it was built against,
but only while that snapshot is retained: `--mode=index` prunes to the 3 newest
complete snapshots. Once the source snapshot is pruned, the artifact can no
longer be reproduced or re-verified against the store. A snapshot pinned via
[`--mode=pin-snapshot`](#--modepin-snapshot) is excluded from pruning
regardless of recency, so pinning a snapshot also extends how long any capsule
built against it stays reproducible.

---

### `--mode=status`

Show the current database status.

```
--mode=status --output-dir=<path> [options]
```

<!-- generated:flags:status -->
| Argument | Required | Description |
|---|---|---|
| `--solution=<path>` | No | If provided, it must be an existing file; compares the current workspace against the latest snapshot. Every flag is checked before the database is read. |
| `--detail=<documents\|references\|completeness\|all>` | No | Comma-separated sections to expand in `--json` output: `documents` restores the per-document version map and the per-project document paths, `references` the full metadata reference identities, `completeness` the per-document binding-incompleteness rows. Each is summarized by default; `all` expands every section. Unknown values are an error. |
| `--json` | No | Emit structured JSON instead of plain text. Back-compat alias for `--output=json`. |
| `--output=<summary\|json>` | No | Payload rendering (default: `summary` when neither flag is given). `jsonl` is rejected — the payload is a single document. |
| `--max-mismatches=<n>` | No | Cap on the `mismatches` list in `--json` output (default: 50; positive integer). |
<!-- /generated:flags:status -->

When the latest snapshot failed, `latest_failure` has `snapshot_id`, `reason_code`, `message` and `created_at_utc`; when no snapshot failed, the key is `null` in every branch, the never-indexed branches included. The text output prints a `Latest failed index:` line when a snapshot failed. A failed snapshot is not reported when a later index run succeeded (the selected latest snapshot was selected at or after it).

`status` never migrates the database. When the database schema version is not the one this build needs, `status` still exits 0: the text output prints both versions and the `--mode=index` hint, and `--json` returns the same key set with `schema_version_expected`, `schema_version_mismatch` and `schema_version_note` (`indexed` and `latest_failure` are `null`; see [Schema version of the database](#schema-version-of-the-database)). When `index.db` is corrupt, `status` fails like every other mode: it prints the unreadable-database message and exits 1.

`status --json` prints the same keys in every branch; a key with no value in a branch is `null` (`indexed` is `null` in the schema-mismatch branch, `false` when not indexed, and `true` when indexed; `schema_version_mismatch` is `true` in the schema-mismatch branch, `null` when no database exists, and `false` otherwise; `freshness_checked` is `true` only when checked against a workspace; `latest_failure` is `null` in the schema-mismatch branch).

Without `--detail=documents` (or `all`), the manifest summarizes both document
maps: `document_count` replaces `document_versions`, `project_document_counts`
(project name to document count) replaces `project_documents`, and
`documents_note` names the flag that restores both maps. In MCP, `lurp_status`
with `sections=documents` (or `all`) restores them. The paths in `project_documents`
are relative to the solution folder, so a file outside the solution folder (for example a compile
input from a NuGet package cache) has a path that starts with parent-directory segments.

The manifest always carries a completeness block (`binding_incompleteness_summary`
plus `binding_incompleteness_total`); `--detail=completeness` (or `all`) adds the
per-document `binding_incompleteness` rows. An `extractor_failure` row carries
`detail`, the failed stages with the assembly identity, and its summary entry
carries `stages`, the distinct descriptors. In MCP, `lurp_status` with
`sections=completeness` also adds those rows. See [MCP server](#mcp-server---modeserve)
for the accepted `sections` values.

Batch document freshness — checking a specific list of documents against the
snapshot, the MCP `lurp_status` `documents`, `projects` and `max_bytes`
parameters — has **no CLI equivalent**: `--documents=` is not a flag of
`--mode=status` (and would be rejected as unknown). To check one document from the CLI, read its freshness via
a read mode's stderr line / `--require-fresh` exit code instead.

---

### `--mode=timings`

Show step-by-step timing data for a snapshot.

Without `index.db` it fails with exit 1 and `ERROR: Index database not found at <path>`,
and a database whose pin points at an incomplete snapshot prints the usual `WARNING:`
line on stderr.

```
--mode=timings --output-dir=<path> [options]
```

<!-- generated:flags:timings -->
| Argument | Required | Description |
|---|---|---|
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
| `--json` | No | Emit structured JSON instead of plain text. |
<!-- /generated:flags:timings -->

`--json` always prints `snapshot_id`, `total_ms`, `steps` and `metrics`; with no timing rows `total_ms` is 0 and `steps` is empty. `total_ms` and `percent` are computed from timing rows only. `peak_working_set_bytes` is the exact peak working set of the Lurp process; `peak_working_set_mb` is the same value rounded up to a whole MiB. Both cover the Lurp process only; MSBuild BuildHost child processes are not counted. Text output prints a Metrics section below the table. The MCP `lurp_timings` tool returns the same `metrics` object for the session-pinned snapshot.

---

### `--mode=annotate`

Attach a user-authored annotation to a symbol.

```
--mode=annotate --symbol=<id> --annotation-kind=<kind> --value=<text> --output-dir=<path> [options]
```

<!-- generated:flags:annotate -->
| Argument | Required | Description |
|---|---|---|
| `--symbol=<id>` | Yes | The symbol to look up. Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error. |
| `--annotation-kind=<kind>` | Yes | Annotation kind. |
| `--value=<text>` | Yes | Annotation value. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:annotate -->

User annotations belong to the workspace and survive indexing and snapshot pruning. A snapshot shows a user annotation when it contains the symbol. The annotation appears again if the symbol returns. Extractor-derived annotations belong to a snapshot.

---

### `--mode=get-annotations`

Retrieve annotations by symbol, document, or snapshot (with kind filtering and keyset pagination).

```
--mode=get-annotations [--symbol=<id> | --document=<path>] --output-dir=<path> [--kind=<kind>] [--limit=<n>] [--cursor=<token>] [options]
```

<!-- generated:flags:get-annotations -->
| Argument | Required | Description |
|---|---|---|
| `--symbol=<id>` | No | The symbol to look up. Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error. Mutually exclusive with `--document=`. |
| `--document=<relative-path>` | No | Relative path of the document within the solution. Returns the annotations whose `document_path` is that document and the annotations of every symbol declared in it, user annotations included. Mutually exclusive with `--symbol=`. |
| `--kind=<kind>` | No | Filter to one annotation kind. |
| `--limit=<n>` | No | Max annotations per page (default: 100; positive integer). |
| `--cursor=<token>` | No | Continue from a previous page's `page.next_cursor`. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:get-annotations -->

Accepts the shared [read-command options](#read-command-options). `--symbol=` and
`--document=` are enforced as mutually exclusive. `--document=` returns the annotations
whose `document_path` is that document and the annotations of every symbol that has a
declaration in it, user annotations included. With neither, all annotations in the
snapshot are returned.

The JSON payload is `{ snapshot_id, symbol_id, document, kind, annotations,
page, freshness }`; each annotation is `{ annotation_id, symbol_id,
kind, value, document_path }`. `page.total` is the total across all pages. When more results remain than
fit on the page, `--output=summary` prints
`-- <shown>/<total> annotation(s); more available (--cursor)`. `--cursor` tokens
are snapshot-scoped continuation tokens, not raw offsets. Each annotation has an `annotation_id` for `--mode=retract-annotation`.

---

### `--mode=retract-annotation`

Retract one annotation by its ID. A user annotation is removed from the workspace and all snapshots. An extractor annotation is removed from the selected snapshot only.

```
--mode=retract-annotation --annotation-id=<n> --output-dir=<path> [--snapshot=<id>]
```

<!-- generated:flags:retract-annotation -->
| Argument | Required | Description |
|---|---|---|
| `--annotation-id=<n>` | Yes | Annotation ID from `get-annotations` (positive integer). |
| `--snapshot=<id>` | No | Snapshot to act on (default: latest, or the pinned snapshot when one is set). User notes are removed from the workspace. Extractor annotations are removed from this snapshot only. |
<!-- /generated:flags:retract-annotation -->

JSON output is `{ status:"ok", snapshot_id, annotation_id, retracted:true }`. On no such row in that snapshot the mode exits 1 with `ERROR: annotation_id <n> not found in snapshot '<id>'.` Use `--snapshot=` explicitly when you have more than one snapshot pinned.

---

### `--mode=dead-candidates`

List dead-code candidates: symbols with no incoming LIVE edge after suppression-ladder filtering.

```
--mode=dead-candidates --output-dir=<path> [--project=<name>] [--document=<path>] [--kind=<Type|Method|Property|Field|Event>] [--status=<proved_dead|uncertain_dead|unresolved|uncertain>] [--limit=<n>] [--cursor=<token>] [--snapshot=<id>] [--include-public] [--include-generated] [--include-tests]
```

<!-- generated:flags:dead-candidates -->
| Argument | Required | Description |
|---|---|---|
| `--project=<name>` | No | Filter to this project (assembly simple name, e.g. `eNote.API`). A name that is not in the snapshot is an error. |
| `--document=<relative-path>` | No | Filter to symbols declared in this document (forward-slash, relative to the solution root, not the repo root). |
| `--kind=<Type\|Method\|Property\|Field\|Event>` | No | Filter by symbol kind (case-insensitive). |
| `--status=<proved_dead\|uncertain_dead\|unresolved\|uncertain>` | No | Filter dead candidates by status (case-insensitive). An unknown value is an error. `dead_count`, `uncertain_count`, `unresolved_count` and `page.total` then count only that status. |
| `--limit=<n>` | No | Max dead candidates per page (default: 50, max: 200). A JSON or JSONL page also ends before it passes 40000 bytes; `page.page_end` says which bound ended it. |
| `--cursor=<token>` | No | Continue from a previous page's `page.next_cursor`. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
| `--include-public` | No | Include public/protected candidates. Use the applicable reason from the suppression ladder. The fallback reason is `public_surface` with status `uncertain_dead`. |
| `--include-generated` | No | Include source-generated symbols (default excludes symbols whose every declaration is generated). Surfaced as `uncertain` reason `generated_excluded` when no other signal. |
| `--include-tests` | No | Include test-project symbols (a project that references a test framework: Microsoft.VisualStudio.TestPlatform.ObjectModel, Microsoft.Testing.Platform, xunit.core, xunit.v3.core, nunit.framework, Microsoft.VisualStudio.TestPlatform.TestFramework, MSTest.TestFramework, TUnit.Core) with no LIVE incoming edge as `uncertain` (reason: `test_harness`). Default excludes them. Without it, test helpers reached only by a test framework would all appear dead. |
<!-- /generated:flags:dead-candidates -->

Also accepts the shared [read-command options](#read-command-options).

<!-- generated:dead-candidates:ladder -->
symbols of kind Type, Method, Property, Field, Event with no incoming LIVE edge (Calls, MethodGroupRef, Constructs, Reads, Writes, Handles, RoutesTo, Registers, MapsTo, MayDispatchTo, StaticallyCalls, TestedBy, ReflectionTypeRef, ReflectionMemberRef, ReflectionNameCandidate) of strong provenance (compiler_proved, framework_derived). Inherited liveness: accessors take only the access matching their role plus reflection naming the member (a getter or raise accessor takes Reads; a setter, init, add or remove accessor takes Writes; every accessor also takes ReflectionMemberRef and ReflectionNameCandidate, and takes a MayDispatchTo edge into its property or event when the edge's source member has an accessor of the same kind); type candidates also take these edges from outside the type: References, Returns, Inherits, Implements, Throws. A linked declaration also takes incoming edges and the verdicts of steps (2) to (6) and (10) from its copies in other projects, including when a project filter is set; within each of these steps its own verdict comes first, then the first one among its copies in symbol ID order. Suppression ladder, in the order the store checks it: (1) a strong LIVE edge from outside the candidate -> alive, not a candidate. An edge never counts when its source is the candidate, an accessor of the candidate, the property or event of the candidate accessor or another accessor of it, or (for a type) a symbol inside the type; (2) the candidate overlaps a binding_incompleteness row of an unobservable reason (compiler_error, unresolved_metadata, ambiguous_overload, unsupported_syntax, extractor_failure, project_unreadable, analyzer_load_failed) -> unresolved, reason binding_incompleteness; (3) the process entry point or the type that contains it (explicit static Main or the compiler-synthesized top-level-statements form; nothing in the repository calls it, whatever its accessibility) -> uncertain_dead, reason entry_point_convention; (4) implementation of an interface member or override of a member declared outside the indexed snapshot -> uncertain_dead, reason external_interface_implementation; (5) public-surface filter: Public, Protected or protected internal by effective accessibility, which intersects declared accessibility with every containing type. Declared accessibility is used if effective accessibility is unavailable; an internal or private protected symbol of a project that grants InternalsVisibleTo to an assembly outside the snapshot (or to an assembly that the index cannot name) is part of the public surface too. Exclude these symbols unless include_public is set. If the included candidate has no incoming LIVE edge, first check step (10). The fallback is uncertain_dead, reason public_surface; (6) a non-abstract, non-static class or delegate (or an instance constructor of one) of an assembly that an unmodeled dependency injection scan names -> unresolved, reason binding_incompleteness; (7) a generated symbol (every declaration is in a generated document) with include_generated -> uncertain, reason generated_excluded; (8) symbol of a test project with include_tests -> uncertain, reason test_harness; (9) when the candidate has only weak incoming edges, the strongest weak edge decides: possible provenance -> uncertain_dead, reason possible_dispatch; convention provenance -> uncertain_dead, reason framework_convention; name_candidate provenance -> uncertain_dead, reason name_candidate; runtime_unknown provenance -> unresolved, reason runtime_unknown; (10) when the candidate has no incoming LIVE edge at all, check its own convention first: EF mapping sources, fields and properties (including accessors) of mapped entities and their base types, and instance constructors of mapped entities and EF mapping source types -> uncertain_dead, reason ef_convention; a field, property or method with a serialization opt-in (such as JsonInclude, JsonProperty, DataMember, JsonConstructor, or a serialization callback attribute), or a field or property that a serializer call or an ASP.NET Core request or response in the solution binds (a public instance property with a public setter for a read such as JsonSerializer.Deserialize, ReadFromJsonAsync, GetFromJsonAsync or JsonConvert.DeserializeObject, and for a parameter of a routed Minimal API handler or controller action that the request fills, with a public getter for a write such as JsonSerializer.Serialize, PostAsJsonAsync or JsonConvert.SerializeObject, for the value of a result such as Results.Ok, TypedResults.Ok, ControllerBase.Ok or ObjectResult, and for the return type of a routed Minimal API handler or controller action, or, when that type is object, the types of the expressions it returns (a value typed object is not traced through an interface or abstract call, a field, a property, an out argument, a tuple, a foreach variable, Results.Ok(x) or JsonSerializer.Serialize(x) with an object variable, or a helper in another project that returns its own argument; a getter with no other use can then be proved_dead), or a public instance field, on the bound solution type, its solution base types and the solution types of its bound members, unless JsonIgnore always ignores it) -> uncertain_dead, reason serialization_convention; options binding members, unmodeled MediatR handler types and their constructors, and types and constructors activated by DI, MediatR or MVC -> uncertain_dead, reason framework_convention; then check the inherited verdict (an accessor takes the verdict of its property. For a serializer call, deserialization binds only the setter or init accessor, and serialization binds only the getter. A type takes the first verdict among its members); then an instance field, an instance property (not an indexer) or its getter of a record, which the compiler reads in the synthesized record members -> uncertain_dead, reason framework_convention (the record type does not inherit this verdict); then members that the runtime calls, whose verdict their type does not inherit: a finalizer, which the garbage collector calls -> uncertain_dead, reason runtime_finalizer; the constructor (SerializationInfo, StreamingContext) of a type that implements ISerializable, which a formatter calls -> uncertain_dead, reason serialization_convention; the instance constructor that a deserialization call or an ASP.NET Core request in the solution uses to create a solution type (the JsonConstructor one, else the public parameterless one, else the only public one of a class; for Newtonsoft.Json also a non-public parameterless one of a class, the only public one of a read-only struct, or a collection constructor that takes the items) -> uncertain_dead, reason serialization_convention; the parameterless instance constructor of a type that an attribute argument names with typeof -> uncertain_dead, reason framework_convention; (11) otherwise proved_dead, reason no_incoming_live_edges. Default excludes compiler-synthesized members (static constructors, implicitly declared members), extension-block marker types, generated symbols (every declaration is in a generated document) and test-project symbols (a project that references a test framework: Microsoft.VisualStudio.TestPlatform.ObjectModel, Microsoft.Testing.Platform, xunit.core, xunit.v3.core, nunit.framework, Microsoft.VisualStudio.TestPlatform.TestFramework, MSTest.TestFramework, TUnit.Core); lift with include_generated/include_tests (surfaced as uncertain reason generated_excluded/test_harness). Each call classifies the whole filtered universe with one batched incoming-edge query (WHERE target_symbol_id IN (...)) and cuts the page after classification, so the totals are exact; never one query per candidate. Liveness is one hop: a member reached only from a dead member is not a candidate.
<!-- /generated:dead-candidates:ladder -->

<!-- generated:dead-candidates:response -->
Response carries snapshot_id, filters, incoming_edge_kinds_checked[15], type_use_edge_kinds_checked[5], live_provenance_rank[2], uncertain_provenance[4], dead_count/uncertain_count/unresolved_count (totals across all pages), candidates[] page window with symbol_id, fqn, kind, accessibility, effective_accessibility, document_path, locations[], project_name, declaration_count, is_generated, status (proved_dead/uncertain_dead/unresolved/uncertain), reason (handler-enum: no_incoming_live_edges, binding_incompleteness, public_surface, ef_convention, serialization_convention, framework_convention, possible_dispatch, name_candidate, runtime_unknown, generated_excluded, test_harness, entry_point_convention, external_interface_implementation, runtime_finalizer), uncertainties[] (descriptions that state the same fact as a capsule uncertainty share its wording), incoming_edge_summary, declaration_span {start_line, end_line} (null when the symbol has no location), page {returned, total, remaining, next_cursor, page_end} and freshness.
<!-- /generated:dead-candidates:response -->

A candidate's `document_path` is its declaring document with the lowest path, generated documents included; `locations[]` lists every declaration. `page.total` is the sum of `dead_count`/`uncertain_count`/`unresolved_count`, the totals over all pages, also when the byte cap ends a page early; `page.next_cursor` is keyset over `symbol_id`, after the last delivered candidate; `page.page_end` is `limit`, `size` or `null` (see [Page size cap](#read-command-options)). Every `reason` is a frozen handler-enum; renaming or removing a code is a contract break (bumps `CliMcpContractVersion`, see [VERSIONING.md](../VERSIONING.md)), adding a new one is not but still updates `tests/CliMcpContractSnapshotTests.cs` and this list. CLI `--output=summary` emits one line per candidate (`kind accessibility fqn document_path:start_line reason status`) plus `-- <shown>/<total> dead candidate(s) shown (proved:N uncertain:N unresolved:N total candidates:N)`, and `; more available (--cursor)` when another page exists. CLI `--output=jsonl` emits `{"type":"meta","meta":{...}}` then `{"type":"candidate","candidate":{...}}` per entry. MCP tool `lurp_dead_candidates` accepts the same filter and paging inputs: `limit, cursor, snapshot_id, project, document, kind, include_public, include_generated, include_tests, status` plain properties. Its `Description` is a short summary: the candidate definition, each status and reason, the default exclusions and the one-hop rule. It points to this section for the full suppression ladder and the response fields.

---

### `--mode=pin-snapshot`

Pin which snapshot reads use by default when `--snapshot=` is omitted. Non-destructive, auditable override — the snapshots themselves remain immutable; a pin never rewrites `built_at_utc` or `selected_at_utc`.

```
--mode=pin-snapshot --snapshot=<id> --output-dir=<path> [--json]
--mode=pin-snapshot --clear --output-dir=<path> [--json]
--mode=pin-snapshot --snapshot=latest --output-dir=<path>  # alias for --clear
```

<!-- generated:flags:pin-snapshot -->
| Argument | Required | Description |
|---|---|---|
| `--snapshot=<id>` | Yes* | Snapshot ID to pin. Only snapshots with `status='complete'` can be pinned. The literal `latest` is an alias for `--clear`. |
| `--clear` | No | Remove every pin in the database; reads will again default to the snapshot that the last successful index run built or reused (`ORDER BY selected_at_utc DESC`). |
| `--json` | No | Emit structured JSON instead of plain text. `--output=json` is an alias. |
| `--output=<summary\|json>` | No | Payload rendering (default: `summary` when neither flag is given). `jsonl` is rejected — the payload is a single document. |
<!-- /generated:flags:pin-snapshot -->

\* Either `--snapshot=<id>` or `--clear` (or `--snapshot=latest`) must be provided.

Behavior:

- Output is validated before the database is opened. `--output=` accepts `summary` and `json` only; `jsonl` and unknown values are usage errors and change no pin. `--json` is an alias for `--output=json` and applies only after that validation passes, so `--json --output=jsonl` fails with the same error as `--output=jsonl` alone. With neither flag the output is `summary`; `--json` together with `--output=summary` emits JSON.
- Pin is per-workspace (stored as one row per `workspace_id` in `snapshot_pins`: `pinned_snapshot_id`, `pinned_at_utc`, `previous_pinned_snapshot_id`). A database can hold more than one workspace (two solutions indexed into one output folder). Reads then use the most recently set pin whose snapshot is complete, and `--clear` removes every pin.
- When a pin is active, every read mode that defaults to "latest" (<!-- generated:modes:pin-aware -->`get-source`, `outline`, `get-symbol`, `search`, `navigate`, `impact`, `query`, `context`, `timings`, `annotate`, `retract-annotation`, `get-annotations`, `diagnostics`, `grep` and `dead-candidates`<!-- /generated:modes:pin-aware -->) resolves `null`/`latest` to the pinned ID. Explicit `--snapshot=<id>` still bypasses the pin.
- A read command that finds a pin on a snapshot that is not complete uses the latest snapshot and prints `WARNING: pinned snapshot '<id>' is not complete; …` to stderr.
- Only `annotate`, `retract-annotation` and `pin-snapshot` remove a stale pin, and they print `NOTICE: removed the stale pin on snapshot '<id>' (the snapshot is not complete).` on stderr. Every other command, `index` included, leaves the row in place: reads treat the stale pin as absent, and `status` reports it in `stale_pinned_snapshot_id`.
- `status` surfaces the override visibly: text reports `Pinned snapshot: <id> (pinned at <utc>, built at <utc>)` and `Note: effective latest is pinned; selected latest is <id>` when they differ; JSON adds `pinned_snapshot_id`, `pinned_at_utc`, `previous_pinned_snapshot_id`, `effective_latest_snapshot_id`, `selected_latest_snapshot_id`, and `pin_active`. The `pin_active` value is `false` when no pin is active. It is `null` in the never-indexed and schema-mismatch branches.
- Pin is protected from pruning: `PruneOldSnapshots(keep=3)` excludes the pinned ID from deletion (it does not count toward `keep`). A pinned snapshot cannot be deleted with `DeleteSnapshotData` — clear the pin first.
- Setting a pin is one transaction: the snapshot check, any stale-pin removal, the previous-pin read and the pin write commit together, and pruning selects its candidates inside its delete transaction. A failed pin write leaves the prior pin in place and prints no stale-pin notice; a snapshot pruned first reports `snapshot '<id>' not found` and stores no pin.
- Indexing is unaffected: incremental and full pipelines still compute the next snapshot's content against the selected latest (not the pin), so a correct pin never skips a needed re-index.
- Recovery from a botched environment: revert the source and re-index (which prints `Identical complete snapshot ... already exists` when content reconverges); the run reuses the identical snapshot and makes it the latest; no pin is needed.

---

## Snapshot Lifecycle

After a successful full, incremental, or reuse run, the index command prints the selected snapshot ID as `Index complete. Snapshot: <id>`.

An existing snapshot's indexed facts are immutable. Later runs update `selected_at_utc` to record selection and refresh build-input rows to record freshness. Both are metadata outside the snapshot identity. The latest snapshot of a workspace is the one that the most recent successful index run built or reused. Each indexing run *normally* creates a new snapshot when content changes; incremental indexing creates a new snapshot when content changes and does not modify the previous one. When the [snapshot identity inputs](ARCHITECTURE.md#3-storage) are unchanged, a run reuses the existing snapshot; a full run reuses it only if a full run built it and its stored aggregate extractor version and producer edge labels are current. A completed snapshot with stale extractor metadata is rebuilt in place when the run computes the same snapshot ID, and a pin on that snapshot blocks the rebuild until cleared. When the run computes a new ID, as after an extractor version change, it builds a new snapshot and the pin does not block it; reads stay on the pinned snapshot until you advance or clear the pin.

Before skipping the workspace load, incremental indexing compares the paths and SHA-256 hashes of build inputs observed before MSBuild opens the solution. It checks solution and C# project files, props and targets, `.editorconfig`, `*.globalconfig`, `global.json`, `nuget.config`, gRPC `*.proto` files and `obj/**/project.assets.json` under the solution directory. It also checks loaded project files outside that directory and `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `global.json`, `.editorconfig`, `.globalconfig` and `nuget.config` in each ancestor. After the solution loads, it captures analyzer `.dll` references, analyzer-config files and `<AdditionalFiles>` that the walk does not visit, including named `*.globalconfig` files and external `<EditorConfigFiles>`. For those recorded extra inputs, the precheck catches an edit or delete by hash. It also walks the solution directory for untracked files newer than the snapshot's selection time (or in a directory modified after it) with extension `.cs`, `.razor`, `.cshtml`, `.resx`, or any extension recorded in the previous snapshot's build inputs other than walked build-input paths, `project.assets.json` and `.dll`. A file also counts when it matches an evaluated `<AdditionalFiles>`, `<EditorConfigFiles>` or `<GlobalAnalyzerConfigFiles>` pattern of a loaded project, with its `Exclude` and `Remove` patterns applied, even if no file matched when the snapshot was built. Any match prevents the skip and loads the workspace. A pattern that reaches these items only through another item type or a build target is not recorded; its files count once their extension is recorded. The cheap read check (`--freshness=auto` or `hash`, `--require-fresh`) uses the same rules for new files, except that it does not list a `.razor`, `.cshtml` or `.resx` file by its extension alone. It also compares the stored excluded-document fingerprints. A change to `--with-analyzers` (or `--skip-analyzers`) or to the `--skip-adapter` set prevents the skip. Other build files added outside the solution directory are outside the precheck's scope.

```
Strategy: incremental
  (If something looks wrong, run --strategy=full: it rebuilds a snapshot that an incremental run built.)
No changes detected. Skipping incremental index.
Workspace load skipped: stored snapshot is still current.

  Previous snapshot: 2ddd50d9c0b7e5cb5098199250ffb22f
  documents_changed_this_run:          0      documents_in_snapshot: 425
  projects_reextracted_this_run:       0/7
  declarations_extracted_this_run:     0      symbols_in_snapshot: 3658
  edge_relations_after_dedup_this_run: 0      edges_dropped_outside_snapshot_scope: 0 (external=0, compiler_synthesized=0, excluded_document=0, other=0)
                                                                  edge_relations_in_snapshot:          15319
  diagnostics_extracted_this_run:      0      diagnostics_in_snapshot: 286
  Schema v62
Pruning old snapshots... done.
Index complete. Snapshot: 2ddd50d9c0b7e5cb5098199250ffb22f
```

(eNoteV2 at `4ba9901`, a Release build of Lurp 5.0.0, 425 documents.) The 3 newest complete snapshots are retained; older ones are pruned automatically.

### Schema version of the database

Read commands never write to `index.db`. Every read mode, and the MCP server at session start and on the read connection of every tool call (including `lurp_refresh`, `lurp_diff` and `lurp_retract_annotation`), first checks the database schema version on that same connection, before it reads any snapshot metadata. It must equal the version this build needs (`lurp --version` prints it as `schema vN`). A schema change made while an MCP session is running is reported the same way on the next call, instead of a database column error. When the database is older, the command fails with `ERROR: Index database at <path> uses schema v<n>; this Lurp needs v<m>. Run 'lurp --mode=index' to update it.` When it is newer, the error says to update Lurp instead. Only `--mode=index`, `--mode=pin-snapshot` and MCP `lurp_index` migrate an older database; they refuse a newer database with the same message before they write. Opening a schema 59 database through one of those writable paths runs migrations 060, 061 and 062, a schema 60 database runs migrations 061 and 062, and a schema 61 database runs migration 062, each whole pending list in one transaction. Back up `index.db` and make sure there is free disk space for the rebuilt indexes and write-ahead log first. All retained rows and historical `database_schema_version` values are preserved; old snapshots remain directly readable, and the next index run rebuilds once to the minimum fact generation. A lock, interruption or disk error rolls the pending migrations back, and the whole upgrade can be retried. Older Lurp builds refuse a schema 62 database and must be updated. `--mode=status` reports the mismatch and does not fail (see [`--mode=status`](#--modestatus)).

When SQLite reports that `index.db` is corrupt (result code 11) or is not a database (code 26), every mode that opens it, `--mode=index` and `--mode=pin-snapshot` included, exits 1 with `ERROR: Index database at <path> is not readable (<reason>). Delete <path> and run 'lurp --mode=index' to rebuild it.` The reason is `database disk image is malformed` or `file is not a database`. MCP tools return the same text without `ERROR:`, and a failed `lurp_index` operation carries it in `error`. This also covers corruption found after the schema check or during an index run. When `index.db` is deleted while an MCP session is running, the read tools and `lurp_retract_annotation` return `Index database not found at <path>. Run 'lurp --mode=index' to rebuild it.` and do not create the file. Other SQLite errors, such as a locked database, keep their own message. `LURP_DEBUG=1` adds the stack trace.

## Environment Variables

Set once (e.g. in the shell profile an agent's session inherits) and every mode that lists `--solution=`/`--output-dir=` as required accepts the env var instead — a flag always wins if both are present.

| Variable | Purpose |
|---|---|
| `LURP_SOLUTION_PATH` | Equivalent to `--solution=<path>`. |
| `LURP_OUTPUT_DIR` | Equivalent to `--output-dir=<path>`. |
| `LURP_DEBUG` | `1` prints a full stack trace for an unexpected internal failure. |

## MCP server (`--mode=serve`)

Lurp runs as an MCP server over stdio, exposing <!-- generated:mcp-tools:read -->16 read tools (`lurp_context`, `lurp_get_source`, `lurp_outline`, `lurp_navigate`, `lurp_search`, `lurp_impact`, `lurp_diff`, `lurp_get_symbol`, `lurp_get_annotations`, `lurp_diagnostics`, `lurp_grep`, `lurp_status`, `lurp_timings`, `lurp_refresh`, `lurp_dead_candidates`, `lurp_query`)<!-- /generated:mcp-tools:read --> via `tools/list`. Passing `--enable-write-tools` additionally registers <!-- generated:mcp-tools:write -->`lurp_index` and `lurp_retract_annotation`<!-- /generated:mcp-tools:write --> (<!-- generated:mcp-tools:total -->18<!-- /generated:mcp-tools:total --> tools total). There
is no `lurp_annotate` tool by design, and no `lurp_pin_snapshot` tool either —
[`--mode=pin-snapshot`](#--modepin-snapshot) is CLI-only. The session keeps at
most two read-only connections (`Mode=ReadOnly` plus `PRAGMA query_only=ON`) and
lends each tool call one exclusively until the call finishes, so parallel reads
use independent connections and reused calls keep the database page cache. A
third concurrent call waits until a connection is returned; cancelling the call
cancels the wait. If `index.db` is replaced or deleted, or its schema changes,
under a running session, the pooled connections are retired and the next call
reopens the file and checks the schema version before it reads anything (see
[Schema version of the database](#schema-version-of-the-database)). Read tools
never write to the database or target tree.
`lurp_index` and `lurp_retract_annotation` use separate writable connections.
`lurp_index` indexes the solution configured at session startup (`--solution=`). See
[`--mode=retract-annotation`](#--moderetract-annotation) for the retract semantics.
Annotation *creation* remains CLI-only (`--mode=annotate`); *retraction* is
available from both surfaces (`--mode=retract-annotation` and
`lurp_retract_annotation`).

Each tool lists its payload properties in `outputSchema`. A successful call
returns the payload object in `structuredContent` and the same payload as compact
JSON text (no indentation) in `content[0].text`. The reply therefore carries the
payload twice, once as escaped `content[0].text` and once as `structuredContent`;
on an impact page the whole reply measured about 2.19 to 2.24 times the compact
payload before the query tool arrived. `max_bytes` counts the compact payload
once, not both copies. A tool error returns `isError: true` and a text message. MCP response formatting (text layout, field omission, and whether `structuredContent` or `outputSchema` is emitted) is part of the flexible LLM presentation layer rather than the strict CLI JSON contract (see [VERSIONING.md](../VERSIONING.md)); tool names, input schemas, error behavior, and underlying facts remain contract-governed.

The `required` array in `inputSchema` lists the parameters each tool always needs. If a caller omits one, the tool returns a named error. Tool descriptions state conditional requirements such as the anchor rules for `lurp_context`. The table derives types, defaults and required markers from the tool attributes. `lurp_impact` is the one tool whose generated-evidence input is negative (`exclude_generated`): omitting it includes generated evidence, the opposite of `include_generated` on the other tools, so the name states its default instead of reusing theirs. `lurp_query` mirrors `--mode=query`: omit `direction` for the anchor-only answer and pass it for a selection page; the other selection inputs require `direction`.

<!-- generated:mcp-tools:table -->
| Tool | Access | Parameters | Description |
|---|---|---|---|
| `lurp_context` | read | `symbol` (string), `file` (string), `line` (int), `intent` (string), `content_budget` (int), `max_hops` (int), `scope` (string), `affected_project` (string[]), `include_generated` (bool), `completeness_detail` (bool), `snapshot_id` (string), `max_bytes` (int) | Assemble a capsule: a bounded context bundle around an anchor symbol or file+line. The anchor is the symbol or location the traversal starts from; incoming means callers and outgoing means what the anchor uses; a bridge is an intermediate edge such as MayDispatchTo, Handles or RoutesTo. Intent defaults to inspect; cut sections carry continue_with. |
| `lurp_get_source` | read | `document` (string, required), `start_line` (int), `end_line` (int), `context_lines` (int), `snapshot_id` (string), `outline` (bool), `max_bytes` (int) | Fetch source text for a document in the pinned snapshot. Supports line windowing: start_line/end_line are 1-based inclusive; context_lines expands symmetrically and is at most 475. When no window is given the whole file is returned; a reply over max_bytes is cut at the last whole line within the budget with truncated=true and end_line naming the last line returned. The text is the stored document text: a byte order mark in the file is not part of it. Pass outline=true to include the declaration outline in the same response; an outline that does not fit beside the source is cut with outline_page.page_end=size, and lurp_outline continues it from outline_page.next_cursor; compiler-generated members (record Equals, ToString and similar) are not listed. |
| `lurp_outline` | read | `document` (string, required), `include_generated` (bool), `limit` (int), `cursor` (string), `snapshot_id` (string), `max_bytes` (int) | List declarations in a document with 1-based line spans. Linked-file copies of the same span collapse to one row per span, preferring the owning project. Supports pagination via limit/cursor and filtering generated declarations. page carries the pagination envelope, with page.total as the total match count. Compiler-generated members (record Equals, ToString and similar) are not listed. |
| `lurp_navigate` | read | `file` (string, required), `line` (int, required), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | Navigate to the declaration containing a file+line in the pinned snapshot. A null target is success when no declaration contains the line; an unknown document is an error. |
| `lurp_search` | read | `query` (string, required), `type` (string), `kind` (string), `limit` (int), `snippet_tokens` (int), `cursor` (string), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | Search source or symbols in the pinned snapshot. Type picks the store: source, symbol, or all. Symbol search ranks exact simple names first, followed by name tokens or prefixes, name substrings, and containing or fully qualified names. External types referenced by the code match last, by exact simple or fully qualified name, with kind ExternalType. The cursor continues across these tiers. Source snippets keep the whole first match, even if it exceeds snippet_tokens. |
| `lurp_impact` | read | `symbol` (string, required), `direction` (string), `kinds` (string[]), `provenance` (string[]), `max_depth` (int), `limit` (int), `cursor` (string), `snapshot_id` (string), `max_bytes` (int), `exclude_generated` (bool), `include_groups` (bool) | Trace impact downstream or upstream for a symbol: downstream follows outgoing edges (what the symbol uses), upstream follows incoming edges (callers, registrations and routes that reach it). A bridge is an intermediate edge such as MayDispatchTo, Handles or RoutesTo. Upstream from an interface, virtual, abstract or override member, the first page also lists every implementation and override in implementers, with the full count in implementers_total. Reached symbols, each with a witness path that indexes the page's hops table. First-hop groups are omitted by default; pass include_groups=true for up to 50 groups on the first page and the group totals. A page ends at limit symbols or max_bytes of compact UTF-8 bytes; page carries the pagination envelope with page_end limit or size. Supports kinds/provenance filtering and cursor pagination. Both directions exclude Declares, Contains and TestedBy by default; pass kinds for a different set. Generated evidence is included by default; exclude_generated=true excludes it. |
| `lurp_diff` | read | `from_snapshot` (string, required), `to_snapshot` (string, required), `limit` (int), `cursor` (string), `max_bytes` (int) | Compute a paged semantic diff between two snapshots. Both snapshots are required; limit defaults to 100. Pass page.next_cursor to continue. |
| `lurp_get_symbol` | read | `symbol` (string), `symbols` (string[]), `view` (string), `context_lines` (int), `include_generated` (bool), `cursor` (string), `snapshot_id` (string), `max_bytes` (int) | Get symbol metadata and optional source for one symbol or up to 50 symbols. Pass exactly one of symbol or symbols. Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error. View summary\|source\|signature\|body\|declaration\|surrounding controls payload; the `metadata` and `containing-type` views are CLI-only; every reply carries the `metadata` object. context_lines is at most 475; source over max_bytes is cut at a line boundary with source_truncated=true and continue_with naming lurp_get_source and the next line. |
| `lurp_get_annotations` | read | `symbol` (string), `document` (string), `kind` (string), `limit` (int), `cursor` (string), `snapshot_id` (string), `max_bytes` (int) | Get annotations in the pinned snapshot. Supports three modes: by symbol (Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error.), by document (solution-relative forward-slashed path; returns annotations whose document_path is that document and annotations of every symbol declared in it, user annotations included), or whole-snapshot when neither is given. Optional kind filter and keyset pagination via limit/cursor (default 100, ordered by annotation_id). page carries the pagination envelope, with page.total as the total match count. |
| `lurp_diagnostics` | read | `document` (string), `project` (string), `severity` (string), `id` (string), `limit` (int), `cursor` (string), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | Compiler and analyzer diagnostics captured at index time; analyzers_skipped unless with_analyzers. IDE-only rules excluded. Filters: document, project, severity (Hidden/Info/Warning/Error or all; default excludes Hidden), id, include_generated (default false). Generated paths excluded unless include_generated. Keyset pagination via limit/cursor ordered by diagnostic_id; page.total is the total. Not re-evaluated. |
| `lurp_grep` | read | `query` (string, required), `limit` (int), `cursor` (string), `ignore_case` (bool), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | Literal/exact-text search over source content in the pinned snapshot. Returns per-occurrence results with 1-based start_line/end_line and 0-based start_column/end_column plus the full line_text. Use this instead of lurp_search when you need the exact line where a string appears. Supports pagination via cursor and case-insensitive search via ignore_case. page carries the pagination envelope, with page.total as the total match count. |
| `lurp_status` | read | `snapshot_id` (string), `detail` (true, false, 1 or 0), `sections` (string), `max_documents` (int), `max_mismatches` (int), `documents` (string[]), `full` (bool), `projects` (string[]), `max_bytes` (int) | Show pinned snapshot status and freshness. Cheap stat check by default; pass full=true to run the MSBuild workspace freshness check (requires serve --solution=). max_bytes (default 40000) bounds the manifest parts only. Over the target, the largest manifest parts are summarized or left out, truncated is true, and detail.manifest.omitted_fields names them. Freshness and document_freshness are returned in full. The payload appears twice on the wire (content[0].text and structuredContent), and client size limits apply to both copies. Pass projects to narrow the manifest to named projects. |
| `lurp_timings` | read | `snapshot_id` (string), `max_bytes` (int) | Show step-by-step timing data and snapshot metrics for the pinned snapshot. |
| `lurp_refresh` | read | `ack` (string), `snapshot_id` (string), `max_bytes` (int) | Check for a newer snapshot and optionally advance the session pin. Without ack, changed and requires_ack indicate whether a newer snapshot is pending. To acknowledge, pass the new_snapshot_id from that response as ack. The server checks the database schema version on each call and keeps the pin in session memory. An accepted ack returns pinned=true, changed=false and requires_ack=false, even when the pin was already current. Compare old_snapshot_id and new_snapshot_id in the acknowledged response to see whether the pin moved. |
| `lurp_dead_candidates` | read | `limit` (int), `cursor` (string), `snapshot_id` (string), `project` (string), `document` (string), `kind` (string), `include_public` (bool), `include_generated` (bool), `include_tests` (bool), `status` (string), `max_bytes` (int) | Dead-code candidates (Type, Method, Property, Field, Event) with no incoming live edge of strong provenance (compiler_proved, framework_derived). status: proved_dead, uncertain_dead, unresolved, uncertain; reason: no_incoming_live_edges/binding_incompleteness/public_surface/ef_convention/serialization_convention/framework_convention/possible_dispatch/name_candidate/runtime_unknown/generated_excluded/test_harness/entry_point_convention/external_interface_implementation/runtime_finalizer. Default excludes public-surface (include_public), generated (include_generated) and projects that reference a test framework (include_tests). Liveness is one hop. Ladder: --mode=dead-candidates, Lurp CLI reference. Keyset pagination via limit/cursor ordered by symbol_id ASC; limit default 50 max 200. |
| `lurp_query` | read | `symbol` (string), `file` (string), `line` (int), `direction` (string), `relations` (string[]), `dispatch` (string[]), `projects` (string[]), `exclude_tests` (bool), `name_contains` (string), `scope` (string), `group_by` (string[]), `evidence` (string), `evidence_name_contains` (string), `limit` (int), `cursor` (string), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | List an anchor's neighborhood: the anchor is the symbol or file+line the query starts from. Omit direction for the anchor-only answer, or give direction for a selection page; selection flags require direction. A bridge is an intermediate edge such as MayDispatchTo, Handles or RoutesTo. A type outside the solution that the code refers to is a valid anchor (anchor.external is true) with direction incoming or none. dispatch_route is direct, via_contract, via_override or via_framework. Caps per direction: 20,000 examined edges and 10,000 nodes; a page ends at limit units, max_bytes compact UTF-8 bytes or the source cap. max_bytes counts the compact payload. |
| `lurp_index` | write (needs `--enable-write-tools`) | `strategy` (string), `force` (bool), `operation_id` (string), `cancel` (bool), `with_analyzers` (bool), `skip_analyzers` (bool), `progress_offset` (long) | Index or re-index the solution the serve session was started with (`--solution=`). Starts a background run (`strategy` full\|incremental, default full on the first run and incremental on subsequent runs; `force` with strategy full to re-extract an identical snapshot; `with_analyzers` to run third-party Roslyn analyzer diagnostics, off by default while compiler diagnostics always run). Returns at once with {operation_id,status:running}. Progress keeps the last 500 lines; poll with {operation_id,progress_offset} set to next_progress_offset from the previous reply to read only new lines (progress_omitted counts lines already dropped). Cancel by calling lurp_index with {operation_id,cancel:true} (sets cancel_requested:true on a running operation). Cancellation requires an operation_id; an empty operation_id is rejected. If cancellation stops the run, later polls report cancelled. Reports the snapshot id the run built or reused, whatever database pin is set. On completion do not auto-pin — use lurp_refresh to advance. While running, other tools keep answering from the old pin. After three runs, an old session pin can be pruned; call lurp_refresh to advance it. |
| `lurp_retract_annotation` | write (needs `--enable-write-tools`) | `annotation_id` (long, required), `snapshot_id` (string) | Retract one annotation by annotation_id. A user note is removed from the workspace and all snapshots. An extractor annotation is removed from the pinned snapshot only. |
<!-- /generated:mcp-tools:table -->

<!-- generated:flags:serve -->
| Argument | Required | Description |
|---|---|---|
| `--solution=<path>` | No | The solution the session was started with. `lurp_index` indexes it, and `lurp_status` with `full:true` compares it to the snapshot. |
| `--enable-write-tools` | No | Also register the write tools `lurp_index` and `lurp_retract_annotation`. Off by default, so an agent that follows prompt-injected text cannot start an index run or delete annotations. |
<!-- /generated:flags:serve -->

**Session pin and database pin.** Two different things are both called "pinned" in this document. The MCP *session* pin is per-connection and in-memory: `McpSessionContext` resolves "latest" once at startup, and every read for that session's lifetime answers from that same snapshot, even if a background `lurp_index` produces a newer one, until `lurp_refresh` re-pins the session; only `lurp_refresh` with `ack` moves it. The *database* pin from [`--mode=pin-snapshot`](#--modepin-snapshot) is persisted, cross-session, and overrides which snapshot "latest" resolves to for every future caller — CLI or MCP — until cleared; a fresh MCP session started after a database pin is set pins itself to the pinned snapshot, since it resolves "latest" through the same pin-aware `GetLatestSnapshotId()`. Passing `snapshot_id: "latest"` resolves to the session's pinned snapshot, the same as omitting `snapshot_id`; on `lurp_diff`, either `from_snapshot` or `to_snapshot` can use `"latest"` to select the same session pin.

`lurp_index` returns the same operation fields when starting, polling, and cancelling.
It reports the snapshot the run built or reused, even when a database pin is active.
Pass `operation_id` and `cancel: true` to request cancellation while running.
The reply sets `cancel_requested: true` with `status: "running"`. Poll for
`cancelled`, or `completed` if the run finished before cancellation took effect.

Progress keeps the last 500 lines of the run. Every reply carries
`progress_offset` (the position of the first returned line),
`next_progress_offset` (the position after the last line, for the next poll)
and `progress_omitted` (lines between the requested position and the first
returned line that were already dropped). Poll with `progress_offset` set to
the previous `next_progress_offset` to read only new lines. Omit
`progress_offset` to read the retained lines from the start of the run; lines
before the retained 500 are reported in `progress_omitted`, never skipped
silently. `progress_offset` is accepted only with `operation_id`, on a poll
or a cancel. A negative value, a value beyond `next_progress_offset`, or a
value on a start request is rejected, and an invalid cancel does not cancel
the run. The start reply reports all three offsets as `0`.

A failed run reports `error_code` of `workspace_unreadable`
or `index_failed`. For `workspace_unreadable`, `error_data` carries
`reason_code`, `message` and `remediation`.

`lurp_status` defaults to the cheap stat-based freshness check. It always runs
that check at call time and clears the session's cached cheap check (see
[Freshness](#freshness)); the same applies to `lurp_refresh`. Pass `full: true`
to run the MSBuild workspace check with a solution configured through `--solution=`.
`freshness.full_check_error` is always present. It is `null` when no full check
was requested or the check succeeded. If a requested check could not run or
failed, the response gives the cheap-check result and the reason.

`lurp_refresh`, `lurp_index`, `lurp_status`, `lurp_context` and
`pin-snapshot --json` keep the same keys across branches. Inapplicable values
are `null`.

`lurp_status`'s `sections` accepts `freshness`, `manifest`, `documents`, `references`,
`completeness` or `all`, comma-separated and case-insensitive; the values combine
as a union, so `documents` returns the per-document `document_versions` map and
the per-project `project_documents` paths, and `references` the full identities.
Without `documents`, the manifest has `document_count` and
`project_document_counts` in their place. An unknown value is a tool error (`isError: true`).

The legacy `detail` parameter accepts `true`, `false`, `1` or `0`; `true` is the
same as `sections=manifest`, and `sections` wins when both are given. Any other
value is a tool error (`isError: true`).

When a manifest section is requested, `detail.latest_snapshot_id` is the
effective latest snapshot in the database at call time: the snapshot the
database pin selects when a pin is active, otherwise the selected latest
snapshot. It is the `new_snapshot_id` a `lurp_refresh` call without `ack`
reports at that moment. The top-level `snapshot_id`, `freshness.snapshot_id`,
the manifest and per-document freshness still describe the session-pinned
snapshot, so they can differ until `lurp_refresh` with `ack` advances the
session pin. When the detail read fails, `detail.latest_snapshot_id` is `null`
with the other fallback fields.

`lurp_status` uses `max_bytes` as a UTF-8 byte target when fitting manifest
parts (default 40,000, maximum 400,000). If the response exceeds the target,
the tool summarizes or omits the largest manifest parts first.
`truncated` is true only when this happens, and `detail.manifest.omitted_fields`
lists each affected part with the reason `summarized` or `budget_exhausted`.
`project_documents` is summarized to `project_document_counts`, not removed.
Freshness and document freshness are returned in full within their own input
limits. Client size limits apply to both copies of the payload.

`documents` accepts an array of document paths for the per-document freshness
map. An empty array produces a `null` map. Every entry must be a nonblank string.
`projects` narrows the manifest to the supplied project names (the keys of
`target_frameworks`). When manifest details are requested, `detail.filters`
echoes `projects` and `max_bytes`. CLI `status --json` uses `--detail=` and has no size cap.

Every other read tool also accepts `max_bytes`: a positive integer from 1 to
400,000, defaulting to 40,000, on the UTF-8 bytes of the final compact JSON
payload (the `content[0].text` copy, counted once). Paged tools fill each page
to that budget; `lurp_get_source` and `lurp_get_symbol` cut source at the last
whole line within the budget; `lurp_navigate`, `lurp_timings` and
`lurp_refresh` use it as a ceiling. `lurp_context` assembles its capsule once
more at `max_bytes` minus the envelope bytes when the reply is over the budget.
A reply at or under the budget returns unchanged. If the mandatory metadata cannot fit, the call returns an
`InvalidParams` tool error naming the actual and allowed byte counts, with
guidance to narrow the scope or raise `max_bytes`. Existing page caps and
trimming run first, so a byte-trimmed page is measured at its final size, not
the untrimmed one. On `lurp_refresh` with `ack`, the acknowledged reply is
sized before the pin moves, so a rejected ack leaves the pin unchanged.
`lurp_status` keeps its own `max_bytes` meaning above, and the write tools
take no `max_bytes`. Only `impact`, `query` and `dead-candidates` pages have a
CLI byte cap (see [Page size cap](#read-command-options)).

Size-driving inputs are bounded. The bounds are the constants in `McpLimits`:
<!-- generated:mcp-limits -->
| Parameter | Maximum |
|---|---|
| First-page groups on `lurp_impact` | 50 |
| `limit` on every tool except `lurp_dead_candidates`; `max_documents`, `max_mismatches` and the length of `documents` on `lurp_status` | 500 |
| `limit` on `lurp_dead_candidates` | 200 |
| `max_depth` on `lurp_impact` | 20 |
| `max_hops` on `lurp_context` | 20 |
| `snippet_tokens` on `lurp_search` | 2000 |
| `symbols` entries on `lurp_get_symbol` | 50 |
| `max_bytes` on `lurp_status` (UTF-8 bytes) | 400000 |
| `max_bytes` on every read tool except `lurp_status`, and `content_budget` on `lurp_context` (UTF-8 bytes) | 400000 |
| Default `max_bytes` on every read tool except `lurp_status` (UTF-8 bytes) | 40000 |
| `context_lines` on `lurp_get_source`, `lurp_get_symbol` and CLI `--context-lines=` | 475 |
<!-- /generated:mcp-limits -->
A larger value returns a tool error (`isError: true`).

**MCP callers, note:** MCP's `lurp_get_symbol` `view` parameter accepts
`summary|source|signature|body|declaration|surrounding` (default
`summary`). The four explicit source views match the CLI's
`--mode=get-symbol --view=` names. The `metadata` and `containing-type` views
remain CLI-only; every reply carries the `metadata` object. `source` keeps its
existing behavior, including the `context_lines` fallback to `declaration`; the explicit views never substitute
another view. A negative `context_lines` is rejected on every view, and a
value above 475 is rejected on MCP `lurp_get_source`, `lurp_get_symbol` and
CLI `get-source --context-lines=` and `get-symbol --context-lines=`.
`view="all"` was removed in contract 12 and returns an error naming
`view="source"`.

`lurp_get_symbol` takes exactly one of `symbol` or `symbols` (1 to 50
entries). The response carries `snapshot_id`, `freshness` and `pinned` at the
top level, plus `items` and `page`. Each item carries the symbol fields
(`symbol_id` through `annotations`) and the `requested` strings that resolved
to it. Unknown or ambiguous `symbols` entries become items with `requested` and
`error` and no payload; the single `symbol` form keeps the call error. Items
fill to `max_bytes`; an oversized item's source is cut at a line boundary with
`source_truncated = true` and `continue_with` naming `lurp_get_source`, the
document and the next line. `page.next_cursor` resumes the remaining items and
is bound to the snapshot, the ordered request list, the view and
`context_lines`. Single-symbol callers migrate by reading `items[0]`.

Stdio transport is JSON-RPC pure: every non-empty stdout line parses as JSON
and framework logs are routed to stderr.

At startup, before the stdio handshake, the server writes one line to stderr:
`mcp: pinned snapshot <12-character id> at <utc> freshness:<state>`. When the
database pin points at a snapshot that is not complete, a line of the form
`WARNING: pinned snapshot '<id>' is not complete; this command uses the latest snapshot '<id>'. Clear the pin with --mode=pin-snapshot --clear.` follows it.

`--mode=serve` needs an indexed database. Without `index.db` it fails with
`ERROR: Index database not found at <path>`; with a database that has no
snapshot, with `ERROR: No snapshots found in the database.` Index first
via CLI (`--mode=index`), then serve. (`lurp_index` cannot perform the first
index: it is a background re-index tool available only inside a session whose
database already has a snapshot.)

```bash
# 1. Index once (creates index.db with a snapshot)
lurp --mode=index --solution=path/to/Your.sln --output-dir=./out

# 2. Serve from that output dir (pins that snapshot)
lurp --mode=serve --solution=path/to/Your.sln --output-dir=./out
```

Example MCP client config (stdio, global tool):

```json
{
  "mcpServers": {
    "lurp": {
      "command": "lurp",
      "args": ["--mode=serve", "--solution=path/to/Your.sln", "--output-dir=./out"]
    }
  }
}
```
