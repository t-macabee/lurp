using Lurp.Storage;
using Lurp.Workspace;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class DispatchTraversalTests : IntegrationTestBase
{
    private static string Id(string docCommentId, string assembly = "Asm") =>
        SymbolId.Compose(docCommentId, assembly);

    private static string Constraints(params string[][] alternatives) => JsonSerializer.Serialize(alternatives);

    private static EdgeRecord E(string source, string target, string kind,
        string provenance = Provenance.CompilerProved, string? receiver = null) => new()
    {
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        SnapshotId = "snap",
        ExtractorVersion = VersionConstants.ExtractorVersion,
        ReceiverTypeConstraintsJson = receiver
    };

    private static FakeCapsuleDeclarationStore Decls(params string[] ids)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var id in ids)
        {
            var kind = SymbolId.DocCommentIdOf(id) is ['T', ':', ..] ? IndexedSymbolKind.Type
                : SymbolId.DocCommentIdOf(id) is ['P', ':', ..] ? IndexedSymbolKind.Property
                : SymbolId.DocCommentIdOf(id) is ['E', ':', ..] ? IndexedSymbolKind.Event
                : IndexedSymbolKind.Method;
            declarations.Add(id, id, kind);
        }
        return declarations;
    }

    private static ContextTierContext Ctx(IEdgeStore edges, IDeclarationStore declarations, string anchorId,
        int maxHops = 5, ProjectFacts? projects = null) =>
        new(edges, declarations, "snap", SymbolId.Parse(anchorId), maxHops, false, projects);

    private static ImpactReachabilityResult Trace(List<EdgeRecord> edges, IDeclarationStore declarations, string anchor,
        ImpactDirection direction, int depth, IReadOnlySet<string>? kinds = null, HashSet<string>? provenance = null) =>
        new ImpactReachability(new FakeCapsuleEdgeStore(edges), "snap", declarations)
            .Trace(anchor, direction, depth, kinds, provenance);

    private static List<CapsuleItem> BuildCallers(ContextTierContext context, int minDepth, int maxDepth) =>
        context.MaterializeCandidates(context.ListEligibleCandidates(context.Upstream.BuildCallers(minDepth, maxDepth)));

    private static List<CapsuleItem> DirectCallees(IEdgeStore edges, IDeclarationStore declarations, string anchor,
        ProjectFacts? projects = null) =>
        ((IContextTierBuilder)new DirectCalleesTierBuilder(Ctx(edges, declarations, anchor, 5, projects))).Context.MaterializeCandidates(((IContextTierBuilder)new DirectCalleesTierBuilder(Ctx(edges, declarations, anchor, 5, projects))).Context.ListEligibleCandidates((IContextTierBuilder)new DirectCalleesTierBuilder(Ctx(edges, declarations, anchor, 5, projects))));

    private static bool Has(ImpactReachabilityResult trace, string id) =>
        trace.Symbols.Any(symbol => symbol.SymbolId == id);

    private static int Depth(ImpactReachabilityResult trace, string id) =>
        trace.Symbols.Single(symbol => symbol.SymbolId == id).Depth;

    private static long Count(ImpactReachabilityResult trace, string id) =>
        trace.Symbols.Single(symbol => symbol.SymbolId == id).ShortestPathCount;

    private static string[] Hops(ImpactReachabilityResult trace, string id) =>
        [.. trace.WitnessPath(id).Select(hop => $"{hop.SourceSymbolId}-{hop.EdgeKind}->{hop.TargetSymbolId}")];

    [Fact]
    public void BaseCallCannotReachSiblingOverride()
    {
        var baseType = Id("T:Ns.Base");
        var midType = Id("T:Ns.Mid");
        var otherType = Id("T:Ns.Other");
        var baseV = Id("M:Ns.Base.V");
        var midV = Id("M:Ns.Mid.V");
        var baseP = Id("P:Ns.Base.P");
        var midP = Id("P:Ns.Mid.P");
        var baseCaller = Id("M:Ns.BaseCall.Run");
        var otherCaller = Id("M:Ns.OtherCaller.Run");
        var allowedCaller = Id("M:Ns.Allowed.Run");
        var basePropCaller = Id("M:Ns.BaseProp.Run");
        var otherPropCaller = Id("M:Ns.OtherProp.Run");
        var allowedPropCaller = Id("M:Ns.AllowedProp.Run");

        List<EdgeRecord> Edges() =>
        [
            E(baseType, baseV, nameof(EdgeKind.Declares)),
            E(midType, midV, nameof(EdgeKind.Declares)),
            E(baseType, baseP, nameof(EdgeKind.Declares)),
            E(midType, midP, nameof(EdgeKind.Declares)),
            E(midType, baseType, nameof(EdgeKind.Inherits)),
            E(otherType, baseType, nameof(EdgeKind.Inherits)),
            E(baseV, midV, nameof(EdgeKind.MayDispatchTo)),
            E(baseP, midP, nameof(EdgeKind.MayDispatchTo)),
            E(baseCaller, baseV, nameof(EdgeKind.Calls), receiver: Constraints([otherType])),
            E(otherCaller, baseV, nameof(EdgeKind.Calls), receiver: Constraints([otherType])),
            E(otherCaller, baseV, nameof(EdgeKind.StaticallyCalls)),
            E(allowedCaller, baseV, nameof(EdgeKind.Calls), receiver: Constraints([midType])),
            E(allowedCaller, baseV, nameof(EdgeKind.StaticallyCalls)),
            E(basePropCaller, baseP, nameof(EdgeKind.Reads)),
            E(otherPropCaller, baseP, nameof(EdgeKind.Reads), receiver: Constraints([otherType])),
            E(otherPropCaller, baseP, nameof(EdgeKind.StaticallyCalls)),
            E(allowedPropCaller, baseP, nameof(EdgeKind.Reads), receiver: Constraints([midType])),
            E(allowedPropCaller, baseP, nameof(EdgeKind.StaticallyCalls))
        ];
        var declarations = Decls(baseType, midType, otherType, baseV, midV, baseP, midP,
            baseCaller, otherCaller, allowedCaller, basePropCaller, otherPropCaller, allowedPropCaller);
        var defaultKinds = ImpactReachability.DefaultTraversalKinds;
        var callsAndMapping = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(EdgeKind.Calls), nameof(EdgeKind.MayDispatchTo)
        };

        foreach (var edges in new[] { Edges(), Edges().AsEnumerable().Reverse().ToList() })
        {
            var upstream = Trace(edges, declarations, midV, ImpactDirection.Upstream, 3, defaultKinds);
            Assert.Equal(1, Depth(upstream, baseV));
            Assert.Equal(2, Depth(upstream, allowedCaller));
            Assert.DoesNotContain(upstream.Symbols, symbol => symbol.SymbolId == baseCaller);
            Assert.DoesNotContain(upstream.Symbols, symbol => symbol.SymbolId == otherCaller);

            var upstreamCallsOnly = Trace(edges, declarations, midV, ImpactDirection.Upstream, 3, callsAndMapping);
            Assert.Equal(2, Depth(upstreamCallsOnly, allowedCaller));
            Assert.DoesNotContain(upstreamCallsOnly.Symbols, symbol => symbol.SymbolId == baseCaller);

            var fromBaseCaller = Trace(edges, declarations, baseCaller, ImpactDirection.Downstream, 3, defaultKinds);
            Assert.Equal(1, Depth(fromBaseCaller, baseV));
            Assert.DoesNotContain(fromBaseCaller.Symbols, symbol => symbol.SymbolId == midV);

            var fromAllowed = Trace(edges, declarations, allowedCaller, ImpactDirection.Downstream, 3, defaultKinds);
            Assert.Equal(2, Depth(fromAllowed, midV));

            var fromBase = Trace(edges, declarations, baseV, ImpactDirection.Downstream, 2, defaultKinds);
            Assert.Equal(1, Depth(fromBase, midV));

            var upstreamBase = Trace(edges, declarations, baseV, ImpactDirection.Upstream, 2, defaultKinds);
            Assert.Equal(1, Depth(upstreamBase, baseCaller));
            Assert.Equal(1, Depth(upstreamBase, otherCaller));

            var upstreamProp = Trace(edges, declarations, midP, ImpactDirection.Upstream, 3, defaultKinds);
            Assert.Equal(2, Depth(upstreamProp, allowedPropCaller));
            Assert.DoesNotContain(upstreamProp.Symbols, symbol => symbol.SymbolId == basePropCaller);
            Assert.DoesNotContain(upstreamProp.Symbols, symbol => symbol.SymbolId == otherPropCaller);

            var context = Ctx(new FakeCapsuleEdgeStore(edges), declarations, midV, 3);
            Assert.Equal(1, context.Upstream.Coverage[baseV]);
            var callers = BuildCallers(context, 1, 3);
            var allowed = Assert.Single(callers, item => item.SymbolId == allowedCaller);
            Assert.False(allowed.Direct);
            Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, allowed.Relationship);
            Assert.Equal(Provenance.Possible, allowed.Provenance);
            Assert.DoesNotContain(callers, item => item.SymbolId == baseCaller);
            Assert.DoesNotContain(callers, item => item.SymbolId == otherCaller);
            Assert.DoesNotContain(BuildCallers(context, 1, 1), item => item.SymbolId == allowedCaller);
        }
    }

    [Fact]
    public async Task BaseCallCannotReachSiblingOverride_RealIndex()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Members.cs"] = """
                namespace App;
                public class Base
                {
                    public virtual int V() => 0;
                    public virtual int P { get => 0; set { } }
                }
                public class Mid : Base
                {
                    public override int V() => 1;
                    public override int P { get => 1; set { } }
                }
                public class Other : Base
                {
                    public int BaseCall() => base.V();
                    public int BaseRead() => base.P;
                }
                public static class Users
                {
                    public static int ViaBase(Base value) => value.V();
                    public static int ViaOther(Other value) => value.V();
                    public static int ReadBase(Base value) => value.P;
                    public static int ReadOther(Other value) => value.P;
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::App.{name}");
        var baseV = R("Base.V");
        var midV = R("Mid.V");
        var baseP = R("Base.P");
        var midP = R("Mid.P");
        var baseCall = R("Other.BaseCall");
        var baseRead = R("Other.BaseRead");
        var viaBase = R("Users.ViaBase");
        var viaOther = R("Users.ViaOther");
        var readBase = R("Users.ReadBase");
        var readOther = R("Users.ReadOther");

        var stored = store.GetEdges(snapshot);
        Assert.Contains(stored, edge => edge.SourceSymbolId == baseCall && edge.TargetSymbolId == baseV &&
            edge.Kind == nameof(EdgeKind.Calls));
        Assert.DoesNotContain(stored, edge => edge.SourceSymbolId == baseCall && edge.TargetSymbolId == baseV &&
            edge.Kind == nameof(EdgeKind.StaticallyCalls));
        Assert.Contains(stored, edge => edge.SourceSymbolId == baseV && edge.TargetSymbolId == midV &&
            edge.Kind == nameof(EdgeKind.MayDispatchTo));
        Assert.Contains(stored, edge => edge.SourceSymbolId == viaOther && edge.TargetSymbolId == baseV &&
            edge.Kind == nameof(EdgeKind.Calls));

        var reachability = new ImpactReachability(store, snapshot);
        var defaultKinds = ImpactReachability.DefaultTraversalKinds;
        var callsAndMapping = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(EdgeKind.Calls), nameof(EdgeKind.MayDispatchTo)
        };

        var upstream = reachability.Trace(midV, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Equal(2, Depth(upstream, viaBase));
        Assert.DoesNotContain(upstream.Symbols, symbol => symbol.SymbolId == baseCall);
        Assert.DoesNotContain(upstream.Symbols, symbol => symbol.SymbolId == viaOther);

        var upstreamCalls = reachability.Trace(midV, ImpactDirection.Upstream, 3, callsAndMapping);
        Assert.Equal(2, Depth(upstreamCalls, viaBase));
        Assert.DoesNotContain(upstreamCalls.Symbols, symbol => symbol.SymbolId == baseCall);

        var fromBaseCall = reachability.Trace(baseCall, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(1, Depth(fromBaseCall, baseV));
        Assert.DoesNotContain(fromBaseCall.Symbols, symbol => symbol.SymbolId == midV);

        var fromBase = reachability.Trace(baseV, ImpactDirection.Downstream, 2, defaultKinds);
        Assert.Equal(1, Depth(fromBase, midV));

        var upstreamProp = reachability.Trace(midP, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Contains(upstreamProp.Symbols, symbol => symbol.SymbolId == readBase);
        Assert.DoesNotContain(upstreamProp.Symbols, symbol => symbol.SymbolId == baseRead);
        Assert.Contains(upstreamProp.Symbols, symbol => symbol.SymbolId == readOther);

        var context = new ContextTierContext(store, store, snapshot, SymbolId.Parse(midV), 3, false);
        var callers = BuildCallers(context, 1, 3);
        var via = Assert.Single(callers, item => item.SymbolId == viaBase);
        Assert.False(via.Direct);
        Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, via.Relationship);
        Assert.DoesNotContain(callers, item => item.SymbolId == baseCall);
        Assert.DoesNotContain(callers, item => item.SymbolId == viaOther);
    }

    [Fact]
    public void ReceiverRejectsSibling()
    {
        var baseType = Id("T:Ns.Base");
        var midType = Id("T:Ns.Mid");
        var otherType = Id("T:Ns.Other");
        var otherAsmType = Id("T:Ns.Other", "OtherAsm");
        var baseV = Id("M:Ns.Base.V");
        var midV = Id("M:Ns.Mid.V");
        var mid2V = Id("M:Ns.Mid2.V");
        var allowed = Id("M:Ns.Allowed.Run");
        var blocked = Id("M:Ns.Blocked.Run");
        var baseCall = Id("M:Ns.BaseCall.Run");
        var unconstrained = Id("M:Ns.Unconstrained.Run");
        var malformed = Id("M:Ns.Malformed.Run");
        var supplied = Id("M:Ns.Supplied.Run");
        var wrongMarker = Id("M:Ns.WrongMarker.Run");
        var otherMarker = Id("M:Ns.OtherMarker.Run");
        var otherAsm = Id("M:Ns.OtherAsm.Run");

        List<EdgeRecord> Edges() =>
        [
            E(baseType, baseV, nameof(EdgeKind.Declares)),
            E(midType, midV, nameof(EdgeKind.Declares)),
            E(midType, baseType, nameof(EdgeKind.Inherits)),
            E(otherType, baseType, nameof(EdgeKind.Inherits)),
            E(baseV, midV, nameof(EdgeKind.MayDispatchTo)),
            E(baseV, mid2V, nameof(EdgeKind.MayDispatchTo)),
            E(allowed, baseV, nameof(EdgeKind.Calls), receiver: Constraints([midType])),
            E(allowed, baseV, nameof(EdgeKind.StaticallyCalls)),
            E(blocked, baseV, nameof(EdgeKind.Calls), receiver: Constraints([otherType])),
            E(blocked, baseV, nameof(EdgeKind.StaticallyCalls)),
            E(baseCall, baseV, nameof(EdgeKind.Calls), receiver: Constraints([otherType])),
            E(unconstrained, baseV, nameof(EdgeKind.Calls)),
            E(unconstrained, baseV, nameof(EdgeKind.StaticallyCalls)),
            E(malformed, baseV, nameof(EdgeKind.Calls), receiver: "not-json"),
            E(malformed, baseV, nameof(EdgeKind.StaticallyCalls)),
            E(supplied, baseV, nameof(EdgeKind.Calls), receiver: "[[]]"),
            E(supplied, baseV, nameof(EdgeKind.StaticallyCalls)),
            E(wrongMarker, baseV, nameof(EdgeKind.Calls), receiver: Constraints([midType])),
            E(otherMarker, baseV, nameof(EdgeKind.StaticallyCalls)),
            E(otherAsm, baseV, nameof(EdgeKind.Calls), receiver: Constraints([otherAsmType])),
            E(otherAsm, baseV, nameof(EdgeKind.StaticallyCalls))
        ];
        var declarations = Decls(baseType, midType, otherType, baseV, midV, mid2V,
            allowed, blocked, baseCall, unconstrained, malformed, supplied, wrongMarker, otherMarker, otherAsm);
        var defaultKinds = ImpactReachability.DefaultTraversalKinds;
        var rejected = new[] { blocked, baseCall, unconstrained, malformed, supplied, wrongMarker, otherAsm };

        foreach (var edges in new[] { Edges(), Edges().AsEnumerable().Reverse().ToList() })
        {
            var upstream = Trace(edges, declarations, midV, ImpactDirection.Upstream, 3, defaultKinds);
            Assert.Equal(1, Depth(upstream, baseV));
            Assert.Equal(2, Depth(upstream, allowed));
            foreach (var caller in rejected)
                Assert.DoesNotContain(upstream.Symbols, symbol => symbol.SymbolId == caller);

            var upstreamMid2 = Trace(edges, declarations, mid2V, ImpactDirection.Upstream, 2, defaultKinds);
            Assert.Equal(1, Depth(upstreamMid2, baseV));
            Assert.DoesNotContain(upstreamMid2.Symbols, symbol => symbol.SymbolId == allowed);

            var fromAllowed = Trace(edges, declarations, allowed, ImpactDirection.Downstream, 3, defaultKinds);
            Assert.Equal(1, Depth(fromAllowed, baseV));
            Assert.Equal(2, Depth(fromAllowed, midV));
            Assert.DoesNotContain(fromAllowed.Symbols, symbol => symbol.SymbolId == mid2V);

            foreach (var caller in new[] { blocked, baseCall, unconstrained, malformed, supplied, wrongMarker })
            {
                var downstream = Trace(edges, declarations, caller, ImpactDirection.Downstream, 3, defaultKinds);
                Assert.Equal(1, Depth(downstream, baseV));
                Assert.DoesNotContain(downstream.Symbols, symbol => symbol.SymbolId == midV);
            }

            var fromBase = Trace(edges, declarations, baseV, ImpactDirection.Downstream, 2, defaultKinds);
            Assert.Equal(1, Depth(fromBase, midV));
            Assert.Equal(1, Depth(fromBase, mid2V));

            var upstreamBase = Trace(edges, declarations, baseV, ImpactDirection.Upstream, 2, defaultKinds);
            Assert.Equal(1, Depth(upstreamBase, baseCall));
            Assert.Equal(1, Depth(upstreamBase, blocked));

            var context = Ctx(new FakeCapsuleEdgeStore(edges), declarations, midV, 3);
            Assert.Equal(1, context.Upstream.Coverage[baseV]);
            var callers = BuildCallers(context, 1, 3);
            Assert.Contains(callers, item => item.SymbolId == allowed);
            foreach (var caller in rejected)
                Assert.DoesNotContain(callers, item => item.SymbolId == caller);

            var markerOnly = new HashSet<string>(StringComparer.Ordinal)
            {
                nameof(EdgeKind.StaticallyCalls), nameof(EdgeKind.MayDispatchTo)
            };
            var upstreamMarker = Trace(edges, declarations, midV, ImpactDirection.Upstream, 2, markerOnly);
            Assert.Equal(2, Depth(upstreamMarker, allowed));
            Assert.DoesNotContain(upstreamMarker.Symbols, symbol => symbol.SymbolId == blocked);
            var downstreamMarker = Trace(edges, declarations, allowed, ImpactDirection.Downstream, 2, markerOnly);
            Assert.Equal(1, Depth(downstreamMarker, baseV));
            Assert.Equal(2, Depth(downstreamMarker, midV));

            var blockedFrontier = Trace(edges, declarations, blocked, ImpactDirection.Downstream, 1, defaultKinds);
            Assert.False(blockedFrontier.Symbols.Single(symbol => symbol.SymbolId == baseV).IsFrontier);
            var allowedFrontier = Trace(edges, declarations, allowed, ImpactDirection.Downstream, 1, defaultKinds);
            Assert.True(allowedFrontier.Symbols.Single(symbol => symbol.SymbolId == baseV).IsFrontier);

            var allowedCallees = DirectCallees(new FakeCapsuleEdgeStore(edges), declarations, allowed);
            Assert.Contains(allowedCallees, item => item.SymbolId == baseV);
            var allowedImpl = Assert.Single(allowedCallees, item => item.SymbolId == midV);
            Assert.Equal("receiver_filtered_dispatch_candidate", allowedImpl.Provenance);
            Assert.DoesNotContain(allowedCallees, item => item.SymbolId == mid2V);

            foreach (var caller in new[] { blocked, baseCall, unconstrained, malformed, supplied, wrongMarker })
            {
                var callees = DirectCallees(new FakeCapsuleEdgeStore(edges), declarations, caller);
                Assert.Contains(callees, item => item.SymbolId == baseV);
                Assert.DoesNotContain(callees, item => item.SymbolId == midV);
            }
        }

        var hiddenMarkerEdges = Edges().Select(edge =>
            edge.Kind == nameof(EdgeKind.StaticallyCalls) && edge.SourceSymbolId == allowed
                ? new EdgeRecord
                {
                    SourceSymbolId = edge.SourceSymbolId,
                    TargetSymbolId = edge.TargetSymbolId,
                    Kind = edge.Kind,
                    Provenance = Provenance.Possible,
                    SnapshotId = edge.SnapshotId,
                    ExtractorVersion = edge.ExtractorVersion,
                    ReceiverTypeConstraintsJson = edge.ReceiverTypeConstraintsJson
                }
                : edge).ToList();
        var hiddenMarker = Trace(hiddenMarkerEdges, declarations, midV, ImpactDirection.Upstream, 2,
            defaultKinds, [Provenance.CompilerProved]);
        Assert.Equal(2, Depth(hiddenMarker, allowed));

        var loneMarker = Id("M:Ns.LoneMarker.Run");
        var loneEdges = new List<EdgeRecord>
        {
            E(baseType, baseV, nameof(EdgeKind.Declares)),
            E(midType, midV, nameof(EdgeKind.Declares)),
            E(midType, baseType, nameof(EdgeKind.Inherits)),
            E(baseV, midV, nameof(EdgeKind.MayDispatchTo)),
            E(loneMarker, baseV, nameof(EdgeKind.StaticallyCalls))
        };
        var loneDeclarations = Decls(baseType, midType, baseV, midV, loneMarker);
        var loneDownstream = Trace(loneEdges, loneDeclarations, loneMarker, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(1, Depth(loneDownstream, baseV));
        Assert.DoesNotContain(loneDownstream.Symbols, symbol => symbol.SymbolId == midV);
        var loneUpstream = Trace(loneEdges, loneDeclarations, midV, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Equal(1, Depth(loneUpstream, baseV));
        Assert.DoesNotContain(loneUpstream.Symbols, symbol => symbol.SymbolId == loneMarker);
    }

    [Fact]
    public void OneDispatchDecision()
    {
        var root = TestRepoRoot.Find();
        var trees = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (Path: path, Tree: CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path)))
            .ToList();
        var references = new List<MetadataReference>();
        var trusted = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (!string.IsNullOrEmpty(trusted))
            references.AddRange(trusted.Split(Path.PathSeparator).Where(File.Exists)
                .Select(static path => MetadataReference.CreateFromFile(path)));
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")
                     .Where(static path => !Path.GetFileName(path).StartsWith("Lurp.Tests", StringComparison.Ordinal)))
            references.Add(MetadataReference.CreateFromFile(path));
        references.Add(MetadataReference.CreateFromFile(typeof(SqliteIndexStore).Assembly.Location));
        var globalUsings = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.Globalization;
            global using System.IO;
            global using System.Linq;
            global using System.Reflection;
            global using System.Text;
            global using System.Text.Json;
            global using System.Threading;
            global using System.Threading.Tasks;
            global using Lurp.Helpers;
            global using Lurp.Shared;
            global using Lurp.Storage;
            global using Lurp.Workspace;
            """);
        var compilation = CSharpCompilation.Create("Lurp.DispatchTraversalTests",
            trees.Select(static tree => tree.Tree).Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var calls = new List<(string Owner, string Type, string Member)>();
        var assignabilityDefinitions = new List<string>();
        var decisionDefinitions = 0;
        foreach (var (path, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                if (node is MethodDeclarationSyntax method)
                {
                    if (method.Identifier.Text == "IsAssignableTo")
                        assignabilityDefinitions.Add(Path.GetFileName(path));
                    if (method.Identifier.Text == "EvaluateAccessKind")
                        decisionDefinitions++;
                }
                if (node is not InvocationExpressionSyntax invocation)
                    continue;
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target)
                    continue;
                var owner = model.GetEnclosingSymbol(invocation.SpanStart)?.ContainingType?.Name;
                if (owner != null)
                    calls.Add((owner, target.ContainingType?.Name ?? string.Empty, target.Name));
            }
        }
        Assert.Single(assignabilityDefinitions);
        Assert.Equal("DispatchEligibility.cs", assignabilityDefinitions[0]);
        Assert.Equal(1, decisionDefinitions);
        Assert.Contains(("DirectCalleesTierBuilder", "DispatchEligibility", "EvaluateAccessKind"), calls);
        Assert.Contains(("ReachabilityWalk", "DispatchEligibility", "EvaluateAccessKind"), calls);
        Assert.DoesNotContain("MarkerAllows", File.ReadAllText(Path.Combine(root, "src", "Workspace", "TraversalGraph.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void ReceiverAlternativesAndRoles()
    {
        var iFoo = Id("T:Ns.IFoo");
        var iExtra = Id("T:Ns.IExtra");
        var lonely = Id("T:Ns.Lonely");
        var subA = Id("T:Ns.SubA");
        var subB = Id("T:Ns.SubB");
        var iFooRun = Id("M:Ns.IFoo.Run");
        var lonelyRun = Id("M:Ns.Lonely.Run");
        var conj = Id("M:Ns.Conj.Run");
        var alt = Id("M:Ns.Alt.Run");
        var directCaller = Id("M:Ns.Direct.Run");

        List<EdgeRecord> AlternativeEdges(string mappingProvenance) =>
        [
            E(iFoo, iFooRun, nameof(EdgeKind.Declares)),
            E(lonely, lonelyRun, nameof(EdgeKind.Declares)),
            E(subA, lonely, nameof(EdgeKind.Inherits)),
            E(subB, lonely, nameof(EdgeKind.Inherits)),
            E(subA, iFoo, nameof(EdgeKind.Implements)),
            E(subB, iExtra, nameof(EdgeKind.Implements)),
            E(iFooRun, lonelyRun, nameof(EdgeKind.MayDispatchTo), mappingProvenance),
            E(conj, iFooRun, nameof(EdgeKind.Calls), receiver: Constraints([iFoo, iExtra])),
            E(conj, iFooRun, nameof(EdgeKind.StaticallyCalls)),
            E(alt, iFooRun, nameof(EdgeKind.Calls), receiver: Constraints([subB], [iFoo])),
            E(alt, iFooRun, nameof(EdgeKind.StaticallyCalls)),
            E(directCaller, iFooRun, nameof(EdgeKind.Calls), receiver: Constraints([lonely])),
            E(directCaller, iFooRun, nameof(EdgeKind.StaticallyCalls))
        ];
        var altDeclarations = Decls(iFoo, iExtra, lonely, subA, subB, iFooRun, lonelyRun, conj, alt, directCaller);
        var defaultKinds = ImpactReachability.DefaultTraversalKinds;

        var possibleEdges = AlternativeEdges(Provenance.Possible);
        var conjCallees = DirectCallees(new FakeCapsuleEdgeStore(possibleEdges), altDeclarations, conj);
        Assert.Contains(conjCallees, item => item.SymbolId == iFooRun);
        Assert.DoesNotContain(conjCallees, item => item.SymbolId == lonelyRun);

        foreach (var edges in new[] { possibleEdges, possibleEdges.AsEnumerable().Reverse().ToList() })
        {
            var altCallees = DirectCallees(new FakeCapsuleEdgeStore(edges), altDeclarations, alt);
            var accepted = Assert.Single(altCallees, item => item.SymbolId == lonelyRun);
            Assert.Equal("receiver_filtered_dispatch_candidate", accepted.Provenance);
            Assert.Contains("SubA", accepted.InclusionReason, StringComparison.Ordinal);
            Assert.Contains("subtype", accepted.InclusionReason, StringComparison.Ordinal);

            var upstream = Trace(edges, altDeclarations, lonelyRun, ImpactDirection.Upstream, 2, defaultKinds);
            Assert.Equal(2, Depth(upstream, alt));
            Assert.DoesNotContain(upstream.Symbols, symbol => symbol.SymbolId == conj);

            var directCallees = DirectCallees(new FakeCapsuleEdgeStore(edges), altDeclarations, directCaller);
            Assert.Contains(directCallees, item => item.SymbolId == lonelyRun);
        }

        var provedEdges = AlternativeEdges(Provenance.CompilerProved);
        var provedAltCallees = DirectCallees(new FakeCapsuleEdgeStore(provedEdges), altDeclarations, alt);
        Assert.DoesNotContain(provedAltCallees, item => item.SymbolId == lonelyRun);
        var provedDirectCallees = DirectCallees(new FakeCapsuleEdgeStore(provedEdges), altDeclarations, directCaller);
        Assert.Contains(provedDirectCallees, item => item.SymbolId == lonelyRun);
        var provedUpstream = Trace(provedEdges, altDeclarations, lonelyRun, ImpactDirection.Upstream, 2, defaultKinds);
        Assert.DoesNotContain(provedUpstream.Symbols, symbol => symbol.SymbolId == alt);
        Assert.Equal(2, Depth(provedUpstream, directCaller));

        var subTest = Id("T:Ns.SubTest", "ChecksAsm");
        var testEdges = new List<EdgeRecord>
        {
            E(iFoo, iFooRun, nameof(EdgeKind.Declares)),
            E(lonely, lonelyRun, nameof(EdgeKind.Declares)),
            E(subTest, lonely, nameof(EdgeKind.Inherits)),
            E(iFooRun, lonelyRun, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(alt, iFooRun, nameof(EdgeKind.Calls), receiver: Constraints([subTest])),
            E(alt, iFooRun, nameof(EdgeKind.StaticallyCalls))
        };
        var projects = ProjectFacts.FromRows([
            new ProjectRow { Name = "App", AssemblyName = "Asm" },
            new ProjectRow
            {
                Name = "Checks",
                AssemblyName = "ChecksAsm",
                MetadataReferenceIdentitiesJson = "[\"xunit.core, Version=1.0.0.0\"]"
            }
        ]);
        var testDeclarations = Decls(iFoo, lonely, subTest, iFooRun, lonelyRun, alt);
        var productionCallees = DirectCallees(new FakeCapsuleEdgeStore(testEdges), testDeclarations, alt, projects);
        Assert.DoesNotContain(productionCallees, item => item.SymbolId == lonelyRun);
        var unfilteredCallees = DirectCallees(new FakeCapsuleEdgeStore(testEdges), testDeclarations, alt);
        var unfiltered = Assert.Single(unfilteredCallees, item => item.SymbolId == lonelyRun);
        Assert.Contains("SubTest", unfiltered.InclusionReason, StringComparison.Ordinal);
        var testUpstream = Trace(testEdges, testDeclarations, lonelyRun, ImpactDirection.Upstream, 2, defaultKinds);
        Assert.Equal(2, Depth(testUpstream, alt));

        var cycA = Id("T:Ns.CycA");
        var cycB = Id("T:Ns.CycB");
        var nowhere = Id("T:Ns.Nowhere");
        var cycRun = Id("M:Ns.CycA.Run");
        var cycOk = Id("M:Ns.CycOk.Run");
        var cycBad = Id("M:Ns.CycBad.Run");
        var cycleEdges = new List<EdgeRecord>
        {
            E(iFoo, iFooRun, nameof(EdgeKind.Declares)),
            E(cycA, cycRun, nameof(EdgeKind.Declares)),
            E(cycA, cycB, nameof(EdgeKind.Inherits)),
            E(cycB, cycA, nameof(EdgeKind.Inherits)),
            E(iFooRun, cycRun, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(cycOk, iFooRun, nameof(EdgeKind.Calls), receiver: Constraints([cycB])),
            E(cycOk, iFooRun, nameof(EdgeKind.StaticallyCalls)),
            E(cycBad, iFooRun, nameof(EdgeKind.Calls), receiver: Constraints([nowhere])),
            E(cycBad, iFooRun, nameof(EdgeKind.StaticallyCalls))
        };
        var cycleDeclarations = Decls(iFoo, cycA, cycB, nowhere, iFooRun, cycRun, cycOk, cycBad);
        var cycleUpstream = Trace(cycleEdges, cycleDeclarations, cycRun, ImpactDirection.Upstream, 2, defaultKinds);
        Assert.Equal(2, Depth(cycleUpstream, cycOk));
        Assert.DoesNotContain(cycleUpstream.Symbols, symbol => symbol.SymbolId == cycBad);
        Assert.Contains(DirectCallees(new FakeCapsuleEdgeStore(cycleEdges), cycleDeclarations, cycOk),
            item => item.SymbolId == cycRun);
        Assert.DoesNotContain(DirectCallees(new FakeCapsuleEdgeStore(cycleEdges), cycleDeclarations, cycBad),
            item => item.SymbolId == cycRun);

        var pagingEdges = AlternativeEdges(Provenance.Possible);
        var expectedPage = DirectCallees(new FakeCapsuleEdgeStore(pagingEdges), altDeclarations, alt)
            .Select(item => item.SymbolId).ToArray();
        Assert.Equal(2, expectedPage.Length);
        using var realStore = OpenStore(DbPath);
        var firstPage = ContextAssembler.BuildTierPage(new FakeCapsuleEdgeStore(pagingEdges), altDeclarations,
            realStore, "snap", SymbolId.Parse(alt), "direct_callees", 3, false, 0, 1);
        Assert.Equal(2, firstPage.TotalItems);
        Assert.Equal([expectedPage[0]], firstPage.Items.Select(item => item.SymbolId).ToArray());
        var secondPage = ContextAssembler.BuildTierPage(new FakeCapsuleEdgeStore(pagingEdges), altDeclarations,
            realStore, "snap", SymbolId.Parse(alt), "direct_callees", 3, false, 1, 1);
        Assert.Equal([expectedPage[1]], secondPage.Items.Select(item => item.SymbolId).ToArray());

        var pBase = Id("T:Ns.PBase");
        var pMid = Id("T:Ns.PMid");
        var pGetOnly = Id("T:Ns.PGetOnly");
        var baseValue = Id("P:Ns.PBase.Value");
        var midValue = Id("P:Ns.PMid.Value");
        var getOnlyValue = Id("P:Ns.PGetOnly.Value");
        var baseGet = Id("M:Ns.PBase.Value.get");
        var baseSet = Id("M:Ns.PBase.Value.set");
        var midGet = Id("M:Ns.PMid.Value.get");
        var midSet = Id("M:Ns.PMid.Value.set");
        var getOnlyGet = Id("M:Ns.PGetOnly.Value.get");
        var baseGetBody = Id("M:Ns.Body.BaseGet");
        var baseSetBody = Id("M:Ns.Body.BaseSet");
        var midGetBody = Id("M:Ns.Body.MidGet");
        var midSetBody = Id("M:Ns.Body.MidSet");
        var getOnlyBody = Id("M:Ns.Body.GetOnlyGet");
        var reader = Id("M:Ns.PReader.Run");
        var writer = Id("M:Ns.PWriter.Run");
        var compound = Id("M:Ns.PCompound.Run");

        List<EdgeRecord> PropertyEdges(string mappingProvenance = Provenance.CompilerProved) =>
        [
            E(pBase, baseValue, nameof(EdgeKind.Declares)),
            E(pMid, midValue, nameof(EdgeKind.Declares)),
            E(pGetOnly, getOnlyValue, nameof(EdgeKind.Declares)),
            E(pMid, pBase, nameof(EdgeKind.Inherits)),
            E(pGetOnly, pBase, nameof(EdgeKind.Inherits)),
            E(baseValue, midValue, nameof(EdgeKind.MayDispatchTo), mappingProvenance),
            E(baseGet, midGet, nameof(EdgeKind.MayDispatchTo), mappingProvenance),
            E(baseSet, midSet, nameof(EdgeKind.MayDispatchTo), mappingProvenance),
            E(baseValue, getOnlyValue, nameof(EdgeKind.MayDispatchTo), mappingProvenance),
            E(baseGet, getOnlyGet, nameof(EdgeKind.MayDispatchTo), mappingProvenance),
            E(baseGet, baseGetBody, nameof(EdgeKind.Calls)),
            E(baseSet, baseSetBody, nameof(EdgeKind.Calls)),
            E(midGet, midGetBody, nameof(EdgeKind.Calls)),
            E(midSet, midSetBody, nameof(EdgeKind.Calls)),
            E(getOnlyGet, getOnlyBody, nameof(EdgeKind.Calls)),
            E(reader, baseValue, nameof(EdgeKind.Reads)),
            E(reader, baseValue, nameof(EdgeKind.StaticallyCalls)),
            E(writer, baseValue, nameof(EdgeKind.Writes)),
            E(writer, baseValue, nameof(EdgeKind.StaticallyCalls)),
            E(compound, baseValue, nameof(EdgeKind.Reads)),
            E(compound, baseValue, nameof(EdgeKind.Writes)),
            E(compound, baseValue, nameof(EdgeKind.StaticallyCalls))
        ];
        var propertyDeclarations = Decls(pBase, pMid, pGetOnly, baseValue, midValue, getOnlyValue,
            baseGet, baseSet, midGet, midSet, getOnlyGet, baseGetBody, baseSetBody, midGetBody, midSetBody,
            getOnlyBody, reader, writer, compound);
        void AddAccessor(string accessor, string role, string associated)
        {
            propertyDeclarations.Add(accessor, accessor, IndexedSymbolKind.Method, null,
                "{\"accessor_kind\":\"" + role + "\",\"associated_symbol\":\"" +
                SymbolId.DocCommentIdOf(associated) + "\"}");
        }
        AddAccessor(baseGet, "get", baseValue);
        AddAccessor(baseSet, "set", baseValue);
        AddAccessor(midGet, "get", midValue);
        AddAccessor(midSet, "set", midValue);
        AddAccessor(getOnlyGet, "get", getOnlyValue);
        propertyDeclarations.SetAccessors(baseValue, [(baseGet, "get"), (baseSet, "set")]);
        propertyDeclarations.SetAccessors(midValue, [(midGet, "get"), (midSet, "set")]);
        propertyDeclarations.SetAccessors(getOnlyValue, [(getOnlyGet, "get")]);

        var propertyEdges = PropertyEdges();
        var fromReader = Trace(propertyEdges, propertyDeclarations, reader, ImpactDirection.Downstream, 4, defaultKinds);
        Assert.Equal(3, Depth(fromReader, midGetBody));
        Assert.Equal(3, Depth(fromReader, getOnlyBody));
        Assert.DoesNotContain(fromReader.Symbols, symbol => symbol.SymbolId == midSetBody);

        var fromWriter = Trace(propertyEdges, propertyDeclarations, writer, ImpactDirection.Downstream, 4, defaultKinds);
        Assert.Equal(3, Depth(fromWriter, midSetBody));
        Assert.DoesNotContain(fromWriter.Symbols, symbol => symbol.SymbolId == midGetBody);
        Assert.DoesNotContain(fromWriter.Symbols, symbol => symbol.SymbolId == getOnlyValue);
        Assert.DoesNotContain(fromWriter.Symbols, symbol => symbol.SymbolId == getOnlyBody);

        var fromCompound = Trace(propertyEdges, propertyDeclarations, compound, ImpactDirection.Downstream, 4, defaultKinds);
        Assert.Equal(1L, Count(fromCompound, baseValue));
        Assert.Equal(3, Depth(fromCompound, midGetBody));
        Assert.Equal(3, Depth(fromCompound, midSetBody));

        var upstreamMidGet = Trace(propertyEdges, propertyDeclarations, midGet, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Equal(1, Depth(upstreamMidGet, baseGet));
        Assert.Equal(2, Depth(upstreamMidGet, reader));
        Assert.Equal(2, Depth(upstreamMidGet, compound));
        Assert.DoesNotContain(upstreamMidGet.Symbols, symbol => symbol.SymbolId == writer);

        var readerCallees = DirectCallees(new FakeCapsuleEdgeStore(propertyEdges), propertyDeclarations, reader);
        var readerImpl = Assert.Single(readerCallees, item => item.SymbolId == midValue);
        Assert.Equal("global_implementation_relation", readerImpl.Provenance);
        Assert.Equal(CapsuleRelationship.IndirectDispatchCandidate, readerImpl.Relationship);
        Assert.Contains(readerCallees, item => item.SymbolId == getOnlyValue);
        var writerCallees = DirectCallees(new FakeCapsuleEdgeStore(propertyEdges), propertyDeclarations, writer);
        Assert.Contains(writerCallees, item => item.SymbolId == midValue);
        Assert.DoesNotContain(writerCallees, item => item.SymbolId == getOnlyValue);

        var possiblePropertyEdges = PropertyEdges(Provenance.Possible);
        var possibleReaderCallees = DirectCallees(new FakeCapsuleEdgeStore(possiblePropertyEdges), propertyDeclarations, reader);
        var possibleImpl = Assert.Single(possibleReaderCallees, item => item.SymbolId == midValue);
        Assert.Equal(Provenance.Possible, possibleImpl.Provenance);

        var eBase = Id("T:Ns.EBase");
        var eImpl = Id("T:Ns.EImpl");
        var baseEvent = Id("E:Ns.EBase.Changed");
        var implEvent = Id("E:Ns.EImpl.Changed");
        var baseAdd = Id("M:Ns.EBase.Changed.add");
        var baseRemove = Id("M:Ns.EBase.Changed.remove");
        var implAdd = Id("M:Ns.EImpl.Changed.add");
        var implRemove = Id("M:Ns.EImpl.Changed.remove");
        var subscriber = Id("M:Ns.Subscriber.Run");
        var raiser = Id("M:Ns.Raiser.Run");
        var eventDeclarations = Decls(eBase, eImpl, baseEvent, implEvent, baseAdd, baseRemove, implAdd, implRemove,
            subscriber, raiser);
        void AddEventAccessor(string accessor, string role, string associated)
        {
            eventDeclarations.Add(accessor, accessor, IndexedSymbolKind.Method, null,
                "{\"accessor_kind\":\"" + role + "\",\"associated_symbol\":\"" +
                SymbolId.DocCommentIdOf(associated) + "\"}");
        }
        AddEventAccessor(baseAdd, "add", baseEvent);
        AddEventAccessor(baseRemove, "remove", baseEvent);
        AddEventAccessor(implAdd, "add", implEvent);
        AddEventAccessor(implRemove, "remove", implEvent);
        eventDeclarations.SetAccessors(baseEvent, [(baseAdd, "add"), (baseRemove, "remove")]);
        eventDeclarations.SetAccessors(implEvent, [(implAdd, "add"), (implRemove, "remove")]);
        var eventEdges = new List<EdgeRecord>
        {
            E(eBase, baseEvent, nameof(EdgeKind.Declares)),
            E(eImpl, implEvent, nameof(EdgeKind.Declares)),
            E(eImpl, eBase, nameof(EdgeKind.Inherits)),
            E(baseEvent, implEvent, nameof(EdgeKind.MayDispatchTo)),
            E(baseAdd, implAdd, nameof(EdgeKind.MayDispatchTo)),
            E(baseRemove, implRemove, nameof(EdgeKind.MayDispatchTo)),
            E(subscriber, baseEvent, nameof(EdgeKind.Writes)),
            E(subscriber, baseEvent, nameof(EdgeKind.StaticallyCalls)),
            E(raiser, baseEvent, nameof(EdgeKind.Reads)),
            E(raiser, baseEvent, nameof(EdgeKind.StaticallyCalls))
        };
        var fromSubscriber = Trace(eventEdges, eventDeclarations, subscriber, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(2, Depth(fromSubscriber, implEvent));
        Assert.Equal(2, Depth(fromSubscriber, implAdd));
        var upstreamImplAdd = Trace(eventEdges, eventDeclarations, implAdd, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Equal(2, Depth(upstreamImplAdd, subscriber));
        Assert.DoesNotContain(upstreamImplAdd.Symbols, symbol => symbol.SymbolId == raiser);
        var fromRaiser = Trace(eventEdges, eventDeclarations, raiser, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(2, Depth(fromRaiser, implEvent));

        var gBase = Id("T:Ns.GBase");
        var gMid = Id("T:Ns.GMid");
        var groupBase = Id("M:Ns.GBase.Run");
        var groupMid = Id("M:Ns.GMid.Run");
        var groupCaller = Id("M:Ns.GroupCaller.Run");
        var groupEdges = new List<EdgeRecord>
        {
            E(gBase, groupBase, nameof(EdgeKind.Declares)),
            E(gMid, groupMid, nameof(EdgeKind.Declares)),
            E(gMid, gBase, nameof(EdgeKind.Inherits)),
            E(groupBase, groupMid, nameof(EdgeKind.MayDispatchTo)),
            E(groupCaller, groupBase, nameof(EdgeKind.MethodGroupRef))
        };
        var groupDeclarations = Decls(gBase, gMid, groupBase, groupMid, groupCaller);
        var fromGroup = Trace(groupEdges, groupDeclarations, groupCaller, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(1, Depth(fromGroup, groupBase));
        Assert.Equal(2, Depth(fromGroup, groupMid));
        var upstreamGroup = Trace(groupEdges, groupDeclarations, groupMid, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Equal(2, Depth(upstreamGroup, groupCaller));
        var groupContext = Ctx(new FakeCapsuleEdgeStore(groupEdges), groupDeclarations, groupMid, 3);
        var groupCallers = BuildCallers(groupContext, 1, 3);
        var groupItem = Assert.Single(groupCallers, item => item.SymbolId == groupCaller);
        Assert.False(groupItem.Direct);
        Assert.Equal(nameof(EdgeKind.MethodGroupRef), groupItem.EdgeKind);
        var groupCallees = DirectCallees(new FakeCapsuleEdgeStore(groupEdges), groupDeclarations, groupCaller);
        Assert.Contains(groupCallees, item => item.SymbolId == groupBase);
        Assert.DoesNotContain(groupCallees, item => item.SymbolId == groupMid);
    }

    [Fact]
    public void IndependentArrivalsKeepLegalWitnesses()
    {
        var root = Id("M:Ns.Root.Run");
        var blockedCaller = Id("M:Ns.ABlocked.Run");
        var allowedCaller = Id("M:Ns.ZAllowed.Run");
        var staticV = Id("M:Ns.Base.V");
        var midV = Id("M:Ns.Mid.V");
        var leafV = Id("M:Ns.Leaf.V");
        var otherV = Id("M:Ns.OtherImpl.V");
        var baseType = Id("T:Ns.Base");
        var midType = Id("T:Ns.Mid");
        var leafType = Id("T:Ns.Leaf");
        var otherType = Id("T:Ns.OtherImpl");
        var defaultKinds = ImpactReachability.DefaultTraversalKinds;

        List<EdgeRecord> Edges() =>
        [
            E(root, blockedCaller, nameof(EdgeKind.Calls)),
            E(root, allowedCaller, nameof(EdgeKind.Calls)),
            E(blockedCaller, staticV, nameof(EdgeKind.Calls)),
            E(allowedCaller, staticV, nameof(EdgeKind.Calls), receiver: Constraints([midType])),
            E(allowedCaller, staticV, nameof(EdgeKind.StaticallyCalls)),
            E(staticV, midV, nameof(EdgeKind.MayDispatchTo)),
            E(midV, leafV, nameof(EdgeKind.MayDispatchTo)),
            E(baseType, staticV, nameof(EdgeKind.Declares)),
            E(midType, midV, nameof(EdgeKind.Declares)),
            E(leafType, leafV, nameof(EdgeKind.Declares)),
            E(otherType, otherV, nameof(EdgeKind.Declares)),
            E(midType, baseType, nameof(EdgeKind.Inherits)),
            E(leafType, midType, nameof(EdgeKind.Inherits)),
            E(otherType, baseType, nameof(EdgeKind.Inherits)),
            E(staticV, otherV, nameof(EdgeKind.MayDispatchTo))
        ];
        var declarations = Decls(root, blockedCaller, allowedCaller, staticV, midV, leafV, otherV,
            baseType, midType, leafType, otherType);

        foreach (var edges in new[] { Edges(), Edges().AsEnumerable().Reverse().ToList() })
        {
            var downstream = Trace(edges, declarations, root, ImpactDirection.Downstream, 5, defaultKinds);
            Assert.Equal(2, Depth(downstream, staticV));
            Assert.Equal(2L, Count(downstream, staticV));
            Assert.Equal(3, Depth(downstream, midV));
            Assert.Equal(1L, Count(downstream, midV));
            Assert.Equal(4, Depth(downstream, leafV));
            Assert.Equal(1L, Count(downstream, leafV));
            Assert.DoesNotContain(downstream.Symbols, symbol => symbol.SymbolId == otherV);
            Assert.Equal(
                [$"{root}-Calls->{allowedCaller}", $"{allowedCaller}-Calls->{staticV}", $"{staticV}-MayDispatchTo->{midV}"],
                Hops(downstream, midV));
            Assert.Equal(
                [$"{root}-Calls->{allowedCaller}", $"{allowedCaller}-Calls->{staticV}",
                    $"{staticV}-MayDispatchTo->{midV}", $"{midV}-MayDispatchTo->{leafV}"],
                Hops(downstream, leafV));

            var upstream = Trace(edges, declarations, leafV, ImpactDirection.Upstream, 5, defaultKinds);
            Assert.Equal(1, Depth(upstream, midV));
            Assert.Equal(2, Depth(upstream, staticV));
            Assert.Equal(3, Depth(upstream, allowedCaller));
            Assert.Equal(4, Depth(upstream, root));
            Assert.Equal(1L, Count(upstream, root));
            Assert.DoesNotContain(upstream.Symbols, symbol => symbol.SymbolId == blockedCaller);
            Assert.Equal(
                [$"{midV}-MayDispatchTo->{leafV}", $"{staticV}-MayDispatchTo->{midV}",
                    $"{allowedCaller}-Calls->{staticV}", $"{root}-Calls->{allowedCaller}"],
                Hops(upstream, root));

            var context = Ctx(new FakeCapsuleEdgeStore(edges), declarations, midV, 5);
            var callers = BuildCallers(context, 1, 5);
            Assert.Single(callers, item => item.SymbolId == allowedCaller);
            Assert.DoesNotContain(callers, item => item.SymbolId == blockedCaller);
            Assert.Contains(context.Upstream.Coverage, pair => pair.Key == staticV && pair.Value == 1);
        }

        var parallelEdges = Edges();
        parallelEdges.Add(E(blockedCaller, staticV, nameof(EdgeKind.References)));
        var parallel = Trace(parallelEdges, declarations, root, ImpactDirection.Downstream, 5, defaultKinds);
        Assert.Equal(2L, Count(parallel, staticV));
        Assert.Equal(1L, Count(parallel, midV));

        var middle = Id("M:Ns.Middle.Run");
        var longerDeclarations = Decls(root, blockedCaller, allowedCaller, middle, staticV, midV, leafV, otherV,
            baseType, midType, leafType, otherType);
        var longerEdges = new List<EdgeRecord>
        {
            E(root, blockedCaller, nameof(EdgeKind.Calls)),
            E(root, middle, nameof(EdgeKind.Calls)),
            E(middle, allowedCaller, nameof(EdgeKind.Calls)),
            E(blockedCaller, staticV, nameof(EdgeKind.Calls)),
            E(allowedCaller, staticV, nameof(EdgeKind.Calls), receiver: Constraints([midType])),
            E(allowedCaller, staticV, nameof(EdgeKind.StaticallyCalls)),
            E(staticV, midV, nameof(EdgeKind.MayDispatchTo)),
            E(midType, baseType, nameof(EdgeKind.Inherits)),
            E(baseType, staticV, nameof(EdgeKind.Declares)),
            E(midType, midV, nameof(EdgeKind.Declares))
        };
        var longer = Trace(longerEdges, longerDeclarations, root, ImpactDirection.Downstream, 5, defaultKinds);
        Assert.Equal(2, Depth(longer, staticV));
        Assert.Equal(1L, Count(longer, staticV));
        Assert.Equal(4, Depth(longer, midV));
        Assert.Equal(1L, Count(longer, midV));
        Assert.Equal(
            [$"{root}-Calls->{middle}", $"{middle}-Calls->{allowedCaller}",
                $"{allowedCaller}-Calls->{staticV}", $"{staticV}-MayDispatchTo->{midV}"],
            Hops(longer, midV));

        var frontierBlocked = Trace(
            [E(root, blockedCaller, nameof(EdgeKind.Calls)), E(blockedCaller, staticV, nameof(EdgeKind.Calls)),
                E(staticV, midV, nameof(EdgeKind.MayDispatchTo)), E(baseType, staticV, nameof(EdgeKind.Declares)),
                E(midType, midV, nameof(EdgeKind.Declares)), E(midType, baseType, nameof(EdgeKind.Inherits))],
            declarations, root, ImpactDirection.Downstream, 2, defaultKinds);
        Assert.False(frontierBlocked.Symbols.Single(symbol => symbol.SymbolId == staticV).IsFrontier);

        var cycleEdges = Edges();
        cycleEdges.Add(E(leafV, staticV, nameof(EdgeKind.MayDispatchTo), Provenance.Possible));
        var cycle = Trace(cycleEdges, declarations, root, ImpactDirection.Downstream, 6, defaultKinds);
        Assert.Equal(4, Depth(cycle, leafV));
        Assert.Equal(1L, Count(cycle, leafV));
        Assert.Equal(1, cycle.Symbols.Count(symbol => symbol.SymbolId == leafV));

        var subType = Id("T:Ns.LeafSub");
        var chainCaller = Id("M:Ns.ChainCaller.Run");
        var chainDeclarations = Decls(baseType, midType, leafType, subType, staticV, midV, leafV, chainCaller);
        List<EdgeRecord> ChainEdges(string firstProvenance, string secondProvenance) =>
        [
            E(baseType, staticV, nameof(EdgeKind.Declares)),
            E(midType, midV, nameof(EdgeKind.Declares)),
            E(leafType, leafV, nameof(EdgeKind.Declares)),
            E(midType, baseType, nameof(EdgeKind.Inherits)),
            E(leafType, midType, nameof(EdgeKind.Inherits)),
            E(subType, leafType, nameof(EdgeKind.Inherits)),
            E(staticV, midV, nameof(EdgeKind.MayDispatchTo), firstProvenance),
            E(midV, leafV, nameof(EdgeKind.MayDispatchTo), secondProvenance),
            E(chainCaller, staticV, nameof(EdgeKind.Calls), receiver: Constraints([subType])),
            E(chainCaller, staticV, nameof(EdgeKind.StaticallyCalls))
        ];
        var allPossible = Trace(ChainEdges(Provenance.Possible, Provenance.Possible), chainDeclarations,
            chainCaller, ImpactDirection.Downstream, 4, defaultKinds);
        Assert.Equal(3, Depth(allPossible, leafV));
        var provedFirst = Trace(ChainEdges(Provenance.CompilerProved, Provenance.Possible), chainDeclarations,
            chainCaller, ImpactDirection.Downstream, 4, defaultKinds);
        Assert.DoesNotContain(provedFirst.Symbols, symbol => symbol.SymbolId == leafV);
        var upstreamChain = Trace(ChainEdges(Provenance.Possible, Provenance.Possible), chainDeclarations,
            leafV, ImpactDirection.Upstream, 4, defaultKinds);
        Assert.Equal(3, Depth(upstreamChain, chainCaller));
        var upstreamProved = Trace(ChainEdges(Provenance.CompilerProved, Provenance.Possible), chainDeclarations,
            leafV, ImpactDirection.Upstream, 4, defaultKinds);
        Assert.DoesNotContain(upstreamProved.Symbols, symbol => symbol.SymbolId == chainCaller);
    }

    [Fact]
    public void SupportEdgePerImplementation()
    {
        var baseType = Id("T:Ns.Base");
        var midType = Id("T:Ns.Mid");
        var otherType = Id("T:Ns.Other");
        var mid2Type = Id("T:Ns.Mid2");
        var baseV = Id("M:Ns.Base.V");
        var midV = Id("M:Ns.Mid.V");
        var mid2V = Id("M:Ns.Mid2.V");
        var baseP = Id("P:Ns.Base.P");
        var midP = Id("P:Ns.Mid.P");
        var x = Id("M:Ns.X.Run");
        var declarations = Decls(baseType, midType, otherType, mid2Type, baseV, midV, mid2V, baseP, midP, x);
        var defaultKinds = ImpactReachability.DefaultTraversalKinds;
        var edges = new List<EdgeRecord>
        {
            E(baseType, baseV, nameof(EdgeKind.Declares)),
            E(midType, midV, nameof(EdgeKind.Declares)),
            E(baseType, baseP, nameof(EdgeKind.Declares)),
            E(midType, midP, nameof(EdgeKind.Declares)),
            E(midType, baseType, nameof(EdgeKind.Inherits)),
            E(otherType, baseType, nameof(EdgeKind.Inherits)),
            E(baseV, midV, nameof(EdgeKind.MayDispatchTo)),
            E(baseP, midP, nameof(EdgeKind.MayDispatchTo)),
            E(mid2Type, mid2V, nameof(EdgeKind.Declares)),
            E(mid2Type, baseType, nameof(EdgeKind.Inherits)),
            E(baseV, mid2V, nameof(EdgeKind.MayDispatchTo)),
            E(x, baseV, nameof(EdgeKind.Calls), receiver: Constraints([midType])),
            E(x, baseV, nameof(EdgeKind.StaticallyCalls)),
            E(x, baseV, nameof(EdgeKind.MethodGroupRef))
        };

        foreach (var ordered in new[] { edges, edges.AsEnumerable().Reverse().ToList() })
        {
            var downstream = Trace(ordered, declarations, x, ImpactDirection.Downstream, 3, defaultKinds);
            Assert.Equal(1, Depth(downstream, baseV));
            Assert.Equal(1L, Count(downstream, baseV));
            Assert.Equal(2, Depth(downstream, midV));
            Assert.Equal(1L, Count(downstream, midV));
            Assert.Equal(
                [$"{x}-Calls->{baseV}", $"{baseV}-MayDispatchTo->{midV}"],
                Hops(downstream, midV));
            Assert.Equal(2, Depth(downstream, mid2V));
            Assert.Equal(1L, Count(downstream, mid2V));
            Assert.Equal(
                [$"{x}-MethodGroupRef->{baseV}", $"{baseV}-MayDispatchTo->{mid2V}"],
                Hops(downstream, mid2V));
        }
    }

    [Fact]
    public void DispatchDecisionIsSymmetric()
    {
        var baseType = Id("T:Ns.Base");
        var midType = Id("T:Ns.Mid");
        var otherType = Id("T:Ns.Other");
        var baseV = Id("M:Ns.Base.V");
        var midV = Id("M:Ns.Mid.V");
        var baseP = Id("P:Ns.Base.P");
        var midP = Id("P:Ns.Mid.P");
        var otherX = Id("M:Ns.Other.X");
        var declarations = Decls(baseType, midType, otherType, baseV, midV, baseP, midP, otherX);
        var defaultKinds = ImpactReachability.DefaultTraversalKinds;
        var baseEdges = new List<EdgeRecord>
        {
            E(baseType, baseV, nameof(EdgeKind.Declares)),
            E(midType, midV, nameof(EdgeKind.Declares)),
            E(baseType, baseP, nameof(EdgeKind.Declares)),
            E(midType, midP, nameof(EdgeKind.Declares)),
            E(midType, baseType, nameof(EdgeKind.Inherits)),
            E(otherType, baseType, nameof(EdgeKind.Inherits)),
            E(baseV, midV, nameof(EdgeKind.MayDispatchTo)),
            E(baseP, midP, nameof(EdgeKind.MayDispatchTo))
        };

        void CheckRow(int row, string target, string implementation, bool reached, params EdgeRecord[] extra)
        {
            var edges = new List<EdgeRecord>(baseEdges);
            edges.AddRange(extra);
            foreach (var ordered in new[] { edges, edges.AsEnumerable().Reverse().ToList() })
            {
                var upstream = Trace(ordered, declarations, implementation, ImpactDirection.Upstream, 3, defaultKinds);
                var downstream = Trace(ordered, declarations, otherX, ImpactDirection.Downstream, 3, defaultKinds);
                if (reached)
                {
                    Assert.Contains(upstream.Symbols, symbol => symbol.SymbolId == otherX);
                    Assert.Equal(2, Depth(upstream, otherX));
                    Assert.Contains(downstream.Symbols, symbol => symbol.SymbolId == implementation);
                    Assert.Equal(2, Depth(downstream, implementation));
                }
                else
                {
                    Assert.DoesNotContain(upstream.Symbols, symbol => symbol.SymbolId == otherX);
                    Assert.DoesNotContain(downstream.Symbols, symbol => symbol.SymbolId == implementation);
                }

                if (row is 7 or 8)
                {
                    Assert.Equal(1, Depth(downstream, target));
                    Assert.Equal(1L, Count(downstream, target));
                    Assert.Equal(1L, Count(downstream, implementation));
                    Assert.Equal(
                        [$"{otherX}-MethodGroupRef->{target}", $"{target}-MayDispatchTo->{implementation}"],
                        Hops(downstream, implementation));
                    Assert.Equal([$"{otherX}-Calls->{target}"], Hops(downstream, target));
                    Assert.Equal(
                        [$"{target}-MayDispatchTo->{implementation}", $"{otherX}-MethodGroupRef->{target}"],
                        Hops(upstream, otherX));
                    var frontier = Trace(ordered, declarations, otherX, ImpactDirection.Downstream, 1, defaultKinds);
                    Assert.True(frontier.Symbols.Single(symbol => symbol.SymbolId == target).IsFrontier);
                }

                if (row == 2)
                {
                    var frontier = Trace(ordered, declarations, otherX, ImpactDirection.Downstream, 1, defaultKinds);
                    Assert.False(frontier.Symbols.Single(symbol => symbol.SymbolId == target).IsFrontier);
                }
            }
        }

        CheckRow(1, baseV, midV, false,
            E(otherX, baseV, nameof(EdgeKind.Calls), receiver: Constraints([otherType])));
        CheckRow(2, baseV, midV, false,
            E(otherX, baseV, nameof(EdgeKind.Calls), receiver: Constraints([otherType])),
            E(otherX, baseV, nameof(EdgeKind.StaticallyCalls)));
        CheckRow(3, baseV, midV, true,
            E(otherX, baseV, nameof(EdgeKind.Calls), receiver: Constraints([midType])),
            E(otherX, baseV, nameof(EdgeKind.StaticallyCalls)));
        CheckRow(4, baseV, midV, false,
            E(otherX, baseV, nameof(EdgeKind.Calls)),
            E(otherX, baseV, nameof(EdgeKind.StaticallyCalls)));
        CheckRow(5, baseV, midV, true,
            E(otherX, baseV, nameof(EdgeKind.MethodGroupRef)));
        CheckRow(6, baseV, midV, false,
            E(otherX, baseV, nameof(EdgeKind.StaticallyCalls)));
        CheckRow(7, baseV, midV, true,
            E(otherX, baseV, nameof(EdgeKind.Calls), receiver: Constraints([otherType])),
            E(otherX, baseV, nameof(EdgeKind.MethodGroupRef)));
        CheckRow(8, baseV, midV, true,
            E(otherX, baseV, nameof(EdgeKind.Calls), receiver: Constraints([otherType])),
            E(otherX, baseV, nameof(EdgeKind.StaticallyCalls)),
            E(otherX, baseV, nameof(EdgeKind.MethodGroupRef)));
        CheckRow(9, baseP, midP, false,
            E(otherX, baseP, nameof(EdgeKind.Reads), receiver: Constraints([otherType])),
            E(otherX, baseP, nameof(EdgeKind.StaticallyCalls)));
        CheckRow(10, baseP, midP, true,
            E(otherX, baseP, nameof(EdgeKind.Reads), receiver: Constraints([midType])),
            E(otherX, baseP, nameof(EdgeKind.StaticallyCalls)));
        CheckRow(11, baseP, midP, true,
            E(otherX, baseP, nameof(EdgeKind.Reads)),
            E(otherX, baseP, nameof(EdgeKind.StaticallyCalls)));
        CheckRow(12, baseP, midP, false,
            E(otherX, baseP, nameof(EdgeKind.Reads)));
    }
}
