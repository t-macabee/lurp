# Lurp 4.3.0

Run a full index after the upgrade. The full index stores source generator output and records that the snapshot includes generated trees.

## Breaking changes (CLI/MCP contract version 10)

### CLI navigate returns a null target

`--mode=navigate` now writes its JSON payload with `target: null` and exits 0
when no indexed declaration contains the line. Before, the CLI wrote
`ERROR: No indexed declaration contains <file>:<line> in snapshot '<id>'.` and
exited 1, while `lurp_navigate` returned `target: null` as success for the same
request. Both surfaces now have one contract. A document that is not in the
snapshot is still an error on both surfaces. A script that reads the exit code to
detect a line without a declaration must read `target` instead.

## NuGet restore assets

Lurp resolves NuGet references in solutions that use the MSBuild artifacts
layout. The restore check uses the evaluated `ProjectAssetsFile` for each
project file. The timings table reports this check as `restore_gate`.

## Roslyn 5.12 and analyzers that do not load

Lurp now hosts Roslyn 5.12. Roslyn 5.6 did not load the Razor source generator of
SDK 10.0.404, because that generator references a newer compiler (5.9). Razor
component types are now indexed, and the false compiler errors for them are gone.
Analyzer diagnostics can change, because Lurp now loads the SDK analyzers that
reference the newer compiler.

When the hosted Roslyn does not load an analyzer or generator assembly, the index
run writes one warning for each assembly and project. The snapshot records one
`analyzer_load_failed` binding-incompleteness row for each such project, with the
number of assemblies as its count. An analyzer reference whose file does not exist
gets the same warning, with the reason `Unresolved: file not found at '<path>'`, and
counts in the same row. `analyzer_load_failed` is an unobservable reason:
dead-candidates reports each candidate of that project as `unresolved`, reason
`binding_incompleteness`, and capsule tiers that depend on the project are
`unresolved`.

## Workspace load messages

The index run printed each MSBuild error and each MSBuild warning of the workspace
load under the heading `WARNING: workspace load reported N failure-level
diagnostic(s):`. Roslyn reports both with the same kind and without the MSBuild
code, so Lurp cannot tell an error from a warning. The heading is now
`WARNING: the workspace load reported N error(s) or warning(s):`, and each item is
one `  - <message>` line. A warning does not stop the index.

## Source generator output

Lurp indexes C# source that Roslyn source generators produce. Generated documents have stable IDs. Use `--include-generated` to show generated declarations in queries that support this option.

Lurp records both parts of partial members and gives each file-local symbol an ID that includes its declaring document. When the compiler resolves an interceptor, Lurp records a call edge to the interceptor and keeps the edge to the bound method.

## MSBuild-written compile items

Lurp now indexes a compile item that an MSBuild target writes into the project's
intermediate directory, for example `AssemblyInfo.cs`, `GlobalUsings.g.cs`, gRPC
`Grpc.Tools` output and Aspire `*.ProjectMetadata.g.cs`. Before, Lurp excluded these
items, because the intermediate directory is under `obj/`. Edges to their types were
dropped and counted as `other`.

Each such item is a generated document (`is_generated` is true, `origin` is `source`).
Its ID is `<project dir>/~generated/<project>/msbuild/obj/<path in the intermediate directory>`,
so it does not hold the cache path. Default reads hide these documents; use
`--include-generated` to show them. Every snapshot ID changes, because each project
has an `AssemblyInfo.cs` and a `GlobalUsings.g.cs`.

A compile item under `bin/`, or under `obj/` outside the intermediate directory, stays
excluded and counted in `excluded_document` rows.

The redirected intermediate folder of a project is now
`obj/<project>-<path hash>/<tfm>/` in the Lurp cache. Before, it was
`obj/<project>/<tfm>/`, so two projects with the same name in different folders
shared one folder and overwrote each other's MSBuild-written files.

Lurp identifies an intermediate item by its project and its full path. When two
projects compile the same intermediate file, each project now gets its own generated
document, and an edit of the file changes both documents in an incremental run.

Incremental indexing detects a changed intermediate item, also when no `.cs` file
changed (for example after an edit of a target or of a `.proto` file). The incremental
precheck tracks `.proto` files as build inputs. The full freshness check
(`status --solution=`) now compares every compile item of the loaded workspace,
including the intermediate items and the source files whose name or leading comment
marks them as generated. Only source-generator output is skipped. The cheap read
freshness check skips the intermediate items, because they have no file in the
repository.

Changed descriptions: the `diagnostics` flag `--include-generated` and the
`lurp_diagnostics` tool name these items. The declared boundary `source_generators`
states the rule.

## Additional files

An edit to an MSBuild `AdditionalFiles` input changes the configuration identity and forces a full rebuild. Analyzers and source generators can read these files.

## C# documentation mode

Lurp now uses the compiler's documentation mode for C# projects that do not
generate an XML documentation file. This makes the output of source generators
that read documentation comments match the build output. The documentation mode
is part of the snapshot's configuration identity. Compiler diagnostics follow the
same mode: `CS8019` ("Unnecessary using directive") now appears only when XML
documentation output is enabled (`GenerateDocumentationFile=true`).

## Minimal API routes

Lurp recognizes `MapGet`, `MapPost`, `MapPut`, `MapDelete`, `MapPatch`, `MapMethods`, `Map`, `MapFallback` and `MapGroup` registrations. Route IDs use `route://<METHOD> /<template>`. Lurp joins group prefixes and the endpoint pattern, and uses `?` for a part or verb it cannot read. A route points to a named handler or to solution callees of an anonymous handler. Its site is the mapping call or the outermost inlined helper call.

Lurp also reads a group prefix through a convention call that a C# 14 extension
block declares, for example `HasApiVersion` of Asp.Versioning. Before, such a call
lost the prefix: the route template began with `?`, and routes of different groups
with the same pattern and verb merged into one route node. The same rule applies
to the route methods themselves if a framework declares them in extension blocks.

Lurp records the construction and entry-point calls of endpoint filters. MVC activation now identifies the concrete controller when it inherits its actions. This can change `--include-public` dead-candidate results to `framework_convention`.

## Serializer-bound members

System.Text.Json and Newtonsoft.Json bind public members by convention, without an
attribute. Before, dead-candidates reported such members as `proved_dead`, for
example the setters of a type that only `JsonSerializer.Deserialize<T>` writes.

The Serialization adapter (`serialization-v5`) now reads the calls of known serializer
entry points: `JsonSerializer.Serialize*` and `Deserialize*`,
`JsonConvert.SerializeObject`, `DeserializeObject` and `PopulateObject`, the
`System.Net.Http.Json` `*FromJson*` and `*AsJson*` extensions, and ASP.NET Core
`HttpRequest.ReadFromJsonAsync` and `HttpResponse.WriteAsJsonAsync`. Each call writes a
`serialization_contract` annotation on each member that the serializer binds on a solution
type. The value is `implicit_read` for deserialization and `implicit_write` for
serialization.

- The bound type is the type argument, a `typeof` argument, or the static type of the
  value argument. `Nullable<T>`, arrays, dictionaries (value type) and generic
  collections (element type) unwrap to the inner type.
- A read binds public instance properties with a public setter. A write binds public
  instance properties with a public getter. Both bind public instance fields.
- The walk includes solution base types and the solution types of bound members.
- Static members, indexers and members that `[JsonIgnore]` always ignores are not bound.
- The annotation carries the document of the call, so an incremental run retires it when
  the call goes away.

Dead-candidates reports a bound member as `uncertain_dead` with reason
`serialization_convention`. Deserialization gives this verdict to the setter
or init accessor. Serialization gives it to the getter. A call through a
generic wrapper gives no fact when the bound type is a type parameter.

Changed descriptions: the dead-candidates ladder step (10) in the `dead-candidates`
mode and the `lurp_dead_candidates` tool, and the `serialization_convention`
uncertainty text.

## Constructor activation declared by the library

A library can construct a type that a generic method gets as a type argument, for
example `AddDocumentTransformer<T>()`, `AddHostedService<T>()` or
`Activator.CreateInstance<T>()`. No call in the solution names a constructor of
that type. Before, dead-candidates reported such a constructor as `proved_dead`.

Lurp reads activation markers on the type parameter. It reads the constructor flags
in `[DynamicallyAccessedMembers]` and the `new()` constraint. For a concrete solution
type argument, the call writes two kinds of `convention` edges:

- `Constructs` from the calling member to the type.
- `Calls` from the calling member to each explicit instance constructor that the
  marker covers. `PublicConstructors` covers all public constructors.
  `NonPublicConstructors` covers all non-public constructors. `All` covers both
  groups. `PublicParameterlessConstructor` and `new()` cover the public
  parameterless constructor.

The rule applies to external and solution generic methods alike. A generic method
without such a marker, for example `Enumerable.Empty<T>()`, writes no edge. Where an
adapter already writes the same edge with stronger provenance (ASP.NET Core
`UseMiddleware<T>`), the stronger edge stays. Dead-candidates reports such a
constructor as `uncertain_dead`, reason `framework_convention` (ladder step 9). Edge
counts, impact results and dead-candidate rows change for typed DI registrations,
hosted services, typed HTTP clients and similar calls.

Lurp also reads activation markers on `System.Type` parameters when the caller
passes `typeof` of a concrete solution type. `Activator.CreateInstance(typeof(T))`
for a concrete type `T` gives a `Constructs` edge to the type and a `Calls` edge
to its explicit public parameterless constructor. The overload with constructor
arguments marks all public constructors. The overloads with a `nonPublic` or
`bindingAttr` parameter declare both public and non-public constructors. Lurp uses
these flags to emit convention edges. An open generic operand uses the type
definition.

`Activator.CreateInstance` gives no `ReflectionTargetUnknown` fact when a named
type argument or a `typeof` argument with a bound named type fixes the target.
Calls with a type variable, a type parameter, an unbound generic operand or a
string type name still give that fact.

## MVC action-name candidates

MVC binds an action name in the controller that the controller route value names. A
call without a controller argument, for example `RedirectToAction("Index")`, takes
the controller that runs the call. Before, Lurp wrote a `ReflectionNameCandidate`
edge to the `Index` action of every controller in the project.

The Reflection extractor now scopes `RedirectToAction`, `CreatedAtAction`,
`AcceptedAtAction`, `IUrlHelper.Action` and `IHtmlHelper.ActionLink` by the
controller argument, which it finds by its parameter name (`controller` or
`controllerName`), not by its position:

- A non-empty constant controller name selects controllers with that name (the class
  name without the `Controller` suffix, case ignored) and their base types.
- A missing controller argument, a constant `null`, or an empty string `""` uses the
  current controller, its base types, and its derived controllers. The current
  controller comes from a receiver typed as an application controller or from the
  containing controller.
  In this case, an explicit receiver typed as `Controller` or `ControllerBase` selects
  every controller.
- A non-constant controller argument or an unknown current controller also selects
  every controller.

Fewer candidate edges remove `name_candidate` uncertainties and dead-candidate rows
on actions of other controllers.

## Tests that start the app through WebApplicationFactory

A test that starts the app through `WebApplicationFactory<TEntryPoint>` runs the
app's startup code, but no call in the test names it. Before, Lurp wrote no
`TestedBy` edge from `TEntryPoint` (for example `Program`) when the test reached
the factory through a subclass or through an `IClassFixture` of the factory.

The Test adapter (`test-v6`) now writes a `TestedBy` edge from `TEntryPoint` to the
test when a type that the test reaches (through its body, its helpers, its setup or
its fixtures) is, or derives from, `WebApplicationFactory<TEntryPoint>`, and
`TEntryPoint` is a solution type. Each call site keeps its own type argument, so two
factories with different entry points in one test project link different types.
`TestedBy` counts rise for the entry point of each such solution.

Handlers, controllers and services that a test reaches only through an HTTP request
get no `TestedBy` edge from it: a request URL does not bind statically to its
handler. The new declared boundary `http_pipeline_tests` states this limit.

The Test adapter also follows NUnit namespace and assembly setup, MSTest assembly
and global test initialization, xUnit v3 assembly fixtures and TUnit shared
execution hooks. A setup applies only to the tests of its own test framework. An
NUnit `SetUpFixture` applies to the tests in its namespace and in the namespaces
below it; a fixture outside any namespace applies to the full assembly. The Test
adapter records each test's dependency on its setup as a `References` edge, so a
setup edit refreshes the test's `TestedBy` edges. It now skips TUnit `TestDiscovery`
hooks when it walks test setup.

## Documentation corrections

The `get-source` mode and the `lurp_get_source` tool return the stored document
text. The index stores each document as UTF-8 without a byte order mark, so a byte
order mark in the file is not part of the output. The behavior did not change; the
docs now state it.

The `ReflectionMemberRef` row of the edge-kind table now says that a `nameof` can
name a type, for example `nameof(Order)`, and that the receiver chain adds only
fields, properties and events. The extractor always worked this way.

Changed descriptions: the `lurp_get_source` tool.

## Versions

| Component | 4.2.0 | 4.3.0 |
| --- | --- | --- |
| Tool | 4.2.0 | 4.3.0 |
| Database schema | v57 | v58 |
| Extractor | 1.15.0 | 1.16.0 |
| CLI/MCP contract | v9 | v10 |
| Output schema | v8 | v8 |
