using Lurp.Storage;

namespace Lurp.Tests;

public sealed class RuntimeCalledMemberTests : IntegrationTestBase
{
    private const string FinalizerText =
        "The garbage collector calls this finalizer when an instance is collected. No code calls it.";

    private const string DeserializationText =
        "A formatter such as BinaryFormatter calls this constructor by reflection to deserialize an ISerializable type.";

    private const string AttributeText =
        "A framework reads this type from an attribute argument (typeof) and may create it through its parameterless constructor.";

    [Fact]
    public async Task Finalizer_IsUncertainDead()
    {
        var page = await IndexAsync("""
            internal sealed class LeakDetector { ~LeakDetector() {} }

            internal static class Use
            {
                internal static object Run() => new LeakDetector();
            }
            """);

        AssertVerdict(page, "M:LeakDetector.Finalize", DeadCandidateStatus.UncertainDead, "runtime_finalizer", FinalizerText);
    }

    [Fact]
    public async Task UnusedClassWithFinalizer_TypeStaysProvedDead()
    {
        var page = await IndexAsync("internal sealed class Orphan { ~Orphan() {} }");

        AssertVerdict(page, "T:Orphan", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges, null);
    }

    [Fact]
    public async Task SerializationConstructor_IsUncertainDead()
    {
        var page = await IndexAsync("""
            using System;
            using System.Runtime.Serialization;

            internal class FxException : Exception
            {
                public FxException() {}
                private FxException(SerializationInfo i, StreamingContext c) : base(i, c) {}
            }

            internal static class Use
            {
                internal static Exception Run() => new FxException();
            }
            """);

        AssertVerdict(page,
            "M:FxException.#ctor(System.Runtime.Serialization.SerializationInfo,System.Runtime.Serialization.StreamingContext)",
            DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention, DeserializationText);
    }

    [Fact]
    public async Task AttributeTypeofConstructor_IsUncertainDead()
    {
        var page = await IndexAsync(AttributeSource("[UseConfig(typeof(RunConfig))]"));

        AssertVerdict(page, "M:RunConfig.#ctor", DeadCandidateStatus.UncertainDead,
            DeadCandidateReason.FrameworkConvention, AttributeText);
    }

    [Fact]
    public async Task NestedAttributeTypeof_IsUncertainDead()
    {
        var page = await IndexAsync(AttributeSource("[UseConfigs(new[] { typeof(RunConfig) })]"));

        AssertVerdict(page, "M:RunConfig.#ctor", DeadCandidateStatus.UncertainDead,
            DeadCandidateReason.FrameworkConvention, AttributeText);
    }

    [Fact]
    public async Task TypeofOutsideAttribute_DoesNotSuppress()
    {
        var page = await IndexAsync("""
            internal class Probe { public Probe() {} }

            internal static class Use
            {
                internal static bool B(object o) => o.GetType() == typeof(Probe);
            }
            """);

        AssertVerdict(page, "M:Probe.#ctor", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges, null);
    }

    [Fact]
    public async Task PublicFinalizer_PublicSurfaceWithoutIncludePublic()
    {
        CreateProject("App", new Dictionary<string, string> { ["App.cs"] = "public class Leak { ~Leak() {} }" });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        var filtered = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);
        Assert.DoesNotContain(filtered.Candidates, c => SymbolId.DocCommentIdOf(c.SymbolId) == "M:Leak.Finalize");

        var included = store.GetDeadCandidatesPage(snapshot, null, null, null, true, false, false, 200, null);
        AssertVerdict(included, "M:Leak.Finalize", DeadCandidateStatus.UncertainDead, "runtime_finalizer", FinalizerText);
    }

    [Fact]
    public async Task CarriedAttributeSite_KeepsTheVerdict()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["App.cs"] = AttributeSource("[UseConfig(typeof(RunConfig))]"),
            ["Other.cs"] = "internal static class Other { internal static int N() => 1; }"
        });
        var first = await RunFullIndexAsync(DbPath);
        WriteFile("App", "Other.cs", "internal static class Other { internal static int N() => 2; }");
        var second = await RunIncrementalIndexAsync();
        Assert.NotEqual(first, second);

        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(second, null, null, null, false, false, false, 200, null);
        AssertVerdict(page, "M:RunConfig.#ctor", DeadCandidateStatus.UncertainDead,
            DeadCandidateReason.FrameworkConvention, AttributeText);
    }

    [Fact]
    public async Task AssemblyModuleNamedAndGenericAttributes_AreNotProvedDead()
    {
        var page = await IndexAsync(AttributeUseSource);

        string[] usedAtCompileTime =
        [
            "T:Demo.AsmActivated", "M:Demo.AsmActivated.#ctor",
            "T:Demo.ModuleActivated", "M:Demo.ModuleActivated.#ctor",
            "T:Demo.GenericAttrArg", "T:Demo.NestedAttrArg",
            "M:Demo.UseAttribute.#ctor(System.Type)",
            "P:Demo.UseAttribute.Named", "M:Demo.UseAttribute.set_Named(System.Type)",
            "F:Demo.UseAttribute.Level"
        ];
        var provedDead = page.Candidates
            .Where(static c => c.Status == DeadCandidateStatus.ProvedDead)
            .Select(static c => SymbolId.DocCommentIdOf(c.SymbolId))
            .ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(usedAtCompileTime, provedDead.Contains);
        Assert.Contains("T:Demo.Orphan", provedDead);
        AssertVerdict(page, "M:Demo.AsmActivated.#ctor", DeadCandidateStatus.UncertainDead,
            DeadCandidateReason.FrameworkConvention, AttributeText);
        AssertVerdict(page, "M:Demo.ModuleActivated.#ctor", DeadCandidateStatus.UncertainDead,
            DeadCandidateReason.FrameworkConvention, AttributeText);
    }

    [Fact]
    public async Task AssemblyAttribute_IncrementalIndexKeepsAndRemovesItsUses()
    {
        const string types = """
            using System;

            namespace Demo;

            [AttributeUsage(AttributeTargets.Assembly)]
            internal sealed class UseAttribute : Attribute { public UseAttribute(Type t) {} }

            internal sealed class AsmActivated { public AsmActivated() {} }
            """;
        CreateProject("App", new Dictionary<string, string>
        {
            ["Types.cs"] = types,
            ["Assembly.cs"] = "[assembly: Demo.Use(typeof(Demo.AsmActivated))]",
            ["Other.cs"] = "internal static class Other { internal static int N() => 1; }"
        });
        await RunFullIndexAsync(DbPath);

        WriteFile("App", "Other.cs", "internal static class Other { internal static int N() => 2; }");
        var carried = await RunIncrementalIndexAsync();
        Assert.DoesNotContain("T:Demo.AsmActivated", ProvedDead(carried));

        WriteFile("App", "Types.cs", types.Replace("UseAttribute(Type t)", "UseAttribute(object t)", StringComparison.Ordinal));
        var rebound = await RunIncrementalIndexAsync();
        Assert.DoesNotContain("M:Demo.UseAttribute.#ctor(System.Object)", ProvedDead(rebound));
        Assert.DoesNotContain("T:Demo.AsmActivated", ProvedDead(rebound));

        WriteFile("App", "Assembly.cs", "");
        var removed = await RunIncrementalIndexAsync();
        Assert.Contains("T:Demo.AsmActivated", ProvedDead(removed));
    }

    [Fact]
    public async Task AssemblyAttribute_IsOwnedByOneAssemblyNode()
    {
        CreateProject("App", new Dictionary<string, string> { ["App.cs"] = AttributeUseSource });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        var typeOfSources = store.GetEdgesByKind(snapshot, nameof(EdgeKind.ReflectionTypeRef))
            .Where(static edge => SymbolId.DocCommentIdOf(edge.TargetSymbolId) is "T:Demo.AsmActivated" or "T:Demo.ModuleActivated")
            .Select(static edge => edge.SourceSymbolId)
            .Where(static id => !id.StartsWith("T:", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, typeOfSources.Count);
        Assert.StartsWith("assembly://App,", Assert.Single(typeOfSources.Distinct()), StringComparison.Ordinal);

        var constructorCaller = Assert.Single(store.GetEdgesByKind(snapshot, nameof(EdgeKind.Calls)),
            static edge => edge.SourceSymbolId.StartsWith("assembly://", StringComparison.Ordinal) &&
                           SymbolId.DocCommentIdOf(edge.TargetSymbolId) == "M:Demo.UseAttribute.#ctor(System.Type)");
        var sites = Assert.Single(store.GetEdgeSites(snapshot,
            [(constructorCaller.SourceSymbolId, constructorCaller.TargetSymbolId, constructorCaller.Kind)])).Value;
        Assert.Equal([2, 3], sites.Select(static site => site.StartLine).Order());
    }

    private HashSet<string> ProvedDead(string snapshot)
    {
        using var store = OpenStore(DbPath);
        return store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null).Candidates
            .Where(static c => c.Status == DeadCandidateStatus.ProvedDead)
            .Select(static c => SymbolId.DocCommentIdOf(c.SymbolId))
            .ToHashSet(StringComparer.Ordinal);
    }

    private const string AttributeUseSource = """
        using System;

        [assembly: Demo.Use(typeof(Demo.AsmActivated))]
        [module: Demo.Use(typeof(Demo.ModuleActivated))]

        namespace Demo;

        [AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
        internal sealed class UseAttribute : Attribute
        {
            public int Level;
            public UseAttribute() {}
            public UseAttribute(Type t) {}
            public Type? Named { get; set; }
        }

        [AttributeUsage(AttributeTargets.Class)]
        internal sealed class UseAttribute<T> : Attribute {}

        internal sealed class AsmActivated { public AsmActivated() {} }
        internal sealed class ModuleActivated { public ModuleActivated() {} }
        internal sealed class GenericAttrArg {}
        internal sealed class NestedAttrArg {}
        internal sealed class Orphan {}

        [Use(Named = typeof(AsmActivated), Level = 1)]
        [Use<GenericAttrArg>]
        internal sealed class First {}

        [Use<System.Collections.Generic.List<NestedAttrArg>>]
        internal sealed class Second {}
        """;

    private static string AttributeSource(string attribute) => $$"""
        using System;

        internal class RunConfig { public RunConfig() {} }

        [AttributeUsage(AttributeTargets.Class)]
        internal sealed class UseConfigAttribute : Attribute { public UseConfigAttribute(Type t) {} }

        [AttributeUsage(AttributeTargets.Class)]
        internal sealed class UseConfigsAttribute : Attribute { public UseConfigsAttribute(Type[] t) {} }

        {{attribute}}
        internal class Bench {}
        """;

    private async Task<DeadCandidatePage> IndexAsync(string source)
    {
        CreateProject("App", new Dictionary<string, string> { ["App.cs"] = source });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        return store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);
    }

    private static void AssertVerdict(DeadCandidatePage page, string docCommentId, string status, string reason, string? description)
    {
        var candidate = Assert.Single(page.Candidates, c => SymbolId.DocCommentIdOf(c.SymbolId) == docCommentId);
        Assert.True(candidate.Status == status && candidate.Reason == reason,
            $"{docCommentId}: expected {status}/{reason}, got {candidate.Status}/{candidate.Reason}");
        if (description == null)
            Assert.Empty(candidate.Uncertainties);
        else
            Assert.Equal(description, Assert.Single(candidate.Uncertainties).Description);
    }
}
