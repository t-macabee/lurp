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
        Assert.Equal(new[] { Id("IFoo.Run"), Id("Impl.Run"), Id("Base.Run") }.Order(), generic.DirectCallees.Select(item => item.SymbolId).Order());
        Assert.DoesNotContain(generic.Uncertainties.SelectMany(static group => group.Items), item => item.RelationshipKind == "receiver_constraints_unavailable");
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
                SourceSymbolId = Id("Caller.Empty"), TargetSymbolId = Id("IFoo.Run"), Kind = nameof(EdgeKind.StaticallyCalls),
                Provenance = Provenance.CompilerProved, ExtractorVersion = VersionConstants.ExtractorVersion
            },
            new EdgeRecord
            {
                SourceSymbolId = Id("Caller.Empty2"), TargetSymbolId = Id("IFoo.Run"), Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved, ExtractorVersion = VersionConstants.ExtractorVersion,
                ReceiverTypeConstraintsJson = Constraints([Id("SubB")], [Id("IFoo")])
            },
            new EdgeRecord
            {
                SourceSymbolId = Id("Caller.Empty2"), TargetSymbolId = Id("IFoo.Run"), Kind = nameof(EdgeKind.StaticallyCalls),
                Provenance = Provenance.CompilerProved, ExtractorVersion = VersionConstants.ExtractorVersion
            },
            new EdgeRecord
            {
                SourceSymbolId = Id("Caller.Empty3"), TargetSymbolId = Id("IFoo.Run"), Kind = nameof(EdgeKind.Calls),
                Provenance = Provenance.CompilerProved, ExtractorVersion = VersionConstants.ExtractorVersion,
                ReceiverTypeConstraintsJson = Constraints([Id("Unrelated")])
            },
            new EdgeRecord
            {
                SourceSymbolId = Id("Caller.Empty3"), TargetSymbolId = Id("IFoo.Run"), Kind = nameof(EdgeKind.StaticallyCalls),
                Provenance = Provenance.CompilerProved, ExtractorVersion = VersionConstants.ExtractorVersion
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
    public async Task AccessorDirection_RelevantTestsFollowOnlyTheUsedAccessor()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Targets.cs"] = """
                             namespace App;
                             public static class ReadOnlyTarget { public static int Run() => 0; }
                             public static class WriteOnlyTarget { public static int Run() => 0; }
                             """
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                           using Xunit;
                           using App;

                           namespace App.Tests;

                           public class Host
                           {
                               public int P
                               {
                                   get => ReadOnlyTarget.Run();
                                   set => WriteOnlyTarget.Run();
                               }
                           }

                           public class PropertyTests
                           {
                               private readonly Host _host = new();
                               [Fact] public void Getter() { _ = _host.P; }
                               [Fact] public void Setter() { _host.P = 1; }
                           }
                           """
        }, projectReferences: ["App"], packageReferences: ["xunit@2.9.3"]);
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        var readTarget = ResolveSymbolId(snapshot, "global::App.ReadOnlyTarget");
        var writeTarget = ResolveSymbolId(snapshot, "global::App.WriteOnlyTarget");
        var getter = ResolveSymbolId(snapshot, "global::App.Tests.PropertyTests.Getter");
        var setter = ResolveSymbolId(snapshot, "global::App.Tests.PropertyTests.Setter");
        ContextCapsule Capsule(string anchor) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 2), store, store);

        Assert.Equal([getter], Capsule(readTarget).RelevantTests.Select(item => item.SymbolId));
        Assert.Equal([setter], Capsule(writeTarget).RelevantTests.Select(item => item.SymbolId));
    }

    [Fact]
    public async Task PropertyDataProvider_RelevantTestsFollowOnlyTheGetter()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Targets.cs"] = """
                             namespace App;
                             public static class Reader { public static int Run() => 0; }
                             public static class Writer { public static int Run() => 0; }
                             """
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                           using System.Collections.Generic;
                           using Xunit;
                           using App;

                           namespace App.Tests;

                           public class DataTests
                           {
                               public static IEnumerable<object[]> Data
                               {
                                   get { yield return [Reader.Run()]; }
                                   set => Writer.Run();
                               }

                               [Theory, MemberData(nameof(Data))]
                               public void Theory(int value) { }

                               [Fact]
                               public void Assigns() { Data = [new object[] { 0 }]; }
                           }
                           """
        }, projectReferences: ["App"], packageReferences: ["xunit@2.9.3"]);
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        var reader = ResolveSymbolId(snapshot, "global::App.Reader");
        var writer = ResolveSymbolId(snapshot, "global::App.Writer");
        var theory = ResolveSymbolId(snapshot, "global::App.Tests.DataTests.Theory");
        var assigns = ResolveSymbolId(snapshot, "global::App.Tests.DataTests.Assigns");
        ContextCapsule Capsule(string anchor) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 2), store, store);

        Assert.Equal([theory], Capsule(reader).RelevantTests.Select(item => item.SymbolId));
        Assert.Equal([assigns], Capsule(writer).RelevantTests.Select(item => item.SymbolId));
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

    private static string Id(string docCommentId, string assembly = "Asm") =>
        SymbolId.Compose(docCommentId, assembly);

    private static EdgeRecord Edge(string source, string target, string kind, string provenance,
        string? document = null, int? startLine = null, int? startColumn = null, int? endLine = null, int? endColumn = null,
        string? constraints = null) => new()
    {
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        SnapshotId = "snap",
        ExtractorVersion = VersionConstants.ExtractorVersion,
        SourceDocumentPath = document,
        SourceStartLine = startLine,
        SourceStartColumn = startColumn,
        SourceEndLine = endLine,
        SourceEndColumn = endColumn,
        ReceiverTypeConstraintsJson = constraints
    };

    private static List<CapsuleItem> Build(IContextTierBuilder builder) => builder.Context.MaterializeCandidates(builder.Context.ListEligibleCandidates(builder));

    private static ContextTierContext TierContext(IEdgeStore edges, IDeclarationStore declarations, string anchorId, int maxHops = 3) =>
        new(edges, declarations, "snap", SymbolId.Parse(anchorId), maxHops, false);

    private static FakeCapsuleDeclarationStore ContractsDeclarations(string longSource = "")
    {
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(Id("T:Ns.Anchor"), "Ns.Anchor", IndexedSymbolKind.Type);
        declarations.Add(Id("M:Ns.Anchor.Alpha"), "Ns.Anchor.Alpha");
        declarations.Add(Id("M:Ns.Anchor.Zed"), "Ns.Anchor.Zed");
        declarations.Add(Id("T:Ns.AFace"), "Ns.AFace", IndexedSymbolKind.Type, longSource, """{"type_kind":"Interface"}""");
        declarations.Add(Id("T:Ns.ZBase"), "Ns.ZBase", IndexedSymbolKind.Type, longSource);
        declarations.Add(Id("M:Ns.AFace.Run"), "Ns.AFace.Run", IndexedSymbolKind.Method, longSource);
        declarations.Add(Id("M:Ns.ZBase.Run"), "Ns.ZBase.Run", IndexedSymbolKind.Method, longSource);
        declarations.Add(Id("T:Ns.ZFace"), "Ns.ZFace", IndexedSymbolKind.Type, longSource, """{"type_kind":"Interface"}""");
        declarations.Add(Id("M:Ns.ZFace.Run"), "Ns.ZFace.Run", IndexedSymbolKind.Method, longSource);
        return declarations;
    }

    private static List<EdgeRecord> ContractsEdges()
    {
        var anchor = Id("T:Ns.Anchor");
        var alpha = Id("M:Ns.Anchor.Alpha");
        var zed = Id("M:Ns.Anchor.Zed");
        return
        [
            Edge(anchor, Id("T:Ns.ZBase"), nameof(EdgeKind.Inherits), Provenance.Possible, "b.cs", 9, 0, 9, 1),
            Edge(Id("T:Ns.ZFace"), Id("M:Ns.ZFace.Run"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(zed, Id("M:Ns.ZBase.Run"), nameof(EdgeKind.Overrides), Provenance.CompilerProved, "a.cs", 2, 0, 2, 1),
            Edge(Id("M:Ns.ZFace.Run"), zed, nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved),
            Edge(anchor, zed, nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(alpha, Id("M:Ns.ZBase.Run"), nameof(EdgeKind.Overrides), Provenance.Possible, "a.cs", 3, 0, 3, 1),
            Edge(Id("M:Ns.AFace.Run"), alpha, nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved),
            Edge(anchor, Id("T:Ns.AFace"), nameof(EdgeKind.Implements), Provenance.CompilerProved, "a.cs", 5, 0, 5, 1),
            Edge(anchor, alpha, nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(Id("T:Ns.AFace"), Id("M:Ns.AFace.Run"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(anchor, Id("T:Ns.ZBase"), nameof(EdgeKind.Inherits), Provenance.CompilerProved, "b.cs", 1, 0, 1, 1),
            Edge(Id("M:Ns.AFace.Run"), anchor, nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved),
            Edge(Id("M:Ns.AFace.Run"), zed, nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved)
        ];
    }

    private static readonly (string SymbolId, string EdgeKind, string Provenance)[] ExpectedContracts =
    [
        ("T:Ns.AFace|Asm", nameof(EdgeKind.Implements), Provenance.CompilerProved),
        ("T:Ns.ZBase|Asm", nameof(EdgeKind.Inherits), Provenance.CompilerProved),
        ("M:Ns.AFace.Run|Asm", nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved),
        ("M:Ns.ZBase.Run|Asm", nameof(EdgeKind.Overrides), Provenance.Possible),
        ("M:Ns.ZFace.Run|Asm", nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved)
    ];

    [Fact]
    public void Contracts_ScopeThenNeighborOrder_WinningGradeIsStableUnderReversedEdges()
    {
        var declarations = ContractsDeclarations();
        var forward = Build(new ContractsTierBuilder(TierContext(new FakeCapsuleEdgeStore(ContractsEdges()), declarations, Id("T:Ns.Anchor"))));
        var reversedEdges = ContractsEdges();
        reversedEdges.Reverse();
        var reversed = Build(new ContractsTierBuilder(TierContext(new FakeCapsuleEdgeStore(reversedEdges), declarations, Id("T:Ns.Anchor"))));

        (string, string, string)[] Project(List<CapsuleItem> items) =>
            [.. items.Select(item => (item.SymbolId, item.EdgeKind, item.Provenance))];
        Assert.Equal(ExpectedContracts, Project(forward));
        Assert.Equal(ExpectedContracts, Project(reversed));
    }

    [Fact]
    public void EffectiveSymbolIds_AnchorFirstThenOrdinalDistinct_AndDeclaringTypesOrdinal()
    {
        var declarations = ContractsDeclarations();
        var typeContext = TierContext(new FakeCapsuleEdgeStore(ContractsEdges()), declarations, Id("T:Ns.Anchor"));
        Assert.Equal([Id("T:Ns.Anchor"), Id("M:Ns.Anchor.Alpha"), Id("M:Ns.Anchor.Zed")], typeContext.EffectiveSymbolIds);

        var propertyDeclarations = new FakeCapsuleDeclarationStore();
        propertyDeclarations.Add(Id("P:Ns.Holder.Value"), "Ns.Holder.Value", IndexedSymbolKind.Property);
        propertyDeclarations.SetAccessors(Id("P:Ns.Holder.Value"),
            [(Id("M:Ns.Holder.Value.set"), "set"), (Id("M:Ns.Holder.Value.get"), "get"), (Id("M:Ns.Holder.Value.get"), "get")]);
        var propertyContext = TierContext(new FakeCapsuleEdgeStore([]), propertyDeclarations, Id("P:Ns.Holder.Value"));
        Assert.Equal(
            [Id("P:Ns.Holder.Value"), Id("M:Ns.Holder.Value.get"), Id("M:Ns.Holder.Value.set")],
            propertyContext.EffectiveSymbolIds);

        var memberDeclarations = new FakeCapsuleDeclarationStore();
        memberDeclarations.Add(Id("M:Ns.Holder.Run"), "Ns.Holder.Run");
        var edges = new FakeCapsuleEdgeStore([
            Edge(Id("T:Ns.ZType"), Id("M:Ns.Holder.Run"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(Id("T:Ns.AType"), Id("M:Ns.Holder.Run"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(Id("T:Ns.ZType"), Id("M:Ns.Holder.Run"), nameof(EdgeKind.Declares), Provenance.CompilerProved)
        ]);
        var memberContext = TierContext(edges, memberDeclarations, Id("M:Ns.Holder.Run"));
        Assert.Equal([Id("T:Ns.AType"), Id("T:Ns.ZType")],
            memberContext.TraversalGraph.GetDeclaringTypeIds(Id("M:Ns.Holder.Run"), CancellationToken.None));
    }

    [Fact]
    public void DirectCallees_SiteOrderBeforeTargetId_MissingSiteLast_DispatchAfterDirect()
    {
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(Id("M:Ns.Anchor.Run"), "Ns.Anchor.Run");
        declarations.Add(Id("M:Ns.Zed.Target"), "Ns.Zed.Target");
        declarations.Add(Id("M:Ns.Alpha.Target"), "Ns.Alpha.Target");
        declarations.Add(Id("M:Ns.Mid.Target"), "Ns.Mid.Target");
        declarations.Add(Id("M:Ns.Iface.Run"), "Ns.Iface.Run");
        declarations.Add(Id("M:Ns.AImpl.Run"), "Ns.AImpl.Run");
        declarations.Add(Id("M:Ns.ZImpl.Run"), "Ns.ZImpl.Run");
        declarations.Add(Id("T:Ns.AImpl"), "Ns.AImpl", IndexedSymbolKind.Type);
        declarations.Add(Id("T:Ns.ZImpl"), "Ns.ZImpl", IndexedSymbolKind.Type);
        declarations.Add(Id("T:Ns.Iface"), "Ns.Iface", IndexedSymbolKind.Type);

        var anchor = Id("M:Ns.Anchor.Run");
        var ifaceRun = Id("M:Ns.Iface.Run");
        var constraints = "[[\"" + Id("T:Ns.Iface") + "\"]]";
        List<EdgeRecord> Edges() =>
        [
            Edge(anchor, Id("M:Ns.Mid.Target"), nameof(EdgeKind.Calls), Provenance.CompilerProved),
            Edge(ifaceRun, Id("M:Ns.ZImpl.Run"), nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            Edge(Id("T:Ns.AImpl"), Id("T:Ns.Iface"), nameof(EdgeKind.Implements), Provenance.CompilerProved),
            Edge(anchor, Id("M:Ns.Alpha.Target"), nameof(EdgeKind.Calls), Provenance.CompilerProved, "a.cs", 10, 0, 10, 10),
            Edge(Id("T:Ns.ZImpl"), Id("M:Ns.ZImpl.Run"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(anchor, ifaceRun, nameof(EdgeKind.Calls), Provenance.CompilerProved, "a.cs", 2, 0, 2, 10, constraints),
            Edge(anchor, ifaceRun, nameof(EdgeKind.StaticallyCalls), Provenance.CompilerProved, "a.cs", 2, 0, 2, 10),
            Edge(Id("T:Ns.AImpl"), Id("M:Ns.AImpl.Run"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(Id("T:Ns.ZImpl"), Id("T:Ns.Iface"), nameof(EdgeKind.Implements), Provenance.CompilerProved),
            Edge(ifaceRun, Id("M:Ns.AImpl.Run"), nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            Edge(anchor, Id("M:Ns.Zed.Target"), nameof(EdgeKind.Constructs), Provenance.Possible, "a.cs", 20, 0, 20, 5),
            Edge(anchor, Id("M:Ns.Zed.Target"), nameof(EdgeKind.Calls), Provenance.CompilerProved, "a.cs", 1, 0, 1, 10)
        ];

        var expected = new[]
        {
            Id("M:Ns.Zed.Target"), Id("M:Ns.Iface.Run"), Id("M:Ns.Alpha.Target"),
            Id("M:Ns.Mid.Target"), Id("M:Ns.AImpl.Run"), Id("M:Ns.ZImpl.Run")
        };

        foreach (var edges in new[] { Edges(), Edges().AsEnumerable().Reverse().ToList() })
        {
            var items = Build(new DirectCalleesTierBuilder(TierContext(new FakeCapsuleEdgeStore(edges), declarations, anchor)));
            Assert.Equal(expected, items.Select(item => item.SymbolId).ToArray());
            Assert.Equal(nameof(EdgeKind.Calls), items[0].EdgeKind);
            Assert.Equal(Provenance.CompilerProved, items[0].Provenance);
            Assert.Equal("receiver_filtered_dispatch_candidate", items[4].Provenance);
            Assert.Equal("receiver_filtered_dispatch_candidate", items[5].Provenance);
        }
    }

    private static FakeCapsuleDeclarationStore TiedDispatchDeclarations(int itemSourceLength)
    {
        var source = new string('x', itemSourceLength);
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(Id("M:Ns.Anchor.Run"), "Ns.Anchor.Run", IndexedSymbolKind.Method, source);
        declarations.Add(Id("M:Ns.Z.Run"), "Ns.Z.Run", IndexedSymbolKind.Method, source);
        declarations.Add(Id("T:Ns.ZFace"), "Ns.ZFace", IndexedSymbolKind.Type);
        declarations.Add(Id("M:Ns.ZImpl.Run"), "Ns.ZImpl.Run", IndexedSymbolKind.Method, source);
        declarations.Add(Id("T:Ns.ZImpl"), "Ns.ZImpl", IndexedSymbolKind.Type);
        declarations.Add(Id("P:Ns.A.Value"), "Ns.A.Value", IndexedSymbolKind.Property, source);
        declarations.Add(Id("M:Ns.A.get_Value"), "Ns.A.get_Value");
        declarations.Add(Id("M:Ns.AImpl.get_Value"), "Ns.AImpl.get_Value", IndexedSymbolKind.Method, null,
            """{"associated_symbol":"P:Ns.AImpl.Value"}""");
        declarations.Add(Id("P:Ns.AImpl.Value"), "Ns.AImpl.Value", IndexedSymbolKind.Property, source);
        declarations.SetAccessors(Id("P:Ns.A.Value"), [(Id("M:Ns.A.get_Value"), "get")]);
        return declarations;
    }

    private static List<EdgeRecord> TiedDispatchEdges()
    {
        var anchor = Id("M:Ns.Anchor.Run");
        var constraints = "[[\"" + Id("T:Ns.ZFace") + "\"]]";
        return
        [
            Edge(anchor, Id("M:Ns.Z.Run"), nameof(EdgeKind.Calls), Provenance.CompilerProved, constraints: constraints),
            Edge(anchor, Id("M:Ns.Z.Run"), nameof(EdgeKind.StaticallyCalls), Provenance.CompilerProved),
            Edge(anchor, Id("P:Ns.A.Value"), nameof(EdgeKind.Reads), Provenance.CompilerProved),
            Edge(anchor, Id("P:Ns.A.Value"), nameof(EdgeKind.StaticallyCalls), Provenance.CompilerProved),
            Edge(Id("T:Ns.ZFace"), Id("M:Ns.Z.Run"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(Id("T:Ns.ZImpl"), Id("M:Ns.ZImpl.Run"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(Id("T:Ns.ZImpl"), Id("T:Ns.ZFace"), nameof(EdgeKind.Implements), Provenance.CompilerProved),
            Edge(Id("M:Ns.Z.Run"), Id("M:Ns.ZImpl.Run"), nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            Edge(Id("M:Ns.A.get_Value"), Id("M:Ns.AImpl.get_Value"), nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved)
        ];
    }

    private static string[] ExpectedTiedDispatch() =>
    [
        Id("M:Ns.Z.Run"), Id("P:Ns.A.Value"), Id("P:Ns.AImpl.Value"), Id("M:Ns.ZImpl.Run")
    ];

    [Fact]
    public void DirectCallees_TiedDispatchSites_OrderByDispatchSource_BothInputOrders()
    {
        var declarations = TiedDispatchDeclarations(10);
        foreach (var edges in new[] { TiedDispatchEdges(), TiedDispatchEdges().AsEnumerable().Reverse().ToList() })
        {
            var items = Build(new DirectCalleesTierBuilder(
                TierContext(new FakeCapsuleEdgeStore(edges), declarations, Id("M:Ns.Anchor.Run"))));
            Assert.Equal(ExpectedTiedDispatch(), items.Select(item => item.SymbolId).ToArray());
            Assert.True(items[0].Direct == true && items[1].Direct == true);
            Assert.True(items[2].Direct == false && items[3].Direct == false);
        }
    }

    [Fact]
    public void DirectCallees_TiedDispatch_BudgetBoundaryAndPagesKeepTheDispatchSourceWinner()
    {
        var declarations = TiedDispatchDeclarations(10);

        using var store = OpenStore(DbPath);
        var edges = new FakeCapsuleEdgeStore(TiedDispatchEdges());
        var anchor = SymbolId.Parse(Id("M:Ns.Anchor.Run"));
        CapsuleTierPage Page(int offset) => ContextAssembler.BuildTierPage(
            edges, declarations, store, "snap", anchor, "direct_callees", 3, false, offset, limit: 2);

        var first = Page(0);
        Assert.Equal(0, first.Offset);
        Assert.Equal(4, first.TotalItems);
        Assert.Equal(2, first.Items.Count);
        Assert.True(first.HasMore);
        Assert.Equal(PageEnds.Limit, first.PageEnd);

        var second = Page(first.Offset + first.Items.Count);
        Assert.Equal(2, second.Offset);
        Assert.Equal(4, second.TotalItems);
        Assert.Equal(2, second.Items.Count);
        Assert.False(second.HasMore);
        Assert.Null(second.PageEnd);
        Assert.Equal(ExpectedTiedDispatch(), first.Items.Concat(second.Items).Select(item => item.SymbolId).ToArray());

        var capsule = new ContextCapsule(new CapsuleAnchor(
            Id("M:Ns.Anchor.Run"), "Ns.Anchor.Run", nameof(IndexedSymbolKind.Method), string.Empty));
        var budgetContext = TierContext(new FakeCapsuleEdgeStore(TiedDispatchEdges().AsEnumerable().Reverse().ToList()),
            declarations, Id("M:Ns.Anchor.Run"));
        var builder = new DirectCalleesTierBuilder(budgetContext);
        var expectedItems = budgetContext.MaterializeCandidates(
            budgetContext.ListEligibleCandidates(builder).Take(3).ToList());
        var control = new ContextCapsule(new CapsuleAnchor(
            Id("M:Ns.Anchor.Run"), "Ns.Anchor.Run", nameof(IndexedSymbolKind.Method), string.Empty));
        ContextAssembler.AddTierToCapsule(control, "direct_callees", expectedItems);
        ContextBudgeter.Apply(capsule, budgetContext, [builder],
            CapsuleBudgetEnforcer.Measure(control), new BindingObservation(false, false, false, false));
        Assert.Equal(
            [Id("M:Ns.Z.Run"), Id("P:Ns.A.Value"), Id("P:Ns.AImpl.Value")],
            capsule.DirectCallees.Select(item => item.SymbolId).ToArray());
    }

    [Fact]
    public void DirectCallees_SharedDispatchTarget_WinningGradeComesFromTheFirstDispatchSource()
    {
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(Id("M:Ns.Anchor.Run"), "Ns.Anchor.Run");
        declarations.Add(Id("M:Ns.Z.Run"), "Ns.Z.Run");
        declarations.Add(Id("T:Ns.ZFace"), "Ns.ZFace", IndexedSymbolKind.Type);
        declarations.Add(Id("M:Ns.Shared.Run"), "Ns.Shared.Run");
        declarations.Add(Id("T:Ns.Shared"), "Ns.Shared", IndexedSymbolKind.Type);
        declarations.Add(Id("P:Ns.A.Value"), "Ns.A.Value", IndexedSymbolKind.Property);
        declarations.Add(Id("M:Ns.A.get_Value"), "Ns.A.get_Value");
        declarations.Add(Id("M:Ns.Shared.get_Value"), "Ns.Shared.get_Value", IndexedSymbolKind.Method, null,
            """{"associated_symbol":"M:Ns.Shared.Run"}""");
        declarations.SetAccessors(Id("P:Ns.A.Value"), [(Id("M:Ns.A.get_Value"), "get")]);

        var anchor = Id("M:Ns.Anchor.Run");
        var constraints = "[[\"" + Id("T:Ns.ZFace") + "\"]]";
        List<EdgeRecord> Edges() =>
        [
            Edge(anchor, Id("M:Ns.Z.Run"), nameof(EdgeKind.Calls), Provenance.CompilerProved, constraints: constraints),
            Edge(anchor, Id("M:Ns.Z.Run"), nameof(EdgeKind.StaticallyCalls), Provenance.CompilerProved),
            Edge(anchor, Id("P:Ns.A.Value"), nameof(EdgeKind.Reads), Provenance.CompilerProved),
            Edge(anchor, Id("P:Ns.A.Value"), nameof(EdgeKind.StaticallyCalls), Provenance.CompilerProved),
            Edge(Id("T:Ns.Shared"), Id("M:Ns.Shared.Run"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(Id("T:Ns.Shared"), Id("T:Ns.ZFace"), nameof(EdgeKind.Implements), Provenance.CompilerProved),
            Edge(Id("M:Ns.Z.Run"), Id("M:Ns.Shared.Run"), nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            Edge(Id("M:Ns.A.get_Value"), Id("M:Ns.Shared.get_Value"), nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved)
        ];

        foreach (var edges in new[] { Edges(), Edges().AsEnumerable().Reverse().ToList() })
        {
            var items = Build(new DirectCalleesTierBuilder(
                TierContext(new FakeCapsuleEdgeStore(edges), declarations, anchor)));
            var shared = Assert.Single(items, item => item.SymbolId == Id("M:Ns.Shared.Run"));
            Assert.Equal("global_implementation_relation", shared.Provenance);
            Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, shared.Relationship);
            Assert.False(shared.Direct);
        }
    }

    [Fact]
    public void RegisteredImplementations_ScopeIncomingBeforeOutgoing_EachGroupSorted()
    {
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(Id("M:Ns.Anchor.Run"), "Ns.Anchor.Run");
        declarations.Add(Id("T:Ns.Anchor"), "Ns.Anchor", IndexedSymbolKind.Type);
        declarations.Add(Id("M:Ns.ZReg.Source"), "Ns.ZReg.Source");
        declarations.Add(Id("M:Ns.ADisp.Source"), "Ns.ADisp.Source");
        declarations.Add(Id("M:Ns.AHandle"), "Ns.AHandle");
        declarations.Add(Id("T:Ns.ZHandle"), "Ns.ZHandle", IndexedSymbolKind.Type);
        declarations.Add(Id("M:Ns.BReg.Source"), "Ns.BReg.Source");
        declarations.Add(Id("M:Ns.CHandle"), "Ns.CHandle");

        var anchor = Id("M:Ns.Anchor.Run");
        var anchorType = Id("T:Ns.Anchor");
        List<EdgeRecord> Edges() =>
        [
            Edge(Id("M:Ns.ZReg.Source"), anchor, nameof(EdgeKind.Registers), Provenance.RuntimeUnknown, "a.cs", 9, 0, 9, 1),
            Edge(anchorType, Id("M:Ns.CHandle"), nameof(EdgeKind.Handles), Provenance.CompilerProved),
            Edge(anchor, Id("T:Ns.ZHandle"), nameof(EdgeKind.Handles), Provenance.CompilerProved),
            Edge(Id("M:Ns.BReg.Source"), anchorType, nameof(EdgeKind.Registers), Provenance.Convention),
            Edge(anchor, anchor, nameof(EdgeKind.Registers), Provenance.Convention),
            Edge(anchor, Id("M:Ns.AHandle"), nameof(EdgeKind.Registers), Provenance.Convention),
            Edge(Id("M:Ns.ZReg.Source"), anchor, nameof(EdgeKind.Registers), Provenance.Convention, "a.cs", 1, 0, 1, 1),
            Edge(anchorType, anchor, nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(Id("M:Ns.ADisp.Source"), anchor, nameof(EdgeKind.MayDispatchTo), Provenance.Possible)
        ];

        var expected = new (string SymbolId, string EdgeKind, string Provenance)[]
        {
            (Id("M:Ns.ADisp.Source"), nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            (Id("M:Ns.ZReg.Source"), nameof(EdgeKind.Registers), Provenance.Convention),
            (Id("M:Ns.AHandle"), nameof(EdgeKind.Registers), Provenance.Convention),
            (Id("T:Ns.ZHandle"), nameof(EdgeKind.Handles), Provenance.CompilerProved),
            (Id("M:Ns.BReg.Source"), nameof(EdgeKind.Registers), Provenance.Convention),
            (Id("M:Ns.CHandle"), nameof(EdgeKind.Handles), Provenance.CompilerProved)
        };

        foreach (var edges in new[] { Edges(), Edges().AsEnumerable().Reverse().ToList() })
        {
            var items = Build(new RegisteredImplementationsTierBuilder(TierContext(new FakeCapsuleEdgeStore(edges), declarations, anchor)));
            Assert.Equal(expected, items.Select(item => (item.SymbolId, item.EdgeKind, item.Provenance)).ToArray());
        }
    }

    [Fact]
    public void SurroundingSiblings_OwnGroupBeforeOuterNestedGroup_EachGroupSorted()
    {
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(Id("T:Ns.Outer.Inner"), "Ns.Outer.Inner", IndexedSymbolKind.Type);
        declarations.Add(Id("T:Ns.Outer"), "Ns.Outer", IndexedSymbolKind.Type);
        declarations.Add(Id("M:Ns.Outer.Inner.Zed"), "Ns.Outer.Inner.Zed");
        declarations.Add(Id("M:Ns.Outer.Inner.Alpha"), "Ns.Outer.Inner.Alpha");
        declarations.Add(Id("T:Ns.Outer.Inner.Deep"), "Ns.Outer.Inner.Deep", IndexedSymbolKind.Type);
        declarations.Add(Id("T:Ns.Outer.OtherNested"), "Ns.Outer.OtherNested", IndexedSymbolKind.Type);
        declarations.Add(Id("M:Ns.Outer.SomeMember"), "Ns.Outer.SomeMember");

        var inner = Id("T:Ns.Outer.Inner");
        var outer = Id("T:Ns.Outer");
        List<EdgeRecord> Edges() =>
        [
            Edge(inner, Id("M:Ns.Outer.Inner.Zed"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(outer, Id("M:Ns.Outer.SomeMember"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(inner, Id("T:Ns.Outer.Inner.Deep"), nameof(EdgeKind.Declares), Provenance.Possible, "a.cs", 1, 0, 1, 1),
            Edge(outer, Id("T:Ns.Outer.OtherNested"), nameof(EdgeKind.Contains), Provenance.CompilerProved),
            Edge(inner, Id("M:Ns.Outer.Inner.Alpha"), nameof(EdgeKind.Declares), Provenance.CompilerProved),
            Edge(outer, inner, nameof(EdgeKind.Contains), Provenance.CompilerProved),
            Edge(inner, Id("T:Ns.Outer.Inner.Deep"), nameof(EdgeKind.Contains), Provenance.CompilerProved, "a.cs", 5, 0, 5, 1)
        ];

        var expected = new (string SymbolId, string EdgeKind)[]
        {
            (Id("M:Ns.Outer.Inner.Alpha"), nameof(EdgeKind.Declares)),
            (Id("M:Ns.Outer.Inner.Zed"), nameof(EdgeKind.Declares)),
            (Id("T:Ns.Outer.Inner.Deep"), nameof(EdgeKind.Contains)),
            (Id("T:Ns.Outer.OtherNested"), nameof(EdgeKind.Contains))
        };

        foreach (var edges in new[] { Edges(), Edges().AsEnumerable().Reverse().ToList() })
        {
            var items = Build(new SurroundingSiblingsTierBuilder(TierContext(new FakeCapsuleEdgeStore(edges), declarations, inner)));
            Assert.Equal(expected, items.Select(item => (item.SymbolId, item.EdgeKind)).ToArray());
        }
    }

    [Fact]
    public void CallersAndTests_DepthThenId_WinningProvenanceIsStableUnderReversedEdges()
    {
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var name in new[] { "Target.Run", "ACaller.Run", "ZCaller.Run", "BCaller.Run", "MCaller.Run" })
            declarations.Add(Id($"M:Ns.{name}"), $"Ns.{name}");
        declarations.Add(Id("M:Ns.ATests.ATest"), "Ns.ATests.ATest");
        declarations.Add(Id("M:Ns.ZTests.ZTest"), "Ns.ZTests.ZTest");
        declarations.Add(Id("M:Ns.BTests.BTest"), "Ns.BTests.BTest");

        var anchor = Id("M:Ns.Target.Run");
        List<EdgeRecord> Edges() =>
        [
            Edge(Id("M:Ns.ZCaller.Run"), anchor, nameof(EdgeKind.Calls), Provenance.Possible, "a.cs", 2, 0, 2, 1),
            Edge(anchor, Id("M:Ns.ZTests.ZTest"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            Edge(Id("M:Ns.MCaller.Run"), Id("M:Ns.ZCaller.Run"), nameof(EdgeKind.Calls), Provenance.CompilerProved),
            Edge(Id("M:Ns.ZCaller.Run"), anchor, nameof(EdgeKind.Calls), Provenance.Convention, "a.cs", 9, 0, 9, 1),
            Edge(Id("M:Ns.ACaller.Run"), anchor, nameof(EdgeKind.Calls), Provenance.CompilerProved, "a.cs", 1, 0, 1, 1),
            Edge(anchor, Id("M:Ns.ATests.ATest"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            Edge(Id("M:Ns.BCaller.Run"), Id("M:Ns.ACaller.Run"), nameof(EdgeKind.Calls), Provenance.CompilerProved),
            Edge(Id("M:Ns.ACaller.Run"), Id("M:Ns.BTests.BTest"), nameof(EdgeKind.TestedBy), Provenance.CompilerProved)
        ];

        foreach (var edges in new[] { Edges(), Edges().AsEnumerable().Reverse().ToList() })
        {
            var context = TierContext(new FakeCapsuleEdgeStore(edges), declarations, anchor);
            var direct = Build(new DirectCallersTierBuilder(context));
            Assert.Equal([Id("M:Ns.ACaller.Run"), Id("M:Ns.ZCaller.Run")], direct.Select(item => item.SymbolId).ToArray());
            Assert.Equal(Provenance.Convention, direct.Single(item => item.SymbolId == Id("M:Ns.ZCaller.Run")).Provenance);

            var second = Build(new SecondDegreeContextTierBuilder(context));
            Assert.Equal([Id("M:Ns.BCaller.Run"), Id("M:Ns.MCaller.Run")], second.Select(item => item.SymbolId).ToArray());

            var tests = Build(new RelevantTestsTierBuilder(context));
            Assert.Equal(
                [Id("M:Ns.ATests.ATest"), Id("M:Ns.ZTests.ZTest"), Id("M:Ns.BTests.BTest")],
                tests.Select(item => item.SymbolId).ToArray());
        }
    }

    [Fact]
    public void LikelyChangeSites_TiedRankAndPath_FinishWithRoleAndSymbolId()
    {
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(Id("M:Ns.Anchor.Run"), "Ns.Anchor.Run", IndexedSymbolKind.Method, "anchor", null, "same.cs", 1);
        declarations.Add(Id("M:Ns.ACaller.Run"), "Ns.ACaller.Run", IndexedSymbolKind.Method, "a", null, "same.cs", 5);
        declarations.Add(Id("M:Ns.ZCaller.Run"), "Ns.ZCaller.Run", IndexedSymbolKind.Method, "z", null, "same.cs", 6);
        declarations.Add(Id("M:Ns.BReg.Source"), "Ns.BReg.Source", IndexedSymbolKind.Method, "b", null, "same.cs", 7);
        declarations.Add(Id("M:Ns.YReg.Source"), "Ns.YReg.Source", IndexedSymbolKind.Method, "y", null, "same.cs", 8);

        var anchor = Id("M:Ns.Anchor.Run");
        var edges = new FakeCapsuleEdgeStore(
        [
            Edge(Id("M:Ns.YReg.Source"), anchor, nameof(EdgeKind.Registers), Provenance.Convention),
            Edge(Id("M:Ns.ZCaller.Run"), anchor, nameof(EdgeKind.Calls), Provenance.CompilerProved),
            Edge(Id("M:Ns.BReg.Source"), anchor, nameof(EdgeKind.Registers), Provenance.Convention),
            Edge(Id("M:Ns.ACaller.Run"), anchor, nameof(EdgeKind.Calls), Provenance.CompilerProved)
        ]);

        var capsule = ContextAssembler.ResolveAndAssemble(edges, declarations,
            new ContextLookup("snap", anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 2));

        (string Path, int Rank, string Role, string SymbolId)[] expected =
        [
            ("same.cs", 0, "anchor", Id("M:Ns.Anchor.Run")),
            ("same.cs", 1, "direct caller", Id("M:Ns.ACaller.Run")),
            ("same.cs", 1, "direct caller", Id("M:Ns.ZCaller.Run")),
            ("same.cs", 2, "composition point", Id("M:Ns.BReg.Source")),
            ("same.cs", 2, "composition point", Id("M:Ns.YReg.Source"))
        ];
        Assert.Equal(expected, capsule.LikelyChangeSites.Select(site => (site.Path, site.Rank, site.Role, site.SymbolId)).ToArray());
    }

    [Fact]
    public void BudgetCut_KeepsHandSortedFirstItemUnderReversedEdges()
    {
        var declarations = ContractsDeclarations(new string('x', 300));
        var edges = ContractsEdges();
        edges.Reverse();
        var context = TierContext(new FakeCapsuleEdgeStore(edges), declarations, Id("T:Ns.Anchor"));
        var capsule = new ContextCapsule(new CapsuleAnchor(Id("T:Ns.Anchor"), "Ns.Anchor", "Type", ""));

        var full = new ContextCapsule(new CapsuleAnchor(Id("T:Ns.Anchor"), "Ns.Anchor", "Type", ""));
        ContextBudgeter.Apply(full, context, [new ContractsTierBuilder(context)], 1_000_000,
            new BindingObservation(true, false, false, false));
        var control = new ContextCapsule(new CapsuleAnchor(Id("T:Ns.Anchor"), "Ns.Anchor", "Type", ""));
        ContextAssembler.AddTierToCapsule(control, "contracts", [full.Contracts[0]]);
        ContextBudgeter.Apply(capsule, context, [new ContractsTierBuilder(context)],
            CapsuleBudgetEnforcer.Measure(control), new BindingObservation(true, false, false, false));

        var kept = Assert.Single(capsule.Contracts);
        Assert.Equal(Id("T:Ns.AFace"), kept.SymbolId);
        Assert.Contains(capsule.OmittedTiers, entry => entry is { Category: "contracts", Reason: "budget_exhausted" });
    }
}

internal sealed class FakeCapsuleEdgeStore(List<EdgeRecord> edges, List<AnnotationRecord>? annotations = null) : IEdgeStore
{
    public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default)
    {
        var filtered = edges.Where(edge => edge.SnapshotId == snapshotId);
        if (symbolId != null)
            filtered = filtered.Where(edge => edge.SourceSymbolId == symbolId || edge.TargetSymbolId == symbolId);
        return [.. filtered];
    }

    public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
        IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default) =>
        FakeEdgePages.ReadIncomingPage(edges, snapshotId, ownerIds, kinds, after, cancellationToken);

    public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
        OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default) =>
        FakeEdgePages.ReadOutgoingPage(edges, snapshotId, ownerIds, kinds, after, cancellationToken);

    public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
        FakeEdgePages.CountIncoming(edges, snapshotId, ownerIds, kinds);

    public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
        FakeEdgePages.CountOutgoing(edges, snapshotId, ownerIds, kinds);

    public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
        bool includeGenerated, CancellationToken cancellationToken = default) =>
        FakeEdgePages.ReadScopedEvidence(edges, snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);

    public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
        string snapshotId, IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edgeTriples)
    {
        var wanted = edgeTriples.ToHashSet();
        return edges
            .Where(edge => edge.SnapshotId == snapshotId && wanted.Contains((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)))
            .GroupBy(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind))
            .ToDictionary(group => group.Key, group => group.SelectMany(edge => edge.Sites).ToList());
    }

    public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
        string snapshotId, IEnumerable<EdgeRecord> records, bool includeGenerated)
    {
        var wanted = records.Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)).ToHashSet();
        var result = new Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>>();
        foreach (var edge in edges.Where(edge => edge.SnapshotId == snapshotId &&
                     wanted.Contains((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind))))
        {
            var evidences = new List<EdgeSiteEvidence>();
            if (edge.Evidence.Count > 0)
                evidences.AddRange(edge.Evidence.Where(evidence => includeGenerated || !evidence.IsCrossGenerated));
            else if (edge.Sites.Count > 0)
            {
                if (includeGenerated || !edge.IsCrossGenerated)
                    evidences.AddRange(edge.Sites.Select(site =>
                        new EdgeSiteEvidence(site, edge.Provenance ?? string.Empty, edge.ExtractorVersion ?? string.Empty, false)));
            }
            else if ((includeGenerated || !edge.IsCrossGenerated) && edge.SourceDocumentPath != null &&
                     edge.SourceStartLine.HasValue && edge.SourceStartColumn.HasValue &&
                     edge.SourceEndLine.HasValue && edge.SourceEndColumn.HasValue)
            {
                evidences.Add(new EdgeSiteEvidence(
                    new EdgeSite(edge.SourceDocumentPath, edge.SourceStartLine.Value, edge.SourceStartColumn.Value,
                        edge.SourceEndLine.Value, edge.SourceEndColumn.Value),
                    edge.Provenance ?? string.Empty, edge.ExtractorVersion ?? string.Empty, false));
            }

            foreach (var evidence in evidences)
            {
                var hydrated = evidence with
                {
                    TypeArgumentsJson = evidence.TypeArgumentsJson ?? edge.TypeArgumentsJson,
                    ReceiverTypeConstraintsJson = evidence.ReceiverTypeConstraintsJson ?? edge.ReceiverTypeConstraintsJson
                };
                var record = edge.WithSites([hydrated.Site], hydrated.TypeArgumentsJson,
                    hydrated.ReceiverTypeConstraintsJson, [hydrated], hydrated);
                var key = (record.SourceSymbolId, record.TargetSymbolId, record.Kind);
                if (!result.TryGetValue(key, out var list))
                    result[key] = list = [];
                list.Add(record);
            }
        }
        return result;
    }

    public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null) => annotations ?? [];

    public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default)
    {
        var wanted = symbolIds.ToHashSet(StringComparer.Ordinal);
        return [.. edges.Where(edge => edge.SnapshotId == snapshotId &&
            (wanted.Contains(edge.SourceSymbolId) || wanted.Contains(edge.TargetSymbolId)))];
    }
}

internal sealed class FakeCapsuleDeclarationStore : IDeclarationStore
{
    private readonly Dictionary<string, IndexedSymbolInfo> _symbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string SymbolId, string AccessorKind)>> _accessors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DeclarationLocation>> _locations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DeclarationSourceSpan>> _spans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DeclarationPart>> _parts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeclarationDocument> _documents = new(StringComparer.Ordinal);

    internal HashSet<string> GeneratedOnly { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> ThrowOnParts { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> ThrowOnDocumentVersions { get; } = new(StringComparer.Ordinal);
    internal List<List<string>> PartsRequests { get; } = [];
    internal List<List<string>> DocumentRequests { get; } = [];

    internal int SymbolInfoReads { get; private set; }

    internal void Add(string symbolId, string fullyQualifiedName, IndexedSymbolKind kind = IndexedSymbolKind.Method,
        string? source = null, string? metadataJson = null, string? document = null, int line = 1)
    {
        var parsed = SymbolId.TryParse(symbolId, out var symbol) ? symbol! : new SymbolId(symbolId, "fake");
        _symbols[symbolId] = new IndexedSymbolInfo(parsed, kind, fullyQualifiedName, metadataJson, 1, false);
        _sources[symbolId] = source;
        _locations[symbolId] = document == null ? [] : [new DeclarationLocation(document, line, 0, line, 10, false)];
        if (source == null && document == null)
            return;
        var versionId = "fake:" + symbolId;
        var prefix = document == null ? string.Empty : new string('\n', Math.Max(0, line - 1));
        var content = System.Text.Encoding.UTF8.GetBytes(prefix + (source ?? string.Empty));
        var lineStarts = document == null ? null : Enumerable.Range(0, Math.Max(1, line)).ToArray();
        var start = System.Text.Encoding.UTF8.GetByteCount(prefix);
        var end = start + System.Text.Encoding.UTF8.GetByteCount(source ?? string.Empty);
        _parts[symbolId] = [new DeclarationPart(symbolId, versionId, document ?? string.Empty, false, start, end)];
        _documents[versionId] = new DeclarationDocument(versionId, content, lineStarts);
    }

    internal void AddPart(string symbolId, string source, string document, int line)
    {
        var versionId = $"fake:{symbolId}:{_parts.GetValueOrDefault(symbolId)?.Count ?? 0}";
        var prefix = new string('\n', Math.Max(0, line - 1));
        var content = System.Text.Encoding.UTF8.GetBytes(prefix + source);
        var lineStarts = Enumerable.Range(0, Math.Max(1, line)).ToArray();
        var start = System.Text.Encoding.UTF8.GetByteCount(prefix);
        var end = start + System.Text.Encoding.UTF8.GetByteCount(source);
        if (!_parts.TryGetValue(symbolId, out var parts))
            _parts[symbolId] = parts = [];
        parts.Add(new DeclarationPart(symbolId, versionId, document, false, start, end));
        _documents[versionId] = new DeclarationDocument(versionId, content, lineStarts);
    }

    internal void SetAccessors(string symbolId, List<(string SymbolId, string AccessorKind)> accessors) =>
        _accessors[symbolId] = accessors;

    public void SaveDeclarations(string snapshotId, IEnumerable<SymbolDeclaration> declarations) =>
        throw new NotSupportedException();

    public IndexedSymbolInfo? GetSymbolInfo(string symbolId, string snapshotId)
    {
        SymbolInfoReads++;
        return _symbols.GetValueOrDefault(symbolId);
    }

    public Dictionary<string, IndexedSymbolInfo> GetSymbolInfos(string snapshotId, IEnumerable<string> symbolIds,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, IndexedSymbolInfo>(StringComparer.Ordinal);
        foreach (var symbolId in symbolIds.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            SymbolInfoReads++;
            if (_symbols.TryGetValue(symbolId, out var info))
                result[symbolId] = info;
        }
        return result;
    }

    public Dictionary<string, List<(string SymbolId, string AccessorKind)>> GetAccessorsBySymbol(string snapshotId,
        IEnumerable<string> associatedSymbolIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, List<(string SymbolId, string AccessorKind)>>(StringComparer.Ordinal);
        foreach (var symbolId in associatedSymbolIds.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            result[symbolId] = _accessors.TryGetValue(symbolId, out var accessors) ? [.. accessors] : [];
        }
        return result;
    }

    public string? GetSymbolSource(string symbolId, string snapshotId, ViewKind viewKind, bool includeGenerated = false) =>
        _sources.GetValueOrDefault(symbolId);

    public IReadOnlySet<string> GetGeneratedOnlySourceSymbolIds(string snapshotId, IEnumerable<string> symbolIds) =>
        symbolIds.Where(GeneratedOnly.Contains).ToHashSet(StringComparer.Ordinal);

    public Dictionary<string, List<DeclarationSourceSpan>> GetDeclarationSourceSpans(
        string snapshotId, IEnumerable<string> symbolIds, bool includeGenerated) =>
        symbolIds.Where(_spans.ContainsKey).ToDictionary(id => id, id => _spans[id], StringComparer.Ordinal);

    public Dictionary<string, List<DeclarationPart>> GetDeclarationParts(string snapshotId, IEnumerable<string> symbolIds,
        bool includeGenerated, ViewKind view = ViewKind.Declaration, bool includeContent = false, CancellationToken cancellationToken = default)
    {
        var ids = symbolIds.Distinct(StringComparer.Ordinal).ToList();
        PartsRequests.Add(ids);
        if (ids.Any(ThrowOnParts.Contains))
            throw new InvalidOperationException("materialized a later candidate");
        var result = new Dictionary<string, List<DeclarationPart>>(StringComparer.Ordinal);
        foreach (var symbolId in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_symbols.ContainsKey(symbolId) || (!includeGenerated && GeneratedOnly.Contains(symbolId)))
                continue;
            if (_parts.TryGetValue(symbolId, out var parts))
                result[symbolId] = [.. parts];
        }
        return result;
    }

    public Dictionary<string, DeclarationDocument> GetDeclarationDocuments(string snapshotId,
        IEnumerable<string> documentVersionIds, CancellationToken cancellationToken = default)
    {
        var ids = documentVersionIds.Distinct(StringComparer.Ordinal).ToList();
        DocumentRequests.Add(ids);
        if (ids.Any(ThrowOnDocumentVersions.Contains))
            throw new InvalidOperationException("materialized a later document");
        var result = new Dictionary<string, DeclarationDocument>(StringComparer.Ordinal);
        foreach (var versionId in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_documents.TryGetValue(versionId, out var document))
                result[versionId] = document;
        }
        return result;
    }

    public Dictionary<string, SnapshotDocumentInfo> LookupSnapshotDocuments(string snapshotId, IEnumerable<string> documentPaths)
    {
        var result = new Dictionary<string, SnapshotDocumentInfo>(StringComparer.Ordinal);
        foreach (var path in documentPaths.Distinct(StringComparer.Ordinal))
        {
            foreach (var pair in _documents)
            {
                if (_locations.Values.SelectMany(locations => locations).Any(location => location.DocumentPath == path) &&
                    pair.Value.Content != null)
                {
                    result[path] = new SnapshotDocumentInfo(path, pair.Key, pair.Value.Content.Length);
                    break;
                }
            }
        }
        return result;
    }

    public string? GetContainingTypeSource(string symbolId, string snapshotId, bool includeGenerated) => null;

    public string? GetSurroundingLines(string symbolId, string snapshotId, int contextLines, bool includeGenerated) => null;

    public List<DeclarationLocation> GetDeclarationLocations(string symbolId, string snapshotId, bool includeGenerated = false) =>
        _locations.GetValueOrDefault(symbolId) ?? [];

    public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, CancellationToken cancellationToken = default) => [];

    public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) => [];

    public Dictionary<string, SymbolDiffInfo> GetSymbolDiffInfoBySymbol(string snapshotId, CancellationToken cancellationToken = default) => [];

    public List<string> GetSymbolIdsByDocumentVersionIds(string snapshotId, IEnumerable<string> documentVersionIds) =>
        throw new NotSupportedException();

    public NavigationTarget? NavigateToLocation(string relativePath, int line, string snapshotId, bool includeGenerated = false) => null;
}
