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

**This document describes the CLI as of <!-- generated:versions -->tool 4.4.1, schema v61, extractor 1.17.0, CLI/MCP contract v12, output schema v10<!-- /generated:versions -->.** Run `lurp --version` to compare.

`--mode=index` always indexes the entire solution named by `--solution=`; there is
no per-project or per-directory scoping flag. To point Lurp at one part of a larger
codebase, index the whole `.sln`/`.slnx` once and then query narrowly (`--mode=search`,
`--mode=context`, etc.). You cannot index a subset up front.

**MCP tool errors** return a result with `isError: true` and a message in `content[0].text`. This covers invalid arguments, snapshot mismatches, missing symbols or documents, and store failures that prevent the tool from running. Messages name plain parameters, as in `document is required.`, and omit the CLI's `ERROR:` prefix. Unknown tools and malformed requests return JSON-RPC errors.

## Read-command options

Accepted by the read commands: `--mode=search`, `--mode=grep`, `--mode=find-symbol`,
`--mode=impact`, `--mode=context`, `--mode=get-source`, `--mode=get-symbol`,
`--mode=navigate`, `--mode=outline`, `--mode=diagnostics`,
`--mode=get-annotations`, and `--mode=dead-candidates`.

<!-- generated:flags:read-options -->
| Argument | Required | Description |
|---|---|---|
| `--output=<summary\|json\|jsonl>` | No | Payload rendering (default: `json`). `summary` is a digest; `jsonl` emits nested records `{"type":"meta","meta":{...}}` followed by one `{"type":"<t>","<t>":{...}}` record per item (see the JSONL record-types table in docs/CLI_REFERENCE.md). `jsonl` is rejected for a whole capsule, whose payload is a single document. |
| `--quiet` | No | Emit only the payload: suppresses the freshness stderr line, and for `--mode=context` prints just the written capsule path instead of the capsule itself. |
| `--freshness=<auto\|hash\|off>` | No | How hard to check that the snapshot still matches the working tree (default: `auto`). `auto` compares file times with the time of the index run that last built or reused the snapshot; `auto` and `hash` also list a new `.cs` file under the git root (outside `bin`, `obj`, `.git`) that is not in the snapshot and is newer than that run, or that sits in a directory changed after it; `hash` also re-hashes every tracked document; `off` skips the check. An unknown value is an error. |
| `--require-fresh` | No | Exit `1` if used with `--freshness=off`. Exit `2` if the check reports `stale` or `unknown`. |
<!-- /generated:flags:read-options -->

`--output=` applies to modes whose payload is a JSON sequence (`search`, `grep`,
`find-symbol`, `impact`, `context`, `outline`, `diagnostics`, `get-annotations`, `dead-candidates`).
`get-source`, `get-symbol`, and `navigate` emit a single fixed shape — raw source
bytes or one JSON document — so they accept `--freshness=`, `--require-fresh`, and
`--quiet` but reject `--output=`.

**Pagination.** Most paged modes return a `next_cursor` token when more results
are available. Pass it to `--cursor=` to get the next page. A `null` `next_cursor`
marks the last page. For `impact`, pass `truncated.cursor` to `--cursor=`.
A `null` `truncated` marks the last page.

**Page size cap.** A page of `impact`, `context --tier=` and `dead-candidates`
ends at its item limit or before it passes 40,000 UTF-8 bytes, whichever comes
first. The CLI counts the bytes it writes: for `--output=json` the indented
document and its line ending, for `--output=jsonl` every record and line ending.
`--output=summary` has no byte cap. The MCP tools `lurp_impact`, `lurp_context`
(tier pages) and `lurp_dead_candidates` count the bytes of `content[0].text`.
Impact `truncated.reason` and the `page_end` field of tier and dead-candidate
pages say which bound ended the page: `limit` or `size`. On the last page,
`truncated` and `page_end` are `null`. Each page is one complete JSON document
(or one complete JSONL stream). When one item alone does not fit, the page still
carries that item, cut so that it fits:

- An impact page keeps one symbol and removes, in this order, first-page groups
  (`groups_truncated` is `true`), semantic causes (`semantic_causes_truncated`
  is `true`) and hop sites (`site_count` keeps the full count).
- A tier page cuts the item's `source` and ends it with
  `// … source truncated to fit the page; read the whole declaration with get-source (CLI) or lurp_get_source (MCP) …`.
- A dead-candidate page cuts the candidate's `locations[]`. `declaration_count`
  and `declaration_span` keep their full values.

### JSONL record types

Each stream starts with `{"type":"meta","meta":{...}}`. Each item follows on its
own line as `{"type":"<t>","<t>":{...}}`, with the type listed below. For
`context`, JSONL applies to tier continuation (`--tier=`).

| Mode | First record | Item record |
|---|---|---|
| `search` | `meta` | `result` |
| `grep` | `meta` | `result` |
| `find-symbol` | `meta` | `symbol` |
| `impact` | `meta` | `symbol` |
| `query` | `meta` | `item` |
| `outline` | `meta` | `declaration` |
| `diagnostics` | `meta` | `diagnostic` |
| `get-annotations` | `meta` | `annotation` |
| `dead-candidates` | `meta` | `candidate` |
| `context` | `meta` | `item` |

### Freshness

Freshness is delivered in two tiers, because two payload shapes exist:

- **Every read mode emits a freshness signal**: a stderr line reporting `state` (`fresh`, `stale`, `unknown`) and the `method` used to determine it, plus an exit code. `--require-fresh` exits `2` when the snapshot is not fresh, so a stale read is never presented as a current one.
- **Modes whose payload is JSON additionally embed a `freshness` block** in the payload: `search`, `grep`, `find-symbol`, `impact`, `query`, `context` with `--tier=`, `navigate`, `get-symbol --view=metadata`, `outline`, `diagnostics`, `get-annotations`, and `dead-candidates`.
- **Raw-source modes cannot carry a block**: `get-source`, and the `signature`/`body`/`declaration`/`containing-type`/`surrounding` views of `get-symbol`, write source bytes to stdout verbatim by contract (consumers pipe them to files or compilers). Their signal is the stderr line plus the exit code; `--quiet` suppresses the line, never the exit code.

The context capsule has no `freshness` block, because the capsule is also written to a file and must be the same bytes for the same snapshot. Its freshness is the stderr line and the `--require-fresh` exit code. `lurp_context` returns the capsule inside an envelope that carries `freshness`.

An MCP serve session reuses one completed cheap check for ordinary read tools instead of scanning the working tree on every call. The reuse lasts at most one second from the start of the scan. Calls inside that second report the same `checked_at_utc`, state and changed-document list; the first call after it runs a new check. `lurp_diff` reuses the check for its destination snapshot the same way. `lurp_status` and `lurp_refresh` never reuse the cached check: both check at call time (a full `lurp_status` check and its cheap fallback included), and each one clears the cached check, so the next ordinary read scans again. The cache also clears when the session pin moves, when the database file is replaced or its schema version changes, when an index run in the session ends, and when the session closes. CLI reads and the MCP write tools check on every call. Use `lurp_status` (or `lurp_refresh`) when you need an immediate check instead of the possibly up-to-one-second-old evidence an ordinary read may carry; its `checked_at_utc` shows when the check that produced the reported state actually ran.

| Key | Read | `lurp_status` | Mismatch row | Meaning |
|---|---|---|---|---|
| `state` | 1 | 1 | — | Freshness state: `fresh`, `stale`, or `unknown`. |
| `method` | 2 | 2 | — | Check method used (`stat`, `stat+hash`, `full`, or `skipped`). |
| `changed_document_count` | 3 | 6 | — | Total number of changed, missing, or new `.cs` documents detected. |
| `changed_documents_sample` | 4 | 7 | — | Capped sample of changed document paths (`null` when `mismatches` carries rows). |
| `changed_documents_sample_truncated` | 5 | 8 | — | Whether `changed_documents_sample` was truncated to the sample cap. |
| `checked_at_utc` | 6 | 5 | — | UTC timestamp when the freshness check ran. |
| `snapshot_id` | 7 | 4 | — | Snapshot id evaluated by the freshness check. |
| `scope` | 8 | 3 | — | Check scope (`documents_only` for cheap read checks, `full` for workspace-loaded checks). |
| `is_fresh` | — | 9 | — | Boolean `true`/`false` for `fresh`/`stale`, or `null` when `state` is `unknown`. |
| `mismatches` | — | 10 | — | Capped list of full-check mismatch objects (`null` when no full check ran or omitted). |
| `mismatches_truncated` | — | 11 | — | Whether `mismatches` was truncated to `--max-mismatches` (`null` on cheap checks). |
| `mismatches_total` | — | 12 | — | Total mismatch count from the full check (`null` on cheap checks). |
| `full_check_error` | — | 13 | — | Explanation when a requested full check did not run or failed, otherwise `null`. |
| `kind` | — | — | 1 | Mismatch classification name (`MismatchKind`). |
| `description` | — | — | 2 | Human-readable summary of the mismatch. |
| `document` | — | — | 3 | Affected document path, or `null` when the mismatch is workspace-wide. |
| `detail` | — | — | 4 | Additional mismatch detail (such as hash or version transition), or `null`. |

**Exit codes**

A diagnosed command failure prints one `ERROR:` line to stderr and exits `1`. A required freshness check that reports `stale` or `unknown` exits `2`. A workspace load failure also exits `2`. If the .NET SDK is missing, `--mode=index` and `--mode=status --solution=` print `ERROR: Indexing requires a .NET SDK that can build the target solution. Install a .NET SDK, restore the solution, and retry.` and exit `2`. Read modes need only the .NET runtime. Status with `--solution=` also needs the .NET SDK. An unexpected internal failure prints one line and exits `1`. Set `LURP_DEBUG=1` or use `--verbose` with `--mode=index` to see a full stack trace.

**Null fields:** every CLI and MCP JSON response prints every key of its mode; a key with no value is `null`. A yes/no key is `true` or `false`; it is `null` only when the list or check it describes was not produced. The context capsule and the snapshot manifest are separate documents and omit null keys.

**Line-number base:** every emitted line number is **1-based**, matching the `--line=<n>` input convention. A line ends at CR, LF, CRLF, NEL (U+0085), LS (U+2028) or PS (U+2029), as in Roslyn; text that ends with a line break has a last, empty line. This covers edge locations (`impact` hops' `source_line`/`source_end_line`, `diff` `edge_location_changed` details) and declaration locations (`context` capsule `locations`, tier-page `path:start_line`).

**Declaration spans.** Outline, navigation, and symbol locations start at the first attached comment or declaration token and end on the line containing the final token. Byte offsets and end columns mark the exclusive end of the span. Outline's `signature_start_line` is the same as `start_line`, while `name_start_line` identifies the declared name. A single field or field-like event includes its type and modifiers. When several variables share a declaration, each owns only its name and initializer. An indexer uses the `this` token for its name. Use the reported line range with `get-source` or use `get-symbol --view=declaration` for the exact span.

**Column-number base:** unlike line numbers, column numbers are **not** converted to 1-based. `diagnostics`' `start_column`/`end_column` are the raw Roslyn `LinePosition.Character` values and are **0-based**. There is no CLI or MCP input that takes a column, so this only affects how you read the output.

**`--include-generated`:** accepted by `search`, `grep`, `outline`, `get-symbol`, `find-symbol`, `navigate`, `context`, `diagnostics`, and `dead-candidates`. By default, these modes exclude generated code. Lurp marks a document as generated if it is produced by a source generator, if an MSBuild target wrote it into the project's intermediate directory (for example `AssemblyInfo.cs`, `GlobalUsings.g.cs`, gRPC output or Aspire project metadata), if its name matches a case-insensitive pattern (`TemporaryGeneratedFile_*`, `*.designer.cs`, `*.generated.cs`, `*.g.cs`, `*.g.i.cs`, or `*ModelSnapshot.cs`), or if a leading single-line or multi-line comment contains `<auto-generated` or `<autogenerated` (case-sensitive). Pass the flag to include generated code. `--mode=impact` is the exception: it includes generated evidence by default and takes `--exclude-generated` to exclude it instead; its MCP parameter is the negative `exclude_generated`, because omission there means include.

**Document-path base:** every `--document=<relative-path>` argument (and the matching MCP `document` property) is relative to the directory containing the `--solution=` file, **not** the repository/git root. When the solution lives in a subdirectory of the repo (e.g. `--solution=eNote/eNote.sln`), a git-root-relative path like `eNote/eNote.Tests/Foo.cs` will not resolve — pass `eNote.Tests/Foo.cs` instead. `get-source` fails fast with `ERROR: Document '...' not found in snapshot '<id>'.` on a mismatched path; `dead-candidates --document=` does not error on a mismatch — it's a filter, not a required lookup, so a wrong prefix silently returns `candidate_count: 0` instead of surfacing the mistake.

Completeness rows use Git-root-relative paths. A row for a file outside the Git root can have a `../` prefix. Source-generator output uses a stable document ID under `~generated` in its project directory. A compile item that MSBuild wrote into the project's intermediate directory uses the ID `<project dir>/~generated/<project>/msbuild/obj/<path in the intermediate directory>`. The ID does not contain the cache path, so it is the same on every machine. A compile item under `bin/`, or under `obj/` outside the intermediate directory, is excluded and counted in `excluded_document` rows.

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
| `--skip-analyzers` | No | Skip running Roslyn analyzer diagnostics during indexing (compiler diagnostics still run). |
| `--skip-diff` | No | Skip computing and persisting the semantic diff against the previous snapshot. `--mode=diff` still computes the diff live. |
| `--verbose` | No | Emit per-extractor timing lines to stderr. |
| `--force` | No | Re-extract even when the deterministic snapshot id already exists as a completed snapshot. The existing snapshot remains readable until its replacement completes. With `--strategy=incremental`, rebuild from the previous snapshot when documents change. A pinned snapshot is not rebuilt and the run stops with an error. User annotations remain in the workspace when symbols are removed. They appear again when the symbols return. Does not bypass identity computation: an identical workspace produces the same snapshot id. |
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
| `--context-lines=<n>` | No | Lines of context (symmetric expansion). Requires `--start-line=` or `--end-line=`. |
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
| `--cursor=<token>` | No | Continue from a previous page's `next_cursor`. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:outline -->

Also accepts the shared [read-command options](#read-command-options). Output includes `symbol_id`, `kind`, `fully_qualified_name`, `start_line`, `end_line`, `signature_start_line`, `name_start_line`, `is_partial`, `is_generated`, `declaration_count`, and `next_cursor` for pagination. `declaration_count` is the total across all pages.

---

### `--mode=diagnostics`

List diagnostics captured at index time for the snapshot: compiler diagnostics plus any diagnostics from analyzers referenced by the target project (`Project.AnalyzerReferences`, e.g. built-in SDK analyzers like CA1822). IDE-only code-style rules (e.g. IDE0005) are not included even when the target project's own build enables them (e.g. `EnforceCodeStyleInBuild` plus an `.editorconfig` severity). Roslyn's build-time compilation additionally gates `IDE0005` behind `GenerateDocumentationFile=true`, independent of anything Lurp does. **For unused-using-directive detection, query the compiler diagnostic instead: `--severity=hidden --id=CS8019`** ("Unnecessary using directive") — Roslyn emits `CS8019` only when the project generates an XML documentation file (`GenerateDocumentationFile=true`), matching the compiler build, so a default project without that setting returns no rows.

```
--mode=diagnostics --output-dir=<path> [--document=] [--project=] [--severity=<level>] [--id=] [--include-generated] [--limit=<n>] [--cursor=<token>] [--snapshot=<id>]
```

<!-- generated:flags:diagnostics -->
| Argument | Required | Description |
|---|---|---|
| `--document=<relative-path>` | No | Filter to diagnostics in this document. |
| `--project=<name>` | No | Filter to diagnostics in this project. |
| `--severity=<Hidden\|Info\|Warning\|Error\|all>` | No | Filter by severity: Roslyn `DiagnosticSeverity` names, matched case-insensitively, or `all` for every severity including `Hidden`. When omitted, `Hidden` diagnostics are excluded. Unknown severity values are rejected with an error instead of returning an empty result. |
| `--id=<code>` | No | Filter by diagnostic ID (e.g. `CS8933`). |
| `--limit=<n>` | No | Max diagnostics per page (default: 100). |
| `--cursor=<token>` | No | Continue from a previous page's `next_cursor`. |
| `--include-generated` | No | Include diagnostics in files matching generated filename patterns, snapshot documents with a leading `<auto-generated` or `<autogenerated` comment, compile items that MSBuild wrote into a project's intermediate directory, and out-of-snapshot `bin/**` or `obj/**` build outputs. Default excludes them. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:diagnostics -->

Also accepts the shared [read-command options](#read-command-options). The response includes `snapshot_id`, `document`, `project`, `severity`, `id`, `include_generated`, `diagnostics` (array with `project_name`, `document_path`, `in_snapshot`, `severity`, `id`, `message`, `start_line`, `start_column`, `end_line`, `end_column`), `diagnostic_count`, and `next_cursor` for pagination. `diagnostic_count` is the total across all pages. Diagnostics reflect compiler and analyzer state at index time, not re-evaluated diagnostics. See the column-number-base note above: `start_column`/`end_column` are 0-based.

An empty `--document=` counts as omitted: it filters nothing and echoes `document` as `null`, so a cursor issued without `--document=` continues a request with `--document=`. On MCP, `include_generated: null` counts as `false` and pairs with cursors issued for `false` or omitted. A non-empty document path keeps its forward-slash normalization on both surfaces.

`in_snapshot` is `true` when the diagnostic's document is one of the documents tracked by the resolved snapshot, `false` when it resolves outside that set (for example a linked file included via project reference but not itself indexed), and `null` when the diagnostic has no source location at all — a compilation-wide diagnostic (e.g. a missing required argument on the compiler invocation) that Roslyn does not attach to any document.

---

### `--mode=get-symbol`

Look up symbol metadata or source by view kind.

The signature ends before the body. A constructor body includes its `base` or `this` initializer. Properties, indexers and custom events include their accessor list and any trailing initializer in the body. Individual accessors have their own ranges. Expression bodies start at `=>`. Field, event and enum initializers start at `=`. The declaration keeps the final semicolon. Bodyless members have no body view. Older snapshots keep their stored ranges.

For a constant field or enum member, the metadata view and `find-symbol` include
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
| `--context-lines=<n>` | No | Lines of context for `--view=surrounding` (default: 3). |
| `--include-generated` | No | Allow resolving a symbol whose declarations are all source-generated, and include generated declarations in source views (`--view=metadata` always lists every declaration with its own `is_generated`). |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:get-symbol -->

Accepts the shared [read-command options](#read-command-options) except `--output=`. `--view=metadata` embeds the `freshness` block in its JSON payload and a `locations` array (lines 1-based); [`--mode=find-symbol`](#--modefind-symbol) gives the array shape, `declaration_count` and the `--include-generated` rule. The five source views write source bytes verbatim, so their freshness signal is the stderr line plus `--require-fresh`'s exit code. For a primary constructor, `declaration` and `signature` print the parameter list, and `body` fails with `ERROR: Source not found for symbol '<id>' with view 'body'.` because the constructor has no body. `outline` and `navigate` give the type name as its name position.

---

### `--mode=search`

Full-text search over source text and symbols.

```
--mode=search --query=<term> --output-dir=<path> [options]
```

<!-- generated:flags:search -->
| Argument | Required | Description |
|---|---|---|
| `--query=<term>` | Yes | Search term. Symbol search ranks exact simple names, name tokens or prefixes, simple-name substrings, then containing names or fully qualified names. Within each tier, production symbols sort first, with types ahead of members. `--cursor` continues the ranked list. |
| `--type=<all\|source\|symbol>` | No | Search scope (default: `all`). An unknown value is an error. |
| `--kind=<Type\|Method\|Property\|Field\|Event>` | No | Filter symbol results by kind (case-insensitive). An unknown value is an error. |
| `--limit=<n>` | No | Max results per scope (default: 20). |
| `--snippet-tokens=<n>` | No | Tokens in the window around the first match for source snippets (default: 64). The window always holds the whole match. |
| `--cursor=<token>` | No | Continue from a previous page's `next_cursor` (`--type=symbol` only). The cursor continues across all symbol match tiers. |
| `--include-generated` | No | Include source-generated symbols. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:search -->

Lurp quotes the query as an FTS5 phrase. This keeps punctuation from acting as
query operators. FTS5 matches the tokens in the phrase. Use [grep](#--modegrep)
for exact punctuation matches in source text.

In JSONL output, `result_count` counts the results on the current page.

With `--type=all`, the response returns at most `--limit` source results and at most `--limit` symbol results, and carries `truncated` in the JSON payload and the JSONL `meta` record (`truncated` over MCP): `true` when either scope has more results than the limit returned, `false` when both scopes fit, including when nothing matched. Summary output ends its count line with `truncated (more results exist)` in the `true` case. A truncated `all` response still has `next_cursor` set to `null`; there is no combined cursor. Raise `--limit`, narrow the query, or re-run with `--type=symbol` to page through symbol results with a cursor. Single-scope (`source` and `symbol`) responses do not carry `truncated`.

A source result holds the first match in the document text. The `snippet` window uses `--snippet-tokens` tokens (runs of letters and digits) around that match. The window always holds the whole match, even if the match uses more tokens. The `<mark>` and `</mark>` tags surround the match. The `…` character marks a cut end.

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
| `--cursor=<token>` | No | Continue from a previous page's `next_cursor`. |
| `--ignore-case` | No | Make the search case-insensitive (default: case-sensitive). |
| `--include-generated` | No | Include source-generated documents. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:grep -->

Also accepts the shared [read-command options](#read-command-options).

Output is JSON with `snapshot_id`, `query`, `ignore_case`, `results` (array of `{ document_path, start_line, start_column, end_line, end_column, line_text }` — lines 1-based, columns 0-based), `match_count` (total matches across every page), and `next_cursor`. Each result is one exact occurrence, ordered by `document_path` then `start_line`/`start_column`, so the same `start_line` can be passed to `get-source --start-line=` or `navigate --file= --line=` to re-resolve the location. Occurrences do not overlap: the search resumes after the end of each match, so `match_count` equals the number of replacements of a replace-all. `--ignore-case` compares the invariant upper case of each character (`OrdinalIgnoreCase`), so non-ASCII letters match.

---

### `--mode=find-symbol`

Resolve a symbol by full symbol ID, doc-comment ID, fully qualified name, or generic name without type parameters.

```
--mode=find-symbol --symbol=<name> --output-dir=<path> [options]
```

<!-- generated:flags:find-symbol -->
| Argument | Required | Description |
|---|---|---|
| `--symbol=<id>` | Yes | The symbol to look up. Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error. |
| `--include-generated` | No | Allow resolving a symbol whose declarations are all source-generated (`locations` always lists every declaration with its own `is_generated`). |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:find-symbol -->

Also accepts the shared [read-command options](#read-command-options).

`declaration_count` is scoped to the requested snapshot, so a non-partial type reports `1` however many historical declarations retention still holds; a partial type reports its true multiplicity in that snapshot.

The payload carries a `locations` array: one entry per declaration in the snapshot, each `{ document_path, start_line, start_column, end_line, end_column, is_generated }` (lines 1-based). This answers "where is X defined?" in one call, without a capsule. `locations` lists every declaration of the symbol in the snapshot, each with its own `is_generated`. `declaration_count` equals the number of entries. `--include-generated` decides only whether a symbol whose declarations are all generated resolves. In `--output=summary`, the first location prints as `path:start_line`. `--output=jsonl` prints `{"type":"meta","meta":{...}}` (`snapshot_id`, `freshness`), then one `{"type":"symbol","symbol":{...}}` record. `metadata` is an object with the extractor's snake_case metadata fields (for example `accessibility`, `is_static`, `return_type`).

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

Returns the innermost declaration whose span intersects the line (equal spans: not compiler-made first, then type, constructor, other member, accessor, then the owning project's document, then symbol id), with the symbol ID, the document path and version, and the exact source span. For its name and kind, pass `target.symbol_id` to `--mode=find-symbol` or `--mode=get-symbol --view=metadata`. The `target` carries both the character offsets (`full_start`/`full_end`/`name_start`/`name_end`, the exact-span contract) and 1-based `start_line`/`end_line`; a reported `start_line` resolves to the same symbol when no other declaration on that line has a smaller span or a better rank; for the other declarations on that line (the parameter properties of a record, the accessors of a property) the answer is the one with the smaller span or the better rank.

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

Output is JSON: `from_snapshot`, `to_snapshot`, `change_count`, `skipped_comparisons` and `changes[]` (`change_id`, `change_type`, `symbol_id`, `detail`, `created_at_utc`). The fields of `detail` depend on `change_type`: `edge_added` and `edge_removed` carry `source`, `target` and `kind`; `edge_location_changed` carries `source`, `target`, `kind`, `before` and `after` spans; for `attribute_changed`, an absent `attributes` key means an empty list. `--output=` is not accepted.

The CLI requires concrete snapshot IDs. It returns all changes in one response.
MCP `lurp_diff` accepts `"latest"` for either snapshot. It returns up to 100
changes per page by default. Use `limit` to set the page size. Pass
`next_cursor` as `cursor` to get the next page.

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
| `--direction=<downstream\|upstream>` | No | Traversal direction (default: `downstream`). Both directions exclude `Declares`, `Contains` and `TestedBy` by default. Use `--kinds=` to supply a different set. |
| `--kinds=<Inherits\|Implements\|References\|Contains\|Overrides\|Hides\|ExtensionReceiver\|Calls\|MethodGroupRef\|Constructs\|Reads\|Writes\|Returns\|Throws\|Catches\|Declares\|MayDispatchTo\|StaticallyCalls\|RoutesTo\|Registers\|Handles\|MapsTo\|TestedBy\|ReflectionTypeRef\|ReflectionMemberRef\|ReflectionNameCandidate\|ReflectionTargetUnknown>` | No | Comma-separated edge kinds to follow, matched case-insensitively. An unknown kind is rejected with an error. An empty value or an empty item (`Calls,`) is an error. Replaces the default set for the direction (see `--direction=`). |
| `--provenance=<compiler_proved\|framework_derived\|possible\|convention\|name_candidate\|runtime_unknown>` | No | Comma-separated provenance values to follow (e.g. `compiler_proved,framework_derived`). Pass `compiler_proved` to follow only compiler-verified edges: direct interface implementations, virtual/override `MayDispatchTo`, `Calls`, `MethodGroupRef`, `Constructs`, `Implements`, `Inherits`, `Overrides`. Excludes framework-derived DI (`Registers`), the name-candidate and unresolved-reflection edges (`ReflectionNameCandidate`, `ReflectionTargetUnknown`), and inherited-only dispatch edges. `framework_derived` also follows adapter-emitted edges, including middleware `Calls`/`Constructs`. Values are matched case-insensitively; an unknown value is rejected with an error. An empty value or an empty item is an error. |
| `--max-depth=<n>` | No | Maximum traversal depth (default: 3). |
| `--limit=<n>` | No | Most symbols per page (default: 50). A JSON or JSONL page also ends before it passes 40000 bytes. When more exist, the response carries `truncated.{reason,returned,total,remaining,cursor}`; `reason` is `limit` or `size`. |
| `--cursor=<token>` | No | Continue from a previous page's `truncated.cursor`. |
| `--exclude-generated` | No | Exclude source-generated symbols and evidence from the traversal. Generated evidence is included by default, so omitting this flag keeps the inclusive result. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:impact -->

Also accepts the shared [read-command options](#read-command-options).

Every response carries `symbols`: the reached symbols, each with its depth, `shortest_path_count`, a `frontier` flag and a deterministic `witness_path` from the anchor. `witness_path` is `{total_steps, hop_indexes}`: `hop_indexes` names the path's hops, first hop first, as indexes into the page's `hops` table. `hops` lists each hop of the page's witness paths once, keyed by source, target and edge kind, in order of first use. For each hop, `site_count` gives the total number of sites at the edge's highest provenance. `sites` lists up to the first 20 of those sites in source order. `groups` buckets those symbols by the first hop of their witness path, computed over *all* symbols before the page is cut. The first page carries at most 50 groups, and later pages carry none; `group_count_total` and `groups_truncated` describe the full set. Equal groups sort by the first-hop neighbor id: the target downstream, the source upstream. `semantic_causes` sits at the top level because it depends only on the anchor. `shortest_path_count` counts shortest symbol routes: parallel edges between two symbols (such as `Calls` and `StaticallyCalls` on a static call site) count once.

When an upstream traversal runs, the members of a type anchor are additional starting points at depth zero, whatever the edge-kind set — even when `Declares` is selected; the type's own incoming `Declares` edge then still counts as an ordinary hop to its container. When a downstream traversal excludes `Declares`, the members of a type anchor are likewise depth-zero starting points. A property or event anchor always adds its accessors as depth-zero starting points in both directions, whatever the edge-kind set. A witness can start at one of those points. For property and event accesses, a witness can cross to an accessor body while keeping the recorded endpoints and source location of each edge.

With `--exclude-generated`, generated evidence cannot seed, bridge or extend the traversal in either direction: a symbol whose declarations are all generated is not admitted at any depth, a generated-only anchor does not resolve, and a mixed relation shows its highest visible site and grade as in [`--mode=context`](#paths-topology-and-tier-order). Omitting the flag keeps the inclusive default. Over MCP the same switch is `exclude_generated: true`; omitted, `null` and `false` include. A paging cursor binds the visibility setting that issued it, so a cursor from one setting is rejected under the other.

Top-level fields: `snapshot_id`, `freshness`, `symbol_id`, `direction`, `max_depth`, `symbol_count_total` (reached symbols on all pages; the anchor is not included), `frontier_count` (reached symbols at `--max-depth` that have followable edges beyond their witness path), `offset`, `group_count_total`, `groups_truncated`, `groups`, `semantic_causes`, `semantic_causes_truncated`, `truncated` (`null`, or `{reason,returned,total,remaining,cursor}` with `reason` `limit` or `size`), `hops` and `symbols`. Symbols come in depth order, then symbol ID, and the cursor pages over that order. A cursor from a 1.x or 4.1.0 build is rejected.

`--output=summary` prints a header line, then `symbols: <total> total, <returned> in this page (offset N); <groups> distinct first hop(s); <frontier> at max depth`, one row per group with display names, and the truncation hint. `--output=jsonl` prints one `{"type":"meta","meta":{...}}` record (the response without `symbols`, so with the `hops` table), then one `{"type":"symbol","symbol":{...}}` record per symbol on the page. The summary lists the groups of the first page and the number of first hops that it does not list.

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
| `--relations=<Inherits\|Implements\|References\|Contains\|Overrides\|Hides\|ExtensionReceiver\|Calls\|MethodGroupRef\|Constructs\|Reads\|Writes\|Returns\|Throws\|Catches\|Declares\|MayDispatchTo\|StaticallyCalls\|RoutesTo\|Registers\|Handles\|MapsTo\|TestedBy\|ReflectionTypeRef\|ReflectionMemberRef\|ReflectionNameCandidate\|ReflectionTargetUnknown>` | No | Comma-separated edge kinds to list and count, matched case-insensitively. An unknown kind is rejected with an error. Default: impact traversal kinds (all except `Declares`, `Contains` and `TestedBy`). |
| `--dispatch=<direct\|polymorphic>` | No | Comma-separated dispatch routes to keep, matched case-insensitively: `direct` keeps rows with no bridge, `polymorphic` keeps rows reached through a bridge. Default: both. |
| `--projects=<list>` | No | Comma-separated project or assembly names to keep, matched case-insensitively. An unknown name is an error listing the snapshot's projects. |
| `--exclude-tests` | No | Exclude rows whose far symbol belongs to a test project (a project that references a test framework). |
| `--name-contains=<text>` | No | Keep rows whose far symbol simple name contains this text (case-insensitive ordinal). Namespace and containing type names do not match. |
| `--group-by=<project\|relation\|dispatch_route>` | No | Comma-separated group keys, matched case-insensitively: `project`, `relation` or `dispatch_route`. Groups sort by direction and then the keys in the given order. With it, `--limit` counts groups, each group lists its counts and `rows` is null. |
| `--evidence=<none\|signature\|site_line\|member_body>` | No | Evidence to attach to listed rows: `none`, `signature`, `site_line` or `member_body` (default: `none`). `signature` and `member_body` reuse the get-symbol signature and body views; `site_line` slices the whole source lines of each listed site. |
| `--evidence-name-contains=<text>` | No | List only rows whose far symbol simple name contains this text (case-insensitive ordinal) and attach their evidence. Requires `--evidence=` other than `none`; never changes a count. |
| `--limit=<n>` | No | Most rows per page, or groups per page with `--group-by=` (default: 50, max: 500). |
| `--cursor=<token>` | No | Continue from a previous page's `next_cursor`. The cursor is bound to the snapshot, anchor, filters and order. |
| `--include-generated` | No | Include source-generated symbols. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:query -->

\* Either `--symbol` or both `--file` and `--line` must be provided.

Also accepts the shared [read-command options](#read-command-options).

Without `--direction=`, the response is the anchor-only view. `anchor` carries `symbol_id`, `fqn`, `kind`, `project`, `signature`, `spans` and `line_count`. `facets` has one row per direction and relation: `direction`, `relation`, `symbols`, `relationships`, `sites`, `exact` and `sites_exact`. `unresolved` reports the visible `runtime_unknown` site rows of `Registers` marker relations (`edges` self-loops and the legacy `runtime:unknown` target) in the registration scope of the anchor: `sites`, `relationships`, `unlocated`, `exact` and `by` rows of `{subject, form, sites}`. `subject` is `anchor` for a seed or its declaring type and `registering_owner` otherwise; `form` comes from `edge_sites.registration_json` (`null` for a pre-3b site). A marker without site rows counts in `unlocated` and makes `exact` false. `unmodeled` lists visible `ReflectionTargetUnknown` site rows from seed sources (`source` `ReflectionTargetUnknown`, `scope` `seed`) and `binding_incompleteness.occurrence_count` for unobservable reasons in the overlapping `anchor_documents` and `caller_projects` scopes (`source` `binding_incompleteness`); each entry carries `sites`, `exact` and the contributing `reasons` (scopes are not summed). `scan` reports `stop_reason`, `examined_edges`, `pending_edges` and `nodes`; `snapshot_id` and `freshness` are top-level. The walk uses the default impact relations and both direct and polymorphic dispatch. Recursion and edges whose far end is a seed are not rows. Sites come from the same displayed-site rule as impact; `--include-generated` controls generated evidence for facets, markers and unmodeled sites.

With `--direction=`, the response is a selection page. `facets` is `null`; `rows` lists the page and `counts` holds `{symbols, relationships, sites}` rows of `{matched, excluded, shown, shortened, remaining, exact}`. `facets` and `counts` separate the selected population from the rows on the page: `matched` is the filtered population, `excluded` is the rows the dispatch or node filter removed, `shown` is the units on this page, `shortened` counts the rows whose evidence was cut to fit, and `remaining` is the units of the filtered population not yet shown before or on this page. A page ends at `limit` rows (`page_end` `limit`), before the 40,000-byte page budget (`size`), or before evidence whose distinct source documents would pass the 4,000,000-byte per-page source cap (`source_cap`); `page_end` is `null` on the last page. `next_cursor` continues after the last row on the page and is `null` on the last page. The cursor is bound to the snapshot, resolved anchor, direction, relations, dispatch, projects, test filter, name filter, evidence name filter, group order and generated setting; a cursor from another query is rejected with an invalid-cursor error. `--relations=` selects edge kinds (`edges.kind`), `--dispatch=` keeps `direct` rows (no bridge) or `polymorphic` rows (at least one bridge), and `--projects=`, `--exclude-tests` and `--name-contains=` filter the far symbol by assembly simple name, the test-project reference rule, and the simple name from `snapshot_symbols.fqn` and `symbols.symbol_id` respectively. An unknown project name is an error listing the snapshot's projects.

With `--group-by=`, the page unit is a group: `groups` lists the page in group-key order and `rows` is `null`. Each group carries `direction`, the requested keys (`project`, `relation`, `dispatch_route`, null when not requested), `symbols` (distinct far symbols), `relationships` (distinct relationships), `sites` (distinct sites), `exact`, `sites_exact` and `rows` (empty unless `--evidence=` and `--evidence-name-contains=` select rows). A group whose listed rows exceed the page budget or contain a shortened row ends the page on that group; the cursor records the group key plus the row key and resumes the remaining rows of that group. The group key is `direction` followed by the requested keys in flag order; `--limit` counts groups. `exact` is false when that direction's scan stopped at a cap, and `sites_exact` is false when `exact` is false or a group relationship is unlocated. `counts` holds the units in the groups shown on the page, and `next_cursor` continues after the last group.

Each row carries `direction`, `dispatch_route`, `relation`, `provenance`, `symbol` (`{symbol_id, fqn, kind, project, signature}` from `snapshot_symbols`, `symbols` and `metadata_json.signature`), `relationship_source_id`, `relationship_target_id`, `site_count`, `unlocated`, `sites` (up to 20, 1-based lines), `evidence` and optional `shortened`. A relationship whose far end is a seed is not a row. `dispatch_route` is `direct` when no bridge lies on the row's path, `via_framework` for a `Handles` or `RoutesTo` bridge, `via_contract` for a `MayDispatchTo` bridge whose source member's declaring type has `type_kind` `Interface`, and `via_override` for any other `MayDispatchTo` bridge. A row reachable through several routes takes `via_contract`, then `via_override`, then `via_framework`. Rows sort by direction, route, relation, far symbol ID, relationship source ID and relationship target ID. Sites come from the same displayed-site rule as impact, and an unlocated relationship makes the site count a lower bound.

`--evidence=` selects `none` (default), `signature`, `site_line` or `member_body`. `signature` and `member_body` slice each listed row's far symbol through the same stored view ranges as `get-symbol` (`member_body` adds the body view, or a `body` evidence entry with reason `no_body` when the declaration has no body). `site_line` slices whole source lines for each listed site; a site whose document is absent from `snapshot_documents` gets an evidence entry with reason `document_not_indexed`. Spans are deduplicated across the page by `(document version, byte start, byte end)` and numbered `s1`, `s2`, ... in first-use order in the top-level `sources` table: `{id, document, start_line, end_line, text, ranges}`. Rows reference span IDs in `evidence` entries `{view, source_ids, reason, site}`. `--evidence-name-contains=` narrows the listed rows with the same simple-name rule as `--name-contains=` and never changes a count. When the first row alone does not fit the page budget, its evidence is shortened to the signature plus the first body lines; its source carries `ranges` of delivered and pending line ranges, `shortened` is `true`, and `next_cursor` resumes at the pending `(ResumePartIndex, ResumeLine)`. Evidence for only the listed rows is loaded, with one span statement per view and one document statement per page.

The caps apply per direction: 20,000 examined edges and 10,000 distinct nodes. When a scan stops, `scan.stop_reason` is `edge_cap` or `node_cap` (edge cap first when both apply), and the affected counts are lower bounds with `exact` or `sites_exact` false. `pending_edges` is the pre-count of the level that stopped a scan.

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
| `--content-budget=<n>` | No | Token budget for capsule content (default: 8000, or 16000 when the anchor resolves to a type (from `--symbol=` or `--file=`/`--line=`) and `--content-budget=` is omitted: a type's callee/caller tiers scale with member fan-out, so the default is kind-aware. An explicit `--content-budget=` is always honored as-is). Even at 16000, a large type anchor can still exhaust the budget before its lowest-priority tiers are reached (typically `relevant_tests` and `second_degree_context`). That is not a failure to budget away: refetch those tiers on their own with `--tier=`, e.g. `lurp --mode=context --symbol=<symbol-id> --tier=relevant_tests` (see `--tier=` below). Reported as `estimated_tokens`: anchor and item source plus the serialized weight of the substantive non-source sections (paths, semantic causes, constraints, topology, completeness, verification, uncertainties, likely change sites, affected public surfaces, inclusion reasons). Counted characters are summed first and divided by three once: an item with no source counts 160 characters, the anchor counts its source length alone, and each substantive section counts its compact JSON length, so a budget of N allows up to 3N+2 counted characters. `suggested_verification` and `uncertainties` are assembled before the final pass and share a reserve of at most 3×min(N/4, 500) additional serialized characters, split half and half between the lists with unused space going to warnings first and then to verification; `suggested_verification` keeps whole entries in order, `uncertainties` is grouped by kind with every group header and full count kept while items drop from the largest group first, and each cut list leaves one `budget_exhausted` record in `omitted_tiers`. Per-item identity/provenance framing is navigation metadata and is not counted, so the emitted file is larger than `estimated_tokens`: size a context window from `estimated_artifact_tokens`. Over-budget capsules stop at the first cut that fits: incoming paths are bounded to the first three whole paths, then outgoing paths, then semantic causes to ten (each `summarized`), checking the fit after each bound; tier-item source is then capped at 800 characters one item at a time from the lowest-priority tier up, tail item first; the lowest-priority non-tier sections are then cleared greedily (`budget_exhausted`), with `suggested_verification` trimming from its end and discretionary uncertainty items dropping from the largest group first; remaining tier items drop one tail item at a time from the lowest-priority tier up, and the anchor source is bounded last. When a cut removes the items or paths behind a warning or suggestion, the two lists are recomputed for the surviving scope. `uncertainties` are bounded inside the reserve before the final pass and counted in the measure throughout. Every truncated category is declared in `omitted_tiers`. The anchor is never dropped. |
| `--max-hops=<n>` | No | Maximum graph hops to expand (default: 3). |
| `--scope=<label>` | No | Logical scope label recorded on the anchor (default: the symbol ID). |
| `--affected-project=<name>` | No | Repeatable. A project affected by the change. May be repeated. |
| `--tier=<contracts\|direct_callees\|direct_callers\|registered_implementations\|relevant_tests\|second_degree_context\|surrounding_source>` | No | Fetch ONE tier on its own instead of a capsule, with no token budget applied: this is how a capsule's `omitted_tiers` `budget_exhausted` entry is acted on. `--tier=` cannot be combined with `--intent=`, `--content-budget=` or `--affected-project=`; `--cursor=` requires `--tier=`. |
| `--tier-limit=<n>` | No | Most items per tier page (default: 25). A JSON or JSONL page also ends before it passes 40000 bytes; `page_end` says which bound ended it. |
| `--cursor=<token>` | No | Continue a tier from its `next_cursor` (`--tier` only). |
| `--completeness-detail` | No | Emit per-document `binding_incompleteness` rows. Without it, completeness carries a deterministic reason/project rollup (`binding_incompleteness_summary`) plus the total. |
| `--include-generated` | No | Include source-generated symbols. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:context -->

\* Either `--symbol` or both `--file` and `--line` must be provided.

Also accepts the shared [read-command options](#read-command-options).

A tier fetch and a capsule take different inputs. `--cursor=` requires `--tier=`: a nonempty cursor with no tier is an error. `--tier=` cannot be combined with an explicit `--intent=` (including `inspect`, the capsule default), a supplied `--content-budget=`, or a nonempty `--affected-project=` selection. Each combination is an error naming both inputs. Over MCP the names are `cursor` and `tier`, and `tier` with `intent`, `content_budget` or `affected_project`. Omitted and empty values count as absent: `--cursor=` with no tier assembles a capsule, and `--content-budget=` or `--affected-project=` with `--tier=` fetches the first tier page. On MCP, `null` and an empty `affected_project` array count as absent too. `--max-hops=`, `--tier-limit=`, `--scope=`, `--include-generated` and `--completeness-detail` are not rejected with `--tier=`.

Lurp writes the capsule to `<output-dir>/capsule-<sanitized-id>-<hash>.json` and prints it to stdout. Lurp shortens long symbol IDs in the file name. The `--quiet` and `--output=summary` flags change what Lurp prints to stdout.

The suffix uses the first 16 hexadecimal characters of the SHA-256 hash of the capsule request key. The key includes the resolved symbol ID, snapshot ID, intent, effective content budget, maximum hops, scope, sorted unique affected projects, `--include-generated`, and `--completeness-detail`. Equivalent requests for the same symbol and snapshot reuse the same file name.

The top-level JSON records `snapshot_id`, `tool_version`, and `output_schema_version`. Use `status` to check the file's origin. Lurp writes a sibling `.tmp` file and moves it atomically over the target. This keeps the previous file intact if the write fails and prevents readers from seeing a partial file.

#### Paths, topology and tier order

`incoming_paths` and `outgoing_paths` hold **witness paths**, not every simple path. Lurp keeps a deterministic witness for each symbol reached within `--max-hops`. A property or event can be expanded through different accessors when the traversal reaches it through different access modes. A capsule emits the witness path of each reached symbol that no other emitted path passes through, so no emitted path is a prefix of another. A path that ends at `--max-hops` with followable edges beyond it carries `truncated: true` and `truncation_reason: "max depth reached"`. For each hop, `site_count` gives the total number of sites at the edge's highest provenance. `sites` lists up to the first 20 of those sites in source order. Over the budget, incoming paths are bounded to the first three whole paths first, then outgoing paths likewise, checking the fit after each bound and stopping at the first fit; a bound that fits leaves the other direction's paths untouched. A bounded direction drops the rest (`summarized`). It never cuts a path.

Both path directions use the default impact filter, which excludes `Declares`, `Contains` and `TestedBy`. Outgoing paths start from the anchor and, for a type, property or event, its depth-zero members or accessors. Incoming paths start from the same depth-zero points, so a type anchor's incoming paths include its members' callers. With `--include-generated` off, which is the capsule default, path traversal uses only visible evidence: a symbol whose declarations are all generated is not admitted at any depth, as a seed, through an accessor bridge, as a dispatch marker or witness, or as test evidence, so a generated caller cannot lead a path to a handwritten caller. A mixed declaration stays. For a relation with both generated and handwritten sites, the hop shows the first site of its highest visible provenance and lists the visible sites at that provenance, up to 20 with `site_count` giving the visible total; a relation with only generated sites disappears. Type arguments and receiver-type constraints are stored per site, so excluding generated evidence uses the union of visible sites and a handwritten winner does not keep bounds from a hidden generated site. Snapshots below fact generation 61 fall back to the relation's stored union.

`topology` is `null` on a gap capsule, where no symbol resolved and no topology walk ran; the field stays present. `topology.current` reports the reach before the budget trim: `incoming_symbol_count` and `outgoing_symbol_count` (reached symbols), `incoming_witness_path_count` and `outgoing_witness_path_count` (witness paths), and `total_hop_count` (hops over those witness paths). `--output=summary` prints the trimmed counts as `incoming_witness_paths` / `outgoing_witness_paths`.

`semantic_causes` lists the anchor's persisted semantic changes in the capsule's snapshot (`from_snapshot_id`, `to_snapshot_id`, `change_type`, `symbol_id`, `detail`) once, at the top level; paths carry none. Over the budget, after the path bounds, the list is cut to the first 10 and `omitted_tiers` names `semantic_causes` as `summarized`; if a path bound already fits, the list is untouched.

`direct_callers` contains callers and framework entry points (`RoutesTo`, `Handles`) at depth one.
`second_degree_context` contains callers from depth two through `--max-hops`.
Calls, constructions, method-group references, reads and writes count at each hop. Framework
entry points are hops like any other: traversal continues past a `Handles` or `RoutesTo`
source, so the code that constructs the handled request and the route that reaches the
action appear at their own depths, and dispatch evidence stays on the route through
those later hops.
A `RoutesTo` source is a Route item: it has no source text or declaration location, and its
`route://` id is not a stored symbol, so `--symbol=` rejects it. A route ID can contain `?` for a part that Lurp cannot read.
Access through an interface or virtual method, property or event adds a dispatch
hop only when the access supports that implementation. A call needs the dispatch
marker for the same source and static member and usable persisted receiver-type
constraints that the implementation's declaring type satisfies (a subtype witness
counts only when every mapping in the chain is `possible`). A read or write needs
the marker and the matching accessor role; with no persisted bounds a marked
access counts as global evidence, and with bounds they must accept the
implementation. A dispatchable access on a constructed invariant interface also
stores that interface's ordered type-argument tuple at its site. For an access
and a mapping on the same original interface member, one visible site must pass
both checks: comparable closed tuples need equal arity and ordinal equality at
every position, receiver bounds and tuple never come from different sites, and
missing, open, malformed, unknown or inconclusive tuples keep the receiver-only
decision. Tuples from unrelated interfaces in a chain are never compared. A base
call, an unmarked call and a call with no usable receiver constraints still
reach the static member, but they add no dispatch hop and no `direct_callees`
candidate; a lone marker likewise reaches only its own target.
The same decision gates the impact frontier, so a rejected dispatch relation
alone does not mark a symbol as a frontier. A method-group reference travels as
a reference in impact, `direct_callers` and `second_degree_context` in both
directions, but it adds no dispatch candidate in `direct_callees`. A lookup that
starts at the dispatch member itself, with no access claim, still lists its
implementations. `relevant_tests` uses the shortest distance
to a covered symbol. A type capsule omits callers inside the type and its
nested types. `direct_callers`, `second_degree_context` and `relevant_tests` sort by
depth, then by symbol ID.

The other four tiers sort before a symbol is deduplicated, so their order does not
depend on the stored edge order (`edge_id` order) or on insertion order. All ID and
path comparisons are ordinal. Their anchor scope is the anchor first, then the
distinct members that a type anchor declares, or the distinct accessors of a
property or event anchor, in symbol-ID order. A symbol appears once, at its first
position in this order, so the edge kind and provenance it carries come from the
first edge to it in this order. Within each group below, edges sort by neighbor ID
(the target for an outgoing edge, the source for an incoming edge), then edge kind,
then provenance, then site. A site sorts by document path, then numeric start line,
start column, end line and end column. An edge with no site sorts after an edge
with a site. Remaining ties sort ordinally by source and target ID.

- `contracts`: the anchor scope in order. For each symbol, the targets of outgoing
  `Inherits`, `Implements` and `Overrides` edges come first. The sources of incoming
  proved interface `MayDispatchTo` edges come next.
- `direct_callees`: the direct targets across the anchor scope come first. They sort
  by call site (document path, then numeric start and end), with a missing site
  last, then by target ID, edge kind, provenance and source ID. The `MayDispatchTo` candidates
  come next. They sort by dispatch call site in that same site order, then by
  the actual dispatch source ID (the accessor for a property or event access,
  not the member the access names), then by mapped candidate ID. Remaining
  ties sort ordinally, so the first candidate for a shared target — and the
  grade it carries — does not depend on stored edge order.
- `registered_implementations`: each symbol of the anchor scope, followed by its
  declaring types in symbol-ID order. For each symbol, the sources of incoming
  `MayDispatchTo` and `Registers` edges come first. The targets of outgoing
  `MayDispatchTo`, `Handles` and `Registers` edges come next.
- `surrounding_source`: the `Declares` and `Contains` edges of the containing
  declaration. For a nested type anchor, its own members and nested types come
  first. The nested types that its containing type contains come next.

`likely_change_sites` sorts by rank, then path, then role, then symbol ID.
`suggested_verification` groups the distinct covering tests by the indexed
project of the test. One test in a project keeps its exact
`FullyQualifiedName=<Test>` entry, with the distinct test count in its
description. Tests in one class keep one class-filter
(`FullyQualifiedName~<Class>`) entry, with the class's distinct test count in
its description. Tests in several classes of one project keep one project
entry: its `test_id` is `project/<normalized path>`, its description names the
project path and the distinct test count, and its command is
`dotnet test "<project path>"` with no filter. When the project path is
unknown or conflicting for an assembly, tests group by assembly and class
instead, with the indexed solution as the command target when one is stored.
Entries sort by the normalized project path of the test, class or project,
then by that full ID. A full-suite entry, when present, comes first.
`uncertainties` is a list of kind groups `{kind, count, items}` in the
detector's collector order, with entries grouped by their relationship kind.
Within one group, entries sort by their symbol ID list in order, then by
description. The source and target order inside an entry does not change.
Every group with at least one uncertainty keeps its header and full `count`;
a budget cut removes items from the end of the groups, largest group first
with ties in group order, and never removes a group header.

#### Source appears once

A capsule delivers each piece of source once.

- `affected_public_surfaces` lists references, not source. Each entry has
  `symbol_id`, `fully_qualified_name`, `kind`, `provenance`, the location
  fields (`document_path`, `start_line`, `start_column`, `end_line`,
  `end_column`) and `from_tier`. `from_tier` names the section that holds the
  source: `anchor`, `contracts`, `direct_callers` or
  `registered_implementations`. Every reference points into a section the
  capsule retains. If a budget cut removes the section a reference named, the
  reference is rebuilt from another retained section that holds the same
  symbol, or dropped when none does. If `contracts`, `direct_callers` or
  `registered_implementations` loses items to the budget, the
  `affected_public_surfaces` record is `budget_exhausted` even when references
  remain, and it is also `budget_exhausted` when the budget drops the section
  itself. Bounding retained item source (`summarized`) does not change the
  record, because every retained ID is still present. With no budget cut, an
  empty section is `unresolved` when friend or binding facts are missing and
  `empty` otherwise.
- `surrounding_source` leaves out a sibling when the anchor source already
  holds all of its source: every source span of the sibling lies inside a
  span of the anchor in the same document version. Examples are the members
  of a type anchor (in every declaration part) and the accessors of a
  property or event anchor. A sibling outside the anchor stays, for example
  a nested type that the containing type of a nested type anchor also contains.
- If the budget then cuts the anchor source, the anchor no longer delivers
  the siblings that were left out. The `surrounding_source` record (`empty` or
  `unresolved`) then becomes `budget_exhausted`, and
  `inclusion_reasons["omitted_tiers_budget_exhausted"]` states that an omitted
  tier can be fetched for this anchor, following `next_cursor`. The CLI
  summary adds the `--tier=` form.
  `inclusion_reasons["omitted_tiers_unresolved"]` stays only while another
  record is `unresolved`.
- `--tier=surrounding_source` (CLI) and `tier=surrounding_source` (MCP) carry
  no anchor source, so their pages list every sibling.

#### Capsule token estimates

A capsule reports two different numbers, and they are not interchangeable:

| Field | What it measures | Use it for |
|---|---|---|
| `estimated_tokens` | **Content only**: anchor and item source plus the serialized weight of the substantive non-source sections (paths, semantic causes, constraints, topology, completeness, suggested verification, uncertainties, likely change sites, affected public surfaces, inclusion reasons). Counted characters are summed first and divided by three once, rounding down: an item with no source counts 160 characters, the anchor counts its source length alone, and each substantive section counts its compact JSON length with nulls omitted, so a budget of N allows up to 3N+2 counted characters. Per-item identity/provenance framing (symbol IDs, fully-qualified names, edge kinds, provenance, coordinates) is navigation metadata and is not counted. | Understanding what `--content-budget` bounded. This is the budget basis. |
| `estimated_artifact_tokens` | The **whole delivered capsule** (serialized length ÷ 3), framing included. The CLI measures the indented capsule file. `lurp_context` measures the compact capsule JSON inside `content[0].text`. | Sizing a context window. |

Both numbers are a model-neutral, character-based size hint (characters ÷ 3).
`estimated_tokens` divides its summed counted characters by three once, so
rounding happens a single time for the whole capsule, and
`estimated_artifact_tokens` divides the whole serialized length by three.
They are not a token count for any model: Lurp does not know which model reads
the capsule and ships no tokenizer. The divisor 3 was chosen once, from
measurements on eNoteV2 capsules (whole file, characters per token): OpenAI
`o200k_base` 3.82–4.02, OpenAI `cl100k_base` 3.86–4.08, DeepSeek V4.1-Flash
3.17–3.51. Claude was not measured. 3 is below every measured value, so the
hint errs large, which is the safe side when you size a context window. The
model provider counts the real tokens.

`estimated_artifact_tokens` is always the larger of the two, typically by a wide
margin on capsules with many small items. It is reported, never budgeted
against: budgeting on the whole serialization was measured to force dropping
whole tiers (`direct_callees`, `registered_implementations`, `surrounding_source`)
at realistic budgets, which is a worse capsule for the same context cost.

Population order decides what the budget sees. `suggested_verification` and
`uncertainties` are both assembled before the final budget pass, so both count
toward `estimated_tokens` — an empty list counts its two JSON characters — and
both can be dropped to fit (`omitted_tiers`, category `suggested_verification`
or `uncertainties`, reason `budget_exhausted`). In the final pass the
verification list trims from its end, and uncertainty items drop from the
largest group first (ties in group order; a leading `location_gap` item is
never trimmed). When a cut removes the items or paths behind a warning or
a suggestion, both lists are rebuilt from the warnings and suggestions eligible
for the surviving scope, capped at the item counts shown before the cut and
re-bounded inside the same shared reserve, so a warning whose count, project
list or symbol group changed is shown in its updated form and items already
removed for the budget are not restored. Enforcement stops at
the first cut that fits, so a capsule that fits after an early bound keeps its
later sections untouched. When only mandatory framing, the recovery reason,
an unresolved explanation and required gap evidence remain, `estimated_tokens`
reports that floor honestly instead of claiming the budget. The two lists share one hard ceiling inside the
non-tier reserve: at most 3R additional serialized characters in total, where
R is `min(budget/4, 500)` tokens. Each list starts with half the allowance
(the odd character goes to `uncertainties`); unused space then goes to
`uncertainty` items first and to `suggested_verification` after it.
`suggested_verification` keeps a whole ordered prefix only, at its entries'
serialized costs including escaping; `uncertainties` keeps every group header
and trims items largest group first; a cut list leaves exactly one
`budget_exhausted` record. Every group keeps its full `count` even when its
`items` list is cut or empty. The one exception is a gap capsule: its single
`location_gap` warning item is retained even when the reserve is zero, because
it explains the missing anchor.
`suggested_verification` groups its entries by indexed project, as described
under tier order above: a class filter runs every test in its class, a project
command runs the whole project, and without a stored project path (a snapshot
from before 4.0.0) the command names the indexed solution instead.
`estimated_artifact_tokens` is stamped last, over the delivered capsule, so it
includes both sections.

The same two numbers are restated under an advisory `token_estimate` block:
`budget_basis` mirrors `estimated_tokens` and `delivery` mirrors
`estimated_artifact_tokens`, so a consumer reading only the JSON payload can
distinguish the budget basis from the delivery size without the surrounding
prose.

#### Reading `omitted_tiers`

`omitted_tiers` carries **exactly one terminal record per category**, describing
the emitted capsule rather than the history of how it settled. Reasons:

| Reason | Meaning |
|---|---|
| `empty` | Proved absence. The relation was observable and there is none. Safe to act on. For `surrounding_source`, the absence is of siblings outside the anchor source (see "Source appears once"). |
| `unresolved` | Lurp could not observe the relation. A gap capsule marks every tier this way. |
| `depth_bounded` | Not examined. `second_degree_context` holds callers from depth two, so it needs `--max-hops` of two or more. At `--max-hops=1` the tier is not examined. It is not a proved absence and not a binding loss. |
| `unmodeled_construct` | The tier is empty because an unmodeled registration form exists (see Declared boundaries). It is not proof that no relation exists. |
| `summarized` | Present but bounded: only the first paths kept, causes cut to ten, item source truncated at the per-item cap, or anchor source truncated. |
| `budget_exhausted` | Bounded by budget. **With items still present in the section**, the included items are a complete greedy prefix of the tier in its relevance order. The source of a kept item can also be truncated at the per-item cap; the record stays `budget_exhausted` because items are still missing. **With no items**, the tier was fully omitted. |

For contracts, direct callees and surrounding source, Lurp checks for binding
loss in the anchor documents. For callers, relevant tests, registered
implementations and affected public surfaces, it checks the anchor project and
all projects that reference it directly or transitively. If the binding reader
is unavailable, Lurp cannot confirm absence in either scope. A binding loss
with no document path covers its whole project. If Lurp cannot recover that
project's documents, the loss also makes the anchor documents unobservable.
Assembly names match without regard to case.

Both `budget_exhausted` shapes are recovered the same way: fetch that one tier
on its own, unbudgeted (CLI `--tier=<category>`, MCP `tier=<category>`), and
follow `next_cursor` for further pages. The capsule's
`inclusion_reasons["omitted_tiers_budget_exhausted"]` states this in
surface-neutral terms — an omitted tier, this anchor, `next_cursor` — with no
CLI flags, and it is retained even when budget pressure clears every other
inclusion reason. The omitted tier itself is the `omitted_tiers` record for
the category. Sections that no tier fetch serves state a larger content
budget as their recovery there too (CLI `--content-budget`, MCP
`content_budget`). A section only shortened to fit — bounded paths, causes
cut to ten, or a cut anchor — states the same larger-budget recovery in words
that say it was shortened rather than dropped, and the recovery reason is
charged in `estimated_tokens`, including when the anchor cut is the last cut.

`depth_bounded` is recovered differently. Re-run with `--max-hops` of two or
more. Fetching `second_degree_context` at the same hop limit returns the same
empty page, and a larger `--content-budget` does not examine the tier either.

A missing section is not the same as an empty one. When the enforcer drops
`topology` or `completeness` they are omitted from the JSON entirely rather than
serialized with zeroed counts, because zeroed counts read as a positive claim
("no incoming references") that the capsule has not established. The
corresponding `omitted_tiers` record is the authority.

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

`status` never migrates the database. When the database schema version is not the one this build needs, `status` still exits 0: the text output prints both versions and the `--mode=index` hint, and `--json` returns the same key set with `schema_version_expected`, `schema_version_mismatch` and `schema_version_note` (`indexed` and `latest_failure` are `null`; see [Schema version of the database](#schema-version-of-the-database)).

`status --json` prints the same keys in every branch; a key with no value in a branch is `null` (`indexed` is `null` in the schema-mismatch branch, `false` when not indexed, and `true` when indexed; `schema_version_mismatch` is `true` in the schema-mismatch branch, `null` when no database exists, and `false` otherwise; `freshness_checked` is `true` only when checked against a workspace; `latest_failure` is `null` in the schema-mismatch branch).

Without `--detail=documents` (or `all`), the manifest summarizes both document
maps: `document_count` replaces `document_versions`, `project_document_counts`
(project name to document count) replaces `project_documents`, and
`documents_note` names the flag that restores both maps. In MCP, `lurp_status`
with `sections=documents` (or `all`) restores them.

The manifest always carries a completeness block (`binding_incompleteness_summary`
plus `binding_incompleteness_total`); `--detail=completeness` (or `all`) adds the
per-document `binding_incompleteness` rows. In MCP, `lurp_status` with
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
| `--cursor=<token>` | No | Continue from a previous page's `next_cursor`. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
<!-- /generated:flags:get-annotations -->

Accepts the shared [read-command options](#read-command-options). `--symbol=` and
`--document=` are enforced as mutually exclusive. `--document=` returns the annotations
whose `document_path` is that document and the annotations of every symbol that has a
declaration in it, user annotations included. With neither, all annotations in the
snapshot are returned.

The JSON payload is `{ snapshot_id, symbol_id, document, kind, annotations,
annotation_count, next_cursor, freshness }`; each annotation is `{ annotation_id, symbol_id,
kind, value, document_path }`. `annotation_count` is the total across all pages. When more results remain than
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
--mode=dead-candidates --output-dir=<path> [--project=<name>] [--document=<path>] [--kind=<Type|Method|Property|Field|Event>] [--limit=<n>] [--cursor=<token>] [--snapshot=<id>] [--include-public] [--include-generated] [--include-tests]
```

<!-- generated:flags:dead-candidates -->
| Argument | Required | Description |
|---|---|---|
| `--project=<name>` | No | Filter to this project (assembly simple name, e.g. `eNote.API`). |
| `--document=<relative-path>` | No | Filter to symbols declared in this document (forward-slash, relative to the solution root, not the repo root). |
| `--kind=<Type\|Method\|Property\|Field\|Event>` | No | Filter by symbol kind (case-insensitive). |
| `--limit=<n>` | No | Max dead candidates per page (default: 50, max: 200). A JSON or JSONL page also ends before it passes 40000 bytes; `page_end` says which bound ended it. |
| `--cursor=<token>` | No | Continue from a previous page's `next_cursor`. |
| `--snapshot=<id>` | No | Snapshot to use (default: latest, or the pinned snapshot when one is set; see `--mode=pin-snapshot`). The literal `latest` means the same. |
| `--include-public` | No | Include public/protected candidates. Use the applicable reason from the suppression ladder. The fallback reason is `public_surface` with status `uncertain_dead`. |
| `--include-generated` | No | Include source-generated symbols (default excludes symbols whose every declaration is generated). Surfaced as `uncertain` reason `generated_excluded` when no other signal. |
| `--include-tests` | No | Include test-project symbols (a project that references a test framework: Microsoft.VisualStudio.TestPlatform.ObjectModel, Microsoft.Testing.Platform, xunit.core, xunit.v3.core, nunit.framework, Microsoft.VisualStudio.TestPlatform.TestFramework, MSTest.TestFramework, TUnit.Core) with no LIVE incoming edge as `uncertain` (reason: `test_harness`). Default excludes them. Without it, test helpers reached only by a test framework would all appear dead. |
<!-- /generated:flags:dead-candidates -->

Also accepts the shared [read-command options](#read-command-options).

<!-- generated:dead-candidates:ladder -->
symbols of kind Type, Method, Property, Field, Event with no incoming LIVE edge (Calls, MethodGroupRef, Constructs, Reads, Writes, Handles, RoutesTo, Registers, MapsTo, MayDispatchTo, StaticallyCalls, TestedBy, ReflectionTypeRef, ReflectionMemberRef, ReflectionNameCandidate) of strong provenance (compiler_proved, framework_derived). Inherited liveness: accessors take only the access matching their role plus reflection naming the member (a getter or raise accessor takes Reads; a setter, init, add or remove accessor takes Writes; every accessor also takes ReflectionMemberRef and ReflectionNameCandidate); type candidates also take these edges from outside the type: References, Returns, Inherits, Implements, Throws. A linked declaration also takes incoming edges from its copies in other projects, including when a project filter is set. Suppression ladder, in the order the store checks it: (1) a strong LIVE edge from outside the candidate -> alive, not a candidate. An edge never counts when its source is the candidate, an accessor of the candidate, the property or event of the candidate accessor or another accessor of it, or (for a type) a symbol inside the type; (2) the candidate overlaps a binding_incompleteness row of an unobservable reason (compiler_error, unresolved_metadata, ambiguous_overload, unsupported_syntax, extractor_failure, project_unreadable, analyzer_load_failed) -> unresolved, reason binding_incompleteness; (3) the process entry point or the type that contains it (explicit static Main or the compiler-synthesized top-level-statements form; nothing in the repository calls it, whatever its accessibility) -> uncertain_dead, reason entry_point_convention; (4) implementation of an interface member or override of a member declared outside the indexed snapshot -> uncertain_dead, reason external_interface_implementation; (5) public-surface filter: Public, Protected or protected internal by effective accessibility, which intersects declared accessibility with every containing type. Declared accessibility is used if effective accessibility is unavailable; an internal or private protected symbol of a project that grants InternalsVisibleTo to an assembly outside the snapshot (or to an assembly that the index cannot name) is part of the public surface too. Exclude these symbols unless include_public is set. If the included candidate has no incoming LIVE edge, first check step (10). The fallback is uncertain_dead, reason public_surface; (6) a non-abstract, non-static class or delegate (or an instance constructor of one) of an assembly that an unmodeled dependency injection scan names -> unresolved, reason binding_incompleteness; (7) a generated symbol (every declaration is in a generated document) with include_generated -> uncertain, reason generated_excluded; (8) symbol of a test project with include_tests -> uncertain, reason test_harness; (9) when the candidate has only weak incoming edges, the strongest weak edge decides: possible provenance -> uncertain_dead, reason possible_dispatch; convention provenance -> uncertain_dead, reason framework_convention; name_candidate provenance -> uncertain_dead, reason name_candidate; runtime_unknown provenance -> unresolved, reason runtime_unknown; (10) when the candidate has no incoming LIVE edge at all, check its own convention first: EF mapping sources, fields and properties (including accessors) of mapped entities and their base types, and instance constructors of mapped entities and EF mapping source types -> uncertain_dead, reason ef_convention; a field, property or method with a serialization opt-in (such as JsonInclude, JsonProperty, DataMember, JsonConstructor, or a serialization callback attribute), or a field or property that a serializer call in the solution binds (a public instance property with a public setter for a read such as JsonSerializer.Deserialize, ReadFromJsonAsync, GetFromJsonAsync or JsonConvert.DeserializeObject, with a public getter for a write such as JsonSerializer.Serialize, PostAsJsonAsync or JsonConvert.SerializeObject, or a public instance field, on the bound solution type, its solution base types and the solution types of its bound members, unless JsonIgnore always ignores it) -> uncertain_dead, reason serialization_convention; options binding members, unmodeled MediatR handler types and their constructors, and types and constructors activated by DI, MediatR or MVC -> uncertain_dead, reason framework_convention; then check the inherited verdict (an accessor takes the verdict of its property. For a serializer call, deserialization binds only the setter or init accessor, and serialization binds only the getter. A type takes the first verdict among its members); then an instance field, an instance property (not an indexer) or its getter of a record, which the compiler reads in the synthesized record members -> uncertain_dead, reason framework_convention (the record type does not inherit this verdict); (11) otherwise proved_dead, reason no_incoming_live_edges. Default excludes compiler-synthesized members (static constructors, implicitly declared members), extension-block marker types, generated symbols (every declaration is in a generated document) and test-project symbols (a project that references a test framework: Microsoft.VisualStudio.TestPlatform.ObjectModel, Microsoft.Testing.Platform, xunit.core, xunit.v3.core, nunit.framework, Microsoft.VisualStudio.TestPlatform.TestFramework, MSTest.TestFramework, TUnit.Core); lift with include_generated/include_tests (surfaced as uncertain reason generated_excluded/test_harness). Each call classifies the whole filtered universe with one batched incoming-edge query (WHERE target_symbol_id IN (...)) and cuts the page after classification, so the totals are exact; never one query per candidate. Liveness is one hop: a member reached only from a dead member is not a candidate.
<!-- /generated:dead-candidates:ladder -->

<!-- generated:dead-candidates:response -->
Response carries snapshot_id, filters, incoming_edge_kinds_checked[15], type_use_edge_kinds_checked[5], live_provenance_rank[2], uncertain_provenance[4], candidate_count (total filtered universe), dead_count/uncertain_count/unresolved_count (totals across all pages), candidates[] page window with symbol_id, fqn, kind, accessibility, effective_accessibility, document_path, locations[], project_name, declaration_count, is_generated, status (proved_dead/uncertain_dead/unresolved/uncertain), reason (handler-enum: no_incoming_live_edges, binding_incompleteness, public_surface, ef_convention, serialization_convention, framework_convention, possible_dispatch, name_candidate, runtime_unknown, generated_excluded, test_harness, entry_point_convention, external_interface_implementation), uncertainties[] (descriptions that state the same fact as a capsule uncertainty share its wording), incoming_edge_summary, declaration_span {start_line, end_line} (null when the symbol has no location), plus next_cursor, page_end (limit or size when another page follows, null on the last page) and freshness.
<!-- /generated:dead-candidates:response -->

`candidate_count`/`dead_count`/`uncertain_count`/`unresolved_count` are totals over all pages, also when the byte cap ends a page early; `next_cursor` is keyset over `symbol_id`, after the last delivered candidate; `page_end` is `limit`, `size` or `null` (see [Page size cap](#read-command-options)). Every `reason` is a frozen handler-enum; renaming or removing a code is a contract break (bumps `CliMcpContractVersion`, see [VERSIONING.md](../VERSIONING.md)), adding a new one is not but still updates `tests/CliMcpContractSnapshotTests.cs` and this list. CLI `--output=summary` emits one line per candidate (`kind accessibility fqn document_path:start_line reason status`) plus `-- <shown>/<total> dead candidate(s) shown (proved:N uncertain:N unresolved:N total candidates:N)`, and `; more available (--cursor)` when another page exists. CLI `--output=jsonl` emits `{"type":"meta","meta":{...}}` then `{"type":"candidate","candidate":{...}}` per entry. MCP tool `lurp_dead_candidates` mirrors CLI shape: `limit, cursor, snapshot_id, project, document, kind, include_public, include_generated, include_tests` plain properties. Its `Description` is a short summary: the candidate definition, each status and reason, the default exclusions and the one-hop rule. It points to this section for the full suppression ladder and the response fields.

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
- When a pin is active, every read mode that defaults to "latest" (`search`, `grep`, `find-symbol`, `get-symbol`, `get-source`, `outline`, `navigate`, `diagnostics`, `get-annotations`, `impact`, `context`, `dead-candidates`, `timings`, `annotate/retract-annotation`) resolves `null`/`latest` to the pinned ID. Explicit `--snapshot=<id>` still bypasses the pin.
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

An existing snapshot's indexed facts are immutable. Later runs update `selected_at_utc` to record selection and refresh build-input rows to record freshness. Both are metadata outside the snapshot identity. The latest snapshot of a workspace is the one that the most recent successful index run built or reused. Each indexing run *normally* creates a new snapshot when content changes; incremental indexing creates a new snapshot when content changes and does not modify the previous one. When the [snapshot identity inputs](ARCHITECTURE.md#3-storage) are unchanged, a run reuses the existing snapshot; a full run reuses it only if a full run built it and its stored aggregate extractor version and producer edge labels are current. A completed snapshot with stale extractor metadata is rebuilt in place, and a pin blocks that rebuild until cleared.

Before skipping the workspace load, incremental indexing compares the paths and SHA-256 hashes of build inputs observed before MSBuild opens the solution. It checks solution and C# project files, props and targets, `.editorconfig`, `*.globalconfig`, `global.json`, `nuget.config`, gRPC `*.proto` files and `obj/**/project.assets.json` under the solution directory. It also checks loaded project files outside that directory and `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `global.json`, `.editorconfig`, `.globalconfig` and `nuget.config` in each ancestor. After the solution loads, it captures analyzer `.dll` references and analyzer-config files that the walk does not visit, including named `*.globalconfig` files and external `<EditorConfigFiles>`. It also compares the stored excluded-document fingerprints. A change to `--skip-analyzers` or to the `--skip-adapter` set prevents the skip. Other build files added outside the solution directory are outside the precheck's scope.

```
Strategy: incremental
  (If something looks wrong, run --strategy=full: it rebuilds a snapshot that an incremental run built.)
No changes detected. Skipping incremental index.
Workspace load skipped: stored snapshot is still current.

  Previous snapshot: 2c67b79f357b4f489be0d5b6bb0c77af
  documents_changed_this_run:          0      documents_in_snapshot: 425
  projects_reextracted_this_run:       0/7
  declarations_extracted_this_run:     0      symbols_in_snapshot: 3658
  edge_relations_after_dedup_this_run: 0      edges_dropped_outside_snapshot_scope: 0 (external=0, compiler_synthesized=0, excluded_document=0, other=0)
                                                                  edge_relations_in_snapshot:          15306
  diagnostics_extracted_this_run:      0      diagnostics_in_snapshot: 286
  Schema v59
Pruning old snapshots... done.
Index complete. Snapshot: 2c67b79f357b4f489be0d5b6bb0c77af
```

(eNoteV2 at `4ba9901`, a Release build of Lurp 4.4.1 (from `a6859c9` with the 4.4.1 release changes), 425 documents.) The 3 newest complete snapshots are retained; older ones are pruned automatically.

### Schema version of the database

Read commands never write to `index.db`. Every read mode, and the MCP server at session start and on the read connection of every tool call (including `lurp_refresh`, `lurp_diff` and `lurp_retract_annotation`), first checks the database schema version on that same connection, before it reads any snapshot metadata. It must equal the version this build needs (`lurp --version` prints it as `schema vN`). A schema change made while an MCP session is running is reported the same way on the next call, instead of a database column error. When the database is older, the command fails with `ERROR: Index database at <path> uses schema v<n>; this Lurp needs v<m>. Run 'lurp --mode=index' to update it.` When it is newer, the error says to update Lurp instead. Only `--mode=index`, `--mode=pin-snapshot` and MCP `lurp_index` migrate an older database; they refuse a newer database with the same message before they write. Opening a schema 59 database through one of those writable paths runs migrations 060 and 061, and a schema 60 database runs migration 061, each whole pending list in one transaction. Back up `index.db` and make sure there is free disk space for the rebuilt indexes and write-ahead log first. All retained rows and historical `database_schema_version` values are preserved; old snapshots remain directly readable, and the next index run rebuilds once to the minimum fact generation. A lock, interruption or disk error rolls the pending migrations back, and the whole upgrade can be retried. Older Lurp builds refuse a schema 61 database and must be updated. `--mode=status` reports the mismatch and does not fail (see [`--mode=status`](#--modestatus)).

## Environment Variables

Set once (e.g. in the shell profile an agent's session inherits) and every mode that lists `--solution=`/`--output-dir=` as required accepts the env var instead — a flag always wins if both are present.

| Variable | Purpose |
|---|---|
| `LURP_SOLUTION_PATH` | Equivalent to `--solution=<path>`. |
| `LURP_OUTPUT_DIR` | Equivalent to `--output-dir=<path>`. |
| `LURP_DEBUG` | `1` prints a full stack trace for an unexpected internal failure. |

## MCP server (`--mode=serve`)

Lurp runs as an MCP server over stdio, exposing <!-- generated:mcp-tools:read -->17 read tools (`lurp_context`, `lurp_get_source`, `lurp_outline`, `lurp_navigate`, `lurp_find_symbol`, `lurp_search`, `lurp_impact`, `lurp_diff`, `lurp_get_symbol`, `lurp_get_annotations`, `lurp_diagnostics`, `lurp_grep`, `lurp_status`, `lurp_timings`, `lurp_refresh`, `lurp_dead_candidates`, `lurp_query`)<!-- /generated:mcp-tools:read --> via `tools/list`. Passing `--enable-write-tools` additionally registers <!-- generated:mcp-tools:write -->`lurp_index` and `lurp_retract_annotation`<!-- /generated:mcp-tools:write --> (<!-- generated:mcp-tools:total -->19<!-- /generated:mcp-tools:total --> tools total). There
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
once, not both copies. A tool error returns `isError: true` and a text message.

The `required` array in `inputSchema` lists the parameters each tool always needs. If a caller omits one, the tool returns a named error. Tool descriptions state conditional requirements such as the anchor rules for `lurp_context`. The table derives types, defaults and required markers from the tool attributes. `lurp_impact` is the one tool whose generated-evidence input is negative (`exclude_generated`): omitting it includes generated evidence, the opposite of `include_generated` on the other tools, so the name states its default instead of reusing theirs. `lurp_query` mirrors `--mode=query`: omit `direction` for the anchor-only answer and pass it for a selection page; the other selection inputs require `direction`.

<!-- generated:mcp-tools:table -->
| Tool | Access | Parameters | Description |
|---|---|---|---|
| `lurp_context` | read | `symbol` (string), `file` (string), `line` (int), `intent` (string), `content_budget` (int), `max_hops` (int), `scope` (string), `affected_project` (string[]), `include_generated` (bool), `completeness_detail` (bool), `tier` (string), `tier_limit` (int), `cursor` (string), `snapshot_id` (string), `max_bytes` (int) | Assemble a context capsule for a symbol or file location. Exactly one of symbol or file+line is required. Intent: inspect \| modify \| diagnose (default: inspect). Supports tier continuation via tier/cursor; a tier page ends at tier_limit items or at 40,000 bytes of text, whichever comes first, and page_end is limit or size. Passing file without line, or line without file, is an error, also when symbol is given. Combining tier with intent, content_budget or a nonempty affected_project is an error, as is a nonempty cursor without tier. |
| `lurp_get_source` | read | `document` (string, required), `start_line` (int), `end_line` (int), `context_lines` (int), `snapshot_id` (string), `outline` (bool), `max_bytes` (int) | Fetch source text for a document in the pinned snapshot. Supports line windowing: start_line/end_line are 1-based inclusive; context_lines expands symmetrically. When no window is given the whole file is returned. The text is the stored document text: a byte order mark in the file is not part of it. Pass outline=true to include the declaration outline in the same response; compiler-generated members (record Equals, ToString and similar) are not listed. |
| `lurp_outline` | read | `document` (string, required), `include_generated` (bool), `limit` (int), `cursor` (string), `snapshot_id` (string), `max_bytes` (int) | List declarations in a document with 1-based line spans. Ordered by full_start. Linked-file copies of the same span collapse to one row per span, preferring the owning project. Supports pagination via limit/cursor and filtering generated declarations. declaration_count is the total match count across all pages, not the page size — use next_cursor for pagination. Compiler-generated members (record Equals, ToString and similar) are not listed. |
| `lurp_navigate` | read | `file` (string, required), `line` (int, required), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | Navigate to the declaration containing a file+line in the pinned snapshot. A null target is success when no declaration contains the line; an unknown document is an error. |
| `lurp_find_symbol` | read | `symbol` (string, required), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | Resolve a symbol in the pinned snapshot. Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error. |
| `lurp_search` | read | `query` (string, required), `type` (string), `kind` (string), `limit` (int), `snippet_tokens` (int), `cursor` (string), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | Search source or symbols in the pinned snapshot. Type picks the store: source, symbol, or all. Symbol search ranks exact simple names first, followed by name tokens or prefixes, name substrings, and containing or fully qualified names. The cursor continues across these tiers. Source snippets keep the whole first match, even if it exceeds snippet_tokens. |
| `lurp_impact` | read | `symbol` (string, required), `direction` (string), `kinds` (string[]), `provenance` (string[]), `max_depth` (int), `limit` (int), `cursor` (string), `snapshot_id` (string), `max_bytes` (int), `exclude_generated` (bool) | Trace impact downstream or upstream for a symbol: reached symbols, each with a witness path that indexes the page's hops table, plus up to 50 first-hop groups on the first page. group_count_total and groups_truncated describe the full group set. A page ends at limit symbols or at 40,000 bytes of text, whichever comes first; truncated.reason is limit or size. Supports kinds/provenance filtering and cursor pagination. Both directions exclude Declares, Contains and TestedBy by default. Supply kinds to use a different set. Generated evidence is included by default; pass exclude_generated=true to exclude source-generated symbols and evidence. |
| `lurp_diff` | read | `from_snapshot` (string, required), `to_snapshot` (string, required), `limit` (int), `cursor` (string), `max_bytes` (int) | Compute a paged semantic diff between two snapshots. Both snapshots are required; limit defaults to 100. Pass next_cursor to continue. |
| `lurp_get_symbol` | read | `symbol` (string, required), `view` (string), `context_lines` (int), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | Get symbol metadata and optional source. Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error. View summary\|source\|all\|signature\|body\|declaration\|surrounding controls payload; metadata and containing-type are CLI-only. |
| `lurp_get_annotations` | read | `symbol` (string), `document` (string), `kind` (string), `limit` (int), `cursor` (string), `snapshot_id` (string), `max_bytes` (int) | Get annotations in the pinned snapshot. Supports three modes: by symbol (Pass the full 'docCommentId\|assemblyIdentity' id, a doc-comment id (T:Some.Type), a fully qualified name (Some.Namespace.Type), or a generic name without its type parameters (Some.Namespace.Repo for Repo<T>). More than one match is an error.), by document (solution-relative forward-slashed path; returns annotations whose document_path is that document and annotations of every symbol declared in it, user annotations included), or whole-snapshot when neither is given. Optional kind filter and keyset pagination via limit/cursor (default 100, ordered by annotation_id). annotation_count is the total match count across all pages, not the page size — use next_cursor for pagination. |
| `lurp_diagnostics` | read | `document` (string), `project` (string), `severity` (string), `id` (string), `limit` (int), `cursor` (string), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | Compiler and analyzer diagnostics captured at index time; analyzers_skipped marks --skip-analyzers runs. IDE-only rules excluded. Filters: document, project, severity (Hidden/Info/Warning/Error or all; default excludes Hidden), id, include_generated (default false). Generated paths excluded unless include_generated. Keyset pagination via limit/cursor ordered by diagnostic_id; diagnostic_count is the total across pages. Not re-evaluated. |
| `lurp_grep` | read | `query` (string, required), `limit` (int), `cursor` (string), `ignore_case` (bool), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | Literal/exact-text search over source content in the pinned snapshot. Returns per-occurrence results with 1-based start_line/end_line and 0-based start_column/end_column plus the full line_text. Use this instead of lurp_search when you need the exact line where a string appears. Supports pagination via cursor and case-insensitive search via ignore_case. match_count is the total match count across all pages, not the page size — use next_cursor for pagination. |
| `lurp_status` | read | `snapshot_id` (string), `detail` (true, false, 1 or 0), `sections` (string), `max_documents` (int), `max_mismatches` (int), `documents` (string[]), `full` (bool), `projects` (string[]), `max_bytes` (int) | Show pinned snapshot status and freshness. Cheap stat check by default; pass full=true to run the MSBuild workspace freshness check (requires serve --solution=). max_bytes (default 40000) bounds the manifest parts only. Over the target, the largest manifest parts are summarized or left out, truncated is true, and detail.manifest.omitted_fields names them. Freshness and document_freshness are returned in full. The payload appears twice on the wire (content[0].text and structuredContent), and client size limits apply to both copies. Pass projects to narrow the manifest to named projects. |
| `lurp_timings` | read | `snapshot_id` (string), `max_bytes` (int) | Show step-by-step timing data and snapshot metrics for the pinned snapshot. |
| `lurp_refresh` | read | `ack` (string), `snapshot_id` (string), `max_bytes` (int) | Check for a newer snapshot and optionally advance the session pin. Without ack, changed and requires_ack indicate whether a newer snapshot is pending. To acknowledge, pass the new_snapshot_id from that response as ack. The server checks the database schema version on each call and keeps the pin in session memory. An accepted ack returns pinned=true, changed=false and requires_ack=false, even when the pin was already current. Compare old_snapshot_id and new_snapshot_id in the acknowledged response to see whether the pin moved. |
| `lurp_dead_candidates` | read | `limit` (int), `cursor` (string), `snapshot_id` (string), `project` (string), `document` (string), `kind` (string), `include_public` (bool), `include_generated` (bool), `include_tests` (bool), `max_bytes` (int) | Dead-code candidates (Type, Method, Property, Field, Event) with no incoming live edge of strong provenance (compiler_proved, framework_derived). status: proved_dead, uncertain_dead, unresolved, uncertain; reason: no_incoming_live_edges/binding_incompleteness/public_surface/ef_convention/serialization_convention/framework_convention/possible_dispatch/name_candidate/runtime_unknown/generated_excluded/test_harness/entry_point_convention/external_interface_implementation. Default excludes public-surface (include_public), generated (include_generated) and projects that reference a test framework (include_tests) symbols. Liveness is one hop. Ladder: --mode=dead-candidates in docs/CLI_REFERENCE.md. Keyset pagination via limit/cursor ordered by symbol_id ASC; limit default 50 max 200. |
| `lurp_query` | read | `symbol` (string), `file` (string), `line` (int), `direction` (string), `relations` (string[]), `dispatch` (string[]), `projects` (string[]), `exclude_tests` (bool), `name_contains` (string), `group_by` (string[]), `evidence` (string), `evidence_name_contains` (string), `limit` (int), `cursor` (string), `include_generated` (bool), `snapshot_id` (string), `max_bytes` (int) | List an anchor's neighborhood without fetching source: omit direction for the anchor-only answer (anchor spans, exact counts, facets), or give direction for a selection page. Selection flags require direction. dispatch_route is direct, via_contract, via_override or via_framework. Caps per direction: 20,000 examined edges and 10,000 nodes; a page ends at limit units, 40,000 bytes or the source cap. max_bytes counts the compact payload once. |
| `lurp_index` | write (needs `--enable-write-tools`) | `strategy` (string), `force` (bool), `operation_id` (string), `cancel` (bool), `skip_analyzers` (bool), `progress_offset` (long) | Index or re-index the solution the serve session was started with (`--solution=`). Starts a background run (`strategy` full\|incremental, `force` to re-extract identical snapshot, `skip_analyzers` to skip Roslyn analyzer diagnostics while keeping compiler diagnostics). Returns at once with {operation_id,status:running}. Progress keeps the last 500 lines; poll with {operation_id,progress_offset} set to next_progress_offset from the previous reply to read only new lines (progress_omitted counts lines already dropped). Cancel by calling lurp_index with {operation_id,cancel:true} (sets cancel_requested:true on a running operation). Cancellation requires an operation_id; an empty operation_id is rejected. If cancellation stops the run, later polls report cancelled. Reports the snapshot id the run built or reused, whatever database pin is set. On completion do not auto-pin — use lurp_refresh to advance. While running, other tools keep answering from the old pin. After three runs, an old session pin can be pruned; call lurp_refresh to advance it. |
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

Every other read tool also accepts an optional `max_bytes`: a positive
integer ceiling, at most 400,000, on the UTF-8 bytes of the final compact
JSON payload (the `content[0].text` copy, counted once). Omitted or `null`
means no ceiling, as before. A payload at or under the ceiling returns
unchanged. Over it, the call returns an `InvalidParams` tool error naming
the actual and allowed byte counts, with guidance to narrow the scope or
raise `max_bytes`; no partial payload is returned. Existing page caps and
trimming run first, so a byte-trimmed page is measured at its final size,
not the untrimmed one. On `lurp_refresh` with `ack`, the acknowledged reply
is sized before the pin moves, so a rejected ack leaves the pin unchanged.
`lurp_status` keeps its own `max_bytes` meaning above, and the write tools
take no `max_bytes`.

Size-driving inputs are bounded. The bounds are the constants in `McpLimits`:
<!-- generated:mcp-limits -->
| Parameter | Maximum |
|---|---|
| First-page groups on `lurp_impact` | 50 |
| UTF-8 bytes of `content[0].text` on a `lurp_impact` page, a `lurp_context` tier page, a `lurp_dead_candidates` page and a `lurp_query` page | 40000 |
| `limit` and `tier_limit` on every tool except `lurp_dead_candidates`; `max_documents`, `max_mismatches` and the length of `documents` on `lurp_status` | 500 |
| `limit` on `lurp_dead_candidates` | 200 |
| `content_budget` on `lurp_context` (estimated tokens) | 200000 |
| `max_depth` on `lurp_impact` | 20 |
| `max_hops` on `lurp_context` | 20 |
| `snippet_tokens` on `lurp_search` | 2000 |
| `max_bytes` on `lurp_status` (UTF-8 bytes) | 400000 |
| `max_bytes` on every read tool except `lurp_status` (UTF-8 bytes) | 400000 |
<!-- /generated:mcp-limits -->
A larger value returns a tool error (`isError: true`).

**MCP callers, note:** MCP's `lurp_get_symbol` `view` parameter accepts
`summary|source|all|signature|body|declaration|surrounding` (default
`summary`). The four explicit source views match the CLI's
`--mode=get-symbol --view=` names. `metadata` and `containing-type` remain
CLI-only. `source` and `all` keep their existing behavior, including the
`context_lines` fallback to `declaration`; the explicit views never substitute
another view. A negative `context_lines` is rejected on every view.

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
