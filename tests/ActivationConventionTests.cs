using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Lurp.Tests;

/// <summary>
///     T07 (finding N2b): a library that activates a type argument declares it on the type
///     parameter, with <c>[DynamicallyAccessedMembers]</c> (<c>PublicConstructors</c> or
///     <c>PublicParameterlessConstructor</c>) or a <c>new()</c> constraint. Expected edges follow the
///     edge schema in <c>docs/ARCHITECTURE.md</c>: <c>Constructs</c> targets the type, <c>Calls</c>
///     targets an explicit constructor. Expected constructor sets follow the
///     <c>DynamicallyAccessedMemberTypes</c> contract: <c>PublicConstructors</c> (0x3) includes every
///     public instance constructor, <c>PublicParameterlessConstructor</c> (0x1) only the parameterless one.
/// </summary>
public sealed class ActivationConventionTests : IntegrationTestBase
{
    [Fact]
    public async Task DeclaredActivation_ConstructsTypeAndCallsExplicitConstructors()
    {
        var library = EmitActivationLibrary();
        CreateProject("App", new Dictionary<string, string>
        {
            ["Types.cs"] = """
                           namespace App;

                           internal class Thing(int x) { public int X => x; }

                           internal class Empty { }

                           internal class Pair
                           {
                               public Pair() { }
                               public Pair(int a) { }
                           }

                           internal abstract class Shape { }
                           """,
            ["Boot.cs"] = """
                          using System.Diagnostics.CodeAnalysis;
                          using System.Linq;

                          namespace App;

                          internal static class Boot
                          {
                              internal static void External() => Ext.Activation.Use<Thing>();
                              internal static void NewConstraint() => Ext.Activation.Make<Empty>();
                              internal static void Solution() => LocalActivation.Create<Pair>();
                              internal static void Abstract() => Ext.Activation.Use<Shape>();
                              internal static object NotActivating() => Enumerable.Empty<Thing>();
                          }

                          internal static class LocalActivation
                          {
                              internal static void Create<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] T>() { }
                          }
                          """
        }, metadataReferences: [library]);
        RestoreSolution();

        using var store = OpenStore(DbPath);
        var sink = new CapturingOutputSink();
        var snapshot = await IndexRunner.RunAsync(store, SolutionPath, [], "full", false, sink, false, false, CancellationToken.None);

        var ids = store.GetSymbolIdsInSnapshot(snapshot);
        string Id(string docCommentId) => Assert.Single(ids, id => id.Split('|')[0] == docCommentId);
        var convention = store.GetEdges(snapshot).Where(e => e.Provenance == Provenance.Convention).ToList();
        string[] From(string owner) =>
            [.. convention.Where(e => e.SourceSymbolId == Id(owner)).Select(e => $"{e.Kind} {e.TargetSymbolId}").Order(StringComparer.Ordinal)];
        string[] Expect(params string[] edges) => [.. edges.Order(StringComparer.Ordinal)];

        // PublicConstructors: the type and its explicit (primary) constructor.
        Assert.Equal(Expect($"Constructs {Id("T:App.Thing")}", $"Calls {Id("M:App.Thing.#ctor(System.Int32)")}"),
            From("M:App.Boot.External"));

        // new(): the type; the implicit constructor has no declaration, so no Calls edge.
        Assert.Equal(Expect($"Constructs {Id("T:App.Empty")}"), From("M:App.Boot.NewConstraint"));

        // A solution generic method follows the same rule. PublicParameterlessConstructor: only Pair().
        Assert.Equal(Expect($"Constructs {Id("T:App.Pair")}", $"Calls {Id("M:App.Pair.#ctor")}"),
            From("M:App.Boot.Solution"));

        // An abstract type is not activated; Enumerable.Empty<T> has no activation marker.
        Assert.Empty(From("M:App.Boot.Abstract"));
        Assert.Empty(From("M:App.Boot.NotActivating"));

        var dropLine = Assert.Single(sink.Output.ToString().Split('\n'),
            line => line.Contains("edges_dropped_outside_snapshot_scope:", StringComparison.Ordinal));
        Assert.Contains("other=0", dropLine, StringComparison.Ordinal);

        // Ladder step (9): the strongest incoming edge has convention provenance.
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);
        var candidate = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:App.Thing.#ctor(System.Int32)");
        Assert.Equal((DeadCandidateStatus.UncertainDead, DeadCandidateReason.FrameworkConvention),
            (candidate.Status, candidate.Reason));
        var unactivated = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:App.Pair.#ctor(System.Int32)");
        Assert.Equal(DeadCandidateStatus.ProvedDead, unactivated.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeclaredActivation_TypeParameterMarkerSelectsConstructors(bool passConstructorArgument)
    {
        var call = passConstructorArgument ? "Activator.CreateInstance(typeof(Bar), 1)" : "Activator.CreateInstance(typeof(Bar))";
        CreateProject("App", new Dictionary<string, string>
        {
            ["Activation.cs"] = $$"""
                using System;
                using System.Diagnostics.CodeAnalysis;

                namespace App;
                internal class Bar
                {
                    public Bar() { }
                    public Bar(int value) { }
                    private Bar(string value) { }
                }

                internal class Box<T>
                {
                    public Box() { }
                    public Box(T value) { }
                }

                internal static class Boot
                {
                    internal static object Run() => {{call}};
                    internal static void Local() => Activate(type: (Type)typeof(Box<>));
                    internal static void Unmarked() => Ignore(typeof(Box<>));
                    internal static void Variable(Type type) => Activate(type);
                    internal static void Activate([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type type) { }
                    internal static void Ignore(Type type) { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var convention = store.GetEdges(snapshot).Where(e => e.Provenance == Provenance.Convention).ToList();
        string[] From(string owner) =>
            [.. convention.Where(e => e.SourceSymbolId.Split('|')[0] == owner)
                .Select(e => $"{e.Kind} {e.TargetSymbolId.Split('|')[0]}").Order(StringComparer.Ordinal)];

        string[] expected = passConstructorArgument
            ? ["Calls M:App.Bar.#ctor", "Calls M:App.Bar.#ctor(System.Int32)", "Constructs T:App.Bar"]
            : ["Calls M:App.Bar.#ctor", "Constructs T:App.Bar"];
        Assert.Equal(expected, From("M:App.Boot.Run"));
        Assert.Equal(["Calls M:App.Box`1.#ctor", "Calls M:App.Box`1.#ctor(`0)", "Constructs T:App.Box`1"],
            From("M:App.Boot.Local"));
        Assert.Empty(From("M:App.Boot.Unmarked"));
        Assert.Empty(From("M:App.Boot.Variable(System.Type)"));
    }

    [Fact]
    public async Task DeclaredActivation_TypeArgumentMarkerSelectsOnlyNonPublicConstructors()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Activation.cs"] = """
                using System;
                using System.Diagnostics.CodeAnalysis;

                namespace App;
                internal class Secret
                {
                    private Secret() { }
                    internal Secret(int value) { }
                    public Secret(string value) { }
                }

                internal static class Boot
                {
                    internal static void Run() => Activate(typeof(Secret));
                    internal static void Activate(
                        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.NonPublicConstructors)] Type type) { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var calls = store.GetEdges(snapshot)
            .Where(e => e.SourceSymbolId.Split('|')[0] == "M:App.Boot.Run" && e.Kind == "Calls");
        var constructors = calls.Where(e => e.TargetSymbolId.StartsWith("M:App.Secret.#ctor", StringComparison.Ordinal));

        Assert.All(constructors, e => Assert.Equal(Provenance.Convention, e.Provenance));
        Assert.Equal(["M:App.Secret.#ctor", "M:App.Secret.#ctor(System.Int32)"],
            constructors.Select(e => e.TargetSymbolId.Split('|')[0]).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task DeclaredActivation_TypeOfConstructorIsUncertainDead()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Activation.cs"] = """
                namespace App;
                internal class Bar
                {
                    public Bar() { }
                    public Bar(int value) { }
                }
                internal static class Boot
                {
                    internal static object Run() => System.Activator.CreateInstance(typeof(Bar));
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);
        var candidate = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:App.Bar.#ctor");
        Assert.Equal((DeadCandidateStatus.UncertainDead, DeadCandidateReason.FrameworkConvention),
            (candidate.Status, candidate.Reason));
    }

    [Theory]
    [InlineData("nonPublic: true")]
    [InlineData("BindingFlags.Instance | BindingFlags.NonPublic, null, null, null")]
    [InlineData("BindingFlags.Instance | BindingFlags.NonPublic, null, null, null, null")]
    public async Task DeclaredActivation_ActivatorCoversNonPublicConstructors(string arguments)
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Activation.cs"] = $$"""
                using System;
                using System.Reflection;

                namespace App;
                internal class Secret
                {
                    private Secret() { }
                    internal Secret(int value) { }
                    public Secret(string value) { }
                }
                internal static class Boot
                {
                    internal static object MakeSecret() => Activator.CreateInstance(typeof(Secret), {{arguments}});
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var edges = store.GetEdges(snapshot).Where(e => e.SourceSymbolId.Split('|')[0] == "M:App.Boot.MakeSecret").ToList();
        Assert.DoesNotContain(edges, e => e.Kind == "ReflectionTargetUnknown");
        Assert.Equal(
            ["Calls M:App.Secret.#ctor", "Calls M:App.Secret.#ctor(System.Int32)",
                "Calls M:App.Secret.#ctor(System.String)", "Constructs T:App.Secret"],
            edges.Where(e => e.Provenance == Provenance.Convention)
                .Select(e => $"{e.Kind} {e.TargetSymbolId.Split('|')[0]}").Order(StringComparer.Ordinal).ToArray());

        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);
        var candidate = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == "M:App.Secret.#ctor");
        Assert.Equal((DeadCandidateStatus.UncertainDead, DeadCandidateReason.FrameworkConvention),
            (candidate.Status, candidate.Reason));
    }

    private string EmitActivationLibrary()
    {
        // A NuGet library compiles against the reference assemblies, where System.Runtime declares
        // DynamicallyAccessedMembersAttribute. The fixture project resolves the same assembly.
        var runtimeRoot = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", ".."));
        var packRoot = Path.Combine(runtimeRoot, "packs", "Microsoft.NETCore.App.Ref");
        var targetFramework = $"net{Environment.Version.Major}.0";
        var referencePack = Directory.EnumerateDirectories(packRoot)
            .Select(version => Path.Combine(version, "ref", targetFramework))
            .Where(Directory.Exists)
            .OrderByDescending(path => Version.Parse(Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path))!)))
            .FirstOrDefault();
        Assert.True(referencePack != null, $"No {targetFramework} reference pack under {packRoot}.");
        var references = Directory.EnumerateFiles(referencePack, "*.dll")
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToArray();
        var compilation = CSharpCompilation.Create(
            "Ext",
            [CSharpSyntaxTree.ParseText("""
                using System.Diagnostics.CodeAnalysis;
                namespace Ext;
                public static class Activation
                {
                    public static void Use<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() { }
                    public static void Make<T>() where T : new() { }
                }
                """)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(TestDir, "Ext.dll");
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return path;
    }
}
