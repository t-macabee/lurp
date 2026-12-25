using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using static Lurp.Tests.Mcp.McpReplyReader;

namespace Lurp.Tests.Mcp;

public sealed class McpImpactTests : ImpactIndexFixture
{
    private static readonly string[] CallsKind = ["Calls"];
    private static readonly string[] InheritsKind = ["Inherits"];
    private static readonly string[] CompilerProvedProvenance = ["compiler_proved"];
    private static readonly string[] StructuralKinds = ["Contains", "Declares", "TestedBy"];

    private McpSessionContext CreateSession() => McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);

    // Contract: both surfaces carry at most ImpactPaging.MaxFirstPageGroups (50) first-hop
    // groups, on the first page only, and describe the full set with group_count_total and
    // groups_truncated. Expected counts come from the fixture: each of the count callers
    // M00..M{count-1} is its own first hop into Target.
    [Theory]
    [InlineData(50)]
    [InlineData(60)]
    public async Task Impact_GroupsAreLimitedOnTheFirstPageOfBothSurfaces(int count)
    {
        var methods = string.Join("\n", Enumerable.Range(0, count).Select(i => $"public void M{i:D2}() {{ Target(); }}"));
        var snapshot = await IndexFullAsync("Groups", new Dictionary<string, string>
        {
            ["Groups.cs"] = $"namespace Groups; public class C {{ public void Target() {{ }} {methods} }}"
        });
        var target = ResolveSymbolId(snapshot, "global::Groups.C.Target");
        await using var session = CreateSession();
        var tool = new ImpactTool(session);
        var firstResult = tool.LurpImpact(symbol: target, direction: "upstream", kinds: CallsKind, limit: 1, include_groups: true);
        var first = ReadImpact(firstResult);
        Assert.Equal(count, first.GroupsTotal);
        Assert.Equal(count > 50, first.GroupsTruncated);
        Assert.Equal(50, first.Groups.Length);
        var cursor = first.Page.NextCursor;
        var second = ReadImpact(tool.LurpImpact(symbol: target, direction: "upstream", kinds: CallsKind, limit: 1, cursor: cursor, include_groups: true));
        Assert.Empty(second.Groups);

        var cli = CapturingOutputSink.Capture(sink => ImpactHandler.Run(["--mode=impact", $"--symbol={target}", "--direction=upstream", "--kinds=Calls", "--limit=1", "--include-groups", $"--output-dir={TestDir}", "--output=json"], sink));
        Assert.Null(cli.Failure);
        using var cliDoc = JsonDocument.Parse(cli.Stdout);
        Assert.Equal(count, cliDoc.RootElement.GetProperty("group_count_total").GetInt32());
        Assert.Equal(count > 50, cliDoc.RootElement.GetProperty("groups_truncated").GetBoolean());
        Assert.Equal(50, cliDoc.RootElement.GetProperty("groups").GetArrayLength());
        Assert.Equal(McpReplyReader.CliImpactGroups(cliDoc.RootElement), first.Groups);
    }

    // Contract/acceptance: pins the v2 lurp_impact response shape.
    [Fact]
    public async Task Impact_Kinds_Provenance_MaxDepth_Limit_Pagination_SemanticCauses()
    {
        await IndexInitialAsync();
        var snap2 = await IndexSecondAsync();
        await using var session = CreateSession();
        Assert.Equal(snap2, session.ActiveSnapshotId);
        var impact = new ImpactTool(session);

        var barFull = ResolveSymbolId(snap2, "global::ImpactProj.Foo.Bar");
        var barId = CompactId(barFull);
        var callerFull = ResolveSymbolId(snap2, "global::ImpactProj.Foo.Caller");
        var callerId = CompactId(callerFull);
        var upstreamCallerId = CompactId(ResolveSymbolId(snap2, "global::ImpactProj.Foo.UpstreamCaller"));
        var extraId = CompactId(ResolveSymbolId(snap2, "global::ImpactProj.Extra.ExtraMethod"));
        var anotherId = CompactId(ResolveSymbolId(snap2, "global::ImpactProj.Another.AnotherMethod"));

        var down = ReadImpact(impact.LurpImpact(symbol: callerFull, direction: "downstream", max_depth: 3, limit: 50));
        Assert.Equal(snap2, down.SnapshotId);
        Assert.True(down.IsActive);
        Assert.Equal(50, down.Limit);
        Assert.True(down.FrontierCount >= 0);
        Assert.Equal([barId], down.Symbols.Select(s => s.SymbolId).ToArray());
        Assert.NotNull(down.Page);
        Assert.NotNull(down.SemanticCauses);

        Assert.Equal([barId], ImpactSymbolIds(impact.LurpImpact(symbol: callerFull, direction: "downstream", kinds: CallsKind)));
        Assert.Empty(ImpactSymbolIds(impact.LurpImpact(symbol: callerFull, direction: "downstream", kinds: InheritsKind)));
        Assert.Equal([barId], ImpactSymbolIds(impact.LurpImpact(symbol: callerFull, direction: "downstream", provenance: CompilerProvedProvenance)));
        Assert.Empty(ImpactSymbolIds(impact.LurpImpact(symbol: callerFull, direction: "downstream", provenance: ["framework_derived"])));

        var d1 = ReadImpact(impact.LurpImpact(symbol: barFull, direction: "upstream", max_depth: 1, limit: 50));
        var d10 = ReadImpact(impact.LurpImpact(symbol: barFull, direction: "upstream", max_depth: 10, limit: 50));
        Assert.Equal([extraId, callerId], d1.Symbols.Select(s => s.SymbolId).ToArray());
        Assert.Equal([extraId, callerId, anotherId, upstreamCallerId], d10.Symbols.Select(s => s.SymbolId).ToArray());

        var full = ReadImpact(impact.LurpImpact(symbol: barFull, direction: "upstream", limit: 50));
        var pagedSymbols = new List<string>();
        string? cursor = null;
        while (true)
        {
            var page = ReadImpact(impact.LurpImpact(symbol: barFull, direction: "upstream", limit: 1, cursor: cursor, include_groups: true));
            Assert.True(page.GroupsTotal > 0);
            Assert.False(page.GroupsTruncated);
            if (cursor != null)
                Assert.Empty(page.Groups);
            pagedSymbols.AddRange(page.Symbols.Select(s => s.SymbolId));
            if (page.Page.NextCursor != null)
            {
                Assert.Equal("limit", page.Page.PageEnd);
                cursor = page.Page.NextCursor;
            }
            else
            {
                break;
            }
        }
        Assert.Equal(full.Symbols.Select(s => s.SymbolId), pagedSymbols);

        foreach (var symbol in full.Symbols)
        {
            Assert.True(symbol.Depth >= 1);
            Assert.NotEmpty(symbol.WitnessHops);
            Assert.Equal(symbol.HopIndexes.Length, symbol.WitnessHops.Length);
        }

        var upBar = ReadImpact(impact.LurpImpact(symbol: barFull, direction: "upstream", max_depth: 3, limit: 50));
        Assert.NotEmpty(upBar.SemanticCauses);
        Assert.All(upBar.SemanticCauses, cause => Assert.Equal(barId, cause.SymbolId));
    }

    private static List<string> ImpactSymbolIds(CallToolResult result) =>
        ReadImpact(result).Symbols.Select(s => s.SymbolId).ToList();

    [Fact]
    public async Task Impact_DefaultTraversal_SkipsDeclaresContainsAndTestedBy()
    {
        var snapshotId = await IndexDirectionFixtureAsync();
        await using var session = CreateSession();
        var impact = new ImpactTool(session);

        var hitId = ResolveSymbolId(snapshotId, "global::DirProj.Target.Hit");
        var targetId = ResolveSymbolId(snapshotId, "global::DirProj.Target");
        var callId = ResolveSymbolId(snapshotId, "global::DirProj.Caller.Call");
        var callHitId = ResolveSymbolId(snapshotId, "global::DirProj.TargetTests.CallHit");

        // (a) Nothing reached only over Declares (Target -> Hit) or TestedBy (Target ->
        // CallHit) appears in the default upstream answer.
        var hitCompact = CompactId(hitId);
        var callCompact = CompactId(callId);
        var callHitCompact = CompactId(callHitId);
        var targetCompact = CompactId(targetId);
        {
            var upstream = ReadImpact(impact.LurpImpact(symbol: hitId, direction: "upstream", limit: 200));
            Assert.Equal(
                new[] { callCompact, callHitCompact }.OrderBy(id => id, StringComparer.Ordinal),
                upstream.Symbols.Select(s => s.SymbolId).OrderBy(id => id, StringComparer.Ordinal));
        }
        {
            var upstreamOfTest = ReadImpact(impact.LurpImpact(symbol: callHitId, direction: "upstream", limit: 200));
            Assert.DoesNotContain(targetCompact, upstreamOfTest.Symbols.Select(s => s.SymbolId));
        }
        {
            var declaresOnly = ReadImpact(impact.LurpImpact(symbol: hitId, direction: "upstream", kinds: ["Declares"], limit: 200));
            Assert.Equal([targetCompact], declaresOnly.Symbols.Select(s => s.SymbolId));
        }

        var downstream = ReadImpact(impact.LurpImpact(symbol: targetId, direction: "downstream", max_depth: 1, limit: 200, include_groups: true));
        Assert.DoesNotContain(downstream.Groups, group => StructuralKinds.Contains(group.EdgeKind));

        var structural = ReadImpact(impact.LurpImpact(symbol: targetId, direction: "downstream",
            kinds: StructuralKinds, max_depth: 1, limit: 200, include_groups: true));
        Assert.Equal(StructuralKinds, structural.Groups.Select(group => group.EdgeKind).Order(StringComparer.Ordinal));
        _ = hitCompact;
    }

    private static List<string> McpSymbolIds(JsonDocument document) =>
        document.RootElement.GetProperty("symbols").EnumerateArray()
            .Select(symbol => symbol.GetProperty("symbol_id").GetString()!)
            .ToList();

    [Fact]
    public async Task Impact_UnknownSnapshot_ReturnsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var impact = new ImpactTool(session);
        string anyId;
        using (var store = OpenStore(DbPath))
            anyId = store.GetSymbolIdsInSnapshot(session.ActiveSnapshotId!).First();
        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(impact.LurpImpact(symbol: anyId, snapshot_id: "mismatch")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal("snapshot 'mismatch' not found.", ex.Message);
    }

    [Fact]
    public async Task Impact_MaxDepthBelowOne_NamesMaxDepth()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var impact = new ImpactTool(session);
        string anyId;
        using (var store = OpenStore(DbPath))
            anyId = store.GetSymbolIdsInSnapshot(session.ActiveSnapshotId!).First();
        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(impact.LurpImpact(symbol: anyId, max_depth: 0)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal("max_depth must be a positive integer.", ex.Message);
    }

    [Fact]
    public async Task Impact_Parity_WithHandlerShape()
    {
        var snap = await IndexInitialAsync();
        await using var session = CreateSession();
        var impact = new ImpactTool(session);
        string callerId;
        using (var store = OpenStore(DbPath))
            callerId = store.GetSymbolIdsInSnapshot(snap).First(id => store.GetSymbolInfo(id, snap)?.FullyQualifiedName?.Contains("ImpactProj.Foo.Caller") == true);

        var mcp = McpReplyReader.ReadImpact(impact.LurpImpact(symbol: callerId, direction: "downstream", kinds: CallsKind, max_depth: 3, limit: 50, include_groups: true));

        var cliResult = CapturingOutputSink.Capture(sink => ImpactHandler.Run([
            "--mode=impact",
            $"--symbol={callerId}",
            "--direction=downstream",
            "--kinds=Calls",
            "--max-depth=3",
            "--limit=50",
            "--include-groups",
            $"--output-dir={TestDir}",
            "--output=json"
        ], sink));
        Assert.Null(cliResult.Failure);
        using var cliDoc = JsonDocument.Parse(cliResult.Stdout);
        var cli = cliDoc.RootElement;

        Assert.Equal(cli.GetProperty("snapshot_id").GetString(), mcp.SnapshotId);
        Assert.Equal(CompactId(cli.GetProperty("symbol_id").GetString()!), mcp.SymbolId);
        Assert.Equal(cli.GetProperty("direction").GetString(), mcp.Direction);
        Assert.Equal(cli.GetProperty("frontier_count").GetInt32(), mcp.FrontierCount);
        Assert.Equal(cli.GetProperty("page").GetProperty("returned").GetInt32(), mcp.Returned);
        Assert.Equal(McpReplyReader.CliImpactSymbols(cli), mcp.Symbols);
        Assert.All(mcp.Symbols, symbol =>
        {
            Assert.True(symbol.Depth >= 1);
            Assert.NotEmpty(symbol.WitnessHops);
        });
        Assert.Equal(McpReplyReader.CliImpactGroups(cli), mcp.Groups);
    }

    [Fact]
    public async Task Mcp_EmptyDirection_IsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: "T:ImpactProj.Foo|ImpactProj", direction: "")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }

    [Fact]
    public async Task Mcp_UnknownKind_IsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: "T:ImpactProj.Foo|ImpactProj", kinds: ["Bogus"])));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }

    // R136: an empty filter is a rejection, not "no filter".
    [Fact]
    public async Task Mcp_EmptyKinds_IsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: "T:ImpactProj.Foo|ImpactProj", kinds: [])));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.StartsWith("kinds must name at least one edge kind. Use one of: ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_BlankKindsItem_IsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: "T:ImpactProj.Foo|ImpactProj", kinds: [""])));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.StartsWith("kinds must name at least one edge kind. Use one of: ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_KindsWithEmptyItem_IsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: "T:ImpactProj.Foo|ImpactProj", kinds: ["Calls", ""])));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal("kinds contains an empty item.", ex.Message);
    }

    [Fact]
    public async Task Mcp_EmptyProvenance_IsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: "T:ImpactProj.Foo|ImpactProj", provenance: [])));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.StartsWith("provenance must name at least one provenance. Use one of: ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_BlankProvenanceItem_IsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: "T:ImpactProj.Foo|ImpactProj", provenance: [""])));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.StartsWith("provenance must name at least one provenance. Use one of: ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_ProvenanceWithEmptyItem_IsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: "T:ImpactProj.Foo|ImpactProj", provenance: ["compiler_proved", ""])));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal("provenance contains an empty item.", ex.Message);
    }

    [Fact]
    public async Task Mcp_UnknownProvenance_IsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: "T:ImpactProj.Foo|ImpactProj", provenance: ["bogus"])));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }

    [Fact]
    public async Task Impact_GlobalImplementationRelationProvenance_ThrowsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: "T:ImpactProj.Foo|ImpactProj", provenance: ["global_implementation_relation"])));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("Unknown provenance 'global_implementation_relation' in provenance.", ex.Message);
        Assert.Contains("compiler_proved, framework_derived, possible, convention, name_candidate, runtime_unknown", ex.Message);
    }

    [Fact]
    public async Task Impact_ReceiverFilteredDispatchCandidateProvenance_ThrowsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpImpact(symbol: "T:ImpactProj.Foo|ImpactProj", provenance: ["receiver_filtered_dispatch_candidate"])));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("Unknown provenance 'receiver_filtered_dispatch_candidate' in provenance.", ex.Message);
    }

    [Fact]
    public async Task Mcp_KindsAreCaseInsensitive()
    {
        var snap = await IndexInitialAsync();
        await using var session = CreateSession();
        var impact = new ImpactTool(session);

        string callerId;
        using (var store = OpenStore(DbPath))
            callerId = store.GetSymbolIdsInSnapshot(snap).First(id => store.GetSymbolInfo(id, snap)?.FullyQualifiedName?.Contains("ImpactProj.Foo.Caller") == true);

        var lower = ReadImpact(impact.LurpImpact(symbol: callerId, direction: "downstream", kinds: ["calls"]));
        var upper = ReadImpact(impact.LurpImpact(symbol: callerId, direction: "downstream", kinds: ["Calls"]));
        var lowerTotal = lower.Page.Total!.Value;
        Assert.Equal(lowerTotal, upper.Page.Total!.Value);
        Assert.True(lowerTotal > 0);

        var provLower = ReadImpact(impact.LurpImpact(symbol: callerId, direction: "downstream", provenance: ["compiler_proved"]));
        var provUpper = ReadImpact(impact.LurpImpact(symbol: callerId, direction: "downstream", provenance: ["COMPILER_PROVED"]));
        var provLowerTotal = provLower.Page.Total!.Value;
        Assert.Equal(provLowerTotal, provUpper.Page.Total!.Value);
        Assert.True(provLowerTotal > 0);
    }
}
