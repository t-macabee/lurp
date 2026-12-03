# Lurp 4.3.0 (draft)

Run a full index after the upgrade. The full index stores source generator output and records that the snapshot includes generated trees.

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
number of assemblies as its count. `analyzer_load_failed` is an unobservable reason:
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

Lurp records the construction and entry-point calls of endpoint filters. MVC activation now identifies the concrete controller when it inherits its actions. This can change `--include-public` dead-candidate results to `framework_convention`.

## Versions

| Component | 4.2.0 | 4.3.0 |
| --- | --- | --- |
| Tool | 4.2.0 | 4.3.0 |
| Database schema | v57 | v58 |
| Extractor | 1.15.0 | 1.16.0 |
| CLI/MCP contract | v9 | v9 |
| Output schema | v8 | v8 |
