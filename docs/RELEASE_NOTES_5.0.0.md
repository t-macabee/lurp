# Lurp 5.0.0 (draft)

5.0.0 fixes the `omitted_tiers` record of `second_degree_context`, the
`surrounding_source` tier of a context capsule, inherited dispatch
candidates in `direct_callees` and project-wide binding loss warnings in
capsule uncertainties. The extractor, the database schema, the
CLI/MCP contract and the output schema do not change in these corrections.
No index run is needed.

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

### `surrounding_source` shows the nested siblings of a nested type

For a nested type anchor, Lurp listed the members that its containing type
declares. It did not list the other nested types that the containing type
contains.

A nested type anchor now lists its own members and nested types first. It then
lists the other nested types of its containing type. It does not list the
containing type's members. A member anchor still lists every member and nested
type of its containing type.

### `direct_callees` recovers inherited implementations and grades filtered candidates

A type can inherit an interface implementation from a base type that does not
itself declare the interface. A call through the interface recorded that
possible mapping, but capsule assembly checked only the declaring base type
against the call site's receiver constraints. The base type does not satisfy
them, so the candidate was missing from `direct_callees`. Every dispatch
candidate that did appear also carried `global_implementation_relation`,
even when the receiver constraints had filtered it or the underlying
`MayDispatchTo` edge was only `possible`.

Capsule assembly now follows inheritance from the declaring type when a
possible mapping fails the receiver check. One subtype must satisfy every
constraint of one alternative on its own; sibling subtypes are never
combined. The inclusion reason names that subtype witness separately from
the declaring type. Accepted constrained candidates now carry
`receiver_filtered_dispatch_candidate`. An unfiltered member access keeps
the underlying grade: `possible` for a possible mapping and
`global_implementation_relation` only for a compiler-proved mapping. The
underlying grade stays in the inclusion reason. Both capsule grades remain
outside the stored evidence ladder, so impact filters refuse them as
`--provenance` (CLI) or `provenance` (MCP) values, as before for
`global_implementation_relation`.

### Capsule warnings include project-wide binding losses

A project can lose bindings for the whole project, with no document row.
An analyzer that does not load is one case (`analyzer_load_failed`). A
capsule for a clean file in that project recorded no warning for it. It
only warned when a document in the capsule also had a loss row.

A capsule now warns about a project-wide loss when the project owns a
document retained in the capsule. Ownership comes from the project's
stored document list, so a file linked into several projects warns for
each owner. A loss row for a retained document still counts, and its
project name also carries the project's project-wide rows when no document
list is stored. The warning keeps the existing reason rollup, counts and
project names.

## Versions

| Component | 4.4.1 | 5.0.0 |
| --- | --- | --- |
| Tool | 4.4.1 | 5.0.0 |
| Database schema | v59 | v59 |
| Extractor | 1.16.0 | 1.16.0 |
| CLI/MCP contract | v11 | v11 |
| Output schema | v9 | v9 |
