# Contributing to Lurp

## Prerequisites

- .NET 10 SDK, exactly the version in `global.json` (`rollForward=disable`).
  CI installs the SDK from that same file (`setup-dotnet` `global-json-file`),
  so local and CI builds use the same compiler and the same analyzer rules.
  A new SDK, a patch included, can add analyzer rules, and Release builds treat
  warnings as errors. Dependabot proposes each SDK update as a pull request, so
  CI checks the new rules before they reach `main`. Lurp hosts Roslyn 5.12
  and targets `net10.0`. The hosted Roslyn must not be older than the compiler
  of the pinned SDK, because Roslyn does not load an SDK generator (Razor) that
  references a newer compiler. `RoslynHostVersionTests` fails when an SDK update
  breaks this rule. Install that version with `dotnet-install.sh` or from Microsoft's
  package feed.
- PowerShell 7 (`pwsh`) on every OS. The tests start it (`McpStdioClientTests`),
  and the CI and smoke scripts run under it.
- Familiarity with C# and Roslyn is helpful but not required.

## Build and test

Lurp is shipped as a .NET global tool (`PackAsTool`); run from source via
`dotnet run --project src`. From the repo root:

```bash
dotnet build Lurp.slnx
dotnet test Lurp.slnx
dotnet test Lurp.slnx --settings tests/full.runsettings
```

The first `dotnet test` skips tests tagged `[Trait("Category", "Slow")]`
(`tests/Lurp.Tests.runsettings`). The second runs the full suite, as CI does.
A test run whose filter matches no test fails.

The tests in `tests/Docs/` check the prose of the docs. `DocReferenceTests` checks
that each link and anchor resolves, and that each path, name and flag that a doc
cites exists. `ReleaseNotesTests` checks the release notes (the rules are in
`VERSIONING.md`, Process step 5). `ReadmeModeTableTests` checks that the README
mode table names every mode except `serve`, which the README names in its MCP
paragraph. A name or a flag of another repository or tool goes into
`tests/Docs/external-names.txt` or `tests/Docs/external-flags.txt`, one line with
its reason.

Tests run on xunit 2.9.3 today. Moving to xunit.v3 is planned, not scheduled: it
swaps the `xunit` and runner packages in `tests/Lurp.Tests.csproj` and needs a v3
replacement for the v2-only skip helper, plus an audit of v2-only assertion and
attribute APIs. NuGet and GitHub Actions updates are watched by
`.github/dependabot.yml`.

## Repository layout

- `src/`: the tool. `Lurp` Exe (Program.cs, Handlers/, Workspace/, Adapters/), and `Lurp.Storage` Lib (Storage/ with `PathNormalizer.cs`, Migrations/). `src/Mcp/` holds the MCP server and tools (`McpServeHandler.cs`, `Tools/`), `src/Shared/` the FQN/symbol-ID helpers (`FqnNormalizer.cs`, `SymbolIdFactory.cs`), and `src/Helpers/` the compilation helper (`CompilationHelper.cs`).
- `tests/`: the `Lurp.Tests` project (xunit).
- `docs/`: [ARCHITECTURE.md](docs/ARCHITECTURE.md), [CLI_REFERENCE.md](docs/CLI_REFERENCE.md), the release notes `docs/RELEASE_NOTES_<version>.md` (listed in [README.md](README.md#documentation--license)) and the point-in-time demo pages `MODEL_VIEW*.html` listed in `scripts/model-view/pages.json` (generated, see `scripts/model-view/`).
- `notes/`: internal evidence log ([TRUST_KERNEL.md](notes/TRUST_KERNEL.md)).
- `scripts/`: the convergence, parity, smoke, performance and model-view tooling; each folder is described in [scripts/README.md](scripts/README.md).
- Top level: `parity/targets.json`, `perf/baselines/`, and `.github/workflows/` (`ci`, `codeql`, `perf-gate`, `real-parity`, `release`).

## Conventions

- Handlers consume persisted facts; they must not create a second semantic-analysis engine.
- Snapshots are immutable. Do not alter persisted snapshots merely to make a test pass.
- Prefer narrow validation (the directly affected test, then its class, then the project).

## CLI/MCP contract versioning

What counts as breaking or non-breaking, and the tests that enforce it, are in
[VERSIONING.md](VERSIONING.md).

A shape snapshot covers the JSON/JSONL *shape* (field paths and types) of every CLI
machine-contract mode: `tests/OutputContractSnapshotTests.cs` compares against
`tests/Snapshots/output-contract.txt`. On a mismatch the test writes
`tests/Snapshots/output-contract.actual.txt` (gitignored) and fails with the diff. Review
the `.actual` file, copy it over `output-contract.txt`, and re-run. Bump
`CliMcpContractVersion` when the change is breaking. This test is tagged
`[Trait("Category", "Slow")]`, so `dotnet test` skips it; run it with
`dotnet test tests/Lurp.Tests.csproj --filter "FullyQualifiedName~OutputContractSnapshotTests" --settings tests/full.runsettings`.

A change to a flag or an MCP tool also changes the generated docs. Regenerate them, then
review the diff of the docs.

bash:

```bash
LURP_UPDATE_DOCS=1 dotnet test tests/Lurp.Tests.csproj --filter "FullyQualifiedName~DocsInSyncTests"
```

PowerShell:

```powershell
$env:LURP_UPDATE_DOCS = '1'; dotnet test tests/Lurp.Tests.csproj --filter "FullyQualifiedName~DocsInSyncTests"; Remove-Item Env:LURP_UPDATE_DOCS
```

## Releasing

1. Prepare the release commit. Set `<Version>` in `src/Lurp.csproj` (the only
   literal of the tool version). Write `docs/RELEASE_NOTES_<version>.md` with its
   "Versions" table. Remove `(draft)` from its title. Link it in the README list,
   with a summary in place of `(draft)`, and change the version of the README
   install line. Regenerate the docs (see "CLI/MCP contract versioning" above).
   `ReleaseNotesTests` fails until the notes, the table, the README entry and the
   install line agree with the constants.
   If `ExtractorVersion` changed since the last release, regenerate each page that
   `scripts/model-view/pages.json` lists, from a clean clone at the commit that the
   README names (for eNoteV2, the commit in `parity/targets.json`). Use the commands
   in `scripts/README.md`. Update the README line of each page.
   A release commit cannot embed its own SHA, so clone the commit before the release
   commit for `MODEL_VIEW_LURP.html`, and name that commit in its README line.
   `ModelViewStampTests` fails until each line and its page agree.
   At every release, refresh the eNoteV2 samples from a clean clone at the commit in
   `parity/targets.json`. These samples are the README worked example, the README
   performance table (measure with `--protocol=gate`), and the index output under
   "Snapshot Lifecycle" in `docs/CLI_REFERENCE.md`. Update the tool version and the
   commit that each sample names. No test checks these samples.
2. Push to `main`. `ci.yml` builds, tests and packs the tool, and keeps the nupkg for 90 days. The parity gate and the release use the nupkg of the `push` run of `ci.yml` for that SHA. A pull-request run is never used.
3. Run the parity gate on that SHA:

```bash
gh workflow run real-parity.yml -f sha=<sha>
```

A pass needs both legs (Windows and Linux) and writes the `real-parity` status and an attestation.

A baseline refresh is described in [perf/baselines/README.md](perf/baselines/README.md).

4. Optional dry run. It checks every step and stops before the push:

```bash
gh workflow run release.yml -f ref=<sha or tag> -f dry_run=true
```

5. Tag `vX.Y.Z` on that SHA and push the tag. A tag that does not match `v*.*.*` starts no release; another form of `v*.*.*`, such as `v5.0.0-rc1`, fails the release before any check. The `nuget` environment asks for approval before the push.
   After approval, the publish job pushes the package and waits up to 60 minutes for the nuget.org catalog entry. The publish job has a 90-minute limit.
6. Override. Use this only when the parity gate cannot pass. It skips only the parity status and the attestation, and the reason goes into the release body:

```bash
gh workflow run release.yml -f ref=vX.Y.Z -f dry_run=false -f override_reason="<why>"
```

7. The release body is `docs/RELEASE_NOTES_<Version>.md` at the tagged commit.
8. To finish a release that failed after the push, re-run the failed jobs or start `release.yml` with `ref=vX.Y.Z` and `dry_run=false`.
   If the first run used an `override_reason`, use the same reason.
   The publish job skips the duplicate push and waits for the catalog entry.
   The run creates the GitHub release after the entry confirms the tagged commit.
   A package from a different commit fails the release.

## Reporting issues

Strip any sensitive or proprietary code before sharing fixtures or logs.
