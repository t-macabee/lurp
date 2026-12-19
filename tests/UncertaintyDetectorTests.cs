using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

/// <summary>
///     S01-F18: a capsule holds one uncertainty entry for each uncertain relation. Hand count
///     for the source below: <c>Type.GetType("TestProject.Pb7T")</c> in <c>Pb7U.Use</c> is one reflection
///     sink (one <c>ReflectionTargetUnknown</c> relation) whose literal names one declared type
///     (one <c>ReflectionNameCandidate</c> relation).
/// </summary>
public sealed class UncertaintyDetectorTests : IntegrationTestBase
{
    [Fact]
    public async Task ActivatorCapsules_ReportUnknownTargetsOnly()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Activation.cs"] = """
                using System;
                namespace TestProject;
                public class Foo { }
                public static class KnownTarget
                {
                    public static Foo Create() => Activator.CreateInstance<Foo>();
                }
                public static class UnknownTarget
                {
                    public static object Create(Type t) => Activator.CreateInstance(t);
                }
                """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        ContextCapsule Capsule(string type) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, ResolveSymbolId(snapshotId, $"global::TestProject.{type}.Create"), null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 8000, 5), store, store, store);

        Assert.DoesNotContain(AllEntries(Capsule("KnownTarget")), u => u.RelationshipKind == "ReflectionTargetUnknown");
        Assert.Single(AllEntries(Capsule("UnknownTarget")), u => u.RelationshipKind == "ReflectionTargetUnknown");
    }

    [Fact]
    public async Task GeneratedReflectionRelations_RespectIncludeGenerated()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Target.cs"] = "namespace TestProject; public class Target { }",
            ["Reflection.g.cs"] = "namespace TestProject; public class Generated { public void Use() { System.Type.GetType(\"TestProject.Target\"); } }"
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var targetId = ResolveSymbolId(snapshotId, "global::TestProject.Target");
        using var store = OpenStore(DbPath);

        ContextCapsule Capsule(bool includeGenerated) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, targetId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 8000, 5, includeGenerated), store, store, store);

        Assert.DoesNotContain(AllEntries(Capsule(false)), u => u.RelationshipKind == "ReflectionNameCandidate");
        Assert.Contains(AllEntries(Capsule(true)), u => u.RelationshipKind == "ReflectionNameCandidate");
    }

    [Fact]
    public async Task EachReflectionRelation_GivesOneUncertaintyEntry()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Refl.cs"] = """
                          namespace TestProject;

                          public class Pb7T { }

                          public class Pb7U
                          {
                              public void Use() { System.Type.GetType("TestProject.Pb7T"); }
                          }
                          """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var useId = ResolveSymbolId(snapshotId, "global::TestProject.Pb7U.Use");

        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, useId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 8000, 5),
            store, store, store);

        Assert.NotNull(capsule);
        Assert.Single(AllEntries(capsule), static u => u.RelationshipKind == "ReflectionTargetUnknown");
        Assert.Single(AllEntries(capsule), static u => u.RelationshipKind == "ReflectionNameCandidate");
    }

    [Fact]
    public async Task EachRuntimeUnknownAndDispatchRelation_GivesOneEntry()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Setup.cs"] = """
                           using Microsoft.Extensions.DependencyInjection;

                           namespace TestProject;

                           public interface IFoo
                           {
                               void Work();
                           }

                           public class BaseFoo
                           {
                               public void Work() { }
                           }

                           public class Foo : BaseFoo, IFoo { }

                           public static class Setup
                           {
                               public static void Register(IServiceCollection services) =>
                                   services.AddSingleton<IFoo>(_ => { return new Foo(); });
                           }
                           """
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);
        var snapshotId = await RunFullIndexAsync(DbPath);
        var fooInterfaceId = ResolveSymbolId(snapshotId, "global::TestProject.IFoo");

        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, fooInterfaceId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 8000, 2),
            store, store, store);

        Assert.Single(AllEntries(capsule), static u => u.RelationshipKind == "Registers");
        Assert.Single(AllEntries(capsule), static u => u.RelationshipKind == "MayDispatchTo");
    }

    private sealed class BindingReader(List<BindingIncompletenessRecord> records) : IBindingIncompletenessStore
    {
        public List<BindingIncompletenessRecord> GetBindingIncompleteness(string snapshotId, string? projectName) => records;
    }

    private static BindingIncompletenessRecord Loss(string project, string? documentPath, int count) =>
        new(project, documentPath, BindingIncompletenessReason.AnalyzerLoadFailed, count, "0.0.0");

    private static string BindingDescription(ContextCapsule capsule, int count, string scope) =>
        BindingIncompletenessReason.Describe(BindingIncompletenessReason.AnalyzerLoadFailed, count, scope);

    private static List<UncertaintyEntry> AllEntries(ContextCapsule capsule) =>
        capsule.Uncertainties.SelectMany(static group => group.Items).ToList();

    private static List<UncertaintyEntry> BindingEntries(ContextCapsule capsule) =>
        AllEntries(capsule).Where(static entry => entry.RelationshipKind == "binding_incompleteness").ToList();

    private static ContextCapsule BindingCapsule(SqliteIndexStore store, string snapshotId, string anchorId,
        IReadOnlyList<BindingIncompletenessRecord> records, bool includeGenerated = false, bool passSnapshotStore = true) =>
        ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshotId, anchorId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 8000, 5, includeGenerated),
            new BindingReader([.. records]), passSnapshotStore ? store : null);

    private async Task<(string SnapshotId, string ValueId, string CallerId, string GeneratedCalleeId)> IndexBindingFixtureAsync()
    {
        CreateProject("R", new Dictionary<string, string>
        {
            ["Gen.g.cs"] = "namespace Rns; public static class Gen { public static int Go() => 1; }"
        });
        CreateProject("P", new Dictionary<string, string>
        {
            ["Clean.cs"] = """
                           namespace P;
                           public static class Clean
                           {
                               public static int Value() => 1;
                               public static int Caller() => Rns.Gen.Go();
                           }
                           """
        }, projectReferences: ["R"]);
        CreateProject("Q", new Dictionary<string, string>
        {
            ["Other.cs"] = "namespace Q; public static class Other { public static int Value() => 2; }"
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        return (snapshotId,
            ResolveSymbolId(snapshotId, "global::P.Clean.Value"),
            ResolveSymbolId(snapshotId, "global::P.Clean.Caller"),
            ResolveSymbolId(snapshotId, "global::Rns.Gen.Go"));
    }

    private void ExecuteProjectSql(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = TestDatabase.Open(DbPath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task ProjectWideLoss_WithoutDocumentRow_WarnsForOwningProjectOnly()
    {
        var (snapshotId, valueId, _, _) = await IndexBindingFixtureAsync();
        using var store = OpenStore(DbPath);

        var projectOnly = BindingCapsule(store, snapshotId, valueId,
            [Loss("P", null, 2), Loss("Q", null, 9)]);
        Assert.Equal(BindingDescription(projectOnly, 2, "P"), Assert.Single(BindingEntries(projectOnly)).Description);

        var withInScopeSite = BindingCapsule(store, snapshotId, valueId,
            [Loss("P", null, 2), Loss("P", "src/P/Clean.cs", 1), Loss("Q", null, 9), Loss("Q", "src/Q/Other.cs", 5)]);
        Assert.Equal(BindingDescription(withInScopeSite, 3, "P"), Assert.Single(BindingEntries(withInScopeSite)).Description);

        var noLosses = BindingCapsule(store, snapshotId, valueId, []);
        Assert.Empty(BindingEntries(noLosses));
    }

    [Fact]
    public async Task ProjectWideLoss_SharedDocumentAndDuplicateInventories_CountsEachOwnerOnce()
    {
        var (snapshotId, valueId, _, _) = await IndexBindingFixtureAsync();
        using var store = OpenStore(DbPath);
        var records = new[] { Loss("P", null, 2), Loss("Q", null, 9) };

        ExecuteProjectSql(
            "UPDATE projects SET document_paths_json = @json WHERE snapshot_id = @snapshot AND name = 'Q';",
            ("@json", "[\"src/Q/Other.cs\",\"src/P/Clean.cs\"]"), ("@snapshot", snapshotId));
        var shared = BindingCapsule(store, snapshotId, valueId, records);
        Assert.Equal(BindingDescription(shared, 11, "P, Q"), Assert.Single(BindingEntries(shared)).Description);

        ExecuteProjectSql("""
            INSERT INTO projects (snapshot_id, name, target_framework, document_paths_json)
            SELECT snapshot_id, name, 'net9.0-duplicate', @json FROM projects
            WHERE snapshot_id = @snapshot AND name = 'P';
            """, ("@json", "[\"src/P/Clean.cs\"]"), ("@snapshot", snapshotId));
        var duplicated = BindingCapsule(store, snapshotId, valueId, records);
        Assert.Equal(BindingDescription(duplicated, 11, "P, Q"), Assert.Single(BindingEntries(duplicated)).Description);
    }

    [Fact]
    public async Task ProjectWideLoss_DifferentAssemblyName_UsesProjectNameNotAssembly()
    {
        var (snapshotId, valueId, _, _) = await IndexBindingFixtureAsync();
        using var store = OpenStore(DbPath);

        ExecuteProjectSql("UPDATE projects SET assembly_name = 'PDifferentAssembly' WHERE snapshot_id = @snapshot AND name = 'P';",
            ("@snapshot", snapshotId));
        var capsule = BindingCapsule(store, snapshotId, valueId,
            [Loss("P", null, 2), Loss("PDifferentAssembly", null, 7), Loss("Q", null, 9)]);
        Assert.Equal(BindingDescription(capsule, 2, "P"), Assert.Single(BindingEntries(capsule)).Description);
    }

    [Fact]
    public async Task ProjectWideLoss_LegacyMissingInventories_KeepsDocumentMatchesWithoutGuessingProjects()
    {
        var (snapshotId, valueId, _, _) = await IndexBindingFixtureAsync();
        using var store = OpenStore(DbPath);

        ExecuteProjectSql("UPDATE projects SET document_paths_json = NULL WHERE snapshot_id = @snapshot;",
            ("@snapshot", snapshotId));
        var unknownOwnership = BindingCapsule(store, snapshotId, valueId, [Loss("P", null, 2), Loss("Q", null, 9)]);
        Assert.Empty(BindingEntries(unknownOwnership));

        var records = new[]
        {
            Loss("P", "src/P/Clean.cs", 1), Loss("P", null, 2), Loss("Q", null, 9)
        };
        var unioned = BindingCapsule(store, snapshotId, valueId, records);
        Assert.Equal(BindingDescription(unioned, 3, "P"), Assert.Single(BindingEntries(unioned)).Description);

        var withoutMetadata = BindingCapsule(store, snapshotId, valueId, records, passSnapshotStore: false);
        Assert.Equal(BindingDescription(withoutMetadata, 3, "P"), Assert.Single(BindingEntries(withoutMetadata)).Description);
    }

    [Fact]
    public async Task ProjectWideLoss_GeneratedOnlyCallee_RespectsIncludeGenerated()
    {
        var (snapshotId, _, callerId, generatedCalleeId) = await IndexBindingFixtureAsync();
        using var store = OpenStore(DbPath);
        var records = new[] { Loss("P", null, 2), Loss("R", null, 4), Loss("Q", null, 9) };

        var excluded = BindingCapsule(store, snapshotId, callerId, records);
        Assert.DoesNotContain(excluded.DirectCallees.Rows, row => row.symbol.symbol_id == generatedCalleeId);
        Assert.Equal(BindingDescription(excluded, 2, "P"), Assert.Single(BindingEntries(excluded)).Description);

        var included = BindingCapsule(store, snapshotId, callerId, records, includeGenerated: true);
        Assert.Contains(included.DirectCallees.Rows, row => row.symbol.symbol_id == generatedCalleeId);
        Assert.Equal(BindingDescription(included, 6, "P, R"), Assert.Single(BindingEntries(included)).Description);
    }

    private static QueryRow TestRow(string id, string fqn, string kind, string relation) =>
        new(QueryDirections.Incoming, QueryRoutes.Direct, relation, Provenance.CompilerProved,
            new QueryRowSymbol(id, fqn, kind, null, null), id, id, 0, false, [], []);

    private static string UId(string docCommentId, string assembly = "Asm") =>
        SymbolId.Compose(docCommentId, assembly);

    private static EdgeRecord UEdge(string source, string target, string kind, string provenance) => new()
    {
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        SnapshotId = "snap",
        ExtractorVersion = VersionConstants.ExtractorVersion
    };

    [Fact]
    public void Uncertainties_CollectorPriorityThenKindIdsDescription_StableUnderReversedEdges()
    {
        var anchor = UId("M:Ns.Anchor.Run");
        var alpha = UId("T:Ns.Alpha");
        var zed = UId("T:Ns.Zed");
        var aImpl = UId("M:Ns.AImpl.Run");
        var zImpl = UId("M:Ns.ZImpl.Run");
        var aHandle = UId("M:Ns.AHandle");
        var zReg = UId("M:Ns.ZReg.Source");
        var aRuntime = UId("M:Ns.ARuntime");
        var zRuntime = UId("M:Ns.ZRuntime");

        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(anchor, "Ns.Anchor.Run", IndexedSymbolKind.Method, null, null, "src/Anchor.cs", 1);
        declarations.GeneratedOnly.Add(alpha);
        declarations.GeneratedOnly.Add(zed);

        List<EdgeRecord> Edges() =>
        [
            UEdge(anchor, zed, nameof(EdgeKind.ReflectionTargetUnknown), Provenance.Possible),
            UEdge(anchor, zImpl, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            UEdge(zReg, anchor, nameof(EdgeKind.Registers), Provenance.Convention),
            UEdge(anchor, zRuntime, nameof(EdgeKind.Registers), Provenance.RuntimeUnknown),
            UEdge(zed, UId("T:Ns.Mid"), nameof(EdgeKind.ReflectionNameCandidate), Provenance.Possible),
            UEdge(anchor, aImpl, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            UEdge(anchor, alpha, nameof(EdgeKind.ReflectionTargetUnknown), Provenance.Possible),
            UEdge(anchor, aHandle, nameof(EdgeKind.Handles), Provenance.Convention),
            UEdge(alpha, UId("T:Ns.Aaa"), nameof(EdgeKind.ReflectionNameCandidate), Provenance.Possible),
            UEdge(anchor, aRuntime, nameof(EdgeKind.Registers), Provenance.RuntimeUnknown)
        ];

        var bindingRecords = new[]
        {
            new BindingIncompletenessRecord("P", "src/Anchor.cs", BindingIncompletenessReason.AnalyzerLoadFailed, 9, "0.0.0"),
            new BindingIncompletenessRecord("P", "src/Anchor.cs", BindingIncompletenessReason.CompilerError, 2, "0.0.0")
        };

        (string Kind, string Ids)[] expected =
        [
            (nameof(EdgeKind.ReflectionNameCandidate), $"{alpha},{UId("T:Ns.Aaa")}"),
            (nameof(EdgeKind.ReflectionNameCandidate), $"{zed},{UId("T:Ns.Mid")}"),
            (nameof(EdgeKind.ReflectionTargetUnknown), $"{anchor},{alpha}"),
            (nameof(EdgeKind.ReflectionTargetUnknown), $"{anchor},{zed}"),
            (nameof(EdgeKind.MayDispatchTo), $"{anchor},{aImpl}"),
            (nameof(EdgeKind.MayDispatchTo), $"{anchor},{zImpl}"),
            (nameof(EdgeKind.Handles), $"{anchor},{aHandle}"),
            (nameof(EdgeKind.Registers), $"{zReg},{anchor}"),
            (nameof(EdgeKind.Registers), $"{anchor},{aRuntime}"),
            (nameof(EdgeKind.Registers), $"{anchor},{zRuntime}"),
            ("binding_incompleteness", anchor),
            ("binding_incompleteness", anchor),
            ("generated_excluded", alpha),
            ("generated_excluded", zed)
        ];

        foreach (var edges in new[] { Edges(), Edges().AsEnumerable().Reverse().ToList() })
        {
            var detector = new UncertaintyDetector(new TraversalGraph(new FakeCapsuleEdgeStore(edges), declarations, "snap", false), declarations, "snap",
                SymbolId.Parse(anchor), false, null, bindingRecords);
            var capsule = new ContextCapsule(new CapsuleAnchor(anchor, "Ns.Anchor.Run", "Method", ""));

            detector.PopulateUncertainties(capsule, []);

            Assert.Equal(expected,
                capsule.Uncertainties.SelectMany(static group => group.Items)
                    .Select(entry => (entry.RelationshipKind, string.Join(",", entry.SymbolIds))).ToArray());
            Assert.Equal(
                expected.Select(item => item.Kind).Distinct(StringComparer.Ordinal).ToArray(),
                capsule.Uncertainties.Select(group => group.Kind).ToArray());
            Assert.All(capsule.Uncertainties, group => Assert.Equal(group.Items.Count, group.Count));
            Assert.Equal(
                [
                    BindingIncompletenessReason.Describe(BindingIncompletenessReason.CompilerError, 2, "P"),
                    BindingIncompletenessReason.Describe(BindingIncompletenessReason.AnalyzerLoadFailed, 9, "P")
                ],
                BindingEntries(capsule).Select(entry => entry.Description).ToArray());
        }
    }

    [Fact]
    public void SuggestedVerification_GroupsSortedByProjectPathThenId_SuiteFirst()
    {
        var anchor = UId("M:NsProd.Anchor.Run", "ProdAsm");
        var snapshot = new SnapshotRow
        {
            SnapshotId = "snap",
            Projects =
            [
                new ProjectRow { Name = "Prod", AssemblyName = "ProdAsm", ProjectPath = "src/Prod/Prod.csproj" },
                new ProjectRow { Name = "Alpha.Tests", AssemblyName = "TestsAAsm", ProjectPath = "src/Alpha/Alpha.csproj" },
                new ProjectRow { Name = "Zeta.Tests", AssemblyName = "TestsZAsm", ProjectPath = "src\\Zeta\\Zeta.csproj" }
            ]
        };

        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(UId("M:NsTests2.ACase.ATest", "TestsAAsm"), "NsTests2.ACase.ATest");
        declarations.Add(UId("M:NsTests2.BCase.BTest", "TestsAAsm"), "NsTests2.BCase.BTest");
        declarations.Add(UId("M:NsTests.ZTests.ZTest", "TestsZAsm"), "NsTests.ZTests.ZTest");
        declarations.Add(UId("M:NsTests.ATests.ATest1", "TestsZAsm"), "NsTests.ATests.ATest1");
        declarations.Add(UId("M:NsTests.ATests.ATest2", "TestsZAsm"), "NsTests.ATests.ATest2");
        declarations.Add(UId("T:NsTests.ATests", "TestsZAsm"), "NsTests.ATests", IndexedSymbolKind.Type);

        List<EdgeRecord> Edges() =>
        [
            UEdge(anchor, UId("M:NsTests.ZTests.ZTest", "TestsZAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsTests2.BCase.BTest", "TestsAAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsTests.ATests.ATest1", "TestsZAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsTests2.ACase.ATest", "TestsAAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsTests.ATests.ATest2", "TestsZAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved)
        ];

        var expected = new[]
        {
            "full-suite",
            "project/src/Alpha/Alpha.csproj",
            "project/src/Zeta/Zeta.csproj"
        };

        foreach (var edges in new[] { Edges(), Edges().AsEnumerable().Reverse().ToList() })
        {
            var detector = new UncertaintyDetector(new TraversalGraph(new FakeCapsuleEdgeStore(edges), declarations, "snap", false), declarations, "snap",
                SymbolId.Parse(anchor), false, snapshot);
            var capsule = new ContextCapsule(new CapsuleAnchor(anchor, "NsProd.Anchor.Run", "Method", ""));
            capsule.Contracts.Rows.Add(TestRow(UId("T:NsProd.Anchor", "ProdAsm"), "NsProd.Anchor", "Type", nameof(EdgeKind.Declares)));
            capsule.Contracts.Rows.Add(TestRow(UId("M:NsTests2.ACase.ATest", "TestsAAsm"), "NsTests2.ACase.ATest", "Method", nameof(EdgeKind.TestedBy)));
            capsule.Contracts.Rows.Add(TestRow(UId("M:NsTests.ZTests.ZTest", "TestsZAsm"), "NsTests.ZTests.ZTest", "Method", nameof(EdgeKind.TestedBy)));

            detector.PopulateSuggestedVerification(capsule);

            Assert.Equal(expected, capsule.SuggestedVerification.Select(suggestion => suggestion.TestId).ToArray());
            var alphaProject = capsule.SuggestedVerification.Single(suggestion => suggestion.TestId == expected[1]);
            Assert.Equal("dotnet test \"src/Alpha/Alpha.csproj\"", alphaProject.Command);
            Assert.DoesNotContain("FullyQualifiedName", alphaProject.Command);
            Assert.Contains("src/Alpha/Alpha.csproj", alphaProject.TestName);
            Assert.Contains("2 tests", alphaProject.Description);
            var zetaProject = capsule.SuggestedVerification.Single(suggestion => suggestion.TestId == expected[2]);
            Assert.Equal("dotnet test \"src/Zeta/Zeta.csproj\"", zetaProject.Command);
            Assert.Contains("3 tests", zetaProject.Description);
        }
    }

    [Fact]
    public void SuggestedVerification_MultipleClassesInOneProject_EmitsOneProjectSuggestionWithoutPerTestReads()
    {
        var anchor = UId("M:NsProd.Anchor.Run", "ProdAsm");
        var snapshot = new SnapshotRow
        {
            SnapshotId = "snap",
            Projects =
            [
                new ProjectRow { Name = "Prod", AssemblyName = "ProdAsm", ProjectPath = "src/Prod/Prod.csproj" },
                new ProjectRow { Name = "Alpha.Tests", AssemblyName = "TestsAAsm", ProjectPath = "src\\Alpha\\Alpha.csproj" }
            ]
        };
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(UId("M:NsTests.ACase.ATest1", "TestsAAsm"), "NsTests.ACase.ATest1");
        declarations.Add(UId("M:NsTests.ACase.ATest2", "TestsAAsm"), "NsTests.ACase.ATest2");
        declarations.Add(UId("M:NsTests.BCase.BTest1", "TestsAAsm"), "NsTests.BCase.BTest1");
        List<EdgeRecord> edges =
        [
            UEdge(anchor, UId("M:NsTests.BCase.BTest1", "TestsAAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsTests.ACase.ATest2", "TestsAAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsTests.ACase.ATest1", "TestsAAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved)
        ];

        var detector = new UncertaintyDetector(new TraversalGraph(new FakeCapsuleEdgeStore(edges), declarations, "snap", false), declarations, "snap",
            SymbolId.Parse(anchor), false, snapshot);
        var capsule = new ContextCapsule(new CapsuleAnchor(anchor, "NsProd.Anchor.Run", "Method", ""));
        detector.PopulateSuggestedVerification(capsule);

        var suggestion = Assert.Single(capsule.SuggestedVerification);
        Assert.Equal("project/src/Alpha/Alpha.csproj", suggestion.TestId);
        Assert.Equal("src/Alpha/Alpha.csproj", suggestion.TestName);
        Assert.Contains("src/Alpha/Alpha.csproj", suggestion.Description);
        Assert.Contains("3 tests", suggestion.Description);
        Assert.Equal("dotnet test \"src/Alpha/Alpha.csproj\"", suggestion.Command);
        Assert.Equal(0, declarations.SymbolInfoReads);
    }

    [Fact]
    public void SuggestedVerification_SingleTestAndSingleClass_DescriptionsIncludeDistinctCounts()
    {
        var anchor = UId("M:NsProd.Anchor.Run", "ProdAsm");
        var snapshot = new SnapshotRow
        {
            SnapshotId = "snap",
            Projects =
            [
                new ProjectRow { Name = "Prod", AssemblyName = "ProdAsm", ProjectPath = "src/Prod/Prod.csproj" },
                new ProjectRow { Name = "Alpha.Tests", AssemblyName = "TestsAAsm", ProjectPath = "src/Alpha/Alpha.csproj" },
                new ProjectRow { Name = "Beta.Tests", AssemblyName = "TestsBAsm", ProjectPath = "src/Beta/Beta.csproj" }
            ]
        };
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(UId("M:NsTests.Solo.ATest", "TestsAAsm"), "NsTests.Solo.ATest");
        declarations.Add(UId("M:NsTests.Pair.BTest1", "TestsBAsm"), "NsTests.Pair.BTest1");
        declarations.Add(UId("M:NsTests.Pair.BTest2", "TestsBAsm"), "NsTests.Pair.BTest2");
        List<EdgeRecord> edges =
        [
            UEdge(anchor, UId("M:NsTests.Pair.BTest2", "TestsBAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsTests.Solo.ATest", "TestsAAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsTests.Pair.BTest1", "TestsBAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved)
        ];

        var detector = new UncertaintyDetector(new TraversalGraph(new FakeCapsuleEdgeStore(edges), declarations, "snap", false), declarations, "snap",
            SymbolId.Parse(anchor), false, snapshot);
        var capsule = new ContextCapsule(new CapsuleAnchor(anchor, "NsProd.Anchor.Run", "Method", ""));
        detector.PopulateSuggestedVerification(capsule);

        Assert.Equal(
            [UId("M:NsTests.Solo.ATest", "TestsAAsm"), UId("T:NsTests.Pair", "TestsBAsm")],
            capsule.SuggestedVerification.Select(suggestion => suggestion.TestId).ToArray());
        var solo = capsule.SuggestedVerification[0];
        Assert.Contains("FullyQualifiedName=NsTests.Solo.ATest", solo.Command);
        Assert.Contains("\"src/Alpha/Alpha.csproj\"", solo.Command);
        Assert.Contains("1 test", solo.Description);
        var pair = capsule.SuggestedVerification[1];
        Assert.Contains("FullyQualifiedName~NsTests.Pair", pair.Command);
        Assert.Contains("\"src/Beta/Beta.csproj\"", pair.Command);
        Assert.Contains("2 tests", pair.Description);
    }

    [Fact]
    public void SuggestedVerification_UnknownOrConflictingPath_GroupsByAssemblyAndClassWithSolutionFallback()
    {
        var anchor = UId("M:NsProd.Anchor.Run", "ProdAsm");
        var snapshot = new SnapshotRow
        {
            SnapshotId = "snap",
            SolutionPath = "Test.slnx",
            Projects =
            [
                new ProjectRow { Name = "Prod", AssemblyName = "ProdAsm", ProjectPath = "src/Prod/Prod.csproj" },
                new ProjectRow { Name = "One.Tests", AssemblyName = "TestsAAsm", ProjectPath = "src/One/One.csproj" },
                new ProjectRow { Name = "Two.Tests", AssemblyName = "TestsAAsm", ProjectPath = "src/Two/Two.csproj" }
            ]
        };
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(UId("M:NsTests.Solo.ATest", "TestsAAsm"), "NsTests.Solo.ATest");
        declarations.Add(UId("M:NsTests.Pair.BTest1", "TestsAAsm"), "NsTests.Pair.BTest1");
        declarations.Add(UId("M:NsTests.Pair.BTest2", "TestsAAsm"), "NsTests.Pair.BTest2");
        declarations.Add(UId("M:NsOther.First.CTest", "UnknownAsm"), "NsOther.First.CTest");
        declarations.Add(UId("M:NsOther.Second.DTest", "UnknownAsm"), "NsOther.Second.DTest");
        List<EdgeRecord> edges =
        [
            UEdge(anchor, UId("M:NsTests.Solo.ATest", "TestsAAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsTests.Pair.BTest1", "TestsAAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsTests.Pair.BTest2", "TestsAAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsOther.First.CTest", "UnknownAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            UEdge(anchor, UId("M:NsOther.Second.DTest", "UnknownAsm"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved)
        ];

        var detector = new UncertaintyDetector(new TraversalGraph(new FakeCapsuleEdgeStore(edges), declarations, "snap", false), declarations, "snap",
            SymbolId.Parse(anchor), false, snapshot);
        var capsule = new ContextCapsule(new CapsuleAnchor(anchor, "NsProd.Anchor.Run", "Method", ""));
        detector.PopulateSuggestedVerification(capsule);

        Assert.DoesNotContain(capsule.SuggestedVerification, suggestion => suggestion.TestId.StartsWith("project/", StringComparison.Ordinal));
        var solo = Assert.Single(capsule.SuggestedVerification, suggestion => suggestion.TestId == UId("M:NsTests.Solo.ATest", "TestsAAsm"));
        Assert.Contains("\"Test.slnx\"", solo.Command);
        Assert.Contains("FullyQualifiedName=NsTests.Solo.ATest", solo.Command);
        Assert.Contains("1 test", solo.Description);
        var pair = Assert.Single(capsule.SuggestedVerification, suggestion => suggestion.TestId == UId("T:NsTests.Pair", "TestsAAsm"));
        Assert.Contains("\"Test.slnx\"", pair.Command);
        Assert.Contains("FullyQualifiedName~NsTests.Pair", pair.Command);
        Assert.Contains("2 tests", pair.Description);
        Assert.Contains(capsule.SuggestedVerification, suggestion => suggestion.TestId == UId("M:NsOther.First.CTest", "UnknownAsm"));
        Assert.Contains(capsule.SuggestedVerification, suggestion => suggestion.TestId == UId("M:NsOther.Second.DTest", "UnknownAsm"));
    }
}
