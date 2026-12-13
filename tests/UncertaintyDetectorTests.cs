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

        Assert.DoesNotContain(Capsule("KnownTarget").Uncertainties, u => u.RelationshipKind == "ReflectionTargetUnknown");
        Assert.Single(Capsule("UnknownTarget").Uncertainties, u => u.RelationshipKind == "ReflectionTargetUnknown");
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

        Assert.DoesNotContain(Capsule(false).Uncertainties, u => u.RelationshipKind == "ReflectionNameCandidate");
        Assert.Contains(Capsule(true).Uncertainties, u => u.RelationshipKind == "ReflectionNameCandidate");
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
        Assert.Single(capsule.Uncertainties, static u => u.RelationshipKind == "ReflectionTargetUnknown");
        Assert.Single(capsule.Uncertainties, static u => u.RelationshipKind == "ReflectionNameCandidate");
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
                                   services.AddSingleton<IFoo>(_ => new Foo());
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

        Assert.Single(capsule.Uncertainties, static u => u.RelationshipKind == "Registers");
        Assert.Single(capsule.Uncertainties, static u => u.RelationshipKind == "MayDispatchTo");
    }

    private sealed class BindingReader(List<BindingIncompletenessRecord> records) : IBindingIncompletenessStore
    {
        public List<BindingIncompletenessRecord> GetBindingIncompleteness(string snapshotId, string? projectName) => records;
    }

    private static BindingIncompletenessRecord Loss(string project, string? documentPath, int count) =>
        new(project, documentPath, BindingIncompletenessReason.AnalyzerLoadFailed, count, "0.0.0");

    private static string BindingDescription(ContextCapsule capsule, int count, string scope) =>
        BindingIncompletenessReason.Describe(BindingIncompletenessReason.AnalyzerLoadFailed, count, scope);

    private static List<UncertaintyEntry> BindingEntries(ContextCapsule capsule) =>
        capsule.Uncertainties.Where(static entry => entry.RelationshipKind == "binding_incompleteness").ToList();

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
        Assert.DoesNotContain(excluded.DirectCallees, item => item.SymbolId == generatedCalleeId);
        Assert.Equal(BindingDescription(excluded, 2, "P"), Assert.Single(BindingEntries(excluded)).Description);

        var included = BindingCapsule(store, snapshotId, callerId, records, includeGenerated: true);
        Assert.Contains(included.DirectCallees, item => item.SymbolId == generatedCalleeId);
        Assert.Equal(BindingDescription(included, 6, "P, R"), Assert.Single(BindingEntries(included)).Description);
    }
}
