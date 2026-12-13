# Lurp 5.0.0 (draft)

5.0.0 fixes the `omitted_tiers` record of `second_degree_context`, the
`surrounding_source` tier of a context capsule, inherited dispatch
candidates in `direct_callees`, project-wide binding loss warnings in
capsule uncertainties and the order in which capsule candidates are
selected. Capsule content also has one shared character cost, source cuts
keep text intact, and the budget recovery reason is surface-neutral.
Verification suggestions now group by test project, and capsule warnings are
bounded inside the budget reserve. A public-surface section cut by the budget
is now recorded as `budget_exhausted`, not as empty. The final budget pass now
stops at the first cut that fits instead of bounding every section. The extractor, the
database schema, the CLI/MCP contract and the output schema do not change in
these corrections.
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

### Capsule candidate order no longer follows stored edge order

Capsule tiers kept the order of the stored edges they read. Reversing the
insertion order of otherwise identical facts could change which item a
budget cut kept first, and which edge kind or provenance a deduplicated
item carried. `direct_callees` kept call-site order only as far as that
stored order matched it.

Capsule assembly now sorts candidates inside each existing semantic group
before deduplication. The anchor scope stays anchor first, with declared
members, accessors and declaring types in ordinal ID order. Contracts keep
outgoing edges before proved incoming edges. Registrations keep scope
order and incoming edges before outgoing edges. Siblings keep the group
order of the nested-type correction above. Inside a group, edges sort by
neighbor ID, edge kind, provenance and site, with a missing site last.
Direct callees sort by call site, then target ID and edge kind, and
dispatch candidates after them by dispatch site, source and candidate ID.
Callers and relevant tests keep depth, then ID. Likely change sites finish
ties with role and symbol ID. Uncertainties keep collector order and sort
inside a collector by kind, symbol IDs and description.
Suggested verification entries sort by normalized project path, then full
ID, with a full-suite entry first when present. No stored edge order
changes, and tier pages return the same order as the capsule.

### One content cost, intact source cuts and a surface-neutral recovery reason

Tier selection charged an item with no source 160 characters. The final
budget measure charged it nothing, and each item was rounded to tokens on
its own. Three source-less items cost 159 tokens at selection and 160 in
the final measure.

Both passes now use one item character cost: the source length, or 160
characters when an item has no source. The anchor counts its source length,
and each substantive section counts its compact JSON length with nulls
omitted. The summed characters are divided by three once, so a budget of N
tokens admits up to 3N+2 counted characters.

Anchor and tier-item source cuts could separate a surrogate pair and emit
half of a character that needs two UTF-16 code units. Cuts now keep the
pair whole or drop it. The truncation marker counts inside the
800-character tier cap and inside the anchor allowance, so a cut never
lengthens a source.

`inclusion_reasons["omitted_tiers_budget_exhausted"]` no longer contains CLI
flags. It states that an omitted tier can be fetched for this anchor,
following `next_cursor`, on the CLI and over MCP, and it names a larger
content budget for sections that no tier fetch serves. The CLI summary
still offers `--tier=` because printed CLI text is CLI-only. A
`depth_bounded`, `unresolved` or `unmodeled_construct` record gets no fetch
offer from this reason.

### Verification suggestions group by project, and warnings fit the reserve

A symbol covered by tests in many classes of one test project produced one
suggested-verification entry per test or class, with no bound. One indexed
capsule carried 99 such entries. The warnings list had the opposite defect:
it was appended after the budget pass, so it was neither counted nor bounded.

`suggested_verification` now groups the distinct covering tests by their
indexed project. One test keeps its exact filter and one class keeps its
class filter, each description now stating the distinct test count. Tests in
several classes of one project keep one project entry whose command runs the
whole project (`dotnet test "<project path>"`) and whose description names
the project and the count. Unknown or conflicting project paths keep the
assembly-and-class grouping with the indexed solution as the target.

Both lists are now assembled before the final budget pass and share the
non-tier reserve as a hard ceiling of three characters per reserved token of
additional serialized content, split half and half with unused space going
to warnings first. A list keeps whole entries in order at their serialized
costs, a cut list records one `budget_exhausted` entry, and the new
`uncertainties_omitted` field states how many eligible warnings were left
out. Both lists and that count are part of the content measure. A gap
capsule still keeps its `location_gap` warning at any budget.

### A cut public surface is no longer reported as an empty one

`affected_public_surfaces` holds references into the anchor, `contracts`,
`direct_callers` and `registered_implementations`. Assembly read only the
references retained after tier selection. A capsule whose budget admitted
neither of two public callers recorded the section as `empty`, and a capsule
that admitted one gave no record at all, so a missing caller could have been
public without the capsule saying so. References also kept naming a feeder
section after a budget cut removed it.

Every reference now points into a section the capsule retains. After a
removal, assembly rebuilds each reference from the surviving holders: another
retained tier holding the same symbol supplies the reference, and the
reference drops when none does. When `contracts`, `direct_callers` or
`registered_implementations` loses items to the budget, the section records
`budget_exhausted` even when some references remain, and it records the same
when the budget drops the section itself. Bounding retained item source alone
does not change the record, because every retained ID is still present. With
no budget cut, an empty section is `unresolved` when friend or binding facts
are missing and `empty` otherwise.

### Enforcement stops at the first cut that fits

An over-budget capsule bounded every path section and capped every tier item
at 800 characters before checking the budget again, then cleared whole
sections one at a time. A capsule pushed over budget by its path sections
lost source from every tier even when bounding the incoming paths alone was
enough, and `surrounding_source` was always the first section cleared, even
for a type anchor whose tier priority places it higher.

Enforcement now checks the fit after each step and stops at the first fit.
Incoming paths are bounded to three whole paths, then outgoing paths, then
semantic causes to ten. Tier-item source is then capped one item at a time
from the lowest-priority tier up, tail item first. The non-tier sections then
clear in their existing order, with `suggested_verification` and discretionary
`uncertainties` trimming from their ends at the last position (a leading
`location_gap` warning is never trimmed). Remaining tier items drop one tail
item at a time in reverse priority, and the anchor source is bounded last;
`surrounding_source` drops at its reverse-priority position like every other
tier. When a cut changes which items or paths survive, constraints, warnings
and verification suggestions are recomputed for the surviving scope without
restoring entries already removed, and public-surface references and the
recovery reason are restamped before each fit check. At the irreducible
floor — mandatory framing, the recovery reason, an unresolved explanation
and required gap evidence — `estimated_tokens` reports the actual measure.

## Versions

| Component | 4.4.1 | 5.0.0 |
| --- | --- | --- |
| Tool | 4.4.1 | 5.0.0 |
| Database schema | v59 | v59 |
| Extractor | 1.16.0 | 1.16.0 |
| CLI/MCP contract | v11 | v11 |
| Output schema | v9 | v9 |
