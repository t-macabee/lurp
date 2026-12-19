using System.Text.Json;
using Lurp.Handlers;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class QueryRouteTests : QueryFixture
{
    private static Dictionary<string, string> RouteSources() => new()
    {
        ["Routes.cs"] = string.Join('\n',
            "namespace Q;",
            "",
            "public interface IGo { void Go(); }",
            "public class Base { public virtual void Go() { } }",
            "public class Anchor : Base, IGo { public override void Go() { } }",
            "public class Derived : Anchor { public override void Go() { base.Go(); } }",
            "public class Contract { public void Run(IGo g) => g.Go(); }",
            "public class Override { public void Run(Base b) => b.Go(); }",
            "public class Sibling : Base { }",
            "public class Direct { public void Run(Anchor a) => a.Go(); }",
            "public class Request { }",
            "public class Route { }",
            "public class Sender { public void Send() { } }",
            "")
    };

    private static List<JsonElement> RowsOf(JsonElement root) =>
        root.GetProperty("rows").EnumerateArray().Select(static row => row.Clone()).ToList();

    private static (string Direction, string Route, string Relation, string Far) RowLine(JsonElement row) =>
        (row.GetProperty("direction").GetString()!,
            row.GetProperty("dispatch_route").GetString()!,
            row.GetProperty("relation").GetString()!,
            row.GetProperty("symbol").GetProperty("symbol_id").GetString()!);

    private static void AssertCount(JsonElement count, int matched, int excluded, int shown, int remaining, bool exact)
    {
        Assert.Equal(matched, count.GetProperty("matched").GetInt32());
        Assert.Equal(excluded, count.GetProperty("excluded").GetInt32());
        Assert.Equal(shown, count.GetProperty("shown").GetInt32());
        Assert.Equal(0, count.GetProperty("shortened").GetInt32());
        Assert.Equal(remaining, count.GetProperty("remaining").GetInt32());
        Assert.Equal(exact, count.GetProperty("exact").GetBoolean());
    }

    [Fact]
    public async Task FourRoutes()
    {
        var snapshotId = await IndexFullAsync(ProjectName, RouteSources());
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var direct = SymbolIdOf(snapshotId, "M:Q.Direct.Run(Q.Anchor)");
        var contract = SymbolIdOf(snapshotId, "M:Q.Contract.Run(Q.IGo)");
        var viaOverride = SymbolIdOf(snapshotId, "M:Q.Override.Run(Q.Base)");
        var request = SymbolIdOf(snapshotId, "T:Q.Request");
        var route = SymbolIdOf(snapshotId, "T:Q.Route");
        var sender = SymbolIdOf(snapshotId, "M:Q.Sender.Send");
        var igoGo = SymbolIdOf(snapshotId, "M:Q.IGo.Go");
        var baseGo = SymbolIdOf(snapshotId, "M:Q.Base.Go");
        var assembly = AssemblyOf(anchor);

        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", igoGo), ("@dst", anchor)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", baseGo), ("@dst", anchor)));
        Assert.Equal("Interface", Sql<string>(
            "SELECT json_extract(ss.metadata_json, '$.type_kind') FROM snapshot_symbols ss WHERE ss.snapshot_id = @s AND ss.symbol_id = @id;",
            ("@s", snapshotId), ("@id", SymbolIdOf(snapshotId, "T:Q.IGo"))));
        Assert.Equal("Class", Sql<string>(
            "SELECT json_extract(ss.metadata_json, '$.type_kind') FROM snapshot_symbols ss WHERE ss.snapshot_id = @s AND ss.symbol_id = @id;",
            ("@s", snapshotId), ("@id", SymbolIdOf(snapshotId, "T:Q.Base"))));

        SeedCalls(snapshotId, [(request, anchor)], assembly, "Handles");
        SeedCalls(snapshotId, [(route, anchor)], assembly, "RoutesTo");
        SeedCalls(snapshotId, [(sender, request)], assembly, "Calls");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = @kind;",
            ("@s", snapshotId), ("@src", request), ("@dst", anchor), ("@kind", "Handles")));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = @kind;",
            ("@s", snapshotId), ("@src", route), ("@dst", anchor), ("@kind", "RoutesTo")));

        using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming", "--limit=500");
        var root = document.RootElement;
        var rows = RowsOf(root);
        var lines = rows.Select(RowLine).ToList();

        Assert.Contains(("incoming", "direct", "Calls", direct), lines);
        Assert.Contains(("incoming", "via_contract", "Calls", contract), lines);
        Assert.Contains(("incoming", "via_override", "Calls", viaOverride), lines);
        Assert.Contains(("incoming", "via_framework", "Handles", request), lines);
        Assert.Contains(("incoming", "via_framework", "RoutesTo", route), lines);
        Assert.Contains(("incoming", "via_framework", "Calls", sender), lines);
        Assert.Contains(("incoming", "via_contract", "MayDispatchTo", igoGo), lines);
        Assert.Contains(("incoming", "via_override", "MayDispatchTo", baseGo), lines);
        Assert.Equal(rows.Count, lines.Distinct().Count());

        var counts = root.GetProperty("counts");
        AssertCount(counts.GetProperty("relationships"), rows.Count, 0, rows.Count, 0, true);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("next_cursor").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("page_end").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("facets").ValueKind);
    }

    [Fact]
    public async Task HubSplit()
    {
        static string CallerSource(string className, int start, int count)
        {
            var callers = string.Join('\n', Enumerable.Range(start, count).Select(index =>
                $"    public static void I{index:D3}(global::Q.IGo g) => g.Go();"));
            return string.Join('\n',
                "namespace Q;",
                $"public static class {className}",
                "{",
                callers,
                "}",
                "");
        }

        CreateProject("Core", new Dictionary<string, string>
        {
            ["Hub.cs"] = string.Join('\n',
                "namespace Q;",
                "public interface IGo { void Go(); }",
                "public class Anchor : IGo { public void Go() { } }",
                CallerSource("CoreCallers", 0, 17))
        });
        CreateProject("App", new Dictionary<string, string>
        {
            ["Callers.cs"] = CallerSource("AppCallers", 17, 17)
        }, projectReferences: ["Core"]);
        CreateProject("Tools", new Dictionary<string, string>
        {
            ["Callers.cs"] = CallerSource("ToolsCallers", 34, 17)
        }, projectReferences: ["Core"]);
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var igoGo = SymbolIdOf(snapshotId, "M:Q.IGo.Go");
        var coreAssembly = AssemblyOf(anchor);
        var appAssembly = AssemblyOf(SymbolIdOf(snapshotId, "T:Q.AppCallers"));
        var toolsAssembly = AssemblyOf(SymbolIdOf(snapshotId, "T:Q.ToolsCallers"));
        Assert.Equal("Core", MetadataReferenceIdentity.SimpleName(coreAssembly));
        Assert.Equal("App", MetadataReferenceIdentity.SimpleName(appAssembly));
        Assert.Equal("Tools", MetadataReferenceIdentity.SimpleName(toolsAssembly));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", igoGo), ("@dst", anchor)));
        Assert.Equal(51L, Sql<long>(
            "SELECT COUNT(DISTINCT source_symbol_id) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @src AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", igoGo)));

        SeedCalls(snapshotId,
            Enumerable.Range(0, 4001).Select(index => (SyntheticId("Direct", index,
                index % 3 == 0 ? coreAssembly : index % 3 == 1 ? appAssembly : toolsAssembly), anchor)).ToList(),
            coreAssembly);
        Assert.Equal(4001L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @dst AND kind = 'Calls' AND source_symbol_id LIKE '%Direct.S%';",
            ("@s", snapshotId), ("@dst", anchor)));

        using (var all = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming", "--relations=Calls", "--limit=10"))
        {
            var root = all.RootElement;
            var rows = RowsOf(root);
            Assert.Equal(10, rows.Count);
            Assert.All(rows, row => Assert.Equal("direct", row.GetProperty("dispatch_route").GetString()));
            var counts = root.GetProperty("counts");
            AssertCount(counts.GetProperty("symbols"), 4052, 0, 10, 4042, true);
            AssertCount(counts.GetProperty("relationships"), 4052, 0, 10, 4042, true);
            AssertCount(counts.GetProperty("sites"), 4052, 0, 10, 4042, true);
            Assert.Equal("limit", root.GetProperty("page").GetProperty("page_end").GetString());
            Assert.Equal(JsonValueKind.String, root.GetProperty("page").GetProperty("next_cursor").ValueKind);
        }

        using (var polymorphic = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
                         "--relations=Calls", "--dispatch=polymorphic", "--limit=500"))
        {
            var root = polymorphic.RootElement;
            var rows = RowsOf(root);
            Assert.InRange(rows.Count, 1, 50);
            Assert.All(rows, row => Assert.Equal("Calls", row.GetProperty("relation").GetString()));
            Assert.All(rows, row => Assert.Equal("via_contract", row.GetProperty("dispatch_route").GetString()));
            var counts = root.GetProperty("counts");
            AssertCount(counts.GetProperty("relationships"), 51, 4001, rows.Count, 51 - rows.Count, true);
            Assert.Equal("size", root.GetProperty("page").GetProperty("page_end").GetString());
            Assert.Equal(JsonValueKind.String, root.GetProperty("page").GetProperty("next_cursor").ValueKind);
        }

        using (var grouped = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
                         "--relations=Calls", "--group-by=project,dispatch_route", "--limit=500"))
        {
            var root = grouped.RootElement;
            var groups = root.GetProperty("groups").EnumerateArray().Select(group =>
                $"{group.GetProperty("project").GetString()} {group.GetProperty("dispatch_route").GetString()} " +
                $"{group.GetProperty("symbols").GetInt32()} {group.GetProperty("relationships").GetInt32()} " +
                $"{group.GetProperty("sites").GetInt32()}").ToArray();
            Assert.Equal(
            [
                "App direct 1334 1334 1334",
                "App via_contract 17 17 17",
                "Core direct 1334 1334 1334",
                "Core via_contract 17 17 17",
                "Tools direct 1333 1333 1333",
                "Tools via_contract 17 17 17"
            ], groups);
            Assert.All(root.GetProperty("groups").EnumerateArray(), group =>
            {
                Assert.True(group.GetProperty("exact").GetBoolean());
                Assert.True(group.GetProperty("sites_exact").GetBoolean());
            });
        }
    }

    [Fact]
    public async Task ReceiverGuard()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Guard.cs"] = string.Join('\n',
                "namespace Q;",
                "public class Base { public virtual void Go() { } }",
                "public class Anchor : Base { public override void Go() { } }",
                "public class Sibling : Base { }",
                "public class Users",
                "{",
                "    public void ViaBase(Base b) => b.Go();",
                "    public void ViaSibling(Sibling s) => s.Go();",
                "}",
                "")
        });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var baseGo = SymbolIdOf(snapshotId, "M:Q.Base.Go");
        var viaBase = SymbolIdOf(snapshotId, "M:Q.Users.ViaBase(Q.Base)");
        var viaSibling = SymbolIdOf(snapshotId, "M:Q.Users.ViaSibling(Q.Sibling)");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", baseGo), ("@dst", anchor)));
        foreach (var source in new[] { viaBase, viaSibling })
            Assert.Equal(1L, Sql<long>(
                "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls' AND receiver_type_constraints_json IS NOT NULL;",
                ("@s", snapshotId), ("@src", source), ("@dst", baseGo)));

        using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming", "--limit=500");
        var rows = RowsOf(document.RootElement);
        var lines = rows.Select(RowLine).ToList();
        Assert.Contains(("incoming", "via_override", "Calls", viaBase), lines);
        Assert.DoesNotContain(lines, line => line.Far == viaSibling);
    }

    [Fact]
    public async Task ParallelDirectAndBridge()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Parallel.cs"] = string.Join('\n',
                "namespace Q;",
                "public class Base { public virtual void Go() { } }",
                "public class Anchor : Base { public override void Go() { } }",
                "public class Users { public void Call(Base b) => b.Go(); }",
                "")
        });
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var baseGo = SymbolIdOf(snapshotId, "M:Q.Base.Go");
        var caller = SymbolIdOf(snapshotId, "M:Q.Users.Call(Q.Base)");
        var assembly = AssemblyOf(anchor);
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", baseGo), ("@dst", anchor)));
        Assert.Equal(0L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", baseGo), ("@dst", anchor)));

        SeedCalls(snapshotId, [(baseGo, anchor)], assembly, "Calls");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", baseGo), ("@dst", anchor)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls' AND receiver_type_constraints_json IS NOT NULL;",
            ("@s", snapshotId), ("@src", caller), ("@dst", baseGo)));

        using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming", "--limit=500");
        var lines = RowsOf(document.RootElement).Select(RowLine).ToList();
        Assert.Contains(("incoming", "direct", "Calls", baseGo), lines);
        Assert.Contains(("incoming", "via_override", "MayDispatchTo", baseGo), lines);
        Assert.Contains(("incoming", "via_override", "Calls", caller), lines);
    }

    [Fact]
    public async Task BridgeAsRelation()
    {
        var snapshotId = await IndexFullAsync(ProjectName, RouteSources());
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var igoGo = SymbolIdOf(snapshotId, "M:Q.IGo.Go");
        var baseGo = SymbolIdOf(snapshotId, "M:Q.Base.Go");
        Assert.Equal(2L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@dst", anchor)));

        using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=MayDispatchTo", "--limit=500");
        var root = document.RootElement;
        var lines = RowsOf(root).Select(RowLine).ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line => Assert.Equal("MayDispatchTo", line.Relation));
        Assert.Contains(("incoming", "via_contract", "MayDispatchTo", igoGo), lines);
        Assert.Contains(("incoming", "via_override", "MayDispatchTo", baseGo), lines);
        var counts = root.GetProperty("counts");
        AssertCount(counts.GetProperty("relationships"), 2, 0, 2, 0, true);
    }

    [Fact]
    public async Task OutgoingPolymorphic()
    {
        var snapshotId = await IndexFullAsync(ProjectName, RouteSources());
        var viaInterface = SymbolIdOf(snapshotId, "M:Q.Contract.Run(Q.IGo)");
        var igoGo = SymbolIdOf(snapshotId, "M:Q.IGo.Go");
        var anchor = SymbolIdOf(snapshotId, "M:Q.Anchor.Go");
        var derived = SymbolIdOf(snapshotId, "M:Q.Derived.Go");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", viaInterface), ("@dst", igoGo)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", igoGo), ("@dst", anchor)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", anchor), ("@dst", derived)));

        using var document = await QueryJsonAsync($"--symbol={viaInterface}", "--direction=outgoing", "--relations=Calls", "--limit=500");
        var lines = RowsOf(document.RootElement).Select(RowLine).ToList();
        Assert.Contains(("outgoing", "direct", "Calls", igoGo), lines);
        Assert.Contains(("outgoing", "via_contract", "Calls", anchor), lines);
        Assert.Contains(("outgoing", "via_contract", "Calls", derived), lines);
        Assert.Equal(3, lines.Count);
    }

    [Fact]
    public async Task OutgoingPolymorphicMultiSeedAnchor()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["MultiSeed.cs"] = string.Join('\n',
                "namespace Q;",
                "public class Base",
                "{",
                "    public virtual void M() { }",
                "    public void Run() { M(); }",
                "}",
                "public class Derived : Base { public override void M() { } }",
                "")
        });
        var baseType = SymbolIdOf(snapshotId, "T:Q.Base");
        var baseM = SymbolIdOf(snapshotId, "M:Q.Base.M");
        var baseRun = SymbolIdOf(snapshotId, "M:Q.Base.Run");
        var derivedM = SymbolIdOf(snapshotId, "M:Q.Derived.M");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", baseRun), ("@dst", baseM)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", baseM), ("@dst", derivedM)));

        using var document = await QueryJsonAsync($"--symbol={baseType}", "--direction=outgoing", "--relations=Calls", "--limit=500");
        var line = Assert.Single(RowsOf(document.RootElement));
        Assert.Equal(("outgoing", "via_override", "Calls", derivedM), RowLine(line));
        Assert.Equal(baseRun, line.GetProperty("relationship_source_id").GetString());
        Assert.Equal(baseM, line.GetProperty("relationship_target_id").GetString());
    }

    [Fact]
    public async Task OutgoingPolymorphicSharedRelationshipCounts()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Outgoing.cs"] = string.Join('\n',
                "namespace Q;",
                "public interface IGo { void Go(); }",
                "public class Impl : IGo { public void Go() { } }",
                "public class OutCaller { public void CallI(IGo i) => i.Go(); }",
                "")
        });
        var caller = SymbolIdOf(snapshotId, "M:Q.OutCaller.CallI(Q.IGo)");
        var igoGo = SymbolIdOf(snapshotId, "M:Q.IGo.Go");
        var implGo = SymbolIdOf(snapshotId, "M:Q.Impl.Go");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", caller), ("@dst", igoGo)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", igoGo), ("@dst", implGo)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id WHERE e.snapshot_id = @s AND e.source_symbol_id = @src AND e.target_symbol_id = @dst AND e.kind = 'Calls';",
            ("@s", snapshotId), ("@src", caller), ("@dst", igoGo)));

        using var document = await QueryJsonAsync($"--symbol={caller}", "--direction=outgoing", "--relations=Calls", "--dispatch=polymorphic", "--limit=500");
        var root = document.RootElement;
        var only = Assert.Single(RowsOf(root));
        Assert.Equal(("outgoing", "via_contract", "Calls", implGo), RowLine(only));
        Assert.Equal(caller, only.GetProperty("relationship_source_id").GetString());
        Assert.Equal(igoGo, only.GetProperty("relationship_target_id").GetString());
        var counts = root.GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("relationships").GetProperty("matched").GetInt32());
        Assert.Equal(0, counts.GetProperty("relationships").GetProperty("excluded").GetInt32());
        Assert.Equal(1, counts.GetProperty("sites").GetProperty("matched").GetInt32());
        Assert.Equal(0, counts.GetProperty("sites").GetProperty("excluded").GetInt32());
    }

    [Fact]
    public async Task DirectOnly()
    {
        var snapshotId = await IndexFullAsync(ProjectName, RouteSources());
        var viaInterface = SymbolIdOf(snapshotId, "M:Q.Contract.Run(Q.IGo)");
        var igoGo = SymbolIdOf(snapshotId, "M:Q.IGo.Go");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", viaInterface), ("@dst", igoGo)));

        using var document = await QueryJsonAsync($"--symbol={viaInterface}", "--direction=outgoing",
            "--relations=Calls", "--dispatch=direct", "--limit=500");
        var root = document.RootElement;
        var lines = RowsOf(root).Select(RowLine).ToList();
        var only = Assert.Single(lines);
        Assert.Equal(("outgoing", "direct", "Calls", igoGo), only);
        var counts = root.GetProperty("counts");
        AssertCount(counts.GetProperty("relationships"), 1, 0, 1, 0, true);
    }
}
