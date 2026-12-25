using System.Reflection;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;

namespace Lurp.Tests;

public sealed class ImpactGroupDefaultTests : IntegrationTestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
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

    private static async Task<Lurp.Tests.Mcp.McpReplyReader.ImpactFacts> CallImpactAsync(McpServeProcess server, string symbol, bool? includeGroups = null, string? cursor = null)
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
        return Lurp.Tests.Mcp.McpReplyReader.ReadImpact(McpToolText.FromStdioResult(result));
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

        var impact = await CallImpactAsync(server, target);
        Assert.Equal(3, impact.Symbols.Length);
        Assert.Empty(impact.Groups);
        Assert.Null(impact.GroupsTotal);
        Assert.False(impact.GroupsTruncated);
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

        var impact = await CallImpactAsync(server, target, includeGroups: true);
        var groups = impact.Groups;
        Assert.Equal(3, impact.GroupsTotal);
        Assert.False(impact.GroupsTruncated);
        Assert.Equal(callers.Select(Lurp.Tests.Mcp.McpReplyReader.CompactId), groups.Select(group => group.FirstHopSourceSymbolId));
        foreach (var group in groups)
        {
            Assert.Equal(Lurp.Tests.Mcp.McpReplyReader.CompactId(target), group.FirstHopTargetSymbolId);
            Assert.Equal("Calls", group.EdgeKind);
            Assert.Equal("compiler_proved", group.Provenance);
            Assert.Equal(1, group.SymbolCount);
            Assert.Equal(1, group.MaxDepth);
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
        var facts = await CallImpactAsync(server, target);

        var expectedSymbols = expected.RootElement.GetProperty("symbols").EnumerateArray()
            .Select(symbol => (
                SymbolId: Lurp.Tests.Mcp.McpReplyReader.CompactId(symbol.GetProperty("symbol_id").GetString()!),
                Depth: symbol.GetProperty("depth").GetInt32(),
                Paths: symbol.GetProperty("shortest_path_count").GetInt32(),
                Frontier: symbol.GetProperty("frontier").GetBoolean(),
                Hops: string.Join(",", symbol.GetProperty("witness_path").GetProperty("hop_indexes").EnumerateArray().Select(index => index.GetInt32()))))
            .ToArray();
        var actualSymbols = facts.Symbols
            .Select(symbol => (symbol.SymbolId, symbol.Depth, symbol.ShortestPathCount, symbol.Frontier, Hops: string.Join(",", symbol.HopIndexes)))
            .ToArray();
        Assert.Equal(expectedSymbols, actualSymbols);

        var expectedHops = expected.RootElement.GetProperty("hops").EnumerateArray()
            .Select((hop, index) => (
                Index: index,
                Source: Lurp.Tests.Mcp.McpReplyReader.CompactId(hop.GetProperty("source_symbol_id").GetString()!),
                Target: Lurp.Tests.Mcp.McpReplyReader.CompactId(hop.GetProperty("target_symbol_id").GetString()!),
                EdgeKind: hop.GetProperty("edge_kind").GetString()!,
                Provenance: hop.GetProperty("provenance").GetString()!,
                Document: hop.GetProperty("source_document").GetString(),
                StartLine: hop.GetProperty("source_line").GetInt32(),
                EndLine: hop.GetProperty("source_end_line").GetInt32(),
                SiteCount: hop.GetProperty("site_count").GetInt32()))
            .ToArray();
        var actualHops = facts.Hops
            .Select(hop => (hop.Index, hop.SourceSymbolId, hop.TargetSymbolId, hop.EdgeKind, hop.Provenance, hop.Document, hop.StartLine!.Value, hop.EndLine!.Value, hop.SiteCount))
            .ToArray();
        Assert.Equal(expectedHops, actualHops);
        Assert.Empty(facts.SemanticCauses);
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
                var facts = Lurp.Tests.Mcp.McpReplyReader.ReadImpact(traced.Payload);
                var page = facts.Page;
                Assert.Equal(count, page.Total);
                Assert.Equal(page.Returned, facts.Symbols.Length);
                if (count == 1)
                    Assert.Equal(1, facts.Symbols.Length);
                else
                    Assert.InRange(facts.Symbols.Length, 1, 50);
                if (!includeGroups)
                {
                    Assert.Empty(facts.Groups);
                    Assert.Null(facts.GroupsTotal);
                    Assert.False(facts.GroupsTruncated);
                }
                else
                {
                    Assert.Equal(count, facts.GroupsTotal);
                    Assert.Equal(count > 50, facts.GroupsTruncated);
                    Assert.InRange(facts.Groups.Length, 1, Math.Min(count, 50));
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
                var facts = Lurp.Tests.Mcp.McpReplyReader.ReadImpact(traced.Payload);
                Assert.Equal(count, facts.Page.Total);
                if (count == 1)
                    Assert.Equal(1, facts.Symbols.Length);
                else
                    Assert.InRange(facts.Symbols.Length, 1, 50);
                after.Add(traced);
            }
        }
        Assert.Equal(StatementTerms.Normalize(baseline[0].Statements), StatementTerms.Normalize(after[0].Statements));
        Assert.Equal(StatementTerms.Normalize(baseline[1].Statements), StatementTerms.Normalize(after[1].Statements));
    }
}
