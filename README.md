# Lurp: a Roslyn semantic map for .NET agents

<!-- mcp-name: io.github.t-macabee/lurp -->

[![CI](https://github.com/t-macabee/lurp/actions/workflows/ci.yml/badge.svg)](https://github.com/t-macabee/lurp/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/lurp)](https://www.nuget.org/packages/lurp)
![Windows and Linux](https://img.shields.io/badge/platform-Windows%20%7C%20Linux-4c6b8a)

> Lurp runs on Windows and Linux. CI builds and tests it on `windows-latest`
> and `ubuntu-latest`. macOS is not tested.

Lurp indexes a .NET solution into SQLite with Roslyn, so an agent gets a small,
sufficient code neighborhood instead of re-grepping and re-parsing the whole
thing for every question. It loads the solution through the compiler and stores
symbols, typed relationships, source spans, and provenance in one database, then
serves retrieval, semantic diffs, impact reachability, and byte-bounded context
capsules. Index once, query as many times as you want, and get back exact
source with evidence levels each time.

## [What the model sees](https://t-macabee.github.io/lurp/MODEL_VIEW.html)

Point-in-time maps of Lurp indexes of three solutions. Each page shows the evidence
level of every edge, the DI, routing, MediatR and EF Core surfaces that the solution
has, and the full edge ledgers behind them. A switcher at the top of each page opens
the other pages. [`scripts/model-view/`](scripts/model-view/) regenerates them.

- [eNoteV2](https://t-macabee.github.io/lurp/MODEL_VIEW.html): a Lurp 5.1.0 index (extractor 1.17.0) of [eNoteV2](https://github.com/t-macabee/eNoteV2) (`eNote/eNote.sln` at `4ba9901`, 7 projects). MVC controller routes, a DI composition root and EF Core mappings.
- [CleanArchitecture](https://t-macabee.github.io/lurp/MODEL_VIEW_CLEAN_ARCHITECTURE.html): a Lurp 5.1.0 index (extractor 1.17.0) of [CleanArchitecture](https://github.com/jasontaylordev/CleanArchitecture) (`CleanArchitecture.slnx` at `cee5565`, 13 projects). MediatR request handlers, an Aspire AppHost, Minimal API endpoint groups that the app maps by reflection, and NUnit tests that start the app in a `SetUpFixture`.
- [Lurp](https://t-macabee.github.io/lurp/MODEL_VIEW_LURP.html): a Lurp 5.1.0 index (extractor 1.17.0) of [Lurp](https://github.com/t-macabee/lurp) itself (`Lurp.slnx` at `4a89b46`, 10 projects). A CLI tool has few framework surfaces, so the survey shows only the MCP host registrations; the ledgers carry the full graph.

## Why this exists

An agent working a C# codebase today loops search → read → guess, reopening and
re-parsing the whole solution for every question. Context windows fill up with
irrelevant source, and the agent ends up rediscovering the same call graph on
every turn.

Lurp flips that cost around. A one-time index builds a snapshot-bound semantic
graph. After that, every query just reads persisted facts: no Roslyn reload, no
re-grep. Capsules return the smallest neighborhood that's actually sufficient
for the task, each fact states its provenance (`compiler_proved` →
`runtime_unknown`), and each cut section carries a `continue_with` `lurp_query`
request for the rest.

## The mental model

| Command | What it does |
|---|---|
| `context` | Assemble a bounded capsule of relevant code from a symbol or source location. |
| `impact` | Follow typed relationships outward and list the affected symbols with a witness path. |
| `query` | List an anchor's neighborhood: its spans, counts and rows by direction, relation, route and node filter, without fetching source. |
| `diff` | Show semantic changes between two snapshots. |
| `search` | Full-text search over source and symbols. |
| `grep` | Literal/exact-text search over source content with line numbers. |
| `navigate` | Resolve an indexed declaration by file and line. |
| `get-symbol` | Look up symbol metadata (signature, declaration spans). |
| `get-source` | Retrieve source text for a document by relative path. |
| `index` | Build or update the snapshot-bound map in `index.db`. |
| `pin-snapshot` | Pin which snapshot reads default to when `--snapshot=` is omitted, without deleting or rewriting any snapshot. |
| `annotate` / `get-annotations` / `retract-annotation` | Attach and retrieve user-authored annotations on symbols; retract (by `annotation_id`) any annotation regardless of provenance. |
| `status` | Report whether the indexed snapshot still matches the workspace. |
| `timings` | Per-step performance data for a snapshot. |
| `outline` | List declarations in a document with line spans. |
| `diagnostics` | List compiler diagnostics captured at index time. |
| `dead-candidates` | List dead-code candidates; public API, conventions, entry points, generated and test code are never `proved_dead`. |

## Worked example

Index a solution, then build a context capsule from a source location. This example uses [eNoteV2](https://github.com/t-macabee/eNoteV2) at `4ba9901` and a Release build of Lurp 5.1.0 at `4a89b46`, run from the root of the eNoteV2 copy:

```bash
lurp --mode=index --solution=eNote/eNote.sln --output-dir=./out
lurp --mode=context --file=eNote.Application/Features/Academic/Courses/Services/CourseService.cs --line=11 --output-dir=./out --output=summary
```

`--output=summary` prints the handoff facts instead of the full JSON capsule. The `freshness:` line goes to stderr; the block below is stdout:

```
capsule global::eNote.Application.Features.Academic.Courses.Services.CourseService.GetByIdForInstructorAsync (Method)
  snapshot: baea36fa1443d678060c06c3f91c3b4f  intent: inspect  maxHops: 3
  content bytes:  23162/24000
  truncated: True
  contracts                    1
  direct_callees               1
  direct_callers               1
  registered_implementations   0
  relevant_tests               1
  surrounding_source           0
  incoming_witness_paths: 3  outgoing_witness_paths: 3  uncertainties: 1/1
  omitted: outgoing_paths (summarized)
  omitted: affected_public_surfaces (budget_exhausted)
  omitted: direct_callees (budget_exhausted) : continue with the section's continue_with lurp_query request
  omitted: direct_callers (budget_exhausted) : continue with the section's continue_with lurp_query request
  omitted: registered_implementations (empty)
  omitted: surrounding_source (budget_exhausted) : continue with the section's continue_with lurp_query request
  omitted: relevant_tests (budget_exhausted)
  written: /path/to/out/capsule-M_eNote.Application.Features.Academic.Courses.Services.CourseService.GetByIdForInstructorAsync(Sys-196AE4BEED4C608A.json
```

When a mapped section is cut, continue it with the `lurp_query` request in its `continue_with` array:

```bash
lurp --mode=query --file=src/Services/OrderService.cs --line=42 --direction=incoming --output-dir=./out
```

## Install

Supported platforms: Windows and Linux. macOS is not tested.

Requires a .NET 10 runtime to run any mode; the package declares
`RollForward=Major`, so a later major runtime (11, 12, …) also works, while an
older runtime does not. Indexing and solution-backed status
(`--mode=index`, `status --solution=`, MCP `lurp_index`, and MCP `lurp_status` with
`full:true`) also require a .NET SDK that can build the target solution, and the
solution should be restored (an unrestored project still indexes, with a warning and missing edges; see "Restore first" below).

```bash
dotnet tool install --global lurp --version 5.1.1
lurp --mode=index --solution=path/to/Your.slnx
```

Without `--output-dir=`, the database and capsule files go to the default cache and temp-fallback locations described in [What Lurp writes](SECURITY.md#what-lurp-writes).

### Connect an MCP client

Lurp is listed in the official MCP Registry as `io.github.t-macabee/lurp`. After installing the tool, add it to your MCP client config (for example Claude Desktop, Cursor, or VS Code):

```json
{
  "mcpServers": {
    "lurp": {
      "command": "lurp",
      "args": ["--mode=serve", "--solution=path/to/Your.slnx", "--enable-write-tools"]
    }
  }
}
```

Omit `--enable-write-tools` if you prefer read-only serving over an existing CLI index.

<details>
<summary>Build from source & environment variables</summary>

```bash
dotnet build Lurp.slnx
dotnet run --project src -- --mode=index --solution=path/to/Your.slnx --output-dir=./out
```

Environment variables `LURP_SOLUTION_PATH` and `LURP_OUTPUT_DIR` are equivalent to
`--solution=` and `--output-dir=`. Requires .NET 10 SDK (the root `global.json`
pins one exact version, see CONTRIBUTING; Lurp hosts Roslyn 5.12 and targets `net10.0`).

**Installing a local build as the global tool:** `dotnet tool install --global
--add-source <path> lurp` can install the nuget.org copy when your local package
has the same version, because `--add-source` keeps nuget.org. Install with
`--source <path>` instead, and bump the local package version before you pack.
Run `lurp --version` afterward to confirm that the installed build is yours.

</details>

## Common recipes

| Task | Command |
|---|---|
| Find unused `using` directives (requires `GenerateDocumentationFile=true`) | `lurp --mode=diagnostics --severity=hidden --id=CS8019 --output-dir=./out` |
| Confirm the installed build matches these docs | `lurp --version` |

## Framework adapters

Lurp models framework-mediated relationships through adapters that emit ordinary
typed facts into the shared model. Each fact keeps its evidence level. The adapters
and their facts are in [ARCHITECTURE.md §4.1](docs/ARCHITECTURE.md#41-framework-adapters);
the evidence ladder is in [§4.2](docs/ARCHITECTURE.md#42-evidence-ladder).

## Limitations

- **Windows and Linux only**: macOS is not tested.
- **Multi-target projects are indexed as a union**; see [Declared boundaries](docs/ARCHITECTURE.md#61-declared-boundaries) for the target-framework limits.
- **Source generators** run and their output is indexed as generated documents; see [Declared boundaries](docs/ARCHITECTURE.md#61-declared-boundaries) for the generator, analyzer and Razor gaps.
- **Restore first.** Run `dotnet restore` before `--mode=index`. Missing reference assets warn and can cause missing edges and incorrect diagnostics.
- **3-snapshot retention**: the 3 newest complete snapshots are retained, with a pinned snapshot kept in addition; see [Snapshot Lifecycle](docs/CLI_REFERENCE.md#snapshot-lifecycle).

## Performance

| Measurement | Value |
|---|---|
| eNoteV2 (425 docs at `4ba9901`) full index | 12.1 s |
| eNoteV2 incremental (no changes) | 0.2 s |
| Capsule byte budget | CLI measures compact serialized capsule JSON (24,000/40,000 bytes); MCP `lurp_context` measures rendered compact plain text (8,000 briefing / 16,000 expanded) |

Measured on 2026-12-25 with a Release build of 5.1.0 at `4a89b46` and eNoteV2 at `4ba9901`. The performance harness (`--protocol=gate`) reports the median wall time of five runs after three warm-up runs. The machine used an Intel Core i5-12500H and 16 GB of RAM. It ran Fedora Linux 45 (KDE Plasma Desktop Edition) on AC power with the TuneD Balanced profile. A no-change run hashes every document. The first run after the machine has been idle for hours can be much slower, because the source files are read cold.

## Status & roadmap

Shipped as a global tool (`dotnet tool install lurp`). This source tree is <!-- generated:versions -->tool 5.1.1, schema v62, extractor 1.17.0, CLI/MCP contract v13, output schema v10<!-- /generated:versions -->. Release history and index-run impact are in [Documentation & license](#documentation--license); the CI and release gate are in [CONTRIBUTING.md](CONTRIBUTING.md#releasing). Postponed work is tracked in [Explicitly postponed](notes/TRUST_KERNEL.md#explicitly-postponed).

## MCP server

`--mode=serve` exposes <!-- generated:mcp-tools:read -->9 read tools (`lurp_context`, `lurp_search`, `lurp_impact`, `lurp_diff`, `lurp_get_symbol`, `lurp_diagnostics`, `lurp_status`, `lurp_dead_candidates`, `lurp_query`)<!-- /generated:mcp-tools:read --> over stdio; `--enable-write-tools` additionally registers <!-- generated:mcp-tools:write -->`lurp_index`<!-- /generated:mcp-tools:write --> (background re-index). Index first via CLI for read-only serve, or start with `--enable-write-tools` to bootstrap an unindexed workspace with `lurp_index`. See [CLI_REFERENCE.md#mcp-server---modeserve](docs/CLI_REFERENCE.md#mcp-server---modeserve).

## Documentation & license

- [ARCHITECTURE.md](docs/ARCHITECTURE.md): product model, storage, pipeline, rules.
- [CLI_REFERENCE.md](docs/CLI_REFERENCE.md): commands, options, output shapes, snapshot lifecycle, MCP.
- [SECURITY.md](SECURITY.md): how to report a vulnerability, trust boundaries, MCP tool access and limits, what Lurp writes.
- [VERSIONING.md](VERSIONING.md): what counts as a breaking CLI/MCP change.
- MIT license, see [LICENSE](LICENSE).

### Release notes

- [RELEASE_NOTES_5.1.1.md](docs/RELEASE_NOTES_5.1.1.md): adds the MCP Registry ownership marker to the NuGet package README for publishing to `registry.modelcontextprotocol.io`; no index run is needed.
- [RELEASE_NOTES_5.1.0.md](docs/RELEASE_NOTES_5.1.0.md): third-party analyzers skipped by default (parallel `--with-analyzers`), MCP trimmed to 10 tools with compact plain-text output (no `structuredContent` or `outputSchema`), auto-advancing MCP sessions and unindexed write-mode startup, pull-based lean `lurp_context` with `sections` and 16,000-byte MCP defaults, and a warm Roslyn workspace cache (CLI/MCP contract 13). No schema or extractor bump; existing snapshots stay readable.
- [RELEASE_NOTES_5.0.0.md](docs/RELEASE_NOTES_5.0.0.md): byte-bounded context capsules with engine-backed sections and `continue_with`, unified `page` envelopes, new `lurp_query` and batch `lurp_get_symbol`, retired `find-symbol` and tier continuation, 40,000-byte MCP default caps, schema 62 and extractor 1.17.0 (CLI/MCP contract 12, output schema 10). Run an index after the upgrade; an existing snapshot stays readable.
- [RELEASE_NOTES_4.4.0.md](docs/RELEASE_NOTES_4.4.0.md): bounded pages for impact and context tiers, an impact hop table, capsule source shown once, compact MCP tool text, no orphan edges after a full index, new query indexes, faster incremental indexes and a smaller package (CLI/MCP contract 11). Run an index after the upgrade: an incremental index is enough.
- [RELEASE_NOTES_4.3.0.md](docs/RELEASE_NOTES_4.3.0.md): Razor and MSBuild-written generated code indexed, serializer-bound members and declared constructor activation in dead-candidates, Minimal API group prefixes from extension blocks, MVC action scope, `TestedBy` through `WebApplicationFactory` and shared test setup, and a null `navigate` target in the CLI (CLI/MCP contract 10). Run one full index after the upgrade.
- [RELEASE_NOTES_4.2.0.md](docs/RELEASE_NOTES_4.2.0.md): updated declaration spans, symbol search ranking, impact and context traversal, and expanded framework coverage, and user annotations stored per workspace. Run one full index after the upgrade.
- [RELEASE_NOTES_4.1.0.md](docs/RELEASE_NOTES_4.1.0.md): the 4.1.0 changes to EF Core mapping and the MCP tool results (CLI/MCP contract 8). Run one full index after the upgrade.
- [RELEASE_NOTES_4.0.0.md](docs/RELEASE_NOTES_4.0.0.md): the 4.0.0 changes to extraction, storage, indexing and the CLI/MCP contract. Run one full index after the upgrade.
- [RELEASE_NOTES_3.6.1.md](docs/RELEASE_NOTES_3.6.1.md): the release workflow waits up to 60 minutes for nuget.org to index; no index run is needed.
- [RELEASE_NOTES_3.6.0.md](docs/RELEASE_NOTES_3.6.0.md): Linux support and Windows-built manifests read on Linux; no index run is needed.
- [RELEASE_NOTES_3.5.2.md](docs/RELEASE_NOTES_3.5.2.md): dead-candidate text, MCP `lurp_index` failure reporting and the MSBuild/SDK failure cause; no index run is needed.
- [RELEASE_NOTES_3.5.1.md](docs/RELEASE_NOTES_3.5.1.md): the `--context-lines=` rule for every `get-symbol` view and 3.5.0 documentation corrections; no index run is needed.
- [RELEASE_NOTES_3.5.0.md](docs/RELEASE_NOTES_3.5.0.md): CLI/MCP contract 6, primary-constructor and `nameof` facts, and new input errors; needs one index run.
- [RELEASE_NOTES_3.0.2.md](docs/RELEASE_NOTES_3.0.2.md): partial-type edge locations and errors that 3.0.1 hid; needs one index run.
- [RELEASE_NOTES_3.0.1.md](docs/RELEASE_NOTES_3.0.1.md): a fix for an index run that failed after a re-pin.
- [RELEASE_NOTES_3.0.0.md](docs/RELEASE_NOTES_3.0.0.md): changes from 2.0.0 and how to upgrade.
- [RELEASE_NOTES_2.0.0.md](docs/RELEASE_NOTES_2.0.0.md): breaking changes from 1.x and how to migrate.
