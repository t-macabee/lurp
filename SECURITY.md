# Security

## Supported versions

Security fixes go into the newest release on nuget.org only. Update with
`dotnet tool update --global lurp`.

## Report a vulnerability

Report it privately on GitHub:
[report a vulnerability](https://github.com/t-macabee/lurp/security/advisories/new).
Do not open a public issue. Give the output of `lurp --version`, the CLI mode or
MCP tool, and the smallest input that shows the problem.

## Trust boundaries

### The MCP client is untrusted input

An agent can follow instructions that it read in a file. Lurp treats every tool
argument as untrusted:

- `--mode=serve` takes the solution and the database location from its own launch
  arguments. No tool takes a solution path or a database path.
- The write tools are registered only when `serve` starts with
  `--enable-write-tools`. Without the flag, an agent cannot start an index run or
  delete an annotation.
- Read tools open the database read-only.
- Every size-driving parameter has an upper bound (see "Input limits").
- The MCP host is built empty: it reads no `appsettings*.json` file of the target
  repository and does not bind environment variables as host configuration.

### The analyzed solution runs code

Lurp loads projects through MSBuild design-time builds. A design-time build runs
the solution's MSBuild targets and tasks, including `Directory.Build.props`,
`Directory.Build.targets` and the build files of NuGet packages. This is code
execution by design. It happens in `--mode=index`, in CLI `status` with
`--solution=`, in MCP `lurp_index`, and in MCP `lurp_status` with `full: true`.
`lurp_status` is a read tool, so `full: true` needs no `--enable-write-tools`; it
works only when `serve` was started with `--solution=`. Index only a solution that
you would build.

### The index database is untrusted data

A database that someone else made can hold any rows.

- Read connections open the file read-only, with `query_only=ON` and
  `trusted_schema=OFF`, so a crafted schema cannot call SQL functions from a view
  or a trigger.
- Write modes (`index`, `annotate`, `retract-annotation`, `pin-snapshot`) open the
  file read-write. Only `index`, `pin-snapshot` and `lurp_index` migrate an older
  schema; `annotate` and `retract-annotation` fail on one ([Schema version of the database](docs/CLI_REFERENCE.md#schema-version-of-the-database)). Point them only at a
  database that Lurp made.
- The freshness check reads the time stamp, and in `hash` mode the content, of
  each document path that the database stores, relative to the solution directory. A
  crafted path can name a file outside the repository. The check reports only
  whether that file changed. It returns no file content.

## MCP tools

`serve` has <!-- generated:mcp-tools:total -->18<!-- /generated:mcp-tools:total --> tools.
This table is generated from the tool attributes in the code. The parameters of
each tool are in [CLI_REFERENCE.md](docs/CLI_REFERENCE.md), section "MCP server".

<!-- generated:mcp-tools:access -->
| Tool | Registered | Effect (MCP annotations) |
|---|---|---|
| `lurp_context` | always | read-only |
| `lurp_get_source` | always | read-only |
| `lurp_outline` | always | read-only |
| `lurp_navigate` | always | read-only |
| `lurp_search` | always | read-only |
| `lurp_impact` | always | read-only |
| `lurp_diff` | always | read-only |
| `lurp_get_symbol` | always | read-only |
| `lurp_get_annotations` | always | read-only |
| `lurp_diagnostics` | always | read-only |
| `lurp_grep` | always | read-only |
| `lurp_status` | always | read-only |
| `lurp_timings` | always | read-only |
| `lurp_refresh` | always | read-only |
| `lurp_dead_candidates` | always | read-only |
| `lurp_query` | always | read-only |
| `lurp_index` | only with `--enable-write-tools` | writes, destructive |
| `lurp_retract_annotation` | only with `--enable-write-tools` | writes, destructive |
<!-- /generated:mcp-tools:access -->

`lurp_index` starts a background index run of the session's solution. It runs
MSBuild, writes a new snapshot and prunes old snapshots as `--mode=index` does.
`lurp_retract_annotation` deletes an annotation from the database.

## Input limits

Each bound is a constant in `src/Mcp/McpLimits.cs`. A larger value returns a
tool error (`isError: true`). Every read tool except `lurp_status` has a
default `max_bytes` of 40000 and accepts at most 400000; paged and source
tools fill to the budget, and a reply whose mandatory metadata exceeds it
returns that error instead of an oversized payload. A `lurp_refresh` ack
rejected this way does not move the pin. `context_lines` is at most 475.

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

## What Lurp writes

An index run does not create or change files in the analyzed source tree, except
for the case below (a project that sets its own intermediate path). Lurp
writes only here:

| Path | Content |
|---|---|
| `%LOCALAPPDATA%\lurp\<sha256-12 of the solution path>\` on Windows, `~/.local/share/lurp/<sha256-12 of the solution path>/` on Linux (under `$XDG_DATA_HOME` when it is set), or the `--output-dir=` path | `index.db` and its `-wal` and `-shm` files; CLI `context` capsule files `capsule-<symbol>-<hash>.json` |
| the default cache folder (even when `--output-dir=` is set) | two MSBuild redirect files, the design-time intermediates under `obj\<project>-<path hash>\<tfm>\`, and the `OutputPath` redirect under `...\bin\` |
| `%LOCALAPPDATA%\lurp\locks\` on Windows, `$XDG_DATA_HOME/lurp/locks/` on Linux (or `~/.local/share/lurp/locks/` when unset) | solution lock files, named by a hash of the solution path |
| `index.db.lock` beside the database | database lock file |
| the `--output-json=` path | the snapshot manifest export of `--mode=index` |

Lurp creates the default cache folder when it is missing. It falls back to the
system temp folder (`<temp>/lurp`) only when both `HOME` and `XDG_DATA_HOME` are
missing on Linux, or `LOCALAPPDATA` is unavailable on Windows.

`<path hash>` is MSBuild's `StableStringHash` of the project file path. It keeps
projects with the same name in separate intermediate folders.
The cache folder name uses the first 12 lowercase hexadecimal characters of
the SHA-256 hash of the canonical solution path. Lurp lowercases that path
before hashing on Windows and preserves its case on Linux.

Lock files stay after a run. Only the open handle is the lock.

An explicit `--output-dir=` inside the solution directory gets a warning on
stderr. A project that moves its own intermediate path, or assigns
`CustomBeforeMicrosoftCommonTargets` in its project file, keeps its design-time
files in its own `obj/` and is reported with the boundary
`intermediate_redirect_not_applied`. See
[ARCHITECTURE.md](docs/ARCHITECTURE.md), section 8, rule 1.
