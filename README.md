# Lurp: a Roslyn semantic map for .NET agents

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

- [eNoteV2](https://t-macabee.github.io/lurp/MODEL_VIEW.html): a Lurp 4.4.0 index (extractor 1.16.0) of [eNoteV2](https://github.com/t-macabee/eNoteV2) (`eNote/eNote.sln` at `4ba9901`, 7 projects). MVC controller routes, a DI composition root and EF Core mappings.
- [CleanArchitecture](https://t-macabee.github.io/lurp/MODEL_VIEW_CLEAN_ARCHITECTURE.html): a Lurp 4.4.0 index (extractor 1.16.0) of [CleanArchitecture](https://github.com/jasontaylordev/CleanArchitecture) (`CleanArchitecture.slnx` at `cee5565`, 13 projects). MediatR request handlers, an Aspire AppHost, Minimal API endpoint groups that the app maps by reflection, and NUnit tests that start the app in a `SetUpFixture`.
- [Lurp](https://t-macabee.github.io/lurp/MODEL_VIEW_LURP.html): a Lurp 4.4.0 index (extractor 1.16.0) of [Lurp](https://github.com/t-macabee/lurp) itself (`Lurp.slnx` at `42a434d`, 9 projects). A CLI tool has few framework surfaces, so the survey shows only the MCP host registrations; the ledgers carry the full graph.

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
| `get-symbol` | Look up symbol metadata (signature, provenance, declaration spans). |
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

Index a solution, then build a context capsule from a source location. This example uses [eNoteV2](https://github.com/t-macabee/eNoteV2) at `4ba9901` and a Release build of Lurp 5.0.0 at `354ae54`, run from the root of the eNoteV2 copy:

```bash
lurp --mode=index --solution=eNote/eNote.sln --output-dir=./out
lurp --mode=context --file=eNote.Application/Features/Academic/Courses/Services/CourseService.cs --line=11 --output-dir=./out --output=summary
```

`--output=summary` prints the handoff facts instead of the full JSON capsule. The `freshness:` line goes to stderr; the block below is stdout:

```
capsule global::eNote.Application.Features.Academic.Courses.Services.CourseService.GetByIdForInstructorAsync (Method)
  snapshot: fc7df24f715f0adc04e9cb411100b1f9  intent: inspect  maxHops: 3
  content bytes:  23847/24000
  truncated: True
  contracts                    1
  direct_callees               1
  direct_callers               0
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
  written: /path/to/out/capsule-M_eNote.Application.Features.Academic.Courses.Services.CourseService.GetByIdForInstructorAsync(Sys-FE7529B1BA1C64DB.json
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
dotnet tool install --global lurp --version 5.0.0
lurp --mode=index --solution=path/to/Your.slnx
```

Without `--output-dir`, the database and the capsule files go to
`%LOCALAPPDATA%\lurp\<sha256-12 of the solution path>\` on Windows and to
`~/.local/share/lurp/<sha256-12 of the solution path>/` on Linux (under
`$XDG_DATA_HOME` when it is set). Pass `--output-dir=./out` to put them
elsewhere. All other write locations, including the MSBuild design-time
intermediates, are in [SECURITY.md](SECURITY.md#what-lurp-writes).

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

Task-first lookup for things you already know Lurp can do but not which mode does it:

| Task | Command |
|---|---|
| Find unused `using` directives (requires `GenerateDocumentationFile=true`) | `lurp --mode=diagnostics --severity=hidden --id=CS8019 --output-dir=./out` |
| Confirm the installed build matches these docs | `lurp --version` |
| Find dead-code candidates (public API and tests are never `proved_dead`; see [CLI Reference](docs/CLI_REFERENCE.md#--modedead-candidates)) | `lurp --mode=dead-candidates --output-dir=./out` |
| Search source text literally (not symbol search) | `lurp --mode=grep --query=<text> --output-dir=./out` |
| See what changed between two indexing runs | `lurp --mode=diff --from-snapshot=<id> --to-snapshot=<id> --output-dir=./out` |
| Pull just the code relevant to a change | `lurp --mode=context --file=<path> --line=<n> --output-dir=./out` |
| Find what depends on a symbol | `lurp --mode=impact --symbol=<id> --direction=upstream --output-dir=./out` |
| Count a symbol's neighborhood without fetching its neighbors | `lurp --mode=query --symbol=<id> --output-dir=./out` |
| Find direct callers of a symbol | `lurp --mode=query --symbol=<id> --direction=incoming --output-dir=./out` |

## Framework adapters

Lurp models framework-mediated relationships through adapters that emit ordinary
typed facts into the shared model. Each fact keeps its evidence level. The adapters
and their facts are in [ARCHITECTURE.md §4.1](docs/ARCHITECTURE.md#41-framework-adapters);
the evidence ladder is in [§4.2](docs/ARCHITECTURE.md#42-evidence-ladder).

## Limitations

- **ASP.NET Core endpoints.** Lurp models attribute-routed controller actions and Minimal API routes, and uses `?` for a route part it cannot read. It does not model SignalR, gRPC, health checks, Razor Pages or conventional controller routes.
- **Windows and Linux only**: macOS is not tested.
- **Multi-target projects are indexed as a union**: one snapshot per index run holds every target framework the solution declares. The declared TFM list is recorded per project, and declarations and symbols from all target frameworks are stored together in one snapshot. The index does not record which target framework a declaration came from, so a member present in only one target framework cannot be told apart by a consumer from one present in all of them.
- **Source generators.** Lurp indexes C# output from source generators as generated documents; `--include-generated` shows them in reads that hide generated code by default. Lurp indexes gitignored compile items. The generator, analyzer and Razor gaps are in [Declared boundaries](docs/ARCHITECTURE.md#61-declared-boundaries).
- **Additional files.** Editing, deleting or adding a project's additional files skips the incremental no-op shortcut: an edit or delete of a recorded file fails the build-input hash check, and a new file whose extension matches a recorded extra input triggers a workspace load. The changed configuration identity then forces a full rebuild.
- **Reflection string-literal candidates are `name_candidate`**, not `compiler_proved`.
- **3-snapshot retention**: the 3 newest complete snapshots and their document versions are retained; older ones are pruned automatically, except a snapshot pinned via `pin-snapshot`, which is kept in addition and does not take a slot.
- **Restore first.** Run `dotnet restore` before `--mode=index`. Lurp checks the evaluated `ProjectAssetsFile` for each project file (under `obj/` by default, under `artifacts/obj/<project>/` with the artifacts layout). If the file is missing, Lurp warns and continues. Missing references can cause missing edges and incorrect diagnostics.
- **MSBuild warnings show in the workspace load list**: Roslyn reports each MSBuild error and each MSBuild warning of the workspace load (for example a NuGet audit warning) with the same kind, with the text "Msbuild failed when processing the file" and without its MSBuild code. So the index run prints all of them under `WARNING: the workspace load reported N error(s) or warning(s):`, one `  - <message>` line each, and does not say which are errors. A warning does not stop the index.

## Performance

| Measurement | Value |
|---|---|
| eNoteV2 (425 docs at `4ba9901`) full index | 19.7 s |
| eNoteV2 incremental (no changes) | 0.2 s |
| Capsule byte budget | `content_budget` and capsule `budget` are UTF-8 bytes of the compact serialized capsule |

Measured on 2026-12-08 with Lurp 4.4.1 (Release build from `a6859c9` with the 4.4.1 release changes) and eNoteV2 at `4ba9901`. The performance harness (`--protocol=gate`) reports the median wall time of five runs after three warm-up runs. The machine used an Intel Core i5-12500H and 16 GB of RAM. It ran Fedora Linux 45 (KDE Plasma Desktop Edition) on AC power with the TuneD Balanced profile. A no-change run hashes every document. The first run after the machine has been idle for hours can be much slower, because the source files are read cold.

## Status & roadmap

Shipped as a global tool (`dotnet tool install lurp`). This source tree is <!-- generated:versions -->tool 5.0.0, schema v61, extractor 1.17.0, CLI/MCP contract v12, output schema v10<!-- /generated:versions -->. Each release, and whether it needs an index run, is listed under
[Documentation & license](#documentation--license). The 5.0.0 release advances the extractor to 1.17.0; the next index run re-extracts once, an existing snapshot stays readable and a pin stays until advanced or cleared. `windows-latest`
and `ubuntu-latest` CI plus a manual real-parity gate on eNoteV2 that runs on Windows and Linux
GitHub-hosted runners (`workflow_dispatch`); a release publishes only the CI-built package of a commit
that passed that gate, unless the release run is started with an `override_reason` (see [CONTRIBUTING.md](CONTRIBUTING.md#releasing)).
Postponed work is tracked in [Explicitly postponed](notes/TRUST_KERNEL.md#explicitly-postponed).

## MCP server

`--mode=serve` exposes <!-- generated:mcp-tools:read -->16 read tools (`lurp_context`, `lurp_get_source`, `lurp_outline`, `lurp_navigate`, `lurp_search`, `lurp_impact`, `lurp_diff`, `lurp_get_symbol`, `lurp_get_annotations`, `lurp_diagnostics`, `lurp_grep`, `lurp_status`, `lurp_timings`, `lurp_refresh`, `lurp_dead_candidates`, `lurp_query`)<!-- /generated:mcp-tools:read --> over stdio; `--enable-write-tools` additionally registers <!-- generated:mcp-tools:write -->`lurp_index` and `lurp_retract_annotation`<!-- /generated:mcp-tools:write --> (background re-index and annotation retraction). Index first via CLI, then serve. See [CLI_REFERENCE.md#mcp-server---modeserve](docs/CLI_REFERENCE.md#mcp-server---modeserve).

## Documentation & license

- [ARCHITECTURE.md](docs/ARCHITECTURE.md): product model, storage, pipeline, rules.
- [CLI_REFERENCE.md](docs/CLI_REFERENCE.md): commands, options, output shapes, snapshot lifecycle, MCP.
- [SECURITY.md](SECURITY.md): how to report a vulnerability, trust boundaries, MCP tool access and limits, what Lurp writes.
- [VERSIONING.md](VERSIONING.md): what counts as a breaking CLI/MCP change.
- MIT license, see [LICENSE](LICENSE).

### Release notes

- [RELEASE_NOTES_5.0.0.md](docs/RELEASE_NOTES_5.0.0.md): byte-bounded context capsules with engine-backed sections and `continue_with`, unified `page` envelopes, new `lurp_query` and batch `lurp_get_symbol`, retired `find-symbol` and tier continuation, 40,000-byte MCP default caps, schema 61 and extractor 1.17.0 (CLI/MCP contract 12, output schema 10). Run an index after the upgrade; an existing snapshot stays readable.
- [RELEASE_NOTES_4.4.1.md](docs/RELEASE_NOTES_4.4.1.md): a capsule tier cut to a prefix stays `budget_exhausted` when its item source is also cut, the per-item source cap includes the truncation marker, and the CLI reference states the order of each capsule tier; no index run is needed.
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
