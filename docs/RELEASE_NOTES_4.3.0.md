# Lurp 4.3.0 (draft)

Run a full index after the upgrade. The full index stores source generator output and records that the snapshot includes generated trees.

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

## Versions

| Component | 4.2.0 | 4.3.0 |
| --- | --- | --- |
| Tool | 4.2.0 | 4.3.0 |
| Database schema | v57 | v58 |
| Extractor | 1.15.0 | 1.16.0 |
| CLI/MCP contract | v9 | v9 |
| Output schema | v8 | v8 |
