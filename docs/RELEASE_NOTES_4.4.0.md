# Lurp 4.4.0 (draft)

Run an index after the upgrade to schema v59. An incremental index is
enough: the migration adds and replaces indexes only, and the stored facts do
not change. Until the migration runs, a read command stops with the schema
message and names the index command.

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

## A full index writes no orphan edge

A full index now removes the relations that have an endpoint outside the
snapshot before it writes the edges. Before, it wrote every relation and its
sites, and then deleted the orphan relations. Those deletes left free pages
in the database. The stored graph, the printed relation counts and the
`edges_dropped_outside_snapshot_scope` buckets do not change. An incremental
index still deletes the orphan relations that it copies forward. Both index
paths now use the same classification rules.

On a cold full index of `Lurp.slnx`, the database has 36,733 pages and 10
free pages. Before, it had 64,551 pages and 23,123 free pages.

The full-index timing rows measure different work:

- `orphan_edge_cleanup` measures the excluded-symbol save, the edge collapse
  and the orphan classification.
- `extraction_loop` now includes the collection of excluded-document symbols.
  It writes only the relations that remain.

## Query indexes and write batches (schema v59)

Schema v59 adds two indexes and replaces two indexes:

- `idx_declarations_document_version` on `declarations(document_version_id)`.
  Schema v44 removed the last index that started with this column. Since
  then, an incremental index read every declaration to find the declarations
  of the changed document versions.
- `idx_binding_incompleteness_snapshot_document` on
  `binding_incompleteness(snapshot_id, document_path)`. An incremental index
  deletes the rows of the changed documents. Before, the delete read every row
  of the snapshot.
- `idx_edges_snapshot_kind` on `edges(snapshot_id, kind)` replaces
  `idx_edges_snapshot_id`. The dead-candidate reads by edge kind now read only
  the edges of that kind. Before, they read every edge of the snapshot. A read
  of every edge of a snapshot in `edge_id` order now sorts the edges.
- `idx_semantic_changes_to_snapshot_symbol` on
  `semantic_changes(to_snapshot_id, symbol_id)` replaces
  `idx_semantic_changes_to_snapshot`. It serves the read of one symbol's
  changes.

The index writes changed too:

- The binding-incompleteness save writes its rows in one transaction. Before,
  each row was a separate commit, and a failed row left the rows before it.
- The declaration save prepares each of its five statements once for a
  batch. Before, it prepared each statement again for each declaration.
- Store connections use `synchronous=NORMAL` and `temp_store=MEMORY`. The
  index database uses WAL mode, so `synchronous=NORMAL` cannot corrupt it. A
  power loss can lose the last commits, and the next index run writes them
  again. The write connection uses a 64 MiB page cache.

Query plans changed:

- Without planner statistics, the dead-candidate incoming-edge read probes
  `idx_edges_snapshot_target` by target. Its kind filter does not take part
  in the index choice.
- Without planner statistics, the recursive `Inherits` step of the
  dead-candidate convention read now looks up each type by its ID. Before, it
  read every edge of the snapshot in each step. Lurp writes statistics after
  each index run, so this applies to a database without statistics.

The stored facts, the snapshot IDs and the output do not change.

## Fewer reads for capsules and dead candidates

- The uncertainty stage of a capsule reads the incoming and outgoing edges of
  each symbol once. Before, each of its passes read them again.
- The check for symbols whose source is generated only is one query for all
  symbols of the capsule, and it reads no document content. Before, it read
  the full declaration source of each symbol two times.
- `lurp_dead_candidates` and `--mode=dead-candidates` classify the candidates
  without document content. They read the content and the line starts only
  for the documents of the delivered page, to build `locations[]`. Before,
  they read the content of every document of every candidate. The
  incoming-edge read returns only the columns that the classification uses.
- Stored line starts or a declaration span that cannot be read now stop only
  the dead-candidate page that delivers a candidate of that document. Before,
  they stopped every page.
- The snapshot read for `status` no longer reads the line starts of each
  document. The stale-extractor check stops at the first stale edge.

On `Lurp.slnx`, median of 5 calls against the 4.4.0 build before this change:
`lurp_context` on `SqliteIndexStore.Dispose` takes 627–636 ms (before,
946–970 ms). CLI `--mode=context` takes 1,204–1,219 ms (before,
1,642–1,764 ms). `lurp_dead_candidates limit=50` takes 462–484 ms (before,
485–634 ms). For dead candidates, the change is not larger than the spread
between runs. The output does not change.

## Versions

| Component | 4.3.0 | 4.4.0 |
| --- | --- | --- |
| Tool | 4.3.0 | 4.4.0 |
| Database schema | v58 | v59 |
| Extractor | 1.16.0 | 1.16.0 |
| CLI/MCP contract | v10 | v10 |
| Output schema | v8 | v8 |
