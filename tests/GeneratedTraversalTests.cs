using System.Reflection;
using System.Text.Json;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class GeneratedTraversalTests : IntegrationTestBase
{
    private static string Id(string docCommentId, string assembly = "Asm") =>
        SymbolId.Compose(docCommentId, assembly);

    private static EdgeRecord E(string source, string target, string kind,
        string provenance = Provenance.CompilerProved, string? document = null, int? startLine = null,
        bool crossGenerated = false, string? receiver = null) => new()
    {
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        SnapshotId = "snap",
        ExtractorVersion = VersionConstants.ExtractorVersion,
        SourceDocumentPath = document,
        SourceStartLine = startLine,
        SourceStartColumn = startLine.HasValue ? 0 : null,
        SourceEndLine = startLine,
        SourceEndColumn = startLine.HasValue ? 5 : null,
        IsCrossGenerated = crossGenerated,
        ReceiverTypeConstraintsJson = receiver
    };

    private static FakeCapsuleDeclarationStore Decls(params string[] ids)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var id in ids)
            declarations.Add(id, id);
        return declarations;
    }

    private static (string A, string P1, string P2, string P3, string Q1, string Q2, string Q3,
        string R1, string R2, string R3, FakeCapsuleDeclarationStore Declarations,
        List<EdgeRecord> Edges) SharedChain()
    {
        var a = Id("M:Ns.A.Run");
        var p1 = Id("M:Ns.P1.Run");
        var p2 = Id("M:Ns.P2.Run");
        var p3 = Id("M:Ns.P3.Run");
        var q1 = Id("M:Ns.Q1.Run");
        var q2 = Id("M:Ns.Q2.Run");
        var q3 = Id("M:Ns.Q3.Run");
        var r1 = Id("M:Ns.R1.Run");
        var r2 = Id("M:Ns.R2.Run");
        var r3 = Id("M:Ns.R3.Run");
        var declarations = Decls(a, p1, p2, p3, q1, q2, q3, r1, r2, r3);
        var edges = new List<EdgeRecord>
        {
            E(p1, a, nameof(EdgeKind.Calls)),
            E(p2, a, nameof(EdgeKind.Calls)),
            E(p3, a, nameof(EdgeKind.Calls)),
            E(q1, p1, nameof(EdgeKind.Calls)),
            E(q2, p2, nameof(EdgeKind.Calls)),
            E(q3, p3, nameof(EdgeKind.Calls)),
            E(r1, q1, nameof(EdgeKind.Calls)),
            E(r2, q2, nameof(EdgeKind.Calls)),
            E(r3, q3, nameof(EdgeKind.Calls))
        };
        return (a, p1, p2, p3, q1, q2, q3, r1, r2, r3, declarations, edges);
    }

    private static ContextCapsule Capsule(IEdgeStore edges, IDeclarationStore declarations, string anchor,
        int maxHops, bool includeGenerated, string snapshotId = "snap") =>
        ContextAssembler.ResolveAndAssemble(edges, declarations,
            new ContextLookup(snapshotId, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 100_000, maxHops, includeGenerated));

    private static ContextTierContext TierContext(IEdgeStore edges, IDeclarationStore declarations, string anchorId,
        int maxHops, bool includeGenerated, CancellationToken cancellationToken = default) =>
        new(edges, declarations, "snap", SymbolId.Parse(anchorId), maxHops, includeGenerated, null, cancellationToken);

    private static ContextTierContext TierContext(IEdgeStore edges, IDeclarationStore declarations, string snapshotId, string anchorId,
        int maxHops, bool includeGenerated) =>
        new(edges, declarations, snapshotId, SymbolId.Parse(anchorId), maxHops, includeGenerated);

    private static string[] IdsOf(IEnumerable<CapsuleItem> items) => [.. items.Select(item => item.SymbolId)];

    private static string[] RowIdsOf(CapsuleSection section) => [.. section.Rows.Select(row => row.symbol.symbol_id)];

    private static List<CapsuleItem> BuildTests(ContextTierContext context) =>
        context.MaterializeCandidates(context.ListEligibleCandidates(context.Upstream.BuildTests()));

    private static string[] HopSources(ImpactPath path) =>
        [.. path.Hops.Select(hop => hop.SourceSymbolId)];

    private static HashSet<string> ResolveSeedSet(ContextTierContext context) =>
        SeedResolver.ResolveSeeds(context.TraversalGraph, context.SymbolId.Value, ImpactDirection.Upstream,
            ContextUpstreamProjection.TierKinds, context.CancellationToken)
            .ToHashSet(StringComparer.Ordinal);

    private static string[] UpstreamIdsAtDepth(ContextTierContext context, int minDepth, int maxDepth)
    {
        var seeds = ResolveSeedSet(context);
        return context.Upstream.Coverage
            .Where(pair => !seeds.Contains(pair.Key) && pair.Value >= minDepth && pair.Value <= maxDepth)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key)
            .ToArray();
    }

    private async Task<(string SnapshotId, string AnchorId)> IndexAsync()
    {
        CreateProject("GenProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace GenProj;
                public class Target { public void Hit() { } }
                public class ProductionCaller { public void Call(Target target) => target.Hit(); }
                """,
            ["Gen.g.cs"] = """
                // <auto-generated/>
                namespace GenProj;
                public class GeneratedCaller { public void Call(Target target) => target.Hit(); }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        return (snapshot, ResolveSymbolId(snapshot, "global::GenProj.Target.Hit"));
    }

    [Fact]
    public async Task GeneratedCaller_ExcludedByDefault_IncludedByFlag()
    {
        var (snapshot, anchor) = await IndexAsync();
        using var store = OpenStore(DbPath);
        var excluded = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);
        Assert.DoesNotContain(excluded.DirectCallers.Rows,
            row => row.symbol.fqn == "global::GenProj.GeneratedCaller.Call");
        Assert.Contains(excluded.DirectCallers.Rows,
            row => row.symbol.fqn == "global::GenProj.ProductionCaller.Call");

        var included = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1, IncludeGenerated: true), store, store);
        Assert.Contains(included.DirectCallers.Rows,
            row => row.symbol.fqn == "global::GenProj.GeneratedCaller.Call");
    }

    [Fact]
    public async Task GeneratedOnlyAnchor_NeedsIncludeGenerated()
    {
        var (snapshot, _) = await IndexAsync();
        var generatedAnchor = ResolveSymbolId(snapshot, "global::GenProj.GeneratedCaller.Call");
        using var store = OpenStore(DbPath);
        var excluded = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, generatedAnchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);
        Assert.True(ContextCapsuleJson.Measure(excluded) > 0);
        var included = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, generatedAnchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1, IncludeGenerated: true), store, store);
        Assert.Equal(generatedAnchor, included.Anchor.SymbolId);
    }

    [Fact]
    public void GeneratedCallerCannotBridge()
    {
        var a = Id("M:Ns.Anchor.Run");
        var g = Id("M:Ns.Generated.Run");
        var h = Id("M:Ns.Hand.Run");
        var b = Id("M:Ns.Visible.Run");
        var testHand = Id("M:Ns.Tests.HandTest");
        var edges = new FakeCapsuleEdgeStore([
            E(g, a, nameof(EdgeKind.Calls)),
            E(h, g, nameof(EdgeKind.Calls)),
            E(b, a, nameof(EdgeKind.Calls)),
            E(h, testHand, nameof(EdgeKind.TestedBy))
        ]);
        var declarations = Decls(a, g, h, b, testHand);
        declarations.GeneratedOnly.Add(g);

        var hidden = Capsule(edges, declarations, a, 3, false);
        Assert.Equal([b], RowIdsOf(hidden.DirectCallers));
        Assert.Empty(hidden.RelevantTests);
        Assert.Empty(hidden.SuggestedVerification);
        Assert.Equal(1, hidden.Topology!.Current.IncomingSymbolCount);
        var hiddenPaths = Assert.Single(hidden.IncomingPaths);
        Assert.Equal([b], HopSources(hiddenPaths));
        Assert.DoesNotContain(hidden.IncomingPaths.SelectMany(path => path.Hops),
            hop => hop.SourceSymbolId == g || hop.SourceSymbolId == h);

        var hiddenContext = TierContext(edges, declarations, a, 3, false);
        Assert.Equal([b], UpstreamIdsAtDepth(hiddenContext, 1, 1));
        Assert.Empty(UpstreamIdsAtDepth(hiddenContext, 2, 3));
        Assert.Empty(BuildTests(hiddenContext));

        var included = Capsule(edges, declarations, a, 3, true);
        Assert.Equal(new[] { b, g }.OrderBy(id => id, StringComparer.Ordinal).ToArray(), RowIdsOf(included.DirectCallers));
        Assert.Equal([testHand], IdsOf(included.RelevantTests));
        Assert.Equal(3, included.Topology!.Current.IncomingSymbolCount);
        Assert.Contains(included.IncomingPaths,
            path => path.Hops.Count == 2 && path.Hops[0].SourceSymbolId == g && path.Hops[1].SourceSymbolId == h);

        var includedContext = TierContext(edges, declarations, a, 3, true);
        Assert.Contains(g, UpstreamIdsAtDepth(includedContext, 1, 1));
        Assert.Equal([h], UpstreamIdsAtDepth(includedContext, 2, 3));
        Assert.Equal([testHand], IdsOf(BuildTests(includedContext)));

        var a2 = Id("M:Ns.AnchorTwo.Run");
        var g2 = Id("M:Ns.GeneratedTwo.Run");
        var c2 = Id("M:Ns.HandTarget.Run");
        var d2 = Id("M:Ns.VisibleTarget.Run");
        var reverseEdges = new FakeCapsuleEdgeStore([
            E(a2, g2, nameof(EdgeKind.Calls)),
            E(g2, c2, nameof(EdgeKind.Calls)),
            E(a2, d2, nameof(EdgeKind.Calls))
        ]);
        var reverseDeclarations = Decls(a2, g2, c2, d2);
        reverseDeclarations.GeneratedOnly.Add(g2);

        var hiddenReverse = Capsule(reverseEdges, reverseDeclarations, a2, 3, false);
        Assert.Equal(1, hiddenReverse.Topology!.Current.OutgoingSymbolCount);
        Assert.Equal([d2], RowIdsOf(hiddenReverse.DirectCallees));
        Assert.DoesNotContain(hiddenReverse.OutgoingPaths.SelectMany(path => path.Hops),
            hop => hop.SourceSymbolId == g2 || hop.TargetSymbolId == g2 || hop.TargetSymbolId == c2);

        var includedReverse = Capsule(reverseEdges, reverseDeclarations, a2, 3, true);
        Assert.Equal(3, includedReverse.Topology!.Current.OutgoingSymbolCount);
        Assert.Contains(g2, RowIdsOf(includedReverse.DirectCallees));
        Assert.Contains(includedReverse.OutgoingPaths,
            path => path.Hops.Count == 2 && path.Hops[0].TargetSymbolId == g2 && path.Hops[1].TargetSymbolId == c2);
    }

    [Fact]
    public void GeneratedBoundariesAndSeeds()
    {
        var a = Id("M:Ns.Anchor.Run");
        var b = Id("M:Ns.Visible.Run");
        var g = Id("M:Ns.Generated.Run");
        var frontierEdges = new FakeCapsuleEdgeStore([
            E(b, a, nameof(EdgeKind.Calls)),
            E(g, b, nameof(EdgeKind.Calls))
        ]);
        var frontierDeclarations = Decls(a, b, g);
        frontierDeclarations.GeneratedOnly.Add(g);

        var hiddenFrontier = Capsule(frontierEdges, frontierDeclarations, a, 1, false);
        var hiddenPath = Assert.Single(hiddenFrontier.IncomingPaths);
        Assert.False(hiddenPath.Truncated);
        Assert.Equal(1, hiddenFrontier.Topology!.Current.IncomingSymbolCount);

        var includedFrontier = Capsule(frontierEdges, frontierDeclarations, a, 1, true);
        var includedPath = Assert.Single(includedFrontier.IncomingPaths);
        Assert.True(includedPath.Truncated);
        Assert.Equal(1, includedFrontier.Topology!.Current.IncomingSymbolCount);

        var type = Id("T:Ns.Holder");
        var memberVisible = Id("M:Ns.Holder.Visible");
        var memberGenerated = Id("M:Ns.Holder.Generated");
        var callerVisible = Id("M:Ns.Caller.Visible");
        var callerGenerated = Id("M:Ns.Caller.Generated");
        var typeEdges = new FakeCapsuleEdgeStore([
            E(type, memberVisible, nameof(EdgeKind.Declares)),
            E(type, memberGenerated, nameof(EdgeKind.Declares)),
            E(callerVisible, memberVisible, nameof(EdgeKind.Calls)),
            E(callerGenerated, memberGenerated, nameof(EdgeKind.Calls))
        ]);
        var typeDeclarations = Decls(type, memberVisible, memberGenerated, callerVisible, callerGenerated);
        typeDeclarations.GeneratedOnly.Add(memberGenerated);

        var hiddenType = Capsule(typeEdges, typeDeclarations, type, 2, false);
        Assert.Equal([callerVisible], RowIdsOf(hiddenType.DirectCallers));
        Assert.Equal(1, hiddenType.Topology!.Current.IncomingSymbolCount);

        var includedType = Capsule(typeEdges, typeDeclarations, type, 2, true);
        Assert.Equal(new[] { callerGenerated, callerVisible }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            RowIdsOf(includedType.DirectCallers));

        var mixedDeclarations = Decls(type, memberVisible, memberGenerated, callerVisible, callerGenerated);
        var mixedType = Capsule(typeEdges, mixedDeclarations, type, 2, false);
        Assert.Equal(new[] { callerGenerated, callerVisible }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            RowIdsOf(mixedType.DirectCallers));

        var property = Id("P:Ns.Holder.Value");
        var getter = Id("M:Ns.Holder.Value.get");
        var setter = Id("M:Ns.Holder.Value.set");
        var reader = Id("M:Ns.Caller.Read");
        var writer = Id("M:Ns.Caller.Write");
        var bodyGet = Id("M:Ns.Body.GetRun");
        var bodySet = Id("M:Ns.Body.SetRun");
        var accessorDeclarations = Decls(property, getter, setter, reader, writer, bodyGet, bodySet);
        accessorDeclarations.Add(getter, getter, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"get","associated_symbol":"P:Ns.Holder.Value"}""");
        accessorDeclarations.Add(setter, setter, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"set","associated_symbol":"P:Ns.Holder.Value"}""");
        accessorDeclarations.SetAccessors(property, [(getter, "get"), (setter, "set")]);
        accessorDeclarations.GeneratedOnly.Add(getter);
        var accessorEdges = new FakeCapsuleEdgeStore([
            E(reader, property, nameof(EdgeKind.Reads)),
            E(writer, property, nameof(EdgeKind.Writes)),
            E(getter, bodyGet, nameof(EdgeKind.Calls)),
            E(setter, bodySet, nameof(EdgeKind.Calls))
        ]);

        var hiddenRead = Capsule(accessorEdges, accessorDeclarations, reader, 3, false);
        Assert.Equal(1, hiddenRead.Topology!.Current.OutgoingSymbolCount);
        Assert.DoesNotContain(hiddenRead.OutgoingPaths.SelectMany(path => path.Hops),
            hop => hop.SourceSymbolId == getter || hop.TargetSymbolId == bodyGet);

        var includedRead = Capsule(accessorEdges, accessorDeclarations, reader, 3, true);
        Assert.Equal(2, includedRead.Topology!.Current.OutgoingSymbolCount);

        var hiddenWrite = Capsule(accessorEdges, accessorDeclarations, writer, 3, false);
        Assert.Equal(2, hiddenWrite.Topology!.Current.OutgoingSymbolCount);

        var hiddenProperty = Capsule(accessorEdges, accessorDeclarations, property, 2, false);
        Assert.Equal(1, hiddenProperty.Topology!.Current.OutgoingSymbolCount);
        Assert.Contains(hiddenProperty.OutgoingPaths.SelectMany(path => path.Hops),
            hop => hop.TargetSymbolId == bodySet);

        var includedProperty = Capsule(accessorEdges, accessorDeclarations, property, 2, true);
        Assert.Equal(2, includedProperty.Topology!.Current.OutgoingSymbolCount);

        var hiddenBody = Capsule(accessorEdges, accessorDeclarations, bodyGet, 3, false);
        Assert.Equal(0, hiddenBody.Topology!.Current.IncomingSymbolCount);

        var includedBody = Capsule(accessorEdges, accessorDeclarations, bodyGet, 3, true);
        Assert.Equal(2, includedBody.Topology!.Current.IncomingSymbolCount);
        Assert.Contains(includedBody.IncomingPaths.SelectMany(path => path.Hops),
            hop => hop.SourceSymbolId == reader && hop.TargetSymbolId == property && hop.EdgeKind == nameof(EdgeKind.Reads));

        var impl = Id("M:Ns.Pinger.PingIt");
        var contract = Id("M:Ns.IPinger.PingIt");
        var implType = Id("T:Ns.Pinger");
        var ifaceType = Id("T:Ns.IPinger");
        var handwrittenCaller = Id("M:Ns.HandCaller.Run");
        var generatedCaller = Id("M:Ns.GeneratedCaller.Run");
        var constraints = JsonSerializer.Serialize(new[] { new[] { ifaceType } });
        var markerDeclarations = Decls(impl, contract, implType, ifaceType, handwrittenCaller, generatedCaller);
        markerDeclarations.GeneratedOnly.Add(generatedCaller);
        var markerEdges = new FakeCapsuleEdgeStore([
            E(implType, impl, nameof(EdgeKind.Declares)),
            E(implType, ifaceType, nameof(EdgeKind.Implements)),
            E(contract, impl, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(handwrittenCaller, contract, nameof(EdgeKind.Calls), receiver: constraints),
            E(handwrittenCaller, contract, nameof(EdgeKind.StaticallyCalls)),
            E(generatedCaller, contract, nameof(EdgeKind.Calls), receiver: constraints),
            E(generatedCaller, contract, nameof(EdgeKind.StaticallyCalls))
        ]);

        var hiddenMarker = TierContext(markerEdges, markerDeclarations, impl, 3, false);
        Assert.Equal([handwrittenCaller], UpstreamIdsAtDepth(hiddenMarker, 2, 3));
        Assert.Equal(1, hiddenMarker.Upstream.Coverage[contract]);

        var includedMarker = TierContext(markerEdges, markerDeclarations, impl, 3, true);
        Assert.Equal(new[] { generatedCaller, handwrittenCaller }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            UpstreamIdsAtDepth(includedMarker, 2, 3));

        var markerSiteDeclarations = Decls(impl, contract, implType, ifaceType, handwrittenCaller);
        var markerSiteEdges = new FakeCapsuleEdgeStore([
            E(implType, impl, nameof(EdgeKind.Declares)),
            E(implType, ifaceType, nameof(EdgeKind.Implements)),
            E(contract, impl, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(handwrittenCaller, contract, nameof(EdgeKind.Calls), receiver: constraints),
            E(handwrittenCaller, contract, nameof(EdgeKind.StaticallyCalls),
                document: "gen/Generated.cs", startLine: 3, crossGenerated: true)
        ]);
        var hiddenMarkerSite = TierContext(markerSiteEdges, markerSiteDeclarations, impl, 3, false);
        Assert.Empty(UpstreamIdsAtDepth(hiddenMarkerSite, 2, 3));
        Assert.Equal(1, hiddenMarkerSite.Upstream.Coverage[contract]);

        var includedMarkerSite = TierContext(markerSiteEdges, markerSiteDeclarations, impl, 3, true);
        Assert.Equal([handwrittenCaller], UpstreamIdsAtDepth(includedMarkerSite, 2, 3));

        var subtype = Id("T:Ns.SubPinger");
        var witnessDeclarations = Decls(impl, contract, implType, ifaceType, handwrittenCaller, subtype);
        witnessDeclarations.GeneratedOnly.Add(subtype);
        var witnessConstraints = JsonSerializer.Serialize(new[] { new[] { subtype } });
        var witnessEdges = new FakeCapsuleEdgeStore([
            E(implType, impl, nameof(EdgeKind.Declares)),
            E(implType, ifaceType, nameof(EdgeKind.Implements)),
            E(contract, impl, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(subtype, implType, nameof(EdgeKind.Inherits)),
            E(handwrittenCaller, contract, nameof(EdgeKind.Calls), receiver: witnessConstraints),
            E(handwrittenCaller, contract, nameof(EdgeKind.StaticallyCalls))
        ]);
        Assert.Empty(UpstreamIdsAtDepth(TierContext(witnessEdges, witnessDeclarations, impl, 3, false), 2, 3));
        Assert.Equal([handwrittenCaller],
            UpstreamIdsAtDepth(TierContext(witnessEdges, witnessDeclarations, impl, 3, true), 2, 3));

        var anchor = Id("M:Ns.Anchor.Run");
        var producer = Id("M:Ns.HandProducer.Run");
        var testGenerated = Id("M:Ns.Tests.GeneratedCase");
        var testVisible = Id("M:Ns.Tests.VisibleCase");
        var testDeclarations = Decls(anchor, producer, testGenerated, testVisible);
        testDeclarations.GeneratedOnly.Add(testGenerated);
        var testEdges = new FakeCapsuleEdgeStore([
            E(producer, anchor, nameof(EdgeKind.Calls)),
            E(producer, testGenerated, nameof(EdgeKind.TestedBy)),
            E(producer, testVisible, nameof(EdgeKind.TestedBy))
        ]);
        Assert.Equal([testVisible], IdsOf(BuildTests(TierContext(testEdges, testDeclarations, anchor, 2, false))));
        Assert.Equal(new[] { testGenerated, testVisible }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            IdsOf(BuildTests(TierContext(testEdges, testDeclarations, anchor, 2, true))));

        var suggestionEdges = new FakeCapsuleEdgeStore([
            E(anchor, testGenerated, nameof(EdgeKind.TestedBy)),
            E(anchor, testVisible, nameof(EdgeKind.TestedBy))
        ]);
        var suggestionHidden = Capsule(suggestionEdges, testDeclarations, anchor, 1, false);
        Assert.Equal([testVisible], suggestionHidden.SuggestedVerification.Select(suggestion => suggestion.TestId).ToArray());
        var suggestionIncluded = Capsule(suggestionEdges, testDeclarations, anchor, 1, true);
        Assert.Equal([Id("T:Ns.Tests")],
            suggestionIncluded.SuggestedVerification.Select(suggestion => suggestion.TestId).ToArray());

        var action = Id("M:Ns.Web.Go");
        var route = "route://GET /ping";
        var routeDeclarations = Decls(action);
        var routeEdges = new FakeCapsuleEdgeStore([
            E(route, action, nameof(EdgeKind.RoutesTo), Provenance.FrameworkDerived)
        ]);
        Assert.Equal([route], UpstreamIdsAtDepth(TierContext(routeEdges, routeDeclarations, action, 2, false), 1, 1));

        var unlocatedVisible = Id("M:Ns.Caller.UnlocatedVisible");
        var unlocatedGenerated = Id("M:Ns.Caller.UnlocatedGenerated");
        var unlocatedDeclarations = Decls(anchor, unlocatedVisible, unlocatedGenerated);
        var unlocatedEdges = new FakeCapsuleEdgeStore([
            E(unlocatedVisible, anchor, nameof(EdgeKind.Calls)),
            E(unlocatedGenerated, anchor, nameof(EdgeKind.Calls), crossGenerated: true)
        ]);
        Assert.Equal([unlocatedVisible], UpstreamIdsAtDepth(TierContext(unlocatedEdges, unlocatedDeclarations, anchor, 2, false), 1, 1));
        Assert.Equal(new[] { unlocatedGenerated, unlocatedVisible }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            UpstreamIdsAtDepth(TierContext(unlocatedEdges, unlocatedDeclarations, anchor, 2, true), 1, 1));

        var filteredFrontier = new ImpactReachability(frontierEdges, "snap", frontierDeclarations, false)
            .Trace(a, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.False(filteredFrontier.Symbols.Single(symbol => symbol.SymbolId == b).IsFrontier);
        var inclusiveFrontier = new ImpactReachability(frontierEdges, "snap", frontierDeclarations, true)
            .Trace(a, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.True(inclusiveFrontier.Symbols.Single(symbol => symbol.SymbolId == b).IsFrontier);

        var downAnchor = Id("M:Ns.DownAnchor.Run");
        var downB = Id("M:Ns.DownB.Run");
        var downG = Id("M:Ns.DownGenerated.Run");
        var downDeclarations = Decls(downAnchor, downB, downG);
        downDeclarations.GeneratedOnly.Add(downG);
        var downEdges = new FakeCapsuleEdgeStore([
            E(downAnchor, downB, nameof(EdgeKind.Calls)),
            E(downB, downG, nameof(EdgeKind.Calls))
        ]);
        var filteredDown = new ImpactReachability(downEdges, "snap", downDeclarations, false)
            .Trace(downAnchor, ImpactDirection.Downstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.False(filteredDown.Symbols.Single(symbol => symbol.SymbolId == downB).IsFrontier);
        var inclusiveDown = new ImpactReachability(downEdges, "snap", downDeclarations, true)
            .Trace(downAnchor, ImpactDirection.Downstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.True(inclusiveDown.Symbols.Single(symbol => symbol.SymbolId == downB).IsFrontier);

        var eqA = Id("M:Ns.Eq.Anchor");
        var eqB = Id("M:Ns.Eq.Visible");
        var eqG = Id("M:Ns.Eq.Generated");
        var eqH = Id("M:Ns.Eq.Hand");
        var eqD = Id("M:Ns.Eq.Direct");
        var eqDeclarations = Decls(eqA, eqB, eqG, eqH, eqD);
        eqDeclarations.GeneratedOnly.Add(eqG);
        var eqEdgesList = new List<EdgeRecord>
        {
            E(eqB, eqA, nameof(EdgeKind.Calls)),
            E(eqG, eqB, nameof(EdgeKind.Calls)),
            E(eqH, eqG, nameof(EdgeKind.Calls)),
            E(eqH, eqB, nameof(EdgeKind.Calls)),
            E(eqD, eqA, nameof(EdgeKind.Calls))
        };
        foreach (var reversed in new[] { false, true })
        {
            var eqStore = new FakeCapsuleEdgeStore(reversed ? eqEdgesList.AsEnumerable().Reverse().ToList() : eqEdgesList);
            foreach (var includeGenerated in new[] { false, true })
            {
                var expected = includeGenerated
                    ? new[] { (eqB, 1), (eqD, 1), (eqG, 2), (eqH, 2) }
                    : new[] { (eqB, 1), (eqD, 1), (eqH, 2) };
                var expectedOrdered = expected.OrderBy(pair => pair.Item1, StringComparer.Ordinal).ToArray();

                var impact = new ImpactReachability(eqStore, "snap", eqDeclarations, includeGenerated)
                    .Trace(eqA, ImpactDirection.Upstream, 3, ContextUpstreamProjection.TierKinds);
                Assert.Equal(expectedOrdered,
                    impact.Symbols.Select(symbol => (symbol.SymbolId, symbol.Depth))
                        .OrderBy(pair => pair.SymbolId, StringComparer.Ordinal).ToArray());

                var eqContext = TierContext(eqStore, eqDeclarations, eqA, 3, includeGenerated);
                var eqSeeds = ResolveSeedSet(eqContext);
                var tierPairs = eqContext.Upstream.Coverage
                    .Where(pair => !eqSeeds.Contains(pair.Key))
                    .Select(pair => (pair.Key, pair.Value))
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
                Assert.Equal(expectedOrdered, tierPairs.Select(pair => (pair.Key, pair.Value)).ToArray());
            }
        }

        var h = Id("M:Ns.Hand.Run");
        var isolationEdges = new FakeCapsuleEdgeStore([
            E(g, a, nameof(EdgeKind.Calls)),
            E(h, g, nameof(EdgeKind.Calls)),
            E(b, a, nameof(EdgeKind.Calls))
        ]);
        var isolationDeclarations = Decls(a, g, h, b);
        isolationDeclarations.GeneratedOnly.Add(g);
        Assert.Equal([b], UpstreamIdsAtDepth(TierContext(isolationEdges, isolationDeclarations, a, 3, false), 1, 1));
        Assert.Equal(new[] { b, g }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            UpstreamIdsAtDepth(TierContext(isolationEdges, isolationDeclarations, a, 3, true), 1, 1));
        Assert.Equal([b], UpstreamIdsAtDepth(TierContext(isolationEdges, isolationDeclarations, a, 3, false), 1, 1));

        var otherDeclarations = Decls(a, g, h, b);
        Assert.Equal(new[] { b, g }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            UpstreamIdsAtDepth(TierContext(isolationEdges, otherDeclarations, "snap", a, 3, false), 1, 1));
    }

    [Fact]
    public void VisibleSitesDecideWinnerAndCount()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"lurp-generated-sites-{Guid.NewGuid():N}.db");
        var anchor = Id("M:Ns.Anchor.Run");
        var t1 = Id("M:Ns.T1.Run");
        var t2 = Id("M:Ns.T2.Run");
        var t3 = Id("M:Ns.T3.Run");
        var t4 = Id("M:Ns.T4.Run");
        var t6 = Id("M:Ns.T6.Run");
        var t7 = Id("M:Ns.T7.Run");
        var t8 = Id("M:Ns.T8.Run");
        try
        {
            using var store = CreateMixedStore(dbPath, anchor);
            store.SaveEdges("snap",
            [
                SiteEdge(anchor, t1, Provenance.CompilerProved, "src/AGenerated.cs", 0, true),
                SiteEdge(anchor, t1, Provenance.CompilerProved, "src/ZVisible.cs", 4, false),
                SiteEdge(anchor, t1, Provenance.Possible, "src/MVisible.cs", 7, false),
                SiteEdge(anchor, t2, Provenance.CompilerProved, "src/A.cs", 0, true),
                SiteEdge(anchor, t2, Provenance.Possible, "src/B.cs", 2, false),
                SiteEdge(anchor, t3, Provenance.CompilerProved, "src/AVis.cs", 1, false),
                SiteEdge(anchor, t3, Provenance.CompilerProved, "src/ZGen.cs", 0, true),
                SiteEdge(anchor, t4, Provenance.CompilerProved, "src/GenOnly.cs", 0, true),
                .. Enumerable.Range(0, 25).Select(index =>
                    SiteEdge(anchor, t6, Provenance.CompilerProved, $"src/V{index:D2}.cs", index, false)),
                SiteEdge(anchor, t6, Provenance.CompilerProved, "src/0Gen.cs", 0, true),
                SiteEdge(anchor, t7, Provenance.CompilerProved, null, null, false),
                SiteEdge(anchor, t8, Provenance.CompilerProved, null, null, true)
            ]);

            var hidden = Capsule(store, store, anchor, 1, false);
            Assert.Equal(5, hidden.Topology!.Current.OutgoingSymbolCount);

            var hop1 = HopTo(hidden, t1);
            Assert.Equal("src/ZVisible.cs", hop1.SourceDocument);
            Assert.Equal(5, hop1.SourceLine);
            Assert.Equal(Provenance.CompilerProved, hop1.Provenance);
            Assert.Equal(1, hop1.SiteCount);
            Assert.Equal(["src/ZVisible.cs"], hop1.Sites.Select(site => site.Document).ToArray());

            var hop2 = HopTo(hidden, t2);
            Assert.Equal("src/B.cs", hop2.SourceDocument);
            Assert.Equal(3, hop2.SourceLine);
            Assert.Equal(Provenance.Possible, hop2.Provenance);
            Assert.Equal(1, hop2.SiteCount);

            var hop3 = HopTo(hidden, t3);
            Assert.Equal("src/AVis.cs", hop3.SourceDocument);
            Assert.Equal(1, hop3.SiteCount);
            Assert.Equal(["src/AVis.cs"], hop3.Sites.Select(site => site.Document).ToArray());

            var hop6 = HopTo(hidden, t6);
            Assert.Equal("src/V00.cs", hop6.SourceDocument);
            Assert.Equal(25, hop6.SiteCount);
            Assert.Equal(20, hop6.Sites.Count);
            Assert.All(hop6.Sites, site => Assert.StartsWith("src/V", site.Document, StringComparison.Ordinal));

            var hop7 = HopTo(hidden, t7);
            Assert.Null(hop7.SourceDocument);
            Assert.Equal(0, hop7.SiteCount);

            var included = Capsule(store, store, anchor, 1, true);
            Assert.Equal(7, included.Topology!.Current.OutgoingSymbolCount);

            var included1 = HopTo(included, t1);
            Assert.Equal("src/AGenerated.cs", included1.SourceDocument);
            Assert.Equal(2, included1.SiteCount);
            Assert.Contains(included1.Sites, site => site.Document == "src/ZVisible.cs");
            Assert.DoesNotContain(included1.Sites, site => site.Document == "src/MVisible.cs");

            var included2 = HopTo(included, t2);
            Assert.Equal(Provenance.CompilerProved, included2.Provenance);
            Assert.Equal("src/A.cs", included2.SourceDocument);

            var included3 = HopTo(included, t3);
            Assert.Equal(2, included3.SiteCount);

            var included6 = HopTo(included, t6);
            Assert.Equal(26, included6.SiteCount);
            Assert.Equal("src/0Gen.cs", included6.Sites[0].Document);

            var filtered = new ImpactReachability(store, "snap", store, false);
            var compilerOnly = filtered.Trace(anchor, ImpactDirection.Downstream, 1, null, [Provenance.CompilerProved]);
            Assert.DoesNotContain(compilerOnly.Symbols, symbol => symbol.SymbolId == t2);
            Assert.Contains(compilerOnly.Symbols, symbol => symbol.SymbolId == t1);
            Assert.DoesNotContain(compilerOnly.Symbols, symbol => symbol.SymbolId == t4);

            var possibleOnly = filtered.Trace(anchor, ImpactDirection.Downstream, 1, null, [Provenance.Possible]);
            var possibleHop = possibleOnly.WitnessPath(t2).Single();
            Assert.Equal(Provenance.Possible, possibleHop.Provenance);
            Assert.Equal("src/B.cs", possibleHop.SourceDocument);

            var visibleRows = store.GetEdgesAtSites("snap",
                [SiteEdge(anchor, t2, Provenance.CompilerProved, "src/A.cs", 0, true)], includeGenerated: false);
            var t2Rows = Assert.Single(visibleRows).Value;
            Assert.All(t2Rows, row => Assert.Equal(Provenance.Possible, row.Provenance));
            Assert.All(t2Rows, row => Assert.Equal("src/B.cs", row.SourceDocumentPath));
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    private static ImpactHop HopTo(ContextCapsule capsule, string target) =>
        capsule.OutgoingPaths.SelectMany(path => path.Hops).Single(hop => hop.TargetSymbolId == target);

    private static EdgeRecord SiteEdge(string source, string target, string provenance, string? document, int? line, bool crossGenerated) => new()
    {
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = nameof(EdgeKind.Calls),
        Provenance = provenance,
        ExtractorVersion = "1.0.0",
        IsCrossGenerated = crossGenerated,
        SourceDocumentPath = document,
        SourceStartLine = line,
        SourceStartColumn = line.HasValue ? 0 : null,
        SourceEndLine = line,
        SourceEndColumn = line.HasValue ? 5 : null
    };

    private static SqliteIndexStore CreateMixedStore(string dbPath, string anchor)
    {
        var store = new SqliteIndexStore(dbPath);
        store.Open();
        store.RunMigrations();
        store.SaveWorkspace("workspace", "gitroot", "App.sln");
        var text = "0123456789012345678901234567890123456789"u8.ToArray();
        store.SaveSnapshot(new SnapshotRow
        {
            SnapshotId = "snap",
            WorkspaceId = "workspace",
            GitRoot = "gitroot",
            SolutionPath = "App.sln",
            CreatedAtUtc = DateTime.UtcNow,
            Documents =
            [
                new(text)
                {
                    DocumentId = "s", FilePath = "S.cs", ContentHash = "hs", Encoding = "utf-8",
                    LineStarts = "[0]", IsGenerated = false, Origin = DocumentOrigins.Source
                }
            ]
        });
        store.SaveDeclarations("snap",
        [
            new SymbolDeclaration
            {
                SymbolId = new SymbolId("M:Ns.Anchor.Run", "Asm", "Ns.Anchor.Run"),
                Kind = IndexedSymbolKind.Method,
                DocumentVersionId = "s:hs",
                FullSpan = new DeclarationSpan(0, 5),
                SignatureSpan = new DeclarationSpan(null, null),
                BodySpan = new DeclarationSpan(null, null),
                NameSpan = new DeclarationSpan(null, null),
                IsPartial = false,
                IsGenerated = false,
                MetadataJson = "{}"
            }
        ]);
        Assert.Equal(anchor, Id("M:Ns.Anchor.Run"));
        return store;
    }

    [Fact]
    public void VisibilityPrecedesAdmission()
    {
        var a = Id("M:Ns.Anchor.Run");
        var g = Id("M:Ns.Generated.Run");
        var h = Id("M:Ns.Hand.Run");
        var b = Id("M:Ns.Visible.Run");
        var declarations = Decls(a, g, h, b);
        declarations.GeneratedOnly.Add(g);
        var edges = new FakeCapsuleEdgeStore([
            E(g, a, nameof(EdgeKind.Calls)),
            E(h, g, nameof(EdgeKind.Calls)),
            E(b, a, nameof(EdgeKind.Calls)),
            E(h, b, nameof(EdgeKind.Calls))
        ]);

        var (probeEdges, probe) = Probe(edges);
        var context = TierContext(probeEdges, declarations, a, 3, false);
        Assert.Equal([h], UpstreamIdsAtDepth(context, 2, 3));
        Assert.DoesNotContain(g, probe.IncomingSequence);
        Assert.Equal(a, probe.IncomingSequence[0]);

        var winnerEdges = new FakeCapsuleEdgeStore([
            E(b, a, nameof(EdgeKind.Calls), document: "src/Visible.cs", startLine: 1),
            E(h, a, nameof(EdgeKind.Calls), document: "gen/Generated.cs", startLine: 2, crossGenerated: true)
        ]);
        var (winnerProbeEdges, winnerProbe) = Probe(winnerEdges);
        var winnerDeclarations = Decls(a, b, h);
        var winnerContext = TierContext(winnerProbeEdges, winnerDeclarations, a, 2, false);
        Assert.Equal([b], UpstreamIdsAtDepth(winnerContext, 1, 1));
        Assert.Contains(winnerProbe.Log, entry => entry.Operation == "GetEdgesAtSites");

        var (visibleProbeEdges, visibleProbe) = Probe(new FakeCapsuleEdgeStore([
            E(b, a, nameof(EdgeKind.Calls), document: "src/Visible.cs", startLine: 1)
        ]));
        var visibleContext = TierContext(visibleProbeEdges, Decls(a, b), a, 2, false);
        Assert.Equal([b], UpstreamIdsAtDepth(visibleContext, 1, 1));
        Assert.DoesNotContain(visibleProbe.Log, entry => entry.Operation == "GetEdgesAtSites");

        var (includedProbeEdges, includedProbe) = Probe(winnerEdges);
        var countingDeclarations = new CountingDeclarationStore(Decls(a, b, h));
        var includedContext = TierContext(includedProbeEdges, countingDeclarations, a, 2, true);
        Assert.Equal(new[] { b, h }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            UpstreamIdsAtDepth(includedContext, 1, 1));
        Assert.DoesNotContain(includedProbe.Log, entry => entry.Operation == "GetEdgesAtSites");
        Assert.Equal(0, countingDeclarations.GeneratedOnlyCalls);

        var rawEdges = new List<EdgeRecord>
        {
            E(h, a, nameof(EdgeKind.Calls), document: "gen/Generated.cs", startLine: 2, crossGenerated: true),
            E(b, a, nameof(EdgeKind.Calls), document: "src/Visible.cs", startLine: 1)
        };
        var before = rawEdges.Select(edge => (edge.SourceDocumentPath, edge.Provenance, edge.IsCrossGenerated, edge.Sites)).ToArray();
        var rawStore = new FakeCapsuleEdgeStore(rawEdges);
        _ = UpstreamIdsAtDepth(TierContext(rawStore, Decls(a, b, h), a, 2, false), 1, 1);
        var after = rawEdges.Select(edge => (edge.SourceDocumentPath, edge.Provenance, edge.IsCrossGenerated, edge.Sites)).ToArray();
        Assert.Equal(before, after);

        Assert.Throws<InvalidOperationException>(
            () => new ImpactReachability(edges, "snap", null, false));

        var downAnchor = Id("M:Ns.DownAnchor.Run");
        var downGenerated = Id("M:Ns.DownGenerated.Run");
        var downHand = Id("M:Ns.DownHand.Run");
        var downVisible = Id("M:Ns.DownVisible.Run");
        var downDeclarations = Decls(downAnchor, downGenerated, downHand, downVisible);
        downDeclarations.GeneratedOnly.Add(downGenerated);
        var downEdges = new FakeCapsuleEdgeStore([
            E(downAnchor, downGenerated, nameof(EdgeKind.Calls)),
            E(downGenerated, downHand, nameof(EdgeKind.Calls)),
            E(downAnchor, downVisible, nameof(EdgeKind.Calls))
        ]);
        var (downProbeEdges, downProbe) = Probe(downEdges);
        var filteredDown = new ImpactReachability(downProbeEdges, "snap", downDeclarations, false)
            .Trace(downAnchor, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal([downVisible], filteredDown.Symbols.Select(symbol => symbol.SymbolId).ToArray());
        Assert.DoesNotContain(downGenerated,
            downProbe.Log.Where(entry => entry.Operation == nameof(IEdgeStore.ReadOutgoingPage)).SelectMany(entry => entry.SymbolId.Split('\u001f', StringSplitOptions.RemoveEmptyEntries)));

        var (includedDownEdges, includedDownProbe) = Probe(downEdges);
        var includedDown = new ImpactReachability(includedDownEdges, "snap", downDeclarations, true)
            .Trace(downAnchor, ImpactDirection.Downstream, 3, ImpactReachability.DefaultTraversalKinds);
        Assert.Equal(3, includedDown.Symbols.Count);
        Assert.Contains(downGenerated,
            includedDownProbe.Log.Where(entry => entry.Operation == nameof(IEdgeStore.ReadOutgoingPage)).SelectMany(entry => entry.SymbolId.Split('\u001f', StringSplitOptions.RemoveEmptyEntries)));
    }

    [Fact]
    public void GeneratedLookupOncePerLevel()
    {
        var a = Id("M:Ns.A.Run");
        var p1 = Id("M:Ns.P1.Run");
        var p2 = Id("M:Ns.P2.Run");
        var p3 = Id("M:Ns.P3.Run");
        var q1 = Id("M:Ns.Q1.Run");
        var q2 = Id("M:Ns.Q2.Run");
        var q3 = Id("M:Ns.Q3.Run");
        var chainDeclarations = Decls(a, p1, p2, p3, q1, q2, q3);
        var chainEdges = new List<EdgeRecord>
        {
            E(p1, a, nameof(EdgeKind.Calls)),
            E(p2, a, nameof(EdgeKind.Calls)),
            E(p3, a, nameof(EdgeKind.Calls)),
            E(q1, p1, nameof(EdgeKind.Calls)),
            E(q2, p2, nameof(EdgeKind.Calls)),
            E(q3, p3, nameof(EdgeKind.Calls))
        };
        var chainExpected = new[]
        {
            (p1, 1), (p2, 1), (p3, 1), (q1, 2), (q2, 2), (q3, 2)
        }.OrderBy(pair => pair.Item1, StringComparer.Ordinal).ToArray();

        var property = Id("P:Ns.Holder.Value");
        var getter = Id("M:Ns.Holder.Value.get");
        var setter = Id("M:Ns.Holder.Value.set");
        var reader = Id("M:Ns.Caller.Read");
        var writer = Id("M:Ns.Caller.Write");
        var getterCaller = Id("M:Ns.Caller.Get");
        var propertyDeclarations = Decls(property, getter, setter, reader, writer, getterCaller);
        propertyDeclarations.Add(getter, getter, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"get","associated_symbol":"P:Ns.Holder.Value"}""");
        propertyDeclarations.Add(setter, setter, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"set","associated_symbol":"P:Ns.Holder.Value"}""");
        propertyDeclarations.SetAccessors(property, [(getter, "get"), (setter, "set")]);
        var propertyEdges = new List<EdgeRecord>
        {
            E(reader, property, nameof(EdgeKind.Reads)),
            E(writer, property, nameof(EdgeKind.Writes)),
            E(getterCaller, getter, nameof(EdgeKind.Calls))
        };
        var propertyExpected = new[]
        {
            (reader, 1), (writer, 1), (getterCaller, 1)
        }.OrderBy(pair => pair.Item1, StringComparer.Ordinal).ToArray();

        foreach (var includeGenerated in new[] { false, true })
        {
            foreach (var reversed in new[] { false, true })
            {
                var orderedChain = reversed ? chainEdges.AsEnumerable().Reverse().ToList() : chainEdges;
                var chainCounting = new CountingDeclarationStore(chainDeclarations);
                var chain = new ImpactReachability(new FakeCapsuleEdgeStore(orderedChain), "snap", chainCounting, includeGenerated)
                    .Trace(a, ImpactDirection.Upstream, 2, ImpactReachability.DefaultTraversalKinds);
                var chainActual = chain.Symbols.Select(symbol => (symbol.SymbolId, symbol.Depth))
                    .OrderBy(pair => pair.SymbolId, StringComparer.Ordinal).ToArray();
                Assert.Equal(chainExpected, chainActual);
                Assert.Equal(includeGenerated ? 0 : 2, chainCounting.GeneratedOnlyCalls);

                var orderedProperty = reversed ? propertyEdges.AsEnumerable().Reverse().ToList() : propertyEdges;
                var propertyCounting = new CountingDeclarationStore(propertyDeclarations);
                var propertyTrace = new ImpactReachability(new FakeCapsuleEdgeStore(orderedProperty), "snap", propertyCounting, includeGenerated)
                    .Trace(property, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
                var propertyActual = propertyTrace.Symbols.Select(symbol => (symbol.SymbolId, symbol.Depth))
                    .OrderBy(pair => pair.SymbolId, StringComparer.Ordinal).ToArray();
                Assert.Equal(propertyExpected, propertyActual);
                Assert.Equal(includeGenerated ? 0 : 2, propertyCounting.GeneratedOnlyCalls);
            }
        }
    }

    [Fact]
    public void MetadataReadOncePerSymbol()
    {
        var (a, p1, p2, p3, q1, q2, q3, _, _, _, declarations, edges) = SharedChain();
        var expectedSymbols = new[]
        {
            (p1, 1), (p2, 1), (p3, 1), (q1, 2), (q2, 2), (q3, 2)
        }.OrderBy(pair => pair.Item1, StringComparer.Ordinal).ToArray();
        var expectedReadIds = new[] { a, p1, p2, p3, q1, q2, q3 }
            .OrderBy(id => id, StringComparer.Ordinal).ToArray();

        foreach (var includeGenerated in new[] { false, true })
        {
            foreach (var reversed in new[] { false, true })
            {
                var ordered = reversed ? edges.AsEnumerable().Reverse().ToList() : edges;
                var counting = new CountingDeclarationStore(declarations);
                var trace = new ImpactReachability(new FakeCapsuleEdgeStore(ordered), "snap", counting, includeGenerated)
                    .Trace(a, ImpactDirection.Upstream, 2, ImpactReachability.DefaultTraversalKinds);
                var actualSymbols = trace.Symbols.Select(symbol => (symbol.SymbolId, symbol.Depth))
                    .OrderBy(pair => pair.SymbolId, StringComparer.Ordinal).ToArray();
                Assert.Equal(expectedSymbols, actualSymbols);
                Assert.Equal(expectedReadIds,
                    counting.SymbolInfoReads.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray());
                Assert.All(expectedReadIds, id => Assert.Equal(1, counting.SymbolInfoReads[id]));
                Assert.Equal(expectedReadIds.Length, counting.SymbolInfoReads.Values.Sum());
            }
        }
    }

    [Fact]
    public void AccessorPreparationFollowsAccess()
    {
        var property = Id("P:Ns.Holder.Value");
        var getter = Id("M:Ns.Holder.Value.get");
        var setter = Id("M:Ns.Holder.Value.set");
        var x = Id("M:Ns.X.Run");
        var declarations = Decls(property, getter, setter, x);
        declarations.Add(getter, getter, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"get","associated_symbol":"P:Ns.Holder.Value"}""");
        declarations.Add(setter, setter, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"set","associated_symbol":"P:Ns.Holder.Value"}""");
        declarations.SetAccessors(property, [(getter, "get"), (setter, "set")]);
        var cases = new[]
        {
            ("Read", new[] { nameof(EdgeKind.Reads) }, new[] { x, property, getter }),
            ("Write", new[] { nameof(EdgeKind.Writes) }, new[] { x, property, setter }),
            ("Both", new[] { nameof(EdgeKind.Reads), nameof(EdgeKind.Writes) }, new[] { x, property, getter, setter })
        };

        foreach (var includeGenerated in new[] { false, true })
        {
            foreach (var testCase in cases)
            {
                var edges = testCase.Item2.Select(kind => E(x, property, kind)).ToList();
                foreach (var reversed in new[] { false, true })
                {
                    var ordered = reversed ? edges.AsEnumerable().Reverse().ToList() : edges;
                    var (probedEdges, probe) = Probe(new FakeCapsuleEdgeStore(ordered));
                    _ = new ImpactReachability(probedEdges, "snap", declarations, includeGenerated)
                        .Trace(x, ImpactDirection.Downstream, 2, ImpactReachability.DefaultTraversalKinds);
                    var actual = probe.Log
                        .Where(entry => entry.Operation == nameof(IEdgeStore.ReadOutgoingPage))
                        .SelectMany(entry => entry.SymbolId.Split('\u001f', StringSplitOptions.RemoveEmptyEntries))
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(id => id, StringComparer.Ordinal)
                        .ToArray();
                    var expected = testCase.Item3.OrderBy(id => id, StringComparer.Ordinal).ToArray();
                    Assert.Equal(expected, actual);
                }
            }
        }
    }

    [Fact]
    public void FrontierLookupOncePerTrace()
    {
        var (a, p1, p2, p3, q1, q2, q3, _, _, _, declarations, edges) = SharedChain();
        var expectedSymbols = new[]
        {
            (p1, 1, false), (p2, 1, false), (p3, 1, false),
            (q1, 2, true), (q2, 2, true), (q3, 2, true)
        }.OrderBy(item => item.Item1, StringComparer.Ordinal).ToArray();

        foreach (var includeGenerated in new[] { false, true })
        {
            foreach (var reversed in new[] { false, true })
            {
                var ordered = reversed ? edges.AsEnumerable().Reverse().ToList() : edges;
                var counting = new CountingDeclarationStore(declarations);
                var trace = new ImpactReachability(new FakeCapsuleEdgeStore(ordered), "snap", counting, includeGenerated)
                    .Trace(a, ImpactDirection.Upstream, 2, ImpactReachability.DefaultTraversalKinds);
                var actualSymbols = trace.Symbols.Select(symbol => (symbol.SymbolId, symbol.Depth, symbol.IsFrontier))
                    .OrderBy(item => item.Item1, StringComparer.Ordinal).ToArray();
                Assert.Equal(expectedSymbols, actualSymbols);
                Assert.Equal(includeGenerated ? 0 : 3, counting.GeneratedOnlyCalls);
            }
        }
    }

    [Fact]
    public void DownstreamDispatchReadsDeclaringTypesOncePerLevel()
    {
        var caller = Id("M:Ns.Caller.Go");
        var workMethod = Id("M:Ns.IWork.Run");
        var workType = Id("T:Ns.IWork");
        var impl1Type = Id("T:Ns.Impl1");
        var impl2Type = Id("T:Ns.Impl2");
        var impl3Type = Id("T:Ns.Impl3");
        var impl1 = Id("M:Ns.Impl1.Run");
        var impl2 = Id("M:Ns.Impl2.Run");
        var impl3 = Id("M:Ns.Impl3.Run");
        var constraints = JsonSerializer.Serialize(new[] { new[] { workType } });
        var declarations = Decls(caller, workMethod, workType, impl1Type, impl2Type, impl3Type, impl1, impl2, impl3);
        var edges = new FakeCapsuleEdgeStore([
            E(caller, workMethod, nameof(EdgeKind.Calls), receiver: constraints),
            E(caller, workMethod, nameof(EdgeKind.StaticallyCalls)),
            E(workMethod, impl1, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(workMethod, impl2, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(workMethod, impl3, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(impl1Type, impl1, nameof(EdgeKind.Declares)),
            E(impl2Type, impl2, nameof(EdgeKind.Declares)),
            E(impl3Type, impl3, nameof(EdgeKind.Declares)),
            E(impl1Type, workType, nameof(EdgeKind.Implements)),
            E(impl2Type, workType, nameof(EdgeKind.Implements)),
            E(impl3Type, workType, nameof(EdgeKind.Implements))
        ]);

        var batchStore = new BatchRecordingEdgeStore(edges);
        var trace = new ImpactReachability(batchStore, "snap", declarations, includeGenerated: false)
            .Trace(caller, ImpactDirection.Downstream, 2, ImpactReachability.DefaultTraversalKinds);
        Assert.Contains(trace.Symbols, s => s.SymbolId == impl1);
        Assert.Contains(trace.Symbols, s => s.SymbolId == impl2);
        Assert.Contains(trace.Symbols, s => s.SymbolId == impl3);

        var declaresBatchSizes = batchStore.IncomingCalls
            .Where(call => call.Kinds is { Count: 1 } && call.Kinds.Contains(nameof(EdgeKind.Declares)))
            .Select(call => call.OwnerCount)
            .ToArray();
        Assert.Equal([3], declaresBatchSizes);
    }

    [Fact]
    public void UpstreamFrontierReadsAccessEvidenceOncePerFrontier()
    {
        var impl = Id("M:Ns.Impl.Run");
        var contract1 = Id("M:Ns.IWork1.Run");
        var contract2 = Id("M:Ns.IWork2.Run");
        var implType = Id("T:Ns.Impl");
        var iface1 = Id("T:Ns.IWork1");
        var iface2 = Id("T:Ns.IWork2");
        var caller1 = Id("M:Ns.Caller1.Go");
        var caller2 = Id("M:Ns.Caller2.Go");
        var c1 = JsonSerializer.Serialize(new[] { new[] { iface1 } });
        var c2 = JsonSerializer.Serialize(new[] { new[] { iface2 } });
        var declarations = Decls(impl, contract1, contract2, implType, iface1, iface2, caller1, caller2);
        var edges = new FakeCapsuleEdgeStore([
            E(implType, impl, nameof(EdgeKind.Declares)),
            E(implType, iface1, nameof(EdgeKind.Implements)),
            E(implType, iface2, nameof(EdgeKind.Implements)),
            E(contract1, impl, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(contract2, impl, nameof(EdgeKind.MayDispatchTo), Provenance.Possible),
            E(caller1, contract1, nameof(EdgeKind.Calls), receiver: c1),
            E(caller1, contract1, nameof(EdgeKind.StaticallyCalls)),
            E(caller2, contract2, nameof(EdgeKind.Calls), receiver: c2),
            E(caller2, contract2, nameof(EdgeKind.StaticallyCalls))
        ]);

        var batchStore = new BatchRecordingEdgeStore(edges);
        var trace = new ImpactReachability(batchStore, "snap", declarations, includeGenerated: false)
            .Trace(impl, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.True(trace.Symbols.Single(s => s.SymbolId == contract1).IsFrontier);
        Assert.True(trace.Symbols.Single(s => s.SymbolId == contract2).IsFrontier);

        var evidenceReads = batchStore.OutgoingCalls
            .Where(call => call.Kinds != null && call.Kinds.Contains(nameof(EdgeKind.StaticallyCalls)))
            .ToArray();
        Assert.Single(evidenceReads);
        Assert.Equal(2, evidenceReads[0].OwnerCount);
    }

    private sealed class BatchRecordingEdgeStore(IEdgeStore inner) : IEdgeStore
    {
        public List<(int OwnerCount, HashSet<string>? Kinds)> IncomingCalls { get; } = [];
        public List<(int OwnerCount, HashSet<string>? Kinds)> OutgoingCalls { get; } = [];

        public IncomingEdgePage ReadIncomingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            IncomingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            var owners = ownerIds.Distinct(StringComparer.Ordinal).ToList();
            if (after == null)
                IncomingCalls.Add((owners.Count, kinds == null ? null : new HashSet<string>(kinds, StringComparer.Ordinal)));
            return inner.ReadIncomingPage(snapshotId, owners, kinds, after, cancellationToken);
        }

        public OutgoingEdgePage ReadOutgoingPage(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds,
            OutgoingEdgeContinuation? after = null, CancellationToken cancellationToken = default)
        {
            var owners = ownerIds.Distinct(StringComparer.Ordinal).ToList();
            if (after == null)
                OutgoingCalls.Add((owners.Count, kinds == null ? null : new HashSet<string>(kinds, StringComparer.Ordinal)));
            return inner.ReadOutgoingPage(snapshotId, owners, kinds, after, cancellationToken);
        }

        public List<EdgeRecord> GetEdges(string snapshotId, string? symbolId = null, CancellationToken cancellationToken = default) =>
            inner.GetEdges(snapshotId, symbolId, cancellationToken);

        public List<EdgeRecord> GetEdgesTouchingSymbols(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) =>
            inner.GetEdgesTouchingSymbols(snapshotId, symbolIds, cancellationToken);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeSite>> GetEdgeSites(
            string snapshotId, IEnumerable<(string SourceSymbolId, string TargetSymbolId, string Kind)> edges) =>
            inner.GetEdgeSites(snapshotId, edges);

        public Dictionary<(string SourceSymbolId, string TargetSymbolId, string Kind), List<EdgeRecord>> GetEdgesAtSites(
            string snapshotId, IEnumerable<EdgeRecord> edges, bool includeGenerated) =>
            inner.GetEdgesAtSites(snapshotId, edges, includeGenerated);

        public List<AnnotationRecord> GetAnnotations(string snapshotId, string? symbolId = null) =>
            inner.GetAnnotations(snapshotId, symbolId);

        public List<AnnotationRecord> GetAnnotations(string snapshotId, IReadOnlyList<string> symbolIds) =>
            inner.GetAnnotations(snapshotId, symbolIds);

        public long CountIncomingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountIncomingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public long CountOutgoingEdges(string snapshotId, IEnumerable<string> ownerIds, IReadOnlyCollection<string>? kinds, CancellationToken cancellationToken = default) =>
            inner.CountOutgoingEdges(snapshotId, ownerIds, kinds, cancellationToken);

        public ScopedEvidence ReadScopedEvidence(string snapshotId, string anchorSymbolId, IEnumerable<string> rootSymbolIds,
            bool includeGenerated, CancellationToken cancellationToken = default) =>
            inner.ReadScopedEvidence(snapshotId, anchorSymbolId, rootSymbolIds, includeGenerated, cancellationToken);
    }

    private static (IEdgeStore Edges, ContextCancellationTests.EdgeReadProbe Probe) Probe(IEdgeStore target)
    {
        var edges = DispatchProxy.Create<IEdgeStore, ContextCancellationTests.EdgeReadProbe>();
        var probe = (ContextCancellationTests.EdgeReadProbe)edges;
        probe.Target = target;
        return (edges, probe);
    }

    private sealed class CountingDeclarationStore(IDeclarationStore inner) : IDeclarationStore
    {
        public int GeneratedOnlyCalls { get; private set; }

        public Dictionary<string, int> SymbolInfoReads { get; } = new(StringComparer.Ordinal);

        public IReadOnlySet<string> GetGeneratedOnlySourceSymbolIds(string snapshotId, IEnumerable<string> symbolIds)
        {
            GeneratedOnlyCalls++;
            return inner.GetGeneratedOnlySourceSymbolIds(snapshotId, symbolIds);
        }

        public void SaveDeclarations(string snapshotId, IEnumerable<SymbolDeclaration> declarations) =>
            inner.SaveDeclarations(snapshotId, declarations);

        public IndexedSymbolInfo? GetSymbolInfo(string symbolId, string snapshotId)
        {
            SymbolInfoReads[symbolId] = SymbolInfoReads.GetValueOrDefault(symbolId) + 1;
            return inner.GetSymbolInfo(symbolId, snapshotId);
        }

        public Dictionary<string, IndexedSymbolInfo> GetSymbolInfos(string snapshotId, IEnumerable<string> symbolIds,
            CancellationToken cancellationToken = default)
        {
            var result = inner.GetSymbolInfos(snapshotId, symbolIds, cancellationToken);
            foreach (var id in result.Keys)
                SymbolInfoReads[id] = SymbolInfoReads.GetValueOrDefault(id) + 1;
            return result;
        }

        public Dictionary<string, List<(string SymbolId, string AccessorKind)>> GetAccessorsBySymbol(string snapshotId,
            IEnumerable<string> associatedSymbolIds, CancellationToken cancellationToken = default) =>
            inner.GetAccessorsBySymbol(snapshotId, associatedSymbolIds, cancellationToken);

        public string? GetSymbolSource(string symbolId, string snapshotId, ViewKind viewKind, bool includeGenerated = false) =>
            inner.GetSymbolSource(symbolId, snapshotId, viewKind, includeGenerated);

        public Dictionary<string, List<DeclarationPart>> GetDeclarationParts(string snapshotId, IEnumerable<string> symbolIds,
            bool includeGenerated, ViewKind view = ViewKind.Declaration, bool includeContent = false, CancellationToken cancellationToken = default) =>
            inner.GetDeclarationParts(snapshotId, symbolIds, includeGenerated, view, includeContent, cancellationToken);

        public Dictionary<string, DeclarationDocument> GetDeclarationDocuments(string snapshotId,
            IEnumerable<string> documentVersionIds, CancellationToken cancellationToken = default) =>
            inner.GetDeclarationDocuments(snapshotId, documentVersionIds, cancellationToken);

        public Dictionary<string, SnapshotDocumentInfo> LookupSnapshotDocuments(string snapshotId, IEnumerable<string> documentPaths) =>
            inner.LookupSnapshotDocuments(snapshotId, documentPaths);

        public string? GetContainingTypeSource(string symbolId, string snapshotId, bool includeGenerated) =>
            inner.GetContainingTypeSource(symbolId, snapshotId, includeGenerated);

        public string? GetSurroundingLines(string symbolId, string snapshotId, int contextLines, bool includeGenerated) =>
            inner.GetSurroundingLines(symbolId, snapshotId, contextLines, includeGenerated);

        public List<DeclarationLocation> GetDeclarationLocations(string symbolId, string snapshotId, bool includeGenerated = false) =>
            inner.GetDeclarationLocations(symbolId, snapshotId, includeGenerated);

        public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, CancellationToken cancellationToken = default) =>
            inner.GetDocumentVersionIdsBySymbol(snapshotId, cancellationToken);

        public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default) =>
            inner.GetDocumentVersionIdsBySymbol(snapshotId, symbolIds, cancellationToken);

        public Dictionary<string, SymbolDiffInfo> GetSymbolDiffInfoBySymbol(string snapshotId, CancellationToken cancellationToken = default) =>
            inner.GetSymbolDiffInfoBySymbol(snapshotId, cancellationToken);

        public List<string> GetSymbolIdsByDocumentVersionIds(string snapshotId, IEnumerable<string> documentVersionIds) =>
            inner.GetSymbolIdsByDocumentVersionIds(snapshotId, documentVersionIds);

        public NavigationTarget? NavigateToLocation(string relativePath, int line, string snapshotId, bool includeGenerated = false) =>
            inner.NavigateToLocation(relativePath, line, snapshotId, includeGenerated);
    }
}
