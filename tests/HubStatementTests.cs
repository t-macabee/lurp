using System.Globalization;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class HubStatementTests : IntegrationTestBase
{
    internal static Dictionary<string, string> Fixture(int count, bool separateFiles, bool reversed)
    {
        var files = new Dictionary<string, string>();
        var callers = new System.Text.StringBuilder();
        for (var i = 0; i < count; i++)
            callers.AppendLine(CultureInfo.InvariantCulture, $"    public static class C{i:D4} {{ public static void M() => Anchor.Go(); }}");
        if (separateFiles)
        {
            for (var i = 0; i < count; i++)
                files[$"C{i:D4}.cs"] = $"namespace Hub; public static class C{i:D4} {{ public static void M() => Anchor.Go(); }}";
            files["Anchor.cs"] = "namespace Hub; public static class Anchor { public static void Go() { } }";
        }
        else
        {
            files["Hub.cs"] = "namespace Hub; public static class Anchor { public static void Go() { } }\n" + callers;
        }
        return files;
    }

    [Fact]
    public async Task Capsule_DirectCallersSection_HasHeaderAndContinueWith()
    {
        CreateProject("Hub", Fixture(20, separateFiles: false, reversed: false));
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Hub.Anchor.Go");
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 24_000, 1), store, store);
        Assert.Equal(20, capsule.DirectCallers.Total);
        Assert.Equal(capsule.DirectCallers.Rows.Count, capsule.DirectCallers.Returned);
        Assert.NotNull(capsule.DirectCallers.Remaining);
        Assert.True(ContextCapsuleJson.Measure(capsule) <= 24_000);
    }
}
