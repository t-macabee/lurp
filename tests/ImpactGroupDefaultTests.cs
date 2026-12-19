using System.Reflection;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;

namespace Lurp.Tests;

public sealed class ImpactGroupDefaultTests : IntegrationTestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const string ModelsPath = "src/ImpactGroupsProj/Models.cs";
    private const string ModelsSource = """
        namespace ImpactGroups;
        public class Target { public void Hit() { } }
        public class CallerA { public void RunA() { new Target().Hit(); } }
        public class CallerB { public void RunB() { new Target().Hit(); } }
        public class CallerC { public void RunC() { new Target().Hit(); } }
        """;

    private async Task<(string Snapshot, string Target)> IndexFixtureAsync()
    {
        CreateProject("ImpactGroupsProj", new Dictionary<string, string>
        {
            ["Models.cs"] = ModelsSource
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        return (snapshot, ResolveSymbolId(snapshot, "global::ImpactGroups.Target.Hit"));
    }

    private static async Task<JsonElement> CallImpactAsync(McpServeProcess server, string symbol, bool? includeGroups = null, string? cursor = null)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["symbol"] = symbol,
            ["direction"] = "upstream"
        };
        if (includeGroups is not null)
            arguments["include_groups"] = includeGroups.Value;
        if (cursor is not null)
            arguments["cursor"] = cursor;
        var result = await server.Client.CallToolAsync("lurp_impact", arguments, Timeout);
        return result.GetProperty("structuredContent").Clone();
    }

    private static string CallImpactInProcess(ImpactTool tool, string symbol, bool includeGroups)
    {
        var method = typeof(ImpactTool).GetMethod(nameof(ImpactTool.LurpImpact))!;
        var parameters = method.GetParameters();
        var arguments = new object?[parameters.Length];
        for (var index = 0; index < parameters.Length; index++)
        {
            var parameter = parameters[index];
            arguments[index] = parameter.Name switch
            {
                "symbol" => symbol,
                "direction" => "upstream",
                "include_groups" => includeGroups,
                _ when parameter.ParameterType == typeof(CancellationToken) => CancellationToken.None,
                _ when parameter.HasDefaultValue => parameter.DefaultValue
                is null or DBNull ? null : parameter.DefaultValue,
                _ => null
            };
        }

        var result = method.Invoke(tool, arguments);
        return McpToolText.Of((ModelContextProtocol.Protocol.CallToolResult)result!);
    }

    [Fact]
    public async Task NoGroupsByDefault()
    {
        var (_, target) = await IndexFixtureAsync();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("groups-default", Timeout);

        var root = await CallImpactAsync(server, target);
        Assert.Equal(3, root.GetProperty("symbols").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("groups").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("group_count_total").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("groups_truncated").ValueKind);
    }

    [Fact]
    public async Task OptIn()
    {
        var (snapshot, target) = await IndexFixtureAsync();
        var callers = new[]
        {
            ResolveSymbolId(snapshot, "global::ImpactGroups.CallerA.RunA"),
            ResolveSymbolId(snapshot, "global::ImpactGroups.CallerB.RunB"),
            ResolveSymbolId(snapshot, "global::ImpactGroups.CallerC.RunC")
        }.Order(StringComparer.Ordinal).ToArray();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("groups-opt-in", Timeout);

        var root = await CallImpactAsync(server, target, includeGroups: true);
        var groups = root.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(3, root.GetProperty("group_count_total").GetInt32());
        Assert.False(root.GetProperty("groups_truncated").GetBoolean());
        Assert.Equal(callers, groups.Select(group => group.GetProperty("first_hop_source_symbol_id").GetString()!).ToArray());
        foreach (var group in groups)
        {
            Assert.Equal(target, group.GetProperty("first_hop_target_symbol_id").GetString());
            Assert.Equal("Calls", group.GetProperty("edge_kind").GetString());
            Assert.Equal("compiler_proved", group.GetProperty("provenance").GetString());
            Assert.Equal(1, group.GetProperty("symbol_count").GetInt32());
            Assert.Equal(1, group.GetProperty("max_depth").GetInt32());
        }
    }

    [Fact]
    public async Task SymbolsUnchanged()
    {
        var (_, target) = await IndexFixtureAsync();
        var fixturePath = Path.Combine(TestRepoRoot.Find(), "tests", "Fixtures", "ImpactGroupDefaultBefore.json");
        using var expected = JsonDocument.Parse(File.ReadAllText(fixturePath));
        Assert.Equal(3, expected.RootElement.GetProperty("symbols").GetArrayLength());
        Assert.Equal(3, expected.RootElement.GetProperty("hops").GetArrayLength());
        Assert.Equal(JsonValueKind.Array, expected.RootElement.GetProperty("semantic_causes").ValueKind);

        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("groups-symbols", Timeout);
        var root = await CallImpactAsync(server, target);

        foreach (var name in new[] { "symbols", "hops", "semantic_causes" })
            Assert.True(JsonElement.DeepEquals(expected.RootElement.GetProperty(name), root.GetProperty(name)),
                $"{name} differs from the before reply.");
    }

    [Fact]
    public async Task Statements()
    {
        var (_, target) = await IndexFixtureAsync();
        var sessionArgs = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(sessionArgs);
        var tool = new ImpactTool(session);
        var prewarmed = session.OpenReadStore();
        var connection = WriteObserver.GetStoreConnection(prewarmed);
        using var trace = new StatementTrace(connection);
        trace.Start();
        prewarmed.Dispose();

        session.InvalidateFreshnessCache();
        trace.Clear();
        var withoutGroups = CallImpactInProcess(tool, target, includeGroups: false);
        var withoutStatements = trace.Statements.ToList();

        session.InvalidateFreshnessCache();
        trace.Clear();
        var withGroups = CallImpactInProcess(tool, target, includeGroups: true);
        var withStatements = trace.Statements.ToList();

        using var withoutDocument = JsonDocument.Parse(withoutGroups);
        using var withDocument = JsonDocument.Parse(withGroups);
        Assert.Equal(3, withoutDocument.RootElement.GetProperty("symbols").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, withoutDocument.RootElement.GetProperty("groups").ValueKind);
        Assert.Equal(JsonValueKind.Null, withoutDocument.RootElement.GetProperty("group_count_total").ValueKind);
        Assert.Equal(JsonValueKind.Null, withoutDocument.RootElement.GetProperty("groups_truncated").ValueKind);
        Assert.Equal(3, withDocument.RootElement.GetProperty("groups").GetArrayLength());
        Assert.Equal(3, withDocument.RootElement.GetProperty("group_count_total").GetInt32());

        Assert.NotEmpty(withoutStatements);
        Assert.Contains(withoutStatements,
            statement => statement.Contains("SELECT status FROM snapshots WHERE snapshot_id =", StringComparison.Ordinal));
        Assert.Equal(withoutStatements, withStatements);

        var pooled = session.OpenReadStore();
        Assert.Same(connection, WriteObserver.GetStoreConnection(pooled));
        pooled.Dispose();
    }
}
