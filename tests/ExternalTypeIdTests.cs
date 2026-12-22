using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class ExternalTypeIdTests : IntegrationTestBase
{
    private const string DisposableNode = "T:System.IDisposable|external";
    private const string WorkerSource = "public class Worker : System.IDisposable { public void Dispose() { } }";

    private async Task<string> IndexAsync(string source, string[]? packages = null)
    {
        CreateProject("Q", new Dictionary<string, string> { ["Q.cs"] = source }, packages);
        if (packages != null)
            RestoreSolution();
        return await RunFullIndexAsync(DbPath);
    }

    private List<(string Source, string Target)> Edges(string snapshot, EdgeKind kind)
    {
        using var store = OpenStore(DbPath);
        return store.GetEdgesByKind(snapshot, kind.ToString())
            .Select(static edge => (edge.SourceSymbolId, edge.TargetSymbolId))
            .ToList();
    }

    [Fact]
    public async Task ConstraintOnExternalInterface_KeepsDispatch()
    {
        var snapshot = await IndexAsync("""
            namespace Q;
            public interface IFoo { void Foo(); }
            public class Impl : IFoo, System.IDisposable
            {
                public void Foo() { }
                public void Dispose() { }
            }
            public class User
            {
                public void Generic<T>(T x) where T : IFoo, System.IDisposable => x.Foo();
            }
            """);
        using var store = OpenStore(DbPath);
        var symbols = store.GetEdges(snapshot).SelectMany(static edge => new[] { edge.SourceSymbolId, edge.TargetSymbolId })
            .Distinct(StringComparer.Ordinal).ToList();
        var generic = Assert.Single(symbols, static id => id.StartsWith("M:Q.User.Generic``1(", StringComparison.Ordinal));
        var foo = Assert.Single(symbols, static id => id.StartsWith("M:Q.Impl.Foo|", StringComparison.Ordinal));

        var reachability = new ImpactReachability(store, snapshot);
        var downstream = reachability.Trace(generic, ImpactDirection.Downstream, 4, ImpactReachability.DefaultTraversalKinds);
        var upstream = reachability.Trace(foo, ImpactDirection.Upstream, 4, ImpactReachability.DefaultTraversalKinds);

        Assert.Multiple(
            () => Assert.Contains(foo, downstream.Symbols.Select(static symbol => symbol.SymbolId)),
            () => Assert.Contains(generic, upstream.Symbols.Select(static symbol => symbol.SymbolId)));
    }

    [Fact]
    public async Task RegistrationOfExternalService_KeepsServiceEdge()
    {
        var snapshot = await IndexAsync($$"""
            using Microsoft.Extensions.DependencyInjection;
            namespace Q;
            {{WorkerSource}}
            public static class Registration
            {
                public static void Configure(IServiceCollection services) => services.AddSingleton<System.IDisposable, Worker>();
            }
            """, ["Scrutor@4.2.2"]);

        Assert.Single(Edges(snapshot, EdgeKind.Registers),
            static edge => edge.Source == DisposableNode && SymbolId.DocCommentIdOf(edge.Target) == "T:Q.Worker");
    }

    [Fact]
    public async Task ScanRegistersExternalInterface()
    {
        var snapshot = await IndexAsync($$"""
            using Microsoft.Extensions.DependencyInjection;
            using Scrutor;
            namespace Q;
            {{WorkerSource}}
            public static class Registration
            {
                public static void Configure(IServiceCollection services) =>
                    services.Scan(scan => scan.FromAssemblyOf<Worker>().AddClasses().AsImplementedInterfaces());
            }
            """, ["Scrutor@4.2.2"]);

        Assert.Single(Edges(snapshot, EdgeKind.Registers),
            static edge => edge.Source == DisposableNode && SymbolId.DocCommentIdOf(edge.Target) == "T:Q.Worker");
    }

    [Fact]
    public async Task ReturnAndTypeOfExternalInterface_AreStored()
    {
        var snapshot = await IndexAsync("""
            namespace Q;
            public class Res : System.IDisposable { public void Dispose() { } }
            public class User
            {
                public System.IDisposable Make() => new Res();
                public string Name() => typeof(System.IDisposable).Name;
            }
            """);

        Assert.Multiple(
            () => Assert.Equal([("M:Q.User.Make", DisposableNode)], ToExternalDisposable(snapshot, EdgeKind.Returns)),
            () => Assert.Equal([("M:Q.User.Name", DisposableNode)], ToExternalDisposable(snapshot, EdgeKind.ReflectionTypeRef)));
    }

    private List<(string Source, string Target)> ToExternalDisposable(string snapshot, EdgeKind kind) =>
        Edges(snapshot, kind)
            .Where(static edge => SymbolId.DocCommentIdOf(edge.Target) == "T:System.IDisposable")
            .Select(static edge => (SymbolId.DocCommentIdOf(edge.Source), edge.Target))
            .ToList();

    [Fact]
    public async Task UnimplementedExternalType_IsNotStored()
    {
        var snapshot = await IndexAsync("""
            namespace Q;
            public class User { public System.Text.StringBuilder Make() => new(); }
            """);
        using var store = OpenStore(DbPath);

        Assert.DoesNotContain(store.GetEdges(snapshot), static edge =>
            edge.SourceSymbolId.StartsWith("T:System.Text.StringBuilder|", StringComparison.Ordinal) ||
            edge.TargetSymbolId.StartsWith("T:System.Text.StringBuilder|", StringComparison.Ordinal));
    }
}
