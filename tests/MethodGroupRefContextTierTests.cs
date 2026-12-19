using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class MethodGroupRefContextTierTests : IntegrationTestBase
{
    private const string ProductionSource = """
                                            namespace TestProject;

                                            public delegate int ChangedHandler(int value);

                                            public sealed class EventSource
                                            {
                                                public event ChangedHandler? Changed;
                                            }

                                            public static class MethodGroupTargets
                                            {
                                                public static int F(int value) => value;

                                                public static int Run(EventSource source, int[] values)
                                                {
                                                    source.Changed += F;
                                                    return values.Select(F).Sum();
                                                }
                                            }
                                            """;

    private const string TestSource = """
                                      using Xunit;

                                      namespace TestProject.Tests;

                                      public sealed class MethodGroupTargetTests
                                      {
                                          [Fact]
                                          public void Run_IsCallable()
                                          {
                                              var source = new TestProject.EventSource();
                                              Assert.Equal(6, TestProject.MethodGroupTargets.Run(source, new[] { 1, 2, 3 }));
                                          }
                                      }
                                      """;

    [Fact]
    public async Task MethodGroupOnlyCallers_AppearInCallersAndRelevantTests()
    {
        CreateProject("TestProject", new Dictionary<string, string> { ["MethodGroupTargets.cs"] = ProductionSource });
        CreateProject("TestProject.Tests",
            new Dictionary<string, string> { ["MethodGroupTargetTests.cs"] = TestSource },
            projectReferences: ["TestProject"],
            packageReferences: ["xunit@2.9.3"]);
        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::TestProject.MethodGroupTargets.F");
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, anchorId, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 2), store, store);
        Assert.Contains(capsule.DirectCallers.Rows,
            row => row.symbol.fqn == "global::TestProject.MethodGroupTargets.Run");
        Assert.Contains(capsule.RelevantTests,
            item => item.FullyQualifiedName.Contains("MethodGroupTargetTests.Run_IsCallable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadsAndWrites_AppearAsDirectCallers()
    {
        CreateProject("Uses", new Dictionary<string, string>
        {
            ["Uses.cs"] = """
                          namespace Uses;
                          public static class State { public static int F; }
                          public static class Writer { public static void W() => State.F = 1; }
                          public static class Reader { public static int R() => State.F; }
                          """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string Id(string name) => ResolveSymbolId(snapshotId, $"global::Uses.{name}");
        var field = Id("State.F");
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshotId, field, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 2), store, store);
        Assert.Contains(capsule.DirectCallers.Rows, row => row.symbol.symbol_id == Id("Reader.R"));
        Assert.Contains(capsule.DirectCallers.Rows, row => row.symbol.symbol_id == Id("Writer.W"));
    }
}
