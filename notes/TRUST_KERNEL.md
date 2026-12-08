# Trust Kernel: Implementation Status

**Status:** implementation-status reference. The architecture is documented in
`docs/ARCHITECTURE.md`; this file records the
evidence-backed status of implementation, verification, and known deviations.
There is no live task queue in this repository.

**Test-suite status:** the `tests/` tree was rebuilt after the Aug 2026
cleanup (commit `f1254fc`). All citations below name live tests or dated
historical figures. `DocReferenceTests` checks every cited name.

---

## Purpose

Records implementation status backed by git history and the targeted tests
cited below. Evidence cites git commits and named tests directly.

## Two numbering schemes in this folder: read this before touching either

- **T1–T12**: a flat, now-closed list from the original trust audit. All
  twelve items were implemented and validated at time of record: the evidence
  is inlined below. This list is not extended going forward: there is no T13.
- **order 1–13**: a completed historical implementation sequence. Orders 1–2
  were the final loose ends of T11 (root-detection fix and baseline run: see
  T11). Order 3 is the storage strategy decision. Orders 4–13 implement the
  architecture phases. Per-order planning artifacts are consolidated into this
  tracker; do not recreate a task queue from closed work.

## Where we are right now

| Order | Status | Evidence |
|---|---|---|
| 1: Fix benchmark root detection | Done | commit `452fdaa` |
| 2: Establish outcome-benchmark baseline | Done | commit `452fdaa`; baseline ran clean at time of record (removed with audit/simulate infra) |
| 3: Track A vs. Track B decision | Done | Track A chosen |
| 4: Document/snapshot identity | Done | commit `f550fee` (`ux_snapshot_documents` unique index, `document_versions` immutability trigger, D4/D5 negative tests) |
| 5: Declaration lookup and partial types | Done | commit `8199760`; partial-type + declaration-source coverage |
| 6: Fast-travel reads and lexical search | Done | `IDeclarationStore.NavigateToLocation`, persisted-span navigation, `SearchSourceStore.SearchSource` hardened by `994429c` |
| 7: Migrate dirty state, fingerprints, diagnostics, facts out of JSON | Done | SQLite-only; sole remaining `--output-json=` is a documented one-way export |
| 8: Facts-table decision | Done | Facts table rejected; attributes stay in `metadata_json` |
| 9 | Not applicable | Conditional on order 8; not approved |
| 10: Generated-code discovery | Done | The index previously excluded all generated files under `obj/`. D37 superseded this decision in 4.3.0. The index now includes source-generator output and intermediate compile items that MSBuild writes. |
| 11: Generated-code provenance | Done | Used existing plumbing; end-to-end `.g.cs` proof live in `GeneratedCodeProvenanceTests` |
| 12: Phase 9/10 gap audit | Done | Backlog in "Order 12 findings" below; four `SemanticDiffer` `SignatureFormat` characterization tests live |
| 13: Phase 9/10 implementation | Done | `OperationShapeExtractor` records resolved operators/casts as `Calls` (a syntax extractor did until P2-S03); covered by `GoldenEdgeTests` + parity tests |

## MCP Server Phase completion status

| MCP Phase | Description | Status | Evidence |
|---|---|---|---|
| 1 | Read surface (`lurp_context` via MCP) | ✅ COMPLETE | `McpServeHandler`, `ContextTool`, `tests/Mcp/McpContextTests.cs` |
| 2 | Full read parity (`search`, `find_symbol`, `get_source`, etc.) | ✅ COMPLETE | Dated: 13 tools on 2026-08-17. Current: 16 read tools; `lurp_index` and `lurp_retract_annotation` only with `--enable-write-tools` (see CLI_REFERENCE.md). `SearchTool`, `FindSymbolTool`, `GetSourceTool`, `GetSymbolTool`, `NavigateTool`, `ImpactTool`, `DiffTool`, `AnnotationsTool`, `TimingsTool` (`lurp_timings` parity with `--mode=timings --json`, `tests/Mcp/McpTimingsTests.cs`, `McpParityTests.Timings_Parity_WithCliJson`). MCP reads open read-only connections (`Mode=ReadOnly` plus `PRAGMA query_only=ON`, `src/Storage/SqliteIndexStore.cs:OpenReadOnly`); annotation *creation* remains CLI-only (`tests/Mcp/McpAnnotationsTests.Annotate_Gated_ReadOnly`), while retraction is available as `lurp_retract_annotation` when serve runs with `--enable-write-tools`. Stdio purity: `McpServeHandler` `ConsoleLoggerOptions.LogToStandardErrorThreshold = LogLevel.Trace` + `IOutputSink` plumbing, enforced by `tests/Mcp/McpStdioPurityTests.cs`. |
| 3 | Freshness contract (`lurp_status`, `lurp_refresh`, pin hardening) | ✅ COMPLETE | Commit `dfa3b6f`; `StatusTool`, `RefreshTool`, `McpSessionContext` pin logic, `tests/Mcp/McpStatusTests.cs`, `McpRefreshTests.cs`, `McpPinningTests.cs`. `--mode=serve` requires existing snapshot at startup, `McpSessionContext.Create` throws `ERROR: No snapshots found in the database` if `GetLatestSnapshotId()` is null; it does not bootstrap a fresh index |
| 4 | Push-button index (`lurp_index` with progress/cancel/refresh hookup) | ✅ COMPLETE | `McpIndexSessionState` (`src/Mcp/McpIndexSessionState.cs`), `IndexTool` (`src/Mcp/Tools/IndexTool.cs`) Option B (in-process `IndexRunner.RunAsync` + `IOutputSink` + `CancellationToken`), `McpServeHandler` wiring, `McpErrorMapper` `workspace_unreadable`/`restore_required` structured data, `tests/Mcp/McpIndexTests.cs`, manual validation per §4.11 of commit `175e52d` |

## Architecture Phase completion status

| Phase | Description | Status | Evidence |
|---|---|---|---|
| 1 | Product constitution and schema/version rules | ✅ Done | `VersionConstants`, `MigrationRunner.LatestVersion` |
| 2 | Workspace, snapshot, document, configuration identities | ✅ Done | Order 4 |
| 3 | SQLite storage boundary and migrations | ✅ Done | `SqliteIndexStore`, `MigrationRunner`; `SchemaMigrationRoundTripTests.cs` (`MigrationList_MatchesTheMigrationFiles_AndLatestVersionIsTheHighest`, `RoundTrip_AllMigrations_ProducesCurrentSchema`, `ForwardMigration_FromV1Schema_PreservesSeededData`) |
| 4 | Immutable document versions and source storage | ✅ Done | Order 4, T12 |
| 5 | Stable type/member identities and declaration spans | ✅ Done | Order 5 |
| 6 | Fast `get` and lexical `search` queries | ✅ Done | Order 6; live-verified (§C) `CourseService.CreateAsync` no longer throws `fts5: syntax error` (phrase-literal quoting), punctuation `"` `*` `:()` `<>` `.` all zero `SqliteException`, `Service` substring fallback 20, `Migrations` 17→21/35→46 with `include-generated` |
| 7 | Migrate dirty state, fingerprints, diagnostics, facts | ✅ Done | Order 7 |
| 8 | Typed member-level semantic edges | ✅ Done | Order 8 + Order 13 + G1–G7 |
| 9 | Polymorphism and dispatch candidates | ✅ Done | Order 12 + Order 13 + G3, G5, G6, G7 |
| 10 | Structured semantic snapshot diffs | ✅ Done | Order 12 + G1, G2; live-verified (§F) scratch `InstrumentTypeService.LurpDiffTestMethod` → `symbol_added` + `edge_added Declares` (8 changes, 0 skipped, no misclassify) |
| 11 | Generated-code provenance | ✅ Done | Orders 10, 11 |
| 12 | ASP.NET, DI, MediatR, EF, serialization, test adapters | ✅ Done | All 6 adapters; `TestedBy` granularity fix `63cfaf4`; `GoldenAdapterTests.TestAdapter_TestProjectProducesTestedBy`, live-verified §G: neither solution uses MediatR, 0 MediatR edges, no null warnings, framework_derived 1466/89 |
| 13 | Reflection evidence ladder | ✅ Done | See below |
| 14 | Evidence-backed impact reachability (paths until 2.0.0) | ✅ Done | `ImpactReachability`, `ImpactHandler`, `semantic_causes`, live-verified §D & §H (see Phase 14) |
| 15 | Context capsules with source and token budgets | ✅ Done | See below, live-verified §E (RelevantTestsTierBuilder fix) |
| 16 | Rebase simulations and audits | ✅ Done → Removed in Aug 2026 cleanup |
| 17 | Optimize incremental updates from measurements | ✅ Done | the syntax `Calls` extractor (retired in P2-S03) 2051→1944 ms (Lurp) at time of record; member-edge coverage in `GoldenEdgeTests` |

### Phase 13 verification: Reflection Evidence Ladder

| Requirement | Edge Kind | Extractor | Tests |
|---|---|---|---|
| `typeof(T)` | `ReflectionTypeRef` | `TypeOfReflectionExtractor` | `GoldenReflectionTests.ReflectionTypeRef_TypeofExpression` |
| `nameof` | `ReflectionMemberRef` | `NameOfReflectionExtractor` | `GoldenReflectionTests.ReflectionMemberRef_NameofExpression` |
| String literal naming a runtime binding target | `ReflectionNameCandidate` | `StringLiteralReflectionExtractor` + `ReflectionSinkPatterns` | `GoldenReflectionTests` (`TypeGetProperty_WithoutKnownType_EmitsAllMatchingMembersInSymbolIdOrder`, `PropertyChangedEventArgs_LimitsCandidateToContainingType`, `ForeignKeyAndInverseProperty_LimitCandidatesToContainingType`; rejections `BareStringLiteral_DoesNotEmitCandidate`, `JsonElementGetProperty_DoesNotEmitCandidate`) |
| Runtime-unknown reflection | `ReflectionTargetUnknown` | `UnknownPatternReflectionExtractor` | `GoldenReflectionTests` (`ReflectionEdges_AreOwnedByTheMemberThatRunsTheCode`, `RuntimeNameApis_AreSinksByTheirBoundMethod`) |

All in `src/Workspace/`, versioned by `ExtractorConstants.ReflectionExtractor` (see `tests/Snapshots/extractor-versions.txt`), covered by `GoldenReflectionTests.cs`; integrated with `UncertaintyDetector`. A name literal is recorded only as the name argument of a runtime name-binding API or a framework name API. `ReflectionSinkPatterns` identifies a runtime API by the method that the call binds, not by a name in the syntax: the `System.Type` member lookups, `Type.GetInterface`, `GetRuntimeMethod` and the other `RuntimeReflectionExtensions` lookups, the `GetDeclared*` lookups of `TypeInfo`, and `Type.GetType`/`Assembly.GetType`/`Activator.CreateInstance` (a namespace-qualified type name). The framework APIs are `PropertyChanged`/`[CallerMemberName]`, EF Core string APIs, binding attributes and MVC action names. The name matches ordinally (it ignores case only when the call passes a constant `IgnoreCase`), binds only the member kind of the API, and looks in the known type and its base types. Other literals are rejected.

### Phase 15 verification: Context Capsules

All context-capsule requirements implemented: anchor (`CapsuleAnchor` with full scope/intent/snapshot metadata), `ContractsTierBuilder`, `RegisteredImplementationsTierBuilder`, `RelevantTestsTierBuilder` (shared containing-type expansion in `TestSymbolDiscovery`, was build-breaking positional-arg bug, now fixed), `UncertaintyDetector` (incl. reflection/generated exclusions + binding incompleteness), `IncomingPaths`/`OutgoingPaths` (witness paths since output schema 5) with complete spans, `VerificationSuggestion.Command`, `LikelyChangeSite` ranking, exact spans via `DeclarationReadStore.GetDeclarationLocations`, affected public surfaces, per-item `InclusionReason`. Budgeting is greedy-prefix (higher-priority items cannot be leapfrogged; every omitted tier still evaluated and recorded `budget_exhausted`/`empty`). Covered by `CapsuleCharacterizationTests.cs` (content-budget, empty-tier, unresolved-tier, gap-anchor, budget-exhausted fetch) and `ContextCapsuleAcceptanceTests.SelfHost_EdgeLocationResolver_CapsuleSatisfiesPhase15Contract`. Live-verified on both solutions (§E): 3–4 real anchors (controller action, service method, interface method with 2+ impls) all exit 0 with `relevant_tests` tier present, `estimatedTokens` ≤ `content-budget` (eNoteV2 571/283/388 at 1000, 8000 at default), `max-hops 1→3` changes expansion. `RelevantTestsTierBuilder` no longer crashes and tier actually produces results. Since 2026-10-02, a capsule also carries top-level `snapshot_id`, `tool_version` and `output_schema_version`, is written atomically (temp file + rename in `ContextHandler.WriteCapsuleOutput`), fills `suggested_verification` before the budget pass — one entry per test class when a class contributes several tests, so the section is measured and droppable — and appends `uncertainties` after that pass; `estimated_artifact_tokens` is stamped last. A1 regression: `CapsuleCharacterizationTests.Capsule_TestedByManyTests_GroupsByClassAndArtifactEstimateMatchesFile` (estimate equals serialized length / `CharsPerToken`) and `Capsule_TestedByManyTests_VerificationIsBudgetGoverned` (budget 1 drops the section with `budget_exhausted`).

Closed capsule decisions: one edge for each relation with every site in source order (D19); no generated anchor narrative; architectural constraints come from snapshot annotations (no second JSON authority).

### Phase 14 verification: Evidence-backed Impact Reachability

Since 2.0.0 (contract v2), impact returns reached symbols, each with one deterministic witness path, instead of every simple path. The rows marked v1 were verified against the path-enumerating `ImpactTraverser`, which 2.0.0 removes.

| Requirement | Status |
|---|---|
| `ImpactReachedSymbol` (`SymbolId`, `Depth`, `ShortestPathCount`, `IsFrontier`, `ParentHop`) and witness paths of `ImpactHop` | ✅ `ImpactReachabilityTests` (chain, diamond, cycle, parallel edges count once, saturation, determinism under reversed edge order) |
| Hop details (`SourceSymbolId`, `TargetSymbolId`, `EdgeKind`, `Provenance`, `SourceDocument`, `SourceLine`) | ✅ |
| Direction control (`Upstream`/`Downstream`) | ✅ `ImpactReachabilityTests`; v1 live: `upstream 50 vs downstream 6` on `ENoteContext.SaveChangesAsync`, `IAuthenticatedUserAccessor.GetUserId` 2/50 truncated groups correct |
| Depth limiting (`maxDepth`) and frontier flag | ✅ frontier true/false cases in `ImpactReachabilityTests`; v1 live: `1→5, 2→6, 3→6` (eNoteV2) and `1→1,2→2,3→2` (eCommerce) |
| Edge filtering (`allowedEdgeKinds`) | ✅ `ImpactReachabilityTests`; v1 live: `--kinds=Calls` 8 vs `Calls,MayDispatchTo` 14 |
| Provenance filtering (`allowedProvenance`, `--provenance=`, `e5bbaf0`) | ✅ `ImpactReachabilityTests`; v1 live: eNoteV2 `IEntity.Id` pure inherited `all:1, compiler_proved:0, possible:1` vs direct `ICurrentUserService.UserId` `9/9/0`; eCommerce `IBaseCRUDService` mixed 242→186→1 is not a bug (79 compiler_proved+5 possible) |
| Cycle handling (one shared visited set) | ✅ |
| Same reached set as v1 | ✅ BFS-derived reached-set test (3 seeded random graphs, both directions; independently derived in the slice 5 audit, not frozen output); eNoteV2 `SaveChangesAsync` upstream depth 4 = 1,857 symbols and `IStudentContext.GetCurrentStudentIdAsync` depth 5 = 1,517, equal to the v1 distinct-symbol counts without the anchor (2026-10-02, pre-T8 `reflection-v2` build; the released 2.0.0 build on the same eNoteV2 gives 2,012 / 2,147 / 2,252 for `SaveChangesAsync` depth 4 / 5 / 6 and 1,637 / 1,979 for `IStudentContext.GetCurrentStudentIdAsync` depth 5 / 6, because `reflection-v3` and `aspnetcore-v2` change the edge set) |
| Paging (`--limit=`/`limit`, cursor over depth-then-ID order) | ✅ `ImpactHandlerPagingTests`, `McpImpactTests`. *(Historical v1: `max-paths=2` → `truncated:{reason:max_paths,total:6,remaining:4,cursor:...}` with page2 cursor.)* |
| Semantic causes (`SemanticCauses`) | ✅ top-level `semantic_causes` once per response (`McpImpactTests`); v1 live: populated (edge_added `MayDispatchTo`); was `near "=": syntax error` from `SemanticChangesSelect` missing separator, fixed pre-run, re-run shows 0 WARNING lines |
| Bounded cost | ✅ eNoteV2 depth 4–6: 0.45–0.54 s, 53–60 MB (v1 depth 4: 861,886 paths, 3.4 GB; depth 5 did not finish). |

Tests: `ImpactReachabilityTests.cs`, `ImpactHandlerPagingTests.cs`, `tests/Mcp/McpImpactTests.cs`, `McpParityTests.cs`.

### Architecture definitive-version checklist

All criteria ✅ except the removed simulation/audit modes (n/a). One SQLite DB; source/facts share snapshot identity; symbols link to exact spans; reads avoid Roslyn reload; incremental updates changed docs (dedup when unchanged: `No changes detected. Skipping incremental index.` counts identical); member-level typed edges; polymorphism/framework indirection keeps evidence levels; generated semantics participate without flooding; semantic diffs explain changes; impact = reached symbols with witness paths and reasons; capsules bounded; every fact states provenance + extractor version; indexer never modifies source.

---

## T1–T12: closed, implemented, and validated

Each item states the resulting current state. Citations name live tests or dated historical figures.

- **T1: Schema-version verification authoritative.** `MigrationRunner.LatestVersion` (the highest migration number) is the only reference; `SchemaMigrationRoundTripTests.MigrationList_MatchesTheMigrationFiles_AndLatestVersionIsTheHighest` ties it to the migration files.
- **T2: Failed snapshot cleanup atomic.** `SnapshotLifecycleStore.SaveSnapshot` replaces the old payload in the same transaction that saves the new manifest. `AnnotationLifecycleTests.InterruptedFullForceRebuild_PreservesNotesThroughCleanupAndRetry` covers annotation recovery.
- **T3: Orphan edges removed on both endpoints.** An edge stays only when both endpoints are in `snapshot_symbols` or `snapshot_graph_nodes` (routes, convention nodes, runtime placeholders, external base types or interfaces). A full index applies this rule to its collapsed edge batch before it writes an edge row (`EdgeOperationsStore.FilterFullIndexEdges`). An incremental index deletes the orphan relations that it copies forward (`EdgeOperationsStore.DeleteOrphanEdges`). `OriginalDefinition` normalization keeps in-snapshot edges. `OrphanEdgeClassifier` sorts the orphan drops of both paths into four buckets: `compiler_synthesized` (synthesized/error/source-generated names), `external` (out-of-scope assembly), `excluded_document` (symbols declared only in excluded `bin/`/`obj/` compile items), and `other` (actionable warning). eNoteV2 clean rebuild (402 docs, 3,656 decls, extractor 1.6.0): 0 residual `other` drops; 10,544 edges retained (90.2% `compiler_proved`, 8.9% `framework_derived`). `SymbolIdFactory.Make` normalizes to `OriginalDefinition` + un-reduces `ReducedFrom` (extractor 1.5.0); internal non-synthesized orphan drops fell 1,345→2.
- **T4: Cross-project edge dedup + merge-on-write.** `EdgeMerge.CollapseBatch` merges each edge batch before it is written (provenance priority `compiler_proved` > `framework_derived` > `possible` > `convention` > `name_candidate` > `runtime_unknown`): `EdgeOperationsStore.SaveEdges` calls it for an incremental index, and `EdgeOperationsStore.FilterFullIndexEdges` for a full index. The write then takes the bulk path (`type_arguments_json` null, ~99.95%) or the split path. `ux_edges_relation` unchanged; `CollapseBatch` is the one collapse rule (D6). `SaveEdges` returns the number of relations it wrote. Binding tests in `EdgeWritePathTests.cs`. Known narrow gap: equal-rank tie-break keeps persisted row (not observed on real code; `CleanRebuildEquivalenceTest` backstop). Freshness (`WorkspaceFreshness`) observes file content, compilation inputs, extractor version.
- **T5–T8: Semantic-diff metadata producer/consumer contract.** `BuildMetadataJson` writes `base_type`, canonical `signature`, sorted `attributes`; `CompareMetadata` consumes all. Attributes stay in `metadata_json` (not the unimplemented `facts` table).
- **T9: Generated-output absence declared (superseded by D37, 2026-12-01).** At the time, `MSBuildWorkspace` did not expose source-generator output; completeness persisted `generated_trees_included`, TFMs, skipped adapters, extractor version, surfaced via `status --json`. Source generators now run and their output is indexed as generated documents.
- **T10: Incremental-vs-full equivalence coverage.** Snapshot comparison covers FQNs, metadata JSON, declaration paths/spans/flags, FTS records, graph nodes, projects, project references, and annotation paths; cases: signature, body-only, document-move, partial-class, base/interface, DI, new-overload-in-new-file, member added in an existing file, `global using` alias change, new file in a referenced project, Scrutor scan of a referenced assembly, symbol id change in an unchanged document (P2-S11 fix 5). Covered by `IncrementalParityTests.cs`, `CleanRebuildEquivalenceTest.cs`, `MultiCycleConvergenceTests.cs`.
- **T11: Outcome benchmark existed, baseline established, then removed** with audit/simulate infra (`f1254fc`); not currently reproducible. `missingRelevantTests` gap closed by Phase 12 fix `63cfaf4`.
- **T12: Snapshot pruning reclaims document-version storage.** Post-prune cleanup deletes unreferenced `document_versions`/documents; exercised by `CleanRebuildEquivalenceTest.cs` and `IncrementalParityTests.cs`.

---

## Order 12 findings: Phase 9/10 gap audit

### Phase 10 (structured semantic diff)

Already covered by `SignatureFormat` (`IncludeNullableReferenceTypeModifier`, `IncludeParamsRefOut`, `IncludeExplicitInterface`, `IncludeTypeConstraints`), locked by `SemanticDifferTests.cs`: S1 `S1_NullableAnnotationChanged`, S2 `S2_RefParameterModifierChanged`, S5 `S5_OperatorOverloadSignatureChanged`, S6 `S6_ConversionOperatorSignatureChanged`.

Remaining gaps, all closed: S8 interfaces key (`interfaces_changed`); S9 `isRecord` (`record_changed`); S10 persisted-but-uncompared modifiers (`metadata_changed` + field); S11 `semantic_changes` invalidation (`semantic_causes` on the impact response); S12 declaration move to another file (`symbol_relocated`, covered by `SemanticDifferTests.cs` relocation tests).

### Phase 9 (polymorphism/dispatch)

| ID | Gap | Resolution |
|---|---|---|
| D1 | `new` member hiding | G3 `Hides` edge |
| D2 | Generic type construction tracking | G7 `type_arguments_json` on `MayDispatchTo` |
| D3/D4 | Overloaded binary operators / user-defined cast conversions | Order 13 (`Calls` edges) |
| D5 | Indexer access vs method calls | G5 `Reads`/`Writes` edges |
| D6 | Extension method binding | G6 `ExtensionReceiver` edge |

---

## Architecture alignment and recorded deviations

| Architecture area | Status | Reading |
|---|---|---|
| Logical `facts` table (storage) | Decided deviation | Attributes in `metadata_json`; facts table deliberately not built |
| Schema stability | Aligned | `SchemaMigrationRoundTripTests.cs` binds the migration list and `MigrationRunner.LatestVersion` to the migration files on disk |
| Document identity | Aligned | `document_id` path-scoped per architecture; order-4 D1 made explicit |
| Structured semantic diffs | Aligned | Base type, signature, attributes, interfaces, record status, type kind, modifiers covered; `ImpactHandler` attaches `semantic_causes` |
| Generated semantics | Aligned | Source generators run and their output is indexed as generated documents; schema 58 stores the document origin and `GeneratedTreesIncluded` per snapshot (D37, see "Source-generator support" below) |
| Atomic incremental operation | Aligned | Atomic cleanup, equivalence comparisons, edge dedup; parity tests cover |
| Outcome validation | Done at time of record; not reproducible | Removed with audit/simulate infra; `missingRelevantTests:false` per Phase 12 fix |

### Post-order gap register: G1–G7

| Gap | Implemented behavior | Status |
|---|---|---|
| G1 metadata producer/consumer | `BuildMetadataJson` persists sorted `interfaces`; `CompareMetadata` emits `interfaces_changed`, `record_changed`, `metadata_changed` (typeKind + modifiers) | Done 2026-07-27 |
| G2 semantic cause in impact | `ISemanticDiffStore` + `ImpactHandler` → `semantic_causes` once per response (top level); `McpImpactTests.cs` | Done 2026-07-27 |
| G3 `Hides` edge | `OverridesEdgeExtractor` emits distinct `Hides`; `GoldenEdgeTests.HidesEdge_MethodHidesBaseMember` | Done 2026-07-27 |
| G5 indexer Reads/Writes | `OperationShapeExtractor` reads an indexer access as `IPropertyReferenceOperation`; `GoldenEdgeTests.ReadsEdge_*`/`WritesEdge_*` | Done 2026-07-27 |
| G6 extension receiver | `OperationShapeExtractor.AddExtensionReceiver` emits `ExtensionReceiver` for a reduced extension call (also the extension `Add` of a collection initializer); `GoldenEdgeTests.ExtensionReceiverEdge_*` | Done 2026-07-27 |
| G7 generic dispatch type args | `InterfaceDispatchExtractor.GetTypeArgumentsJson` → `type_arguments_json`; merge covered by `IncrementalParityTests.Parity_GenericBaseWithMultipleConcreteImplementations_MergesDispatchTypeArguments` | Done 2026-07-28 |

### Order 13: approved dispatch/diff capability

Narrow D3/D4: capture compiler-resolved overloaded operators and user-defined casts in `Calls` contract. `OperationShapeExtractor` keeps built-in operators out (a `Calls` needs a bound `OperatorMethod`) and keeps one edge for each source/target/kind. Covered by `GoldenEdgeTests.CallsEdge_MethodCallsMethod` + parity tests.

---

## Source-generator support: reassessed 2026-07-28

*(Superseded by D37, 2026-12-01: source generators run and their output is indexed as generated documents. The observations and decision below are kept as history.)*

Observed: (1) no source-generator packages in any `.csproj`; (2) all `.g.cs` under `obj/` (compiler implicit-usings, not SG output); (3) `IsBuildOutputPath` filters `obj/`+`bin/`; (4) `GeneratedTreesIncluded` hardcoded `false`; (5) plumbing proven correct via injected-`.g.cs` test `GeneratedCodeProvenanceTests.GeneratedFile_MarksDeclarationsAndCrossGeneratedEdges`. Decision: `GeneratedTreesIncluded=false` is accurate, not a gap. This is the declared `source_generators` boundary of 4.0.0. Phase 3 plans to run source generators. `GeneratorDriver` execution correctly postponed. Revisit if a NuGet SG package is added or a generated file appears outside `obj/` with meaningful symbols.

Update 2026-08-07 (Gap #9): `IsCrossGenerated` now reaches polymorphism and reflection lineages (`MayDispatchTo`, `StaticallyCalls`, all four reflection kinds), parity with member-edge/adapter lineages. The generated *set* is authoritative by path (`DocumentId.ToString()` = git-relative path, same form `EdgeLocationResolver.IsGenerated` normalizes).

Reassessment 2026-12-01 (D37): Lurp indexes the source-generated C# that Roslyn
produces. Schema 58 stores the document origin and records whether the snapshot
includes generated trees. Lurp omits generator diagnostics and mappings back
to generator inputs. The `source_generators` and `razor_blazor` boundaries
describe the current limits.

---

## Fix log (Aug–Oct 2026; full narratives in commit history)

| Date | Area | Fix | Evidence |
|---|---|---|---|
| 08-05 | Deterministic snapshot IDs | `SnapshotIdentity.Create` production default; `SnapshotId.New()` tests-only | `SnapshotIdentityCompletenessTests.cs` |
| 08-05 | `SqliteIndexStore` decomposition | Facade forwards to leaf stores; `EdgeStore`/`SearchStore` removed | n/a |
| 08-06 | Incremental doc-scoped re-extraction | `ExtractReplacementFacts` + `PrepareSnapshotData` narrow in lockstep; cross-doc refresh load-bearing; closures seed from binding incompleteness; adapters honor scope; doc-less binding falls back to containing type; CLI doc paths normalized to stored form | historical eNoteV2 run |
| 08-07 | `--solution=` on every mode | `CliFlagValidation.GlobalFlags`; `ResolveOutputDir` fallback; `LURP_SOLUTION_PATH` env | n/a |
| 08-07 | `impact` default `--max-depth` 10→3 | `ImpactHandler.Run` | finding 9 |
| 08-07 | `context`/`impact` accept bare FQN/doc-comment ID | `HandlerBootstrap.ResolveSymbolArg` | finding 1, `d63d251` |
| 08-10 | Snapshot identity covers compilation inputs | `MetadataReferenceIdentities` (SHA-256 of assembly bytes) + `CompilationOptionsFingerprints`; migration 27 nullable | R2 (`AssemblyIdentityGranularityTests.cs`) |
| 08-11 | R1: eleven-cycle incremental↔full convergence, compared after every cycle (D94, D197) | Verified B≡C on eNoteV2 (post R6 fix); scripts `r1-verify-*.sh` + `r1-compare/` | historical |
| 08-11 | R6: binding-incompleteness carry-forward parity | Scope save to deletion-set; null-path EXCLUDE-AND-CARRY-FORWARD | `BindingIncompletenessScopingTests`, `ScenarioR6_*`; post-fix R1 PASS |
| 08-11 | R3 / D43: declaration-level widening | D43: a declaration-level edit (Roslyn top-level equivalence) or an added or deleted document widens to its project and every dependent project | `ScenarioR3_NewOverloadInNewFile_RebindsUneditedCaller`, `ScenarioD43_*` |
| 08-12 | R4: cross-compiler symbol-identity stability | Characterized; full-rebuild gate on `CompilerChanged` is the mitigation | historical |
| 08-12 | R5: non-conventional DI/MediatR coverage | Pinned: `AddHostedService`→`RuntimeUnknown`; stream handlers silently skipped | `DependencyInjectionRegistrationTests.OtherCalls_GiveOnlyTheirDeclaredBoundaryEdges`, `GoldenAdapterTests` R5 suite |
| 08-13 | R7: cross-doc dispatch type-arg aggregation lockstep | `UnionWith` changed docs into step-7 refresh scope | `ScenarioG_ChangeImplementedInterface_*`, post-fix R1 PASS |
| 08-13 | T1: read-mode freshness signal | `get-source`/`get-symbol`/`navigate` wired to freshness; `--require-fresh` exit 2 | `ReadModeFreshnessTests.cs` |
| 08-13 | T4: 1-based line numbers on emit | `LineNumbers.ToOneBased` single choke point; storage stays 0-based | `LineNumberBaseTests.cs` |
| 08-13 | T3: lightweight "where is X defined?" | `find-symbol`/`get-symbol --view=metadata` gain `locations[]`; `navigate` gains 1-based lines | `SymbolLocationRetrievalTests.cs` |
| 08-14 | R8 (3 live-test defects) | (1) full-index diff after orphan cleanup; (2) `--snapshot=latest` resolved; (3) punctuation-only search returns 0 | `SemanticDifferTests`, `CliExitSmokeTests.ResolveSnapshotId_Latest_*`, `StoreReadPathTests`/`CapsuleCharacterizationTests` |
| 08-17 | MCP stdout-purity + `lurp_status` freshness + `lurp_timings` (13th tool) | Stdout leak: `ConsoleLoggerOptions.LogToStandardErrorThreshold = LogLevel.Trace` (`src/Mcp/McpServeHandler.cs`) + `IOutputSink` plumbing for `Console.*` in `src/Workspace/`, every stdout line now JSON (`tests/Mcp/McpStdioPurityTests.cs`). `lurp_status` full-method freshness: pinned snapshot now loaded with documents (was metadata-only, mis-reported 397/402 stale). `lurp_timings` 13th MCP tool added. | `McpStdioPurityTests` Passed 1/1; MCP tool presence and stdout behavior are covered by the MCP test suite. |
| 10-02 | Read commands refuse old database schemas | Read modes and the MCP session check `MigrationRunner.LatestVersion` and fail with an `--mode=index` hint; only `index`/`pin-snapshot`/`lurp_index` migrate; `status` reports without migrating | `897db0e`; `SchemaVersionGuardTests` |
| 10-02 | 2.0.0: impact reachability | `ImpactReachability` replaces path enumeration in impact, capsule paths and three tiers; contract v2, output schema 5; the deprecated `--enumerate-paths` shim and `ImpactTraverser` removed before the release; `--mode=context --max-hops=4` no longer runs out of memory | `1649a31` + 2.0.0 commit; `docs/RELEASE_NOTES_2.0.0.md`; full suite 439/439 |
| 10-02 | ASP.NET Core: routes only on actions | With a class-level `[Route]`, every ordinary controller method got `RoutesTo` (eNoteV2: 9 of 159, on private helpers and `protected override GetId`; a reindex with the fix removes exactly these 9 edges and no other). `AspNetCoreAdapter.IsAction` now applies ASP.NET Core's `DefaultApplicationModelProvider.IsAction` rule (public, not static/abstract/generic, not `[NonAction]` incl. inherited, not an `object` override or `Dispose`), checked against ASP.NET Core 10.0 by calling that method on the same cases; adapter `aspnetcore-v2` | `GoldenAdapterTests.AspNetCoreAdapter_OnlyActionMethodsGetRoutesTo` |
| 10-16 | Implicit base-constructor `Calls` edges | `OperationShapeExtractor.AddCall` returns for an implicitly declared constructor, so the implicit `base()` call of an initializer-less constructor no longer creates an orphan `Calls` edge and the false `edges_dropped_reason_other` warning is gone; explicit `: base(x)` / `: this(x)` initializers still emit their edge; persisted edge set unchanged (orphan cleanup deleted the edge before) | `ImplicitBaseConstructorCallTests` |

---

## Findings log

1. **`search` → `context`/`impact` round-trip.** Resolved 2026-08-07 (`d63d251`): bare FQN/doc-comment ID accepted; `ContextRequest.Bind` resolves every symbol argument to its canonical form through `HandlerBootstrap.ResolveSymbolArg`.
2. **`impact --output=summary` names symbol IDs, not human-readable names.** Resolved: the summary resolves each ID to its fully-qualified name (`ImpactHandler.MakeNameResolver`), with the doc-comment ID as fallback for symbols outside the snapshot.
3. **`ContextBudgeter` tier costing.** `ContextBudgeter` costs a source-bearing item by its source length. It costs a path-only item by a fixed framing constant (`ContextAssembler.EstimateTokens`, `PathOnlyFramingChars`). `CapsuleBudgetEnforcer` re-measures the capsule and is authoritative.
4. **Capsule budget defaults exhaust quickly on type-level anchors.** `--content-budget=4000` zeroes `directCallers`/`relevantTests` on a 12-method service. Resolved: the default is kind-aware (8000, or 16000 when the anchor resolves to a type (from `--symbol=` or `--file=`/`--line=`) and `--content-budget=` is omitted; `ContextRequest.DefaultTypeAnchorBudget`, `ContextTool`), and `--tier=` refetches any `budget_exhausted` tier unbudgeted.
5. **`estimatedTokens` vs `estimatedArtifactTokens` differ ~2×.** Documented design choice; not reopened. Both are a model-neutral size hint (characters ÷ 3), not a token count for any model. The divisor was set once from OpenAI (3.82–4.08) and DeepSeek (3.17–3.51) measurements on eNoteV2 capsules; Lurp ships no tokenizer (T10, 2026-10-02).
6. **`EffectiveSymbolIds` design question.** Resolved (4.0.0): the contracts tier shows proved interface members implemented by the anchor or its effective members. The upstream walk treats each dispatch source as an intermediate. A caller through that source takes at least two hops and carries an indirect dispatch claim.
7. **MusicLibrary dispatch reproduction deferred.** Externally blocked; recorded.
8. **`impact` default `--max-depth=10` unbounded BFS.** Resolved 2026-08-07 (default→3).
9. **Incremental `binding_incompleteness.occurrence_count` undercount (REAL parity bug).** CLOSED 2026-08-11 (R6); regression `ScenarioR6_BindingIncompleteness_IncrementalCarryForward`.
10. **`--mode=timings` does not honor `--snapshot=latest`.** Resolved 2026-10-02: `TimingsHandler.Run` resolves through `HandlerBootstrap.ResolveSnapshotId` for both branches; regression `CliExitSmokeTests.Timings_SnapshotLatest_ResolvesToLatestSnapshot`.

---

## Explicitly postponed

- Surfacing per-symbol TFM sets in CLI and MCP reads (see `multi_target_union` in `docs/ARCHITECTURE.md`).
- Concurrency, daemon, or server architecture beyond the MCP stdio server.

## Declared boundaries registry (capsule audit Task 7)

**Source:** `src/Workspace/DeclaredBoundaries.cs`. Single-source registry of construct classes Lurp does not model. `RegisteredImplementationsTierBuilder` reports `"unmodeled_construct"` (not `"empty"`); `UncertaintyDetector` derives descriptions from it. Policy: new unmodeled construct → add a registry entry, not a new extractor.

The current list is generated from `src/Workspace/DeclaredBoundaries.cs` in [ARCHITECTURE.md section 6.1](../docs/ARCHITECTURE.md#61-declared-boundaries).

## Reclassified as done

- **Deterministic snapshot IDs** (`SnapshotIdentity.Create` default; `SnapshotId.New()` tests-only), `SnapshotIdentityCompletenessTests.cs`.
- **`SqliteIndexStore` decomposition** into leaf stores (08-05).
- **Incremental re-extraction document-scoped** with lockstep delete/extract (08-06).
- **Snapshot identity covers compilation inputs** (NuGet refs + compilation options hashed; migration 27) (08-10).
- **`--force` re-extracts without bypassing identity** (rebuilds the complete snapshot while it stays readable, id stays identical).
