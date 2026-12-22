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

    private sealed record Page(int Bytes, JsonElement Meta, List<JsonElement> Items);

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
        using var trimmedDocument = JsonDocument.Parse(trimmed);
        Assert.Equal("size", trimmedDocument.RootElement.GetProperty("page").GetProperty("page_end").GetString());
    }

    private static int Utf8(string text) => Encoding.UTF8.GetByteCount(text);

    private static Page ParseCli(string stdout, Surface surface, string itemType, string itemsProperty)
    {
        if (surface == Surface.CliJson)
        {
            using var document = JsonDocument.Parse(stdout);
            var root = document.RootElement.Clone();
            return new Page(Utf8(stdout), root, [.. root.GetProperty(itemsProperty).EnumerateArray()]);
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

        return new Page(Utf8(stdout), metaRecord.RootElement.GetProperty("meta").Clone(), items);
    }

    private static Page ParseMcp(string text, string itemsProperty, string? envelopeProperty = null)
    {
        using var document = JsonDocument.Parse(text);
        var root = envelopeProperty is null ? document.RootElement.Clone() : document.RootElement.GetProperty(envelopeProperty).Clone();
        return new Page(Utf8(text), root, [.. root.GetProperty(itemsProperty).EnumerateArray()]);
    }

    private static string? NextCursor(JsonElement meta, string cursorPath) =>
        meta.GetProperty("page").GetProperty("next_cursor").GetString();

    private static List<Page> Follow(Func<string?, Page> fetch, string cursorPath)
    {
        var pages = new List<Page>();
        string? cursor = null;
        do
        {
            var page = fetch(cursor);
            pages.Add(page);
            Assert.True(page.Bytes <= Cap, $"page {pages.Count} has {page.Bytes} bytes; the cap is {Cap}");
            cursor = NextCursor(page.Meta, cursorPath);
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

    private Page FetchImpact(Surface surface, ImpactTool tool, string anchor, string? cursor, int limit)
    {
        if (surface == Surface.Mcp)
            return ParseMcp(McpToolText.Of(tool.LurpImpact(symbol: anchor, direction: "upstream", kinds: ["Calls"], limit: limit, cursor: cursor, include_groups: true)), "symbols");

        var args = new List<string>
        {
            "--mode=impact", $"--symbol={anchor}", "--direction=upstream", "--kinds=Calls", $"--limit={limit}",
            "--include-groups", $"--output-dir={TestDir}", surface == Surface.CliJson ? "--output=json" : "--output=jsonl"
        };
        if (cursor != null)
            args.Add($"--cursor={cursor}");
        var result = CapturingOutputSink.Capture(sink => ImpactHandler.Run([.. args], sink));
        Assert.Null(result.Failure);
        return ParseCli(result.Stdout, surface, "symbol", "symbols");
    }

    [Fact]
    public async Task Impact_PagesFitTheCap_FollowTheContractOrder_AndShareOneHopTable()
    {
        var (anchor, expected, chains) = await IndexFanInAsync();
        await using var session = CreateSession();
        var tool = new ImpactTool(session);

        foreach (var surface in Enum.GetValues<Surface>())
        {
            var pages = Follow(cursor => FetchImpact(surface, tool, anchor, cursor, 50), "page");

            // The first page of 50 symbols passes the cap, so the cap ends it early.
            var first = pages[0].Meta.GetProperty("page");
            Assert.Equal("size", first.GetProperty("page_end").GetString());
            Assert.True(pages[0].Items.Count < 50, $"{surface}: the first page holds {pages[0].Items.Count} symbols");
            Assert.Equal(pages[0].Items.Count, first.GetProperty("returned").GetInt32());

            Assert.Equal(expected, pages.SelectMany(page => page.Items).Select(item => item.GetProperty("symbol_id").GetString()!).ToList());

            foreach (var page in pages)
            {
                var keys = page.Meta.GetProperty("hops").EnumerateArray()
                    .Select(hop => (hop.GetProperty("source_symbol_id").GetString(), hop.GetProperty("target_symbol_id").GetString(), hop.GetProperty("edge_kind").GetString()))
                    .ToList();
                Assert.Equal(keys.Count, keys.Distinct().Count());

                foreach (var symbol in page.Items)
                {
                    var hops = ImpactJson.WitnessHops(page.Meta, symbol);
                    var chain = chains[symbol.GetProperty("symbol_id").GetString()!];
                    Assert.Equal(chain.Select(link => (link.Source, link.Target, "Calls")),
                        hops.Select(hop => (hop.GetProperty("source_symbol_id").GetString()!, hop.GetProperty("target_symbol_id").GetString()!, hop.GetProperty("edge_kind").GetString()!)));
                    Assert.All(hops, hop => Assert.Equal(6, hop.GetProperty("site_count").GetInt32()));
                    Assert.All(hops, hop => Assert.Equal(6, hop.GetProperty("sites").GetArrayLength()));
                }

                // Every hop of the table is used by a symbol of the page.
                var used = page.Items.SelectMany(symbol => symbol.GetProperty("witness_path").GetProperty("hop_indexes").EnumerateArray().Select(index => index.GetInt32())).ToHashSet();
                Assert.Equal(Enumerable.Range(0, keys.Count), used.Order());
            }

            Assert.Equal(JsonValueKind.Null, pages[^1].Meta.GetProperty("page").GetProperty("next_cursor").ValueKind);
            Assert.Equal(JsonValueKind.Null, pages[^1].Meta.GetProperty("page").GetProperty("page_end").ValueKind);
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
            var pages = Follow(cursor => FetchImpact(surface, tool, target, cursor, 50), "page");
            var first = pages[0];
            Assert.Single(first.Items);
            Assert.Equal(60, first.Meta.GetProperty("group_count_total").GetInt32());
            Assert.True(first.Meta.GetProperty("groups_truncated").GetBoolean());
            var groups = first.Meta.GetProperty("groups").GetArrayLength();
            Assert.InRange(groups, 1, 49);
            Assert.Equal("size", first.Meta.GetProperty("page").GetProperty("page_end").GetString());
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

    private Page FetchDead(Surface surface, DeadCandidatesTool tool, string? cursor, int limit)
    {
        if (surface == Surface.Mcp)
            return ParseMcp(McpToolText.Of(tool.LurpDeadCandidates(limit: limit, cursor: cursor)), "candidates");

        var args = new List<string>
        {
            "--mode=dead-candidates", $"--limit={limit}", $"--output-dir={TestDir}",
            surface == Surface.CliJson ? "--output=json" : "--output=jsonl"
        };
        if (cursor != null)
            args.Add($"--cursor={cursor}");
        var result = CapturingOutputSink.Capture(sink => DeadCandidatesHandler.Run([.. args], sink));
        Assert.Null(result.Failure);
        return ParseCli(result.Stdout, surface, "candidate", "candidates");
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

        var pages = Follow(cursor => FetchDead(surface, tool, cursor, limit), "next_cursor");

        Assert.Equal("size", pages[0].Meta.GetProperty("page").GetProperty("page_end").GetString());
        Assert.True(pages[0].Items.Count < limit);
        Assert.Equal(JsonValueKind.Null, pages[^1].Meta.GetProperty("page").GetProperty("page_end").ValueKind);
        Assert.All(pages.SkipLast(1), page => Assert.Equal("size", page.Meta.GetProperty("page").GetProperty("page_end").GetString()));

        foreach (var page in pages)
        {
            Assert.Equal(121, page.Meta.GetProperty("page").GetProperty("total").GetInt32());
            Assert.Equal(121, page.Meta.GetProperty("dead_count").GetInt32());
            Assert.Equal(0, page.Meta.GetProperty("uncertain_count").GetInt32());
            Assert.Equal(0, page.Meta.GetProperty("unresolved_count").GetInt32());
        }

        Assert.Equal(expected, pages.SelectMany(page => page.Items).Select(item => item.GetProperty("symbol_id").GetString()!).ToList());

        var widePage = Assert.Single(pages, page => page.Items.Any(item => item.GetProperty("symbol_id").GetString() == wideId));
        var wide = Assert.Single(widePage.Items);
        Assert.Equal(WideParts, wide.GetProperty("declaration_count").GetInt32());
        Assert.InRange(wide.GetProperty("locations").GetArrayLength(), 0, WideParts - 1);
        Assert.Equal(JsonValueKind.Object, wide.GetProperty("declaration_span").ValueKind);
    }

}
