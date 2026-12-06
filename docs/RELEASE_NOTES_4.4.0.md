# Lurp 4.4.0 (draft)

## Compact MCP tool text

Every MCP tool now writes `content[0].text` as compact JSON, with no
indentation and no line breaks. The text is the same payload as
`structuredContent`. The model reads the text as input tokens, so the
indentation cost tokens and carried no information. `structuredContent` and
each tool's `outputSchema` do not change. CLI output does not change: the
CLI capsule file and CLI `--output=json` stay indented.

`lurp_context` now serializes the capsule once and writes the response
envelope around that text. Before, it serialized the capsule, parsed the
result into a document and serialized the envelope again.

`estimated_artifact_tokens` and `token_estimate.delivery` now measure the
capsule in the format that the surface delivers. For `lurp_context`, they
measure the compact capsule JSON inside `content[0].text`, so the value is
smaller than before for the same capsule. For the CLI, they measure the
indented capsule file, as before. `estimated_tokens` and
`token_estimate.budget_basis` do not change.

## Short `lurp_dead_candidates` description

The `lurp_dead_candidates` tool description is now 1,878 characters. Before,
it was 6,969 characters. It contained the full suppression ladder, the store
algorithm and the response field list, and a client that does not defer tool
schemas sends it in every `tools/list`. The new description gives the
candidate definition, each `status` and `reason` value, the default
exclusions and the parameters that lift them, and the one-hop rule. It points
to the `--mode=dead-candidates` section of `docs/CLI_REFERENCE.md` for the
full ladder. The tool's `outputSchema` declares the response fields. The
classification, the parameters and the response do not change. The full
ladder and response text in `docs/CLI_REFERENCE.md` do not change.

## Versions

| Component | 4.3.0 | 4.4.0 |
| --- | --- | --- |
| Tool | 4.3.0 | 4.4.0 |
| Database schema | v58 | v58 |
| Extractor | 1.16.0 | 1.16.0 |
| CLI/MCP contract | v10 | v10 |
| Output schema | v8 | v8 |
