# Lurp 5.1.0 (draft)

5.1.0 skips third-party Roslyn analyzers by default during indexing and runs them concurrently across projects when opted in. The CLI/MCP contract moves from 12 to 13. The database schema, extractor version and output schema are unchanged.

### Third-party analyzers are skipped by default; opt in with `--with-analyzers` (CLI/MCP contract version 13)

`--mode=index` now stores compiler diagnostics only unless you pass `--with-analyzers`. `--skip-analyzers` remains accepted as a no-op for existing scripts. Passing both `--with-analyzers` and `--skip-analyzers` exits with code `1`. The `--skip-analyzers` flag description, the `lurp_index` tool description and the `lurp_diagnostics` tool description are updated to match the new default.

MCP `lurp_index` adds the optional boolean parameter `with_analyzers` (default `false`). `skip_analyzers` remains accepted for compatibility. Passing both parameters returns `InvalidParams` with `"with_analyzers and skip_analyzers cannot be combined."`.

The snapshot identity already records the analyzer mode, so analyzer-off and analyzer-on runs produce distinct snapshot IDs and switching modes rebuilds cleanly.

### Opt-in analyzer runs execute concurrently across projects

With `--with-analyzers` or `with_analyzers: true`, Lurp runs analyzer diagnostics for different projects concurrently, bounded by `Environment.ProcessorCount`. Each project keeps `concurrentAnalysis: false` so Roslyn's partial-type callback ordering is preserved. Combined diagnostics are sorted by the canonical nine-field key before storage, so repeated full and incremental runs store byte-identical rows in the same `diagnostic_id` order.

## Versions

| Component | 5.0.0 | 5.1.0 |
| --- | --- | --- |
| Tool | 5.0.0 | 5.1.0 |
| Database schema | v62 | v62 |
| Extractor | 1.17.0 | 1.17.0 |
| CLI/MCP contract | v12 | v13 |
| Output schema | v10 | v10 |
