using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class SharedReachabilityTests : IntegrationTestBase
{
    private static string Id(string docCommentId, string assembly = "Asm") =>
        SymbolId.Compose(docCommentId, assembly);

    private static EdgeRecord E(string source, string target, string kind,
        string provenance = Provenance.CompilerProved, string? document = null, int? startLine = null, int? startColumn = null,
        string? receiver = null) => new()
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
        SourceEndLine = startLine,
        SourceEndColumn = startColumn,
        ReceiverTypeConstraintsJson = receiver
    };

    private static FakeCapsuleDeclarationStore Decls(params string[] ids)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var id in ids)
            declarations.Add(id, id);
        return declarations;
    }

    private static List<CapsuleItem> Build(IContextTierBuilder builder) => builder.Context.MaterializeCandidates(builder.Context.ListEligibleCandidates(builder));

    private static List<CapsuleItem> BuildCallers(ContextTierContext context, int minDepth, int maxDepth) =>
        context.MaterializeCandidates(context.ListEligibleCandidates(context.Upstream.BuildCallers(minDepth, maxDepth)));

    private static List<CapsuleItem> BuildTests(ContextTierContext context) =>
        context.MaterializeCandidates(context.ListEligibleCandidates(context.Upstream.BuildTests()));

    private static ContextTierContext Ctx(IEdgeStore edges, IDeclarationStore declarations, string anchorId, int maxHops = 5) =>
        new(edges, declarations, "snap", SymbolId.Parse(anchorId), maxHops, false);

    private static HashSet<string> Kinds(params string[] kinds) => new(kinds, StringComparer.Ordinal);

    private static HashSet<string> WithDeclares(IReadOnlySet<string> kinds)
    {
        var result = new HashSet<string>(kinds, StringComparer.Ordinal) { nameof(EdgeKind.Declares) };
        return result;
    }

    private sealed class CountingEdgeStore(List<EdgeRecord> edges) : IEdgeStore
    {
        internal List<(string Operation, string SymbolId)> Calls { get; } = [];

        public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(("GetEdges", symbolId ?? string.Empty));
            return [.. edges.Where(e => e.SnapshotId == snapshotId && (symbolId == null || e.SourceSymbolId == symbolId || e.TargetSymbolId == symbolId))];
        }

        public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            var owners = ownerIds.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
            Calls.Add((nameof(IEdgeStore.ReadIncomingPage), string.Join("\u001f", owners)));
            return FakeEdgePages.ReadIncomingPage(edges, snapshotId, owners, kinds, after, cancellationToken);
        }

        public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            var owners = ownerIds.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList();
            Calls.Add((nameof(IEdgeStore.ReadOutgoingPage), string.Join("\u001f", owners)));
            return FakeEdgePages.ReadOutgoingPage(edges, snapshotId, owners, kinds, after, cancellationToken);
        }

        public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            FakeEdgePages.CountIncoming(edges, snapshotId, ownerIds, kinds);

        public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            FakeEdgePages.CountOutgoing(edges, snapshotId, ownerIds, kinds);

        public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
            bool includeGenerated, CancellationToken cancellationToken = default)
        {
            Calls.Add((nameof(IEdgeStore.ReadScopedEvidence), anchorSymbolId));
            return FakeEdgePages.ReadScopedEvidence(edges, snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);
        }

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
            string snapshotId, IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edgeTriples) => [];

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
            string snapshotId, IEnumerable<EdgeRecord> edges, bool includeGenerated)
        {
            Calls.Add(("GetEdgesAtSites", string.Join(",", edges.Select(edge => edge.SourceSymbolId))));
            return [];
        }

        public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null) => [];

        public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) =>
            [.. edges.Where(e => e.SnapshotId == snapshotId && (symbolIds.Contains(e.SourceSymbolId) || symbolIds.Contains(e.TargetSymbolId)))];
    }

    [Fact]
    public async Task UpstreamExtensionSeeds()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Ext.cs"] = """
                namespace App;
                public interface IService { void Run(); }
                public static class Ext
                {
                    public static void Do(this IService service) { service.Run(); }
                }
                public class Outer
                {
                    public static class Inner
                    {
                        public static void Do(this IService service) { service.Run(); }
                    }
                }
                public class Callers
                {
                    public void A(IService s) => s.Do();
                    public void B(IService s) { s.Do(); s.Do(); }
                    public void C(IService s) => s.Do();
                    public void InnerA(IService s) => Outer.Inner.Do(s);
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var extType = ResolveSymbolId(snapshot, "global::App.Ext");
        var doMethod = ResolveSymbolId(snapshot, "global::App.Ext.Do");
        var receiver = ResolveSymbolId(snapshot, "global::App.IService");
        var runMethod = ResolveSymbolId(snapshot, "global::App.IService.Run");
        var aId = ResolveSymbolId(snapshot, "global::App.Callers.A");
        var bId = ResolveSymbolId(snapshot, "global::App.Callers.B");
        var cId = ResolveSymbolId(snapshot, "global::App.Callers.C");


        var stored = store.GetEdges(snapshot);
        Assert.Contains(stored, e => e.SourceSymbolId == extType && e.TargetSymbolId == doMethod && e.Kind == nameof(EdgeKind.Declares));
        Assert.Contains(stored, e => e.SourceSymbolId == receiver && e.TargetSymbolId == doMethod && e.Kind == nameof(EdgeKind.ExtensionReceiver));
        Assert.Contains(stored, e => e.SourceSymbolId == aId && e.TargetSymbolId == doMethod && e.Kind == nameof(EdgeKind.Calls));
        Assert.Contains(stored, e => e.SourceSymbolId == bId && e.TargetSymbolId == doMethod && e.Kind == nameof(EdgeKind.Calls));

        var reachability = new ImpactReachability(store, snapshot);
        var expectedDefault = new[] { aId, bId, cId, receiver }.OrderBy(id => id, StringComparer.Ordinal).ToArray();

        var fromMethodDefault = reachability.Trace(doMethod, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        var fromTypeDefault = reachability.Trace(extType, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(expectedDefault, fromMethodDefault.Symbols.Select(s => s.SymbolId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.Equal(expectedDefault, fromTypeDefault.Symbols.Select(s => s.SymbolId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.All(fromTypeDefault.Symbols, s => Assert.Equal(1, s.Depth));
        Assert.Equal(1L, fromTypeDefault.Symbols.Single(s => s.SymbolId == bId).ShortestPathCount);

        var callsOnlyType = reachability.Trace(extType, ImpactDirection.Upstream, 1, Kinds(nameof(EdgeKind.Calls)));
        Assert.Equal(new[] { aId, bId, cId }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            callsOnlyType.Symbols.Select(s => s.SymbolId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.All(callsOnlyType.Symbols, s => Assert.Equal(1L, s.ShortestPathCount));

        var explicitDeclaresCalls = reachability.Trace(extType, ImpactDirection.Upstream, 1, Kinds(nameof(EdgeKind.Calls), nameof(EdgeKind.Declares)));
        Assert.Equal(callsOnlyType.Symbols.Select(s => s.SymbolId).ToArray(), explicitDeclaresCalls.Symbols.Select(s => s.SymbolId).ToArray());

        var explicitDeclaresDefault = reachability.Trace(extType, ImpactDirection.Upstream, 1, WithDeclares(ImpactReachability.DefaultTraversalKinds));
        Assert.Equal(expectedDefault, explicitDeclaresDefault.Symbols.Select(s => s.SymbolId).OrderBy(id => id, StringComparer.Ordinal).ToArray());

        var nullKindsType = reachability.Trace(extType, ImpactDirection.Upstream, 1, null);
        Assert.Equal(expectedDefault, nullKindsType.Symbols.Select(s => s.SymbolId).OrderBy(id => id, StringComparer.Ordinal).ToArray());

        var explicitDeclaresDownstream = reachability.Trace(extType, ImpactDirection.Downstream, 2, WithDeclares(ImpactReachability.DefaultTraversalKinds));
        Assert.Equal(1, explicitDeclaresDownstream.Symbols.Single(s => s.SymbolId == doMethod).Depth);
        Assert.Equal(nameof(EdgeKind.Declares), explicitDeclaresDownstream.WitnessPath(doMethod)[0].EdgeKind);
        Assert.Equal(2, explicitDeclaresDownstream.Symbols.Single(s => s.SymbolId == runMethod).Depth);

        var defaultDownstream = reachability.Trace(extType, ImpactDirection.Downstream, 2, ImpactReachability.DefaultTraversalKinds);
        Assert.DoesNotContain(defaultDownstream.Symbols, s => s.SymbolId == doMethod);
        Assert.Equal(1, defaultDownstream.Symbols.Single(s => s.SymbolId == runMethod).Depth);

        var containerHand = Id("T:Ns.Outer");
        var nestedTypeHand = Id("T:Ns.Outer.Inner");
        var nestedMethodHand = Id("M:Ns.Outer.Inner.Do");
        var nestedCallerHand = Id("M:Ns.Caller.InnerA");
        var nestedHandEdges = new FakeCapsuleEdgeStore([
            E(containerHand, nestedTypeHand, nameof(EdgeKind.Declares)),
            E(nestedTypeHand, nestedMethodHand, nameof(EdgeKind.Declares)),
            E(nestedCallerHand, nestedMethodHand, nameof(EdgeKind.Calls))
        ]);
        var nested = new ImpactReachability(nestedHandEdges, "snap",
                Decls(containerHand, nestedTypeHand, nestedMethodHand, nestedCallerHand))
            .Trace(nestedTypeHand, ImpactDirection.Upstream, 1, Kinds(nameof(EdgeKind.Calls), nameof(EdgeKind.Declares)));
        Assert.Equal(1, nested.Symbols.Single(s => s.SymbolId == containerHand).Depth);
        Assert.Equal(nameof(EdgeKind.Declares), nested.WitnessPath(containerHand)[0].EdgeKind);
        Assert.Equal(1, nested.Symbols.Single(s => s.SymbolId == nestedCallerHand).Depth);

        var propertyId = Id("P:Ns.Holder.Value");
        var getId = Id("M:Ns.Holder.Value.get");
        var callerId = Id("M:Ns.Caller.Read");
        var bodyId = Id("M:Ns.Body.Run");
        var propertyDeclarations = Decls(propertyId, getId, callerId, bodyId);
        propertyDeclarations.Add(getId, getId, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"get","associated_symbol":"P:Ns.Holder.Value"}""");
        propertyDeclarations.SetAccessors(propertyId, [(getId, "get")]);
        var propertyEdges = new FakeCapsuleEdgeStore([
            E(callerId, getId, nameof(EdgeKind.Calls)),
            E(getId, bodyId, nameof(EdgeKind.Calls))
        ]);
        var propertyReachability = new ImpactReachability(propertyEdges, "snap", propertyDeclarations);
        var upstreamProperty = propertyReachability.Trace(propertyId, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(callerId, Assert.Single(upstreamProperty.Symbols).SymbolId);
        var downstreamProperty = propertyReachability.Trace(propertyId, ImpactDirection.Downstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(bodyId, Assert.Single(downstreamProperty.Symbols).SymbolId);

        var extHandType = Id("T:Ns.Ext");
        var extHandMethod = Id("M:Ns.Ext.Do");
        var extCaller = Id("M:Ns.Caller.A");
        var emptyCounting = new CountingEdgeStore([
            E(extHandType, extHandMethod, nameof(EdgeKind.Declares)),
            E(extCaller, extHandMethod, nameof(EdgeKind.Calls))
        ]);
        var emptyResult = new ImpactReachability(emptyCounting, "snap", Decls(extHandType, extHandMethod, extCaller))
            .Trace(extHandType, ImpactDirection.Upstream, 1, new HashSet<string>(StringComparer.Ordinal));
        Assert.Empty(emptyResult.Symbols);
        Assert.All(emptyCounting.Calls, call => Assert.Equal(nameof(IEdgeStore.ReadOutgoingPage), call.Operation));
        Assert.All(emptyCounting.Calls, call => Assert.Contains(extHandType, call.SymbolId));

        var duplicateEdges = new FakeCapsuleEdgeStore([
            E(extHandType, extHandMethod, nameof(EdgeKind.Declares)),
            E(extHandType, extHandMethod, nameof(EdgeKind.Declares)),
            E(extCaller, extHandMethod, nameof(EdgeKind.Calls))
        ]);
        var duplicateResult = new ImpactReachability(duplicateEdges, "snap", Decls(extHandType, extHandMethod, extCaller))
            .Trace(extHandType, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        var duplicateSymbol = Assert.Single(duplicateResult.Symbols);
        Assert.Equal(extCaller, duplicateSymbol.SymbolId);
        Assert.Equal(1L, duplicateSymbol.ShortestPathCount);

        var container = Id("T:Ns.Container");
        var member = Id("M:Ns.Container.Member");
        var nestedType = Id("T:Ns.Container.Nested");
        var nestedMember = Id("M:Ns.Container.Nested.Work");
        var memberCaller = Id("M:Ns.Caller.Member");
        var nestedCaller = Id("M:Ns.Caller.Nested");
        var nestedEdges = new FakeCapsuleEdgeStore([
            E(container, member, nameof(EdgeKind.Declares)),
            E(container, nestedType, nameof(EdgeKind.Contains)),
            E(nestedType, nestedMember, nameof(EdgeKind.Declares)),
            E(memberCaller, member, nameof(EdgeKind.Calls)),
            E(nestedCaller, nestedMember, nameof(EdgeKind.Calls))
        ]);
        var nestedResult = new ImpactReachability(nestedEdges, "snap",
                Decls(container, member, nestedType, nestedMember, memberCaller, nestedCaller))
            .Trace(container, ImpactDirection.Upstream, 2, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal([memberCaller], nestedResult.Symbols.Select(s => s.SymbolId).ToArray());

        var missingEdges = new FakeCapsuleEdgeStore([
            E(callerId, propertyId, nameof(EdgeKind.Calls)),
            E(getId, bodyId, nameof(EdgeKind.Calls))
        ]);
        var missingReachability = new ImpactReachability(missingEdges, "snap");
        var missingUpstream = missingReachability.Trace(propertyId, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(callerId, Assert.Single(missingUpstream.Symbols).SymbolId);
        var missingDownstream = missingReachability.Trace(propertyId, ImpactDirection.Downstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.Empty(missingDownstream.Symbols);

        var zeroCounting = new CountingEdgeStore([
            E(extHandType, extHandMethod, nameof(EdgeKind.Declares)),
            E(extCaller, extHandMethod, nameof(EdgeKind.Calls))
        ]);
        var zeroReachability = new ImpactReachability(zeroCounting, "snap", Decls(extHandType, extHandMethod, extCaller));
        Assert.Empty(zeroReachability.Trace(extHandType, ImpactDirection.Upstream, 0, null).Symbols);
        Assert.Empty(zeroReachability.Trace(extHandType, ImpactDirection.Downstream, 0, null).Symbols);
        Assert.Empty(zeroCounting.Calls);
    }

    [Fact]
    public async Task FrameworkChainContinues()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Ping.cs"] = """
                using System.Threading;
                using System.Threading.Tasks;
                using MediatR;
                using Microsoft.AspNetCore.Mvc;

                namespace App;

                public class Ping : IRequest<string> { }

                public class PingHandler : IRequestHandler<Ping, string>
                {
                    public Task<string> Handle(Ping request, CancellationToken ct) => Task.FromResult("pong");
                }

                [Route("ping")]
                public class PingController : ControllerBase
                {
                    private readonly IMediator _mediator;

                    public PingController(IMediator mediator) => _mediator = mediator;

                    [HttpGet("go")]
                    public async Task<string> Go()
                    {
                        var ping = new Ping();
                        return await _mediator.Send(ping);
                    }
                }
                """
        }, ["MediatR@12.4.1"], frameworkReferences: ["Microsoft.AspNetCore.App"]);
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        var handle = ResolveSymbolId(snapshot, "global::App.PingHandler.Handle");
        var ping = ResolveSymbolId(snapshot, "global::App.Ping");
        var action = ResolveSymbolId(snapshot, "global::App.PingController.Go");

        var stored = store.GetEdges(snapshot);
        Assert.Contains(stored, e => e.SourceSymbolId == ping && e.TargetSymbolId == handle && e.Kind == nameof(EdgeKind.Handles) && e.Provenance == Provenance.FrameworkDerived);
        Assert.Contains(stored, e => e.SourceSymbolId == action && e.TargetSymbolId == ping && e.Kind == nameof(EdgeKind.Constructs) && e.Provenance == Provenance.CompilerProved);
        var routeEdge = Assert.Single(stored, e => e.TargetSymbolId == action && e.Kind == nameof(EdgeKind.RoutesTo));
        var routeId = routeEdge.SourceSymbolId;
        Assert.StartsWith("route://", routeId, StringComparison.Ordinal);

        ContextCapsule Capsule(string anchor, int hops) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, hops), store, store);

        var capsule = Capsule(handle, 3);
        Assert.Contains(capsule.DirectCallers, item => item.SymbolId == ping && item.EdgeKind == nameof(EdgeKind.Handles));
        Assert.Contains(capsule.SecondDegreeContext, item => item.SymbolId == action && item.EdgeKind == nameof(EdgeKind.Constructs));
        Assert.Single(capsule.SecondDegreeContext, item => item.SymbolId == routeId && item.EdgeKind == nameof(EdgeKind.RoutesTo));

        var directPage = ContextAssembler.BuildTierPage(store, store, store, snapshot, SymbolId.Parse(handle), "direct_callers", 3, false, 0, 100);
        Assert.Contains(directPage.Items, item => item.SymbolId == ping);
        var secondPage = ContextAssembler.BuildTierPage(store, store, store, snapshot, SymbolId.Parse(handle), "second_degree_context", 3, false, 0, 100);
        Assert.Contains(secondPage.Items, item => item.SymbolId == action);
        Assert.Contains(secondPage.Items, item => item.SymbolId == routeId);

        var impact = new ImpactReachability(store, snapshot).Trace(handle, ImpactDirection.Upstream, 3, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(1, impact.Symbols.Single(s => s.SymbolId == ping).Depth);
        Assert.Equal(2, impact.Symbols.Single(s => s.SymbolId == action).Depth);
        Assert.Equal(3, impact.Symbols.Single(s => s.SymbolId == routeId).Depth);
        Assert.Equal(nameof(EdgeKind.Handles), impact.WitnessPath(ping)[0].EdgeKind);
        Assert.Equal(nameof(EdgeKind.Constructs), impact.WitnessPath(action)[1].EdgeKind);
        Assert.Equal(nameof(EdgeKind.RoutesTo), impact.WitnessPath(routeId)[2].EdgeKind);
    }

    [Fact]
    public async Task FrameworkChainKeepsDispatch()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Ping.cs"] = """
                using System.Threading;
                using System.Threading.Tasks;
                using MediatR;
                using Microsoft.AspNetCore.Mvc;

                namespace App;

                public class Ping : IRequest<string> { }

                public interface IPinger { string PingIt(Ping p); }

                public class Pinger : IPinger
                {
                    public string PingIt(Ping p) => "pong";
                }

                public class PingHandler : IRequestHandler<Ping, string>
                {
                    private readonly IPinger _pinger;

                    public PingHandler(IPinger pinger) => _pinger = pinger;

                    public Task<string> Handle(Ping request, CancellationToken ct) => Task.FromResult(_pinger.PingIt(request));
                }

                [Route("ping")]
                public class PingController : ControllerBase
                {
                    private readonly IMediator _mediator;

                    public PingController(IMediator mediator) => _mediator = mediator;

                    [HttpGet("go")]
                    public async Task<string> Go()
                    {
                        var ping = new Ping();
                        return await _mediator.Send(ping);
                    }
                }
                """
        }, ["MediatR@12.4.1"], frameworkReferences: ["Microsoft.AspNetCore.App"]);
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        var handle = ResolveSymbolId(snapshot, "global::App.PingHandler.Handle");
        var ping = ResolveSymbolId(snapshot, "global::App.Ping");
        var action = ResolveSymbolId(snapshot, "global::App.PingController.Go");
        var contract = ResolveSymbolId(snapshot, "global::App.IPinger.PingIt");
        var impl = ResolveSymbolId(snapshot, "global::App.Pinger.PingIt");

        var stored = store.GetEdges(snapshot);
        Assert.Contains(stored, e => e.SourceSymbolId == contract && e.TargetSymbolId == impl && e.Kind == nameof(EdgeKind.MayDispatchTo));
        Assert.Contains(stored, e => e.SourceSymbolId == handle && e.TargetSymbolId == contract && e.Kind == nameof(EdgeKind.Calls));
        Assert.Contains(stored, e => e.SourceSymbolId == handle && e.TargetSymbolId == contract && e.Kind == nameof(EdgeKind.StaticallyCalls));
        Assert.Contains(stored, e => e.SourceSymbolId == ping && e.TargetSymbolId == handle && e.Kind == nameof(EdgeKind.Handles));
        var routeEdge = Assert.Single(stored, e => e.TargetSymbolId == action && e.Kind == nameof(EdgeKind.RoutesTo));
        var routeId = routeEdge.SourceSymbolId;

        ContextCapsule Capsule(string anchor, int hops) => ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, hops), store, store);

        var capsule = Capsule(impl, 5);
        Assert.DoesNotContain(capsule.DirectCallers, item => item.SymbolId == contract);
        Assert.DoesNotContain(capsule.SecondDegreeContext, item => item.SymbolId == contract);

        var handleItem = Assert.Single(capsule.SecondDegreeContext, item => item.SymbolId == handle);
        Assert.Equal(nameof(EdgeKind.Calls), handleItem.EdgeKind);
        Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, handleItem.Relationship);
        Assert.False(handleItem.Direct);
        Assert.Equal(Provenance.Possible, handleItem.Provenance);

        var pingItem = Assert.Single(capsule.SecondDegreeContext, item => item.SymbolId == ping);
        Assert.Equal(nameof(EdgeKind.Handles), pingItem.EdgeKind);
        Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, pingItem.Relationship);
        Assert.False(pingItem.Direct);
        Assert.Equal(Provenance.FrameworkDerived, pingItem.Provenance);
        Assert.Contains(nameof(EdgeKind.MayDispatchTo), pingItem.InclusionReason);

        var actionItem = Assert.Single(capsule.SecondDegreeContext, item => item.SymbolId == action);
        Assert.Equal(nameof(EdgeKind.Constructs), actionItem.EdgeKind);
        Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, actionItem.Relationship);
        Assert.False(actionItem.Direct);
        Assert.Equal(Provenance.FrameworkDerived, actionItem.Provenance);

        var routeItem = Assert.Single(capsule.SecondDegreeContext, item => item.SymbolId == routeId);
        Assert.Equal(nameof(EdgeKind.RoutesTo), routeItem.EdgeKind);
        Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, routeItem.Relationship);
        Assert.False(routeItem.Direct);
        Assert.Equal(Provenance.FrameworkDerived, routeItem.Provenance);

        var bounded = Capsule(impl, 4);
        Assert.Contains(bounded.SecondDegreeContext, item => item.SymbolId == action);
        Assert.DoesNotContain(bounded.SecondDegreeContext, item => item.SymbolId == routeId);

        var implHand = Id("M:Ns.Pinger.PingIt");
        var contractHand = Id("M:Ns.IPinger.PingIt");
        var handleHand = Id("M:Ns.PingHandler.Handle");
        var pingHand = Id("T:Ns.Ping");
        var actionHand = Id("M:Ns.PingController.Go");
        var routeHand = "route://GET /ping/go";
        var externalHand = Id("M:Ns.External.Enter");
        var testHand = Id("M:Ns.Tests.GoTest");
        var handDeclarations = Decls(implHand, contractHand, handleHand, pingHand, actionHand, externalHand, testHand,
            Id("T:Ns.Pinger"), Id("T:Ns.IPinger"));
        var handEdges = new FakeCapsuleEdgeStore([
            E(Id("T:Ns.Pinger"), implHand, nameof(EdgeKind.Declares)),
            E(Id("T:Ns.Pinger"), Id("T:Ns.IPinger"), nameof(EdgeKind.Implements)),
            E(contractHand, implHand, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(handleHand, contractHand, nameof(EdgeKind.Calls), receiver: "[[\"" + Id("T:Ns.IPinger") + "\"]]"),
            E(handleHand, contractHand, nameof(EdgeKind.StaticallyCalls)),
            E(pingHand, handleHand, nameof(EdgeKind.Handles), Provenance.FrameworkDerived),
            E(actionHand, pingHand, nameof(EdgeKind.Constructs)),
            E(actionHand, pingHand, nameof(EdgeKind.Handles), Provenance.FrameworkDerived),
            E(pingHand, actionHand, nameof(EdgeKind.Constructs)),
            E(routeHand, actionHand, nameof(EdgeKind.RoutesTo), Provenance.FrameworkDerived),
            E(externalHand, routeHand, nameof(EdgeKind.RoutesTo), Provenance.FrameworkDerived),
            E(actionHand, testHand, nameof(EdgeKind.TestedBy))
        ]);

        var context5 = Ctx(handEdges, handDeclarations, implHand, 5);
        Assert.Empty(Build(new DirectCallersTierBuilder(context5)));
        var second5 = Build(new SecondDegreeContextTierBuilder(context5));
        Assert.Equal([handleHand, pingHand, actionHand, routeHand], second5.Select(item => item.SymbolId).ToArray());
        var handPing = Assert.Single(second5, item => item.SymbolId == pingHand);
        Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, handPing.Relationship);
        Assert.False(handPing.Direct);
        Assert.Equal(Provenance.FrameworkDerived, handPing.Provenance);
        var handAction = Assert.Single(second5, item => item.SymbolId == actionHand);
        Assert.Equal(nameof(EdgeKind.Constructs), handAction.EdgeKind);
        Assert.DoesNotContain(second5, item => item.SymbolId == externalHand);
        Assert.Equal([testHand], Build(new RelevantTestsTierBuilder(Ctx(handEdges, handDeclarations, implHand, 5))).Select(item => item.SymbolId).ToArray());

        var second6 = Build(new SecondDegreeContextTierBuilder(Ctx(handEdges, handDeclarations, implHand, 6)));
        Assert.Contains(second6, item => item.SymbolId == externalHand);
    }

    private static List<(string Path, CompilationUnitSyntax Root)> WorkspaceTrees()
    {
        var workspace = Path.Combine(TestRepoRoot.Find(), "src", "Workspace");
        return Directory.EnumerateFiles(workspace, "*.cs", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => (path, CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path).GetCompilationUnitRoot()))
            .ToList();
    }

    private static TypeDeclarationSyntax? FindType(List<(string Path, CompilationUnitSyntax Root)> trees, string name) =>
        trees.SelectMany(tree => tree.Root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            .FirstOrDefault(type => type.Identifier.ValueText == name);

    private static MethodDeclarationSyntax? FindMethod(TypeDeclarationSyntax type, string name) =>
        type.Members.OfType<MethodDeclarationSyntax>().FirstOrDefault(method => method.Identifier.ValueText == name);

    private static bool Invokes(MethodDeclarationSyntax? method, string name) =>
        method != null && method.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Any(invocation => invocation.Expression is MemberAccessExpressionSyntax access
                ? access.Name.Identifier.ValueText == name
                : invocation.Expression is IdentifierNameSyntax identifier && identifier.Identifier.ValueText == name);

    private static bool NewsUp(MethodDeclarationSyntax? method, string typeName) =>
        method != null && method.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Any(creation => creation.Type is IdentifierNameSyntax identifier && identifier.Identifier.ValueText == typeName);

    private static bool IsDepthLoop(StatementSyntax loop)
    {
        var text = loop.ToString();
        var callsExpansion = loop.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Any(invocation =>
            {
                var name = invocation.Expression switch
                {
                    MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
                    IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                    _ => string.Empty
                };
                return name.Contains("xpand", StringComparison.OrdinalIgnoreCase);
            });
        return callsExpansion &&
               (text.Contains("completedDepth", StringComparison.OrdinalIgnoreCase) ||
                System.Text.RegularExpressions.Regex.IsMatch(text, @"\blevel\s*=", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    }

    [Fact]
    public void OnlyOneReachabilityLoop()
    {
        var trees = WorkspaceTrees();
        Assert.Null(FindType(trees, "ContextUpstreamWalk"));
        Assert.False(File.Exists(Path.Combine(TestRepoRoot.Find(), "src", "Workspace", "ContextUpstreamWalk.cs")));

        var depthLoops = new List<(string TypeName, string Path)>();
        foreach (var (path, root) in trees)
        {
            foreach (var loop in root.DescendantNodes().OfType<StatementSyntax>()
                         .Where(node => node is ForStatementSyntax or ForEachStatementSyntax or WhileStatementSyntax))
            {
                if (!IsDepthLoop(loop))
                    continue;
                var type = loop.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                depthLoops.Add((type?.Identifier.ValueText ?? string.Empty, path));
            }
        }

        var foundLoop = Assert.Single(depthLoops);
        Assert.Equal("ReachabilityWalk", foundLoop.TypeName);
        Assert.Equal("ReachabilityWalk.cs", Path.GetFileName(foundLoop.Path));

        var walk = FindType(trees, "ReachabilityWalk");
        Assert.NotNull(walk);
        Assert.NotNull(FindMethod(walk!, "AdvanceTo"));

        var impact = FindType(trees, "ImpactReachability");
        var trace = FindMethod(impact!, "Trace");
        Assert.True(NewsUp(trace, "ReachabilityWalk") || Invokes(trace, "ReachabilityWalk"), "ImpactReachability.Trace must construct the shared walk.");
        Assert.True(Invokes(trace, "AdvanceTo"), "ImpactReachability.Trace must advance the shared walk.");

        var projection = FindType(trees, "ContextUpstreamProjection");
        Assert.NotNull(projection);
        Assert.Contains(projection!.Members.OfType<ConstructorDeclarationSyntax>(), ctor =>
            ctor.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Any(creation => creation.Type is IdentifierNameSyntax identifier && identifier.Identifier.ValueText == "ReachabilityWalk"));
        Assert.Contains(projection.DescendantNodes().OfType<MethodDeclarationSyntax>(), method => Invokes(method, "AdvanceTo"));

        var tierContext = FindType(trees, "ContextTierContext");
        var upstream = tierContext!.Members.OfType<PropertyDeclarationSyntax>()
            .Single(property => property.Identifier.ValueText == "Upstream");
        Assert.Equal("ContextUpstreamProjection", upstream.Type.ToString());
    }

    [Fact]
    public void OneSeedResolver()
    {
        var trees = WorkspaceTrees();
        var seedMethods = trees
            .SelectMany(tree => tree.Root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            .SelectMany(type => type.Members.OfType<MethodDeclarationSyntax>()
                .Where(method => method.Identifier.ValueText == "ResolveSeeds")
                .Select(method => (TypeName: type.Identifier.ValueText, Method: method)))
            .ToList();
        var resolver = Assert.Single(seedMethods);
        Assert.Equal("SeedResolver", resolver.TypeName);

        var walk = FindType(trees, "ReachabilityWalk");
        Assert.NotNull(walk);
        Assert.Contains(walk!.DescendantNodes().OfType<MethodDeclarationSyntax>(), method => Invokes(method, "ResolveSeeds"));

        var tierContext = FindType(trees, "ContextTierContext");
        var effective = FindMethod(tierContext!, "ComputeEffectiveSymbolIds");
        if (effective != null)
        {
            Assert.True(Invokes(effective, "ResolveSeeds"), "EffectiveSymbolIds must delegate to the shared seed resolver.");
            Assert.DoesNotContain("ReadIncoming", effective.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("ReadOutgoing", effective.ToString(), StringComparison.Ordinal);
        }
        else
        {
            var effectiveProperty = tierContext!.Members.OfType<PropertyDeclarationSyntax>()
                .Single(property => property.Identifier.ValueText == "EffectiveSymbolIds");
            Assert.Contains("ResolveSeeds", effectiveProperty.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("ReadIncoming", effectiveProperty.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("ReadOutgoing", effectiveProperty.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EqualInputsEqualReach()
    {
        void Compare(List<EdgeRecord> edges, FakeCapsuleDeclarationStore declarations, string anchor, int maxDepth,
            params (string Id, int Depth)[] expected)
        {
            var expectedOrdered = expected.OrderBy(pair => pair.Id, StringComparer.Ordinal).ToArray();
            foreach (var reversed in new[] { false, true })
            {
                var graphEdges = reversed ? edges.AsEnumerable().Reverse().ToList() : edges;
                var edgeStore = new FakeCapsuleEdgeStore(graphEdges);

                var impact = new ImpactReachability(edgeStore, "snap", declarations)
                    .Trace(anchor, ImpactDirection.Upstream, maxDepth, ContextUpstreamProjection.TierKinds);
                var impactPairs = impact.Symbols.Select(s => (s.SymbolId, s.Depth))
                    .OrderBy(pair => pair.SymbolId, StringComparer.Ordinal).ToArray();
                Assert.Equal(expectedOrdered, impactPairs.Select(pair => (pair.SymbolId, pair.Depth)).ToArray());

                var context = Ctx(edgeStore, declarations, anchor, maxDepth);
                var seeds = context.Upstream.Seeds.ToHashSet(StringComparer.Ordinal);
                var tierPairs = context.Upstream.Coverage
                    .Where(pair => !seeds.Contains(pair.Key))
                    .Select(pair => (pair.Key, pair.Value))
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
                Assert.Equal(expectedOrdered, tierPairs);
                Assert.Equal(impact.Symbols.Count, tierPairs.Length);
            }
        }

        var a = Id("M:Ns.A.Run");
        var b = Id("M:Ns.B.Run");
        var c = Id("M:Ns.C.Run");
        var d = Id("M:Ns.D.Run");
        var chain = new List<EdgeRecord>
        {
            E(b, a, "Calls"), E(c, b, "Calls"), E(d, c, "Calls")
        };
        var chainDecls = Decls(a, b, c, d);
        Compare(chain, chainDecls, a, 1, (b, 1));
        Compare(chain, chainDecls, a, 2, (b, 1), (c, 2));
        Compare(chain, chainDecls, a, 3, (b, 1), (c, 2), (d, 3));

        var diamond = new List<EdgeRecord>
        {
            E(b, a, "Calls"), E(c, a, "Calls"), E(d, b, "Calls"), E(d, c, "Calls")
        };
        Compare(diamond, chainDecls, a, 2, (b, 1), (c, 1), (d, 2));

        var parallel = new List<EdgeRecord>
        {
            E(b, a, "Calls"), E(b, a, "Constructs"), E(c, b, "Calls"), E(c, b, "Reads")
        };
        Compare(parallel, chainDecls, a, 2, (b, 1), (c, 2));

        var cycle = new List<EdgeRecord>
        {
            E(b, a, "Calls"), E(c, b, "Calls"), E(b, c, "Calls"), E(d, c, "Calls")
        };
        Compare(cycle, chainDecls, a, 4, (b, 1), (c, 2), (d, 3));

        var impl = Id("M:Ns.Pinger.PingIt");
        var contract = Id("M:Ns.IPinger.PingIt");
        var handle = Id("M:Ns.PingHandler.Handle");
        var ping = Id("T:Ns.Ping");
        var action = Id("M:Ns.PingController.Go");
        var route = "route://GET /ping/go";
        var framework = new List<EdgeRecord>
        {
            E(Id("T:Ns.Pinger"), impl, nameof(EdgeKind.Declares)),
            E(Id("T:Ns.Pinger"), Id("T:Ns.IPinger"), nameof(EdgeKind.Implements)),
            E(contract, impl, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(handle, contract, "Calls", receiver: "[[\"" + Id("T:Ns.IPinger") + "\"]]"),
            E(handle, contract, "StaticallyCalls"),
            E(ping, handle, nameof(EdgeKind.Handles), Provenance.FrameworkDerived),
            E(action, ping, "Constructs"),
            E(route, action, nameof(EdgeKind.RoutesTo), Provenance.FrameworkDerived)
        };
        var frameworkDecls = Decls(impl, contract, handle, ping, action, Id("T:Ns.Pinger"), Id("T:Ns.IPinger"));
        Compare(framework, frameworkDecls, impl, 5, (contract, 1), (handle, 2), (ping, 3), (action, 4), (route, 5));

        var frameworkContext = Ctx(new FakeCapsuleEdgeStore(framework), frameworkDecls, impl, 5);
        Assert.Equal(1, frameworkContext.Upstream.Coverage[contract]);
        var frameworkCallers = BuildCallers(frameworkContext, 1, 5);
        Assert.DoesNotContain(frameworkCallers, item => item.SymbolId == contract);
        Assert.Contains(frameworkCallers, item => item.SymbolId == route);

        var testNear = Id("M:Ns.Tests.Near");
        var testFar = Id("M:Ns.Tests.Far");
        var frameworkWithTestsDecls = Decls(impl, contract, handle, ping, action, testNear, testFar);
        var frameworkWithTests = new FakeCapsuleEdgeStore(
            [.. framework, E(contract, testNear, nameof(EdgeKind.TestedBy)), E(action, testFar, nameof(EdgeKind.TestedBy))]);
        var frameworkWithTestsContext = Ctx(frameworkWithTests, frameworkWithTestsDecls, impl, 5);
        Assert.Equal([testNear, testFar],
            BuildTests(frameworkWithTestsContext).Select(item => item.SymbolId).ToArray());

        var outer = Id("T:Ns.Outer");
        var run = Id("M:Ns.Outer.Run");
        var typeCaller = Id("M:Ns.Caller.NewOuter");
        var memberCaller = Id("M:Ns.Caller.Run");
        var typeGraph = new List<EdgeRecord>
        {
            E(outer, run, nameof(EdgeKind.Declares)),
            E(typeCaller, outer, "Constructs"),
            E(memberCaller, run, "Calls")
        };
        Compare(typeGraph, Decls(outer, run, typeCaller, memberCaller), outer, 1, (memberCaller, 1), (typeCaller, 1));

        var property = Id("P:Ns.Holder.Value");
        var getter = Id("M:Ns.Holder.Value.get");
        var setter = Id("M:Ns.Holder.Value.set");
        var reader = Id("M:Ns.Caller.Read");
        var writer = Id("M:Ns.Caller.Write");
        var getterCaller = Id("M:Ns.Caller.Get");
        var propertyDecls = Decls(property, getter, setter, reader, writer, getterCaller);
        propertyDecls.Add(getter, getter, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"get","associated_symbol":"P:Ns.Holder.Value"}""");
        propertyDecls.Add(setter, setter, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"set","associated_symbol":"P:Ns.Holder.Value"}""");
        propertyDecls.SetAccessors(property, [(getter, "get"), (setter, "set")]);
        var propertyGraph = new List<EdgeRecord>
        {
            E(reader, property, nameof(EdgeKind.Reads)),
            E(writer, property, nameof(EdgeKind.Writes)),
            E(getterCaller, getter, "Calls")
        };
        Compare(propertyGraph, propertyDecls, property, 1, (getterCaller, 1), (reader, 1), (writer, 1));

        var familyEdges = new FakeCapsuleEdgeStore([
            E(setter, getter, "Calls"),
            E(reader, property, nameof(EdgeKind.Reads))
        ]);
        var familyImpact = new ImpactReachability(familyEdges, "snap", propertyDecls)
            .Trace(getter, ImpactDirection.Upstream, 1, ContextUpstreamProjection.TierKinds);
        Assert.Equal(new[] { reader, setter }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            familyImpact.Symbols.Select(s => s.SymbolId).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        var familyContext = Ctx(familyEdges, propertyDecls, getter, 1);
        var familySeeds = familyContext.Upstream.Seeds.ToHashSet(StringComparer.Ordinal);
        Assert.Equal([reader], familyContext.Upstream.Coverage
            .Where(pair => !familySeeds.Contains(pair.Key)).Select(pair => pair.Key).ToArray());

        var innerType = Id("T:Ns.Outer.Inner");
        var innerWork = Id("M:Ns.Outer.Inner.Work");
        var directCaller = Id("M:Ns.Caller.Direct");
        var outsideCaller = Id("M:Ns.Zed.Work");
        var exclusionDecls = Decls(outer, run, innerType, innerWork, directCaller, outsideCaller);
        var exclusionEdges = new FakeCapsuleEdgeStore([
            E(outer, run, nameof(EdgeKind.Declares)),
            E(outer, innerType, nameof(EdgeKind.Contains)),
            E(innerType, innerWork, nameof(EdgeKind.Declares)),
            E(innerWork, run, "Calls"),
            E(directCaller, run, "Calls"),
            E(outsideCaller, innerWork, "Calls")
        ]);
        var exclusionContext = Ctx(exclusionEdges, exclusionDecls, outer, 3);
        Assert.Equal(1, exclusionContext.Upstream.Coverage[innerWork]);
        Assert.Equal(2, exclusionContext.Upstream.Coverage[outsideCaller]);
        Assert.Equal([directCaller, outsideCaller],
            BuildCallers(exclusionContext, 1, 3).Select(item => item.SymbolId).ToArray());
        var exclusionImpact = new ImpactReachability(exclusionEdges, "snap", exclusionDecls)
            .Trace(outer, ImpactDirection.Upstream, 3, ContextUpstreamProjection.TierKinds);
        Assert.Contains(exclusionImpact.Symbols, s => s.SymbolId == innerWork);

        var missing = Id("M:Ns.Missing.Run");
        var missingEdges = new FakeCapsuleEdgeStore([
            E(b, a, "Calls"), E(missing, b, "Calls")
        ]);
        var missingContext = Ctx(missingEdges, Decls(a, b), a, 3);
        Assert.Equal(2, missingContext.Upstream.Coverage[missing]);
        var missingCallers = BuildCallers(missingContext, 1, 3);
        Assert.Equal([b], missingCallers.Select(item => item.SymbolId).ToArray());
        var missingImpact = new ImpactReachability(missingEdges, "snap", Decls(a, b))
            .Trace(a, ImpactDirection.Upstream, 3, ContextUpstreamProjection.TierKinds);
        Assert.Contains(missingImpact.Symbols, s => s.SymbolId == missing);

        var diamondStore = new FakeCapsuleEdgeStore(diamond);
        var diamondDecls = Decls(a, b, c, d);
        var diamondResult = new ImpactReachability(diamondStore, "snap", diamondDecls)
            .Trace(a, ImpactDirection.Upstream, 2, ContextUpstreamProjection.TierKinds);
        Assert.Equal([c, d], diamondResult.WitnessLeafPaths()
            .Select(path => path.Hops[^1].SourceSymbolId).ToArray());
        var capsule = ContextAssembler.ResolveAndAssemble(diamondStore, diamondDecls,
            new ContextLookup("snap", a, null, null), new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 2));
        Assert.Equal(3, capsule.Topology!.Current.IncomingSymbolCount);
        Assert.Equal([c, d], capsule.IncomingPaths.Select(path => path.Hops[^1].SourceSymbolId).ToArray());
    }

    [Fact]
    public void ImpactRoutesStayStable()
    {
        static string Dump(ImpactReachabilityResult result) =>
            string.Join(";", result.Symbols.Select(symbol =>
                $"{symbol.SymbolId}|{symbol.Depth}|{symbol.ShortestPathCount}|{symbol.IsFrontier}|" +
                string.Join(",", result.WitnessPath(symbol.SymbolId).Select(hop =>
                    $"{hop.SourceSymbolId}-{hop.EdgeKind}->{hop.TargetSymbolId}@{hop.SourceDocument}:{hop.SourceLine}"))));

        var diamondEdges = new FakeCapsuleEdgeStore([
            E("A", "B", "Calls"), E("A", "C", "Calls"), E("B", "D", "Calls"), E("C", "D", "Calls")
        ]);
        var diamond = new ImpactReachability(diamondEdges, "snap").Trace("A", ImpactDirection.Downstream, 10);
        var dSymbol = diamond.Symbols.Single(s => s.SymbolId == "D");
        Assert.Equal(2, dSymbol.Depth);
        Assert.Equal(2L, dSymbol.ShortestPathCount);
        Assert.Equal([("A", "B"), ("B", "D")],
            diamond.WitnessPath("D").Select(hop => (hop.SourceSymbolId, hop.TargetSymbolId)).ToArray());

        var duplicatedEdges = new FakeCapsuleEdgeStore([
            E("A", "B", "Calls"), E("A", "B", "StaticallyCalls"), E("A", "C", "Calls"), E("B", "D", "Calls"), E("C", "D", "Calls")
        ]);
        var duplicated = new ImpactReachability(duplicatedEdges, "snap").Trace("A", ImpactDirection.Downstream, 10);
        Assert.Equal(2L, duplicated.Symbols.Single(s => s.SymbolId == "D").ShortestPathCount);
        Assert.Equal("Calls", duplicated.WitnessPath("D")[0].EdgeKind);

        var frontierEdges = new FakeCapsuleEdgeStore([
            E("A", "B", "Calls"), E("A", "C", "Calls"), E("B", "D", "Calls"), E("C", "D", "Calls"),
            E("D", "A", "Calls"), E("D", "E", "Calls", Provenance.FrameworkDerived)
        ]);
        var frontierReachability = new ImpactReachability(frontierEdges, "snap");
        var frontier = frontierReachability.Trace("A", ImpactDirection.Downstream, 2);
        Assert.True(frontier.Symbols.Single(s => s.SymbolId == "D").IsFrontier);
        var filteredFrontier = frontierReachability.Trace("A", ImpactDirection.Downstream, 2, null, [Provenance.CompilerProved]);
        Assert.False(filteredFrontier.Symbols.Single(s => s.SymbolId == "D").IsFrontier);

        var layers = new List<EdgeRecord> { E("N000", "L01A", "Calls"), E("N000", "L01B", "Calls") };
        for (var i = 1; i < 64; i++)
        {
            var next = i + 1;
            layers.Add(E($"L{i:D2}A", $"L{next:D2}A", "Calls"));
            layers.Add(E($"L{i:D2}A", $"L{next:D2}B", "Calls"));
            layers.Add(E($"L{i:D2}B", $"L{next:D2}A", "Calls"));
            layers.Add(E($"L{i:D2}B", $"L{next:D2}B", "Calls"));
        }

        var saturated = new ImpactReachability(new FakeCapsuleEdgeStore(layers), "snap")
            .Trace("N000", ImpactDirection.Downstream, 65);
        Assert.Equal(4611686018427387904L, saturated.Symbols.Single(s => s.SymbolId == "L63A").ShortestPathCount);
        Assert.Equal(long.MaxValue, saturated.Symbols.Single(s => s.SymbolId == "L64A").ShortestPathCount);

        var propertyId = Id("P:Ns.Holder.Value");
        var getId = Id("M:Ns.Holder.Value.get");
        var setId = Id("M:Ns.Holder.Value.set");
        var compoundId = Id("M:Ns.Caller.Compound");
        var bodyGet = Id("M:Ns.Body.Get");
        var bodySet = Id("M:Ns.Body.Set");
        var accessorDeclarations = Decls(propertyId, getId, setId, compoundId, bodyGet, bodySet);
        accessorDeclarations.SetAccessors(propertyId, [(getId, "get"), (setId, "set")]);
        var accessorEdges = new FakeCapsuleEdgeStore([
            E(compoundId, propertyId, nameof(EdgeKind.Reads), document: "read.cs", startLine: 5, startColumn: 2),
            E(compoundId, propertyId, nameof(EdgeKind.Writes), document: "write.cs", startLine: 6, startColumn: 2),
            E(getId, bodyGet, nameof(EdgeKind.Calls), document: "get.cs", startLine: 0, startColumn: 0),
            E(setId, bodySet, nameof(EdgeKind.Calls), document: "set.cs", startLine: 1, startColumn: 0)
        ]);
        var accessorResult = new ImpactReachability(accessorEdges, "snap", accessorDeclarations)
            .Trace(compoundId, ImpactDirection.Downstream, 3);
        Assert.Equal(1L, accessorResult.Symbols.Single(s => s.SymbolId == propertyId).ShortestPathCount);
        var getPath = accessorResult.WitnessPath(bodyGet);
        Assert.Equal([nameof(EdgeKind.Reads), nameof(EdgeKind.Calls)], getPath.Select(hop => hop.EdgeKind).ToArray());
        Assert.Equal(("read.cs", 6), (getPath[0].SourceDocument, getPath[0].SourceLine));
        Assert.Equal(("get.cs", 1), (getPath[1].SourceDocument, getPath[1].SourceLine));
        var setPath = accessorResult.WitnessPath(bodySet);
        Assert.Equal([nameof(EdgeKind.Writes), nameof(EdgeKind.Calls)], setPath.Select(hop => hop.EdgeKind).ToArray());
        Assert.Equal(("write.cs", 7), (setPath[0].SourceDocument, setPath[0].SourceLine));
        Assert.Equal(("set.cs", 2), (setPath[1].SourceDocument, setPath[1].SourceLine));

        var repeatedReachability = new ImpactReachability(diamondEdges, "snap");
        var firstResult = repeatedReachability.Trace("A", ImpactDirection.Downstream, 10);
        var firstDump = Dump(firstResult);
        _ = repeatedReachability.Trace("B", ImpactDirection.Downstream, 10, Kinds("Constructs"));
        Assert.Equal(firstDump, Dump(firstResult));

        var unlocatedForward = new ImpactReachability(new FakeCapsuleEdgeStore([
            E("A", "B", "Calls", document: "b.cs", startLine: 9), E("A", "B", "Calls")
        ]), "snap").Trace("A", ImpactDirection.Downstream, 1);
        var unlocatedReversed = new ImpactReachability(new FakeCapsuleEdgeStore([
            E("A", "B", "Calls"), E("A", "B", "Calls", document: "b.cs", startLine: 9)
        ]), "snap").Trace("A", ImpactDirection.Downstream, 1);
        Assert.Null(unlocatedForward.WitnessPath("B")[0].SourceDocument);
        Assert.Null(unlocatedReversed.WitnessPath("B")[0].SourceDocument);

        var noSource = new ImpactReachability(new FakeCapsuleEdgeStore([
            E("A", "B", "Calls", document: "b.cs", startLine: 9)
        ]), "snap").Trace("A", ImpactDirection.Downstream, 1, includeSource: false);
        Assert.Null(noSource.WitnessPath("B")[0].SourceDocument);
        Assert.Null(noSource.WitnessPath("B")[0].SourceLine);
        Assert.Null(noSource.Symbols.Single().ParentHop.SourceDocument);

        var leafEdges = new FakeCapsuleEdgeStore([
            E("A", "B", "Calls"), E("B", "X", "Calls"), E("B", "Y", "Calls"),
            E("A", "C", "Calls"), E("C", "Z", "Calls"), E("A", "D", "Calls"), E("D", "A", "Calls"), E("A", "E", "Reads")
        ]);
        var leafReachability = new ImpactReachability(leafEdges, "snap");
        var leafResult = leafReachability.Trace("A", ImpactDirection.Downstream, 10);
        var leaves = leafResult.WitnessLeafPaths();
        Assert.Equal(["D", "E", "X", "Y", "Z"], leaves.Select(path => path.Hops[^1].TargetSymbolId).ToArray());
        Assert.Equal([1, 1, 2, 2, 2], leaves.Select(path => path.TotalSteps).ToArray());

        var pageIds = new List<string>();
        for (var offset = 0; offset < leafResult.Symbols.Count; offset++)
        {
            var page = ImpactPaging.BuildSymbolsResponse(
                "snap", new { }, "A", ImpactDirection.Downstream, 10, leafResult, leafReachability, [], offset, 1, "fp", "impact", _ => 0);
            pageIds.Add(page.symbols[0].symbol_id);
        }

        Assert.Equal(leafResult.Symbols.Select(s => s.SymbolId).ToArray(), pageIds.ToArray());
        Assert.Equal(pageIds.Distinct(StringComparer.Ordinal).Count(), pageIds.Count);

        var firstPage = ImpactPaging.BuildSymbolsResponse(
            "snap", new { }, "A", ImpactDirection.Downstream, 10, leafResult, leafReachability, [], 0, 50, "fp", "impact", _ => 0,
            includeGroups: true);
        Assert.Equal(
            [
                ("A", "B", "Calls", 3, 2),
                ("A", "C", "Calls", 2, 2),
                ("A", "D", "Calls", 1, 1),
                ("A", "E", "Reads", 1, 1)
            ],
            firstPage.groups!.Select(group => (group.first_hop_source_symbol_id, group.first_hop_target_symbol_id, group.edge_kind, group.symbol_count, group.max_depth)).ToArray());

        foreach (var seed in new[] { 1, 2, 3 })
        {
            var random = new Random(seed);
            var nodes = Enumerable.Range(0, 30).Select(index => $"N{index:D2}").ToList();
            var edges = new List<EdgeRecord>(90);
            for (var i = 0; i < 90; i++)
                edges.Add(E(nodes[random.Next(30)], nodes[random.Next(30)], "Calls"));

            foreach (var direction in new[] { ImpactDirection.Downstream, ImpactDirection.Upstream })
            {
                var expected = IndependentLevels(edges, "N00", direction, 4);
                var actual = new ImpactReachability(new FakeCapsuleEdgeStore(edges), "snap")
                    .Trace("N00", direction, 4)
                    .Symbols.Select(s => (s.SymbolId, s.Depth))
                    .OrderBy(pair => pair.Item1, StringComparer.Ordinal)
                    .ToArray();
                Assert.Equal(expected, actual);
            }
        }
    }

    private static (string, int)[] IndependentLevels(List<EdgeRecord> edges, string anchor, ImpactDirection direction, int maxDepth)
    {
        var depth = new Dictionary<string, int>(StringComparer.Ordinal) { [anchor] = 0 };
        var queue = new Queue<string>();
        queue.Enqueue(anchor);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (depth[current] >= maxDepth)
                continue;
            foreach (var edge in edges)
            {
                var neighbor = direction == ImpactDirection.Downstream
                    ? edge.SourceSymbolId == current ? edge.TargetSymbolId : null
                    : edge.TargetSymbolId == current ? edge.SourceSymbolId : null;
                if (neighbor == null || depth.ContainsKey(neighbor))
                    continue;
                depth[neighbor] = depth[current] + 1;
                queue.Enqueue(neighbor);
            }
        }

        return depth.Where(pair => pair.Key != anchor)
            .Select(pair => (pair.Key, pair.Value))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
    }
}
