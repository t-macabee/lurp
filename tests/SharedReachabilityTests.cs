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

    private static ContextTierContext Ctx(IEdgeStore edges, IDeclarationStore declarations, string anchorId, int maxHops = 5) =>
        new(edges, declarations, "snap", SymbolId.Parse(anchorId), maxHops, false);

    private static List<CapsuleItem> BuildTests(ContextTierContext context) =>
        context.MaterializeCandidates(context.ListEligibleCandidates(context.Upstream.BuildTests()));

    private static HashSet<string> Kinds(params string[] kinds) => new(kinds, StringComparer.Ordinal);

    private static HashSet<string> ResolveSeedSet(ContextTierContext context) =>
        SeedResolver.ResolveSeeds(context.TraversalGraph, context.SymbolId.Value, ImpactDirection.Upstream,
            ContextUpstreamProjection.TierKinds, context.CancellationToken)
            .ToHashSet(StringComparer.Ordinal);

    private static List<string> WalkReachableIds(ContextTierContext context, int maxDepth)
    {
        var walk = new ReachabilityWalk(context.TraversalGraph, context.SymbolId.Value, ImpactDirection.Upstream,
            ContextUpstreamProjection.TierKinds, null, ReachabilityWalk.Policy.CallerTier, context.CancellationToken);
        walk.AdvanceTo(maxDepth);
        var seeds = walk.Seeds.ToHashSet(StringComparer.Ordinal);
        return walk.Coverage.Where(pair => !seeds.Contains(pair.Key))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key)
            .ToList();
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
                public class Callers
                {
                    public void A(IService s) => s.Do();
                    public void B(IService s) { s.Do(); s.Do(); }
                    public void C(IService s) => s.Do();
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var extType = ResolveSymbolId(snapshot, "global::App.Ext");
        var doMethod = ResolveSymbolId(snapshot, "global::App.Ext.Do");
        var receiver = ResolveSymbolId(snapshot, "global::App.IService");
        var aId = ResolveSymbolId(snapshot, "global::App.Callers.A");
        var bId = ResolveSymbolId(snapshot, "global::App.Callers.B");
        var cId = ResolveSymbolId(snapshot, "global::App.Callers.C");

        var reachability = new ImpactReachability(store, snapshot);
        var expectedDefault = new[] { aId, bId, cId, receiver }.Order(StringComparer.Ordinal).ToArray();
        var fromMethod = reachability.Trace(doMethod, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        var fromType = reachability.Trace(extType, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(expectedDefault, fromMethod.Symbols.Select(static s => s.SymbolId).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(expectedDefault, fromType.Symbols.Select(static s => s.SymbolId).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(1L, fromType.Symbols.Single(s => s.SymbolId == bId).ShortestPathCount);
    }

    [Fact]
    public async Task ImpactRoutesStayStable()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Chain.cs"] = """
                namespace App;
                public class Chain
                {
                    public void A() => B();
                    public void B() => C();
                    public void C() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var a = ResolveSymbolId(snapshot, "global::App.Chain.A");
        var b = ResolveSymbolId(snapshot, "global::App.Chain.B");
        var c = ResolveSymbolId(snapshot, "global::App.Chain.C");
        var reachability = new ImpactReachability(store, snapshot);
        var upstream = reachability.Trace(c, ImpactDirection.Upstream, 2, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(1, upstream.Symbols.Single(s => s.SymbolId == b).Depth);
        Assert.Equal(2, upstream.Symbols.Single(s => s.SymbolId == a).Depth);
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

        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, handle, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, 3), store, store);
        Assert.Contains(capsule.DirectCallers.Rows, row =>
            row.symbol.symbol_id == action && row.dispatch_route == "via_framework" &&
            row.relation == nameof(EdgeKind.Constructs) && row.provenance == Provenance.CompilerProved);
        Assert.Contains(capsule.IncomingPaths.SelectMany(path => path.Hops),
            hop => hop.SourceSymbolId == ping && hop.EdgeKind == nameof(EdgeKind.Handles));
        Assert.Contains(capsule.IncomingPaths.SelectMany(path => path.Hops),
            hop => hop.SourceSymbolId == action && hop.EdgeKind == nameof(EdgeKind.Constructs));
        Assert.Contains(capsule.IncomingPaths.SelectMany(path => path.Hops),
            hop => hop.SourceSymbolId == routeId && hop.EdgeKind == nameof(EdgeKind.RoutesTo));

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

        var impact5 = new ImpactReachability(store, snapshot).Trace(impl, ImpactDirection.Upstream, 5, ContextUpstreamProjection.TierKinds);
        Assert.Equal(1, impact5.Symbols.Single(s => s.SymbolId == contract).Depth);
        Assert.Equal(2, impact5.Symbols.Single(s => s.SymbolId == handle).Depth);
        Assert.Equal(3, impact5.Symbols.Single(s => s.SymbolId == ping).Depth);
        Assert.Equal(4, impact5.Symbols.Single(s => s.SymbolId == action).Depth);
        Assert.Equal(5, impact5.Symbols.Single(s => s.SymbolId == routeId).Depth);
        Assert.Equal(nameof(EdgeKind.MayDispatchTo), impact5.WitnessPath(ping)[0].EdgeKind);
        Assert.Equal(nameof(EdgeKind.Calls), impact5.WitnessPath(ping)[1].EdgeKind);
        Assert.Equal(nameof(EdgeKind.Handles), impact5.WitnessPath(ping)[2].EdgeKind);
        Assert.Equal(nameof(EdgeKind.Constructs), impact5.WitnessPath(action)[3].EdgeKind);
        Assert.Equal(nameof(EdgeKind.RoutesTo), impact5.WitnessPath(routeId)[4].EdgeKind);

        var impact4 = new ImpactReachability(store, snapshot).Trace(impl, ImpactDirection.Upstream, 4, ContextUpstreamProjection.TierKinds);
        Assert.Contains(impact4.Symbols, s => s.SymbolId == action);
        Assert.DoesNotContain(impact4.Symbols, s => s.SymbolId == routeId);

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
        var coverage5 = context5.Upstream.Coverage;
        Assert.Equal(1, coverage5[contractHand]);
        Assert.Equal(2, coverage5[handleHand]);
        Assert.Equal(3, coverage5[pingHand]);
        Assert.Equal(4, coverage5[actionHand]);
        Assert.Equal(5, coverage5[routeHand]);
        Assert.False(coverage5.ContainsKey(externalHand));
        Assert.Equal([testHand], BuildTests(context5).Select(item => item.SymbolId).ToArray());

        var context6 = Ctx(handEdges, handDeclarations, implHand, 6);
        Assert.Equal(6, context6.Upstream.Coverage[externalHand]);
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
                var seeds = ResolveSeedSet(context);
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
        var frameworkReach = WalkReachableIds(frameworkContext, 5);
        Assert.Contains(contract, frameworkReach);
        Assert.Contains(route, frameworkReach);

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
        var familySeeds = ResolveSeedSet(familyContext);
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
        var exclusionImpact = new ImpactReachability(exclusionEdges, "snap", exclusionDecls)
            .Trace(outer, ImpactDirection.Upstream, 3, ContextUpstreamProjection.TierKinds);
        Assert.Contains(exclusionImpact.Symbols, s => s.SymbolId == innerWork);

        var missing = Id("M:Ns.Missing.Run");
        var missingEdges = new FakeCapsuleEdgeStore([
            E(b, a, "Calls"), E(missing, b, "Calls")
        ]);
        var missingContext = Ctx(missingEdges, Decls(a, b), a, 3);
        Assert.Equal(2, missingContext.Upstream.Coverage[missing]);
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
}
