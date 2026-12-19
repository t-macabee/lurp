# Lurp 4.4.1

4.4.1 fixes the `omitted_tiers` record of a context capsule and the source cap
of a capsule item. The extractor, the database schema, the CLI/MCP contract and
the output schema do not change. No index run is needed.

## Upgrade from 4.4.0

Install 4.4.1. A capsule file that 4.4.0 wrote keeps its old records. Run the
same context request again to write the capsule file again.

## Changes

### A tier cut to a prefix stays `budget_exhausted`

When a capsule is over its budget, Lurp first keeps a greedy prefix of a tier
and records `budget_exhausted` for that tier. Then Lurp can cut the source of
the kept items at the per-item cap, which records `summarized`. In 4.4.0, the
`summarized` record replaced the `budget_exhausted` record. The capsule then
said that the tier had all its items, but items were missing.

Example: a capsule of eNoteV2 at `0c47454` for
`RecommendationService.GetRecommendedInstrumentsAsync` kept 6 of the 39 direct
callers. 4.4.0 recorded `direct_callers` as `summarized`. 4.4.1 records
`budget_exhausted`, and the `--output=summary` line tells you to fetch the tier
with `--tier=direct_callers`.

Now a `summarized` record does not replace a `budget_exhausted` record of the
same category. A later `budget_exhausted` record, which clears the section,
still replaces an earlier record. The set of reason values does not change.
[Reading `omitted_tiers`](CLI_REFERENCE.md#reading-omitted_tiers) and
[ARCHITECTURE.md §6](ARCHITECTURE.md#6-context-capsules) now state that the items of a
`budget_exhausted` prefix can also have cut source.

### The per-item source cap includes the truncation marker

The per-item source cap is 800 characters. In 4.4.0, Lurp kept 800 characters
of source and then added the truncation marker, so a cut source had 840
characters. Lurp now counts the marker inside the cap, as it does for the
anchor source. A cut source is never longer than the cap, and never longer than
the source that it cuts. The `estimated_tokens` and `estimated_artifact_tokens`
of a capsule with cut item source become smaller.

### The order of capsule tiers in the CLI reference

The CLI reference said that each capsule tier sorts by depth, then by symbol ID.
Only `direct_callers`, `second_degree_context` and `relevant_tests` sort in that
order. [Paths, topology and section order](CLI_REFERENCE.md#paths-topology-and-section-order)
now states the order of each tier. For example, `direct_callees` lists the
direct targets in call-site order, then the dispatch candidates. The behavior
does not change.

## Versions

| Component | 4.4.0 | 4.4.1 |
| --- | --- | --- |
| Tool | 4.4.0 | 4.4.1 |
| Database schema | v59 | v59 |
| Extractor | 1.16.0 | 1.16.0 |
| CLI/MCP contract | v11 | v11 |
| Output schema | v9 | v9 |
