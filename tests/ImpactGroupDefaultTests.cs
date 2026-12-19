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

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, true)]
    [InlineData(4001, false, false)]
    [InlineData(4001, true, true)]
    public async Task Statements(int count, bool separateFiles, bool reversed)
    {
        using (var connection = OpenDbConnection())
            McpStatementProbe.AssertZeroWindow(connection);

        CreateProject("Hub", HubStatementTests.Fixture(count, separateFiles, reversed));
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Hub.Anchor.Go");
        var assembly = AssemblyOf(anchor);
        const string symbolArg = "global::Hub.Anchor.Go";
        var sessionArgs = McpStatementProbe.SessionArgs(SolutionPath, Path.GetDirectoryName(DbPath)!);
        var baseline = new List<TracedCall>();
        using (var probe = new McpStatementProbe(sessionArgs))
        {
            foreach (var includeGroups in new[] { false, true })
            {
                var arguments = new Dictionary<string, object?>
                {
                    ["symbol"] = symbolArg, ["direction"] = "upstream", ["include_groups"] = includeGroups
                };
                var traced = probe.Trace("lurp_impact", arguments);
                var terms = StatementTerms.Classify(traced.Statements);
                var expected = StatementTerms.ImpactTerms(count);
                Assert.True(expected == terms, $"Expected {expected} on include_groups={includeGroups} count={count} actual {terms}\n{StatementTerms.Describe(traced.Statements)}");
                Assert.Equal(0, terms.Unknown);
                using var document = JsonDocument.Parse(traced.Payload);
                var root = document.RootElement;
                var page = root.GetProperty("page");
                Assert.Equal(count, page.GetProperty("total").GetInt32());
                Assert.Equal(page.GetProperty("returned").GetInt32(), root.GetProperty("symbols").GetArrayLength());
                if (count == 1)
                    Assert.Equal(1, root.GetProperty("symbols").GetArrayLength());
                else
                    Assert.InRange(root.GetProperty("symbols").GetArrayLength(), 1, 50);
                if (!includeGroups)
                {
                    Assert.Equal(JsonValueKind.Null, root.GetProperty("groups").ValueKind);
                    Assert.Equal(JsonValueKind.Null, root.GetProperty("group_count_total").ValueKind);
                    Assert.Equal(JsonValueKind.Null, root.GetProperty("groups_truncated").ValueKind);
                }
                else
                {
                    Assert.Equal(count, root.GetProperty("group_count_total").GetInt32());
                    Assert.Equal(count > 50, root.GetProperty("groups_truncated").GetBoolean());
                    Assert.InRange(root.GetProperty("groups").GetArrayLength(), 1, Math.Min(count, 50));
                }
                await McpStatementProbe.AssertMcpParityAsync("lurp_impact", sessionArgs, arguments, traced.Payload);
                baseline.Add(traced);
            }
        }

        Assert.Equal(StatementTerms.Normalize(baseline[0].Statements), StatementTerms.Normalize(baseline[1].Statements));

        SeedCalls(snapshot,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Unrelated", index, assembly), anchor)).ToList(),
            assembly, kind: "TestedBy");
        SeedCalls(snapshot,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Other", index, assembly), SyntheticId("Dest", index, assembly))).ToList(),
            assembly);
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'TestedBy';",
            ("@s", snapshot), ("@a", anchor)));
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND kind = 'Calls' AND target_symbol_id NOT IN (SELECT value FROM json_each(@ids));",
            ("@s", snapshot), ("@ids", JsonSerializer.Serialize(new[] { anchor }))));

        var after = new List<TracedCall>();
        using (var probe = new McpStatementProbe(sessionArgs))
        {
            foreach (var includeGroups in new[] { false, true })
            {
                var arguments = new Dictionary<string, object?>
                {
                    ["symbol"] = symbolArg, ["direction"] = "upstream", ["include_groups"] = includeGroups
                };
                var traced = probe.Trace("lurp_impact", arguments);
                var terms = StatementTerms.Classify(traced.Statements);
                Assert.True(StatementTerms.ImpactTerms(count) == terms, $"Expected after-seed {StatementTerms.ImpactTerms(count)} actual {terms}\n{StatementTerms.Describe(traced.Statements)}");
                Assert.Equal(0, terms.Unknown);
                using var document = JsonDocument.Parse(traced.Payload);
                var root = document.RootElement;
                Assert.Equal(count, root.GetProperty("page").GetProperty("total").GetInt32());
                if (count == 1)
                    Assert.Equal(1, root.GetProperty("symbols").GetArrayLength());
                else
                    Assert.InRange(root.GetProperty("symbols").GetArrayLength(), 1, 50);
                after.Add(traced);
            }
        }
        Assert.Equal(StatementTerms.Normalize(baseline[0].Statements), StatementTerms.Normalize(after[0].Statements));
        Assert.Equal(StatementTerms.Normalize(baseline[1].Statements), StatementTerms.Normalize(after[1].Statements));
    }
}
