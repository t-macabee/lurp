# Lurp 5.1.0 (draft)

5.1.0 skips third-party Roslyn analyzers by default during indexing, runs them concurrently across projects when opted in, trims the MCP toolset to 10 tools (retiring 7 non-semantic tools and `lurp_refresh` while folding `navigate`, `outline`, and stored line-window reads into `lurp_get_symbol`), auto-advances MCP sessions to the latest complete snapshot, allows `--mode=serve --enable-write-tools` to start on an unindexed workspace, switches MCP responses to compact plain text without duplicate `structuredContent` or `outputSchema`, makes MCP `lurp_context` a lean pull-based briefing with an optional `sections` parameter, and lowers MCP default `max_bytes` caps to 16,000 bytes. The CLI/MCP contract moves from 12 to 13. The database schema, extractor version and output schema are unchanged.

### Third-party analyzers are skipped by default; opt in with `--with-analyzers` (CLI/MCP contract version 13)

`--mode=index` now stores compiler diagnostics only unless you pass `--with-analyzers`. `--skip-analyzers` remains accepted as a no-op for existing scripts. Passing both `--with-analyzers` and `--skip-analyzers` exits with code `1`. The `--skip-analyzers` flag description, the `lurp_index` tool description and the `lurp_diagnostics` tool description are updated to match the new default.

MCP `lurp_index` adds the optional boolean parameter `with_analyzers` (default `false`). `skip_analyzers` remains accepted for compatibility. Passing both parameters returns `InvalidParams` with `"with_analyzers and skip_analyzers cannot be combined."`.

The snapshot identity already records the analyzer mode, so analyzer-off and analyzer-on runs produce distinct snapshot IDs and switching modes rebuilds cleanly.

### Opt-in analyzer runs execute concurrently across projects

With `--with-analyzers` or `with_analyzers: true`, Lurp runs analyzer diagnostics for different projects concurrently, bounded by `Environment.ProcessorCount`. Each project keeps `concurrentAnalysis: false` so Roslyn's partial-type callback ordering is preserved. Combined diagnostics are sorted by the canonical nine-field key before storage, so repeated full and incremental runs store byte-identical rows in the same `diagnostic_id` order.

### MCP toolset trimmed to 11 tools; `lurp_get_symbol` absorbs `navigate`, `outline`, and stored line windows (CLI/MCP contract version 13)

Seven MCP tools are retired from `--mode=serve` (`lurp_grep`, `lurp_get_source`, `lurp_outline`, `lurp_navigate`, `lurp_timings`, `lurp_get_annotations`, and `lurp_retract_annotation`). All seven commands stay available in the CLI. Calling any retired MCP tool name returns `isError: true` with migration guidance pointing to native grep/read, `lurp_get_symbol`, or the CLI. `--enable-write-tools` now registers only `lurp_index`.

`lurp_get_symbol` adds `file`, `line`, `column` (0-based), `start_line`, `end_line`, and `limit` so one tool handles single/batch symbol inspection, file+line(+column) declaration navigation, paged file outlines, and stored line-window reads (for `~generated/...` documents and truncated-source continuations). Truncated `lurp_get_symbol` source emits a `continue:` hint targeting `lurp_get_symbol` with `file` and `start_line`.

Changed descriptions: `lurp_get_symbol` and `--enable-write-tools`.

### MCP sessions auto-advance, `lurp_refresh` is retired, and `--enable-write-tools` supports unindexed startup (CLI/MCP contract version 13)

`lurp_refresh` is removed from `--mode=serve` (leaving 9 read tools plus gated `lurp_index`). Calling `lurp_refresh` returns `isError: true` with migration guidance explaining that MCP sessions now advance automatically.

On every default read (`snapshot_id` omitted or `"latest"`), `McpSessionContext` resolves the effective latest complete snapshot from SQLite via `GetLatestSnapshotId()` (honoring any persistent `--mode=pin-snapshot` database pin), advances automatically when it changes, invalidates the freshness cache, and renders transitions as `snapshot_updated: <old12> -> <new12>` (or `none -> <new12>` on the first snapshot) once per transition while omitting it on steady-state calls. Passing an explicit `snapshot_id` reads that complete snapshot without changing the session's active snapshot. Pagination cursors remain bound to their issuing snapshot.

`--mode=serve --enable-write-tools` can now start when `index.db` does not exist yet or contains zero complete snapshots (existing databases are still schema-checked at startup). Before the first snapshot exists, `lurp_status` reports `indexed=false`, semantic read tools return `InvalidParams` pointing to `lurp_index`, and the first `lurp_index` run bootstraps the database so read tools immediately succeed. Read-only `--mode=serve` still fails fast when no snapshot exists.

Changed descriptions: `lurp_index`, `lurp_status`, and `lurp_search`.

### Compact plain-text MCP wire format (drops duplicate structuredContent and outputSchema)

All 10 MCP tools emit compact plain text in `content[0].text` only. `structuredContent` is omitted and `tools/list` omits `outputSchema`. `max_bytes`, paging limits, and the `snapshot_updated:` header measure the rendered UTF-8 text directly. CLI `--output=json` and `--output=jsonl` are unchanged. Changed tool descriptions: `lurp_context`, `lurp_search`, `lurp_impact`, `lurp_diff`, `lurp_get_symbol`, `lurp_diagnostics`, `lurp_status`, `lurp_dead_candidates`, `lurp_query`, and `lurp_index`.

### Lean pull-based default `lurp_context` and 16,000-byte MCP default caps (CLI/MCP contract version 13)

`lurp_context` omits unrequested section bodies by default (`sections` omitted), returning a lean briefing with the anchor source, exact counts and `continue:` hints for every non-empty section, `topology`, uncertainties, suggested verification, completeness, and `omitted_tiers`.

MCP `lurp_context` adds an optional comma-separated `sections` parameter (`contracts`, `direct_callees`, `direct_callers`, `registered_implementations`, `relevant_tests`, `surrounding_source`, `paths`, `all`); unrequested sections are skipped, and `all` returns the full capsule. Empty or unknown values return `InvalidParams`.

MCP `lurp_context` `content_budget` now measures rendered compact UTF-8 text directly, defaulting to 8000 bytes in briefing mode and 16000 bytes when `sections` is passed; CLI `--mode=context` defaults (24000 member / 40000 type) and JSON measurement are unchanged.

Default `max_bytes` on all 9 MCP read tools (`McpLimits.DefaultPayloadBytes` and `StatusTool.DefaultMaxBytes`) drops from 40000 to 16000 UTF-8 bytes; the explicit upper bound stays 400000 and CLI `PageByteCap.MaxBytes` stays 40000.

Changed descriptions: `lurp_context` (tool description, new `sections` parameter, `content_budget` parameter), `lurp_status` (tool description and `max_bytes` parameter), and the shared `max_bytes` parameter description on the 8 non-status read tools.

## Versions

| Component | 5.0.0 | 5.1.0 |
| --- | --- | --- |
| Tool | 5.0.0 | 5.1.0 |
| Database schema | v62 | v62 |
| Extractor | 1.17.0 | 1.17.0 |
| CLI/MCP contract | v12 | v13 |
| Output schema | v10 | v10 |
