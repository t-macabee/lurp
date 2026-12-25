using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using ModelContextProtocol;
using static Lurp.Tests.Mcp.McpReplyReader;

namespace Lurp.Tests.Mcp;

public sealed class ContextParityTests : IntegrationTestBase
{
    private const string Method = "M:Hub.Target.Hit";
    private const string Type = "T:Hub.Target";

    private Task<string> IndexHubAsync(int anchorTextLength = 0, int callerCount = 300)
    {
        var source = new StringBuilder();
        source.AppendLine("namespace Hub;");
        source.AppendLine("public class Target");
        source.AppendLine("{");
        source.AppendLine(CultureInfo.InvariantCulture, $"    public void Hit() {{ var text = \"{new string('x', anchorTextLength)}\"; }}");
        source.AppendLine("}");
        source.AppendLine("public static class Callers");
        source.AppendLine("{");
        for (var i = 0; i < callerCount; i++)
            source.AppendLine(CultureInfo.InvariantCulture, $"    public static void C{i:D4}(Target target) => target.Hit();");
        source.AppendLine("}");
        return IndexFullAsync("Hub", new Dictionary<string, string> { ["Hub.cs"] = source.ToString() });
    }

    private McpSessionContext CreateSession() =>
        McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"],
            timeProvider: new FrozenTimeProvider());

    private static string[] SectionSymbolIds(JsonElement capsule, string name) =>
        capsule.GetProperty(name).GetProperty("rows").EnumerateArray()
            .Select(row => McpReplyReader.CompactId(row.GetProperty("symbol").GetProperty("symbol_id").GetString()!))
            .ToArray();

    private static string[] ItemSymbolIds(JsonElement capsule, string name) =>
        capsule.GetProperty(name).EnumerateArray()
            .Select(item => McpReplyReader.CompactId(item.GetProperty("symbol_id").GetString()!))
            .ToArray();

    private static void AssertPathsEqual(JsonElement cliPaths, ContextPathFact[] mcpPaths)
    {
        var paths = cliPaths.EnumerateArray().ToList();
        Assert.Equal(paths.Count, mcpPaths.Length);
        for (var i = 0; i < paths.Count; i++)
        {
            var hops = paths[i].GetProperty("hops").EnumerateArray()
                .Select(hop => new ContextHopFact(
                    McpReplyReader.CompactId(hop.GetProperty("source_symbol_id").GetString()!),
                    McpReplyReader.CompactId(hop.GetProperty("target_symbol_id").GetString()!),
                    hop.GetProperty("edge_kind").GetString()!,
                    hop.GetProperty("provenance").GetString()!))
                .ToArray();
            Assert.Equal(hops, mcpPaths[i].Hops);
        }
    }

    private static void AssertUncertaintiesEqual(JsonElement cliUncertainties, UncertaintyGroupFact[] mcpGroups)
    {
        var groups = cliUncertainties.EnumerateArray().ToList();
        Assert.Equal(groups.Count, mcpGroups.Length);
        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var mcpGroup = mcpGroups[i];
            Assert.Equal(group.GetProperty("kind").GetString(), mcpGroup.Kind);
            Assert.Equal(group.GetProperty("count").GetInt32(), mcpGroup.Count);
            var items = group.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(items.Count, mcpGroup.Items.Length);
            for (var j = 0; j < items.Count; j++)
            {
                var item = items[j];
                var mcpItem = mcpGroup.Items[j];
                Assert.Equal(item.GetProperty("relationship_kind").GetString(), mcpItem.RelationshipKind);
                Assert.Equal(CompactParityOracle.Inline(item.GetProperty("description").GetString()), mcpItem.Description);
                Assert.Equal(
                    item.GetProperty("symbol_ids").EnumerateArray().Select(e => McpReplyReader.CompactId(e.GetString()!)).ToArray(),
                    mcpItem.SymbolIds);
            }
        }
    }

    private static void AssertLikelyChangeSitesEqual(JsonElement cliSites, LikelyChangeSiteFact[] mcpSites)
    {
        var sites = cliSites.EnumerateArray().ToList();
        Assert.Equal(sites.Count, mcpSites.Length);
        for (var i = 0; i < sites.Count; i++)
        {
            var site = sites[i];
            var mcpSite = mcpSites[i];
            Assert.Equal(site.GetProperty("rank").GetInt32(), mcpSite.Rank);
            Assert.Equal(McpReplyReader.CompactId(site.GetProperty("symbol_id").GetString()!), mcpSite.SymbolId);
            Assert.Equal(site.GetProperty("path").GetString(), mcpSite.Path);
            Assert.Equal(CompactParityOracle.Inline(site.GetProperty("role").GetString()), mcpSite.Role);
        }
    }

    private static void AssertCompletenessEqual(JsonElement cliCompleteness, CompletenessFact? mcpCompleteness)
    {
        Assert.NotNull(mcpCompleteness);
        var tfms = cliCompleteness.GetProperty("active_tfms").EnumerateObject()
            .ToDictionary(pair => pair.Name, pair => pair.Value.GetString()!, StringComparer.Ordinal);
        Assert.Equal(tfms.Count, mcpCompleteness!.Tfms.Count);
        foreach (var (key, value) in tfms)
            Assert.Equal(value, mcpCompleteness.Tfms[key]);
        var skipped = cliCompleteness.GetProperty("skipped_adapters").EnumerateArray()
            .Select(e => e.GetString()!).ToArray();
        Assert.Equal(skipped, mcpCompleteness.SkippedAdapters);
        var total = cliCompleteness.GetProperty("binding_incompleteness_total").GetInt32();
        Assert.Equal(total > 0 ? total : null, mcpCompleteness.IncompleteTotal);
        var byReason = cliCompleteness.GetProperty("binding_incompleteness_summary").EnumerateArray()
            .GroupBy(row => row.GetProperty("reason").GetString()!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(row => row.GetProperty("count").GetInt32()), StringComparer.Ordinal);
        Assert.Equal(byReason.Count, mcpCompleteness.IncompleteByReason.Count);
        foreach (var (key, value) in byReason)
            Assert.Equal(value, mcpCompleteness.IncompleteByReason[key]);
        Assert.Empty(cliCompleteness.GetProperty("binding_incompleteness").EnumerateArray());
        Assert.Empty(mcpCompleteness.DetailLines);
    }

    [Fact]
    public async Task UncutFullCapsule_CliEqualsMcp()
    {
        var snapshot = await IndexHubAsync(callerCount: 15);
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var mcp = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method, sections: "all", content_budget: 200_000, max_bytes: 200_000));
        var cliJson = await CliModeRunner.RunAsync("context",
            ["--mode=context", $"--symbol={Method}", $"--snapshot={snapshot}", $"--output-dir={TestDir}", "--output=json", "--content-budget=200000"]);
        using var cli = JsonDocument.Parse(cliJson);

        var capsule = cli.RootElement;
        Assert.Equal(200_000, mcp.Budget);
        Assert.Equal(200_000, capsule.GetProperty("budget").GetInt32());

        var anchor = capsule.GetProperty("anchor");
        Assert.Equal(McpReplyReader.CompactId(anchor.GetProperty("symbol_id").GetString()!), mcp.AnchorSymbolId);
        Assert.Equal(McpReplyReader.StripGlobal(anchor.GetProperty("fully_qualified_name").GetString()!), mcp.AnchorFqn);
        Assert.Equal(anchor.GetProperty("kind").GetString(), mcp.AnchorKind);
        Assert.Equal(anchor.GetProperty("intent").GetString(), mcp.Intent);

        foreach (var name in new[] { "contracts", "direct_callees", "direct_callers", "registered_implementations", "surrounding_source" })
            Assert.Equal(SectionSymbolIds(capsule, name), SectionSymbols(mcp, name));
        Assert.Equal(ItemSymbolIds(capsule, "relevant_tests"), mcp.RelevantTests);
        Assert.Equal(ItemSymbolIds(capsule, "affected_public_surfaces"), mcp.AffectedPublicSurfaces);

        var topology = capsule.GetProperty("topology").GetProperty("current");
        Assert.NotNull(mcp.Topology);
        Assert.Equal(topology.GetProperty("incoming_symbol_count").GetInt32(), mcp.Topology!.InSymbols);
        Assert.Equal(topology.GetProperty("outgoing_symbol_count").GetInt32(), mcp.Topology.OutSymbols);
        Assert.Equal(topology.GetProperty("incoming_witness_path_count").GetInt32(), mcp.Topology.InPaths);
        Assert.Equal(topology.GetProperty("outgoing_witness_path_count").GetInt32(), mcp.Topology.OutPaths);
        Assert.Equal(topology.GetProperty("total_hop_count").GetInt32(), mcp.Topology.TotalHops);

        var omitted = capsule.GetProperty("omitted_tiers").EnumerateArray()
            .Select(tier => (tier.GetProperty("category").GetString()!, tier.GetProperty("reason").GetString()!))
            .ToArray();
        Assert.Equal(omitted, mcp.OmittedTiers);

        Assert.Equal(anchor.GetProperty("source").GetString(), mcp.AnchorSource ?? string.Empty);
        AssertPathsEqual(capsule.GetProperty("incoming_paths"), mcp.IncomingPaths);
        AssertPathsEqual(capsule.GetProperty("outgoing_paths"), mcp.OutgoingPaths);
        AssertUncertaintiesEqual(capsule.GetProperty("uncertainties"), mcp.Uncertainties);
        AssertLikelyChangeSitesEqual(capsule.GetProperty("likely_change_sites"), mcp.LikelyChangeSites);
        AssertCompletenessEqual(capsule.GetProperty("completeness"), mcp.Completeness);
    }

    private static string[] SectionSymbols(McpReplyReader.ContextFacts facts, string name) =>
        facts.Sections.TryGetValue(name, out var section) ? section.Rows.Select(row => row.SymbolId).ToArray() : [];

    [Fact]
    public async Task MethodAnchorDefaultBudget_CliEqualsMcp()
    {
        var snapshot = await IndexHubAsync();
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var mcp = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method, sections: "all", content_budget: 24_000, max_bytes: 40_000));
        var cliJson = await CliModeRunner.RunAsync("context",
            ["--mode=context", $"--symbol={Method}", $"--snapshot={snapshot}", $"--output-dir={TestDir}", "--output=json"]);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(cliJson) > 24_000,
            $"CLI JSON is {System.Text.Encoding.UTF8.GetByteCount(cliJson)} bytes, expected over 24000");
        using var cli = JsonDocument.Parse(cliJson);

        var capsule = cli.RootElement;
        Assert.Equal(snapshot, mcp.SnapshotId);
        Assert.Equal(24_000, mcp.Budget);
        Assert.Equal(24_000, capsule.GetProperty("budget").GetInt32());
        Assert.True(mcp.EnvelopeBytes <= 24_000, $"MCP compact text is {mcp.EnvelopeBytes} bytes");

        var anchor = capsule.GetProperty("anchor");
        Assert.Equal(McpReplyReader.CompactId(anchor.GetProperty("symbol_id").GetString()!), mcp.AnchorSymbolId);
        Assert.Equal(McpReplyReader.StripGlobal(anchor.GetProperty("fully_qualified_name").GetString()!), mcp.AnchorFqn);
        Assert.Equal(anchor.GetProperty("kind").GetString(), mcp.AnchorKind);
        Assert.Equal(anchor.GetProperty("intent").GetString(), mcp.Intent);

        var cliCallers = SectionSymbolIds(capsule, "direct_callers");
        Assert.True(mcp.DirectCallers.Length > cliCallers.Length,
            $"MCP compact text keeps {mcp.DirectCallers.Length} callers, CLI JSON keeps {cliCallers.Length}");
        Assert.Equal(cliCallers, mcp.DirectCallers.Take(cliCallers.Length).ToArray());
        var cliTopology = capsule.GetProperty("topology").GetProperty("current");
        Assert.NotNull(mcp.Topology);
        Assert.Equal(cliTopology.GetProperty("incoming_symbol_count").GetInt32(), mcp.Topology!.InSymbols);
        Assert.Equal(cliTopology.GetProperty("outgoing_symbol_count").GetInt32(), mcp.Topology.OutSymbols);
        Assert.Equal(cliTopology.GetProperty("incoming_witness_path_count").GetInt32(), mcp.Topology.InPaths);
        Assert.Equal(cliTopology.GetProperty("outgoing_witness_path_count").GetInt32(), mcp.Topology.OutPaths);
        Assert.Equal(cliTopology.GetProperty("total_hop_count").GetInt32(), mcp.Topology.TotalHops);
        Assert.Equal(SectionSymbolIds(capsule, "contracts"), mcp.Contracts);
        Assert.Equal(SectionSymbolIds(capsule, "direct_callees"), mcp.DirectCallees);
        Assert.Equal(SectionSymbolIds(capsule, "surrounding_source"), mcp.SectionSymbols("surrounding_source"));
        Assert.Equal(ItemSymbolIds(capsule, "relevant_tests"), mcp.RelevantTests);
        Assert.Equal(SectionSymbolIds(capsule, "registered_implementations"), mcp.RegisteredImplementations);
        var omitted = capsule.GetProperty("omitted_tiers").EnumerateArray()
            .Select(tier => (tier.GetProperty("category").GetString()!, tier.GetProperty("reason").GetString()!))
            .ToArray();
        Assert.Equal(omitted, mcp.OmittedTiers);
    }

    [Fact]
    public async Task TypeAnchorDefault_EnvelopeWithinMaxBytes()
    {
        await IndexHubAsync(anchorTextLength: 500);
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var jsonBytes = System.Text.Encoding.UTF8.GetByteCount(await CliModeRunner.RunAsync("context",
            ["--mode=context", $"--symbol={Type}", $"--output-dir={TestDir}", "--output=json"]));

        var briefing = McpReplyReader.ReadContext(tool.LurpContext(symbol: Type));
        Assert.Equal(8_000, briefing.Budget);
        Assert.InRange(briefing.EnvelopeBytes, 1, 8_000);
        Assert.True(briefing.EnvelopeBytes < jsonBytes,
            $"briefing compact text is {briefing.EnvelopeBytes} bytes, CLI JSON is {jsonBytes} bytes");

        var all = McpReplyReader.ReadContext(tool.LurpContext(symbol: Type, sections: "all"));
        Assert.Equal(16_000, all.Budget);
        Assert.InRange(all.EnvelopeBytes, 1, 16_000);
        Assert.True(all.EnvelopeBytes < jsonBytes,
            $"full compact text is {all.EnvelopeBytes} bytes, CLI JSON is {jsonBytes} bytes");
    }

    [Fact]
    public async Task BudgetBelowCap_EnvelopeOver_Reruns()
    {
        await IndexHubAsync(anchorTextLength: 500);
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var unclamped = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method, sections: "all", max_bytes: 400_000));
        Assert.Equal(16_000, unclamped.Budget);
        var budget = unclamped.EnvelopeBytes - 300;
        Assert.True(budget > 0);

        var reply = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method, sections: "all", content_budget: null, max_bytes: budget));

        Assert.InRange(reply.EnvelopeBytes, 1, budget);
        Assert.Equal(budget, reply.Budget);
    }

    [Fact]
    public async Task MaxBytesBelowEnvelope_FailsWithMaxBytesError()
    {
        await IndexHubAsync();
        await using var session = CreateSession();
        var tool = new ContextTool(session);

        var full = McpReplyReader.ReadContext(tool.LurpContext(symbol: Method));
        Assert.True(full.EnvelopeBytes > 200);

        var error = Assert.Throws<McpProtocolException>(() => tool.LurpContext(symbol: Method, max_bytes: 200));

        var match = Regex.Match(error.Message,
            @"^max_bytes: the payload is (\d+) UTF-8 bytes, over the 200-byte ceiling\. Narrow the scope or raise max_bytes\.$");
        Assert.True(match.Success, error.Message);
        var bytes = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.True(bytes > 200 && bytes <= full.EnvelopeBytes);
    }
}
