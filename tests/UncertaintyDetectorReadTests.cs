using System.Reflection;
using System.Runtime.ExceptionServices;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class UncertaintyDetectorReadTests : IntegrationTestBase
{
    private const string Source = """
                                  using Microsoft.Extensions.DependencyInjection;

                                  namespace TestProject;

                                  public interface IFoo
                                  {
                                      void Work();
                                  }

                                  public class BaseFoo
                                  {
                                      public void Work() { }
                                  }

                                  public class Foo : BaseFoo, IFoo { }

                                  public static class Setup
                                  {
                                      public static void Register(IServiceCollection services) =>
                                          services.AddSingleton<IFoo>(_ => { return new Foo(); });

                                      public static void Use(IFoo foo)
                                      {
                                          foo.Work();
                                          System.Type.GetType("TestProject.Foo");
                                      }
                                  }
                                  """;

    [Fact]
    public async Task OneCapsule_ReadsEachSymbolsEdgesOnce_AndLoadsNoSource()
    {
        CreateProject("TestProject", new Dictionary<string, string> { ["Setup.cs"] = Source },
            frameworkReferences: ["Microsoft.AspNetCore.App"]);
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::TestProject.IFoo");

        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, anchorId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 8000, 2),
            store, store, store);
        capsule.Uncertainties.Clear();
        capsule.SuggestedVerification.Clear();

        var edges = Count<IEdgeStore>(store, out var counter);
        var declarations = Count<IDeclarationStore>(store, out var declarationCounter);
        var graph = new TraversalGraph(edges, declarations, snapshotId, false);
        var bindingRecords = new[]
        {
            new BindingIncompletenessRecord("OtherProject", "src/Other/File.cs",
                BindingIncompletenessReason.CompilerError, 1, "0.0.0")
        };
        var detector = new UncertaintyDetector(graph, declarations, snapshotId, SymbolId.Parse(anchorId), false,
            null, bindingRecords);
        detector.PopulateSuggestedVerification(capsule);
        detector.PopulateUncertainties(capsule, []);

        var scopedCall = Assert.Single(counter.ScopedEvidenceCalls);
        Assert.Equal(anchorId, scopedCall.AnchorId);
        Assert.NotEmpty(scopedCall.Edges);
        Assert.DoesNotContain(scopedCall.Edges, edge => edge.Kind == nameof(EdgeKind.TestedBy));
        Assert.DoesNotContain(counter.PageCalls, call => call.Method == nameof(IEdgeStore.ReadIncomingPage));
        Assert.Contains(counter.PageCalls, call => call.Method == nameof(IEdgeStore.ReadOutgoingPage));
        Assert.All(counter.PageCalls, call => Assert.Equal(call.Owners.Count, call.Owners.Distinct(StringComparer.Ordinal).Count()));
        Assert.All(counter.PageCalls, call => Assert.All(call.Owners, owner => Assert.False(string.IsNullOrEmpty(owner))));
        var duplicatePages = counter.PageCalls
            .GroupBy(call => (call.Method, Owners: string.Join('\u001f', call.Owners), Kinds: call.Kinds == null ? "*" : string.Join('\u001f', call.Kinds), call.After))
            .Where(group => group.Count() > 1)
            .ToList();
        Assert.True(duplicatePages.Count == 0, "Duplicate page reads: " + string.Join("; ", duplicatePages.Select(group => group.Key)));
        Assert.All(counter.PageCalls, call => Assert.False(string.IsNullOrEmpty(call.After) && call.Owners.Count == 0));

        Assert.Contains(declarationCounter.Calls.Keys, static key => key.Method == nameof(IDeclarationStore.GetGeneratedOnlySourceSymbolIds));
        Assert.Contains(declarationCounter.Calls.Keys, static key => key.Method == nameof(IDeclarationStore.GetDeclarationParts));
        Assert.Contains(declarationCounter.Calls.Keys, static key => key.Method == nameof(IDeclarationStore.GetDeclarationDocuments));
        Assert.DoesNotContain(declarationCounter.Calls.Keys, static key => key.Method == nameof(IDeclarationStore.GetSymbolInfo));
        Assert.DoesNotContain(declarationCounter.Calls.Keys, static key => key.Method == nameof(IDeclarationStore.GetSymbolSource));
        Assert.DoesNotContain(declarationCounter.Calls.Keys, static key => key.Method == nameof(IDeclarationStore.GetDeclarationLocations));
        Assert.DoesNotContain(declarationCounter.Calls.Keys, static key => key.Method == "GetAccessorsForSymbol");
    }

    private static T Count<T>(T target, out ReadCounter<T> counter) where T : class
    {
        var proxy = DispatchProxy.Create<T, ReadCounter<T>>();
        counter = (ReadCounter<T>)(object)proxy;
        counter.Target = target;
        return proxy;
    }

    public sealed record PageCall(string Method, List<string> Owners, List<string>? Kinds, string After);
    public sealed record ScopedEvidenceCall(string AnchorId, List<string> Roots, bool IncludeGenerated, List<ScopedEvidenceEdge> Edges);

    public class ReadCounter<T> : DispatchProxy where T : class
    {
        public T Target { get; set; } = null!;

        public Dictionary<(string Method, string Argument), int> Calls { get; } = [];

        public List<PageCall> PageCalls { get; } = [];
        public List<ScopedEvidenceCall> ScopedEvidenceCalls { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod!.Name;
            if (name.StartsWith("Get", StringComparison.Ordinal) || name.StartsWith("Read", StringComparison.Ordinal))
            {
                if (name is nameof(IEdgeStore.ReadIncomingPage) or nameof(IEdgeStore.ReadOutgoingPage))
                {
                    var owners = args![1] is IEnumerable<string> ids
                        ? ids.Distinct(StringComparer.Ordinal).OrderBy(static id => id, StringComparer.Ordinal).ToList()
                        : [];
                    var kinds = args[2] is IReadOnlyCollection<string> kindSet
                        ? kindSet.Distinct(StringComparer.Ordinal).OrderBy(static kind => kind, StringComparer.Ordinal).ToList()
                        : null;
                    var after = args.Length > 3 && args[3] != null ? args[3]!.ToString() ?? string.Empty : string.Empty;
                    PageCalls.Add(new PageCall(name, owners, kinds, after));
                }

                var parameters = targetMethod.GetParameters();
                var argument = string.Join(",", parameters
                    .Select((parameter, index) => (parameter, value: args![index]))
                    .Where(static pair => pair.parameter.Name != "snapshotId")
                    .Select(static pair => pair.value is string text ? text : pair.value?.GetType().Name ?? "null"));
                var key = (name, argument);
                Calls[key] = Calls.GetValueOrDefault(key) + 1;
            }

            try
            {
                var result = targetMethod.Invoke(Target, args);
                if (name == nameof(IEdgeStore.ReadScopedEvidence) && result is ScopedEvidence scoped)
                {
                    var roots = args![2] is IEnumerable<string> ids ? ids.Distinct(StringComparer.Ordinal).ToList() : [];
                    ScopedEvidenceCalls.Add(new ScopedEvidenceCall(args[1] as string ?? string.Empty, roots,
                        args.Length > 3 && args[3] is bool includeGenerated && includeGenerated, scoped.Edges.ToList()));
                }
                return result;
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
                throw;
            }
        }
    }
}
