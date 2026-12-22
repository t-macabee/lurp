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
