using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Tests.Mcp;

namespace Lurp.Tests;

public sealed class SurfaceConstantFactTests : IntegrationTestBase
{
    [Theory]
    [InlineData("MaxCount", "20")]
    [InlineData("Missing", "null")]
    public async Task Metadata(string name, string expected)
    {
        CreateProject("Limits", new Dictionary<string, string>
        {
            ["A.cs"] = "public class A { public const int MaxCount = 4 * 5; public const string Missing = null; }"
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var id = Assert.Single(store.GetSymbolIdsInSnapshot(snapshot), s => s.StartsWith($"F:A.{name}|", StringComparison.Ordinal));
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(store));
        trace.Start();
        var info = store.GetSymbolInfo(id, snapshot)!;
        Assert.Equal(expected, JsonSerializer.Deserialize<JsonElement>(info.MetadataJson!).GetProperty("constant_value").GetRawText());
        var sql = Assert.Single(trace.Statements);
        Assert.Contains("snapshot_symbols", sql);
        Assert.DoesNotContain("document_versions", sql);
        trace.Clear();
        Assert.Single(store.GetDeclarationLocations(id, snapshot));
        Assert.Contains("document_versions", Assert.Single(trace.Statements));
        string[] args = [$"--output-dir={TestDir}", $"--symbol={id}", $"--snapshot={snapshot}"];
        Check(JsonSerializer.Deserialize<JsonElement>(await CliModeRunner.RunAsync("get-symbol", [.. args, "--view=metadata"])));
        Check(JsonSerializer.Deserialize<JsonElement>(await CliModeRunner.RunAsync("get-symbol", [.. args, "--view=metadata"])));
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        foreach (var result in new[]
                 {
                     new GetSymbolTool(session).LurpGetSymbol(symbol: id, view: "summary")
                 })
        {
            var item = Assert.Single(McpReplyReader.ReadSymbol(result).Items);
            Assert.Equal(expected, item.Meta["constant_value"]);
        }

        void Check(JsonElement payload)
        {
            var metadata = payload.TryGetProperty("items", out var items)
                ? items[0].GetProperty("metadata")
                : payload.GetProperty("metadata");
            Assert.Equal(expected, metadata.GetProperty("constant_value").GetRawText());
        }
    }
}
