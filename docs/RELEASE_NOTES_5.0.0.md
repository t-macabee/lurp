# Lurp 5.0.0 (draft)

5.0.0 fixes the `omitted_tiers` record of `second_degree_context` in a context
capsule. The extractor, the database schema, the CLI/MCP contract and the
output schema do not change in this correction. No index run is needed.

## Changes

### A hop limit of one reports `depth_bounded` for second-degree context

`second_degree_context` holds callers from depth two. At `--max-hops=1` (CLI) or
`max_hops=1` (MCP), Lurp did not examine that tier. It still recorded the tier
as `empty`, or as `unresolved` when bindings were lost. Both records claim
more than the request examined.

A capsule at a hop limit below two now records `second_degree_context` as
`depth_bounded`, even when bindings were lost. It is not a proved absence, not
a binding loss and not a budget cut. The capsule is not truncated for this
tier, and the summary does not offer to fetch it. Re-run with a hop limit of
two or more to examine the tier. At two or more hops the tier is examined as
before: an empty tier is `empty` when the relation was observable and
`unresolved` on a relevant binding loss.
[Reading `omitted_tiers`](CLI_REFERENCE.md#reading-omitted_tiers) states the
new reason.

## Versions

| Component | 4.4.1 | 5.0.0 |
| --- | --- | --- |
| Tool | 4.4.1 | 5.0.0 |
| Database schema | v59 | v59 |
| Extractor | 1.16.0 | 1.16.0 |
| CLI/MCP contract | v11 | v11 |
| Output schema | v9 | v9 |
