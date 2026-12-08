# Lurp 4.4.0

Run an index after the upgrade to schema v59. An incremental index is
enough: the migration adds and replaces indexes only, and the stored facts do
not change. Until the migration runs, a read command stops with the schema
message and names the index command.

## Breaking changes (CLI/MCP contract version 11)

### Bounded pages

A page of `--mode=impact`, `--mode=context --tier=` and
`--mode=dead-candidates`, and of `lurp_impact`, `lurp_context` tier pages and
`lurp_dead_candidates`, now ends before it passes 40,000 UTF-8 bytes, or at
its item limit, whichever comes first. Before, only the item limit ended a
page. On `Lurp.slnx` the audit measured 83,927 bytes for 50 dead candidates.

- The CLI counts the bytes that it writes: the indented `--output=json`
  document with its line ending, or every `--output=jsonl` record with its
  line ending. `--output=summary` has no byte cap. The MCP tools count the
  bytes of `content[0].text`. A JSON page holds fewer items than a compact
  MCP page.
- Impact `truncated.reason` is now `limit` or `size`. Tier pages and
  dead-candidate pages have a new `page_end` field with the same values, and
  `null` on the last page. The cursor continues after the last delivered
  item.
- The dead-candidate totals (`candidate_count`, `dead_count`,
  `uncertain_count`, `unresolved_count`) stay exact on every page.
- A page always delivers at least one item. When one item alone does not fit,
  the page cuts it: a tier item's `source` ends with
  `// … source truncated to fit the page; read the whole declaration with get-source (CLI) or lurp_get_source (MCP) …`;
  a dead candidate's `locations[]` is shortened, and `declaration_count` and
  `declaration_span` keep their full values; an impact page keeps one symbol
  and removes first-page groups, then semantic causes, then hop sites.
- `McpLimits` lists the cap, so the MCP limits tables in
  `docs/CLI_REFERENCE.md` and `SECURITY.md` show it.

### Impact hop table

An impact response has a new page-level `hops` table. It lists each hop of the
page's witness paths once, keyed by source, target and edge kind, in order of
first use. `witness_path` is now `{total_steps, hop_indexes}`: the hops of the
path, first hop first, as indexes into `hops`. Before, each symbol repeated
every hop of its path with two symbol IDs and up to 20 sites, and symbols
that share a path prefix repeated the same hops. In `--output=jsonl`, `hops`
is in the meta record and each symbol record carries `hop_indexes`.

### Impact groups and semantic causes

- The CLI now also writes at most 50 first-hop groups, on the first page
  only, with `group_count_total` and `groups_truncated`. Before, the CLI
  wrote every group on every page, and only `lurp_impact` applied the limit.
  `--output=summary` names the number of first hops that it does not list.
- `group_count_total` and `groups_truncated` are now always present.
- The new `semantic_causes_truncated` field is `true` when the byte cap
  removed semantic causes from the page.

### Capsule source appears once (output schema v9)

A context capsule now delivers each piece of source once.

- `affected_public_surfaces` entries are references. Each entry has
  `symbol_id`, `fully_qualified_name`, `kind`, `provenance`, the location
  fields and the new `from_tier` field (`anchor`, `contracts`,
  `direct_callers` or `registered_implementations`), which names the section
  that holds the source. The entries no longer have `source`, `edge_kind`,
  `inclusion_reason`, `relationship` or `direct`. Before, each entry repeated
  the source of the anchor or of a tier item.
- `surrounding_source` leaves out a sibling when every source span of the
  sibling lies inside the anchor source in the same document version: the
  members of a type anchor, in every declaration part, and the accessors of
  a property or event anchor. Before, the capsule delivered their source a
  second time. A sibling outside the anchor stays.
- When the budget cuts the anchor source after siblings were left out, the
  `surrounding_source` record (`empty` or `unresolved`) changes to
  `budget_exhausted`, and
  `inclusion_reasons["omitted_tiers_budget_exhausted"]` names `--tier=`.
- `--tier=surrounding_source` and the `lurp_context` tier pages carry no
  anchor source, so they still list every sibling.
- `estimated_tokens` counts the serialized references in place of the
  repeated source. At the same `--content-budget`, a capsule can keep more
  tier items.

### Status summarizes project document paths

The `status` manifest now summarizes `project_documents` by default, as it
already did for `document_versions`. Before, the manifest listed every
document path of every project in every `status --output=json` and
`lurp_status` manifest response.

- Without `--detail=documents` (CLI) or `sections=documents` (MCP), the
  manifest has `project_document_counts` (project name to document count) in
  place of `project_documents`. `documents_note` names both maps and the
  switch that restores them.
- With the switch (or `all`), the manifest has `project_documents` as before.
- When `lurp_status` fits a response to `max_bytes`, it summarizes
  `project_documents` to `project_document_counts`. The `omitted_fields` entry
  for `project_documents` has the reason `summarized`. Before, the tool
  removed the map, and the reason was `budget_exhausted`.

### Tool descriptions

The `lurp_impact`, `lurp_context` and `lurp_dead_candidates` descriptions now
state the byte cap and the `limit`/`size` values. The `lurp_impact`
description also states that each witness path indexes the page's `hops`
table. The `--limit=` (impact, dead-candidates) and `--tier-limit=` flag
descriptions state the byte cap too. The dead-candidate response text in
`docs/CLI_REFERENCE.md` names `page_end`. The `--detail=` flag of `status`
and the `sections` parameter of `lurp_status` state that `documents` also
restores the per-project document paths.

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

The `lurp_dead_candidates` tool description is now 1,965 characters, with the
page-end sentence of "Bounded pages". Before, it was 6,969 characters. It
contained the full suppression ladder, the store algorithm and the response
field list, and a client that does not defer tool schemas sends it in every
`tools/list`. The new description gives the
candidate definition, each `status` and `reason` value, the default
exclusions and the parameters that lift them, and the one-hop rule. It points
to the `--mode=dead-candidates` section of `docs/CLI_REFERENCE.md` for the
full ladder. The tool's `outputSchema` declares the response fields. The
classification and the parameters do not change. The full ladder text in
`docs/CLI_REFERENCE.md` does not change. The response text there names the
new `page_end` field of "Bounded pages".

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
  again.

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

## Cheaper incremental closure

- The reverse-edge closure of an incremental index reads each wave in at
  most three queries: the incoming-edge sources of all symbols of the wave,
  the declaration paths of the sources without a stored document, and the
  declaration paths of their containing types. Before, it ran one query for
  each symbol and one for each edge without a source document. The path read
  returns no document content and no line starts.
- A `convention_scan` site seeds the closure only when the run has a
  declaration-level change. A scan's match set changes only when a type is
  added to the scanned assembly, and only a declaration-level change adds a
  type. Before, every incremental run re-extracted every scan-site document,
  also after a body-only edit. The other incompleteness reasons seed as
  before.
- The semantic diff skips the metadata comparison of a symbol whose metadata
  text is equal in both snapshots. It reads the two bodies of a symbol only
  when the two signatures are equal.
- The closure no longer reads the line starts and spans of a source
  declaration. Unreadable stored line starts or an unreadable declaration
  span no longer stop the closure. The readers that map positions still stop
  on them.

On `Lurp.slnx`, after a body-only edit of one file, `affected_project_resolution`
takes 190 ms (before, 243 ms). The values are the median of 5 runs that
alternate with the 4.4.0 build before this change and start from the same
database. The wall time (28,961 ms, before 29,591 ms) and the other steps do
not change more than the spread between runs. `Lurp.slnx` has no convention
scan, so the change to the scan seed does not show there.

The stored facts and the output do not change.

## Less work per declaration and per test

- The declaration extractor builds the ID, the name and the metadata of a
  symbol only when the symbol has a declaration in the indexed scope.
- Declaration spans use one UTF-8 offset map for each syntax tree. Before,
  each span end counted the bytes from the start of the file, and each
  declaration copied the whole file into a new string.
- Indexing stores every document as UTF-8. The span code now stops with an
  error that names the document if a stored encoding is not `utf-8`. Before,
  it had branches for UTF-16 that no stored document reached.
- The test adapter compares assembly symbols, and the adapters compare a type
  with a framework metadata name without building the name string.
- The test adapter computes each symbol ID and the ordered steps of each
  visited body once for each test project. Before, it computed them again for
  each test that reached them. Each test still walks breadth-first, so the
  edges keep their order.
- An incremental index that finds no change no longer registers MSBuild, and
  it no longer prints the `MSBuild:` line. The line now comes after the
  `Strategy:` lines.

On `Lurp.slnx`, the test adapter takes 817 ms for `Lurp.Tests` and allocates
114.6 MB (before, 1,018 ms and 225.6 MB). On eNoteV2, `eNote.Tests` takes
123 ms and allocates 11.7 MB (before, 185 ms and 22.3 MB). The values are the
median of 3 cold full index runs that alternate with the 4.4.0 build before
this change. `extraction_loop` and the wall time do not change more than the
spread between runs. The edges keep their `edge_id` order.

The stored facts and the output do not change.

## Full status loads no analyzers

A full freshness check (`--mode=status --solution=`, and `lurp_status` with
`full`) no longer loads the analyzer and generator assemblies of the
solution. Only an index run loads them, to find the assemblies that do not
load. Before, each full check loaded every assembly and created each analyzer
and generator type, but used none of them. In `--mode=serve`, the process kept
these assemblies in memory until it stopped.

The index run writes the same analyzer warnings and the same
`analyzer_load_failed` rows as before. The `solution_load` timing row still
includes the check.

## Smaller tool package

The package no longer contains the native SQLite files for browser, Android,
iOS, iOS simulator and Mac Catalyst (11 files, 24,353,182 bytes
uncompressed). No .NET tool host loads these files. `Lurp.deps.json` no longer
names them.

The package keeps the native SQLite files for Windows (x86, x64, arm64), macOS
(x64, arm64) and every Linux architecture and libc variant that it had
before. The assets of other packages do not change.

The package is about 38.5 MB. The 4.3.0 package was about 50.4 MB.

## Versions

| Component | 4.3.0 | 4.4.0 |
| --- | --- | --- |
| Tool | 4.3.0 | 4.4.0 |
| Database schema | v58 | v59 |
| Extractor | 1.16.0 | 1.16.0 |
| CLI/MCP contract | v10 | v11 |
| Output schema | v8 | v9 |
