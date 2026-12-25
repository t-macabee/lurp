# CLI / MCP Contract Versioning

`VersionConstants.CliMcpContractVersion` (`src/Workspace/VersionConstants.cs`) is the single integer that versions the externally-visible CLI and MCP surface that other agents integrate against.

It is intentionally separate from `MigrationRunner.LatestVersion` (SQLite schema), `OutputSchemaVersion` (capsule JSON shape), and `ExtractorVersion` (semantic fact derivation). Those cover storage and derivation; this covers the *invocation* shape.

`OutputSchemaVersion` versions the context capsule document (`capsule-*.json`; the snapshot manifest stores it). Move it by `+1` when the capsule changes in a breaking way: a field is removed, renamed or re-typed, or its meaning changes (the list under "Breaking", applied to the capsule). An added field does not move it. A breaking capsule change also moves `CliMcpContractVersion`, because the capsule is part of the CLI machine-contract output. A release moves it at most once. `CliMcpContractSnapshotTests.OutputSchemaVersion_IsExpected` holds the literal.

Every extractor has a version string: each edge extractor in `ExtractorConstants`, each framework adapter (`IFrameworkAdapter.Version`), and the aggregate `ExtractorVersion`. Move the string of an extractor when the rows that it writes change. Move `ExtractorVersion` when any extraction output changes: edges, declarations, symbol metadata, binding-incompleteness rows, annotations. A string moves at most once in a release: when it already moved after the last release, a second change keeps it. `ExtractorVersionGateTests` (a Slow test) enforces the rule. It extracts the committed corpora `CallShapes`, `CrossProject` and `ExtractorGate`, hashes the output of each extractor, and compares the result with `tests/Snapshots/extractor-versions.txt`. Changed output with an unchanged version fails. A changed version with unchanged output fails. The test writes `tests/Snapshots/extractor-versions.actual.txt`: review it, copy it over the gate file, and give the reason in the commit message. A change of a corpus, of the .NET SDK or of a referenced package can also change the output without an extractor change; then copy the changed rows, keep the versions, and say so in the commit message. The gate file is the record of every extractor version string. All of these versions are part of the snapshot identity, so each move produces a new snapshot.

It is surfaced programmatically so callers can check it without scraping help text:

- **CLI**: `status --json` / `status --output=json` includes `contract_version` alongside `schema_version` in every branch — never-indexed, snapshot-only, and freshness-checked. The human-readable `status` summary also prints `Contract version: N`.
- **MCP**: `lurp_status` prints `contract=<N>` on its header line (and `schema: <S>` under `detail:` when a manifest section is requested). See `src/Mcp/Tools/StatusTool.cs` — the same pattern `StatusHandler` uses for `GetCurrentSchemaVersion`.

## Contract layers

Lurp separates its surface into two layers:

- **Strict machine contract:** CLI modes (`--mode=...`), CLI flags (`src/Program.cs`, `src/FlagCatalog.cs`), CLI `--output=json` and `--output=jsonl` payloads (field names, value types, and explicit `null` keys), CLI raw-source text surfaces (`get-source` and `get-symbol` source views), the context capsule document (`capsule-*.json`), and the MCP input/behavioral surface (tool names, parameter names/types/required markers/defaults, `McpLimits`, tool annotations `ReadOnly`/`Destructive`/`OpenWorld`, error rejections, read-only SQLite safety, stdio purity, and underlying semantic facts). Changes here follow the breaking/non-breaking rules below and are guarded by `tests/CliMcpContractSnapshotTests.cs` and `tests/OutputContractSnapshotTests.cs`.
- **Flexible LLM presentation layer:** CLI `--output=summary` formatting and MCP tool response presentation (`content[0].text` format, field abbreviation, omitting empty or `null` fields, and whether `structuredContent` or `outputSchema` is emitted). Presentation changes are not locked in `tests/Snapshots/output-contract.txt` and do not bump `CliMcpContractVersion` or `OutputSchemaVersion` as long as tool inputs, error semantics, and underlying facts stay valid.

## What counts as breaking vs non-breaking

### Breaking (requires bumping `CliMcpContractVersion`)

- Removing a CLI mode (`--mode=...`) or an MCP tool (`lurp_*`).
- Removing a flag (`--foo=`, `--bar`) or a tool parameter (`foo`, `bar_baz`).
- Renaming a flag, a tool, a tool parameter, or a JSON field name in any CLI machine-contract payload (`--output=json`, `--output=jsonl`, or `capsule-*.json`).
- Changing the type of a CLI flag, an MCP tool parameter, or a CLI JSON/JSONL/capsule field (e.g. `string` → `int`, `string` → `array`, `int` → `bool`).
- Changing default behavior (e.g. a flag that previously defaulted to `false` now defaults to `true`, a `limit` default changing from 20 to 50, a search that previously returned `all` now returning `symbol` only).
- Making an optional flag/param required, or tightening its accepted values (e.g. rejecting a previously accepted enum value).
- Changing the semantics of an existing flag/param without renaming it.

A release increases `CliMcpContractVersion` at most once. If the version already changed since the last release, keep that version and record each later breaking change under the same `(CLI/MCP contract version N)` heading. See Process step 5.

### Non-breaking (does not bump the contract version)

- Adding a new CLI mode.
- Adding a new optional flag to an existing mode (with a backward-compatible default).
- Adding a new MCP tool.
- Adding a new optional parameter to an existing MCP tool (with a backward-compatible default).
- Adding a new JSON field to a CLI JSON/JSONL/capsule payload (additive; old fields remain with the same name/type/semantics; updates `tests/Snapshots/output-contract.txt`).
- Adding a new enum value to an accepted-values set where the previous values remain valid.
- Rejecting a value that no document, tool description or test ever listed as accepted, and that an earlier version accepted only by accident (for example an empty string read as the default). The release notes must name the case. A value that appears in docs, tool descriptions or tests is not covered.
- Rejecting an MCP tool argument whose name the tool's input schema does not declare. The CLI rejects an unknown flag in the same way (`ERROR: unknown flag ...`). The release notes must name the case.
- Changing LLM-facing presentation: CLI `--output=summary` formatting or MCP tool response presentation (`content[0].text` format, field abbreviation, omitting `null` or empty fields, or changing/omitting `structuredContent` and `outputSchema`) when tool inputs, error semantics, and underlying facts stay valid. These changes do not update `tests/Snapshots/output-contract.txt`.

### Description text

The wording of a flag description or a tool description is not contract. A clearer sentence, a fixed typo or a new example does not bump `CliMcpContractVersion`. A statement in a description about a default, a limit, an allowed value or a requirement describes behavior. A change of that behavior is breaking or non-breaking by the lists above. The release notes name every changed description.

### How the tests enforce it

- Update `tests/CliMcpContractSnapshotTests.cs` to show the new surface. The test snapshot is the review gate for the **named** surface: a mode, flag, tool, or parameter that is silently added, removed, or renamed fails the build.
- JSON field paths and types for every CLI `--output=json` and `--output=jsonl` mode (and the context capsule) are covered by `tests/OutputContractSnapshotTests.cs` (`tests/Snapshots/output-contract.txt`); a field that is added, removed, renamed, or re-typed shows as a diff in that snapshot, for every shape the snapshot fixture produces. A shape the fixture does not produce (for example a `diff` `detail` of a change type it never makes) is not covered. MCP response payloads are deliberately excluded so LLM-facing presentation can evolve without JSON shape lock-in.
- One CLI mode is deliberately excluded from `tests/OutputContractSnapshotTests.cs`: `serve` (the MCP stdio transport; its tool/parameter surface is locked by `tests/CliMcpContractSnapshotTests.cs` and its runtime behavior and fact parity are tested under `tests/Mcp/`). `get-source` and the five source-text `get-symbol` views (`signature`, `body`, `declaration`, `containing-type`, `surrounding`) print raw text, so each is recorded as a single `$ text` line with no field shape.
- The generated sections of `README.md` (the version line and the MCP read/write tool lists), `docs/CLI_REFERENCE.md` (the version line, the flag tables, the MCP tool lists and table, the MCP limits, and the dead-candidate ladder and response text), `docs/ARCHITECTURE.md` (the version line, the declared-boundary table and the MCP read/write tool lists) and `SECURITY.md` (the MCP access table, the MCP limits and the tool total) are compared with the code by `tests/DocsInSyncTests.cs`. A change to a flag's value hint, allowed values, requirement or description, or to an MCP parameter's type or default, fails that test until the docs are regenerated. Defaults of CLI flags are part of the flag description, so a changed default relies on review.

## Process

1. Change `Program.ModeRegistry` (`src/Program.cs`; each flag is a `FlagSpec` from `src/FlagCatalog.cs`) or any `src/Mcp/Tools/*.cs` tool definition, or any code path that shapes JSON/JSONL output.
2. Run `dotnet test` — `CliMcpContractSnapshotTests` will fail with a diff showing the named-surface delta. `OutputContractSnapshotTests` is tagged `[Trait("Category", "Slow")]`, so `dotnet test` skips it; run it with `dotnet test tests/Lurp.Tests.csproj --filter "FullyQualifiedName~OutputContractSnapshotTests" --settings tests/full.runsettings`. It (`tests/Snapshots/output-contract.txt`) will fail with a diff showing any JSON field-path/type change across all CLI machine-contract modes. Run `DocsInSyncTests` too (it needs no slow settings).
3. Decide whether the delta is breaking (see above). If the change is breaking and the version did not change since the last release, increase `VersionConstants.CliMcpContractVersion` by `1`.
4. Update the expected snapshot in `tests/CliMcpContractSnapshotTests.cs` to the new named surface and re-run tests. For `OutputContractSnapshotTests`, review the `.actual.txt` the test writes, copy it over `tests/Snapshots/output-contract.txt`, and re-run. Regenerate the docs with the command in [CONTRIBUTING.md](CONTRIBUTING.md#climcp-contract-versioning) (bash and PowerShell), then read the diff of the docs. `DocExamplesInDocsTests` fails when a command in the docs no longer parses against the registry.
5. Record each breaking change in the release notes of the next version (`docs/RELEASE_NOTES_<version>.md`). Use a heading that ends with `(CLI/MCP contract version N)`. State what changed and why. Update the contract row in the version table. Every notes file has a "Versions" table (rows Tool, Database schema, Extractor, CLI/MCP contract, Output schema; one column for the release before and one for this release). `ReleaseNotesTests` checks that the newest table states the current constants, that each table starts where the one before ends, that a contract move has its heading, and that README links each notes file. The test also checks the first line of each notes file. Use `# Lurp <version>`. Add `(draft)` only when the file version is above the tool version. The README entry follows the same rule: the link and ` (draft)` above the tool version, or the link, `: ` and a summary. No migration is needed — callers compare `contract_version`.

## Non-goal

This does not freeze the CLI/MCP surface. Active development continues; the version exists to make future changes *visible and versioned*, not to block them.
