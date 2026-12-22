using System.Text.Json;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class UpstreamAccessorRoleTests : QueryFixture
{
    private static readonly Dictionary<string, string> ShapeSources = new()
    {
        ["Shape.cs"] = """
            namespace Q;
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
            """
    };

    private static int DepthOf(ImpactReachabilityResult trace, string symbolId) =>
        trace.Symbols.Single(symbol => symbol.SymbolId == symbolId).Depth;

    private static void AssertEveryHopIsStored(ImpactReachabilityResult trace, IEnumerable<EdgeRecord> stored)
    {
        var keys = stored.Select(static edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)).ToHashSet();
        foreach (var symbol in trace.Symbols)
            foreach (var edge in trace.WitnessEdges(symbol.SymbolId))
                Assert.True(keys.Contains((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)),
                    $"{edge.SourceSymbolId} -{edge.Kind}-> {edge.TargetSymbolId} is not a stored edge");
    }

    [Fact]
    public async Task ImpactUpstreamOfOverrideGetter_ReachesReadersThroughBase()
    {
        var snapshot = await IndexFullAsync(ProjectName, ShapeSources);
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var trace = new ImpactReachability(store, snapshot)
            .Trace(R("Square.Value.get"), ImpactDirection.Upstream, 3, ImpactReachability.DefaultTraversalKinds);

        Assert.Equal(1, DepthOf(trace, R("Shape.Value")));
        Assert.Equal(2, DepthOf(trace, R("ShapeUser.R")));
        Assert.Equal(2, DepthOf(trace, R("ShapeUser.Compound")));
        Assert.DoesNotContain(trace.Symbols, symbol => symbol.SymbolId == R("ShapeUser.W"));
        AssertEveryHopIsStored(trace, store.GetEdges(snapshot));
    }

    [Fact]
    public async Task ImpactUpstreamOfOverrideSetter_ReachesWritersThroughBase()
    {
        var snapshot = await IndexFullAsync(ProjectName, ShapeSources);
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var trace = new ImpactReachability(store, snapshot)
            .Trace(R("Square.Value.set"), ImpactDirection.Upstream, 3, ImpactReachability.DefaultTraversalKinds);

        Assert.Equal(1, DepthOf(trace, R("Shape.Value")));
        Assert.Equal(2, DepthOf(trace, R("ShapeUser.W")));
        Assert.Equal(2, DepthOf(trace, R("ShapeUser.Compound")));
        Assert.DoesNotContain(trace.Symbols, symbol => symbol.SymbolId == R("ShapeUser.R"));
        AssertEveryHopIsStored(trace, store.GetEdges(snapshot));
    }

    [Fact]
    public async Task QueryIncomingOnAccessor_ReachesCallersThroughBase()
    {
        var snapshot = await IndexFullAsync(ProjectName, ShapeSources);
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var walk = new ReachabilityWalk(new TraversalGraph(store, store, snapshot), R("Square.Value.get"),
            ImpactDirection.Upstream, ContextUpstreamProjection.TierKinds, null, ReachabilityWalk.Policy.CallerTier,
            CancellationToken.None);
        walk.AdvanceTo(3);

        Assert.Contains(R("ShapeUser.R"), walk.Coverage.Keys);
        Assert.Contains(R("ShapeUser.Compound"), walk.Coverage.Keys);
        Assert.DoesNotContain(R("ShapeUser.W"), walk.Coverage.Keys);
    }

    [Fact]
    public async Task QueryIncomingOnProperty_HasNoDuplicateRows()
    {
        var snapshot = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Property.cs"] = string.Join('\n',
                "namespace Q;",
                "public class Base { public virtual int P { get; set; } }",
                "public class Derived : Base { public override int P { get; set; } }",
                "public class Caller",
                "{",
                "    public int Read(Derived d) => d.P;",
                "    public void Write(Derived d) => d.P = 1;",
                "}",
                "")
        });
        var anchor = ResolveSymbolId(snapshot, "global::Q.Derived.P");
        var baseProperty = ResolveSymbolId(snapshot, "global::Q.Base.P");
        var baseGet = ResolveSymbolId(snapshot, "global::Q.Base.P.get");
        var baseSet = ResolveSymbolId(snapshot, "global::Q.Base.P.set");

        var rows = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var args = new List<string> { $"--symbol={anchor}", "--direction=incoming", "--limit=1" };
            if (cursor != null)
                args.Add($"--cursor={cursor}");
            var raw = await QueryRawAsync([.. args]);
            Assert.Null(raw.Failure);
            using var document = JsonDocument.Parse(raw.Stdout);
            var root = document.RootElement;
            rows.AddRange(root.GetProperty("rows").EnumerateArray().Select(static row => row.Clone()));
            var next = root.GetProperty("page").GetProperty("next_cursor");
            cursor = next.ValueKind == JsonValueKind.Null ? null : next.GetString();
            Assert.True(rows.Count <= 100, "cursor does not advance");
        } while (cursor != null);

        var keys = rows.Select(static row => string.Join('\u001f',
            row.GetProperty("direction").GetString()!,
            row.GetProperty("dispatch_route").GetString()!,
            row.GetProperty("relation").GetString()!,
            row.GetProperty("symbol").GetProperty("symbol_id").GetString()!,
            row.GetProperty("relationship_source_id").GetString()!,
            row.GetProperty("relationship_target_id").GetString()!)).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());

        var viaOverride = rows.Where(static row => row.GetProperty("dispatch_route").GetString() == "via_override").ToList();
        Assert.NotEmpty(viaOverride);
        Assert.All(viaOverride, row => Assert.Equal(baseProperty, row.GetProperty("relationship_source_id").GetString()));
        Assert.DoesNotContain(rows, row => row.GetProperty("relationship_source_id").GetString() is { } source &&
                                           (source == baseGet || source == baseSet));
    }

    [Fact]
    public async Task SiblingOverrideKeepsRole()
    {
        var snapshot = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Siblings.cs"] = """
                namespace Q;
                public class P0 { public virtual int P { get; set; } }
                public class P1 : P0 { public override int P { get; set; } }
                public class P2 : P0 { public override int P { get; set; } }
                public class PCallers
                {
                    public int ReadP0(P0 p) => p.P;
                    public void WriteP0(P0 p) => p.P = 1;
                    public int ReadP2(P2 p) => p.P;
                    public void WriteP2(P2 p) => p.P = 1;
                }
                """
        });
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var trace = new ImpactReachability(store, snapshot)
            .Trace(R("P1.P.get"), ImpactDirection.Upstream, 4, ImpactReachability.DefaultTraversalKinds);

        Assert.Equal(1, DepthOf(trace, R("P0.P")));
        Assert.Equal(2, DepthOf(trace, R("PCallers.ReadP0")));
        Assert.Equal(2, DepthOf(trace, R("P2.P.get")));
        Assert.Equal(3, DepthOf(trace, R("PCallers.ReadP2")));
        Assert.DoesNotContain(trace.Symbols, symbol => symbol.SymbolId == R("PCallers.WriteP0"));
        Assert.DoesNotContain(trace.Symbols, symbol => symbol.SymbolId == R("PCallers.WriteP2"));
        Assert.DoesNotContain(trace.Symbols, symbol => symbol.SymbolId == R("P1.P"));
        AssertEveryHopIsStored(trace, store.GetEdges(snapshot));
    }

    [Fact]
    public async Task InterfaceChainKeepsRole()
    {
        var snapshot = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Chain.cs"] = """
                namespace Q;
                public interface IV { int Value { get; set; } }
                public class Shape : IV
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
                public class IVUser
                {
                    public int Reader(IV v) => v.Value;
                    public void Writer(IV v) => v.Value = 3;
                }
                """
        });
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var trace = new ImpactReachability(store, snapshot)
            .Trace(R("Square.Value.get"), ImpactDirection.Upstream, 4, ImpactReachability.DefaultTraversalKinds);

        Assert.Contains(trace.Symbols, symbol => symbol.SymbolId == R("IVUser.Reader"));
        Assert.DoesNotContain(trace.Symbols, symbol => symbol.SymbolId == R("IVUser.Writer"));
        AssertEveryHopIsStored(trace, store.GetEdges(snapshot));
    }

    [Fact]
    public async Task WriteThroughGetterOnlyOverride_IsUpstreamOfTheOverridingSetter()
    {
        var snapshot = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["GetterOnlyOverride.cs"] = """
                namespace Q;
                public static class B
                {
                    public static int ShapeGet() => 1;
                    public static void ShapeSet() { }
                    public static int MidGet() => 2;
                    public static int LeafGet() => 3;
                    public static void LeafSet() { }
                }
                public class Shape
                {
                    public virtual int Value { get => B.ShapeGet(); set => B.ShapeSet(); }
                }
                public class Mid : Shape
                {
                    public override int Value { get => B.MidGet(); }
                }
                public class Leaf : Mid
                {
                    public override int Value { get => B.LeafGet(); set => B.LeafSet(); }
                }
                public class User
                {
                    public void WriteMid(Mid m) => m.Value = 1;
                    public int ReadMid(Mid m) => m.Value;
                    public int ReadLeaf(Leaf l) => l.Value;
                }
                """
        });
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var trace = new ImpactReachability(store, snapshot)
            .Trace(R("B.LeafSet"), ImpactDirection.Upstream, 6, ImpactReachability.DefaultTraversalKinds);

        Assert.Contains(trace.Symbols, symbol => symbol.SymbolId == R("User.WriteMid"));
        Assert.Equal(3, DepthOf(trace, R("User.WriteMid")));
        Assert.DoesNotContain(trace.Symbols, symbol => symbol.SymbolId == R("User.ReadMid"));
        Assert.DoesNotContain(trace.Symbols, symbol => symbol.SymbolId == R("User.ReadLeaf"));
        AssertEveryHopIsStored(trace, store.GetEdges(snapshot));
    }
}
