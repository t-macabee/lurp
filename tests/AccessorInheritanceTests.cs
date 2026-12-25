using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Workspace;

using Lurp.Tests.Mcp;

namespace Lurp.Tests;

public sealed class AccessorInheritanceTests : IntegrationTestBase
{
    private static string Id(string docCommentId, string assembly = "Asm") =>
        SymbolId.Compose(docCommentId, assembly);

    private static EdgeRecord E(string source, string target, string kind,
        string provenance = Provenance.CompilerProved) => new()
    {
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        SnapshotId = "snap",
        ExtractorVersion = VersionConstants.ExtractorVersion
    };

    private static FakeCapsuleDeclarationStore Decls(params string[] ids)
    {
        var declarations = new FakeCapsuleDeclarationStore();
        foreach (var id in ids)
            declarations.Add(id, id);
        return declarations;
    }

    private static EdgeRecord Inject(string source, string target, string kind, string provenance) => new()
    {
        SourceSymbolId = source,
        TargetSymbolId = target,
        Kind = kind,
        Provenance = provenance,
        ExtractorVersion = "0.0.0-injected",
        SourceDocumentPath = "src/TestProject/Injected.cs",
        SourceStartLine = 1,
        SourceStartColumn = 1,
        SourceEndLine = 1,
        SourceEndColumn = 1
    };

    private static int DepthOf(ImpactReachabilityResult trace, string symbolId) =>
        trace.Symbols.Single(symbol => symbol.SymbolId == symbolId).Depth;

    private static string[] KindsOf(ImpactReachabilityResult trace, string symbolId) =>
        [.. trace.WitnessPath(symbolId).Select(hop => hop.EdgeKind)];

    [Fact]
    public void RoleKindMatrix()
    {
        var expected = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["get"] = [nameof(EdgeKind.Reads), nameof(EdgeKind.ReflectionMemberRef), nameof(EdgeKind.ReflectionNameCandidate)],
            ["set"] = [nameof(EdgeKind.Writes), nameof(EdgeKind.ReflectionMemberRef), nameof(EdgeKind.ReflectionNameCandidate)],
            ["init"] = [nameof(EdgeKind.Writes), nameof(EdgeKind.ReflectionMemberRef), nameof(EdgeKind.ReflectionNameCandidate)],
            ["add"] = [nameof(EdgeKind.Writes), nameof(EdgeKind.ReflectionMemberRef), nameof(EdgeKind.ReflectionNameCandidate)],
            ["remove"] = [nameof(EdgeKind.Writes), nameof(EdgeKind.ReflectionMemberRef), nameof(EdgeKind.ReflectionNameCandidate)],
            ["raise"] = [nameof(EdgeKind.Reads), nameof(EdgeKind.ReflectionMemberRef), nameof(EdgeKind.ReflectionNameCandidate)]
        };
        var roles = new[] { "get", "set", "init", "add", "remove", "raise", "", "unknown", "GET", "property" };
        var kinds = new List<string>(Enum.GetNames<EdgeKind>()) { "BogusKind", "" };
        var positives = 0;
        foreach (var role in roles)
        {
            var allowed = expected.GetValueOrDefault(role) ?? [];
            foreach (var kind in kinds)
            {
                var want = allowed.Contains(kind, StringComparer.Ordinal);
                if (want)
                    positives++;
                Assert.True(AccessorEdges.Inherits(role, kind) == want,
                    $"Inherits('{role}', '{kind}') expected {want}.");
            }
        }

        Assert.Equal(18, positives);
        Assert.False(AccessorEdges.Inherits("get", null!));
        Assert.False(AccessorEdges.Inherits(null!, nameof(EdgeKind.Reads)));
    }

    [Fact]
    public void SingleRolePredicate()
    {
        var root = TestRepoRoot.Find();

        string Read(params string[] parts) => File.ReadAllText(Path.Combine([root, .. parts]));

        var accessorEdges = Read("src", "Storage", "AccessorEdges.cs");
        var graph = Read("src", "Workspace", "TraversalGraph.cs");
        var callees = Read("src", "Workspace", "DispatchEligibility.cs");
        var store = Read("src", "Storage", "DeadCandidateStore.cs");

        Assert.Contains("AccessorEdges.Inherits(", graph, StringComparison.Ordinal);
        Assert.Contains("AccessorEdges.Inherits(", callees, StringComparison.Ordinal);
        Assert.Contains("AccessorEdges.Inherits(", store, StringComparison.Ordinal);
        Assert.Equal(1, store.Split("AccessorEdges.Inherits(", StringSplitOptions.None).Length - 1);

        var definitions = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => File.ReadAllText(path).Contains("bool Inherits(", StringComparison.Ordinal))
            .Select(path => Path.GetFileName(path)!)
            .ToArray();
        Assert.Equal(["AccessorEdges.cs"], definitions);

        foreach (var role in new[] { "\"get\"", "\"set\"", "\"init\"", "\"add\"", "\"remove\"", "\"raise\"" })
        {
            Assert.Contains(role, accessorEdges, StringComparison.Ordinal);
            Assert.DoesNotContain(role, graph, StringComparison.Ordinal);
            Assert.DoesNotContain(role, callees, StringComparison.Ordinal);
        }

        foreach (var kind in new[]
                 {
                     nameof(EdgeKind.Reads), nameof(EdgeKind.Writes),
                     nameof(EdgeKind.ReflectionMemberRef), nameof(EdgeKind.ReflectionNameCandidate)
                 })
        {
            Assert.Contains(kind, accessorEdges, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("!= nameof(EdgeKind.Writes)", graph, StringComparison.Ordinal);
        Assert.DoesNotContain("!= nameof(EdgeKind.Writes)", callees, StringComparison.Ordinal);
        Assert.DoesNotContain("!= nameof(EdgeKind.Writes)", store, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteMarkerDoesNotReadGetter()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Shape.cs"] = """
                namespace App;
                public class Shape
                {
                    public virtual int Value { get => OnGet(); set => OnSet(value); }
                    protected virtual int OnGet() => 1;
                    protected virtual void OnSet(int value) { }
                }
                public class Square : Shape
                {
                    public override int Value { get => OnGetSquare(); set => OnSetSquare(value); }
                    private static int OnGetSquare() => 2;
                    private static void OnSetSquare(int value) { }
                }
                public class ShapeUser
                {
                    public void W(Shape s) => s.Value = 42;
                    public int R(Shape s) => s.Value;
                    public void Compound(Shape s) => s.Value++;
                }
                public class InitHolder
                {
                    public int Value { get => OnGetInit(); init => OnInitBody(value); }
                    private static int OnGetInit() => 1;
                    private static void OnInitBody(int value) { }
                }
                public static class InitUser
                {
                    public static InitHolder Make() => new InitHolder { Value = 1 };
                }
                public class EventHolder
                {
                    public event System.Action? Changed { add => OnAdd(); remove => OnRemove(); }
                    public void Subscribe(System.Action a) => Changed += a;
                    public void Unsubscribe(System.Action a) => Changed -= a;
                    private static void OnAdd() { }
                    private static void OnRemove() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        string R(string name) => ResolveSymbolId(snapshot, $"global::App.{name}");
        var shapeValue = R("Shape.Value");
        var shapeGet = R("Shape.Value.get");
        var shapeSet = R("Shape.Value.set");
        var squareGet = R("Square.Value.get");
        var squareSet = R("Square.Value.set");
        var w = R("ShapeUser.W");
        var rdr = R("ShapeUser.R");
        var compound = R("ShapeUser.Compound");
        var onGet = R("Shape.OnGet");
        var onSet = R("Shape.OnSet");
        var initValue = R("InitHolder.Value");
        var make = R("InitUser.Make");
        var onInitBody = R("InitHolder.OnInitBody");
        var onGetInit = R("InitHolder.OnGetInit");
        var changed = R("EventHolder.Changed");
        var subscribe = R("EventHolder.Subscribe");
        var unsubscribe = R("EventHolder.Unsubscribe");
        var onAdd = R("EventHolder.OnAdd");
        var onRemove = R("EventHolder.OnRemove");

        var stored = store.GetEdges(snapshot);
        Assert.Contains(stored, e => e.SourceSymbolId == w && e.TargetSymbolId == shapeValue &&
            e.Kind == nameof(EdgeKind.Writes) && e.Provenance == Provenance.CompilerProved);
        Assert.Contains(stored, e => e.SourceSymbolId == w && e.TargetSymbolId == shapeValue &&
            e.Kind == nameof(EdgeKind.StaticallyCalls));
        Assert.DoesNotContain(stored, e => e.SourceSymbolId == w && e.TargetSymbolId == shapeValue &&
            e.Kind == nameof(EdgeKind.Reads));
        Assert.Contains(stored, e => e.SourceSymbolId == rdr && e.TargetSymbolId == shapeValue &&
            e.Kind == nameof(EdgeKind.Reads));
        Assert.Contains(stored, e => e.SourceSymbolId == compound && e.TargetSymbolId == shapeValue &&
            e.Kind == nameof(EdgeKind.Reads));
        Assert.Contains(stored, e => e.SourceSymbolId == compound && e.TargetSymbolId == shapeValue &&
            e.Kind == nameof(EdgeKind.Writes));
        Assert.Contains(stored, e => e.SourceSymbolId == shapeValue && e.TargetSymbolId == R("Square.Value") &&
            e.Kind == nameof(EdgeKind.MayDispatchTo) && e.Provenance == Provenance.CompilerProved);
        Assert.DoesNotContain(stored, e => e.SourceSymbolId == shapeGet && e.TargetSymbolId == squareGet &&
            e.Kind == nameof(EdgeKind.MayDispatchTo));
        Assert.Contains(stored, e => e.SourceSymbolId == make && e.TargetSymbolId == initValue &&
            e.Kind == nameof(EdgeKind.Writes));
        Assert.Contains(stored, e => e.SourceSymbolId == subscribe && e.TargetSymbolId == changed &&
            e.Kind == nameof(EdgeKind.Writes));
        Assert.Contains(stored, e => e.SourceSymbolId == unsubscribe && e.TargetSymbolId == changed &&
            e.Kind == nameof(EdgeKind.Writes));

        var reachability = new ImpactReachability(store, snapshot);
        var defaultKinds = ImpactReachability.DefaultTraversalKinds;

        var upstreamShapeGet = reachability.Trace(shapeGet, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.DoesNotContain(upstreamShapeGet.Symbols, s => s.SymbolId == w);
        Assert.Equal(1, DepthOf(upstreamShapeGet, rdr));
        Assert.Equal(1, DepthOf(upstreamShapeGet, compound));

        var upstreamSquareGet = reachability.Trace(squareGet, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.DoesNotContain(upstreamSquareGet.Symbols, s => s.SymbolId == w);
        Assert.Equal(1, DepthOf(upstreamSquareGet, shapeValue));
        Assert.Equal(2, DepthOf(upstreamSquareGet, rdr));
        Assert.Equal(2, DepthOf(upstreamSquareGet, compound));

        var markerKinds = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(EdgeKind.StaticallyCalls), nameof(EdgeKind.MayDispatchTo)
        };
        var markerShapeGet = reachability.Trace(shapeGet, ImpactDirection.Upstream, 2, markerKinds);
        Assert.Empty(markerShapeGet.Symbols);
        var markerSquareGet = reachability.Trace(squareGet, ImpactDirection.Upstream, 2, markerKinds);
        Assert.Equal(1, DepthOf(markerSquareGet, shapeValue));
        Assert.DoesNotContain(markerSquareGet.Symbols, s => s.SymbolId == w);

        var upstreamShapeSet = reachability.Trace(shapeSet, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Equal(1, DepthOf(upstreamShapeSet, w));
        Assert.Equal(1, DepthOf(upstreamShapeSet, compound));
        Assert.DoesNotContain(upstreamShapeSet.Symbols, s => s.SymbolId == rdr);

        var upstreamSquareSet = reachability.Trace(squareSet, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Equal(1, DepthOf(upstreamSquareSet, shapeValue));
        Assert.Equal(2, DepthOf(upstreamSquareSet, w));
        Assert.Equal(2, DepthOf(upstreamSquareSet, compound));
        Assert.DoesNotContain(upstreamSquareSet.Symbols, s => s.SymbolId == rdr);

        var fromW = reachability.Trace(w, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(2, DepthOf(fromW, onSet));
        Assert.Equal([nameof(EdgeKind.Writes), nameof(EdgeKind.Calls)], KindsOf(fromW, onSet));
        Assert.DoesNotContain(fromW.Symbols, s => s.SymbolId == onGet);

        var fromR = reachability.Trace(rdr, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(2, DepthOf(fromR, onGet));
        Assert.Equal([nameof(EdgeKind.Reads), nameof(EdgeKind.Calls)], KindsOf(fromR, onGet));
        Assert.DoesNotContain(fromR.Symbols, s => s.SymbolId == onSet);

        var fromCompound = reachability.Trace(compound, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(1, DepthOf(fromCompound, shapeValue));
        Assert.Equal(1L, fromCompound.Symbols.Single(s => s.SymbolId == shapeValue).ShortestPathCount);
        Assert.Equal(2, DepthOf(fromCompound, onGet));
        Assert.Equal(nameof(EdgeKind.Reads), KindsOf(fromCompound, onGet)[0]);
        Assert.Equal(2, DepthOf(fromCompound, onSet));
        Assert.Equal(nameof(EdgeKind.Writes), KindsOf(fromCompound, onSet)[0]);

        var fromMake = reachability.Trace(make, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(2, DepthOf(fromMake, onInitBody));
        Assert.Equal([nameof(EdgeKind.Writes), nameof(EdgeKind.Calls)], KindsOf(fromMake, onInitBody));
        Assert.DoesNotContain(fromMake.Symbols, s => s.SymbolId == onGetInit);

        var upstreamOnInit = reachability.Trace(onInitBody, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Equal(2, DepthOf(upstreamOnInit, make));
        Assert.Equal([nameof(EdgeKind.Calls), nameof(EdgeKind.Writes)], KindsOf(upstreamOnInit, make));

        var fromSubscribe = reachability.Trace(subscribe, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(2, DepthOf(fromSubscribe, onAdd));
        Assert.Equal(2, DepthOf(fromSubscribe, onRemove));
        Assert.Equal(nameof(EdgeKind.Writes), KindsOf(fromSubscribe, onAdd)[0]);

        var fromUnsubscribe = reachability.Trace(unsubscribe, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(2, DepthOf(fromUnsubscribe, onAdd));
        Assert.Equal(2, DepthOf(fromUnsubscribe, onRemove));

        var upstreamOnAdd = reachability.Trace(onAdd, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Equal(2, DepthOf(upstreamOnAdd, subscribe));
        Assert.Equal(2, DepthOf(upstreamOnAdd, unsubscribe));
        var upstreamOnRemove = reachability.Trace(onRemove, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Equal(2, DepthOf(upstreamOnRemove, subscribe));
        Assert.Equal(2, DepthOf(upstreamOnRemove, unsubscribe));

        var propertyContext = new ContextTierContext(store, store, snapshot, SymbolId.Parse(shapeValue), 5, false);
        Assert.Equal(1, propertyContext.Upstream.Coverage[w]);
        Assert.Equal(1, propertyContext.Upstream.Coverage[rdr]);

        var eventId = Id("E:Ns.Holder.Ev");
        var raiseId = Id("M:Ns.Holder.Ev.raise");
        var raiseBody = Id("M:Ns.Body.RaiseBody");
        var readEvent = Id("M:Ns.Caller.ReadEvent");
        var subscribeEvent = Id("M:Ns.Caller.SubscribeEvent");
        var raiseDecls = Decls(eventId, raiseId, raiseBody, readEvent, subscribeEvent);
        raiseDecls.Add(raiseId, raiseId, IndexedSymbolKind.Method, null,
            """{"accessor_kind":"raise","associated_symbol":"E:Ns.Holder.Ev"}""");
        raiseDecls.SetAccessors(eventId, [(raiseId, "raise")]);
        var raiseEdges = new FakeCapsuleEdgeStore([
            E(raiseId, raiseBody, nameof(EdgeKind.Calls)),
            E(readEvent, eventId, nameof(EdgeKind.Reads)),
            E(subscribeEvent, eventId, nameof(EdgeKind.Writes))
        ]);
        var raiseReachability = new ImpactReachability(raiseEdges, "snap", raiseDecls);
        var upstreamRaiseBody = raiseReachability.Trace(raiseBody, ImpactDirection.Upstream, 3, defaultKinds);
        Assert.Equal(2, DepthOf(upstreamRaiseBody, readEvent));
        Assert.DoesNotContain(upstreamRaiseBody.Symbols, s => s.SymbolId == subscribeEvent);
        var downstreamReader = raiseReachability.Trace(readEvent, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.Equal(2, DepthOf(downstreamReader, raiseBody));
        var downstreamWriter = raiseReachability.Trace(subscribeEvent, ImpactDirection.Downstream, 3, defaultKinds);
        Assert.DoesNotContain(downstreamWriter.Symbols, s => s.SymbolId == raiseBody);
    }

    [Fact]
    public async Task MarkerCannotSuppressDeadGetter()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Lone.cs"] = """
                namespace TestProject;
                internal class Lone
                {
                    internal virtual int Value { get => ComputeValue(); set => StoreValue(value); }
                    private static int ComputeValue() => 1;
                    private static void StoreValue(int value) { }
                }
                internal static class LoneUsers
                {
                    internal static void Entry()
                    {
                        var lone = new Lone();
                        Write(lone);
                        ReadUnused(lone);
                    }
                    internal static void Write(Lone lone) => lone.Value = 3;
                    internal static int ReadUnused(Lone lone) => 0;
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);

        string[] CollectPages(SqliteIndexStore store, string snapshotId, string kind, out DeadCandidatePage lastPage)
        {
            var ids = new List<string>();
            DeadCandidateCursor? cursor = null;
            while (true)
            {
                var page = store.GetDeadCandidatesPage(snapshotId, null, null, kind, false, false, false, 1, cursor);
                ids.AddRange(page.Candidates.Select(candidate => candidate.SymbolId));
                lastPage = page;
                if (page.NextCursor == null)
                    break;
                cursor = DeadCandidateCursor.TryDecode(page.NextCursor);
            }

            return [.. ids.OrderBy(id => id, StringComparer.Ordinal)];
        }

        string getterId;
        string setterId;
        string propertyId;
        string[] firstIds;
        int firstTotal;
        int firstDead;
        using (var store = OpenStore(DbPath))
        {
            getterId = ResolveSymbolId(snapshot, "global::TestProject.Lone.Value.get");
            setterId = ResolveSymbolId(snapshot, "global::TestProject.Lone.Value.set");
            propertyId = ResolveSymbolId(snapshot, "global::TestProject.Lone.Value");

            var writeId = ResolveSymbolId(snapshot, "global::TestProject.LoneUsers.Write");
            var stored = store.GetEdges(snapshot);
            Assert.Contains(stored, e => e.SourceSymbolId == writeId &&
                e.TargetSymbolId == propertyId && e.Kind == nameof(EdgeKind.Writes));
            Assert.Contains(stored, e => e.SourceSymbolId == writeId &&
                e.TargetSymbolId == propertyId && e.Kind == nameof(EdgeKind.StaticallyCalls));
            Assert.DoesNotContain(stored, e => e.TargetSymbolId == getterId &&
                e.Kind is nameof(EdgeKind.Calls) or nameof(EdgeKind.Reads) or nameof(EdgeKind.Writes) or
                    nameof(EdgeKind.StaticallyCalls) or nameof(EdgeKind.MethodGroupRef) or nameof(EdgeKind.Constructs));

            var firstPage = store.GetDeadCandidatesPage(snapshot, null, null, "Method", false, false, false, 200, null);
            var getter = Assert.Single(firstPage.Candidates, candidate => candidate.SymbolId == getterId);
            Assert.Equal(DeadCandidateStatus.ProvedDead, getter.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, getter.Reason);
            Assert.Empty(getter.Uncertainties);
            Assert.Equal(0, getter.IncomingEdgeSummary.LiveStrong);
            Assert.Equal(0, getter.IncomingEdgeSummary.LiveWeak);
            Assert.Empty(getter.IncomingEdgeSummary.ProvenanceBreakdown);
            Assert.Empty(getter.IncomingEdgeSummary.KindBreakdown);
            Assert.DoesNotContain(firstPage.Candidates, candidate => candidate.SymbolId == setterId);

            var propertyPage = store.GetDeadCandidatesPage(snapshot, null, null, "Property", false, false, false, 200, null);
            Assert.Equal(1, propertyPage.CandidateCount);
            Assert.DoesNotContain(propertyPage.Candidates, candidate => candidate.SymbolId == propertyId);

            firstIds = CollectPages(store, snapshot, "Method", out var lastPage);
            firstTotal = lastPage.CandidateCount;
            firstDead = lastPage.DeadCount;
            Assert.Equal(0, lastPage.UncertainCount);
            Assert.Equal(0, lastPage.UnresolvedCount);
        }

        var entryId = firstIds.Single(id => id.Contains("Entry", StringComparison.Ordinal));
        Assert.Equal(new[] { entryId, getterId }.OrderBy(id => id, StringComparer.Ordinal).ToArray(), firstIds);
        Assert.Equal(7, firstTotal);
        Assert.Equal(2, firstDead);

        WriteFile("TestProject", "Lone.cs", """
            namespace TestProject;
            internal class Lone
            {
                internal virtual int Value { get => ComputeValue(); set => StoreValue(value); }
                private static int ComputeValue() => 1;
                private static void StoreValue(int value) { }
            }
            internal static class LoneUsers
            {
                internal static void Entry()
                {
                    var lone = new Lone();
                    Write(lone);
                    ReadUnused(lone);
                }
                internal static void Write(Lone lone) => lone.Value = 3;
                internal static int ReadUnused(Lone lone) => lone.Value;
            }
            """);
        Touch(Path.Combine(TestDir, "src", "TestProject", "Lone.cs"));
        var secondSnapshot = await RunFullIndexAsync(DbPath);
        using var secondStore = OpenStore(DbPath);
        var secondGetterId = ResolveSymbolId(secondSnapshot, "global::TestProject.Lone.Value.get");
        Assert.Equal(getterId, secondGetterId);
        var secondIds = CollectPages(secondStore, secondSnapshot, "Method", out var secondLastPage);
        Assert.Equal(new[] { entryId }, secondIds);
        Assert.Equal(firstTotal, secondLastPage.CandidateCount);
        Assert.Equal(firstDead - 1, secondLastPage.DeadCount);
        Assert.Equal(0, secondLastPage.UncertainCount);
        Assert.DoesNotContain(secondIds, id => id == setterId);

        var secondPropertyPage = secondStore.GetDeadCandidatesPage(secondSnapshot, null, null, "Property", false, false, false, 200, null);
        Assert.Equal(1, secondPropertyPage.CandidateCount);
        Assert.DoesNotContain(secondPropertyPage.Candidates, candidate => candidate.SymbolId == propertyId);
    }

    [Fact]
    public async Task ReflectionReachesEveryAccessor()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Holder.cs"] = """
                namespace TestProject;
                internal class Holder
                {
                    internal int Weak { get; set; }
                    internal int Strong { get; set; }
                    internal void Run() { }
                }
                internal static class Entry
                {
                    internal static void Go() => new Holder().Run();
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        var runId = ResolveSymbolId(snapshot, "global::TestProject.Holder.Run");
        var weakId = ResolveSymbolId(snapshot, "global::TestProject.Holder.Weak");
        var strongId = ResolveSymbolId(snapshot, "global::TestProject.Holder.Strong");
        store.SaveEdges(snapshot,
        [
            Inject("name://injected/candidate", weakId, nameof(EdgeKind.ReflectionNameCandidate), Provenance.NameCandidate),
            Inject(runId, strongId, nameof(EdgeKind.ReflectionMemberRef), Provenance.CompilerProved)
        ]);

        var page = store.GetDeadCandidatesPage(snapshot, null, null, "Method", false, false, false, 200, null);
        var getWeak = Assert.Single(page.Candidates, candidate => candidate.SymbolId.Contains("get_Weak", StringComparison.Ordinal));
        Assert.Equal(DeadCandidateStatus.UncertainDead, getWeak.Status);
        Assert.Equal(DeadCandidateReason.NameCandidate, getWeak.Reason);
        Assert.Single(getWeak.Uncertainties);

        var setWeak = Assert.Single(page.Candidates, candidate => candidate.SymbolId.Contains("set_Weak", StringComparison.Ordinal));
        Assert.Equal(DeadCandidateStatus.UncertainDead, setWeak.Status);
        Assert.Equal(DeadCandidateReason.NameCandidate, setWeak.Reason);
        Assert.Single(setWeak.Uncertainties);
        Assert.Equal(1, setWeak.IncomingEdgeSummary.LiveWeak);
        Assert.Equal(1, setWeak.IncomingEdgeSummary.KindBreakdown[nameof(EdgeKind.ReflectionNameCandidate)]);

        Assert.DoesNotContain(page.Candidates, candidate => candidate.SymbolId.Contains("get_Strong", StringComparison.Ordinal));
        Assert.DoesNotContain(page.Candidates, candidate => candidate.SymbolId.Contains("set_Strong", StringComparison.Ordinal));
        Assert.Equal(6, page.CandidateCount);
        Assert.Equal(1, page.DeadCount);
        Assert.Equal(2, page.UncertainCount);
        Assert.Equal(0, page.UnresolvedCount);

        var propertyPage = store.GetDeadCandidatesPage(snapshot, null, null, "Property", false, false, false, 200, null);
        var weakProperty = Assert.Single(propertyPage.Candidates, candidate => candidate.SymbolId == weakId);
        Assert.Equal(DeadCandidateStatus.UncertainDead, weakProperty.Status);
        Assert.Equal(DeadCandidateReason.NameCandidate, weakProperty.Reason);
        Assert.DoesNotContain(propertyPage.Candidates, candidate => candidate.SymbolId == strongId);
        Assert.Equal(2, propertyPage.CandidateCount);

        var reachability = new ImpactReachability(store, snapshot);
        var strongGet = ResolveSymbolId(snapshot, "global::TestProject.Holder.Strong.get");
        var strongSet = ResolveSymbolId(snapshot, "global::TestProject.Holder.Strong.set");
        var fromGet = reachability.Trace(strongGet, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.Contains(fromGet.Symbols, symbol => symbol.SymbolId == runId && symbol.Depth == 1);
        var fromSet = reachability.Trace(strongSet, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.Contains(fromSet.Symbols, symbol => symbol.SymbolId == runId && symbol.Depth == 1);
        var fromProperty = reachability.Trace(strongId, ImpactDirection.Upstream, 1, ImpactReachability.DefaultTraversalKinds);
        Assert.Contains(fromProperty.Symbols, symbol => symbol.SymbolId == runId && symbol.Depth == 1);
    }

    [Fact]
    public async Task UnrelatedLivenessIsStable()
    {
        CreateProject("TestProject", new Dictionary<string, string>
        {
            ["Controls.cs"] = """
                namespace TestProject;
                internal static class Entry
                {
                    internal static void Go()
                    {
                        Control.Used();
                        Outer.Touch();
                        new Events().Subscribe();
                        new Events().Unsubscribe();
                    }
                    internal static void Recursive(int n) { if (n > 0) Recursive(n - 1); }
                    internal static void Unused() { }
                }
                internal static class Control
                {
                    internal static void Used() { }
                    internal static void Unused() { }
                }
                internal class Events
                {
                    internal event System.EventHandler? Ev { add { } remove { } }
                    internal event System.EventHandler? EvRead { add { } remove { } }
                    internal void Subscribe() { }
                    internal void Unsubscribe() { }
                }
                internal class Holder
                {
                    internal int SelfProp { get; set; }
                    internal int WeakProp { get; set; }
                    internal int StrongProp { get; set; }
                    internal int WeakReadProp { get; set; }
                }
                internal class Outer
                {
                    internal static void Touch() => Inner.Work();
                    internal class Inner
                    {
                        internal static void Work() { }
                    }
                }
                internal class BaseVirt
                {
                    internal virtual void Run() { }
                }
                internal class DerivedVirt : BaseVirt
                {
                    internal override void Run() { }
                }
                public class PublicControl
                {
                    public static void UnusedPublic() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);

        string[] methodIds;
        using (var store = OpenStore(DbPath))
        {
            string R(string name) => ResolveSymbolId(snapshot, $"global::TestProject.{name}");
            var getSelf = R("Holder.SelfProp.get");
            var selfProp = R("Holder.SelfProp");
            var weakProp = R("Holder.WeakProp");
            var strongProp = R("Holder.StrongProp");
            var weakReadProp = R("Holder.WeakReadProp");
            var ev = R("Events.Ev");
            var evRead = R("Events.EvRead");
            store.SaveEdges(snapshot,
            [
                Inject("route://injected/writes", ev, nameof(EdgeKind.Writes), Provenance.CompilerProved),
                Inject("route://injected/reads", evRead, nameof(EdgeKind.Reads), Provenance.CompilerProved),
                Inject(getSelf, selfProp, nameof(EdgeKind.Writes), Provenance.CompilerProved),
                Inject("name://injected/candidate", weakProp, nameof(EdgeKind.ReflectionNameCandidate), Provenance.NameCandidate),
                Inject("name://injected/member", strongProp, nameof(EdgeKind.ReflectionMemberRef), Provenance.CompilerProved),
                Inject("route://injected/weak-read", weakReadProp, nameof(EdgeKind.Reads), Provenance.Possible)
            ]);

            var page = store.GetDeadCandidatesPage(snapshot, null, null, "Method", false, false, false, 200, null);
            methodIds = [.. page.Candidates.Select(candidate => candidate.SymbolId)];

            void Expect(string id, string status, string reason)
            {
                var entry = Assert.Single(page.Candidates, candidate => candidate.SymbolId == id);
                Assert.Equal(status, entry.Status);
                Assert.Equal(reason, entry.Reason);
            }

            void ExpectAbsent(string id) =>
                Assert.DoesNotContain(page.Candidates, candidate => candidate.SymbolId == id);

            Expect(R("Entry.Go"), DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
            Expect(R("Entry.Recursive"), DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
            Expect(R("Entry.Unused"), DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
            Expect(R("Control.Unused"), DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
            Expect(R("Holder.SelfProp.get"), DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
            Expect(R("Holder.SelfProp.set"), DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
            Expect(R("Holder.WeakReadProp.set"), DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
            Expect(R("Events.EvRead.add"), DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
            Expect(R("Events.EvRead.remove"), DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
            Expect(R("BaseVirt.Run"), DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
            Expect(R("Holder.WeakProp.get"), DeadCandidateStatus.UncertainDead, DeadCandidateReason.NameCandidate);
            Expect(R("Holder.WeakProp.set"), DeadCandidateStatus.UncertainDead, DeadCandidateReason.NameCandidate);
            var weakReadGet = Assert.Single(page.Candidates, candidate => candidate.SymbolId == R("Holder.WeakReadProp.get"));
            Assert.Equal(DeadCandidateStatus.UncertainDead, weakReadGet.Status);
            Assert.Equal(DeadCandidateReason.PossibleDispatch, weakReadGet.Reason);
            Assert.Single(weakReadGet.Uncertainties);
            Assert.Equal(1, weakReadGet.IncomingEdgeSummary.LiveWeak);
            Assert.Equal(1, weakReadGet.IncomingEdgeSummary.KindBreakdown[nameof(EdgeKind.Reads)]);

            ExpectAbsent(R("Control.Used"));
            ExpectAbsent(R("Events.Subscribe"));
            ExpectAbsent(R("Events.Unsubscribe"));
            ExpectAbsent(R("Events.Ev.add"));
            ExpectAbsent(R("Events.Ev.remove"));
            ExpectAbsent(R("Holder.StrongProp.get"));
            ExpectAbsent(R("Holder.StrongProp.set"));
            ExpectAbsent(R("Outer.Touch"));
            ExpectAbsent(R("Outer.Inner.Work"));
            ExpectAbsent(R("DerivedVirt.Run"));
            ExpectAbsent(R("PublicControl.UnusedPublic"));
            Assert.Equal(24, page.CandidateCount);
            Assert.Equal(10, page.DeadCount);
            Assert.Equal(3, page.UncertainCount);
            Assert.Equal(0, page.UnresolvedCount);
            Assert.Equal(13, page.Candidates.Count);

            var publicPage = store.GetDeadCandidatesPage(snapshot, null, null, "Method", true, false, false, 200, null);
            var publicEntry = Assert.Single(publicPage.Candidates, candidate => candidate.SymbolId == R("PublicControl.UnusedPublic"));
            Assert.Equal(DeadCandidateStatus.UncertainDead, publicEntry.Status);
            Assert.Equal(DeadCandidateReason.PublicSurface, publicEntry.Reason);
            Assert.Single(publicEntry.Uncertainties);
            Assert.Equal(24, publicPage.CandidateCount);
            Assert.Equal(10, publicPage.DeadCount);
            Assert.Equal(4, publicPage.UncertainCount);

            var propertyPage = store.GetDeadCandidatesPage(snapshot, null, null, "Property", false, false, false, 200, null);
            var selfProperty = Assert.Single(propertyPage.Candidates, candidate => candidate.SymbolId == selfProp);
            Assert.Equal(DeadCandidateStatus.ProvedDead, selfProperty.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, selfProperty.Reason);
            Assert.Empty(selfProperty.IncomingEdgeSummary.KindBreakdown);
            var weakProperty = Assert.Single(propertyPage.Candidates, candidate => candidate.SymbolId == weakProp);
            Assert.Equal(DeadCandidateStatus.UncertainDead, weakProperty.Status);
            Assert.Equal(DeadCandidateReason.NameCandidate, weakProperty.Reason);
            var weakReadProperty = Assert.Single(propertyPage.Candidates, candidate => candidate.SymbolId == weakReadProp);
            Assert.Equal(DeadCandidateStatus.UncertainDead, weakReadProperty.Status);
            Assert.Equal(DeadCandidateReason.PossibleDispatch, weakReadProperty.Reason);
            Assert.DoesNotContain(propertyPage.Candidates, candidate => candidate.SymbolId == strongProp);
            Assert.Equal(4, propertyPage.CandidateCount);
            Assert.Equal(1, propertyPage.DeadCount);
            Assert.Equal(2, propertyPage.UncertainCount);

            var eventPage = store.GetDeadCandidatesPage(snapshot, null, null, "Event", false, false, false, 200, null);
            Assert.Equal(2, eventPage.CandidateCount);
            Assert.Empty(eventPage.Candidates);

            var typePage = store.GetDeadCandidatesPage(snapshot, null, null, "Type", false, false, false, 200, null);
            var entryType = Assert.Single(typePage.Candidates, candidate => candidate.SymbolId == R("Entry"));
            Assert.Equal(DeadCandidateStatus.ProvedDead, entryType.Status);
            Assert.Equal(DeadCandidateReason.NoIncomingLiveEdges, entryType.Reason);
            Assert.DoesNotContain(typePage.Candidates, candidate => candidate.SymbolId == R("Control"));
            Assert.DoesNotContain(typePage.Candidates, candidate => candidate.SymbolId == R("Events"));
            Assert.DoesNotContain(typePage.Candidates, candidate => candidate.SymbolId == R("Holder"));
            Assert.DoesNotContain(typePage.Candidates, candidate => candidate.SymbolId == R("Outer"));
            Assert.DoesNotContain(typePage.Candidates, candidate => candidate.SymbolId == R("Outer.Inner"));
            Assert.DoesNotContain(typePage.Candidates, candidate => candidate.SymbolId == R("BaseVirt"));
            Assert.DoesNotContain(typePage.Candidates, candidate => candidate.SymbolId == R("DerivedVirt"));
            Assert.DoesNotContain(typePage.Candidates, candidate => candidate.SymbolId == R("PublicControl"));
            Assert.Equal(9, typePage.CandidateCount);
            Assert.Equal(1, typePage.DeadCount);
            Assert.Equal(0, typePage.UncertainCount);
        }

        string[] TransportIds(string json)
        {
            if (json.StartsWith("dead_candidates ", StringComparison.Ordinal))
                return [.. McpReplyReader.ReadDeadCandidates(json).Candidates.Select(c => c.SymbolId)];
            using var document = JsonDocument.Parse(json);
            return [.. document.RootElement.GetProperty("candidates").EnumerateArray()
                .Select(candidate => McpReplyReader.CompactId(candidate.GetProperty("symbol_id").GetString()!))];
        }

        var cliResult = CapturingOutputSink.Capture(sink => DeadCandidatesHandler.Run([
            "--mode=dead-candidates",
            "--output=json",
            "--kind=Method",
            "--limit=200",
            $"--output-dir={TestDir}"
        ], sink));
        Assert.Null(cliResult.Failure);
        Assert.Equal(methodIds.Select(McpReplyReader.CompactId).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            TransportIds(cliResult.Stdout).OrderBy(id => id, StringComparer.Ordinal).ToArray());

        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        var tool = new DeadCandidatesTool(session);
        var mcpJson = McpToolText.Of(tool.LurpDeadCandidates(limit: 200, kind: "Method"));
        Assert.Equal(methodIds.Select(McpReplyReader.CompactId).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            TransportIds(mcpJson).OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }
}
