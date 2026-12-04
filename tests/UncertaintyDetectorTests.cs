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
}
