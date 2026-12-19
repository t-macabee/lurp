# Lurp Architecture

**Status:** Design reference. The architecture described here is fully implemented.
See `notes/TRUST_KERNEL.md` for verification evidence and known deviations.
**Current:** <!-- generated:versions -->tool 4.4.1, schema v61, extractor 1.17.0, CLI/MCP contract v12, output schema v10<!-- /generated:versions -->
**Scope:** C#/.NET through Roslyn; local, compiler-grounded, read-only analysis

---

## 1. Purpose

This document describes Lurp's **design**: the product model, the data model,
the non-negotiable rules, and what the system explicitly does not do. It is a
*what-and-why* reference, not a build roadmap.

> **A persistent, incremental semantic workspace mirror that combines
> compiler-derived relationships with immediate, snapshot-consistent source
> retrieval for software agents.**

It loads a .NET solution through Roslyn, discovers types and dependencies,
tracks stale semantic data, and assembles bounded context capsules for agent
tasks. All capabilities share one document identity, one symbol identity, one
workspace snapshot, one freshness model, one persistent database, and one query
interface.

## 2. The Product Model

Four responsibilities:

| Responsibility | Question answered |
|---|---|
| **Catalog** | What code entities exist? |
| **Map** | How are those entities related? |
| **Fast travel** | What source belongs to this entity, right now? |
| **Context assembly** | What is the smallest sufficient neighborhood for this task? |

A semantic fact has this shape: `subject + relationship + object + source
location + provenance + snapshot identity + extractor version`. Source retrieval
uses the same identity: `symbol ID → document version → exact source span`.

Extraction stores separate UTF-8 ranges for the declaration, signature, body
and name. A single field owns its header. Siblings in a shared declaration
own separate variable ranges. Source views slice the stored bytes. Only the
differ parses older unsplit members to compare their bodies. A semantic
signature change takes precedence over a body change for the same symbol.
There is no translation layer between a symbol ID and its source.

## 3. Storage

One primary SQLite database (`index.db` in the output directory) is the
canonical persisted state. JSON is appropriate for CLI response output and
one-way export, but it is never a parallel authority. Snapshot identity is
content-derived and content-addressed (`SnapshotIdentity`): when every identity
input is unchanged, a re-index reuses the existing snapshot, except
`--strategy=full` reuses a snapshot only when a full run built it. The identity
has two parts:

- The configuration part contains the workspace id (derived from the git root
  and solution path), .NET SDK and Roslyn compiler versions, `ExtractorVersion`,
  each extractor and adapter version, unloaded project paths, skipped adapters,
  and the skip-analyzers flag. For each project, it contains the target framework,
  assembly name, project file path, project references, metadata reference
  identities, analyzer reference identities, paths and content hashes for
  analyzer configs and additional files, the excluded-document fingerprint, the
  compilation-options fingerprint, and `InternalsVisibleTo` targets. Reference
  identities include file names and content hashes. Compilation options include
  diagnostic settings, the language version, the documentation mode, and
  preprocessor symbols.
- The documents part contains each project's document paths and each document's
  path and content hash.

A change to any of those inputs gives a new snapshot id. The latest snapshot of
a workspace is the one that the most recent successful index run built or reused.
Extractor version 1.17.0 moves the single aggregate label and the changed
producer labels, so the next index run of an existing workspace builds a new
snapshot once; the old 1.16.0 snapshot remains readable after the in-place
upgrade to schema 61, and a persistent pin remains on that snapshot until it is
deliberately advanced or cleared. Schema 61 adds the catch-filter, registration,
type-argument and receiver-constraint site columns and the full declaration-key
index. A snapshot whose stored `database_schema_version` is below the minimum
fact generation 61 is rebuilt once on the next index even when its extractor
labels match, because missing exception facts stay unknown. A completed snapshot whose aggregate extractor version or any producer
edge label is stale is rebuilt in place even when its deterministic snapshot id
matches, including the historical snapshot selected for reuse; a pin blocks
that rebuild until it is cleared. No manual migration or
deletion of an index is needed.

Logical boundaries:

1. **Repository source files**: authoritative content.
2. **Roslyn compilation**: authoritative static semantics for a build config.
3. **`index.db`**: persistent materialized snapshot.
4. **Context capsules**: task-specific projections of stored facts + source.
5. **Annotations**: human/agent interpretation, kept separate from compiler facts.

Store complete document contents once per content hash; never make separately
copied method bodies the canonical representation. Declarations are snapshot
facts; each snapshot links to its own rows. Schema migrations are
sequential and managed by `MigrationRunner`.

Per-snapshot index cost is recorded in `snapshot_timings` (step → elapsed ms)
and `snapshot_metrics` (metric name → integer value). `peak_working_set_bytes`
is the exact peak working set of the Lurp process; `peak_working_set_mb` is the same
value rounded up to a whole MiB for display. Both cover the Lurp process only; MSBuild
BuildHost child processes are not counted.

## 4. Indexing Pipeline

For constant fields, Roslyn supplies the evaluated value, including values
folded from other declarations. The extractor stores it in the snapshot’s
`metadata_json` under `constant_value` when `HasConstantValue` is true.
A changed constant can affect unchanged files, so incremental indexing
rechecks dependent declarations. The semantic diff emits a separate
`metadata_changed` entry for this field when both snapshots supply the key
and the scalar changes. JSON null counts as a supplied value.

```text
WorkspaceLoader.LoadAsync
  → WorkspaceInfo (solution identity, compilation inputs)
  → SnapshotIdentity.Create (deterministic, content-derived)
  → IndexRunner.RunFullIndexAsync
      → CompilationFactExtractor.ExtractAll (per project)
          → symbol/declaration/edge/extractors + framework adapters
      → EdgeOperationsStore.FilterIndexEdges (shared collapse, boundary membership and orphan classification)
      → EdgeOperationsStore.SaveFilteredEdges (write the remaining relations once)
      → SemanticDiffStep (compare against previous snapshot)
      → SqliteIndexStore.CompleteIndex (mark the snapshot complete)
```

Language-version recovery runs only after a failed evaluation. It uses the
explicit `LangVersion` if available, then the target-framework default from the
project file or `Directory.Build.props`, and then `LatestMajor` as a fallback.
After Roslyn opens the solution, Lurp changes C# projects in documentation mode
`Parse` to `None`. The compiler uses `None` for projects that do not generate an
XML documentation file. Lurp keeps `Diagnose` for projects that generate one.

Only the declaration stage of `CompilationFactExtractor.ExtractAll` is required.
When it fails, or when the compilation is unreadable, the project is recorded as
unreadable (`project_unreadable`). Every other stage (structural edges, member
edges, polymorphism, reflection, each framework adapter) degrades: the facts of
the stages that succeeded are saved, each document of the project gets an
`extractor_failure` binding-incompleteness row, and the run prints a warning. The
full and incremental pipelines follow the same rule.

Incremental indexing (`IncrementalIndexer.RunIncrementalAsync`) re-extracts the
changed documents, every part of the types that they declare, and the documents
that hold any evidence of an edge into them (the reverse-edge closure): an edge
contributes its projected source document path and every path of its evidence
sites, including sites of weaker provenance; the wave returns distinct
source/path pairs through one `UNION` of the projected-path and edge-site
branches with no extra branch-level `DISTINCT`, and an edge with no stored path
falls back to the non-generated declaration of its source symbol and then to
that symbol's containing type; when a changed document
changes anything outside member bodies (Roslyn top-level equivalence), or a
document is added or deleted, the run re-extracts every document of that
project and of every project that depends on it, and creates a new snapshot when
content changes; it never mutates an existing snapshot. When nothing changed, the
existing snapshot is reused via content-addressed dedup and becomes the latest
snapshot of the workspace.

The incremental writer extracts and saves declarations first, then prepares the
destination snapshot in one SQLite transaction: it copies only surviving
declaration links, linked symbol metadata, unaffected diagnostics, annotations,
binding-incompleteness rows, unchanged full-text rows,
and eligible old edges with their retained sites, while pruning symbols whose
last declaration link was removed in the scope. The same shared
`FilterIndexEdges` / `OrphanEdgeClassifier` decision filters replacement
relations and carried relations whose endpoints lost their last declaration,
and only the surviving replacement batch is written afterward in one
transaction. Timing ownership stays explicit: copy work is charged to
`stale_data_removal`, symbol pruning and scope computation to `change_scope`,
collapse and classification to `orphan_edge_cleanup`, and extraction plus
replacement writes to `re_extraction`.

Declarations are one record per distinct span: a `partial` type declared in two
documents yields two declaration records of a snapshot with one symbol id, and the
snapshot's symbol set holds that symbol once. Conditional declarations of a
multi-targeted project that share a span collapse to one record; copies with
different spans are kept. `declarations_extracted_this_run`
therefore counts declaration records while `symbols_in_snapshot` counts symbols.
An edge shows every site of its highest provenance in source order. Impact hops and
capsule path hops list up to 20 sites with `site_count`. When generated evidence is
excluded, the highest visible provenance and its visible sites are shown instead: a
mixed relation keeps its visible sites, and a relation whose sites are all generated
disappears. Type arguments and receiver constraints are stored on every site. The edge
payload is the union of its surviving site payloads, so removing a site recomputes both
columns and a last non-NULL contribution clears the column. Visible reads and the scoped
Calls projection use the union of visible sites instead of a relation-wide union; a
snapshot below fact generation 61 falls back to the relation payload it stored.

### 4.1 Framework adapters

| Adapter | Facts emitted |
|---|---|
| ASP.NET Core | `RoutesTo` from controller routes and Minimal API routes to their targets. `UseMiddleware` and `AddEndpointFilter` emit `Constructs` for the type and `Calls` for its entry points and explicit public constructors. Concrete controllers with routes receive a `framework_activation` annotation. |
| Dependency Injection | `Registers` for every MS.DI registration form (`Add*`, `TryAdd*`, keyed, `ServiceDescriptor`): service → implementation and registering member → implementation. An expression lambda can construct an assignable concrete type or call `GetRequiredService<T>` on its provider. Unresolved registrations record `runtime_unknown` on the service itself, or on the registering member if the service is unknown. Self-registrations and legacy unknown targets never connect neighbors. Hosted services, options and external single-type extensions also claim the named type with `runtime_unknown`. `Configure<T>` and `AddOptions<T>` add `options_binding` annotations. The supported Scrutor scan links interfaces to classes with `convention`. Unmodeled scans with a statically identifiable assembly emit a `convention:assembly_scan:<assembly>` placeholder. |
| MediatR | `Handles` (request, stream request or notification → the method that implements the handler interface's `Handle`, including explicit, inherited and overloaded implementations) |
| EF Core | `MapsTo` from a concrete context covers its own and inherited `DbSet` entities, `OnModelCreating` and its solution helpers, builder method-group configurations, applied configurations, and entities reachable through navigation properties. Ignored types and navigations are excluded. A solution `DbSet` property emits `MapsTo` when its declared type contains no type parameters. A configuration maps its entity and the owned and complex types it configures. `HasOne` and `HasMany` emit `References`. Query filters and unique indexes add constraint annotations. Query filter calls are evaluated in order within each configuration or context root, including the context's base calls and helpers. A removal affects only filters from that root. |
| Serialization | `serialization_contract` annotation per member (`name=<wire name>`, `ignored`, `included`, `implicit_read`, `implicit_write`) from System.Text.Json, Newtonsoft.Json and DataContract attributes, writing a value only when the library reads the attribute (`DataMember` on a `[DataContract]` type; STJ name or condition on a non-public member only with `JsonInclude`); `JsonSerializable` context → type `References`. JSON constructors receive `included` annotations. Serialization callbacks receive them too: the DataContract callbacks and Newtonsoft `[OnError]` on an instance, non-generic method, and the four System.Text.Json `IJsonOn*` interfaces resolved through the type's interface map, so implicit, explicit and inherited implementations count. An inherited callback whose base does not implement the interface carries the derived type's document. A call of a serializer entry point (`JsonSerializer.Serialize*`/`Deserialize*`, `JsonConvert.SerializeObject`/`DeserializeObject`/`PopulateObject`, the `System.Net.Http.Json` `*FromJson*` and `*AsJson*` extensions, ASP.NET Core `HttpRequest.ReadFromJsonAsync` and `HttpResponse.WriteAsJsonAsync`) gives `implicit_read` for deserialization or `implicit_write` for serialization to each member that the serializer binds on the bound solution type: the type argument, a `typeof` argument, or the static type of the value argument, unwrapped from `Nullable<T>`, arrays, dictionaries (value type) and generic collections (element type). A read binds public instance properties with a public setter, a write those with a public getter; both bind public instance fields. The walk covers solution base types and follows the solution types of bound members. Static members, indexers and members that `[JsonIgnore]` always ignores are not bound. The fact carries the call-site document. A call whose type is a type parameter (a generic wrapper) gives no fact. |
| Test | `TestedBy` from solution production types to test methods. Follows test bodies, helpers, data sources, fixture initialization and class setup. Shared solution test helper projects that reference a test framework are classified transitively by assembly identity and walked in their own compilation with their own semantic models, symbol identity and document resolver; only the owning project discovers tests. `TestedBy` is `framework_derived` for actual nonconstructor calls, reads and writes from test execution through ordinary helpers and for the proven `WebApplicationFactory` entry link, and `convention` for type-only references, constructions, constructor calls, mock mentions, method groups alone and any path through setup, fixtures, initializers or test data; the strongest path wins per production-type/test pair. Property reads and writes and event subscribe/unsubscribe follow only the selected accessor direction, a property data provider follows only its getter, and each accessor keeps its own visited grade. It also follows NUnit namespace and assembly setup, MSTest assembly and global test initialization, xUnit v3 assembly fixtures and TUnit shared execution hooks. It skips discovery hooks and teardown. Reflected setup also contributes `References` from the test to its dependencies so edits refresh coverage facts. |

### 4.2 Evidence ladder

Stored edges carry one of six provenance levels, ranked in this order:

| Level | Meaning |
|---|---|
| `compiler_proved` | The compiler resolves the relationship. Examples include calls, inheritance and field reads in source and generated documents. If the compiler resolves an interceptor for an invocation, Lurp records a `Calls` edge to the interceptor and keeps the edge to the bound method. |
| `framework_derived` | A framework adapter records a relationship. The adapters record DI `Registers`, ASP.NET Core `RoutesTo` and middleware and endpoint filter `Calls`/`Constructs`, MediatR `Handles`, EF Core `MapsTo` and `References` to navigation targets and applied configurations, test `TestedBy` from execution paths and reflected setup `References`, and serialization context `References`. |
| `possible` | `MayDispatchTo` marks a possible dispatch target when a type implements an interface member through a member of its base class. The base class declares the implementation. |
| `convention` | Lurp infers the relationship from a convention, not from a bound call. A DI assembly scan records an edge to the scanned assembly and a `Registers` edge from each interface to each matching type. A declared constructor activation records `Calls` and `Constructs` (see `Calls`). A test `TestedBy` edge is `convention` when the test reaches the type only through a type-only reference, construction, constructor call, mock mention, method group or a path through setup, fixtures, initializers or test data. |
| `name_candidate` | Lurp uses the semantics of a runtime name-binding API to resolve a name argument. Examples include reflection lookup, `PropertyChanged` with `[CallerMemberName]`, EF Core string APIs, binding attributes and MVC action names. |
| `runtime_unknown` | The target is only known at run time. Lurp records that it cannot resolve the target. |

`global_implementation_relation` is a capsule grade, never an edge: context assembly assigns it to an implementation of an accessed virtual property or event, projected through `MayDispatchTo` into `direct_callees`, when the underlying mapping is compiler-proved and the member access carries no receiver constraints. The global relation is real; that the access reaches it at run time is not established. `receiver_filtered_dispatch_candidate` is also a capsule grade, never an edge: context assembly assigns it to a dispatch candidate that a call site's persisted static receiver-type constraints accept, either because the candidate's declaring type satisfies every constraint of one alternative or because a subtype of the declaring type does. The subtype is a witness, not the declaring type; it is conservative evidence that the implementation can be reached from the call, not proof that the runtime call selects it. An unfiltered member access keeps the underlying mapping grade instead: `possible` for a possible `MayDispatchTo` edge and `global_implementation_relation` only for a compiler-proved mapping. Both capsule grades stay outside the stored ladder above, so impact filters refuse them as stored provenance values.

Traversal applies one dispatch decision in both directions, at the frontier and in `direct_callees`. Evidence is paired by snapshot, exact source and static target, and is read before the requested kind and provenance filter apply; only selected edges can be witness hops. Type arguments are ordered tuples that keep position, repeated values and arity; receiver constraints remain sets of type IDs. Both projections are taken from the visible sites of a relation. Dispatchable `Calls`, `Reads` and `Writes` accesses on a closed invariant interface store that interface's concrete type-argument tuple per site; open, variant, uncertain, static, base and method-group accesses store none. A `Calls` access supports a mapping only with its `StaticallyCalls` marker for the same pair and with usable receiver constraints that an implementation's declaring type satisfies, or that one subtype witness satisfies when every mapping in the chain is `possible`. A `Reads` or `Writes` access supports a mapping only with its marker and with the matching accessor role; mappings on matching accessors are preferred, and a member-level mapping is used for an access only when the static member has no matching accessor. When a member access carries no persisted bounds, the marked access stands as global evidence; when it carries bounds, they must accept the implementation. A supplied constraint that is malformed or has no usable alternative is no proof. For an access and a mapping on the same original interface member, one visible site's constraints and type arguments must both accept the mapping: comparable closed tuples require equal arity and ordinal equality at every position, receiver and tuple are never taken from different sites, and missing, open, malformed, unknown or inconclusive tuples keep the receiver-only decision. A tuple from an unrelated interface in a chain is never compared. A base call, an unmarked call and a call with no usable receiver constraints still reach the static member, but no implementation through that access. A lone marker reaches its own target and authorizes no mapping and no accessor role. A `MethodGroupRef` stays a reference: it travels in impact and the caller tiers in both directions, but it creates no dispatch candidate in `direct_callees`. `Constructs` and other non-access relations keep their ordinary meaning. In `direct_callees` only, a production anchor also excludes test-project implementations and test-only subtype witnesses; the walk keeps test callers visible upstream.

### 4.3 Edge kinds

An edge is one fact: a source symbol, a target symbol and a kind. A fact from a
body has the member that runs the code as its source (the owner rule). An
accessor owns its body, also the expression body of a property or an indexer. A
field, property, event or enum-member initializer belongs to that member; each
variable of a field declaration owns its own initializer. A local function, a
lambda and a query clause belong to the member that contains them. A parameter
default belongs to its method (an indexer parameter: the indexer; a delegate
parameter: the delegate type). The arguments of a primary-constructor base list
belong to the primary constructor. An attribute argument belongs to the
attributed member (a type attribute: the type; a parameter or return-value
attribute: its method). The top-level statements belong to the entry point. All
extractors read one list of these roots (`ExecutableRoots`). Each project
extraction runs one `ExecutableBodyPass` over the roots and attributes and gives
its enabled consumers one ordered operation stream: the member-body extractor,
the reflection owner index and operation cache, and the framework body collectors
for routing, dependency injection and serialization. Test coverage reads the
target pairs collected during member emission for roots in scope and walks only
missing reachable helper roots through the same driver in target-only mode.
Reflection scans each in-scope syntax tree once for `typeof`, invocation and
string candidates, processes them in type, nameof, string and unknown order per
tree, and reuses the pass's bound invocation and creation arguments. A consumer
failure is isolated, its partial result is discarded, and its failure is recorded
at the original stage. No extractor drops an
edge from a member to itself; the readers (dead candidates, capsules) ignore such
an edge. The `mapping` list of
[call-shapes.golden.json](../tests/Fixtures/GroundTruth/CallShapes/call-shapes.golden.json)
is the executable form of these rules for the kinds that the golden compares.

| Kind | Meaning | Source → target | Provenance |
|---|---|---|---|
| `Inherits` | A type names its base class. A class whose base is `object` and a struct give no edge. | type → base type | `compiler_proved` |
| `Implements` | A type names an interface in its base list (an interface: its base interfaces). | type → interface | `compiler_proved` |
| `References` | A type is named in a signature (a return, parameter, property, field or event type, with its type arguments, array elements and function-pointer types), as a type argument in a base list, in a written constraint, or in a body (a local declaration, a written or inferred lambda type, a pattern, a cast, `default`, `sizeof`, an array creation, a `catch` type, a method type argument, the receiver type of a static member access); an EF Core navigation (`HasOne`/`HasMany`) or applied configuration; a `[JsonSerializable]` context; or a test method's reflected setup, fixture or data-source dependency. | member, type, context, configuration or test method → type or test dependency | `compiler_proved`; `framework_derived` for EF Core navigations and applied configurations, `[JsonSerializable]` contexts and test setup dependencies |
| `Contains` | A type declares a nested type. | type → nested type | `compiler_proved` |
| `Overrides` | A method, property or event overrides a base member. | override → overridden member | `compiler_proved` |
| `Hides` | A member hides an inherited member by the C# hiding rules. | member → hidden member | `compiler_proved` |
| `ExtensionReceiver` | A reduced extension call (`x.M()`) binds its receiver type to the extension method. | receiver type → extension method | `compiler_proved` |
| `Calls` | Code calls a method: an invocation, the implicit calls of the C# rules (`foreach`, `using`, `await`, deconstruction, collection initializers and expressions, user-defined operators and conversions, interpolated-string handlers, `with`), a constructor initializer, and a source-declared constructor of an object creation or an attribute. ASP.NET Core `UseMiddleware` and `AddEndpointFilter` calls also call entry points and explicit public constructors. A method can declare activation on a type parameter or on a `Type` parameter that gets a `typeof` argument. For a concrete solution type, the call reaches each explicit instance constructor that the marker covers. `[DynamicallyAccessedMembers]` with `PublicConstructors` covers all public instance constructors. `NonPublicConstructors` covers all non-public instance constructors. `PublicParameterlessConstructor` and a type parameter with a `new()` constraint cover the public parameterless constructor. Receiver-type constraints keep every named bound written on a type parameter, also when it also has a special constraint such as `class`, `struct`, `unmanaged`, `new()` or `notnull`. A dispatchable access on a constructed invariant interface also records that interface's ordered type-argument tuple at its site. | owner → method | `compiler_proved`; `framework_derived` for middleware and endpoint filter entry points and explicit public constructors; `convention` for declared activation |
| `MethodGroupRef` | A method group converts to a delegate, also the handler of an event `+=` or `-=`. | owner → method | `compiler_proved` |
| `Constructs` | An object creation, an attribute application, an interpolated-string handler creation, the type of an ASP.NET Core middleware or endpoint filter, or a concrete solution type named by a type argument or by a `typeof` argument to a `Type` parameter that declares activation (see `Calls`). For an unbound generic `typeof` operand, use the type definition. | owner → created type | `compiler_proved`; `framework_derived` for middleware and endpoint filter types; `convention` for declared activation |
| `Reads` | Code reads a field, property, indexer or event. A dispatchable read on a constructed invariant interface records its ordered type-argument tuple at its site. | owner → member | `compiler_proved` |
| `Writes` | Code writes a field, property, indexer or event. A compound assignment, `??=`, `++`, `--` and a `ref` use are a read and a write. A dispatchable write on a constructed invariant interface records its ordered type-argument tuple at its site. | owner → member | `compiler_proved` |
| `Returns` | A method returns a source type. A delegate type owns the return type of its `Invoke`. | method or delegate type → type | `compiler_proved` |
| `Throws` | A `throw` names an exception type, after implicit conversions. A rethrow or untyped null gives no edge. An external definition retains its boundary graph node for this target only. | owner → exception type | `compiler_proved` |
| `Catches` | A typed `catch` names an exception type, with or without a `when` filter; a filter stores its `when` clause span in the site's internal filter column. A bare catch or erroneous binding gives no edge. An external definition retains its boundary graph node for this target only. | owner → exception type | `compiler_proved` |
| `Declares` | A type declares a member, also a compiler-made member that Lurp stores (the synthesized members of a record, the members of a delegate). | type → member | `compiler_proved` |
| `MayDispatchTo` | A call on a virtual, abstract or interface member can run this implementation at run time. Every member of an override chain points to every override below it. An interface member with an explicit default implementation points to that implementation in its declaring interface. A direct member is located on its own declaration; an inherited mapping introduced by a type, including a closed generic specialization, is located on that type's declaration that carries the supplying base-list entry. An unchanged inherited direct mapping already emitted by its defining type is suppressed, and an indirect mapping with no stored mapping declaration contributes no unowned relation. Reabstractions, ordinary defaults with no overridden member and identity edges give no edge; exact duplicate evidence at the same site with the same payload is written once, while distinct generic specializations stay distinct and carry ordered type-argument tuples. Traversal follows this edge past an access only when the access supports that implementation (see the evidence ladder); a lookup that starts at the dispatch member follows it without an access claim. | dispatch member → implementation | `compiler_proved`; `possible` when only a derived type maps the member to an inherited implementation |
| `StaticallyCalls` | An access whose target can dispatch at run time. It sits next to the `Calls`, `Reads` or `Writes` edge of the same access. A `base.` access and a method group get none. The marker supports a dispatch hop only together with that access for the same source and static target; alone it proves no receiver bound and no accessor role. | owner → dispatch member | `compiler_proved` |
| `RoutesTo` | An ASP.NET Core route reaches a controller action or a Minimal API handler. The ID is `route://<METHOD> /<template>`. Minimal API templates join trimmed group prefixes and the endpoint pattern. An unreadable part or verb is `?`. A named handler is the target; an anonymous handler targets its solution callees. The site is the mapping call or the outermost inlined helper call. MVC resolves route tokens and overrides, uses `ANY` without a method constraint, and uses `CUSTOM` for an unreadable `HttpMethodAttribute` verb. | route node → action, handler or callee | `framework_derived` |
| `Registers` | A dependency-injection registration binds a service to an implementation. A registration without an implementation registers the service type itself. | registering member or service type → implementation type; interface → class for a Scrutor scan; local evidence on the service or owner for an unresolved registration, or a `convention:assembly_scan:<assembly>` placeholder | `framework_derived`; `convention` for a Scrutor scan and an unmodeled assembly-scan placeholder; `runtime_unknown` for a registration that Lurp cannot read |
| `Handles` | A MediatR handler handles a request or a notification; target = the method that implements the interface's `Handle` (explicit, inherited and overloaded implementations included). | request type → handler method | `framework_derived` |
| `MapsTo` | EF Core maps an entity type through a declared or inherited `DbSet`, a configuration or a model builder call. | context, property or configuration → entity type | `framework_derived` |
| `TestedBy` | A test method covers a production type; the test reaches the type through its body, the helpers of the test assembly and shared solution test helper projects, its class constructor, initializers, setup methods, fixtures (`IClassFixture`/`ICollectionFixture`) and data sources (`MemberData`, `ClassData`, `TestCaseSource`, `DynamicData`). It also reaches setup in its assembly through NUnit `SetUpFixture` in its namespace or a containing namespace, MSTest `AssemblyInitialize` and `GlobalTestInitialize`, xUnit v3 `AssemblyFixture`, and TUnit `Before(Assembly)`, `Before(TestSession)` and `BeforeEvery(Test\|Class\|Assembly)`. A global NUnit fixture applies to the full assembly. Discovery hooks and teardown are outside the reach walk. A test that reaches a `WebApplicationFactory<TEntryPoint>`, or a type derived from it, also covers `TEntryPoint`. Code that the test reaches only through an HTTP request is not linked (declared boundary `http_pipeline_tests`). A property or event reached through a read or write follows only the accessor direction the operation records: getter for a read, setter for a write, both for compound access, and event add or remove for subscription or removal. Each accessor keeps its own best grade and a stronger path revisits that accessor without upgrading its sibling; initializer traversal stays separate. A property data provider follows only its getter, field and method providers keep their existing reach, and a provider dependency still emits `References` from the test. A method-group or delegate target follows the referenced helper body with the weaker grade. One edge per production type and test keeps the strongest grade found, independent of discovery order. | production type → test method | `framework_derived` for nonconstructor calls, reads and writes from test execution through ordinary helpers and the proven web factory entry link; `convention` for type-only references, constructions, constructor calls, mock mentions, method groups alone and paths through setup, fixtures, initializers or test data |
| `ReflectionTypeRef` | A `typeof(T)` names a type. | owner → type | `compiler_proved` |
| `ReflectionMemberRef` | The compiler's name operation (`INameOfOperation`) names a type or a member. An overloaded member name names every overload in the compiler member group for it. Each field, property or event of its receiver chain is named too. A call to a user method named `nameof` is an ordinary call: it produces `Calls` and keeps the argument's `Reads`/`Writes`, with no `ReflectionMemberRef`. | owner → type or member | `compiler_proved` |
| `ReflectionNameCandidate` | A string literal is the name argument of a runtime or framework name-binding API, and it equals a declared name of the member kind of that API in its scope: the known type and its base types (see [TRUST_KERNEL.md](../notes/TRUST_KERNEL.md)). A non-empty constant controller name selects MVC-discovered controllers with that name (public top-level non-generic non-abstract classes with `[Controller]` or the `Controller` suffix, honoring inherited `[Controller]` and `[NonController]`; class name without the suffix, case ignored) and their base chains. A missing controller argument, a constant `null`, or an empty string `""` uses the current controller context: a concrete MVC-discovered controller selects itself; an abstract `ControllerBase` subclass context selects its MVC-discovered descendants, and an empty eligible set there produces no candidate; an abstract plain base type with no framework base class selects its MVC-discovered descendants when it has at least one. The action search walks each selected controller's base chain for inherited actions, including actions declared on a plain base itself. A plain type with no MVC-discovered descendant and no `ControllerBase` ancestry is not a known controller context and keeps the unknown-context rule below. An explicit receiver typed as `Controller` or `ControllerBase`, a non-constant controller argument, or an unknown current controller and current controller context select every MVC-discovered controller and its base chain. The MVC action methods `RedirectToAction`, `CreatedAtAction` and `AcceptedAtAction` are sinks only when the bound method's original declaration or override chain is the framework `ControllerBase`/`Controller` API; a locally hidden method with the same name is not a sink. A framework override maps each action and controller route argument by its parameter position on the matched framework declaration, so renamed override parameters keep both roles, and route-values overloads stay distinct from controller-name overloads. A `PropertyChangedEventArgs` name binds from the bound constructor operation, whether the creation is explicit or target-typed and whether the argument is positional or named; property-only matching applies on the owner hierarchy. EF Core `Include` on `IQueryable<TEntity>` uses the constructed method's entity in static and reduced calls, cross-checked against the source argument's queryable entity; a string include without a named entity selects no candidate. | owner → candidate member or type | `name_candidate` |
| `ReflectionTargetUnknown` | Code calls a runtime name-binding API whose target is unknown at compile time. `Activator.CreateInstance` has a known target when the type argument is a named type or when a `Type` parameter gets a `typeof` argument with a bound named type. | owner → owner | `runtime_unknown` |

## 5. Read Path (Handlers)

Handlers consume persisted facts through `SqliteIndexStore` and related store
interfaces. They do not re-run Roslyn analysis, except `--mode=status
--solution=` (CLI) and MCP `lurp_status` with `full:true`, which load the
workspace through MSBuild to compare it against the stored snapshot.

Each CLI mode has its handler in `src/Handlers`, except `serve` (`McpServeHandler` in
`src/Mcp`). `Program.ModeRegistry` maps each mode to its handler, and
[CLI_REFERENCE.md](CLI_REFERENCE.md#modes) lists the modes. MCP surface (`--mode=serve`):
<!-- generated:mcp-tools:read -->16 read tools (`lurp_context`, `lurp_get_source`, `lurp_outline`, `lurp_navigate`, `lurp_search`, `lurp_impact`, `lurp_diff`, `lurp_get_symbol`, `lurp_get_annotations`, `lurp_diagnostics`, `lurp_grep`, `lurp_status`, `lurp_timings`, `lurp_refresh`, `lurp_dead_candidates`, `lurp_query`)<!-- /generated:mcp-tools:read --> over stdio;
`--enable-write-tools` additionally registers
<!-- generated:mcp-tools:write -->`lurp_index` and `lurp_retract_annotation`<!-- /generated:mcp-tools:write --> (write),
which start a background (re-)index or a retraction through a separate writer connection (see
[CLI_REFERENCE.md](CLI_REFERENCE.md#mcp-server---modeserve)).

Read commands compare the database schema version with `MigrationRunner.LatestVersion`,
the highest migration number; see
[Schema version of the database](CLI_REFERENCE.md#schema-version-of-the-database)
for the refusal and migration rules.

`--mode=query` answers an anchor's spans and its relation facets through
`GraphQueryEngine`, which runs one `ReachabilityWalk` per direction over one
shared `TraversalGraph` and reads displayed sites through
`EdgeSiteSelection.Read`.

### 5.1 Impact reachability

`ImpactReachability` answers "what can this change reach?". It runs a
level-by-level BFS from the anchor's depth-zero seeds with visits keyed by
symbol, access mode, dispatch arrival and dispatch continuation, so a property
or event can be reached once per access mode, a dispatch-only arrival stays
distinct from an ordinary one, and a blocked arrival at a dispatch member does
not discard a longer eligible arrival at the same member. Downstream, the
continuation is the access that reached the dispatch member (its source, target
and the set of access kinds that support it), and a mapping is taken when any
support permits it; upstream, it is the pending implementation and the grades
of the mappings crossed to reach the dispatch member. A `MayDispatchTo` hop
that follows an access is taken only when that access supports it (see the
evidence ladder below); a hop with no access claim, such as a lookup that starts
at the dispatch member itself, is taken as before. The seeds are the anchor plus the members
of a type anchor — upstream always, and downstream when `Declares` is excluded —
and the accessors of a property or event anchor in both directions; a selected
incoming `Declares` edge on the type itself still counts as an ordinary hop to
its container. Accessor inheritance follows one role table: a getter or raise accessor takes
`Reads` edges from its property or event, a setter, init, add or remove accessor takes
`Writes`, and every accessor also takes reflection edges that name its member. A dispatch
marker never inherits, so a write through a virtual property does not reach its getter.
The database stores event subscription as `Writes` without distinguishing add from remove, so
both accessors take `Writes` conservatively. For each reached symbol it records the
depth, one witness path, a shortest-path count (the number of shortest symbol routes;
parallel edges between two symbols count once, saturating at `long.MaxValue`)
and a frontier flag. Edges are sorted by neighbor ID, kind,
provenance and source location before expansion, and each level is expanded in
symbol-ID order, so the witness paths and the output are the same on every run.
`--mode=impact`, `lurp_impact` and the capsule paths use this trace.

## 6. Context Capsules

A context capsule is a bounded, evidence-backed package of relevant code
assembled for an agent task. Built by `ContextAssembler` with tier builders
and enforced by `CapsuleBudgetEnforcer`. With generated evidence excluded
(the capsule default), generated-only symbols and generated sites are
filtered before traversal, in both path directions and in the caller and
test tiers: a generated caller cannot bridge to a handwritten one, and
generated seeds, accessor bridges, dispatch markers and witness types do
not count. A symbol with both generated and handwritten declarations stays,
as do unknown external and route nodes. Structural ownership, the other
tiers' own policies and the scoped uncertainty evidence keep their own
visibility rules, and candidate materialization stays as the final guard for
those tiers; `direct_callees` uses the same visible edges as the walk.

| Intent | Tier priority order (highest to lowest) |
|---|---|
| `inspect` (default) | `contracts`, `direct_callees`, `direct_callers`, `registered_implementations`, `relevant_tests`, `second_degree_context`, `surrounding_source` |
| `modify` | `contracts`, `direct_callers`, `registered_implementations`, `relevant_tests`, `direct_callees`, `second_degree_context`, `surrounding_source` |
| `diagnose` | `direct_callers`, `registered_implementations`, `contracts`, `direct_callees`, `relevant_tests`, `second_degree_context`, `surrounding_source` |

For a type anchor, `relevant_tests` and `surrounding_source` swap positions wherever the intent placed them.

A capsule delivers each piece of source once: `affected_public_surfaces` holds references, and `surrounding_source` leaves out the siblings that the anchor source already holds. The rules are in [Source appears once](CLI_REFERENCE.md#source-appears-once).

Trim order (first dropped to last dropped): incoming paths are bounded to their first three whole paths, then outgoing paths to their first three, then `semantic_causes` to ten, checking the fit after each bound and stopping at the first fit; tier-item source is then capped at 800 characters one item at a time from the lowest-priority tier up, tail item first, again checking the fit after each cap; then `inclusion_reasons` (except `omitted_tiers_*`), `affected_public_surfaces`, `likely_change_sites`, `completeness` (detail first as `summarized`, then whole section as `budget_exhausted`), `constraints`, `topology`, `semantic_causes`, `outgoing_paths`, `incoming_paths`, `suggested_verification` (tail entries first), and discretionary `uncertainties` items (largest group first, ties in group order; group headers and full counts are never trimmed, and a leading `location_gap` item is never trimmed); then tier items drop one tail item at a time from the lowest-priority tier up; then `anchor` (source bounded to fit, or `budget_exhausted` when residual content still exceeds the budget). Dependent content is finalized before every fit check: constraints, warnings and verification suggestions are recomputed for the surviving scope when a cut changes membership, public-surface references are rebuilt from surviving holders, and the recovery reason is restamped and counted. When only mandatory framing, the recovery reason, an unresolved explanation and required gap evidence remain, the estimate reports that irreducible floor honestly instead of claiming the budget.

Incoming and outgoing capsule paths use the default impact filter, which excludes
`Declares`, `Contains` and `TestedBy`. The caller and test tiers share the same
upstream walk from the anchor and its effective members. Framework entry points
are ordinary hops in that walk: traversal continues past a `Handles` or
`RoutesTo` source, and a dispatch source is coverage for test discovery, never
a caller item itself. The walk advances only to the depth the tier being built
asks for: `direct_callers` stops at depth one at any hop limit,
`second_degree_context` stops at the hop limit, and `relevant_tests` uses the
full limit. One walk is kept for the capsule or tier page and resumed in any
build order without replaying completed levels, so each reached symbol is
expanded once. The hop kinds, dispatch hops, route sources
and tier ordering are in
[Paths, topology and tier order](CLI_REFERENCE.md#paths-topology-and-tier-order).
An empty tier is checked for binding loss in the anchor documents for contracts,
direct callees and surrounding source, and in the anchor project and its transitive
dependents for callers, tests, registrations and affected public surfaces; see
[Reading omitted_tiers](CLI_REFERENCE.md#reading-omitted_tiers).

The contracts tier shows proved interface members implemented by the anchor
or its effective members. The registration tier uses the other runtime evidence.

Affected public surfaces and the dead-candidate ladder use the same access
rules. Every symbol uses effective access, which intersects declared access with
every containing type, and falls back to declared access only when effective
access is unavailable. Internal and private protected symbols need a friend grant
to an assembly outside the snapshot. Capsule assembly builds the surfaces from
the retained anchor, contracts, direct callers and registered implementations,
and the budget pass rebuilds each reference from the surviving holders whenever
a feeder tier loses items: a reference moves to another retained tier that
holds the same symbol, or drops when none does. A feeder cut, or dropping the
section itself, records `budget_exhausted` even when some references remain;
bounding item source alone does not, because the IDs survive. An empty section
with no cut is `unresolved` when friend or binding facts are missing and
`empty` otherwise.

Constraints apply to the anchor, its containing types, emitted items and
the endpoints of emitted hops. The budget pass removes constraints when it
removes their last in-scope occurrence. MediatR warnings use the final
scope. A wrapper pattern also qualifies if a `Handles` edge touches the
effective anchor scope or a surviving item carries that edge kind.

Budgeting: `--content-budget` bounds UTF-8 bytes of the compact serialized
capsule, including its framing, measured once per decision with
`ContextCapsuleJson.Serialize` and `PageByteCap.Utf8Bytes`. Tier selection and
the enforcer compare the same serialized capsule against the budget; the
non-tier reserve is R = min(B/4, 1500) bytes. The reserve R is also a shared
hard ceiling of R additional serialized bytes for `uncertainties` and
`suggested_verification` together: half each to start (the odd byte to
warnings), unused space to warnings first and then to verification. Each cut
list records one `budget_exhausted` entry. The byte unit replaces the former
character-based token estimate, which divided counted characters by three; the
divisor 3 came from measurements on eNoteV2 capsules (whole file, characters
per token): OpenAI `o200k_base` 3.82–4.02, OpenAI `cl100k_base` 3.86–4.08,
DeepSeek V4.1-Flash 3.17–3.51. Claude was not measured. 3 sits below every
measured value, so the old estimate erred large for sizing a context window;
multiply an old `content_budget` by three to migrate.`uncertainties` is a list of kind
groups `{kind, count, items}` in the detector's collector order: every group
with at least one uncertainty keeps its header and full `count`, while a cut
drops items from the end of the largest group first (ties in group order) and
never drops a group header. A gap capsule retains its one `location_gap`
warning item even below that floor, and its `topology` is
`null` because no topology walk ran; the field stays present. Over the budget, the capsule
stops at the first cut that fits: it bounds incoming paths to their first three
whole paths, then outgoing paths likewise, then semantic causes to ten
(`summarized`), never cutting a path, and leaves later sections untouched once
a bound fits; tiers are included in
priority order (greedy-prefix) until the budget is exhausted; omitted tiers
are reported with reason (`budget_exhausted`, `empty`, `unresolved`,
`depth_bounded`, `summarized`, `unmodeled_construct`). A tier cut to a greedy
prefix stays `budget_exhausted` when the source of a kept item is also
truncated at the per-item cap. `unmodeled_construct` is used by the
registered-implementations tier when an unmodeled registration form exists.
`depth_bounded` is used by the second-degree tier when the hop limit is below
two. The tier is not examined then, so the reason is neither a proved absence
nor a binding loss.
Individual tiers can be fetched on their own. The capsule's recovery reason
states this in surface-neutral terms (an omitted tier, this anchor,
`next_cursor`); CLI flags appear only in CLI output, and non-tier sections
name a larger content budget as their recovery — dropped sections as dropped,
and sections only shortened (bounded paths, causes cut to ten, a cut anchor)
as shortened. The recovery reason is charged before each fit check, including
the last anchor cut. Source cuts keep surrogate
pairs whole, and the truncation marker counts inside the per-item cap and
inside the anchor allowance.

Every capsule records its origin at the top level (`snapshot_id`,
`tool_version`, `output_schema_version`) and is written atomically, so a
capsule found on disk can be checked against `status` and never shows a
partial write. `UncertaintyDetector` fills `suggested_verification` and
`uncertainties` before the final budget pass, so both are measured (empty
containers included) and bounded inside the reserve; in the trim pass
`suggested_verification` trims from its end and uncertainty items drop from
the largest group first (never a group header, and never a leading
`location_gap` item), and a cut that changes membership rebuilds both lists
from the entries eligible for the surviving scope, capped at the item counts
shown before the cut and re-bounded inside the same shared reserve, without
restoring items already removed — so a warning whose count, projects or
symbol group changed replaces its stale form instead of disappearing. `suggested_verification` groups distinct covering tests by unambiguous
indexed project path: one test keeps its exact filter, one class keeps its
class filter, and several classes keep one project command that names the
project and the distinct test count; unknown or conflicting paths fall back
to grouping by assembly and class with the indexed solution.
Binding-incompleteness warnings cover document rows
inside the retained capsule scope and project-wide rows (no document) for
each project whose stored document list contains a retained document. A
file linked into several projects warns for each owner. Names from matched
document rows also carry a project's project-wide rows when no stored
document list exists. A project with no retained document contributes no
warning.

### 6.1 Declared boundaries

Construct classes Lurp does not model are registered in
`src/Workspace/DeclaredBoundaries.cs`. New unmodeled construct → add a registry
entry, not a new extractor.

<!-- generated:declared-boundaries -->
| Id | Description |
|---|---|
| `di_hosted_service` | Hosted-service registration form AddHostedService<T> is not fully modeled: the concrete type is resolved but the runtime activation semantics of the hosted-service lifecycle are not captured. |
| `di_options` | Options-pattern registration Configure<T>/AddOptions<T> is not fully modeled: the options type is resolved but the configuration-binding semantics are not captured. |
| `di_external_extension` | An external IServiceCollection extension method was detected but could not be analyzed: the method lives outside the solution so its registration semantics are unknown. |
| `masstransit_consumer` | MassTransit consumer registration is not modeled: no adapter exists to emit consumer-wiring edges for AddConsumer or endpoint configuration. |
| `ef_convention` | The index does not model all EF Core conventions. EF Core can use fields, properties and property accessors of an EF-mapped entity or a base class of one by reflection. Instance constructors must belong to the entity type itself or to an EF mapping source type. Configuration assembly scans are modeled only for typeof(T).Assembly, Assembly.GetExecutingAssembly(), or the context's GetType().Assembly, with an omitted or null predicate. |
| `shape_similarity` | Semantic sibling similarity is not modeled: consistency audits requiring comparison against 'similar' implementations are unsupported. Use the proved neighborhood instead — implementations of a shared interface, shared base types and overrides, callers/callees, and containing-declaration siblings. |
| `mediatr_stream_handler` | Legacy MediatR stream handler annotation: the implementing type was detected but no Handles edge was emitted. |
| `mediatr_pipeline_behavior` | MediatR pipeline behavior (IPipelineBehavior) is not modeled: the implementing type was detected but no edge was emitted. Pipeline behaviors affect all requests passing through the pipeline. |
| `mediatr_exception_handler` | MediatR exception handler (IRequestExceptionHandler) is not modeled: the implementing type was detected but no edge was emitted. |
| `mediatr_pre_post_processor` | MediatR pre/post processor (IRequestPreProcessor or IRequestPostProcessor) is not modeled: the implementing type was detected but no edge was emitted. |
| `source_generators` | Source generators run, and their output is indexed as generated documents. Generator diagnostics, including generator failures (CS8784, CS8785), are not stored: Roslyn 5.12 exposes them only through a non-public workspace API. A failed generator can show as `compiler_error` binding incompleteness in user code that uses its missing output. An analyzer or generator assembly that the hosted Roslyn does not load is reported as a warning and as `analyzer_load_failed` binding incompleteness for its project. A compile item that an MSBuild target wrote into the project's intermediate directory is indexed as a generated document. A compile item under `bin/`, or under `obj/` outside the intermediate directory, is excluded and counted as `excluded_document` binding incompleteness. The mapping from generated code back to its input (for example `#line` directives) is not modeled. |
| `razor_blazor` | Generated C# from the Razor source generator is indexed as generated documents. `.razor` and `.cshtml` source and the mapping from generated code back to markup are not modeled. |
| `minimal_api_endpoints` | Minimal API routes are modeled for Map, MapGet, MapPost, MapPut, MapDelete, MapPatch, MapMethods and MapFallback with MapGroup prefixes. Lurp reads constants, static readonly field initializers, single-assignment locals, and the arguments of statically bound solution methods and the group prefixes returned by them. A route part that it cannot read is the segment `?`. No route is recorded when the handler is a delegate value that Lurp cannot resolve, or when the registration is reached only through a virtual or interface call, a delegate or reflection. Lurp records the route of the bound call, not the route that a source-generator interceptor registers. Filters added with AddEndpointFilter<T> are modeled; filter instances, filter delegates and filter factories are not. |
| `aspnetcore_other_endpoints` | SignalR hubs (MapHub), gRPC services (MapGrpcService), health checks (MapHealthChecks), Razor Pages, static assets, other library endpoint extensions, and conventional controller routes (MapControllerRoute) are not modeled: no RoutesTo edge is recorded for them. |
| `http_pipeline_tests` | A test that starts the app through `WebApplicationFactory<TEntryPoint>`, or a type derived from it, gets a `TestedBy` edge from `TEntryPoint`. Assembly setup and namespace setup can also start the factory. Handlers, controllers and services that the test reaches only through an HTTP request get no `TestedBy` edge from it: a request URL does not bind statically to its handler. |
| `multi_target_union` | Multi-target projects are indexed as one union snapshot over every declared target framework: the declared TFM list is recorded per project, and declarations and symbols from all target frameworks are stored together in one snapshot. The index does not record which target framework a declaration came from, so a construct present in only one target framework cannot be told apart by a consumer from one present in all of them. |
| `non_csharp_projects` | F# and VB projects are out of scope: MSBuildWorkspace skips non-C# languages and the skip is reported as a warning, so symbols and relationships declared in those projects are absent from the graph. |
| `intermediate_redirect_not_applied` | A project's build files set the intermediate output path after Lurp's redirect (or assign CustomBeforeMicrosoftCommonTargets in the project file), so its design-time build files are written under its own obj/ directory in the target tree. The project's own build hooks do take effect; the indexed compilation is not affected. |
| `static_abstract_dispatch` | Static-abstract interface dispatch is not modeled as a direct edge to the implementation: a generic method constrained to an interface with a static abstract member is extracted as a Calls edge to the interface member, but the implementing type selected at dispatch time is not emitted as a relation. |
<!-- /generated:declared-boundaries -->

## 7. Glossary

| Term | Meaning |
|---|---|
| **snapshot** | One immutable view of a solution; content-addressed |
| **generated document** | A source generator's C# output. It has `origin = generator` and a stable document ID under `~generated` in its project directory. A compile item that an MSBuild target wrote into the project's intermediate directory has `origin = source` and the ID `~generated/<project>/msbuild/obj/<path in the intermediate directory>` in its project directory. A physical compile item that matches a generated-code pattern has `origin = source`. |
| **capsule** | Token-bounded neighborhood assembled for an agent task |
| **tier** | A category within a capsule; may be `budget_exhausted` |
| **evidence / provenance** | The 6-level ladder (`compiler_proved` → `runtime_unknown`) |
| **adapter** | Framework-mediated edge emitter (ASP.NET, DI, MediatR, …) |
| **freshness** | Snapshot state (`fresh`/`stale`/`unknown`); `status --json` also reports a `completeness` block with `binding_incompleteness` / `binding_incompleteness_summary` / `binding_incompleteness_total`; the `occurrence_count` of a row is the number of distinct binding sites (document, node span, reason) |

## 8. Non-Negotiable Design Rules

1. **Read-only relationship to source**: may read, index, report consequences; must not apply fixes. Lurp loads projects through MSBuild design-time builds, but redirects their intermediates and their `OutputPath` out of the target tree through the `CustomAfterMicrosoftCommonProps` global property on `MSBuildWorkspace`, so an index run does not create or change `bin/` or `obj/` files in the target tree. `<path hash>` is MSBuild's `StableStringHash` of the project file path, so two projects with one name do not share a folder. The solution's own `CustomBeforeMicrosoftCommonTargets` hook still runs; Lurp replaces a solution's `CustomAfterMicrosoftCommonProps` value, and this replacement produces no warning. A project that moves its own intermediate path or assigns that hook in its project file is reported with a warning (declared boundary `intermediate_redirect_not_applied`) and keeps its files in its own `obj/`. MSBuild reads the evaluated `ProjectAssetsFile` from `obj/`, `artifacts/obj/<project>/`, or a custom location. [What Lurp writes](../SECURITY.md#what-lurp-writes) lists the cache, lock and database paths; the only other location Lurp writes is any explicit `--output-dir=`/`--output-json=` path the caller names.
2. **C#/.NET specialization**: remain Roslyn-native; do not weaken the semantic model for multiple languages.
3. **Fact before interpretation**: record `implements MediatR.IRequest<T>`, not "query" as compiler-proved business intent.
4. **Unknown is a valid result**: make each blind spot the strongest honest form available.
5. **Schema stability**: every field is a contract. Renaming or removing a field of the CLI or MCP output requires a `CliMcpContractVersion` bump, and a capsule field also an `OutputSchemaVersion` bump ([VERSIONING.md](../VERSIONING.md)). A change of a stored shape requires a schema migration.
6. **Roslyn boundary**: Roslyn analysis belongs in `src/Workspace/`, `src/Adapters/`, `src/Shared/` and `src/Helpers/`, plus the MSBuild workspace load in `status`. Never in `src/Storage/`.

## 9. What Not to Build

Not a UI, not multi-language, not autonomous editing, not LLM summaries, not
architecture scoring, not change simulation. The indexer is the map and
retrieval system, not the hand changing the code.
