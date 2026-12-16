using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class TierOrderTests
{
    private static string Id(string docCommentId, string assembly = "Asm") => SymbolId.Compose(docCommentId, assembly);

    private static EdgeRecord Edge(string source, string target, string kind,
        string provenance = Provenance.CompilerProved, string? document = null, int? line = null) => new()
    {
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        SnapshotId = "snap",
        ExtractorVersion = VersionConstants.ExtractorVersion,
        SourceDocumentPath = document,
        SourceStartLine = line,
        SourceStartColumn = line == null ? null : 0,
        SourceEndLine = line,
        SourceEndColumn = line == null ? null : 1
    };

    private static FakeCapsuleDeclarationStore Decls(IEnumerable<string> ids,
        IndexedSymbolKind kind = IndexedSymbolKind.Method)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var id in ids)
            declarations.Add(id, id, kind);
        return declarations;
    }

    private static List<CapsuleItem> Build(IContextTierBuilder builder) => builder.Build();

    private static List<EdgeRecord> Shuffled(List<EdgeRecord> edges)
    {
        var result = new List<EdgeRecord>(edges);
        for (var index = 0; index < result.Count; index++)
        {
            var other = (index * 37 + 11) % result.Count;
            (result[index], result[other]) = (result[other], result[index]);
        }
        return result;
    }

    [Fact]
    public void CallerTiers_KeepDepthThenIdOrder_AcrossThreeInternalPagesAndBothVisibilityModes()
    {
        var anchor = Id("M:Ns.Anchor");
        var direct = Enumerable.Range(0, 800).Select(index => Id($"M:Ns.C{index:D3}")).ToList();
        var second = Enumerable.Range(0, 20).Select(index => Id($"M:Ns.Q{index:D3}")).ToList();
        var generated = Id("M:Ns.Generated");
        var edges = direct.Select(id => Edge(id, anchor, nameof(EdgeKind.Calls))).ToList();
        edges.AddRange(second.Select(id => Edge(id, direct[0], nameof(EdgeKind.Calls))));
        edges.Add(Edge(generated, anchor, nameof(EdgeKind.Calls)));
        var declarations = Decls([anchor, generated, .. direct, .. second]);
        declarations.GeneratedOnly.Add(generated);
        var shuffled = Shuffled(edges);

        foreach (var includeGenerated in new[] { false, true })
        {
            var context = new ContextTierContext(new FakeCapsuleEdgeStore(shuffled), declarations, "snap",
                SymbolId.Parse(anchor), 3, includeGenerated);
            var directExpected = direct.Concat(includeGenerated ? [generated] : []).Order(StringComparer.Ordinal).ToList();
            var directItems = Build(new DirectCallersTierBuilder(context));
            Assert.Equal(directExpected, directItems.Select(item => item.SymbolId).ToList());

            var secondExpected = second.Order(StringComparer.Ordinal).ToList();
            Assert.Equal(secondExpected,
                Build(new SecondDegreeContextTierBuilder(context)).Select(item => item.SymbolId).ToList());
        }
    }

    [Fact]
    public void Contracts_KeepSeedThenNeighborKindOrder_AcrossInternalPages()
    {
        var anchor = Id("T:Ns.Anchor");
        var targets = Enumerable.Range(0, 800).Select(index => Id($"T:Ns.N{index:D3}")).ToList();
        var edges = targets.Select(target => Edge(anchor, target, nameof(EdgeKind.Inherits))).ToList();
        edges.Add(Edge(anchor, targets[1], nameof(EdgeKind.Implements)));
        var declarations = Decls([anchor, .. targets], IndexedSymbolKind.Type);
        var context = new ContextTierContext(new FakeCapsuleEdgeStore(Shuffled(edges)), declarations, "snap",
            SymbolId.Parse(anchor), 2, false);
        var items = Build(new ContractsTierBuilder(context));
        Assert.Equal(targets.Order(StringComparer.Ordinal).ToList(), items.Select(item => item.SymbolId).ToList());
        Assert.Equal(nameof(EdgeKind.Implements),
            Assert.Single(items, item => item.SymbolId == targets[1]).EdgeKind);
    }

    [Fact]
    public void DirectCallees_KeepSiteThenTargetOrder_AcrossInternalPages()
    {
        var anchor = Id("M:Ns.Anchor");
        var targets = Enumerable.Range(0, 800).Select(index => Id($"M:Ns.T{index:D3}")).ToList();
        var located = Id("M:Ns.ZLocated");
        var edges = targets.Select(target => Edge(anchor, target, nameof(EdgeKind.Calls))).ToList();
        edges.Add(Edge(anchor, located, nameof(EdgeKind.Calls), document: "a.cs", line: 1));
        var declarations = Decls([anchor, located, .. targets]);
        var context = new ContextTierContext(new FakeCapsuleEdgeStore(Shuffled(edges)), declarations, "snap",
            SymbolId.Parse(anchor), 2, false);
        var expected = new[] { located }.Concat(targets.Order(StringComparer.Ordinal)).ToList();
        Assert.Equal(expected, Build(new DirectCalleesTierBuilder(context)).Select(item => item.SymbolId).ToList());
    }

    [Fact]
    public void RegisteredImplementations_KeepIncomingThenOutgoingNeighborKindOrder()
    {
        var anchor = Id("T:Ns.Anchor");
        var incoming = Enumerable.Range(0, 800).Select(index => Id($"M:Ns.I{index:D3}")).ToList();
        var outgoing = Enumerable.Range(0, 800).Select(index => Id($"M:Ns.O{index:D3}")).ToList();
        var edges = incoming.Select(id => Edge(id, anchor, nameof(EdgeKind.MayDispatchTo))).ToList();
        edges.AddRange(outgoing.Select(id => Edge(anchor, id, nameof(EdgeKind.Handles))));
        edges.Add(Edge(anchor, outgoing[0], nameof(EdgeKind.MayDispatchTo)));
        var declarations = Decls([anchor, .. incoming, .. outgoing]);
        var context = new ContextTierContext(new FakeCapsuleEdgeStore(Shuffled(edges)), declarations, "snap",
            SymbolId.Parse(anchor), 2, false);
        var expectedIncoming = incoming.Order(StringComparer.Ordinal);
        var expectedOutgoing = outgoing
            .Select(id => (Id: id, Kind: id == outgoing[0] ? nameof(EdgeKind.MayDispatchTo) : nameof(EdgeKind.Handles)))
            .OrderBy(item => item.Id, StringComparer.Ordinal)
            .ThenBy(item => item.Kind, StringComparer.Ordinal)
            .Select(item => item.Id);
        Assert.Equal(expectedIncoming.Concat(expectedOutgoing).ToList(),
            Build(new RegisteredImplementationsTierBuilder(context)).Select(item => item.SymbolId).ToList());
    }

    [Fact]
    public void SurroundingSiblingsAndRelevantTests_KeepDocumentedOrder()
    {
        var type = Id("T:Ns.Parent");
        var member = Id("M:Ns.Parent.Anchor");
        var siblings = Enumerable.Range(0, 800).Select(index => Id($"M:Ns.Parent.S{index:D3}")).ToList();
        var edges = siblings.Select(id => Edge(type, id, nameof(EdgeKind.Declares))).ToList();
        edges.Add(Edge(type, member, nameof(EdgeKind.Declares)));
        var declarations = Decls([type, member, .. siblings], IndexedSymbolKind.Method);
        declarations.Add(type, type, IndexedSymbolKind.Type);
        var context = new ContextTierContext(new FakeCapsuleEdgeStore(Shuffled(edges)), declarations, "snap",
            SymbolId.Parse(member), 2, false);
        Assert.Equal(siblings.Order(StringComparer.Ordinal).ToList(),
            Build(new SurroundingSiblingsTierBuilder(context)).Select(item => item.SymbolId).ToList());

        var testAnchor = Id("M:Ns.TestAnchor");
        var tests = Enumerable.Range(0, 6).Select(index => Id($"M:Ns.Tests.Test{index}")).ToList();
        var testedBy = new List<EdgeRecord>
        {
            Edge(testAnchor, tests[3], nameof(EdgeKind.TestedBy), Provenance.Possible),
            Edge(testAnchor, tests[1], nameof(EdgeKind.TestedBy), Provenance.CompilerProved),
            Edge(testAnchor, tests[2], nameof(EdgeKind.TestedBy), Provenance.NameCandidate),
            Edge(testAnchor, tests[0], nameof(EdgeKind.TestedBy), Provenance.CompilerProved)
        };
        var testDeclarations = Decls([testAnchor, .. tests]);
        var testContext = new ContextTierContext(new FakeCapsuleEdgeStore(Shuffled(testedBy)), testDeclarations, "snap",
            SymbolId.Parse(testAnchor), 2, false);
        var expectedTests = new[]
        {
            tests[0], tests[1], tests[2], tests[3]
        }.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expectedTests,
            Build(new RelevantTestsTierBuilder(testContext)).Select(item => item.SymbolId).ToList());
    }

    [Fact]
    public void ImpactWalkAndDetector_KeepStableOrderUnderShuffleAndInternalPaging()
    {
        var anchor = Id("M:Ns.Anchor");
        var leaves = Enumerable.Range(0, 800).Select(index => Id($"M:Ns.L{index:D3}")).ToList();
        var edges = leaves.Select(id => Edge(id, anchor, nameof(EdgeKind.Calls))).ToList();
        edges.Add(Edge(Id("M:Ns.Root"), leaves[0], nameof(EdgeKind.Calls)));
        var declarations = Decls([anchor, Id("M:Ns.Root"), .. leaves]);
        var shuffled = Shuffled(edges);
        var trace = new ImpactReachability(new FakeCapsuleEdgeStore(shuffled), "snap", declarations)
            .Trace(anchor, ImpactDirection.Upstream, 2, ImpactReachability.DefaultTraversalKinds);
        var expected = leaves.Append(Id("M:Ns.Root")).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, trace.Symbols.Select(symbol => symbol.SymbolId).ToList());

        var reflection = leaves.Take(4).Select((target, index) =>
            Edge(anchor, target, nameof(EdgeKind.ReflectionTargetUnknown), Provenance.Possible)).ToList();
        var detectorDeclarations = Decls([anchor, .. leaves]);
        var detector = new UncertaintyDetector(
            new TraversalGraph(new FakeCapsuleEdgeStore(Shuffled(reflection)), detectorDeclarations, "snap", false),
            detectorDeclarations, "snap", SymbolId.Parse(anchor), false);
        var capsule = new ContextCapsule(new CapsuleAnchor(anchor, "Ns.Anchor", "Method", string.Empty));
        detector.PopulateUncertainties(capsule, []);
        var expectedOrder = leaves.Take(4).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expectedOrder, capsule.Uncertainties.Select(entry => entry.SymbolIds[1]).ToList());
    }
}
