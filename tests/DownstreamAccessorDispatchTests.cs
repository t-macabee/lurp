using System.Text.Json;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class DownstreamAccessorDispatchTests : QueryFixture
{
    private static readonly Dictionary<string, string> Sources = new()
    {
        ["Downstream.cs"] = """
            namespace Q;
            public class Shape
            {
                public virtual int Value { get => 1; set { } }
            }
            public class Square : Shape
            {
                public override int Value { get => OnGetSquare(); set => OnSetSquare(value); }
                private static int OnGetSquare() => 2;
                private static void OnSetSquare(int value) { }
            }
            public interface ISized { int Size { get; set; } }
            public class Box : ISized
            {
                public int Size { get => OnGetBox(); set => OnSetBox(value); }
                private static int OnGetBox() => 3;
                private static void OnSetBox(int value) { }
            }
            public interface IBell { event System.Action Rung; }
            public class Bell : IBell
            {
                public event System.Action Rung { add => OnAdd(); remove => OnRemove(); }
                private static void OnAdd() { }
                private static void OnRemove() { }
            }
            public class User
            {
                public int R(Shape s) => s.Value;
                public void W(Shape s) => s.Value = 42;
                public void Compound(Shape s) => s.Value++;
                public int ReadSize(ISized s) => s.Size;
                public void WriteSize(ISized s) => s.Size = 1;
                public void Subscribe(IBell b, System.Action a) => b.Rung += a;
            }
            """
    };

    private static ImpactReachedSymbol? Find(ImpactReachabilityResult trace, string symbolId) =>
        trace.Symbols.SingleOrDefault(symbol => symbol.SymbolId == symbolId);

    private static void AssertReaches(ImpactReachabilityResult trace, string symbolId, int depth)
    {
        var symbol = Find(trace, symbolId);
        Assert.True(symbol != null, $"{symbolId} is not reached");
        Assert.Equal(depth, symbol.Depth);
        Assert.Equal(1L, symbol.ShortestPathCount);
    }

    [Theory]
    [InlineData("User.R", "Square.Value", "Square.OnGetSquare", "Square.OnSetSquare", 2)]
    [InlineData("User.W", "Square.Value", "Square.OnSetSquare", "Square.OnGetSquare", 2)]
    [InlineData("User.ReadSize", "Box.Size", "Box.OnGetBox", "Box.OnSetBox", 2)]
    [InlineData("User.WriteSize", "Box.Size", "Box.OnSetBox", "Box.OnGetBox", 2)]
    [InlineData("Shape.Value.get", "Square.Value", "Square.OnGetSquare", "Square.OnSetSquare", 1)]
    [InlineData("Shape.Value.set", "Square.Value", "Square.OnSetSquare", "Square.OnGetSquare", 1)]
    [InlineData("ISized.Size.get", "Box.Size", "Box.OnGetBox", "Box.OnSetBox", 1)]
    [InlineData("ISized.Size.set", "Box.Size", "Box.OnSetBox", "Box.OnGetBox", 1)]
    public async Task ImpactDownstream_ReachesImplementingAccessorBodyOfSameRole(
        string anchor, string implementation, string reached, string notReached, int implementationDepth)
    {
        var snapshot = await IndexFullAsync(ProjectName, Sources);
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var trace = new ImpactReachability(store, snapshot)
            .Trace(R(anchor), ImpactDirection.Downstream, 4, ImpactReachability.DefaultTraversalKinds);

        AssertReaches(trace, R(implementation), implementationDepth);
        AssertReaches(trace, R(reached), implementationDepth + 1);
        Assert.Null(Find(trace, R(notReached)));
    }

    [Theory]
    [InlineData("Shape.Value", "Square.Value", "Square.OnGetSquare", "Square.OnSetSquare")]
    [InlineData("ISized.Size", "Box.Size", "Box.OnGetBox", "Box.OnSetBox")]
    public async Task ImpactDownstreamOfProperty_ReachesBothImplementingAccessorsOnce(
        string anchor, string implementation, string getBody, string setBody)
    {
        var snapshot = await IndexFullAsync(ProjectName, Sources);
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var trace = new ImpactReachability(store, snapshot)
            .Trace(R(anchor), ImpactDirection.Downstream, 4, ImpactReachability.DefaultTraversalKinds);

        AssertReaches(trace, R(implementation), 1);
        AssertReaches(trace, R(getBody), 2);
        AssertReaches(trace, R(setBody), 2);
    }

    [Fact]
    public async Task ImpactDownstreamThroughEventSubscription_ReachesImplementingAccessors()
    {
        var snapshot = await IndexFullAsync(ProjectName, Sources);
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var trace = new ImpactReachability(store, snapshot)
            .Trace(R("User.Subscribe"), ImpactDirection.Downstream, 4, ImpactReachability.DefaultTraversalKinds);

        AssertReaches(trace, R("Bell.OnAdd"), 3);
        AssertReaches(trace, R("Bell.OnRemove"), 3);
    }

    [Fact]
    public async Task ImpactDownstreamWitnessThroughDispatch_StartsWithTheMatchingAccess()
    {
        var snapshot = await IndexFullAsync(ProjectName, Sources);
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var trace = new ImpactReachability(store, snapshot)
            .Trace(R("User.Compound"), ImpactDirection.Downstream, 4, ImpactReachability.DefaultTraversalKinds);

        Assert.Equal(
            [nameof(EdgeKind.Reads), nameof(EdgeKind.MayDispatchTo), nameof(EdgeKind.Calls)],
            trace.WitnessPath(R("Square.OnGetSquare")).Select(static hop => hop.EdgeKind));
        Assert.Equal(
            [nameof(EdgeKind.Writes), nameof(EdgeKind.MayDispatchTo), nameof(EdgeKind.Calls)],
            trace.WitnessPath(R("Square.OnSetSquare")).Select(static hop => hop.EdgeKind));
    }

    [Theory]
    [InlineData("Shape.Value.get", "Square.Value", "Shape.Value")]
    [InlineData("ISized.Size.set", "Box.Size", "ISized.Size")]
    public async Task QueryOutgoingOnAccessor_ReportsThePropertyImplementation(
        string anchor, string implementation, string property)
    {
        var snapshot = await IndexFullAsync(ProjectName, Sources);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var raw = await QueryRawAsync($"--symbol={R(anchor)}", "--direction=outgoing");

        Assert.Null(raw.Failure);
        using var document = JsonDocument.Parse(raw.Stdout);
        var row = Assert.Single(document.RootElement.GetProperty("rows").EnumerateArray(),
            row => row.GetProperty("symbol").GetProperty("symbol_id").GetString() == R(implementation));
        Assert.Equal(R(property), row.GetProperty("relationship_source_id").GetString());
        Assert.Equal(nameof(EdgeKind.MayDispatchTo), row.GetProperty("relation").GetString());
    }

    private static readonly Dictionary<string, string> WrapperSources = new()
    {
        ["Wrapper.cs"] = """
            namespace Q;
            public static class B
            {
                public static int ShapeGet() => 1;
                public static void ShapeSet() { }
                public static int MidGet() => 2;
                public static int LeafGet() => 3;
                public static void LeafSet() { }
                public static int BoxGet() => 4;
                public static void BoxSet() { }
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
            public interface ISized { int Size { get; set; } }
            public class Relay : ISized
            {
                private readonly Shape _s = new Shape();
                public int Size { get => _s.Value; set => _s.Value = value; }
            }
            public interface IRo { int Size { get; } }
            public class Box : IRo
            {
                public int Size { get => B.BoxGet(); set => B.BoxSet(); }
            }
            public class User
            {
                public void BothSize(ISized s) => s.Size++;
                public void WriteMid(Mid m) => m.Value = 1;
            }
            """
    };

    private async Task WithWrapperTraceAsync(string anchor, int maxDepth,
        Action<ImpactReachabilityResult, Func<string, string>> check)
    {
        var snapshot = await IndexFullAsync(ProjectName, WrapperSources);
        using var store = OpenStore(DbPath);
        string R(string name) => ResolveSymbolId(snapshot, $"global::Q.{name}");

        var trace = new ImpactReachability(store, snapshot)
            .Trace(R(anchor), ImpactDirection.Downstream, maxDepth, ImpactReachability.DefaultTraversalKinds);
        check(trace, R);

        var stored = store.GetEdges(snapshot)
            .Select(static edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)).ToHashSet();
        foreach (var symbol in trace.Symbols)
            foreach (var edge in trace.WitnessEdges(symbol.SymbolId))
                Assert.Contains((edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind), stored);
    }

    private static void AssertDepth(ImpactReachabilityResult trace, string symbolId, int depth)
    {
        var symbol = Find(trace, symbolId);
        Assert.True(symbol != null, $"{symbolId} is not reached");
        Assert.Equal(depth, symbol.Depth);
    }

    [Fact]
    public Task WrapperProperty_KeepsBothAccessorPaths() =>
        WithWrapperTraceAsync("User.BothSize", 6, static (trace, R) =>
        {
            AssertDepth(trace, R("B.ShapeGet"), 4);
            AssertDepth(trace, R("B.ShapeSet"), 4);
            AssertDepth(trace, R("B.LeafGet"), 5);
            AssertDepth(trace, R("B.LeafSet"), 5);
            Assert.Equal(
                [nameof(EdgeKind.Writes), nameof(EdgeKind.MayDispatchTo), nameof(EdgeKind.Writes),
                    nameof(EdgeKind.MayDispatchTo), nameof(EdgeKind.Calls)],
                trace.WitnessPath(R("B.LeafSet")).Select(static hop => hop.EdgeKind));
        });

    [Fact]
    public Task WrapperPropertyAnchor_KeepsBothAccessorPaths() =>
        WithWrapperTraceAsync("ISized.Size", 6, static (trace, R) =>
        {
            AssertDepth(trace, R("B.LeafGet"), 4);
            AssertDepth(trace, R("B.LeafSet"), 4);
        });

    [Fact]
    public Task GetterOnlyInterfaceProperty_DoesNotReachSetter() =>
        WithWrapperTraceAsync("IRo.Size", 6, static (trace, R) =>
        {
            AssertDepth(trace, R("B.BoxGet"), 2);
            Assert.Null(Find(trace, R("B.BoxSet")));
        });

    [Theory]
    [InlineData("User.WriteMid", 3)]
    [InlineData("Mid.Value", 2)]
    public Task WriteThroughGetterOnlyOverride_ReachesTheOverridingSetter(string anchor, int depth) =>
        WithWrapperTraceAsync(anchor, 6, (trace, R) => AssertDepth(trace, R("B.LeafSet"), depth));
}
