using System.Reflection;
using System.Runtime.ExceptionServices;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

/// <summary>
///     The uncertainty stage of one capsule reads each symbol's incoming and outgoing edges at
///     most once (P07 decision 1), and it never loads declaration source to decide that a
///     symbol has generated declarations only (P07 decision 2).
/// </summary>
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
                                          services.AddSingleton<IFoo>(_ => new Foo());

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
        var detector = new UncertaintyDetector(edges, declarations, snapshotId, SymbolId.Parse(anchorId), false);
        detector.PopulateSuggestedVerification(capsule);
        detector.PopulateUncertainties(capsule, []);

        Assert.True(counter.Calls.Count >= 6,
            $"The fixture must give the stage several symbols to read; it read {counter.Calls.Count} (method, symbol) pairs.");
        var repeated = counter.Calls.Where(static pair => pair.Value > 1)
            .Select(static pair => $"{pair.Key.Method}({pair.Key.Argument}) x{pair.Value}")
            .ToList();
        Assert.True(repeated.Count == 0, "Repeated edge reads: " + string.Join("; ", repeated));

        Assert.DoesNotContain(declarationCounter.Calls.Keys, static key => key.Method == nameof(IDeclarationStore.GetSymbolSource));
    }

    private static T Count<T>(T target, out ReadCounter<T> counter) where T : class
    {
        var proxy = DispatchProxy.Create<T, ReadCounter<T>>();
        counter = (ReadCounter<T>)(object)proxy;
        counter.Target = target;
        return proxy;
    }

    /// <summary>
    ///     Forwards every call to <see cref="Target" /> and counts each <c>Get*</c> call by
    ///     method name and by its symbol-id argument (the first string argument that is not
    ///     the snapshot id).
    /// </summary>
    public class ReadCounter<T> : DispatchProxy where T : class
    {
        public T Target { get; set; } = null!;

        public Dictionary<(string Method, string Argument), int> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name.StartsWith("Get", StringComparison.Ordinal))
            {
                var parameters = targetMethod.GetParameters();
                var argument = string.Join(",", parameters
                    .Select((parameter, index) => (parameter, value: args![index]))
                    .Where(static pair => pair.parameter.Name != "snapshotId")
                    .Select(static pair => pair.value is string text ? text : pair.value?.GetType().Name ?? "null"));
                var key = (targetMethod.Name, argument);
                Calls[key] = Calls.GetValueOrDefault(key) + 1;
            }

            try
            {
                return targetMethod.Invoke(Target, args);
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
                throw;
            }
        }
    }
}
