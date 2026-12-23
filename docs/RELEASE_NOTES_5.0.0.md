# Lurp 5.0.0

5.0.0 corrects capsule assembly, MCP, cleanup and storage behavior, and
extraction. The database schema moves from v59 to v62, the CLI/MCP contract
moves from 11 to 12, and the output schema moves from 9 to 10.

The changes are listed against 4.4.0, the last published release. 4.4.1 was
committed but never tagged or published, so this release also lists its
changes.

CLI and MCP symbol lookups now expose `metadata.constant_value` for known
field and enum constants. A known null appears as JSON null. Older snapshots
keep their original metadata. Diffs report `metadata_changed` for a changed
constant only when both snapshots contain the value.

Source views now separate constructor and accessor bodies, property and event
accessor lists, and field and enum initializers from their signatures. Diffs
attribute edits to the member even when header spacing also changes. Existing
snapshots keep their ranges. The differ can recover older bodies from stored text.
MCP `lurp_get_symbol` now accepts the CLI's `signature`, `body`, `declaration`
and `surrounding` views. The `metadata` and `containing-type` views remain
CLI-only; every reply carries the `metadata` object.

Capsules list the nested siblings of a nested type in
`surrounding_source` (querying the enclosing type with outgoing `Contains` and
`signature` evidence), recover inherited dispatch candidates in
`direct_callees`, warn about project-wide binding losses, and list rows in
the deterministic `GraphQueryEngine` order, which no longer follows stored
edge order. Every row carries the stored provenance of its edge. Capsule content is bounded in UTF-8
bytes of the compact serialized capsule, mapped sections fill in intent order
and cut sections carry `continue_with` `lurp_query` requests, source cuts keep
text intact, and budget enforcement stops at the first cut that fits.
Verification suggestions group by test project, capsule warnings are bounded
inside the byte budget, a public surface cut by the budget is recorded as
`budget_exhausted`, not as empty, and the CLI summary prints
`uncertainties: <shown>/<total>`. Upstream impact from a type now starts from
its members, and caller paths continue through framework handler and route
edges instead of stopping at them; `direct_callers` reads only the anchor's
incoming edges. Accessor inheritance now follows each role's own
access, so a virtual property write no longer reaches its getter through the
dispatch marker, and reflection naming a property now reaches its setter too.
Dispatch hops now require the marker and receiver evidence of the access that
led to them, so a base call no longer reaches a sibling override. Generated
evidence now stays out of capsule traversal when it is excluded: a generated
caller can no longer appear in a path to a handwritten caller, and a relation
with generated and handwritten sites shows its highest visible site instead
of the generated winner. Impact can now exclude generated evidence on
request (`--exclude-generated`, MCP `exclude_generated`); its inclusive
default is unchanged.

MCP and storage limit what a call returns and reuse work across calls:
combined search now says when it cut results, read tools accept a
`max_bytes` ceiling, index progress is bounded and polls by offset, MCP
sessions reuse two pooled read connections and one complete diff
computation per snapshot pair, and a rejected `lurp_refresh` acknowledgement
no longer moves the session pin. Pin commands validate their inputs before
they write, absent diagnostic filters read as absent, retired context tier
continuation flags are rejected, and empty, whitespace or slash-only `scope`
values are rejected in `lurp_query` and `lurp_context`. Incremental
invalidation now follows every evidence file of an incoming edge, not only its
projected source path, and the incremental precheck triggers a workspace load
for new `.razor`, `.cshtml` or `.resx` files, files that match an
`<AdditionalFiles>` pattern, and recorded extra-input extensions. The cheap read
check behind `--require-fresh` also reports the last two kinds as stale.

Extraction records a complete `nameof` overload group instead of keeping
only the first candidate. It also keeps receiver bounds beside special
generic constraints, follows method groups and shared helper projects for
test evidence, discovers MVC controllers without a `ControllerBase` base
class, names the owner property of a target-typed `PropertyChangedEventArgs`
construction, scopes EF Core string `Include` to the bound entity, and
records one proved dispatch edge for an explicit default interface
override. Indirect interface mappings now sit on the mapping type in the
current compilation, and type arguments are ordered tuples stored per site
with receiver constraints. Dispatchable accesses on constructed invariant
interfaces now store their ordered type-argument tuples per site, and dispatch
eligibility compares them with the adjacent mapping tuple. Typed catch clauses now emit `Catches` edges with
their filter ranges, and external exception targets of `Throws` and `Catches`
keep their boundary graph nodes. The extractor advances to 1.17.0, so the
next index run re-extracts once and the corrected rows appear on the new
snapshot.

## Upgrade

Back up `index.db` and make sure there is free disk space for the rebuilt
indexes and write-ahead log before upgrading. Install 5.0.0. Opening a schema
59 database through `--mode=index`, `--mode=pin-snapshot` or MCP
`lurp_index` runs migrations 060, 061 and 062, a schema 60 database runs
migrations 061 and 062, and a schema 61 database runs migration 062; the whole pending list runs in one SQLite transaction with one
final foreign-key check. All retained rows and historical
`database_schema_version` values are preserved. A lock, interruption or disk
error rolls every pending migration back, and the whole upgrade can be
retried. Read commands never migrate, and older Lurp builds refuse a schema 62
database, so update every reader before running a writable upgrade.

The extractor version moves from 1.16.0 to 1.17.0, which changes the snapshot
identity: the next index run of an existing workspace rebuilds one new
snapshot. The rebuild also runs once for any snapshot whose stored
`database_schema_version` is below the minimum fact generation 62, independent
of the live schema and future migrations, because missing exception facts stay
unknown. This rebuild is separate from the schema upgrade and triggers no
re-extraction by itself. An existing snapshot stays readable in the upgraded
database, and a persistent pin stays on it until you advance or clear the pin;
the pin does not block the new snapshot, because its ID differs from the
pinned one. A pin blocks only an in-place rebuild, when the run computes the
ID of the pinned snapshot itself. Corrected rows appear only on the rebuilt
snapshot, so clear or advance the pin to read them. No manual migration or deletion of an index is
needed.

## Changes

### The JSON field `git_root` is named `solution_root` (CLI/MCP contract version 12)

The JSON field `git_root` is renamed `solution_root` in `status --json`, in the
`workspace_id` object of the manifest (`index export` and `status --json`), and
in MCP `lurp_status` (`detail.solution_root` and
`detail.manifest.workspace_id.solution_root`). The value does not change. It is
the folder that holds the solution file, as it did before; it is not the Git
top-level folder. Clients that read `git_root` must read `solution_root`. The
database column keeps the name `git_root`.

The `--freshness` flag description now says "solution folder" where it said
"git root", because the new-file scan runs under the solution folder.

### `query`, `impact` and `context` skip synthesized record members

`--mode=query`, `--mode=impact`, `--mode=context` and their MCP tools no longer
list the members that the compiler writes for a record: `Equals`, `GetHashCode`,
`ToString`, `PrintMembers`, `op_Equality`, `op_Inequality`, `<Clone>$` (stored
as `{Clone}$`) and `EqualityContract`. Each record type added four or five such
rows, for example `Equals(CreateTodoItemCommand)` and `<Clone>$` as signature
references to the record, and a `with` expression as a call to `<Clone>$`.
They are reachable through the containing type. The rule applies to every
relation except `Declares` and `Contains`, so the type still declares them. The
rule does not hide other compiler-made symbols, such as the accessors of a
positional record property or `Deconstruct`. A member that you name as the
anchor is still analyzed, so `--symbol=<op_Equality of a record>` lists its
callers. The stored facts do not change.

### The gap capsule reports no topology (CLI/MCP contract version 12)

`lurp_context` and `--mode=context` now serialize `topology` as `null` when no
symbol resolves at the requested file and line. No topology walk runs for a gap
capsule, so the previous zero-count object implied that no paths existed. The
field stays present; treat `null` as "not computed". A normal capsule still
carries the `topology` object, and a topology dropped by the budget serializes
as `null` and is declared in `omitted_tiers`.

### Capsule uncertainties are grouped by kind (CLI/MCP contract version 12)

Capsule `uncertainties` was a flat list ordered by collector, and a budget
cut took a prefix of it, so whole trailing kinds — every binding loss or
generated exclusion, for example — vanished and only one total,
`uncertainties_omitted`, recorded the loss.

`uncertainties` is now a list of kind groups `{kind, count, items}` in the
collector order, keyed by the existing relationship kind. Every group with at
least one uncertainty is present with its full `count`; a cut drops items from
the end of the largest group first, ties in group order, and never drops a
group header or its count. `uncertainties_omitted` is removed. To migrate,
read each group's `kind`, `count` and `items` instead of treating the array as
a flat list, and use the group counts instead of `uncertainties_omitted`.

### lurp_find_symbol and find-symbol are removed (CLI/MCP contract version 12)

`lurp_find_symbol` is removed. Call `lurp_get_symbol` with `view="summary"`;
its payload adds `source` and `annotations` to the fields the removed tool
returned. On MCP a retired tool or parameter returns a tool error with
`isError: true` whose text names the replacement. CLI `--mode=find-symbol` is
removed. Run `--mode=get-symbol --view=metadata`, which produces the same
metadata JSON. The removed `find-symbol --output=jsonl` form and the text
summary have no replacement: a single-record lookup gains nothing from them.

### `lurp_get_symbol` drops `view="all"` (CLI/MCP contract version 12)

`lurp_get_symbol` no longer accepts `view="all"`; it runs the same code as
`view="source"`. A call with `view="all"` now returns an error naming
`view="source"`. Send `view="source"`, with or without `context_lines`, for the
same payload. The CLI already had no `all` view, and the other MCP views and
CLI `get-symbol` views are unchanged.

### One page envelope on every paged response (CLI/MCP contract version 12)

Every paged response now carries one nested `page` object with `returned`
(units on this page), `total` (or `null` when not computed exactly), `remaining`
(or `null` when `total` is `null`), `next_cursor` and `page_end` (`limit`,
`size`, `source_cap` or `truncated`, or `null` on the last page). The get_source outline
carries that object as `outline_page`. The CLI JSON and JSONL payloads and the MCP responses use the
same shape.

To migrate, read `page.next_cursor` and `page.total`; the old fields are gone:
grep `match_count`/`next_cursor`/JSONL meta `result_count`, diagnostics `diagnostic_count`/`next_cursor`,
get-annotations `annotation_count`/`next_cursor`, outline
`declaration_count`/`next_cursor`, diff `change_count`/`next_cursor`,
dead-candidates `candidate_count`/`next_cursor`/`page_end`, search
`next_cursor`/`truncated`/JSONL meta `result_count`, impact
`offset`/`symbol_count_total`/`truncated`, query top-level
`next_cursor`/`page_end`, get-source outline
`outline_next_cursor`/`outline_declaration_count`, and context tier
`total_items`/`offset`/`next_cursor`/`page_end`. Dead-candidate `page.total` is
the sum of `dead_count`, `uncertain_count` and `unresolved_count`; search and
query in a capped scan leave `total` and `remaining` null. A search
`type=source` or `type=all` overflow reports `page.page_end = limit` with a
null `next_cursor`. Cursors from an earlier build are rejected; see "Cursors are
short".

### Cursors are short

A `page.next_cursor` used to carry the whole request (anchor ID, relation list
and filters), and a `query` cursor also carried three full symbol IDs. Every
cursor now carries a 22-character hash of the request instead. A `query` cursor,
also inside a capsule's `continue_with`, holds a position and an 11-character
hash of the row or group at that position. It has at most
`ceil(4/3 x (snapshot ID length + 96))` characters, whatever the anchor.

Paging returns the same rows in the same order, and a cursor is still rejected
for another snapshot or other filters. A `query` cursor is also rejected when
the row at its position is not the one that it was issued for. Cursors are
opaque, so the contract version does not move. A cursor from an earlier build is
rejected: request a fresh first page.

### Impact groups only with `include_groups` (CLI/MCP contract version 12)

`lurp_impact` and `--mode=impact` now omit first-hop groups by default.
`groups`, `group_count_total` and `groups_truncated` are `null` unless you pass
`include_groups=true` (MCP) or `--include-groups` (CLI); with it the response
matches the previous group table and totals. To migrate, pass
`include_groups=true` or `--include-groups`, or use `lurp_query` with
`group_by` for grouped counts. Reached symbols, hops, witness paths and
semantic causes are unchanged, and the CLI summary prints group lines only when
groups are requested.

### Upstream impact of a member lists its implementers

Upstream impact follows incoming edges, so for an interface member or a virtual
member it listed the callers but not the implementations and overrides, which
a signature change also breaks.

`lurp_impact` and `--mode=impact` with `direction=upstream` now add
`implementers` and `implementers_total` to the first page when the anchor is an
interface, virtual, abstract or override member. The list has every
implementation and override, including overrides of a virtual implementation.
An accessor lists the implementers of its property or event. Each entry has
`symbol_id`, `provenance`, `document` and `line`. The CLI summary prints
`implementers: <n>`. On a page that is too large, `symbols` shrinks to one
before `implementers` is cut; `implementers_total` keeps the full count. Other
anchors, later pages and downstream replies do not have the two fields. The
reached symbols and hops are unchanged. The change is additive: it does not
move the CLI/MCP contract, and no index run is needed.

### `lurp_get_symbol` batches symbols and returns items and a page (CLI/MCP contract version 12)

`lurp_get_symbol` now takes exactly one of `symbol` or `symbols` (1 to 50
entries) and returns `snapshot_id`, `freshness` and `pinned` once at the top
level, plus `items` and `page`. Each item carries the symbol fields
(`symbol_id` through `annotations`) and the `requested` strings that resolved
to it. A `symbols` entry that is unknown or ambiguous becomes an item with
`requested` and `error` and no payload, so one bad entry does not fail the
batch; the single `symbol` form still returns the call error. Entries are
deduplicated by resolved symbol ID in first-request order. Items fill to
`max_bytes`; an oversized item's source is cut at a line boundary with
`source_truncated = true` and `continue_with` naming `lurp_get_source`, the
document and the next line. `page.next_cursor` resumes the remaining items
and is bound to the snapshot, the ordered request list, the view and
`context_lines`. To migrate single-symbol callers, read `items[0]` and the
top-level `snapshot_id`, `freshness` and `pinned`.

### `content_budget` is bytes and the capsule estimates are removed (CLI/MCP contract version 12)

`content_budget` (CLI `--content-budget=`) is now a UTF-8 byte budget on the
compact serialized capsule, measured with `PageByteCap.Utf8Bytes` once per
decision by both budget passes. The defaults are 24000 bytes for a member
anchor and 40000 bytes for a type anchor; the value may not exceed 400000. Over
MCP it also may not exceed `max_bytes`, which defaults to 40000: a call with a
`content_budget` above 40000 must now pass a `max_bytes` at least as large,
where 4.4.0 and 4.4.1 accepted up to 200000 without `max_bytes`. A budget
smaller than the mandatory metadata is a size error naming the measured bytes
and the budget. The capsule `budget`
field reports the byte budget. The estimate fields `estimated_tokens`,
`estimated_artifact_tokens` and `token_estimate` are removed, along with the
character-based estimator (`CharsPerToken`, `EstimateTokens`,
`SourceLessItemChars`, `ItemChars`) and `McpLimits.MaxContentBudget`. The item
truncation marker now says `byte budget`. To migrate an old `content_budget`,
multiply it by three. The divisor 3 came from measurements on eNoteV2 capsules
(whole file, characters per token): OpenAI `o200k_base` 3.82–4.02, OpenAI
`cl100k_base` 3.86–4.08, DeepSeek V4.1-Flash and V3 3.17–3.51; Claude was not
measured, and 3 sat below every measured value so the old hint erred large for
sizing a context window. Capsule section content and order are unchanged when
the budget fits everything. The `--content-budget` and `content_budget`
descriptions and the `mcp-limits` row now state the byte unit, defaults and
maximum. The CLI and MCP fit the capsule to the same `content_budget`, so the
same request gives the same capsule on both surfaces while the MCP reply fits
`max_bytes`. When the reply with its envelope is over `max_bytes`, MCP
assembles the capsule once more at `max_bytes` minus the envelope bytes, for an
explicit `content_budget` too, and `capsule.budget` reports that budget. A
large type anchor at the defaults (`content_budget` and `max_bytes` both 40000)
therefore assembles twice over MCP. To avoid the second assembly, pass a larger
`max_bytes` or a smaller `content_budget`.

### Default byte caps and a `context_lines` cap (CLI/MCP contract version 12)

Every MCP read tool except `lurp_status` now has a default `max_bytes` of
40000 for the compact JSON payload; an explicit value may range from 1 to
400000. Paged tools fill pages to that budget, `lurp_get_source` and
`lurp_get_symbol` cut source at the last whole line within the budget, and
`lurp_navigate`, `lurp_timings` and `lurp_refresh` use it as a ceiling. When the
source and the outline of `lurp_get_source` with `outline=true` do not fit
together, the source keeps up to half of the budget and the outline gets the
rest. An outline that is cut sets `outline_page.page_end` to `size`; pass `outline_page.next_cursor` to `lurp_outline` to continue it. A
reply that cannot fit its mandatory metadata returns the existing size error
naming the actual and allowed bytes. Previously an omitted or null `max_bytes`
meant no ceiling. To migrate, pass a larger `max_bytes` for larger replies and
continue cut source with `lurp_get_source` `start_line`; CLI output has no byte
cap. `context_lines` (MCP) and `--context-lines=` (CLI) are now at most 475;
larger values are rejected with the cap in the message. A resumed
`lurp_query` evidence row whose next source line is larger than the budget
drops that row's evidence rather than returning an oversized payload, in both
ungrouped and grouped pages; if the dropped page still exceeds the budget, it
is returned so the size error reports the mandatory metadata bytes. A first row
that is not resumed keeps its evidence: when its smallest form is over the
budget, `lurp_query` returns the size error with the bytes that the page needs.
Replies under 40000 bytes stay byte-identical.

`lurp_get_source` `truncated` now means only that the reply was cut at
`max_bytes`. Before, a line window reported `truncated: true` even when it fit
the budget. A window that fits now reports `false`; to tell that it is partial,
compare `start_line`, `end_line` and `total_lines`.

### Context tier continuation is removed (CLI/MCP contract version 12)

The offset-based tier continuation on `lurp_context` and `--mode=context`
(`tier`, `tier_limit`, `cursor` on MCP; `--tier=`, `--tier-limit=`,
`--cursor=` on the CLI) is removed. An old call returns an error naming
`continue_with` and `lurp_query`; on MCP a retired parameter returns a tool
error with `isError: true`. Each mapped section now carries
`continue_with`, a ready `lurp_query` request; send that
request to fetch the remaining rows. Context `--output=jsonl` is removed with
the tier page, and the `tier_page` response field and `context` JSONL record
type are gone.

### `second_degree_context` is removed (CLI/MCP contract version 12)

Capsules no longer carry `second_degree_context`. Its symbols are the
incoming paths already listed in `topology` and `incoming_paths` to
`--max-hops`. To get deeper callers, read `topology` and `lurp_query` with
`direction=incoming`.

### `lurp_context` returns engine sections with `continue_with` (CLI/MCP contract version 12)

The mapped sections `contracts`, `direct_callees`, `direct_callers`,
`registered_implementations` and `surrounding_source` are now objects with
`total`, `exact`, `returned`, `remaining`, `rows`, `sources` and
`continue_with`, filled from `GraphQueryEngine` requests and `QueryPaging`
size fill. Rows carry `lurp_query` row fields with evidence; `sources` holds
the referenced spans. `continue_with` is an array of `{tool, arguments}`
entries; the arguments carry a `cursor` when the section shows at least one row
of that request, and no `cursor` when it shows none. Rows fill to
`content_budget` within `max_bytes` in intent order. The capsule-only parts
(`topology`, `uncertainties`, `suggested_verification`, `relevant_tests`,
paths and the rest) stay as before. Each section uses its `lurp_query`
dispatch contract: `contracts` incoming `MayDispatchTo` uses dispatch
`polymorphic`, `direct_callers` uses dispatch `direct,polymorphic` with
`Handles` and `RoutesTo` as bridges only, and `direct_callees` uses dispatch
`direct,polymorphic`. `registered_implementations` lists the implementations,
handlers and registrations in both directions (outgoing `Registers`, `Handles`
and `MayDispatchTo`, incoming `Registers` and `Handles`), and for a member
anchor also the `Registers` relations of its declaring type. Incoming
`MayDispatchTo` rows are in `contracts` only. `scope` filters mapped rows and `lurp_query` rows by
document-path prefix, is bound into the query cursor fingerprint, and is
carried in `continue_with`; query cursors issued before this change are
rejected, so request a fresh page. To migrate, read `section.rows` instead of
a flat item array and follow `continue_with` for omitted rows.

`direct_callers` rows carry `site_line` evidence: the source lines of each listed
site, not the caller's body. 4.4.1 showed each caller's source, cut at 800
characters when the capsule was over its budget. To read the bodies, send the
section's request to `lurp_query` with `evidence=member_body` and no `cursor`,
or name the caller in `lurp_get_symbol`. `direct_callees` leaves out the
`StaticallyCalls` dispatch marker, which sits next to the `Calls`, `Reads` or
`Writes` edge of the same access and would list it twice.

At the same size, a capsule still shows fewer callers and callees than 4.4.1.
4.4.1 cut its lowest-priority sections first, which could leave no tests and no
surrounding source. This release shares the budget between all sections and
`relevant_tests`, and each row carries more fields: its sites, its evidence
references and the symbol ID at the other end of the relationship. On eNoteV2 at
`0c47454`, the 4.4.1 capsule of
`RecommendationService.GetRecommendedInstrumentsAsync` is about 45,000 bytes with
6 callers, 19 callees, no tests and no surrounding source. At the same budget,
this release shows 3 of 39 callers, 4 of 48 callees, both registrations, 3
members of the containing type and 3 tests. The counts in each section and its `continue_with`
request cover the rest. To see more rows in one reply, raise `content_budget`
and `max_bytes`, or send `lurp_query` with `evidence=none`.

### Query and capsule rows omit the repeated relationship ID (CLI/MCP contract version 12)

A row of `query`, `lurp_query` or a capsule section used to carry both
`relationship_source_id` and `relationship_target_id`, and on a direct row one of
them repeated `symbol.symbol_id`. The one that equals `symbol.symbol_id` is now
omitted. A row through a bridge keeps both when neither is its symbol. Row order,
counts and paging are unchanged. To migrate, read a missing
`relationship_source_id` or `relationship_target_id` as `symbol.symbol_id`.

### Symbol search results carry the first declaration

A symbol result of `search` and `lurp_search` has the new fields `document_path`
and `start_line`: the first declaration of the symbol by document path, then
start position. A non-generated declaration comes before any generated one.
Both are null when the symbol has no declaration in the
snapshot. This is an additive field, so the contract version does not move. The
summary output appends `document_path:start_line` to each symbol line.

### `dead-candidates` filters by status

`--mode=dead-candidates` has the new optional flag `--status=`, and
`lurp_dead_candidates` has the new optional parameter `status`. The values are
`proved_dead`, `uncertain_dead`, `unresolved` and `uncertain`, matched without
regard to case. An unknown value is an error. Without it, behavior is unchanged.
With it, `dead_count`, `uncertain_count`, `unresolved_count` and `page.total`
count only that status, and `filters.status` echoes it. This is additive, so the
contract version does not move.

### Members that the runtime calls are `uncertain_dead`

`dead-candidates` and `lurp_dead_candidates` reported seven kinds of members as
`proved_dead`, although the runtime or a framework calls them. They are now
`uncertain_dead`, each with its own text:

- A finalizer, with the new reason `runtime_finalizer`.
- The deserialization constructor (`SerializationInfo`, `StreamingContext`) of an
  `ISerializable` type, with the reason `serialization_convention`.
- The parameterless constructor of a type that an attribute argument names with
  `typeof`, with the reason `framework_convention`. A `typeof` anywhere else does
  not count.
- The constructor that a deserialization call in the solution uses to create a
  type, such as `JsonSerializer.Deserialize<T>`, with the reason
  `serialization_convention`. This covers constructors with parameters, positional
  records, custom collections and the types of bound members and parameters. The
  choice follows the serializer: System.Text.Json and Newtonsoft.Json differ.
- The public parameterless constructor of `T` when `new Lazy<T>()` creates it,
  with the reason `framework_convention`. A `Lazy<T>` that gets a value or a
  value factory does not count.
- The getter of a type that an ASP.NET Core response writes as JSON, with the
  reason `serialization_convention`. This covers the return type of a routed
  Minimal API handler or controller action, and the value of a result such as
  `Results.Ok(x)`, `TypedResults.Created(uri, x)`, `Ok(x)` in a controller or
  `new ObjectResult(x)`. When the return type is `object`, also inside `Task<T>`,
  `ValueTask<T>` or `ActionResult<T>`, the types of the expressions that the
  handler or action returns count instead. For `Task.FromResult<object>(x)`,
  `ValueTask.FromResult<object>(x)`, `new ValueTask<object>(x)` and
  `new ActionResult<object>(x)`, this is the type of `x`. For a variable of type
  `object`, these are the types of the values written to it, and for a solution
  method that returns `object`, the types of the expressions that it returns. A
  `RequestDelegate` handler does not count, because ASP.NET Core discards its
  return value.
- The setter and the constructor of a type that an ASP.NET Core request fills,
  with the reason `serialization_convention`. This covers the body, form and
  `[AsParameters]` parameters of a routed Minimal API handler, and the parameters
  of a routed controller action. Injected services, and types that
  ASP.NET Core creates with their own `TryParse` or `BindAsync`, do not count.

More uses inside attributes now count as uses, so their targets are no longer
`proved_dead`:

- An `[assembly: ...]` or `[module: ...]` attribute uses its attribute type, its
  constructor and the types in its arguments. The source of these relationships
  is the new node `assembly://<assembly identity>`. The context capsule shows it
  as a caller with kind `Assembly`.
- A named argument, such as `[Use(Named = 1)]`, writes the property or field.
- A type argument of a generic attribute, such as `[Use<Config>]`, is a reference
  to that type.

ASP.NET Core creates some handler parameters with a static `TryParse` or
`BindAsync` method of the parameter type. A routed Minimal API handler or
controller action now has a `framework_derived` `Calls` edge to the method that
the framework chooses, so it is no longer `proved_dead`. An overload that the
framework does not choose stays a candidate.

Indexing no longer hangs on a serializer call for a type that is a collection of
itself, such as `JsonConvert.DeserializeObject<JToken>`.

The SDK writes assembly attributes into every project, so the `filtered_external`
count of a project grows, by 9 for a plain .NET 10 library.

An unused type does not take these verdicts from its members and stays
`proved_dead`. Symbol metadata has two new keys, `is_destructor` and
`implements_iserializable`. This is additive, so the contract version does not
move.

A file linked into several projects now shares every convention verdict between
its copies, as it already shared incoming edges. A member that a serializer, an
attribute `typeof` or another convention reaches in one project is no longer
`proved_dead` in the other. The copies also share five other verdicts:

- `binding_incompleteness`, when the index could not fully read one of the
  projects.
- `entry_point_convention`, when the file holds the entry point of one of the
  projects.
- `external_interface_implementation`, when the member implements or overrides a
  member declared outside the snapshot in one of the projects.
- `public_surface`, when the symbol is part of the public surface of one of the
  projects. Without `include_public`, every copy is left out.
- `binding_incompleteness`, when an unmodeled dependency injection scan names the
  assembly of one of the projects. The description names the scanned assembly.

### A capped scan keeps the rows it read and is never reported as `empty`

A `query` or `lurp_query` scan used to skip a whole level when that level had
more than 20,000 edges. A member with 22,000 callers returned no rows, while
one with 12,000 callers returned 9,999. A capsule then recorded
`direct_callers` as `empty`, which means proved absence, next to a topology
that counted 22,000 incoming symbols.

The scan now reads that level up to the edge cap in a fixed order and keeps the
rows. After `edge_cap`, `examined_edges` includes the edges read from that
level, and `pending_edges` counts the edges of that level that were not read.
Counts stay lower bounds with `exact` `false`.

A capsule section whose scan stopped early is never `empty`. It is
`budget_exhausted` when rows were cut, and otherwise it has the new
`omitted_tiers` reason `scan_capped`. `affected_public_surfaces` follows the
sections that feed it. The `continue_with` list of such a section also holds a
`lurp_impact` request, which has no scan cap, and
`inclusion_reasons["omitted_tiers_scan_capped"]` explains it.

### `query` reports the generated relationships it leaves out

`query` and `lurp_query` leave out generated code by default, and Razor files
compile to generated C#. A member called only from Razor files returned zero
callers with `exact` `true` and an empty `unmodeled` list, so it looked unused.

`unmodeled` now has an entry with `source` `generated_excluded`, the number of
`sites` left out and the reason `include_generated_false`. `scope` is `seed` for
the anchor and its members and `dispatch` for symbols that the scan reached from
there, such as the interface member that an implementation serves. Use
`include_generated` or `--include-generated` to list these relationships. The
default and the counts do not change.

### New read tool `lurp_query`

`--mode=query` now has an MCP tool, `lurp_query`, in the read tool set. It
answers the same anchor-only, selection, grouped and evidence pages as the CLI.
Its description states the mode split (omit `direction` for the anchor-only
answer; any selection flag requires it), the four dispatch routes (`direct`,
`via_contract`, `via_override`, `via_framework`), the per-direction caps
(20,000 examined edges and 10,000 nodes), the 40,000-byte page and the source
cap, and that `max_bytes` counts the compact payload once. The default for
`relations` leaves out the `StaticallyCalls` dispatch marker, so the default lists the impact
traversal kinds except `Declares`, `Contains`, `TestedBy` and `StaticallyCalls`;
name `StaticallyCalls` in `relations` to list it. The CLI `--mode=query` has
the same default. New parameter
descriptions state the direction rule, relation and dispatch defaults, project,
test and name filters, group keys, evidence levels, paging, generated handling
and the `max_bytes` ceiling. The tool is additive: this change does not move
the CLI/MCP contract or the output schema, and no index run is needed.

### Upstream impact from a type starts from its members, and caller sections continue through framework entry points

Impact and the capsule caller sections now share one traversal. An upstream search
from a type anchor starts from the type's members as well as the type, so the
members' callers are reached at depth one; with `Declares` selected, the type's
incoming `Declares` edge still counts as an ordinary hop to its container. A
property or event anchor likewise starts from its accessors in both directions.
In the caller sections, `Handles` and `RoutesTo` edges now cost one hop and
traversal continues past them: the action that constructs a handled request and
the route that reaches it appear at their own depths, and a route through a
dispatch hop keeps its indirect evidence through those later hops. A dispatch
source itself stays out of the caller lists but still counts as coverage for
`relevant_tests`. `direct_callers` reads only the anchor's incoming edges via
the shared walk. Accessor inheritance follows one
role table in impact, the caller sections and dead-candidate liveness. A getter
or raise accessor takes only `Reads` from its property or event, a setter,
init, add or remove accessor takes only `Writes`, and every accessor also
takes reflection edges that name its member; a dispatch marker takes nothing.
A virtual property write therefore no longer leaks to the getter, and a
getter whose only incoming evidence is that write is now reported
`proved_dead` instead of being suppressed as live. Conversely, a weak
reflection name that covers a property now leaves its setter
`uncertain_dead` instead of `proved_dead`. Event subscription stores both
add and remove as `Writes`, so both accessors still take `Writes`
conservatively. A dispatch hop now checks the access that led to it, in impact
in both directions, in the caller sections, at the impact frontier and in
`direct_callees`. A call needs its dispatch marker for the same source and
static member plus usable receiver constraints that accept the implementation;
a property or event access needs its marker and the matching accessor role,
with persisted bounds applied when they exist and global evidence when they do
not. A base call, an unmarked call or a call without usable receiver bounds
still reaches the static member but no longer reaches a sibling override through
it, and an unmarked constrained call no longer gains a dispatch candidate in
`direct_callees`. A lone marker reaches only its own target. Method-group
references still travel as references in impact and the caller sections, but they
still add no dispatch candidate in `direct_callees`. With generated evidence
excluded, the capsule paths and caller sections filter it before they walk:
generated-only seeds, accessor bridges, dispatch markers and receiver
witnesses do not count, and a generated caller no longer bridges a path to a
handwritten caller or its tests. A relation whose winning site is generated
now contributes its highest visible site and grade, so a mixed edge keeps the
call at the visible grade; a relation with only generated sites disappears.
Impact keeps its inclusive default and gains an opt-in exclusion:
`--exclude-generated` on the CLI and `exclude_generated=true` over MCP filter
generated evidence the same way in both directions, and a generated-only
anchor then does not resolve. Omitting the flag, or passing `null` or `false`
over MCP, keeps the old inclusive result and cursor sequence; an excluded
cursor carries the setting in its fingerprint and is rejected under the other
setting. Type arguments and receiver bounds are stored per site, so excluding
generated evidence uses only visible sites and a hidden generated site cannot
narrow a dispatch route. Start paging fresh after
upgrading: corrected membership can move symbols across pages, so an older
cursor offset can refer to different members.

### Property and event dispatch keeps the read and write paths apart

A property or event read through an interface or a virtual member now gives one
`MayDispatchTo` row per implementation, at the property or event, and no rows
for its accessors.

An implementing accessor stays live through the `MayDispatchTo` of its property
only when the source member has an accessor of the same kind. An interface
`init` is therefore implemented only by `init`; C# rejects `set` there (CS8854).

Upstream impact, `query` and the capsule caller sections of an accessor reach
callers through the base or interface property. A getter never reaches a
writer, and a setter never reaches a reader. A write through a property that
overrides only the getter reaches the setter that it inherits. Downstream
impact also keeps the two paths apart through each property that it crosses, so
a property without a setter never leads to a setter body.

Every hop of a witness path is now a stored edge. The base property replaces
the base accessor nodes that impact made up before, so `shortest_path_count` of
the base property can rise when the anchor is a property.

### Constructed interface accesses narrow dispatch by their type arguments

A call, read or write through `IFoo<int>` and another through `IFoo<string>`
share one erased interface member ID. Receiver constraints alone could not
tell the two constructed interfaces apart, so a call on `IFoo<int>` could list
an implementation of `IFoo<string>`, and `direct_callees` could admit both.

Dispatchable accesses on a closed invariant interface now store the bound
interface's ordered concrete type arguments at their site, using the same
ordered tuple format as `MayDispatchTo`. Open generic, covariant or
contravariant, static, base-call, method-group and unresolved accesses store no
tuple. The shared dispatch decision pairs each visible access site's receiver
constraints with that site's tuple and compares them with an adjacent mapping
on the same original interface member; comparable closed tuples require equal
arity and ordinal equality, so `IFoo<int>` reaches only its `int` mapping and
not its `string` mapping. A different site cannot supply the receiver for one
check and the tuple for another. Missing, legacy edge-only, malformed, open,
nullable, tuple-named or otherwise inconclusive tuple values keep the
receiver-only decision, and a tuple from an unrelated interface in a chain is
never compared. Direct callees, caller projection, impact in both directions,
depth frontiers and continuations use the same decision. Sites loaded for a
request are batched and cached; old snapshots keep their stored facts.

### Identical input now produces identical stored diagnostic rows

Lurp runs analyzers sequentially and stores compiler and analyzer diagnostics
in a fixed order. Analyzers may take longer on large solutions. Use
`--skip-analyzers` to skip analyzers and keep compiler diagnostics.

### A full index takes longer than in 4.4.0 because analyzers run sequentially

On eNoteV2 at `4ba9901`, a full index takes a median of 18.5 s, against 15.6 s
in 4.4.0. The `extraction_loop` step takes 13,073 ms against 10,302 ms, and
`orphan_edge_cleanup` takes 372 ms against 174 ms. The analyzers take 6,258 ms
of the loop, against 2,994 ms when they ran concurrently in 4.4.0. The rest of
the loop is not slower than in 4.4.0. The peak working set is 529 MB against
501 MB. Each value is the median of three alternating runs per version on one
machine.

The reflection extractor now takes its candidates from the shared operation walk
and from attribute lists, and no longer scans each syntax tree a second time. A
`nameof` in a member body is bound once. The extracted facts do not change. The
loop took 13,077 ms before this change, so the gain on eNoteV2 is not measurable.

### `surrounding_source` shows the nested siblings of a nested type

For a nested type anchor, Lurp listed the members that its containing type
declares. It did not list the other nested types that the containing type
contains.

A nested type anchor queries its enclosing type with outgoing `Contains` and
`signature` evidence, so it lists its sibling nested types without listing the
enclosing type's members. A member anchor queries its containing type with
outgoing `Declares`. A top-level type anchor queries itself with outgoing
`Declares`.

### `direct_callees` recovers inherited implementations

A type can inherit an interface implementation from a base type that does not
itself declare the interface. A call through the interface recorded that
possible mapping, but capsule assembly checked only the declaring base type
against the call site's receiver constraints. The base type does not satisfy
them, so the candidate was missing from `direct_callees`.

Capsule assembly now follows inheritance from the declaring type when a
possible mapping fails the receiver check. One subtype must satisfy every
constraint of one alternative on its own; sibling subtypes are never
combined. Each row carries the stored provenance of its edge, and capsule
assembly adds no provenance grade of its own. `receiver_filtered_dispatch_candidate`
and `global_implementation_relation` are not provenance values, so impact
filters refuse them as `--provenance` (CLI) or `provenance` (MCP) values.

### A test project keeps its `TestedBy` edges in a multi-target diamond

A test project could reach one library through two target frameworks: one
directly, and one through a helper project. Both compilations have the same
assembly identity. The test adapter failed for the whole project, recorded
`extractor_failure` on each of its documents and lost every `TestedBy` edge.

The adapter now keeps one reader per compilation. For a symbol with no
declaring syntax, the first compilation with its identity in breadth-first
reference order wins, so a direct reference beats one reached through a helper.

### One boundary node per external type

A type outside the solution was keyed by its assembly identity. A project
built for three target frameworks saw `System.Exception` as three nodes, and
one `catch` clause gave three `Catches` relations.

Such a type is now one node, `<docCommentId>|external`, for example
`T:System.IDisposable|external`. Every relation to the type and every receiver
type constraint uses this one id. Each `Throws`, `Catches`, `Inherits` and
`Implements` site stores the assembly identity it saw. The node's identities
are the union over these sites, so an incremental index drops an identity when
the last site that used it goes. A type declared in the solution keeps its
declared id. A type reached through a DLL reference instead of a project
reference keeps its declared id only when the DLL has the same assembly
version as the solution project.

### External types are query anchors and search results

A type outside the solution, such as an exception type of a package, was
rejected as a symbol by every tool, so there was no way to ask who catches it.

`--mode=query` and `lurp_query` now accept such a type when a stored relation
targets it: by its `<docCommentId>|external` id, its doc-comment id, its
doc-comment id with a stored assembly identity, or its fully qualified name. The
anchor has the new field `external` (`true`, omitted for a declared symbol) and
kind `ExternalType`. The anchor-only view and `direction=incoming` work;
`outgoing` and `both` are errors. Every other tool that takes a symbol names
this query in its error.

Symbol search returns these types with the new kind `ExternalType`, after every
declared symbol, when the simple or fully qualified name equals the term.
`--kind=` and `kind` of `search` accept `ExternalType`; `dead-candidates` keeps
its five kinds. This is additive, so the contract version does not move.

### Extractor failures name the stage and the assembly

An `extractor_failure` row has a new `detail` field. It names each failed
stage and the assembly identity, for example
`Adapter:Test (Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null)`.
The entry in `binding_incompleteness_summary` lists them in `stages`. Both
fields are omitted when empty.

An extraction warning is now its own stderr line, `  [<project>] WARNING: ...`.
It no longer lands inside the project's progress line. The progress line,
`UNREADABLE:` and `FAILED:` lines carry the project prefix.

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

### Context rows follow the query engine order

Capsule tiers kept the order of the stored edges they read. Reversing the
insertion order of otherwise identical facts could change which item a
budget cut kept first, and which edge kind or provenance a deduplicated
item carried.

Rows of the mapped sections now come from `GraphQueryEngine` and take its
order: direction, route, relation, far symbol ID, source symbol ID and target
symbol ID, each compared ordinally. The order does not depend on stored edge
order or input order, so a budget cut or page boundary keeps the same rows
however the facts were inserted. Dispatch candidates no longer sort by call
site or by their dispatch source. No stored edge order changes.

### One byte budget, intact source cuts and a surface-neutral recovery reason

Both capsule budget passes measure the compact serialized capsule in UTF-8
bytes (`PageByteCap.Utf8Bytes`). Defaults are 24000 bytes for a member anchor
and 40000 bytes for a type anchor (at most 400000 and at most `max_bytes`).

Anchor and source cuts keep UTF-16 surrogate pairs whole or drop them instead
of splitting a pair. The truncation marker counts inside the source cut, so a
cut never lengthens a source.

`inclusion_reasons["omitted_tiers_budget_exhausted"]` no longer contains CLI
flags. It states that a cut mapped section can be fetched with its
`continue_with` `lurp_query` request, and names a larger content budget for
capsule-only sections. Trims made only to fit the capsule metadata write the
same larger-budget hint when absent. A `unresolved` or `unmodeled_construct`
record gets no fetch offer from this reason.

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

Both lists are assembled before the final byte budget pass and are counted in
the compact capsule size. `suggested_verification` keeps whole entries in
order at their serialized byte costs; `uncertainties` is grouped by kind with
every group header and full count kept while a cut drops items from the largest
group first. A cut list records one `budget_exhausted` entry, and the CLI
summary prints `uncertainties: <shown>/<total>`. A gap capsule still keeps its
`location_gap` warning item at any budget.

### A cut public surface is no longer reported as an empty one

`affected_public_surfaces` holds references into the anchor, `contracts`,
`direct_callers` and `registered_implementations`. Assembly read only the
references retained after section selection. A capsule whose budget admitted
neither of two public callers recorded the section as `empty`, and a capsule
that admitted one gave no record at all, so a missing caller could have been
public without the capsule saying so. References also kept naming a feeder
section after a budget cut removed it.

Every reference now points into a section the capsule retains. After a
removal, assembly rebuilds each reference from the surviving holders: another
retained section holding the same symbol supplies the reference, and the
reference drops when none does. When `contracts`, `direct_callers` or
`registered_implementations` loses items to the budget, the section records
`budget_exhausted` even when some references remain, and it records the same
when the budget drops the section itself. Bounding retained item source alone
does not change the record, because every retained ID is still present. With
no budget cut, an empty section is `unresolved` when friend or binding facts
are missing and `empty` otherwise.

### Enforcement stops at the first cut that fits

The five mapped sections and `relevant_tests` share the budget round-robin in
intent order, with `relevant_tests` right after `direct_callers`. In each round
every list takes its next row when that row fits; a list whose next row does
not fit is closed and the others go on, so no list stays at zero rows while a
row of it fits. The fill adds up the bytes of each row it considers and measures
the whole capsule once at the start and once at the end, so the cost does not
grow with the number of callers. If the warnings grow and the capsule is over
the budget, the last rows added are removed until it fits. A cut `relevant_tests` list
records `budget_exhausted`. Every cut mapped section records `budget_exhausted`
even when zero rows fit, and keeps its header, counts and `continue_with`
`lurp_query` request.

The anchor source stays whole while every list fits. When a row does not fit
and the source takes more than half the budget, the source is cut to at most
half and recorded as `summarized`, and the lists are filled again. When the cut
adds no more rows, the whole source and the first fill stay, as long as they
fit: a row too large for the capsule does not shorten the source. A large type
or method therefore keeps its anchor, its completeness and its sections.

On eNoteV2, the default capsule of `SaveChangesAsync` (754 callers) has a median
of 1,117 ms per CLI call, against 1,670 ms in 4.4.1 on the same machine. 4.4.1
counted its budget in estimated tokens, so its capsule was larger.

When the metadata does not fit with every list empty, the capsule bounds
incoming paths to three whole paths, outgoing paths to three whole paths and
`semantic_causes` to ten, then clears optional sections in this order:
`inclusion_reasons` (except `omitted_tiers_*`), `affected_public_surfaces`,
`likely_change_sites`, `completeness` detail then whole section, `constraints`,
`topology`, `semantic_causes`, `outgoing_paths`, `incoming_paths`,
`suggested_verification` from its end, `uncertainties` items from the largest
group first (headers and counts stay; a leading `location_gap` warning item is
never trimmed), and the anchor source last. When a cut changes which items or
paths survive, constraints, warnings and verification suggestions are
recomputed for the surviving scope without restoring entries already removed,
and public-surface references and the recovery reason are restamped before each
fit check. When mandatory metadata alone exceeds the budget, the surface
returns a size error naming the measured bytes and the budget. Cancelling a
request stops enforcement promptly, including for a gap capsule.

### A warning that changes after a cut is shown in its updated form

When a cut removed the last document behind a binding warning, the warning
disappeared. When a cut removed only one of its documents — a binding warning
covering three failures in two files, or a MediatR group covering two symbols
— the capsule dropped the warning entirely and reported one omitted, even
though the failures that remained still applied and the updated warning fit.
The refresh compared the old warning with the new one by exact text, so any
change to its count, project list or symbol group read as obsolete.

Warnings and verification suggestions are now rebuilt from the entries
eligible for the surviving scope, capped at the item counts shown before the
cut and re-bounded inside the same shared reserve. A warning that changed is
shown in its updated form, and items already removed for the budget are never
restored.

### Shortened capsule-only sections state the larger-budget recovery

A capsule cut only in a section with no `continue_with` continuation — incoming
paths bounded to three, outgoing paths, semantic causes cut to ten, or the
anchor source itself — recorded the cut but gave no recovery instruction,
because the larger-budget guidance recognised only dropped sections. The
recovery reason now covers shortened sections too, in words that say they were
shortened rather than dropped (surface-neutral capsule text). The reason is
charged before each fit check, including the final anchor cut, so a capsule
never stops one cut early on a stale size or ends over budget on its own hint.

### `pin-snapshot` validates `--output=` when `--json` is given

`--mode=pin-snapshot --clear --json --output=jsonl` used to succeed and remove
the pin. The `--json` alias skipped the `--output=` check, so an unsupported
output changed storage instead of failing.

`pin-snapshot` now checks `--output=` first and applies `--json` only after the
check passes. `--json` with `--output=jsonl` or an unknown value now fails with
the same error as the same `--output=` value without `--json`, and no pin
changes. This covers setting a pin, `--clear`, and `--snapshot=latest`.
Supported combinations keep their meaning: `summary` by default, JSON for
`--json` or `--output=json`, and JSON when `--json` accompanies
`--output=summary`.

### Setting a pin and pruning no longer race each other

`pin-snapshot` checked the snapshot, cleared a stale pin and read the previous
pin in separate autocommit statements, then wrote the new pin. A prune running
in between could delete the snapshot, and the pin write then failed with a raw
foreign-key error. A failed pin write also left a stale pin already removed,
with its notice already printed.

Setting a pin now runs the existence and status check, the stale-pin removal,
the previous-pin read, the pin write and the latest-snapshot reads in one
immediate transaction, and returns the stored pin from inside it. The
stale-pin notice prints only after the transaction commits. A prune that wins
the race gives the clean `snapshot '<id>' not found` error and leaves no pin
row; a pin that wins is protected from that prune. Retention selection and
incomplete-snapshot cleanup now also read their candidates inside their delete
transactions. Clear, latest and pinned-retention behavior do not change.

### Absent diagnostic filters are accepted as absent

`lurp_diagnostics` rejected `include_generated: null` with a type error, even
though every other Boolean filter accepts null as its default. The CLI form of
the same defect returned zero diagnostics for `--mode=diagnostics
--document=`: the empty value reached the search and the cursor check as a
real document path.

MCP `include_generated` now accepts null and resolves it to `false` before
the search, the cursor validation and the echoed value, so null, `false` and
omitted pair with the same cursor. A string value such as `"false"` is still
rejected. The CLI handler now treats an empty `--document=` as omitted: it
filters nothing, echoes `document` as `null`, and continues a cursor issued
without `--document=`. A non-empty document path keeps its forward-slash
normalization on both surfaces. The output does not change:
`include_generated` stays a Boolean and `document` stays nullable.

### Newly rejected empty or slash-only `scope` values

`scope` (MCP) and `--scope=` (CLI) on `lurp_query` and `lurp_context` now
reject empty, whitespace-only or slash-only values with the error
`scope must name a document path prefix.` (or `ERROR: --scope must name a document path prefix.` on the CLI).
Previously these values were silently ignored. `lurp_query` also checks its
missing-direction guard against the raw `scope` argument so an empty scope
without `direction` is rejected.

### Newly rejected unknown documents and projects

A mistyped filter gave an answer that looked like a clean result. These
filters now report the unknown value on the CLI (exit code 1) and in MCP
(invalid params):

- `--file=` of `context` and `file` of `lurp_context`: a file outside the
  snapshot returned a gap capsule. The error is now
  `Document '<path>' not found in snapshot '<id>'.` A line without a symbol in a
  known file still returns a gap capsule.
- `--document=` of `diagnostics` and `document` of `lurp_diagnostics`: the same
  error replaces an empty page. A path outside the snapshot that a stored
  diagnostic names (`in_snapshot: false`) is still accepted.
- `--project=` of `diagnostics` and `project` of `lurp_diagnostics` (project
  name), and `--project=` of `dead-candidates` and `project` of
  `lurp_dead_candidates` (assembly simple name): the error
  `Project '<name>' not found in snapshot '<id>'.` replaces an empty page.

A known document or project with no matching rows still returns an empty page.
`dead-candidates --document=` stays a filter that does not report an unknown
path. The descriptions of the three CLI filters on `diagnostics` and
`dead-candidates` state the new error.

### The two longest tool descriptions are shorter

Every `tools/list` reply carried the full `lurp_diagnostics` description
(1,984 characters) and the full `lurp_dead_candidates` description (1,965
characters). Both repeats cost every client that reads the catalog.

`lurp_diagnostics` now states its defaults, exclusions, ordering and paging
in under 450 characters. `lurp_dead_candidates` now lists its statuses and
reasons without a definition for each one, in under 800 characters. Both
keep the parts a caller needs at once: the diagnostic defaults (Hidden
excluded, `include_generated` false), the dead-candidate kinds, strong
provenance grades, `include_public`/`include_generated`/`include_tests`
flags, the one-hop rule and the exact pagination text. The long meanings
stay where they already were: the generated suppression ladder and the
diagnostics section of the CLI reference. No tool, parameter or output
changes.

### `tools/list` is larger than in 4.4.0

The tool count does not change, but the `tools/list` reply grows by about 30
percent. A client that loads the whole catalog pays this cost in each session.

| Server | Version | Tools | Parameters | Bytes | `o200k_base` tokens |
|---|---|---|---|---|---|
| Read tools only (default) | 4.4.0 | 16 | 98 | 33,946 | 7,891 |
| Read tools only (default) | 5.0.0 | 16 | 129 | 44,175 | 10,301 |
| With `--enable-write-tools` | 4.4.0 | 18 | 105 | 36,921 | 8,580 |
| With `--enable-write-tools` | 5.0.0 | 18 | 137 | 47,518 | 11,067 |

Bytes and tokens count the whole JSON-RPC reply line of `lurp --mode=serve`,
measured the same way for both versions. Other tokenizers give other token
counts.

Two changes cause almost all of the growth:

- `lurp_query` (18 parameters) replaces `lurp_find_symbol` (3 parameters). This
  adds 15 parameters and 8,043 bytes. The output schema of `lurp_query` is 6,081
  of its 9,631 bytes.
- `max_bytes` is new on 14 other read tools. This adds 14 parameters and 2,044
  bytes.

Other edits to the read tools add 2 parameters. With `--enable-write-tools`,
`lurp_index` also gains `progress_offset`. Every tool declares an `outputSchema`
in both versions. The schemas and parameters stay because they are part of the
tool contract.

### Changed tool descriptions

`VERSIONING.md` requires listing every changed MCP tool or parameter
description. `lurp_diagnostics` and `lurp_dead_candidates` are covered in
"The two longest tool descriptions are shorter" above. The other changes from
4.4.0 are:

- `lurp_context`: shortened to state default `inspect` and `continue_with`; `content_budget` now states the UTF-8 byte unit, defaults (`24000` / `40000`) and cap (`400000` and `max_bytes`).
- `lurp_diff`: changed pagination reference from `next_cursor` to `page.next_cursor`.
- `lurp_get_annotations`: replaced `annotation_count` / `next_cursor` text with `page` and `page.total`.
- `lurp_get_source`: added the `context_lines` cap (`475`), the `max_bytes` line-boundary cut (`truncated=true`, `end_line`) and the outline cut (`outline_page.page_end=size`), which `lurp_outline` continues from `outline_page.next_cursor`.
- `lurp_get_symbol`: updated for single or batch `symbols` (up to 50), explicit views (`signature`, `body`, `declaration`, `surrounding`), the CLI-only `metadata` and `containing-type` views (every reply carries the `metadata` object), `context_lines` cap (`475`) and `max_bytes` cut with `continue_with`.
- `lurp_grep`: replaced `match_count` / `next_cursor` text with `page` and `page.total`.
- `lurp_impact`: updated for opt-in `include_groups`, opt-out `exclude_generated`, compact UTF-8 `max_bytes`, and `page` with `page_end`. Its description now defines `downstream` (outgoing edges, what the symbol uses) and `upstream` (incoming edges: callers, registrations and routes that reach it), and states when `implementers` and `implementers_total` are present.
- `lurp_index`: added the 500-line progress buffer, `progress_offset`, `next_progress_offset` and `progress_omitted`.
- `lurp_outline`: replaced `declaration_count` / `next_cursor` text with `page` and `page.total`.
- `lurp_query`: new tool; its description states that a type outside the solution is a valid anchor. Its `scope` parameter description now states it keeps rows whose sites or far-symbol declarations are under the prefix. Its `relations` parameter description now states that the default leaves out `StaticallyCalls`.
- `lurp_search`: states that external types match last, with kind `ExternalType`.
- `max_bytes` on the 15 read tools (`lurp_context`, `lurp_dead_candidates`, `lurp_diagnostics`, `lurp_diff`, `lurp_get_annotations`, `lurp_get_source`, `lurp_get_symbol`, `lurp_grep`, `lurp_impact`, `lurp_navigate`, `lurp_outline`, `lurp_query`, `lurp_refresh`, `lurp_search`, `lurp_timings`): shortened to `UTF-8 byte ceiling for the compact payload: default 40000, at most 400000.`

### Every MCP read checks the schema version on its own connection

An MCP session checked the database schema version at startup, on
`lurp_refresh` and before `lurp_retract_annotation`, but ordinary read tools
did not check it again. If the database was replaced under a running session
with a newer schema that renamed a column, the next read failed with a raw
database error such as `no such column: ss.fqn` instead of the schema-version
message the startup check gives.

Every MCP read connection now checks the schema version on that same
connection before it reads any snapshot metadata, including a call that names
a different snapshot, an explicit `lurp_diff` pair and `lurp_refresh` after
its pinned snapshot was pruned. CLI read modes check on the connection they
open the same way, with no second schema-only connection. When a database
error follows a schema change during a call, the call rechecks the version on
its handle and reports the schema message when the version changed.
`lurp_status` no longer turns that failure into a fallback detail payload.
Startup, the `--mode=status` mismatch report and the write-side checks do
not change.

### A corrupt `index.db` gives one message with the fix

A damaged `index.db` gave a raw SQLite error, such as
`SQLite Error 26: 'file is not a database'.`, with no path and no next step.
`lurp_status` could even report success, with that text inside its detail.

Every CLI mode and MCP tool now gives one message for SQLite result codes 11
and 26:

```text
Index database at <path> is not readable (<reason>). Delete <path> and run 'lurp --mode=index' to rebuild it.
```

The CLI adds the `ERROR:` prefix and exits 1. The message also covers
corruption found after the schema check or during an index run. Such a run
prints no other error line and does not try to mark its snapshot as failed.
Other SQLite errors, such as a locked database, do not change. `LURP_DEBUG=1`
still prints the stack trace.

### A tool call with malformed `params` or `arguments` returns error -32602

A `tools/call` request whose `params` or `params.arguments` was a string, a
number, a boolean or an array returned the JSON-RPC error `-32603` with the
text `An error occurred.`, and the server wrote a stack trace to standard
error.

Such a request now returns `-32602` with `Invalid params: params must be a
JSON object.` or `Invalid params: arguments must be a JSON object.`, and
writes no stack trace. `null` still counts as absent. A wrong value inside
`arguments` is still a tool result with `isError: true`. The change does not
move the CLI/MCP contract, and no index run is needed.

### MCP sessions reuse two read connections

Each MCP read call used to open a fresh read-only store and dispose it at the
end of the call. That rebuilt the store graph and its SQLite functions for
every call and threw the page cache away each time.

An MCP session now lazily creates at most two read-only stores and reuses
them. A call holds one store exclusively until its last awaited operation
completes. A third concurrent call waits for a free store, and cancelling the
call cancels the wait. Closing the session cancels queued waits, lets active
calls finish, and then closes every pooled store.

Reuse does not skip the checks. Every rental still checks the schema version
on that connection before it reads snapshot metadata. The session also
compares the database file stamp (resolved path, creation and last-write
times, and length) before opening and on reuse. A stamp change, a missing or
unreadable file, a schema failure, a failed database call, or a cancelled call
retires the affected stores instead of returning them to the pool. Read-only
connections no longer set `PRAGMA synchronous=NORMAL`, which had no effect on
a connection that cannot write; writable connections keep it. No tool,
parameter or output changes. CLI reads, session startup and the writable
index and retract paths do not change.

### `lurp_status` reports the effective latest snapshot

An MCP session pinned to one snapshot still reported that same snapshot as
the latest one after a newer index run completed. A caller could not tell
from `detail.latest_snapshot_id` whether a refresh was pending.

When a manifest section is requested, `detail.latest_snapshot_id` now gives
the effective latest snapshot in the database at call time. That is the
snapshot the database pin selects when a pin is active, and otherwise the
selected latest snapshot. It matches the `new_snapshot_id` a `lurp_refresh`
call without `ack` reports. The top-level `snapshot_id`, the freshness, the
manifest and per-document freshness still describe the session-pinned
snapshot. Reading status does not move the session pin; `lurp_refresh` with
`ack` still does. When the detail read fails, `detail.latest_snapshot_id` is
`null`, as the other fallback fields are. No new property is added, and
`latest` still resolves to the session pin.

### `lurp_status` full checks list mismatches without a manifest (CLI/MCP contract version 12)

With `full: true` and no manifest section, `lurp_status` now fills
`freshness.mismatches` with the capped list of full-check mismatch rows, an
empty array when the check finds none, and fills `freshness.mismatches_truncated`
with a boolean. Both were `null` in that case before, because the list was tied
to the manifest section. The output schema now types them `array|null` and
`boolean|null`, so a caller that read them as always `null` must accept an
array or a boolean. While those rows are present, `freshness.changed_documents_sample`
is `null` in the same case, because the rows already name the changed
documents; before, the sample was returned. `freshness.mismatches` stays `null`
when no full check ran. The change is MCP only: the CLI status output does not
use this path.

### An MCP session reuses a cheap freshness check for one second

Every MCP read tool used to re-run the cheap freshness check on each call.
The check stats every tracked document and walks the tree for new
files, so a burst of summaries from one client repeated the same scan many
times a second.

An MCP session now keeps the last completed cheap check and reuses it for
ordinary read tools, including the destination snapshot of `lurp_diff`.
Reuse lasts at most one second from the start of the scan: calls inside
that second report the same state, changed-document list and
`checked_at_utc`, and the first call after it scans again. Concurrent calls
share one scan. The startup check does not seed the cache, so the first
read after startup still sees an edit made since startup.

`lurp_status` and `lurp_refresh` never reuse the cached check. Both check
at call time — `lurp_refresh` on both its report-only and its `ack` paths,
and `lurp_status` for its cheap check, its full check and the cheap
fallback behind a failed full check — and each clears the cache, so the
next ordinary read scans again. Use either tool for an immediate check
instead of evidence that may be up to one second old; `checked_at_utc`
shows when the reported check ran. The cache also clears when the session
pin moves, when the database file is replaced or its schema version
changes, when an index run in the session ends, and when the session
closes. A check that comes back `unknown`, fails or is cancelled is not
kept. CLI reads and the MCP write tools check on every call, as before.
No tool, parameter or output changes.

### MCP diff pages reuse one complete computation, and cancelling stops it

`lurp_diff` rebuilt the entire comparison for every page, so reading a large
diff cost one full computation per page. The computation also had no
cancellation: cancelling the MCP request did not stop the server-side work.

An MCP session now keeps one complete diff result for an ordered pair of
resolved snapshot IDs, keyed by that pair, each snapshot's build stamp and the
read-store generation. Consecutive pages of the same pair, including
concurrent requests, share that one computation; a request for another pair,
including the reverse direction, replaces the entry and computes its own.
Every request still validates that both snapshots are readable, resolves
`latest` against the current session pin, and checks `limit` and `cursor`
before the kept result is used, and the freshness value and `pinned` flag are
still produced per request. The kept result drops when a snapshot is rebuilt
or pruned, when the schema version fails, when the database file is replaced,
and when the session closes. The stored stamps are read again before a result
is kept, so a pair rebuilt during the computation is not published.

Cancelling a diff request now stops the work. The token reaches both
`ComputeDiff` paths, the bulk snapshot readers and every comparison loop, and
a token cancel interrupts the running SQLite work on that connection alone.
A cancelled computation publishes nothing, and the next request computes
cleanly. A diff between snapshots that were never persisted as a pair (for
example A to C with B in between) computes in full and reports its own
`skipped_comparisons`, as before. The CLI `--mode=diff` and the index-time
semantic diff keep their order, deterministic change IDs and skip accounting,
and no output changes.

### Index progress is bounded and polls by offset

`lurp_index` kept every progress line of a run in memory and returned all of
them on every poll. A long run grew without bound, and each poll copied the
whole history again.

Progress now keeps the last 500 lines of the run. Every reply also carries
`progress_offset` (the position of the first returned line),
`next_progress_offset` (the position after the last line) and
`progress_omitted` (how many lines between the requested position and the
first returned line were already dropped). Poll with `progress_offset` set
to the previous `next_progress_offset` to read only new lines. Omitting
`progress_offset` returns the retained lines with the dropped count in
`progress_omitted`, so a consumer is never silently advanced past lines it
did not see. `progress_offset` is a poll and cancel input only: it needs an
`operation_id`, and a negative value or a value beyond
`next_progress_offset` is rejected before anything changes, so an invalid
cancel leaves the run running. The start reply reports the three offsets as
`0`. Sink prefixes, cancel state, errors, the result snapshot ID and the
single-flight rule do not change.

### Both MCP success fields now come from one serialized value

Every MCP tool returned its payload as compact JSON text. A filter then read
that whole text back and built the `structuredContent` object from it, so a
large result was serialized and parsed again before it left the server.

Each tool now serializes its typed payload once to a compact JSON value and
returns that value as both `structuredContent` and the `content[0].text`
string. The two wire copies are byte for byte the same payload as before,
including the capsule's omitted null fields, the explicit envelope nulls and
the nested `detail` and diff `detail` objects. Error results, `isError`,
output schemas and all tool parameters do not change. This change does not move
the CLI/MCP contract or the output schema; the database schema moves to v62 in
this release's storage upgrade below. No re-extraction is needed.

### Read tools accept an optional whole-payload byte ceiling

Every read tool except `lurp_status` now accepts an optional `max_bytes`: a
positive integer ceiling (at most 400,000) on the UTF-8 bytes of the final
compact JSON payload, counted once. Omitting it or passing `null` applies the
40,000-byte default; a payload at or under the ceiling returns unchanged. Over
the ceiling the call returns an `InvalidParams` tool error naming the actual
and allowed byte counts and suggesting a narrower scope or a larger
`max_bytes`, instead of a payload the client then has to cut. A rejected
`lurp_refresh` ack does not move the session pin: the acknowledged reply is
sized before the pin advances.

`lurp_status` keeps its existing `max_bytes` meaning (a manifest-trimming
target with a 40,000 default), and the write tools take no `max_bytes`.
Existing page caps and trimming run first, so a byte-trimmed page is charged
at its final size. The CLI is unchanged. No re-extraction is needed, and this
change does not move the CLI/MCP contract or the output schema; the database
schema moves to v62 in this release's storage upgrade below.

### Incremental invalidation follows every evidence file of an edge

When a document changed, incremental indexing re-extracted the documents that
held an incoming edge into it. It took only the one document path projected
onto the edge row, so an edge with evidence sites in several files kept its
other site files out of the re-extraction scope. The closure could therefore
leave stale evidence in a file whose site had a weaker provenance.

The reverse-edge wave now reads the projected source path and every
`edge_sites` path of each matching edge, across all provenance grades, in the
same batched indexed query. The null path signal, rows with no site and the
declaration and containing-type fallbacks are unchanged. The evidence ladder,
the extractor version and the CLI/MCP contract do not change; no
re-extraction is needed. The database schema moves to v62 in this release's
storage upgrade below. The wave query keeps one `UNION` for distinct
source/path pairs and removes the two branch-level `DISTINCT` modifiers, so
SQLite performs no extra temp B-tree distinct work while returning the same
rows and keeping the indexed target and site lookups.

The incremental precheck now also prevents the no-op shortcut and triggers a
workspace load when an untracked `.razor`, `.cshtml` or `.resx` file is added,
or any file whose extension matches an extra input recorded in the previous
snapshot's `snapshot_build_inputs` (excluding walked build-input paths,
`project.assets.json` and `.dll`).

The index run also records the evaluated `<AdditionalFiles>`,
`<EditorConfigFiles>` and `<GlobalAnalyzerConfigFiles>` patterns of each loaded
project, with their `Exclude` and `Remove` patterns, in `snapshot_build_inputs`.
The first file that matches such a pattern now triggers a workspace load; before,
the precheck skipped it because no file with its extension was recorded, and the
snapshot lacked the types that a source generator builds from it.
The cheap read check (`--freshness=auto` or `hash`, `--require-fresh`) applies the
same pattern and recorded-extension rules, so it no longer reports `fresh` for a
new generator input. It still does not list a `.razor`, `.cshtml` or `.resx` file
by its extension alone. Each check makes one more indexed read. It also reports a recorded extra input
that changed after the last index run. The database schema does not change.

### Incremental indexing copies only surviving facts and filters replacements once

Incremental indexing previously copied every previous fact into the new snapshot
and then deleted the stale rows, wrote replacement edges project by project, and
removed orphan edges after the write. A removed symbol could therefore still
have its edges and sites inserted and deleted in the same run. The writer now
extracts affected projects first, then copies only surviving declarations,
symbols, edges, diagnostics, annotations, binding-incompleteness
rows, full-text rows and edge sites in one transaction. It prunes symbols whose
last declaration link disappeared, asks the shared edge filter for one decision
over replacement relations and carried relations with pruned endpoints, and
writes the surviving replacement batch in one transaction afterward. The full
and incremental writers share the same collapse, boundary membership and orphan
classification, and the timing rows keep copy work in `stale_data_removal`,
pruning and scope in `change_scope`, collapse and classification in
`orphan_edge_cleanup`, and extraction and replacement writes in `re_extraction`.

### Cleanup, storage and grouped reads move the database to schema 60

Snapshot cleanup now deletes each victim's local rows first and runs one shared
global sweep per nonempty batch before commit. The sweep removes unlinked
declarations, symbols with neither a declaration nor a snapshot-symbol link,
document versions with neither a snapshot-document link nor a declaration, and
documents with no version. A retained link keeps its parent, and the whole
batch stays in the caller's transaction so a failure rolls it back. Retention,
incomplete cleanup, promotion, pin handling and status updates keep their
existing order and outcomes.

Schema 60 retires the per-symbol target-framework map and the indexes that
served no query: the symbol timings step, graph-node node-id, diagnostics
project, annotation symbol and old edge target indexes. It replaces the
diagnostics project index with `(snapshot_id, project_name)`, replaces the
partial annotation extractor key with a non-partial unique index on the same
columns, adds child-key indexes for `snapshot_symbols(symbol_id)`,
`snapshot_documents(document_version_id)`, `projects(snapshot_id)` and
`project_references(project_id)`, and replaces the old edge target index with
a covering `(snapshot_id, target_symbol_id, kind, source_symbol_id, provenance)`
index. Project and reference loads keep their prior insertion order. The
extractor also stops deriving the per-declaration target framework, because a
union snapshot cannot tell whether a conditional member compiled in one or
both frameworks; project target frameworks and all other retained facts stay.

Uncertainty detection now reads one scoped evidence projection for the emitted
capsule roots and the raw incident anchor neighbors needed for generated
classification, instead of expanding every anchor neighbor and reading each
incident list. Warnings and verification suggestions keep their existing
scope and order, including after a budget cut recomputes them from the
surviving roots. Impact pages after the first count distinct first-hop triples
without rebuilding group objects or complete paths; the first page still
builds its groups and later pages keep the same total, window paths,
sites, truncation flag and cursor. Annotation pages now apply raw cursor
bounds in both the extractor and workspace branches while keeping the public
ID order, filters and fingerprints. Outline pages compute the declaration
ranking once per page in a materialized common table expression instead of
twice, with the same total, items and next cursor. The wire contract and
output schema do not change.

Back up `index.db` and leave free disk space for the rebuilt indexes and
write-ahead log before the upgrade. Schema 60 retires the per-symbol
target-framework map and the unserved indexes and adds the child-key indexes.
Schema 61 adds four nullable site columns for catch filters, registration
descriptors, type arguments and receiver constraints, and replaces the
declaration unique index with the full span key so unchanged constructors keep
separate historical ranges. Schema 62 adds the extractor-failure `detail`
column and two nullable site columns, `in_attribute_argument` and
`target_assembly_identities_json`. A writable open runs every pending migration from
schema 59, 60 or 61 in one transaction, preserving every retained row and
historical `database_schema_version` value. A lock, interruption or disk error
rolls the whole pending list back, and the upgrade can be retried. Read
commands do not migrate, and older Lurp builds refuse a schema 62 database.
The next index run rebuilds once for snapshots below fact generation 62; the
storage upgrade itself requires no re-extraction.

The eNoteV2 eleven-cycle verification script separates correctness from timing.
Correctness mode keeps its checkout checks, fails closed when a cleanliness
check fails, rejects a missing or ambiguous first edit target without creating
a file, and validates every edit against the pre-edit file inventory and bytes.
Timing mode takes the downloaded pinned archive, checks its PAX commit comment,
sole root name and content digest bound to the pin before restore, and rejects
`R1_ALLOW_UNPINNED=1` and directory inputs. It builds one initial full index,
freezes the closed seed, records ten pre-edit hashes for eight pair copies and
one reserved observer copy per history, and runs four matched incremental/full
pairs in alternating order on separate pre-edit copies. It measures only the
index process with one monotonic clock, rejects unrestored projects, reuse,
skipped work, unexpected strategies, missing timing rows and incomplete output,
reads the actual strategy from the completed snapshot, and records closed
database bytes and free pages. Each cycle checks the live pair 1 incremental
result against a fresh empty full build; other timed results are validated
separately and the live result alone is carried to the next cycle. Later
optimized and final phases replay each cycle from the frozen baseline seeds
without feeding replay results into the live chain, and run one observer on the
reserved copy with `R1_SCOPE_FILE` set only for that child. The extractor
version stays at 1.17.0 and this change does not move the CLI/MCP contract or
output schema; the database schema moves to v62 in this release's storage
upgrade below.

### `nameof` records the complete overload group

A `nameof` argument that names an overloaded member has no single symbol.
The compiler returns the whole member group. Extraction kept only the
first candidate and recorded it as `compiler_proved`, so the other
overloads had no incoming `ReflectionMemberRef` from that site and could
look unused. An ambiguous imported name took the same path: one candidate
became a proved edge although the compiler had rejected the name.

Extraction now uses the resolved symbol when the compiler gives one. For a
member group it records every referenceable candidate once at the
`nameof` site, with the field, property and event receivers of the
argument recorded once as before. An ambiguous, failed or missing binding
records no proved edge. It records one classified binding-incompleteness
site instead, so capsule warnings and dead-candidate verdicts see the
loss. External targets keep their filtered-external site per invocation.

The semantic check also distinguishes the compiler's name operation from an
ordinary call to a user method named `nameof`. A user call records its normal
`Calls` edge and keeps the argument's `Reads`/`Writes`, with no
`ReflectionMemberRef`; invalid-name diagnostics for genuine name operations are
preserved. The reflection rows change on the next index run. The CLI/MCP
contract and the output schema do not change; the database schema moves to v62
in this release's storage upgrade below.

### Generic receiver bounds survive special constraints

`Calls` receiver-type constraints were omitted when a type parameter also had a
`class`, `struct`, `unmanaged`, `new()` or `notnull` constraint, so dispatch
candidates were lost and the capsule warned that constraints were unavailable.
Extraction now keeps the written named bounds in the existing conjunction
format even with those special constraints, while keeping `null` for no bounds
or an unrepresentable one. A call on such a type parameter recovers compatible
implementations without a false missing-bound warning; special conditions still
only widen possibilities.

### TestedBy follows method groups, shared helper projects and strongest path

A method group passed from a test was ignored by the test adapter, so a
production method passed to `Assert.Throws` or a referenced test helper gave no
`TestedBy` edge. Shared solution helper projects that reference a test framework
were also treated with the caller's compilation, and a production type seen once
kept `framework_derived` even when the only evidence was a type mention, a
construction or setup. Concrete overload resolution is unchanged.

The test adapter now admits `MethodGroupRef`, follows a referenced helper to its
body, and classifies source-backed solution compilation references transitively
by assembly identity and test framework reference. Helper bodies use their own
compilation, semantic model, symbol identity and document resolver; only the
owning project discovers tests. `TestedBy` is `framework_derived` for actual
nonconstructor calls, reads or writes from test execution through ordinary
helpers and for the proven web factory entry link, and `convention` for
type-only references, constructions, constructor calls, mock mentions, method
groups alone and any path through setup, fixtures, initializers or test data.
Each type/test pair emits one edge at the strongest grade, independent of
discovery order. A property read, write or compound access follows only the
getter, setter or both selected by the recorded direction, and event
subscribe/unsubscribe follows only the add or remove accessor; each accessor
keeps its own best grade, a stronger path revisits that accessor, and upgrading
one accessor never upgrades its sibling. Initializer traversal stays separate.
A property data provider reads the property, so its traversal follows only the
getter and does not credit the setter body; field and method providers keep
their existing reach, and a separate `References` dependency still invalidates
the consuming test. Both grades remain test leads; convention edges no longer
count as strong liveness.

### Reflection controller targets use MVC discovery

A named or ambient MVC action target required a `ControllerBase` base class, so
a public `PocoController` without `ControllerBase` was missed. MVC controller
discovery now lives in one helper shared with the ASP.NET Core adapter and the
reflection extractor: public top-level non-generic non-abstract classes with
`[Controller]` or the `Controller` suffix, honoring inherited `[Controller]` and
`[NonController]`. Named controller targets resolve concrete MVC controllers and
match actions in their base chains. Ambient targets use the current controller
context: a concrete MVC-discovered controller selects itself, an abstract
`ControllerBase` subclass context selects its MVC-discovered descendants (an
empty eligible set stays empty), and an abstract plain base type with no
framework base class selects its MVC-discovered descendants when it has at
least one, with each selected controller's base chain searched for inherited
actions. A plain type with no MVC-discovered descendant stays an unknown
context. Unknown or dynamic controller values still select every
MVC-discovered controller. The MVC action APIs `RedirectToAction`,
`CreatedAtAction` and `AcceptedAtAction` are sinks only when the bound method's
original declaration or override chain belongs to the framework MVC API, so a
locally hidden method with the same name and parameter names is an ordinary
call with no candidate. A framework override maps each action and controller
route argument through the parameter position on the matched framework
declaration, so renamed override parameters keep both roles, and route-values
overloads stay distinct from controller-name overloads; `CreatedAtAction` and
`AcceptedAtAction` use the same lookup. `Calls` and `RoutesTo` stay unchanged.

### Target-typed PropertyChanged constructions name the owner property

A `PropertyChangedEventArgs` creation recognized only explicit object-creation
syntax, so `new("Title")` from an event invocation gave no reflection candidate.
Both explicit and target-typed creations now use the bound Roslyn object creation
operation, match the literal argument by syntax and constructor parameter zero
on `System.ComponentModel.PropertyChangedEventArgs`, and keep the existing
owner-hierarchy property-only lookup. Named and inherited properties still
match; an unrelated event-argument type, field, nonliteral or missing target
type gives no candidate and cannot widen to a global match.

### Static and reduced EF Core Include scope to the bound entity

A static `EntityFrameworkQueryableExtensions.Include(query, "Customer")` call
was treated as a global name lookup, so a query of `Order` could also link
`Invoice.Customer`. String `Include` binding now uses the bound invocation and
its constructed method's `TEntity` for both static and reduced calls, cross-
checked against the source argument's `IQueryable` entity. Named and reordered
arguments map by parameter. If no named entity can be resolved, no candidate is
emitted; typed builder methods and the existing untyped design-time exclusion
stay separate.

### Explicit default interface overrides get one proved dispatch edge

An interface that explicitly implements an inherited interface member with a
default body had no `MayDispatchTo` edge without a class implementing it. The
polymorphism extractor now adds a scoped interface declaration path for
non-static, non-abstract methods, properties and events that carry Roslyn
explicit interface implementations and an implementation body. It emits the
base interface member to the explicit implementation as `compiler_proved`,
keeping constructed interface arguments and the implementation site. Reabstractions,
ordinary defaults with no overridden member and identity edges are excluded.
Exact duplicate evidence with the same site and payload is written once while
distinct generic specializations stay distinct. Class and struct mapping is
unchanged.

### Interface dispatch locations, per-site payloads and ordered tuples

`MayDispatchTo` for an inherited interface mapping is now located on the
mapping type's declaration in the current compilation instead of the foreign
implementation member. A direct member stays on its own declaration, an
interface with an explicit default implementation stays on that implementation,
and a closed specialization supplied by a derived type belongs to that derived
type. An unchanged inherited mapping already emitted by its defining type adds
no duplicate contribution, and an indirect mapping with no stored mapping
declaration adds no unowned relation. Removing the interface from a derived type
can now retire its site and relation incrementally, matching a full rebuild.
Cross-project and closed specializations that share erased implementation IDs
keep separate site files and tuples.

Every dispatch site records its own `type_arguments_json` and
`receiver_type_constraints_json`. Type arguments are compact arrays of ordered
string tuples that preserve position, repeated values, case and arity; a legacy
flat array reads as one tuple, invalid whole tuples are rejected, and
alternatives are deduplicated and ordered deterministically. Receiver
constraints keep unordered conjunctive type-ID sets, sorted and deduplicated.
Eliminating the shared codec fixes one-site flat values, argument reordering
and duplicate-arity loss. The semantic diff compares these canonical values, so
flat versus nested equal tuples and receiver duplicates or order add no
`edge_evidence_changed` event, while real reorder, arity or alternative loss
remains visible with the original stored values in the event detail.

Edge payloads are projected from all surviving site grades after writes and
filtered copies. Retiring a site recomputes both unions, shrinks the payload,
and clears it to NULL when its last non-NULL contribution disappears; a
retained unlocated winner no longer blocks that shrink, and a genuinely siteless
merge keeps its canonical edge-only union. Reads that exclude generated evidence
use the visible sites' type arguments and receiver constraints rather than the
relation-wide union, including scoped Calls uncertainty evidence. Snapshots
below schema 61, which introduced the site payloads, keep their stored relation payload as the fallback.
The wire contract and output schema do not change.

### Exception edges, catch filters and external exception boundaries (schema 61)

A typed `catch` clause now emits a `Catches` edge from its owner to the
exception type. The original `References` edge and its nested type arguments
stay. Calls and reads inside a `when` filter remain ordinary edges. A filter
stores its `when` clause span as four zero-based integers (start line, UTF-16
start column, end line and exclusive end column) in the internal
`edge_sites.catch_filter_json` column; an unfiltered catch stores NULL. A bare
catch, rethrow, untyped null and erroneous binding emit no `Catches` edge.

An exception target defined outside the whole solution keeps its boundary graph
node for `Throws` and `Catches`. That permission is scoped to the exception
target of that relation: an unrelated `Constructs` or `References` edge to the
same external type is still dropped, carried exception targets are validated
against their prior boundary membership separately from general carried
permissions, and the node retires when its last exception support disappears.
No filtered-external binding observation is added for the exception relation
itself; independent references, constructions, nested types and unresolved
observations remain.

`Catches` joins the default impact edge kinds. It stays out of the
dead-candidate live and type-use kind arrays, the ladder text and the
five-kind response: every catch of a solution type already has a `References`
twin from the same owner and site, and an external target is never a declared
candidate, so `Catches` adds no liveness. The `direct_callees` accessor body
evidence now includes both `Throws` and `Catches`; previously the accessor check
used the main kind list, so a getter or indexer whose body only throws never
counted as executable accessor evidence.

Schema 61 adds four nullable `TEXT` columns to `edge_sites`:
`catch_filter_json`, `registration_json`, `type_arguments_json` and
`receiver_type_constraints_json`. They are carried through site writes, copies
and snapshot comparisons. Typed catch clauses write catch filters and dispatch
extraction writes per-site type arguments and receiver constraints. The declaration unique index now includes `signature`, `body` and
`name` spans alongside the `full` spans, with NULL coalesced to -1 on every
offset, so an unchanged constructor keeps separate historical ranges and
matching spans reuse one row through `RETURNING`. `MigrationRunner` runs the
whole pending list in one transaction with each marker in order and one final
foreign-key check. Snapshots below the minimum fact generation 62 stay directly
readable with their stored facts and stamps; the next index run rebuilds once,
including when no DI edges exist, adapters are disabled, the aggregate extractor
version matches or a workspace load would otherwise skip. When that run computes the
ID of a pinned snapshot, the pin blocks the in-place rebuild until cleared; a
run that computes a new ID builds a new snapshot and leaves the pin in place.

### Dependency injection keeps unresolved registrations local

The dependency injection extractor moves from `di-v3` to `di-v4`. A direct expression lambda can construct a concrete implementation or resolve it through the provider parameter with `GetRequiredService<T>`. Both the service and the registering member link to the implementation. Each registration site records its form and bound symbols.

An unresolved registration stays on its service or registering member. It cannot connect unrelated setups or make a method uncertain just because setup calls it. Readers also isolate the shared unknown target in older snapshots. Self-registrations remain available for comparison without adding a neighbor.

### Explicit source views on `lurp_get_symbol`

`lurp_get_symbol` now accepts the four explicit source views `signature`,
`body`, `declaration` and `surrounding`, matching the CLI's
`--mode=get-symbol --view=` names. The CLI keeps `metadata` and
`containing-type`; the MCP tool rejects them. `summary` and `source` behave as
before, including the `context_lines` fallback of `source` to `declaration`
when surrounding lines are unavailable; `view="all"` is removed above. The explicit views
select only their own view regardless of `context_lines`; `surrounding`
defaults to 3 lines and accepts zero, and every view rejects a negative
`context_lines`. Missing requested text returns InvalidParams naming the symbol
and view instead of substituting another view. The accepted values are
additive; this change does not move the CLI/MCP contract or output schema, and
no stored fact or version changes.

### Extractor identity advances once to 1.17.0

`ExtractorVersion` advances from 1.16.0 to 1.17.0 with `di-v3` to `di-v4`,
reflection-v5 to v6, operation-shapes-v3 to v4, polymorphism-v3 to v4,
test-v6 to v7, `returns-v3` to `returns-v4`, `parameter-deps-v3` to
`parameter-deps-v4`, `serialization-v5` to `serialization-v6` and
`aspnetcore-v5` to `aspnetcore-v6`. Structural shares the aggregate label. The database schema move
to 62 is separate from this extractor change; this change does not move the
CLI/MCP contract or output schema.
OperationShapes stays at operation-shapes-v4 while its rows gain
`Catches`, the external exception boundary, the attribute uses above and `Lazy<T>` activation; the
extractor gate records the changed rows without a version bump. Reflection stays
at reflection-v6 while its rows gain `typeof` and `nameof` in assembly and module
attributes.
The next index run rebuilds once; old snapshots
remain readable and pins stay until advanced or cleared. A completed snapshot
whose aggregate extractor version or producer edge labels are stale is rebuilt
in place even when its deterministic snapshot id matches, including a
historical snapshot selected for reuse, while a pin blocks that rebuild. A scratch replay from a genuine 1.16.0 build to 1.17.0 produced a
new snapshot id, reused it unchanged, served timings for the old id, retained
its pin, advanced the MCP session pin only with acknowledgment, exited zero with
PASS against a clean 1.17.0 build, and kept corrected facts on the new snapshot
alone.

### `lurp serve` ends when its input closes and answers the requests it read

`lurp serve` stops when its standard input reaches the end of the file. Before
it stops, it sends the reply to every request that it read before the close. A
tool call that is still running keeps running until it replies, and the
process exits after that. A `subscriptions/listen` request ends at once. A
line that is not a JSON-RPC message does not hold the process open. A last
request that has no closing newline still gets its reply. After the close, a
background index run is cancelled and gets up to 30 seconds to stop.

The eval harness in `scripts/eval` also ends the child processes it started
when it receives SIGTERM or SIGINT, and when its own input ends. The `lurp`
command itself does not handle those signals. Neither change moves the
CLI/MCP contract or output schema, and no stored fact changes.

### Symbol substring search reads only the requested snapshot

A plain-identifier search runs a substring pass (tiers 3 and 4) after its name
and exact matches. That pass used to scan the whole symbol search table and
test the text of rows from other snapshots before it dropped them. It now
starts from the symbols of the requested snapshot, and it reads the test
assembly flag and the kind rank from that snapshot's own facts. The ranking
rules do not change, and no stored fact changes. The tests that pin the change
check that another snapshot's text is never tested and that the result order
holds.

### A cut tier stays `budget_exhausted` when its source is also cut

In 4.4.0, when Lurp kept a prefix of a capsule tier and then cut the source of
the kept items, the `summarized` record replaced the `budget_exhausted` record.
The capsule then said that the tier was complete, but items were missing. A
`summarized` record no longer replaces a `budget_exhausted` record of the same
category. A later `budget_exhausted` record still replaces an earlier one, and
the set of reason values does not change.

Example: a capsule of eNoteV2 at `0c47454` for
`RecommendationService.GetRecommendedInstrumentsAsync` kept 6 of the 39 direct
callers. 4.4.0 recorded `direct_callers` as `summarized`. This release records
`budget_exhausted`. The truncation marker of a cut source counts inside the cut,
as described in "One byte budget, intact source cuts and a surface-neutral
recovery reason" above.

## Versions

| Component | 4.4.0 | 5.0.0 |
| --- | --- | --- |
| Tool | 4.4.0 | 5.0.0 |
| Database schema | v59 | v62 |
| Extractor | 1.16.0 | 1.17.0 |
| CLI/MCP contract | v11 | v12 |
| Output schema | v9 | v10 |
