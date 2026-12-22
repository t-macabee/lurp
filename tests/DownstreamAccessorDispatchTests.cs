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
}
