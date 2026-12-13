using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;
using System.Text.Json;

namespace Lurp.Tests;

public sealed class ContextCapsuleTraversalTests : IntegrationTestBase
{
    [Fact]
    public async Task VirtualPropertyDispatch_UsesOnlyTheAccessorForTheAccess()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Members.cs"] = """
                namespace App;
                public class VBase { public virtual int Q { get => 1; set { } } }
                public class VGetOnly : VBase { public override int Q { get => 2; } }
                public class User
                {
                    public void WriteQ(VBase v) { v.Q = 3; }
                    public int ReadQ(VBase v) => v.Q;
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var baseProperty = ResolveSymbolId(snapshot, "global::App.VBase.Q");
        var overrideProperty = ResolveSymbolId(snapshot, "global::App.VGetOnly.Q");
        Check("WriteQ", [baseProperty]);
        Check("ReadQ", [baseProperty, overrideProperty]);

        void Check(string method, string[] expected)
        {
            var anchor = ResolveSymbolId(snapshot, $"global::App.User.{method}");
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, anchor, null, null),
                new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 4), store, store);
            Assert.Equal(expected.Order(), capsule.DirectCallees.Select(item => item.SymbolId).Order());
        }
    }

    [Fact]
    public async Task DispatchCandidates_ExcludeTestProjectsForProductionAnchors()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Members.cs"] = """
                namespace App;
                public interface ICounter { int Count { get; } }
                public class Counter : ICounter { public int Count => 1; }
                public class Reader { public int Read(ICounter counter) => counter.Count; }
                """
        });
        CreateProject("Checks", new Dictionary<string, string>
        {
            ["Checks.cs"] = """
                namespace Checks;
                public class Stub : App.ICounter { public int Count => 2; }
                public class Reader { public int Read(App.ICounter counter) => counter.Count; }
                """
        }, projectReferences: ["App"], metadataReferences: [typeof(Xunit.FactAttribute).Assembly.Location]);
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var contract = ResolveSymbolId(snapshot, "global::App.ICounter.Count");
        var implementation = ResolveSymbolId(snapshot, "global::App.Counter.Count");
        var stub = ResolveSymbolId(snapshot, "global::Checks.Stub.Count");
        Check("global::App.Reader.Read", [contract, implementation]);
        Check("global::Checks.Reader.Read", [contract, implementation, stub]);

        void Check(string anchorName, string[] expected)
        {
            var anchor = ResolveSymbolId(snapshot, anchorName);
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, anchor, null, null),
                new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 4), store, store);
            var page = ContextAssembler.BuildTierPage(store, store, store, snapshot, SymbolId.Parse(anchor), "direct_callees", 4, false, 0, 100);
            Assert.Equal(expected.Order(), capsule.DirectCallees.Select(item => item.SymbolId).Order());
            Assert.Equal(expected.Order(), page.Items.Select(item => item.SymbolId).Order());
        }
    }

    [Fact]
    public async Task DispatchCandidates_InheritedImplementation_RecoveredThroughSubtypeWitness()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Members.cs"] = """
                namespace App;
                public interface IFoo { void Run(); }
                public class Impl : IFoo { public void Run() { } }
                public class Base { public void Run() { } }
                public class Derived : Base, IFoo { }
                public interface IFoo2 { void Run(); }
                public class Base2 { public void Run() { } }
                public class Mid2 : Base2 { }
                public class Leaf2 : Mid2, IFoo2 { }
                public static class Caller
                {
                    public static void Call(IFoo foo) => foo.Run();
                    public static void Call2(IFoo2 foo) => foo.Run();
                    public static void CallGeneric<T>(T value) where T : class, IFoo => value.Run();
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, $"global::App.{name}");
        ContextCapsule Capsule(string anchor) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 4), store, store);

        var direct = Capsule(Id("Caller.Call")).DirectCallees;
        Assert.Equal(3, direct.Count);
        Assert.Equal(1, direct.Count(item => item.SymbolId == Id("IFoo.Run")));
        Assert.Equal(1, direct.Count(item => item.SymbolId == Id("Impl.Run")));
        Assert.Equal(1, direct.Count(item => item.SymbolId == Id("Base.Run")));
        var contract = Assert.Single(direct, item => item.SymbolId == Id("IFoo.Run"));
        Assert.True(contract.Direct);
        Assert.Equal(CapsuleRelationship.DirectCallee, contract.Relationship);
        var impl = Assert.Single(direct, item => item.SymbolId == Id("Impl.Run"));
        Assert.Equal("receiver_filtered_dispatch_candidate", impl.Provenance);
        Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, impl.Relationship);
        Assert.False(impl.Direct);
        Assert.Contains("compiler_proved", impl.InclusionReason);
        var inherited = Assert.Single(direct, item => item.SymbolId == Id("Base.Run"));
        Assert.Equal("receiver_filtered_dispatch_candidate", inherited.Provenance);
        Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, inherited.Relationship);
        Assert.False(inherited.Direct);
        Assert.Contains("possible", inherited.InclusionReason);
        Assert.Contains("Derived", inherited.InclusionReason);
        Assert.Contains("subtype", inherited.InclusionReason);

        var twoLevel = Capsule(Id("Caller.Call2")).DirectCallees;
        var leafCandidate = Assert.Single(twoLevel, item => item.SymbolId == Id("Base2.Run"));
        Assert.Equal("receiver_filtered_dispatch_candidate", leafCandidate.Provenance);
        Assert.Contains("Leaf2", leafCandidate.InclusionReason);
        Assert.Contains("subtype", leafCandidate.InclusionReason);

        var generic = Capsule(Id("Caller.CallGeneric<T>"));
        Assert.Equal([Id("IFoo.Run")], generic.DirectCallees.Select(item => item.SymbolId));
        Assert.Contains(generic.Uncertainties, item => item.RelationshipKind == "receiver_constraints_unavailable");
    }

    [Fact]
    public async Task DispatchCandidates_TestOnlySubtypeWitness_ExcludedForProductionAnchor()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Members.cs"] = """
                namespace App;
                public interface IFoo { void Run(); }
                public class Base { public void Run() { } }
                public static class Caller { public static void Call(IFoo foo) => foo.Run(); }
                """
        });
        CreateProject("Checks", new Dictionary<string, string>
        {
            ["Checks.cs"] = """
                namespace Checks;
                public class Derived : App.Base, App.IFoo { }
                public static class Caller { public static void Call(App.IFoo foo) => foo.Run(); }
                """
        }, projectReferences: ["App"], metadataReferences: [typeof(Xunit.FactAttribute).Assembly.Location]);
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, $"global::{name}");
        ContextCapsule Capsule(string anchor) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 4), store, store);

        var production = Capsule(Id("App.Caller.Call"));
        Assert.DoesNotContain(production.DirectCallees, item => item.SymbolId == Id("App.Base.Run"));

        var testAnchor = Capsule(Id("Checks.Caller.Call"));
        var candidate = Assert.Single(testAnchor.DirectCallees, item => item.SymbolId == Id("App.Base.Run"));
        Assert.Equal("receiver_filtered_dispatch_candidate", candidate.Provenance);
        Assert.Contains("Derived", candidate.InclusionReason);
    }

    [Fact]
    public async Task DispatchCandidates_UnfilteredMemberAccess_GradesByUnderlyingMapping()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Members.cs"] = """
                namespace App;
                public interface IGetter { int Value { get; } }
                public class DirectGetter : IGetter { public int Value => 1; }
                public class PlainGetter { public int Value => 2; }
                public class SubGetter : PlainGetter, IGetter { }
                public static class Reader { public static int Read(IGetter getter) => getter.Value; }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, $"global::App.{name}");
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, Id("Reader.Read"), null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 4), store, store);

        var direct = Assert.Single(capsule.DirectCallees, item => item.SymbolId == Id("DirectGetter.Value"));
        Assert.Equal("global_implementation_relation", direct.Provenance);
        Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, direct.Relationship);
        Assert.False(direct.Direct);
        var inherited = Assert.Single(capsule.DirectCallees, item => item.SymbolId == Id("PlainGetter.Value"));
        Assert.Equal("possible", inherited.Provenance);
        Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, inherited.Relationship);
        Assert.False(inherited.Direct);
        Assert.Contains("possible", inherited.InclusionReason);
    }

    [Fact]
    public async Task DispatchCandidates_ConstrainedProjection_UsesOneSubtypeForWholeAlternative()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Members.cs"] = """
                namespace App;
                public interface IFoo { void Run(); }
                public interface IExtra { void Extra(); }
                public class Lonely { public void Run() { } }
                public class SubA : Lonely, IFoo { }
                public class SubB : Lonely, IExtra { public void Extra() { } }
                public class Unrelated : IFoo { public void Run() { } }
                public static class Caller
                {
                    public static void Empty() { }
                    public static void Empty2() { }
                    public static void Empty3() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, $"global::App.{name}");
        string Constraints(params string[][] alternatives) => JsonSerializer.Serialize(alternatives);
        store.SaveEdges(snapshot, [
            new EdgeRecord
            {
                SourceSymbolId = Id("Caller.Empty"), TargetSymbolId = Id("IFoo.Run"), Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved, ExtractorVersion = VersionConstants.ExtractorVersion,
                ReceiverTypeConstraintsJson = Constraints([Id("IFoo"), Id("IExtra")])
            },
            new EdgeRecord
            {
                SourceSymbolId = Id("Caller.Empty2"), TargetSymbolId = Id("IFoo.Run"), Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved, ExtractorVersion = VersionConstants.ExtractorVersion,
                ReceiverTypeConstraintsJson = Constraints([Id("SubB")], [Id("IFoo")])
            },
            new EdgeRecord
            {
                SourceSymbolId = Id("Caller.Empty3"), TargetSymbolId = Id("IFoo.Run"), Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved, ExtractorVersion = VersionConstants.ExtractorVersion,
                ReceiverTypeConstraintsJson = Constraints([Id("Unrelated")])
            }
        ]);
        ContextCapsule Capsule(string anchor) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 4), store, store);

        var conjunction = Capsule(Id("Caller.Empty"));
        Assert.DoesNotContain(conjunction.DirectCallees, item => item.SymbolId == Id("Lonely.Run"));
        Assert.DoesNotContain(conjunction.DirectCallees, item => item.SymbolId == Id("Unrelated.Run"));

        var alternatives = Capsule(Id("Caller.Empty2"));
        var accepted = Assert.Single(alternatives.DirectCallees, item => item.SymbolId == Id("Lonely.Run"));
        Assert.Equal("receiver_filtered_dispatch_candidate", accepted.Provenance);

        var unrelatedOnly = Capsule(Id("Caller.Empty3"));
        Assert.DoesNotContain(unrelatedOnly.DirectCallees, item => item.SymbolId == Id("Lonely.Run"));
        Assert.Contains(unrelatedOnly.DirectCallees, item => item.SymbolId == Id("Unrelated.Run"));
    }

    [Fact]
    public async Task DispatchCandidates_ProvedIncompatibleAndCyclicSubtypes_AreRejectedWithoutHanging()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Members.cs"] = """
                namespace App;
                public interface IFoo { void Run(); }
                public class Lonely { public void Run() { } }
                public class SubA : Lonely, IFoo { }
                public class Lonely2 { public void Run() { } }
                public class Sub2 : Lonely2, IFoo { }
                public class CycA { public void Run() { } }
                public class CycB { public void Run() { } }
                public static class Caller { public static void Call(IFoo foo) => foo.Run(); }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, $"global::App.{name}");
        EdgeRecord Edge(string source, string target, string kind, string provenance) => new()
        {
            SourceSymbolId = source, TargetSymbolId = target, Kind = kind,
            Provenance = provenance, ExtractorVersion = VersionConstants.ExtractorVersion
        };
        store.SaveEdges(snapshot, [
            Edge(Id("IFoo.Run"), Id("Lonely2.Run"), nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved),
            Edge(Id("IFoo.Run"), Id("CycA.Run"), nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            Edge(Id("CycA"), Id("CycB"), nameof(EdgeKind.Inherits), Provenance.CompilerProved),
            Edge(Id("CycB"), Id("CycA"), nameof(EdgeKind.Inherits), Provenance.CompilerProved)
        ]);

        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, Id("Caller.Call"), null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 4), store, store);
        var accepted = Assert.Single(capsule.DirectCallees, item => item.SymbolId == Id("Lonely.Run"));
        Assert.Equal("receiver_filtered_dispatch_candidate", accepted.Provenance);
        Assert.DoesNotContain(capsule.DirectCallees, item => item.SymbolId == Id("Lonely2.Run"));
        Assert.DoesNotContain(capsule.DirectCallees, item => item.SymbolId == Id("CycA.Run"));
    }

    [Fact]
    public async Task Accessors_PreserveRoleSpecificImpactAndCapsuleWitnesses()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Members.cs"] = """
                namespace App;
                public class Members
                {
                    public int Value { get => OnGet(); set => OnSet(); }
                    public int InitOnly { init => OnInit(); }
                    public int Auto { get; set; }
                    public event System.Action Changed { add => OnAdd(); remove => OnRemove(); }
                    public int Read() => Value;
                    public int ReadAuto() => Auto;
                    public void Write() => Value = 1;
                    public void Increment() => Value++;
                    public void WriteLater() => Write();
                    public int ReadAndWriteLater() { WriteLater(); return Read(); }
                    public static Members Initialize() => new Members { InitOnly = 1 };
                    public void Subscribe(System.Action action) => Changed += action;
                    public void Unsubscribe(System.Action action) => Changed -= action;
                    private static int OnGet() => 1;
                    private static void OnSet() { }
                    private static void OnInit() { }
                    private static void OnAdd() { }
                    private static void OnRemove() { }
                }
                public interface ICounter { int Count { get; } }
                public class Counter : ICounter
                {
                    public int Count => 1;
                    public static int Read(ICounter counter) => counter.Count;
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var reachability = new ImpactReachability(store, snapshot);
        var upstreamKinds = ImpactRequest.Parse("anchor", "upstream", null, null, null, null, null).Request!.AllowedKinds;
        var downstreamKinds = ImpactRequest.Parse("anchor", "downstream", null, null, null, null, null).Request!.AllowedKinds;

        CheckAccessor("Value", "Read", "OnGet", EdgeKind.Reads, "OnSet");
        CheckAccessor("Value", "Write", "OnSet", EdgeKind.Writes, "OnGet");
        CheckAccessor("InitOnly", "Initialize", "OnInit", EdgeKind.Writes);
        CheckAccessor("Changed", "Subscribe", "OnAdd", EdgeKind.Writes);
        CheckAccessor("Changed", "Unsubscribe", "OnRemove", EdgeKind.Writes);
        Assert.DoesNotContain(Capsule(Id("ReadAuto")).DirectCallees, item => item.SymbolId == Id("Auto"));

        var combined = reachability.Trace(Id("ReadAndWriteLater"), ImpactDirection.Downstream, 6, downstreamKinds);
        Assert.Equal([nameof(EdgeKind.Calls), nameof(EdgeKind.Reads), nameof(EdgeKind.Calls)],
            combined.WitnessPath(Id("OnGet")).Select(hop => hop.EdgeKind));
        Assert.Equal([nameof(EdgeKind.Calls), nameof(EdgeKind.Calls), nameof(EdgeKind.Writes), nameof(EdgeKind.Calls)],
            combined.WitnessPath(Id("OnSet")).Select(hop => hop.EdgeKind));

        var increment = reachability.Trace(Id("Increment"), ImpactDirection.Downstream, 2, downstreamKinds);
        Assert.Equal(1, Assert.Single(increment.Symbols, item => item.SymbolId == Id("Value")).ShortestPathCount);
        Assert.Equal(nameof(EdgeKind.Reads), increment.WitnessPath(Id("OnGet"))[0].EdgeKind);
        Assert.Equal(nameof(EdgeKind.Writes), increment.WitnessPath(Id("OnSet"))[0].EdgeKind);

        string CounterId(string name) => ResolveSymbolId(snapshot, $"global::App.{name}");

        var dispatch = Capsule(CounterId("Counter.Read")).DirectCallees;
        Assert.Equal(2, dispatch.Count);
        Assert.Contains(dispatch, item => item.SymbolId == CounterId("ICounter.Count") && item.Direct == true);
        Assert.Contains(dispatch, item => item.SymbolId == CounterId("Counter.Count") &&
            item.Relationship == CapsuleRelationship.IndirectDispatchCandidate && item.Direct == false);

        string Id(string name) => ResolveSymbolId(snapshot, $"global::App.Members.{name}");

        ContextCapsule Capsule(string anchor) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 4), store, store);

        void CheckAccessor(string member, string caller, string body, EdgeKind access, string? otherBody = null)
        {
            var memberId = Id(member);
            var callerId = Id(caller);
            var bodyId = Id(body);
            var upstream = reachability.Trace(bodyId, ImpactDirection.Upstream, 4, upstreamKinds);
            Assert.Equal([nameof(EdgeKind.Calls), access.ToString()], upstream.WitnessPath(callerId).Select(hop => hop.EdgeKind));
            Assert.Contains(Capsule(bodyId).IncomingPaths, path => path.Hops.Count >= 2 &&
                path.Hops[0].TargetSymbolId == bodyId && path.Hops[1].SourceSymbolId == callerId);

            var downstream = reachability.Trace(callerId, ImpactDirection.Downstream, 4, downstreamKinds);
            Assert.Equal([access.ToString(), nameof(EdgeKind.Calls)], downstream.WitnessPath(bodyId).Select(hop => hop.EdgeKind));
            if (otherBody != null)
                Assert.DoesNotContain(downstream.Symbols, item => item.SymbolId == Id(otherBody));

            var memberTrace = reachability.Trace(memberId, ImpactDirection.Downstream, 1, downstreamKinds);
            Assert.Equal(bodyId, Assert.Single(memberTrace.WitnessPath(bodyId)).TargetSymbolId);
            var memberCapsule = Capsule(memberId);
            Assert.Contains(memberCapsule.DirectCallees, item => item.SymbolId == bodyId);
            Assert.Contains(memberCapsule.OutgoingPaths, path => path.Hops[0].TargetSymbolId == bodyId);
            Assert.Contains(Capsule(callerId).DirectCallees, item => item.SymbolId == memberId && item.EdgeKind == access.ToString());
        }
    }

    [Fact]
    public async Task DefaultDownstream_SeedsTypeMembersAndExcludesOwnershipAndTests()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Members.cs"] = """
                namespace App;
                public class Container
                {
                    public void Member() => Helper.Run();
                    public class Nested { }
                }
                public class Helper { public static void Run() { } }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::App.Container");
        var body = ResolveSymbolId(snapshot, "global::App.Helper.Run");
        var member = ResolveSymbolId(snapshot, "global::App.Container.Member");
        var request = ImpactRequest.Parse(anchor, "downstream", null, null, null, null, null).Request!;

        Assert.NotNull(request.AllowedKinds);
        Assert.DoesNotContain(nameof(EdgeKind.Declares), request.AllowedKinds);
        Assert.DoesNotContain(nameof(EdgeKind.Contains), request.AllowedKinds);
        Assert.DoesNotContain(nameof(EdgeKind.TestedBy), request.AllowedKinds);
        var reachability = new ImpactReachability(store, snapshot);
        var filtered = reachability.Trace(anchor, ImpactDirection.Downstream, 1, request.AllowedKinds);
        Assert.Equal(member, Assert.Single(filtered.WitnessPath(body)).SourceSymbolId);
        Assert.DoesNotContain(filtered.Symbols, item => item.SymbolId == member);
        Assert.Contains(reachability.Trace(anchor, ImpactDirection.Downstream, 1).Symbols, item => item.SymbolId == member);
    }

    [Fact]
    public async Task PropertyAndEventAnchors_SeedAccessorBodiesWithAnyKindFilter()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Members.cs"] = """
                namespace App;
                public class Members
                {
                    public int Value { get => OnGet(); set => OnSet(); }
                    public event System.Action Changed { add => OnAdd(); remove => OnRemove(); }
                    private static int OnGet() => 1;
                    private static void OnSet() { }
                    private static void OnAdd() { }
                    private static void OnRemove() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var reachability = new ImpactReachability(store, snapshot);
        IReadOnlySet<string>?[] filters =
        [
            null,
            new HashSet<string>(StringComparer.Ordinal) { nameof(EdgeKind.Declares), nameof(EdgeKind.Calls) }
        ];

        foreach (var allowedEdgeKinds in filters)
        {
            var value = reachability.Trace(Id("Value"), ImpactDirection.Downstream, 2, allowedEdgeKinds);
            Assert.Equal([Id("OnGet"), Id("OnSet")],
                value.Symbols.Select(item => item.SymbolId).OrderBy(id => id, StringComparer.Ordinal));

            var changed = reachability.Trace(Id("Changed"), ImpactDirection.Downstream, 2, allowedEdgeKinds);
            Assert.Equal([Id("OnAdd"), Id("OnRemove")],
                changed.Symbols.Select(item => item.SymbolId).OrderBy(id => id, StringComparer.Ordinal));
        }

        string Id(string name) => ResolveSymbolId(snapshot, $"global::App.Members.{name}");
    }

    [Fact]
    public async Task DualAccessFrontier_IsTrueWhenEitherAccessorLeavesTheWitnessPath()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Flow.cs"] = """
                namespace App;
                public class Flow
                {
                    public void Start() { DoRead(); DoWrite(); }
                    public int DoRead() => Prop;
                    public void DoWrite() => Prop = 1;
                    public int Prop { get => 1; set => OnSet(); }
                    private static void OnSet() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var reachability = new ImpactReachability(store, snapshot);

        var result = reachability.Trace(Id("Start"), ImpactDirection.Downstream, maxDepth: 2);

        var prop = Assert.Single(result.Symbols, item => item.SymbolId == Id("Prop"));
        Assert.Equal(2, prop.Depth);
        Assert.True(prop.IsFrontier);
        Assert.Contains(result.WitnessLeafPaths(), path =>
            path.Truncated && path.Hops[^1].TargetSymbolId == Id("Prop"));

        string Id(string name) => ResolveSymbolId(snapshot, $"global::App.Flow.{name}");
    }

    [Fact]
    public async Task Constructs_ReportsSynthesizedConstructorAndAttributeCallers()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Constructors.cs"] = """
                namespace App;
                public class Marker { }
                public class Explicit { public Explicit() { } }
                public class MarkerAttribute : System.Attribute { }
                [Marker]
                public class Host
                {
                    public Marker Build() => new();
                    public Explicit BuildExplicit() => new();
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        Assert.Contains(Callers("Marker"), item => item.SymbolId == Id("Host.Build") && item.EdgeKind == nameof(EdgeKind.Constructs));
        Assert.Contains(Callers("MarkerAttribute"), item => item.SymbolId == Id("Host") && item.EdgeKind == nameof(EdgeKind.Constructs));
        Assert.Single(Callers("Explicit"), item => item.SymbolId == Id("Host.BuildExplicit"));

        string Id(string name) => ResolveSymbolId(snapshot, $"global::App.{name}");

        List<CapsuleItem> Callers(string name) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, Id(name), null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 2), store, store)
            .DirectCallers;
    }

    [Fact]
    public async Task Routes_AppearOnceAtTheShallowestCallerDepth()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["DemoController.cs"] = """
                using Microsoft.AspNetCore.Mvc;
                namespace App;
                public class DemoController : ControllerBase
                {
                    [HttpGet("demo")]
                    public int Direct() => Target();

                    [HttpGet("demo")]
                    public int Indirect() => Direct();

                    private static int Target() => 1;
                }
                """
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        const string routeId = "route://GET /demo";
        var direct = Capsule("Direct", 3);
        var route = Assert.Single(direct.DirectCallers, item => item.SymbolId == routeId);
        Assert.Equal("Route", route.Kind);
        Assert.Equal(routeId, route.FullyQualifiedName);
        Assert.Null(route.Source);
        Assert.Null(route.DocumentPath);
        Assert.DoesNotContain(direct.SecondDegreeContext, item => item.SymbolId == routeId);
        Assert.DoesNotContain(Capsule("Target", 1).SecondDegreeContext, item => item.SymbolId == routeId);
        Assert.Single(Capsule("Target", 3).SecondDegreeContext, item => item.SymbolId == routeId);

        // The CLI tier page's summary omits the trailing ":" when the item carries no location.
        var directId = ResolveSymbolId(snapshot, "global::App.DemoController.Direct");
        var summary = await CliModeRunner.RunAsync("context", [
            $"--symbol={directId}", "--tier=direct_callers", "--output=summary", $"--output-dir={TestDir}"]);
        var routeLine = Assert.Single(summary.Split('\n', StringSplitOptions.RemoveEmptyEntries),
            line => line.Contains(routeId, StringComparison.Ordinal));
        Assert.Equal("  route://GET /demo  [RoutesTo/framework_derived]", routeLine.TrimEnd('\r'));

        ContextCapsule Capsule(string name, int maxHops) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, ResolveSymbolId(snapshot, $"global::App.DemoController.{name}"), null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, maxHops), store, store);
    }
}
