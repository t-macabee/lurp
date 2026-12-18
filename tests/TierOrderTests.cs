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

    private static List<CapsuleItem> Build(IContextTierBuilder builder) => builder.Context.MaterializeCandidates(builder.Context.ListEligibleCandidates(builder));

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
        var second = Enumerable.Range(0, 600).Select(index => Id($"M:Ns.Q{index:D3}")).ToList();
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
        var tests = Enumerable.Range(0, 600).Select(index => Id($"M:Ns.Tests.Test{index:D3}")).ToList();
        var testedBy = tests.Select((test, index) => Edge(testAnchor, test, nameof(EdgeKind.TestedBy),
            index % 3 == 0 ? Provenance.CompilerProved : index % 3 == 1 ? Provenance.NameCandidate : Provenance.Possible))
            .ToList();
        var testDeclarations = Decls([testAnchor, .. tests]);
        var testContext = new ContextTierContext(new FakeCapsuleEdgeStore(Shuffled(testedBy)), testDeclarations, "snap",
            SymbolId.Parse(testAnchor), 2, false);
        var expectedTests = tests.Order(StringComparer.Ordinal).ToList();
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
        Assert.Equal(expectedOrder, capsule.Uncertainties.SelectMany(static group => group.Items).Select(entry => entry.SymbolIds[1]).ToList());
    }

    private sealed class TempStore : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"lurp-tier-order-{Guid.NewGuid():N}.db");
        public SqliteIndexStore Store { get; }

        public TempStore()
        {
            Store = new SqliteIndexStore(_path);
            Store.Open();
            Store.RunMigrations();
        }

        public void Dispose()
        {
            Store.Close();
            TestDatabase.Delete(_path);
        }
    }

    [Fact]
    public void StandalonePages_KeepHandOrderAcrossLimitsExactEndPastEndAndByteBoundaries()
    {
        var anchor = Id("M:Ns.Anchor");
        var callers = Enumerable.Range(0, 30).Select(index => Id($"M:Ns.C{index:D2}")).ToList();
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(anchor, "Ns.Anchor", IndexedSymbolKind.Method, "anchor");
        foreach (var caller in callers)
            declarations.Add(caller, $"{caller}|caller", IndexedSymbolKind.Method, "caller source");
        var edges = callers.AsEnumerable().Reverse()
            .Select(caller => Edge(caller, anchor, nameof(EdgeKind.Calls))).ToList();
        var edgeStore = new FakeCapsuleEdgeStore(edges);
        using var temp = new TempStore();
        CapsuleTierPage Page(int offset, int limit) => ContextAssembler.BuildTierPage(
            edgeStore, declarations, temp.Store, "snap", SymbolId.Parse(anchor), "direct_callers", 2, false, offset, limit);

        var expected = callers.Order(StringComparer.Ordinal).ToList();
        foreach (var limit in new[] { 1, 25 })
        {
            string? cursor = null;
            var ids = new List<string>();
            var offset = 0;
            while (true)
            {
                var page = Page(offset, limit);
                Assert.Equal(30, page.TotalItems);
                Assert.Equal(offset, page.Offset);
                if (offset >= 30)
                {
                    Assert.Empty(page.Items);
                    Assert.False(page.HasMore);
                    Assert.Null(page.PageEnd);
                    break;
                }
                var take = Math.Min(limit, 30 - offset);
                Assert.Equal(take, page.Items.Count);
                Assert.Equal(expected.Skip(offset).Take(take).ToList(), page.Items.Select(item => item.SymbolId).ToList());
                Assert.Equal(offset + take < 30, page.HasMore);
                Assert.Equal(offset + take < 30 ? PageEnds.Limit : null, page.PageEnd);
                ids.AddRange(page.Items.Select(item => item.SymbolId));
                offset += page.Items.Count;
                cursor = page.HasMore ? "next" : null;
                if (cursor == null)
                    break;
            }
            Assert.Equal(expected, ids);
            Assert.Equal(30, offset);
            var exactEnd = Page(30, limit);
            Assert.Empty(exactEnd.Items);
            Assert.False(exactEnd.HasMore);
            Assert.Equal(30, exactEnd.TotalItems);
            var pastEnd = Page(35, limit);
            Assert.Empty(pastEnd.Items);
            Assert.False(pastEnd.HasMore);
            Assert.Null(pastEnd.PageEnd);
        }
        Assert.Equal(expected.Skip(5).Take(25).ToList(), Page(5, 25).Items.Select(item => item.SymbolId).ToList());
        Assert.False(Page(5, 25).HasMore);
        var exactLimit = Page(5, 24);
        Assert.Equal(expected.Skip(5).Take(24).ToList(), exactLimit.Items.Select(item => item.SymbolId).ToList());
        Assert.True(exactLimit.HasMore);
        Assert.Equal(PageEnds.Limit, exactLimit.PageEnd);

        var firstPage = Page(0, 25);
        var byteLimited = ContextAssembler.FitTierPage(firstPage, page => page.Items.Count * 2000);
        Assert.Equal(20, byteLimited.Items.Count);
        Assert.Equal(PageEnds.Size, byteLimited.PageEnd);
        Assert.True(byteLimited.HasMore);
        Assert.Equal(30, byteLimited.TotalItems);
        Assert.Equal(expected.Take(20), byteLimited.Items.Select(item => item.SymbolId));
    }

    [Fact]
    public void OversizeFirstItem_IsCutAndMarked_WithinTheByteCap()
    {
        var anchor = Id("M:Ns.Anchor");
        var caller = Id("M:Ns.BigCaller");
        var small = Id("M:Ns.ZSmall");
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(anchor, "Ns.Anchor", IndexedSymbolKind.Method, "anchor");
        declarations.Add(caller, "Ns.BigCaller", IndexedSymbolKind.Method, new string('a', 50_000));
        declarations.Add(small, "Ns.ZSmall", IndexedSymbolKind.Method, "small");
        var edgeStore = new FakeCapsuleEdgeStore([
            Edge(caller, anchor, nameof(EdgeKind.Calls)),
            Edge(small, anchor, nameof(EdgeKind.Calls))
        ]);
        using var temp = new TempStore();
        var page = ContextAssembler.BuildTierPage(edgeStore, declarations, temp.Store, "snap",
            SymbolId.Parse(anchor), "direct_callers", 1, false, 0, 25);
        Assert.Equal(2, page.TotalItems);
        Assert.Equal(2, page.Items.Count);
        var fitted = ContextAssembler.FitTierPage(page, candidate => candidate.Items.Sum(item => item.Source?.Length ?? 0));
        Assert.Equal(PageEnds.Size, fitted.PageEnd);
        Assert.True(fitted.HasMore);
        var item = Assert.Single(fitted.Items);
        Assert.EndsWith(ContextAssembler.PageSourceTruncationMarker, item.Source, StringComparison.Ordinal);
        Assert.True(item.Source!.Length <= 40_000);
        Assert.True(item.Source.Length < 50_000);
    }

    [Fact]
    public void LinkedDuplicateDeclarations_KeepOneOrdinalItemPerSymbol()
    {
        var anchor = Id("M:Ns.Anchor");
        var alpha = Id("M:Ns.A");
        var zed = Id("M:Ns.Z");
        var declarations = new FakeCapsuleDeclarationStore();
        declarations.Add(anchor, "Ns.Anchor", IndexedSymbolKind.Method, "anchor");
        declarations.Add(alpha, "Ns.A", IndexedSymbolKind.Method, "first");
        declarations.AddPart(alpha, "second", "src/Z.cs", 2);
        declarations.Add(zed, "Ns.Z", IndexedSymbolKind.Method, "zed");
        var edges = new List<EdgeRecord>
        {
            Edge(zed, anchor, nameof(EdgeKind.Calls)),
            Edge(alpha, anchor, nameof(EdgeKind.Calls), Provenance.Possible)
        };
        using var temp = new TempStore();
        var page = ContextAssembler.BuildTierPage(new FakeCapsuleEdgeStore(edges), declarations, temp.Store, "snap",
            SymbolId.Parse(anchor), "direct_callers", 2, false, 0, 25);
        Assert.Equal(2, page.TotalItems);
        Assert.Equal([alpha, zed], page.Items.Select(item => item.SymbolId).ToArray());
        Assert.Equal("first\n\nsecond", page.Items[0].Source);
        Assert.Equal(Provenance.Possible, page.Items[0].Provenance);
    }

    [Fact]
    public void InvalidCursorTokens_DoNotProduceAPage()
    {
        Assert.Null(SequenceCursor.TryDecode("not-a-cursor"));
        Assert.Null(SequenceCursor.TryDecode(Convert.ToBase64String("{\"Offset\":-1}"u8.ToArray())));
        var valid = new SequenceCursor("snap", "fingerprint", "capsule-tier", 25);
        var wrongKind = valid with { Fingerprint = "other" };
        Assert.Throws<ArgumentException>(() => wrongKind.Validate("snap", "fingerprint", "capsule-tier"));
    }
}
