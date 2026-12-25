using System.Text;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Workspace;
using Lurp.Tests.Mcp;

namespace Lurp.Tests;

/// <summary>
///     P08 contract: every delivered page of impact, context tier and dead-candidate reads
///     fits in 40,000 UTF-8 bytes on each surface (CLI JSON with its indentation and line
///     ending, CLI JSONL with every record and delimiter, MCP <c>content[0].text</c>). The
///     expected symbol sets, orders, witness paths and totals are derived by hand from the
///     generated fixtures, not from the code under test.
/// </summary>
public sealed class PagedResponseByteCapTests : ImpactIndexFixture
{
    private const int Cap = 40_000;
    private const string Pad = "WithAVeryLongDescriptiveNameThatMakesEachSymbolIdentifierLong";

    public enum Surface { CliJson, CliJsonl, Mcp }

    private sealed record PageInfo(int Returned, int? Total, int? Remaining, string? NextCursor, string? PageEnd);
    private sealed record HopView(string Source, string Target, string EdgeKind, int SiteCount, int SitesCount);
    private sealed record ItemView(
        string SymbolId,
        int DeclarationCount = 0,
        int[]? HopIndexes = null,
        int LocationsCount = 0,
        bool HasDeclarationSpan = false);
    private sealed record PagedView(
        int Bytes,
        PageInfo Page,
        List<ItemView> Items,
        List<HopView> Hops,
        int? GroupCountTotal,
        bool GroupsTruncated,
        int GroupsCount,
        int DeadCount,
        int UncertainCount,
        int UnresolvedCount);

    private McpSessionContext CreateSession() =>
        McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);

    [Fact]
    public async Task ImpactPage_WithCeilingAtItsExactBytes_Succeeds_AndOneBelowFails()
    {
        var snapshot = await IndexInitialAsync();
        var anchor = ResolveSymbolId(snapshot, "global::ImpactProj.Foo.Bar");
        await using var session = McpSessionContext.Create(
            [$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"],
            timeProvider: new FrozenTimeProvider());
        var tool = new ImpactTool(session);

        var unbounded = McpToolText.Of(tool.LurpImpact(symbol: anchor, direction: "upstream", kinds: ["Calls"], limit: 50));
        var bytes = Utf8(unbounded);
        Assert.True(bytes <= Cap, $"the trimmed page has {bytes} bytes; the cap is {Cap}");

        var exact = McpToolText.Of(tool.LurpImpact(symbol: anchor, direction: "upstream", kinds: ["Calls"], limit: 50, max_bytes: bytes));
        Assert.Equal(unbounded, exact);
        Assert.True(Utf8(exact) <= Cap);

        var trimmed = McpToolText.Of(tool.LurpImpact(symbol: anchor, direction: "upstream", kinds: ["Calls"], limit: 50, max_bytes: bytes - 1));
        Assert.True(Utf8(trimmed) <= bytes - 1);
        Assert.NotEqual(unbounded, trimmed);
        var facts = McpReplyReader.ReadImpact(trimmed);
        Assert.Equal("size", facts.Page.PageEnd);
    }

    private static int Utf8(string text) => Encoding.UTF8.GetByteCount(text);

    private static int? OptInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    private static string? OptString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static PageInfo ToPageInfo(JsonElement page) => new(
        page.GetProperty("returned").GetInt32(),
        OptInt(page, "total"), OptInt(page, "remaining"), OptString(page, "next_cursor"), OptString(page, "page_end"));

    private static PageInfo ToPageInfo(McpReplyReader.PageFact page) => new(
        page.Returned, page.Total, page.Remaining, page.NextCursor, page.PageEnd);

    private static (int Bytes, JsonElement Meta, List<JsonElement> Items) ParseCliSurface(
        string stdout, Surface surface, string itemType, string itemsProperty)
    {
        if (surface == Surface.CliJson)
        {
            using var document = JsonDocument.Parse(stdout);
            var root = document.RootElement.Clone();
            var rootItems = root.GetProperty(itemsProperty).EnumerateArray().Select(static item => item.Clone()).ToList();
            return (Utf8(stdout), root, rootItems);
        }

        var lines = stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        using var metaRecord = JsonDocument.Parse(lines[0]);
        Assert.Equal("meta", metaRecord.RootElement.GetProperty("type").GetString());
        var items = new List<JsonElement>();
        foreach (var line in lines.Skip(1))
        {
            using var record = JsonDocument.Parse(line);
            Assert.Equal(itemType, record.RootElement.GetProperty("type").GetString());
            items.Add(record.RootElement.GetProperty(itemType).Clone());
        }

        return (Utf8(stdout), metaRecord.RootElement.GetProperty("meta").Clone(), items);
    }

    private static PagedView ParseCliImpact(string stdout, Surface surface)
    {
        var (bytes, meta, items) = ParseCliSurface(stdout, surface, "symbol", "symbols");
        var hops = meta.GetProperty("hops").EnumerateArray().Select(static hop => new HopView(
            hop.GetProperty("source_symbol_id").GetString()!,
            hop.GetProperty("target_symbol_id").GetString()!,
            hop.GetProperty("edge_kind").GetString()!,
            hop.GetProperty("site_count").GetInt32(),
            hop.GetProperty("sites").GetArrayLength())).ToList();
        var itemViews = items.Select(static item => new ItemView(
            item.GetProperty("symbol_id").GetString()!,
            HopIndexes: item.GetProperty("witness_path").GetProperty("hop_indexes")
                .EnumerateArray().Select(static index => index.GetInt32()).ToArray())).ToList();
        var groupsCount = meta.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array
            ? groups.GetArrayLength()
            : 0;
        var groupsTruncated = meta.TryGetProperty("groups_truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True;
        return new PagedView(bytes, ToPageInfo(meta.GetProperty("page")), itemViews, hops,
            OptInt(meta, "group_count_total"), groupsTruncated, groupsCount, 0, 0, 0);
    }

    private static PagedView ParseMcpImpact(string text)
    {
        var facts = McpReplyReader.ReadImpact(text);
        var hops = facts.Hops.Select(static hop => new HopView(
            hop.SourceSymbolId, hop.TargetSymbolId, hop.EdgeKind, hop.SiteCount, hop.Sites.Length)).ToList();
        var items = facts.Symbols.Select(static symbol => new ItemView(symbol.SymbolId, HopIndexes: symbol.HopIndexes)).ToList();
        return new PagedView(Utf8(text), ToPageInfo(facts.Page), items, hops,
            facts.GroupsTotal, facts.GroupsTruncated, facts.Groups.Length, 0, 0, 0);
    }

    private static PagedView ParseCliDead(string stdout, Surface surface)
    {
        var (bytes, meta, items) = ParseCliSurface(stdout, surface, "candidate", "candidates");
        var itemViews = items.Select(static item =>
        {
            var locations = item.TryGetProperty("locations", out var value) && value.ValueKind == JsonValueKind.Array
                ? value.GetArrayLength()
                : 0;
            var hasSpan = item.TryGetProperty("declaration_span", out var span) && span.ValueKind == JsonValueKind.Object;
            return new ItemView(
                item.GetProperty("symbol_id").GetString()!,
                DeclarationCount: item.GetProperty("declaration_count").GetInt32(),
                LocationsCount: locations,
                HasDeclarationSpan: hasSpan);
        }).ToList();
        return new PagedView(bytes, ToPageInfo(meta.GetProperty("page")), itemViews, [],
            null, false, 0,
            meta.GetProperty("dead_count").GetInt32(),
            meta.GetProperty("uncertain_count").GetInt32(),
            meta.GetProperty("unresolved_count").GetInt32());
    }

    private static PagedView ParseMcpDead(string text)
    {
        var facts = McpReplyReader.ReadDeadCandidates(text);
        var items = facts.Candidates.Select(static candidate =>
        {
            var locations = candidate.ExtraLocations?.Length
                            ?? (candidate.Document is not null ? candidate.Locations.Length : 0);
            return new ItemView(
                candidate.SymbolId,
                DeclarationCount: candidate.DeclarationCount,
                LocationsCount: locations,
                HasDeclarationSpan: locations > 0);
        }).ToList();
        return new PagedView(Utf8(text), ToPageInfo(facts.Page), items, [],
            null, false, 0, facts.DeadCount, facts.UncertainCount, facts.UnresolvedCount);
    }

    private static List<PagedView> Follow(Func<string?, PagedView> fetch)
    {
        var pages = new List<PagedView>();
        string? cursor = null;
        do
        {
            var page = fetch(cursor);
            pages.Add(page);
            Assert.True(page.Bytes <= Cap, $"page {pages.Count} has {page.Bytes} bytes; the cap is {Cap}");
            cursor = page.Page.NextCursor;
            Assert.True(pages.Count < 500, "the cursor does not advance");
        } while (cursor != null);

        return pages;
    }

    // ---------------------------------------------------------------- impact

    /// <summary>
    ///     Depth-3 upstream fan-in into <c>Target.Hit</c>: 8 level-1 callers, each with 4
    ///     level-2 callers, each with one level-3 caller (72 symbols). Every caller calls its
    ///     callee 6 times, so each hop carries 6 sites. Each symbol has exactly one caller
    ///     chain, so its witness path is fixed by construction.
    /// </summary>
    private async Task<(string Anchor, List<string> Expected, Dictionary<string, (string Source, string Target)[]> Chains)> IndexFanInAsync()
    {
        var files = new Dictionary<string, string>
        {
            ["Target.cs"] = "namespace Fan; public class Target { public void Hit() { } }"
        };
        var six = (string call) => string.Concat(Enumerable.Repeat(call + " ", 6));
        for (var i = 0; i < 8; i++)
        {
            var level2 = string.Join("\n", Enumerable.Range(0, 4).Select(j =>
                $"    public void Level2Method{i}x{j}{Pad}(Level1Caller{i}{Pad} c, Target t) {{ {six($"c.Level1Method{i}{Pad}(t);")}}}"));
            var level3 = string.Join("\n", Enumerable.Range(0, 4).Select(j =>
                $"    public void Level3Method{i}x{j}{Pad}(Level2Caller{i}{Pad} c, Level1Caller{i}{Pad} b, Target t) {{ {six($"c.Level2Method{i}x{j}{Pad}(b, t);")}}}"));
            files[$"Chain{i}.cs"] = $$"""
                namespace Fan;
                public class Level1Caller{{i}}{{Pad}}
                {
                    public void Level1Method{{i}}{{Pad}}(Target t) { {{six("t.Hit();")}} }
                }
                public class Level2Caller{{i}}{{Pad}}
                {
                {{level2}}
                }
                public class Level3Caller{{i}}{{Pad}}
                {
                {{level3}}
                }
                """;
        }

        var snapshot = await IndexFullAsync("Fan", files);
        var anchor = ResolveSymbolId(snapshot, "global::Fan.Target.Hit");
        var level1 = new List<string>();
        var level2Ids = new List<string>();
        var level3Ids = new List<string>();
        var chains = new Dictionary<string, (string, string)[]>(StringComparer.Ordinal);
        for (var i = 0; i < 8; i++)
        {
            var l1 = ResolveSymbolId(snapshot, $"global::Fan.Level1Caller{i}{Pad}.Level1Method{i}{Pad}");
            level1.Add(l1);
            chains[l1] = [(l1, anchor)];
            for (var j = 0; j < 4; j++)
            {
                var l2 = ResolveSymbolId(snapshot, $"global::Fan.Level2Caller{i}{Pad}.Level2Method{i}x{j}{Pad}");
                var l3 = ResolveSymbolId(snapshot, $"global::Fan.Level3Caller{i}{Pad}.Level3Method{i}x{j}{Pad}");
                level2Ids.Add(l2);
                level3Ids.Add(l3);
                chains[l2] = [(l1, anchor), (l2, l1)];
                chains[l3] = [(l1, anchor), (l2, l1), (l3, l2)];
            }
        }

        // Contract order: depth first, then symbol ID (ordinal).
        var expected = level1.Order(StringComparer.Ordinal)
            .Concat(level2Ids.Order(StringComparer.Ordinal))
            .Concat(level3Ids.Order(StringComparer.Ordinal))
            .ToList();
        return (anchor, expected, chains);
    }

    private PagedView FetchImpact(Surface surface, ImpactTool tool, string anchor, string? cursor, int limit)
    {
        if (surface == Surface.Mcp)
            return ParseMcpImpact(McpToolText.Of(tool.LurpImpact(symbol: anchor, direction: "upstream", kinds: ["Calls"], limit: limit, cursor: cursor, include_groups: true)));

        var args = new List<string>
        {
            "--mode=impact", $"--symbol={anchor}", "--direction=upstream", "--kinds=Calls", $"--limit={limit}",
            "--include-groups", $"--output-dir={TestDir}", surface == Surface.CliJson ? "--output=json" : "--output=jsonl"
        };
        if (cursor != null)
            args.Add($"--cursor={cursor}");
        var result = CapturingOutputSink.Capture(sink => ImpactHandler.Run([.. args], sink));
        Assert.Null(result.Failure);
        return ParseCliImpact(result.Stdout, surface);
    }

    [Fact]
    public async Task Impact_PagesFitTheCap_FollowTheContractOrder_AndShareOneHopTable()
    {
        var (anchor, expected, chains) = await IndexFanInAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        foreach (var surface in Enum.GetValues<Surface>())
        {
            var pages = Follow(cursor => FetchImpact(surface, tool, anchor, cursor, 50));
            var lookups = chains.ToDictionary(pair => surface == Surface.Mcp ? McpReplyReader.CompactId(pair.Key) : pair.Key, pair => pair.Value, StringComparer.Ordinal);

            // The first page of 50 symbols passes the cap, so the cap ends it early.
            var first = pages[0].Page;
            Assert.Equal("size", first.PageEnd);
            Assert.True(pages[0].Items.Count < 50, $"{surface}: the first page holds {pages[0].Items.Count} symbols");
            Assert.Equal(pages[0].Items.Count, first.Returned);

            string Id(string value) => surface == Surface.Mcp ? McpReplyReader.CompactId(value) : value;
            Assert.Equal(expected.Select(Id).ToList(), pages.SelectMany(page => page.Items).Select(item => item.SymbolId).ToList());

            foreach (var page in pages)
            {
                var keys = page.Hops.Select(hop => (hop.Source, hop.Target, hop.EdgeKind)).ToList();
                Assert.Equal(keys.Count, keys.Distinct().Count());

                foreach (var symbol in page.Items)
                {
                    var hops = symbol.HopIndexes!.Select(index => page.Hops[index]).ToList();
                    var symbolId = symbol.SymbolId;
                    var key = surface == Surface.Mcp ? McpReplyReader.CompactId(symbolId) : symbolId;
                    var chain = lookups[key];
                    Assert.Equal(chain.Select(link => (Id(link.Source), Id(link.Target), "Calls")),
                        hops.Select(hop => (hop.Source, hop.Target, hop.EdgeKind)));
                    Assert.All(hops, hop => Assert.Equal(6, hop.SiteCount));
                    Assert.All(hops, hop => Assert.Equal(6, hop.SitesCount));
                }

                // Every hop of the table is used by a symbol of the page.
                var used = page.Items.SelectMany(static symbol => symbol.HopIndexes!).ToHashSet();
                Assert.Equal(Enumerable.Range(0, keys.Count), used.Order());
            }

            Assert.Null(pages[^1].Page.NextCursor);
            Assert.Null(pages[^1].Page.PageEnd);
        }
    }

    /// <summary>
    ///     60 callers of <c>Target</c> whose symbol IDs are about 900 characters long: the 50
    ///     first-page groups alone pass the cap, so the page keeps one symbol and trims the
    ///     groups. The fixture gives 60 distinct first hops.
    /// </summary>
    [Fact]
    public async Task Impact_FirstPageTrimsGroupsWhenTheyLeaveNoRoomForASymbol()
    {
        var longClass = "Owner" + string.Concat(Enumerable.Repeat("LongClassNameSegment", 15));
        var longMethod = "Caller" + string.Concat(Enumerable.Repeat("LongMethodNameSegment", 21));
        var methods = string.Join("\n", Enumerable.Range(0, 60).Select(i => $"public void {longMethod}{i:D2}() {{ Target(); }}"));
        var snapshot = await IndexFullAsync("Wide", new Dictionary<string, string>
        {
            ["Wide.cs"] = $"namespace Wide; public class {longClass} {{ public void Target() {{ }} {methods} }}"
        });
        var target = ResolveSymbolId(snapshot, $"global::Wide.{longClass}.Target");
        Assert.True(target.Length > 300);
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        foreach (var surface in Enum.GetValues<Surface>())
        {
            var pages = Follow(cursor => FetchImpact(surface, tool, target, cursor, 50));
            var first = pages[0];
            Assert.Single(first.Items);
            Assert.Equal(60, first.GroupCountTotal!.Value);
            Assert.True(first.GroupsTruncated);
            Assert.InRange(first.GroupsCount, 1, 49);
            Assert.Equal("size", first.Page.PageEnd);
            Assert.Equal(60, pages.Sum(page => page.Items.Count));
        }
    }

    /// <summary>
    ///     The trimming order when even one symbol does not fit: groups first, then semantic
    ///     causes, then the sites of each hop. The measure function charges the page only for
    ///     the parts under test, so each step is forced.
    /// </summary>
    [Fact]
    public async Task Impact_TrimsGroupsThenCausesThenSites()
    {
        await IndexInitialAsync();
        var snapshot = await IndexSecondAsync();
        var barId = ResolveSymbolId(snapshot, "global::ImpactProj.Foo.Bar");
        using var store = OpenStore(DbPath);
        var reachability = new ImpactReachability(store, snapshot, store);
        var traced = reachability.Trace(barId, ImpactDirection.Upstream, 3);
        var causes = store.GetSemanticChangesForSymbol(snapshot, barId);
        Assert.NotEmpty(causes);

        ImpactResponse Build(Func<ImpactResponse, int> measure) => ImpactPaging.BuildSymbolsResponse(
            snapshot, new { }, barId, ImpactDirection.Upstream, 3, traced, reachability, causes, 0, 50, "fp", "impact", measure,
            includeGroups: true);

        var noMetadata = Build(response => response.groups!.Count > 0 || response.semantic_causes.Count > 0 ? int.MaxValue : 0);
        Assert.Single(noMetadata.symbols);
        Assert.Empty(noMetadata.groups!);
        Assert.True(noMetadata.groups_truncated);
        Assert.Empty(noMetadata.semantic_causes);
        Assert.True(noMetadata.semantic_causes_truncated);

        var noSites = Build(response => response.groups!.Count > 0 || response.semantic_causes.Count > 0
            || response.hops.Any(hop => hop.sites.Count > 0) ? int.MaxValue : 0);
        Assert.Single(noSites.symbols);
        Assert.All(noSites.hops, hop => Assert.Empty(hop.sites));
        Assert.Contains(noSites.hops, hop => hop.site_count > 0);
    }

    [Fact]
    public async Task Impact_TrimsSymbolsThenImplementers()
    {
        await IndexInitialAsync();
        var snapshot = await IndexSecondAsync();
        var barId = ResolveSymbolId(snapshot, "global::ImpactProj.Foo.Bar");
        using var store = OpenStore(DbPath);
        var reachability = new ImpactReachability(store, snapshot, store);
        var traced = reachability.Trace(barId, ImpactDirection.Upstream, 3);
        var causes = store.GetSemanticChangesForSymbol(snapshot, barId);
        Assert.NotEmpty(causes);
        Assert.True(traced.Symbols.Count > 1);
        var implementers = Enumerable.Range(0, 5)
            .Select(static index => new ImpactImplementerJson($"M:Impl{index}.Bar|A", "compiler_proved", "Impl.cs", index + 1))
            .ToList();

        ImpactResponse Build(Func<ImpactResponse, int> measure) => ImpactPaging.BuildSymbolsResponse(
            snapshot, new { }, barId, ImpactDirection.Upstream, 3, traced, reachability, causes, 0, 50, "fp", "impact", measure,
            includeGroups: true, budget: 10, implementers: implementers);

        var fewerSymbols = Build(static response => response.symbols.Count > 1 ? 11 : 0);
        Assert.Single(fewerSymbols.symbols);
        Assert.Equal(implementers, fewerSymbols.implementers);

        var fewerImplementers = Build(static response => response.symbols.Count + (3 * response.implementers!.Count));
        Assert.Single(fewerImplementers.symbols);
        Assert.Equal(implementers.Take(3), fewerImplementers.implementers);
        Assert.Equal(5, fewerImplementers.implementers_total);
        Assert.NotEmpty(fewerImplementers.groups!);
        Assert.Equal(causes.Count, fewerImplementers.semantic_causes.Count);
        Assert.NotNull(fewerImplementers.page.next_cursor);
    }

    // ---------------------------------------------------------------- dead candidates

    private const int DeadTypes = 60;
    private const int WideParts = 400;

    /// <summary>
    ///     60 internal static classes, each with one internal static method that nothing
    ///     calls, plus one internal partial class with 400 parts. By hand: 121 candidates
    ///     (61 types and 60 methods), all proved dead; the partial class has 400 declarations.
    /// </summary>
    private async Task<(List<string> Expected, string WideId)> IndexDeadAsync()
    {
        var classes = string.Join("\n", Enumerable.Range(0, DeadTypes).Select(i =>
            $"internal static class DeadHolder{i:D2}{Pad} {{ internal static void UnusedMethod{i:D2}{Pad}() {{ }} }}"));
        var parts = string.Join("\n", Enumerable.Repeat($"internal partial class WidePartial{Pad} {{ }}", WideParts));
        var snapshot = await IndexFullAsync("Dead", new Dictionary<string, string>
        {
            ["Dead.cs"] = "namespace Dead;\n" + classes,
            ["Wide.cs"] = "namespace Dead;\n" + parts
        });

        var expected = new List<string>();
        for (var i = 0; i < DeadTypes; i++)
        {
            expected.Add(ResolveSymbolId(snapshot, $"global::Dead.DeadHolder{i:D2}{Pad}"));
            expected.Add(ResolveSymbolId(snapshot, $"global::Dead.DeadHolder{i:D2}{Pad}.UnusedMethod{i:D2}{Pad}"));
        }

        var wide = ResolveSymbolId(snapshot, $"global::Dead.WidePartial{Pad}");
        expected.Add(wide);
        // Contract: keyset order by symbol_id ascending (ordinal).
        return (expected.Order(StringComparer.Ordinal).ToList(), wide);
    }

    private PagedView FetchDead(Surface surface, DeadCandidatesTool tool, string? cursor, int limit)
    {
        if (surface == Surface.Mcp)
            return ParseMcpDead(McpToolText.Of(tool.LurpDeadCandidates(limit: limit, cursor: cursor, max_bytes: 4000)));

        var args = new List<string>
        {
            "--mode=dead-candidates", $"--limit={limit}", $"--output-dir={TestDir}",
            surface == Surface.CliJson ? "--output=json" : "--output=jsonl"
        };
        if (cursor != null)
            args.Add($"--cursor={cursor}");
        var result = CapturingOutputSink.Capture(sink => DeadCandidatesHandler.Run([.. args], sink));
        Assert.Null(result.Failure);
        return ParseCliDead(result.Stdout, surface);
    }

    [Theory]
    [InlineData(Surface.CliJson, 50)]
    [InlineData(Surface.CliJsonl, 200)]
    [InlineData(Surface.Mcp, 200)]
    public async Task DeadCandidates_PagesFitTheCap_KeepExactTotals_AndCutOneHugeCandidate(Surface surface, int limit)
    {
        var (expected, wideId) = await IndexDeadAsync();
        await using var session = CreateSession();
        var tool = new DeadCandidatesTool(session);

        var pages = Follow(cursor => FetchDead(surface, tool, cursor, limit));

        Assert.Equal("size", pages[0].Page.PageEnd);
        Assert.True(pages[0].Items.Count < limit);
        Assert.Null(pages[^1].Page.PageEnd);
        Assert.All(pages.SkipLast(1), page => Assert.Equal("size", page.Page.PageEnd));

        foreach (var page in pages)
        {
            Assert.Equal(121, page.Page.Total);
            Assert.Equal(121, page.DeadCount);
            Assert.Equal(0, page.UncertainCount);
            Assert.Equal(0, page.UnresolvedCount);
        }

        string Id(string value) => surface == Surface.Mcp ? McpReplyReader.CompactId(value) : value;
        Assert.Equal(expected.Select(Id).ToList(), pages.SelectMany(page => page.Items).Select(item => item.SymbolId).ToList());

        var widePage = Assert.Single(pages, page => page.Items.Any(item => item.SymbolId == Id(wideId)));
        var wide = Assert.Single(widePage.Items);
        Assert.Equal(WideParts, wide.DeclarationCount);
        Assert.InRange(wide.LocationsCount, 0, WideParts - 1);
        Assert.True(wide.HasDeclarationSpan);
    }

}
