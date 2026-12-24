# Ground-truth fixtures

Committed, indexable source corpora for the ground-truth tests. Consumers:
`TargetTreeIntegrityTests` checks that the CLI and MCP surface leave the
`CallShapes` tree unchanged. `GroundTruthGoldenTests` (Oracle C) compares the
extractor output on `CallShapes` and `CrossProject` with their complete goldens
as exact sets. `GroundTruthOracleBTests` (Oracle B) checks Roslyn callers on
the same two corpora. It checks ordinary methods, constructors, operators,
conversions, explicit interface implementations, property accessors, and the
add and remove accessors of every source event. It sets aside dynamic calls and
callers whose bound target is outside the solution. For a `using` site, this
check uses the member that implements `IDisposable.Dispose` on the static type
of the resource. The recall gate samples the source methods Roslyn declares
in scope. A sampled method with no declaration in the index is a miss.
`CrossProjectBoundaryTests` runs the VB boundary test against `NonCSharp`.
`ExtractorVersionGateTests` extracts `CallShapes`,
`CrossProject` and `ExtractorGate`. `OutputContractSnapshotTests` compares the
CLI output shape on `CallShapes`; `FrameworkFactTests` and `AdapterGateOutputTests`
run against these corpora.

Restore a solution before an MSBuildWorkspace consumer loads it; no `obj/` assets
are committed. Index output belongs outside the fixture tree.

## Layout

- `CallShapes/` — Fixture 1: two projects (`CallShapes.Core` declares every
  target, `CallShapes.App` contains every call shape and the top-level
  statements), net10.0, ASP.NET Core shared framework referenced for the DI and
  minimal-API shapes.
- `CallShapes/call-shapes.golden.json` — Oracle C for Fixture 1. The list is
  complete: it holds every fact of the kinds in `compared_kinds` (`Calls`,
  `Constructs`, `MethodGroupRef`, `Reads`, `Writes`, `References`) whose source
  and target are both declared in the fixture. `GroundTruthGoldenTests` compares
  the extractor output in that scope with the list as an exact set. Each fact is
  `source` / `kind` / `target` in Roslyn documentation-comment id form, with a
  one-line reason and a `basis`: the evidence that makes the fact true without
  the extractor. `basis_values` defines each basis. The golden is independent of
  the extractor only through this field. A fact with `pending` is true, but the
  extractor does not write it yet; the test requires it to be absent. `mapping`
  states the rules; `excluded` lists the constructs that stay behind a
  `DeclaredBoundaries` id; `notes` records details of single shapes.
- `CrossProject/` — Fixture 2: `CrossProject.Lib` multi-targets
  `net9.0;net10.0` with `InternalsVisibleTo("CrossProject.App")`, a partial type
  across two files, generics across assemblies, `#if NET9_0` / `#if NET10_0`
  members; `CrossProject.App` consumes public, internal, generic, nested and
  partial members; `VbLib` is a Visual Basic project.
- `CrossProject/CrossProject.slnx` — the full Fixture 2 solution (C# + VB).
- `CrossProject/CrossProject.CSharp.slnx` — C#-only copy of Fixture 2.
- `CrossProject/cross-project.golden.json` — Oracle C for Fixture 2, in the
  same form and with the same rules as the CallShapes golden. Its facts are the
  union over the net9.0 and net10.0 compilations.
- `NonCSharp/NonCSharp.slnx` — one C# project plus the VB project. A full index
  skips the VB project and prints the `non_csharp_projects` boundary warning.
  `CrossProjectBoundaryTests` runs this through the CLI.
- `ExtractorGate/` — Fixture 3: the corpus of the extractor version gate
  (`ExtractorVersionGateTests`). `ExtractorGate.App` holds one shape for
  each framework adapter (controller and `UseMiddleware` middleware, DI
  registration, options binding, typed HTTP client and Scrutor scan, MediatR
  request and stream handler, EF Core `DbContext` with a query filter and a
  context that inherits a generic `DbSet<T>`, `[JsonPropertyName]` and
  `[JsonConstructor]`) and for the `Hides` and `Reflection` extractors.
  It also has a hand-written partial event whose implementation
  `add` accessor calls a method.
  A Minimal API group maps `GET /items/{id}` to a lambda that calls
  `Calculator.Add`. The route uses an endpoint filter with an explicit
  constructor that takes `ILoggerFactory`.
  The configuration binder generates an interceptor for a `Get<T>()` call.
  The regex generator implements a `[GeneratedRegex]` partial method.
  `ExtractorGate.Tests` is an xUnit project for the test adapter with a
  `[MemberData]` theory. It references MediatR, EF Core, Scrutor and
  xUnit, so a restore needs those packages.
- `SourceGenerators/` contains the source-generator inputs. The Web project uses regex,
  logging, JSON, options validation, configuration binding, and public Program
  generators. It references Lib, which has a regex generator input for
  net9.0 and net10.0. Web also has partial accessors, two file-local helpers,
  and an additional file. The acceptance tests index a copy into SQLite.
  The oracle checks generated document IDs and source hashes against files that
  `dotnet build --no-restore -p:EmitCompilerGeneratedFiles=true` emits in the indexed tree.
- `SourceGeneratorSharedDirectory/` has two Web SDK projects in one directory.
  Each project has its own compile items and restore output. The acceptance
  test checks that each public Program output gets a distinct document ID.
- `SourceGeneratorDocumentation/` contains two net10.0 projects that use the
  ASP.NET Core OpenAPI generator. Both projects document the `Answer` method.
  `DocsOn` enables XML documentation output. `DocsOff` uses the compiler default.
  The compiler emits one OpenAPI documentation cache entry for `DocsOn` and zero
  for `DocsOff`.
- `MinimalApis/` has a `Web` project and an `Endpoints` library. It covers
  direct, grouped and cross-project endpoint registrations, endpoint filters
  and MVC routes. `MinimalApiRouteTests` indexes it and checks the expected
  routes. See [Minimal API routes](#minimal-api-routes).
- `MinimalApisFallback/` has two callers of `Leaf.MakeGroup` in `Endpoints`.
  The `Web` project calls one of them through `Facade`. `MinimalApiRouteTests`
  uses this fixture to check route widening. See
  [Minimal API routes](#minimal-api-routes).
- `Directory.Build.props` — turns analyzers and warnings-as-errors off for these
  projects only: the fixtures deliberately use instance members a consumer
  pattern requires, public fields, and other shapes the repo rule set flags.

## CallShapes shape map

| Shape | Owning member |
|---|---|
| Top-level statement, DI registration, minimal-API handler | `CallShapes/App/Program.cs` (`M:Program.{Main}$(System.String[])`) |
| Field / property initializer | `ShapeCallers.FieldInitializerValue`, `PropertyInitializerValue` |
| Expression-bodied property | `ShapeCallers.get_ExpressionBodiedProperty` |
| Constructor initializer (`: this(...)`) | `ShapeCallers.#ctor` |
| Base constructor (`: base(...)`) | `DerivedShape.#ctor` |
| Primary-constructor base arguments | `PrimaryShape.#ctor(System.Int32)` |
| Method group | `ShapeCallers.FromMethodGroup` |
| Event `+=` | `ShapeCallers.FromEventSubscription` |
| LINQ query lambda | `ShapeCallers.FromQueryLambda` |
| Local function | `ShapeCallers.FromLocalFunction` |
| Partial method (implementation part) | `ShapeCallers.OnShapePartial` |
| Operators: `+=`, unary `-`, implicit / explicit conversion | `ShapeCallers.FromOperators`, `FromUnaryOperator`, `FromImplicitConversion`, `FromExplicitConversion`, plus the operator bodies on `ShapeNumber` |
| `foreach` | `ShapeCallers.FromForeach` |
| `using` / `await` / deconstruction / collection initializer | `ShapeCallers.FromUsing`, `FromAwait`, `FromDeconstruction`, `FromCollectionInitializer` |
| Collection expression, `with`, attribute, omitted optional argument | `ShapeCallers.FromCollectionExpression`, `FromWith`, `FromAttribute`, `FromOmittedArgument` |
| Property pattern | `ShapeCallers.FromPropertyPattern` |
| `dynamic` | `ShapeCallers.FromDynamic` |
| Async iterator | `ShapeCallers.FromAsyncIterator` |
| Interpolated-string handler | `ShapeCallers.FromInterpolatedHandler`, `ShapeLogHandler` |
| Classic extension / C# 14 extension block | `ShapeTextExtensions.ClassicWordCount`, `BlockWordCount` |
| Explicit interface implementation, default interface member, static abstract member | `ShapeContractImpl`, `IShapeDefault.DefaultValue`, `ShapeFactoryUser.CreateShape``1` |
| Static constructor, finalizer, init accessor, accessor-bodied getter | `ShapeLifecycle` |
| `ref struct`, unsafe pointer | `ShapeRefStruct`, `ShapeUnsafe` |
| Records (including the `with` receiver) | `ShapeRecord` |
| `using` and `await using` targets: interface, explicit implementation, ref struct, `IAsyncDisposable`, inherited implementation, nullable reference, interface constraint, class constraint, a hiding `new Dispose()`, a public `Dispose()` next to an explicit implementation, `dynamic` | `ShapeUsingCallers` (resource types in `ShapeDisposables.cs`) |
| Access shapes: compound assignment, `??=`, tuple target, `ref` argument, `ref` local | `ShapeAccessCallers` (fields in `ShapeAccess.cs`) |
| Event accessor bodies | `ShapeEventHost` (`ShapeEventAccessors.cs`) |
| Recursive call (static and virtual) | `ShapeRecursion` |
| Nested type of a constructed generic type | `ShapeTypeUses.FromNestedGeneric` |
| User-defined `&&` and `\|\|` | `ShapeCallers.FromConditionalAnd`, `FromConditionalOr`, `ShapeTriState` |
| Spread element, collection expression of a type with `Add` | `ShapeImplicitCallers.FromSpread`, `SpreadField`, `FromCollectionAdd` |
| Inferred lambda parameter and return types | `ShapeCallers.FromInferredLambdaParameter`, `FromInferredLambdaReturn` |

The `SourceGenerators` corpus checks the C# output that Roslyn generates from
its inputs. The corpora have no Razor markup inputs.

## Minimal API routes

`MinimalApiRouteTests` covers both fixtures. Change the `"/before"` constant in
`Leaf.cs` to test project widening.

Both solutions restored on scratch copies with all NuGet sources disabled.
On a fresh copy of `MinimalApis`, run this command from the solution directory
with `LURP_MINIMAL_API_ROUTE` unset:

```sh
dotnet run --project Web -p:EnableRequestDelegateGenerator=false -- --lurp-endpoints
```

Each line gives the raw route template, HTTP methods, handler, and order,
separated by tabs. A `-` in the handler field means there is no method metadata.
The run produced 29 lines. `MinimalApiRouteTests.Routes` in
`tests/MinimalApiRouteTests.cs` holds the 29 expected routes.
`MinimalApiRouteTests.A1_RoutesMatchTheDesignAndRuntimeOracle` checks them
against the output of the command above.

`Handlers.SecondChoice` handled `GET /changing`. The `GET /raw` line had no
method metadata. Both `MapFallback` routes had order `2147483647`. All other
lines had order `0`.

## Measured while building the corpus (2026-10-03, local Release build)

Later changes fixed these defects. The golden `notes` keep the details
necessary for review.

- A VB project in the solution hard-failed a full index. Fixed: it is skipped
  with a boundary warning.
- The implementation part of a partial method was never walked. Fixed by
  `OperationShapeExtractor`.
- Operator declaration bodies were not walked. Fixed by `OperationShapeExtractor`.
- A C# 14 extension block call binds to a compiler-generated nested symbol and
  emitted no `ExtensionReceiver` edge. Fixed: `SymbolIdFactory` normalizes block
  extension members to the declared member.
A dynamic invocation produces `unsupported_syntax` binding-incompleteness rows
and no edge. A direct call to `CoreApi.DynamicTarget()` produces a `Calls` edge.
