using System.Text;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Shared;
using Lurp.Storage;
using Lurp.Workspace;
using ModelContextProtocol;

namespace Lurp.Tests;

public sealed class QueryEvidenceTests : QueryFixture
{
    private static readonly string[] AllKindsLines =
    [
        "namespace Span;",
        "public class AllKinds",
        "{",
        "    public int Field = 1;",
        "    public int Value { get => _field; set { _field = value; } }",
        "    private int _field;",
        "    public int Expr => 1;",
        "    public int Prop { get; set; }",
        "    public int this[int i] => i;",
        "    public static AllKinds operator +(AllKinds a, AllKinds b) => a;",
        "    public static implicit operator int(AllKinds a) => 1;",
        "    public event Action E { add { } remove { } }",
        "    public AllKinds() { }",
        "    public int Method() { return 1; }",
        "}",
        "public enum Color { First = 5, Second }",
        "public abstract class Abs",
        "{",
        "    public abstract void Missing();",
        "    public int NoInit;",
        "}",
        "public class Driver",
        "{",
        "    public void Run() { }",
        "}"
    ];

    private static readonly string AllKindsSource = string.Join('\n', AllKindsLines) + "\n";

    private sealed record KindCase(string DocId, string Locator, string Signature, string? Body);

    private static readonly KindCase[] KindCases =
    [
        new("F:Span.AllKinds.Field", "public int Field = 1;", "public int Field", "= 1"),
        new("M:Span.AllKinds.get_Value", "get => _field;", "get", "=> _field"),
        new("M:Span.AllKinds.set_Value(System.Int32)", "set { _field = value; }", "set", "{ _field = value; }"),
        new("P:Span.AllKinds.Expr", "public int Expr => 1;", "public int Expr", "=> 1"),
        new("P:Span.AllKinds.Prop", "public int Prop { get; set; }", "public int Prop", "{ get; set; }"),
        new("P:Span.AllKinds.Item(System.Int32)", "public int this[int i] => i;", "public int this[int i]", "=> i"),
        new("M:Span.AllKinds.op_Addition(Span.AllKinds,Span.AllKinds)",
            "public static AllKinds operator +(AllKinds a, AllKinds b) => a;",
            "public static AllKinds operator +(AllKinds a, AllKinds b)", "=> a"),
        new("M:Span.AllKinds.op_Implicit(Span.AllKinds)~System.Int32",
            "public static implicit operator int(AllKinds a) => 1;",
            "public static implicit operator int(AllKinds a)", "=> 1"),
        new("E:Span.AllKinds.E", "public event Action E { add { } remove { } }", "public event Action E",
            "{ add { } remove { } }"),
        new("M:Span.AllKinds.#ctor", "public AllKinds() { }", "public AllKinds()", "{ }"),
        new("M:Span.AllKinds.Method", "public int Method() { return 1; }", "public int Method()", "{ return 1; }"),
        new("T:Span.AllKinds", "public class AllKinds", "public class AllKinds",
            "{\n    public int Field = 1;\n    public int Value { get => _field; set { _field = value; } }\n    private int _field;\n    public int Expr => 1;\n    public int Prop { get; set; }\n    public int this[int i] => i;\n    public static AllKinds operator +(AllKinds a, AllKinds b) => a;\n    public static implicit operator int(AllKinds a) => 1;\n    public event Action E { add { } remove { } }\n    public AllKinds() { }\n    public int Method() { return 1; }\n}"),
        new("F:Span.Color.First", "First = 5", "First", "= 5")
    ];

    private void SeedExplicit(string snapshotId, string assembly,
        IReadOnlyList<(string Source, string Target, string Kind, string Path, int Line)> edges)
    {
        using var store = OpenStore(DbPath);
        var records = new List<EdgeRecord>();
        foreach (var (source, target, kind, path, line) in edges)
        {
            records.Add(new EdgeRecord
            {
                SourceSymbolId = source,
                TargetSymbolId = target,
                Kind = kind,
                Provenance = "compiler_proved",
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = path,
                SourceStartLine = line - 1,
                SourceStartColumn = 1,
                SourceEndLine = line - 1,
                SourceEndColumn = 2
            });
        }
        store.SaveEdges(snapshotId, records);
    }

    private async Task<string> GetSymbolViewAsync(string symbolId, string view) =>
        await CliModeRunner.RunAsync("get-symbol",
            [$"--output-dir={TestDir}", $"--symbol={symbolId}", $"--view={view}", "--quiet"]);

    private static Dictionary<string, JsonElement> SourcesOf(JsonElement root)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var source in root.GetProperty("sources").EnumerateArray())
            result[source.GetProperty("id").GetString()!] = source.Clone();
        return result;
    }

    private static JsonElement? EvidenceOf(JsonElement row, string view, string? reason = null)
    {
        foreach (var entry in row.GetProperty("evidence").EnumerateArray())
        {
            if (entry.GetProperty("view").GetString() != view)
                continue;
            var entryReason = entry.GetProperty("reason").ValueKind == JsonValueKind.Null
                ? null
                : entry.GetProperty("reason").GetString();
            if (reason == null || entryReason == reason)
                return entry;
        }
        return null;
    }

    private static string TextOf(JsonElement entry, Dictionary<string, JsonElement> sources)
    {
        var ids = entry.GetProperty("source_ids");
        Assert.Equal(JsonValueKind.Array, ids.ValueKind);
        return string.Join("\n\n", ids.EnumerateArray().Select(id =>
            sources[id.GetString()!].GetProperty("text").GetString()!));
    }

    private static (int StartLine, int EndLine, int StartByte, int EndByte) HandRange(
        string source, string locator, string signature, string expected, bool isSignature)
    {
        var locatorIndex = source.IndexOf(locator, StringComparison.Ordinal);
        Assert.True(locatorIndex >= 0, $"Locator not found: {locator}");
        var signatureIndex = source.IndexOf(signature, locatorIndex, StringComparison.Ordinal);
        Assert.True(signatureIndex >= 0, $"Signature not found at locator: {signature}");
        var index = isSignature
            ? signatureIndex
            : source.IndexOf(expected, signatureIndex + signature.Length, StringComparison.Ordinal);
        Assert.True(index >= signatureIndex, $"Expected range not found: {expected}");
        var startByte = Encoding.UTF8.GetByteCount(source[..index]);
        var endByte = startByte + Encoding.UTF8.GetByteCount(expected);
        var startLine = source[..index].Count(static ch => ch == '\n') + 1;
        var endIndex = index + expected.Length - 1;
        var endLine = source[..endIndex].Count(static ch => ch == '\n') + 1;
        Assert.Equal(expected, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(source)[startByte..endByte]));
        return (startLine, endLine, startByte, endByte);
    }

    [Fact]
    public async Task SameRangesAsGetSymbol()
    {
        var snapshotId = await IndexFullAsync("Span", new Dictionary<string, string> { ["AllKinds.cs"] = AllKindsSource });
        var anchor = SymbolIdOf(snapshotId, "M:Span.Driver.Run");
        var assembly = AssemblyOf(anchor);
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM symbols WHERE doc_comment_id = 'T:Span.AllKinds';"));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM symbols WHERE doc_comment_id = 'M:Span.AllKinds.op_Implicit(Span.AllKinds)~System.Int32';"));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM symbols WHERE doc_comment_id = 'P:Span.AllKinds.Item(System.Int32)';"));

        var targets = new List<(KindCase Case, string SymbolId)>();
        foreach (var item in KindCases)
        {
            Assert.True(Sql<long>(
                "SELECT COUNT(*) FROM snapshot_symbols WHERE snapshot_id = @s AND symbol_id LIKE @p || '|%';",
                ("@s", snapshotId), ("@p", item.DocId)) > 0, $"Missing symbol {item.DocId}");
            var id = SymbolIdOf(snapshotId, item.DocId);
            targets.Add((item, id));
        }
        SeedExplicit(snapshotId, assembly, targets.Select(pair =>
            (anchor, pair.SymbolId, "Calls", "src/Span/AllKinds.cs", 24)).ToList());

        foreach (var view in new[] { "signature", "member_body" })
        {
            using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=outgoing",
                "--relations=Calls", "--dispatch=direct", "--evidence=" + view, "--limit=500");
            var root = document.RootElement;
            var rows = root.GetProperty("rows").EnumerateArray().ToList();
            Assert.Equal(targets.Count, rows.Count);
            var sources = SourcesOf(root);
            foreach (var (item, id) in targets)
            {
                var row = Assert.Single(rows, candidate =>
                    candidate.GetProperty("symbol").GetProperty("symbol_id").GetString() == id);
                var signatureEntry = EvidenceOf(row, "signature");
                Assert.NotNull(signatureEntry);
                var querySignature = TextOf(signatureEntry!.Value, sources);
                var cliSignature = await GetSymbolViewAsync(id, "signature");
                Assert.Equal(cliSignature, querySignature);
                Assert.Equal(item.Signature, querySignature);
                var signatureRange = HandRange(AllKindsSource, item.Locator, item.Signature, item.Signature, true);
                var signatureSource = sources[signatureEntry.Value.GetProperty("source_ids")[0].GetString()!];
                Assert.Equal(signatureRange.StartLine, signatureSource.GetProperty("start_line").GetInt32());
                Assert.Equal(signatureRange.EndLine, signatureSource.GetProperty("end_line").GetInt32());

                if (view == "signature")
                    continue;
                var bodyEntry = EvidenceOf(row, "body");
                Assert.NotNull(bodyEntry);
                if (item.Body == null)
                {
                    Assert.Equal("no_body", bodyEntry!.Value.GetProperty("reason").GetString());
                    continue;
                }
                var reason = bodyEntry!.Value.GetProperty("reason");
                Assert.Equal(JsonValueKind.Null, reason.ValueKind);
                var queryBody = TextOf(bodyEntry.Value, sources);
                var cliBody = await GetSymbolViewAsync(id, "body");
                Assert.Equal(cliBody, queryBody);
                var bodyRange = HandRange(AllKindsSource, item.Locator, item.Signature, item.Body, false);
                if (bodyRange.EndByte - bodyRange.StartByte == Encoding.UTF8.GetByteCount(item.Body))
                {
                    var bodySource = sources[bodyEntry.Value.GetProperty("source_ids")[0].GetString()!];
                    Assert.Equal(bodyRange.StartLine, bodySource.GetProperty("start_line").GetInt32());
                    Assert.Equal(bodyRange.EndLine, bodySource.GetProperty("end_line").GetInt32());
                }
                Assert.Equal(item.Body, queryBody);
            }
        }
    }

    [Fact]
    public async Task SpanTable()
    {
        var source = string.Join('\n',
            "namespace Table;",
            "public static class Hub { public static void Go() { } }",
            "public static class TargetA { public static void A() { int x = 1; x++; } }",
            "public static class TargetB { public static void B() { int y = 2; y++; } }",
            "");
        var snapshotId = await IndexFullAsync("Table", new Dictionary<string, string> { ["Table.cs"] = source });
        var anchor = SymbolIdOf(snapshotId, "M:Table.Hub.Go");
        var targetA = SymbolIdOf(snapshotId, "M:Table.TargetA.A");
        var targetB = SymbolIdOf(snapshotId, "M:Table.TargetB.B");
        var assembly = AssemblyOf(anchor);
        SeedExplicit(snapshotId, assembly,
        [
            (anchor, targetA, "Calls", "src/Table/Table.cs", 2),
            (anchor, targetA, "StaticallyCalls", "src/Table/Table.cs", 2),
            (anchor, targetB, "Calls", "src/Table/Table.cs", 3)
        ]);
        Assert.Equal(3L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @a AND kind IN ('Calls','StaticallyCalls');",
            ("@s", snapshotId), ("@a", anchor)));

        using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=outgoing",
            "--relations=Calls,StaticallyCalls", "--dispatch=direct", "--evidence=member_body", "--limit=50");
        var root = document.RootElement;
        var rows = root.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(3, rows.Count);
        var sources = root.GetProperty("sources").EnumerateArray().ToList();
        Assert.Equal(["s1", "s2", "s3", "s4"], sources.Select(static item => item.GetProperty("id").GetString()!).ToArray());
        Assert.Equal(4, sources.Select(static item => item.GetProperty("id").GetString()).Distinct(StringComparer.Ordinal).Count());
        var sourceMap = SourcesOf(root);
        var rowA = rows.Where(row => row.GetProperty("symbol").GetProperty("symbol_id").GetString() == targetA).ToList();
        Assert.Equal(2, rowA.Count);
        var idsA = rowA.Select(row =>
            string.Join(',', row.GetProperty("evidence").EnumerateArray()
                .SelectMany(entry => entry.GetProperty("source_ids").EnumerateArray().Select(id => id.GetString())))).ToList();
        Assert.Equal(idsA[0], idsA[1]);
        Assert.Equal("s1,s2", idsA[0]);
        foreach (var row in rows)
            foreach (var entry in row.GetProperty("evidence").EnumerateArray())
                foreach (var id in entry.GetProperty("source_ids").EnumerateArray())
                    Assert.True(sourceMap.ContainsKey(id.GetString()!));
        var rowB = Assert.Single(rows, row => row.GetProperty("symbol").GetProperty("symbol_id").GetString() == targetB);
        var idsB = rowB.GetProperty("evidence").EnumerateArray()
            .SelectMany(entry => entry.GetProperty("source_ids").EnumerateArray().Select(id => id.GetString()))
            .ToList();
        Assert.Equal(["s3", "s4"], idsB);
    }

    [Fact]
    public async Task NoBody()
    {
        var source = string.Join('\n',
            "namespace Body;",
            "public interface IEmpty { void Missing(); }",
            "public abstract class Abs { public abstract void Gone(); public int Field; }",
            "public class Driver { public void Run() { } }",
            "");
        var snapshotId = await IndexFullAsync("Body", new Dictionary<string, string> { ["Body.cs"] = source });
        var anchor = SymbolIdOf(snapshotId, "M:Body.Driver.Run");
        var assembly = AssemblyOf(anchor);
        var targets = new[]
        {
            SymbolIdOf(snapshotId, "M:Body.IEmpty.Missing"),
            SymbolIdOf(snapshotId, "M:Body.Abs.Gone"),
            SymbolIdOf(snapshotId, "F:Body.Abs.Field")
        };
        Assert.Equal(0L, Sql<long>(
            "SELECT COUNT(*) FROM declarations d JOIN snapshot_symbols ss ON ss.symbol_id = d.symbol_id AND ss.snapshot_id = @s WHERE d.symbol_id IN (SELECT value FROM json_each(@ids)) AND d.body_start IS NOT NULL;",
            ("@s", snapshotId), ("@ids", JsonSerializer.Serialize(targets))));
        SeedExplicit(snapshotId, assembly, targets.Select(target =>
            (anchor, target, "Calls", "src/Body/Body.cs", 4)).ToList());

        using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=outgoing",
            "--relations=Calls", "--dispatch=direct", "--evidence=member_body", "--limit=50");
        var root = document.RootElement;
        var rows = root.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(3, rows.Count);
        var sources = SourcesOf(root);
        foreach (var row in rows)
        {
            var signature = EvidenceOf(row, "signature");
            Assert.NotNull(signature);
            Assert.NotEmpty(TextOf(signature!.Value, sources));
            var body = EvidenceOf(row, "body");
            Assert.NotNull(body);
            Assert.Equal("no_body", body!.Value.GetProperty("reason").GetString());
            Assert.Equal(JsonValueKind.Null, body.Value.GetProperty("source_ids").ValueKind);
        }
    }

    [Fact]
    public async Task GeneratedPart()
    {
        var snapshotId = await IndexFullAsync("GP", new Dictionary<string, string>
        {
            ["Part.cs"] = string.Join('\n',
                "namespace GP;",
                "public partial class Part { public int A() => 1; }",
                "public class Driver { public void Run() { } }",
                ""),
            ["Part.g.cs"] = string.Join('\n',
                "// <auto-generated/>",
                "namespace GP;",
                "public partial class Part { public int B() => 2; }",
                "")
        });
        var anchor = SymbolIdOf(snapshotId, "M:GP.Driver.Run");
        var part = SymbolIdOf(snapshotId, "T:GP.Part");
        Assert.Equal(2L, Sql<long>(
            "SELECT COUNT(*) FROM declarations d JOIN snapshot_symbols ss ON ss.symbol_id = d.symbol_id AND ss.snapshot_id = @s WHERE d.symbol_id = @p;",
            ("@s", snapshotId), ("@p", part)));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM declarations d JOIN snapshot_symbols ss ON ss.symbol_id = d.symbol_id AND ss.snapshot_id = @s WHERE d.symbol_id = @p AND COALESCE(d.is_generated, 0) = 1;",
            ("@s", snapshotId), ("@p", part)));
        SeedExplicit(snapshotId, AssemblyOf(anchor),
            [(anchor, part, "Calls", "src/GP/Part.cs", 3)]);

        var without = await QueryJsonAsync($"--symbol={anchor}", "--direction=outgoing",
            "--relations=Calls", "--dispatch=direct", "--evidence=member_body", "--limit=50");
        var withoutRoot = without.RootElement;
        var withoutRow = Assert.Single(withoutRoot.GetProperty("rows").EnumerateArray());
        var withoutSources = SourcesOf(withoutRoot);
        var withoutBody = TextOf(EvidenceOf(withoutRow, "body")!.Value, withoutSources);
        Assert.Equal(await GetSymbolViewAsync(part, "body"), withoutBody);
        Assert.All(withoutRoot.GetProperty("sources").EnumerateArray(), item =>
            Assert.Equal("src/GP/Part.cs", item.GetProperty("document").GetString()));
        Assert.DoesNotContain("public int B()", withoutBody, StringComparison.Ordinal);

        var with = await QueryJsonAsync($"--symbol={anchor}", "--include-generated",
            "--direction=outgoing", "--relations=Calls", "--dispatch=direct",
            "--evidence=member_body", "--limit=50");
        var withRoot = with.RootElement;
        var withRow = Assert.Single(withRoot.GetProperty("rows").EnumerateArray());
        var withSources = SourcesOf(withRoot);
        var withBody = TextOf(EvidenceOf(withRow, "body")!.Value, withSources);
        var cliWith = await CliModeRunner.RunAsync("get-symbol",
            [$"--output-dir={TestDir}", $"--symbol={part}", "--view=body", "--include-generated", "--quiet"]);
        Assert.Equal(cliWith, withBody);
        Assert.Contains("public int B()", withBody, StringComparison.Ordinal);
        Assert.Contains(withRoot.GetProperty("sources").EnumerateArray(), item =>
            item.GetProperty("document").GetString() == "src/GP/Part.g.cs");
    }

    [Fact]
    public async Task SiteLines()
    {
        const string anchorSource = "namespace Site;\npublic class Anchor { public void Go() { } }\n";
        const string contractSource = "namespace Site;\npublic interface IGo { void Go(); }\npublic class Request { }\n";
        const string implSource = "namespace Site;\npublic class Impl : IGo { public void Go() { } }\npublic class Handler { public void Handle(Request r) { } }\n";
        const string callerSource = "namespace Site;\npublic class Caller\n{\n    public void Call(IGo g) { g.Go(); }\n    public void Route() { }\n}\n";
        var snapshotId = await IndexFullAsync("Site", new Dictionary<string, string>
        {
            ["Anchor.cs"] = anchorSource,
            ["Contract.cs"] = contractSource,
            ["Impl.cs"] = implSource,
            ["Caller.cs"] = callerSource
        });
        var anchor = SymbolIdOf(snapshotId, "M:Site.Anchor.Go");
        var handler = SymbolIdOf(snapshotId, "M:Site.Handler.Handle(Site.Request)");
        var request = SymbolIdOf(snapshotId, "T:Site.Request");
        var implGo = SymbolIdOf(snapshotId, "M:Site.Impl.Go");
        var igoGo = SymbolIdOf(snapshotId, "M:Site.IGo.Go");
        var route = SymbolIdOf(snapshotId, "M:Site.Caller.Route");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", igoGo), ("@dst", implGo)));
        SeedExplicit(snapshotId, AssemblyOf(anchor),
        [
            ("route://GET /site", handler, "RoutesTo", "src/Site/Caller.cs", 4),
            (request, handler, "Handles", "src/Site/Caller.cs", 4),
            (route, anchor, "Calls", "src/Site/Missing.cs", 1)
        ]);
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id WHERE e.snapshot_id = @s AND e.source_symbol_id = @src AND e.kind = 'RoutesTo' AND es.document_path = 'src/Site/Caller.cs';",
            ("@s", snapshotId), ("@src", "route://GET /site")));
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id WHERE e.snapshot_id = @s AND e.source_symbol_id = @src AND e.kind = 'Handles' AND es.document_path = 'src/Site/Caller.cs';",
            ("@s", snapshotId), ("@src", request)));

        using (var routes = await QueryJsonAsync($"--symbol={handler}", "--direction=incoming",
                   "--relations=RoutesTo", "--dispatch=polymorphic", "--evidence=site_line", "--limit=50"))
        {
            var root = routes.RootElement;
            var row = Assert.Single(root.GetProperty("rows").EnumerateArray());
            Assert.Equal("route://GET /site", QueryRowIds.Source(row));
            var sources = SourcesOf(root);
            var entry = EvidenceOf(row, "site_line");
            Assert.NotNull(entry);
            Assert.Equal(JsonValueKind.Null, entry!.Value.GetProperty("reason").ValueKind);
            var expected = callerSource.Split('\n')[3];
            Assert.Equal(expected, TextOf(entry.Value, sources).TrimEnd('\r', '\n'));
        }

        using (var handles = await QueryJsonAsync($"--symbol={handler}", "--direction=incoming",
                   "--relations=Handles", "--dispatch=polymorphic", "--evidence=site_line", "--limit=50"))
        {
            var root = handles.RootElement;
            var row = Assert.Single(root.GetProperty("rows").EnumerateArray());
            Assert.Equal(request, row.GetProperty("symbol").GetProperty("symbol_id").GetString());
            var sources = SourcesOf(root);
            var expected = callerSource.Split('\n')[3];
            Assert.Equal(expected, TextOf(EvidenceOf(row, "site_line")!.Value, sources).TrimEnd('\r', '\n'));
        }

        using (var dispatch = await QueryJsonAsync($"--symbol={implGo}", "--direction=incoming",
                   "--relations=MayDispatchTo", "--dispatch=polymorphic", "--evidence=site_line", "--limit=50"))
        {
            var root = dispatch.RootElement;
            var row = Assert.Single(root.GetProperty("rows").EnumerateArray());
            Assert.Equal(igoGo, row.GetProperty("symbol").GetProperty("symbol_id").GetString());
            var sitePath = row.GetProperty("sites")[0].GetProperty("document").GetString()!;
            var line = row.GetProperty("sites")[0].GetProperty("line").GetInt32();
            var endLine = row.GetProperty("sites")[0].GetProperty("end_line").GetInt32();
            var file = sitePath.EndsWith("Contract.cs", StringComparison.Ordinal) ? contractSource
                : sitePath.EndsWith("Impl.cs", StringComparison.Ordinal) ? implSource
                : throw new InvalidOperationException(sitePath);
            var lines = file.Split('\n');
            var expected = string.Join('\n', lines[(line - 1)..endLine]);
            var sources = SourcesOf(root);
            Assert.Equal(expected, TextOf(EvidenceOf(row, "site_line")!.Value, sources).TrimEnd('\r', '\n'));
            Assert.Equal(1L, Sql<long>(
                "SELECT COUNT(*) FROM snapshot_documents sd JOIN document_versions dv ON dv.document_version_id = sd.document_version_id JOIN documents d ON d.document_id = dv.document_id WHERE sd.snapshot_id = @s AND d.relative_path = @p;",
                ("@s", snapshotId), ("@p", sitePath)));
        }

        using (var missing = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
                   "--relations=Calls", "--dispatch=direct", "--evidence=site_line", "--limit=50"))
        {
            var root = missing.RootElement;
            var row = Assert.Single(root.GetProperty("rows").EnumerateArray());
            var entry = EvidenceOf(row, "site_line");
            Assert.NotNull(entry);
            Assert.Equal("document_not_indexed", entry!.Value.GetProperty("reason").GetString());
            Assert.Equal(JsonValueKind.Null, entry.Value.GetProperty("source_ids").ValueKind);
            Assert.Empty(root.GetProperty("sources").EnumerateArray());
        }
    }

    [Fact]
    public async Task SourceCap()
    {
        const int documentBytes = 450_000;
        var files = new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Big;\npublic static class Hub { public static void Go() { } }\n"
        };
        for (var index = 0; index < 9; index++)
        {
            files[$"Big{index}.cs"] =
                "// " + new string('x', documentBytes) + "\n" +
                $"namespace Big;\npublic static class C{index} {{ public static void M{index}0() => Hub.Go(); public static void M{index}1() => Hub.Go(); }}\n";
        }

        var snapshotId = await IndexFullAsync("Big", files);
        var anchor = SymbolIdOf(snapshotId, "M:Big.Hub.Go");
        Assert.Equal(18L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchor)));
        Assert.Equal(9L, Sql<long>(
            "SELECT COUNT(*) FROM snapshot_documents sd JOIN document_versions dv ON dv.document_version_id = sd.document_version_id JOIN documents d ON d.document_id = dv.document_id WHERE sd.snapshot_id = @s AND d.relative_path LIKE 'src/Big/Big%';",
            ("@s", snapshotId)));
        var totalBytes = Sql<long>(
            "SELECT SUM(length(dv.content)) FROM snapshot_documents sd JOIN document_versions dv ON dv.document_version_id = sd.document_version_id JOIN documents d ON d.document_id = dv.document_id WHERE sd.snapshot_id = @s AND d.relative_path LIKE 'src/Big/Big%';",
            ("@s", snapshotId));
        Assert.True(totalBytes > 4_000_000, $"total {totalBytes}");

        using var first = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct", "--evidence=signature", "--limit=500");
        var firstRoot = first.RootElement;
        var firstRows = firstRoot.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(16, firstRows.Count);
        Assert.Equal("source_cap", firstRoot.GetProperty("page").GetProperty("page_end").GetString());
        Assert.Equal(JsonValueKind.String, firstRoot.GetProperty("page").GetProperty("next_cursor").ValueKind);
        Assert.All(firstRows, row =>
            Assert.DoesNotContain("C8.", row.GetProperty("symbol").GetProperty("fqn").GetString(), StringComparison.Ordinal));
        Assert.Equal(18, firstRoot.GetProperty("counts").GetProperty("relationships").GetProperty("matched").GetInt32());
        Assert.Equal(2, firstRoot.GetProperty("counts").GetProperty("relationships").GetProperty("remaining").GetInt32());

        var cursor = firstRoot.GetProperty("page").GetProperty("next_cursor").GetString()!;
        using var second = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct", "--evidence=signature", "--limit=500", $"--cursor={cursor}");
        var secondRoot = second.RootElement;
        var secondRows = secondRoot.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(2, secondRows.Count);
        Assert.Equal(JsonValueKind.Null, secondRoot.GetProperty("page").GetProperty("page_end").ValueKind);
        Assert.Equal(JsonValueKind.Null, secondRoot.GetProperty("page").GetProperty("next_cursor").ValueKind);
        Assert.All(secondRows, row =>
            Assert.Contains("C8.", row.GetProperty("symbol").GetProperty("fqn").GetString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task SourceCapGrouped()
    {
        var filler = "// " + new string('x', 2_500_000) + "\n";
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Core;\npublic static class Hub { public static void Go() { } }\n"
        });
        CreateProject("BigA", new Dictionary<string, string>
        {
            ["BigA.cs"] = filler + "namespace BigA;\npublic class CallerA\n{\n    public void RunA() => global::Core.Hub.Go();\n}\n"
        }, projectReferences: ["Core"]);
        CreateProject("BigB", new Dictionary<string, string>
        {
            ["BigB.cs"] = filler + "namespace BigB;\npublic class CallerB\n{\n    public void RunB() => global::Core.Hub.Go();\n}\n"
        }, projectReferences: ["Core"]);
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchor = SymbolIdOf(snapshotId, "M:Core.Hub.Go");

        using var first = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--group-by=project", "--evidence=member_body",
            "--evidence-name-contains=Run", "--limit=50");
        var firstRoot = first.RootElement;
        var firstGroup = Assert.Single(firstRoot.GetProperty("groups").EnumerateArray());
        Assert.Equal("BigA", firstGroup.GetProperty("project").GetString());
        var firstRow = Assert.Single(firstGroup.GetProperty("rows").EnumerateArray());
        Assert.Contains("BigA.CallerA.RunA", firstRow.GetProperty("symbol").GetProperty("fqn").GetString(), StringComparison.Ordinal);
        var firstBody = EvidenceOf(firstRow, "body");
        Assert.NotNull(firstBody);
        Assert.Equal(JsonValueKind.Null, firstBody!.Value.GetProperty("reason").ValueKind);
        Assert.NotEmpty(firstBody.Value.GetProperty("source_ids").EnumerateArray());
        Assert.Equal("source_cap", firstRoot.GetProperty("page").GetProperty("page_end").GetString());
        var cursor = firstRoot.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.NotNull(cursor);

        using var second = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--group-by=project", "--evidence=member_body",
            "--evidence-name-contains=Run", "--limit=50", $"--cursor={cursor}");
        var secondRoot = second.RootElement;
        var secondGroup = Assert.Single(secondRoot.GetProperty("groups").EnumerateArray());
        Assert.Equal("BigB", secondGroup.GetProperty("project").GetString());
        var secondRow = Assert.Single(secondGroup.GetProperty("rows").EnumerateArray());
        Assert.Contains("BigB.CallerB.RunB", secondRow.GetProperty("symbol").GetProperty("fqn").GetString(), StringComparison.Ordinal);
        var secondBody = EvidenceOf(secondRow, "body");
        Assert.NotNull(secondBody);
        Assert.Equal(JsonValueKind.Null, secondBody!.Value.GetProperty("reason").ValueKind);
        Assert.NotEmpty(secondBody.Value.GetProperty("source_ids").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, secondRoot.GetProperty("page").GetProperty("page_end").ValueKind);
        Assert.Equal(JsonValueKind.Null, secondRoot.GetProperty("page").GetProperty("next_cursor").ValueKind);
    }

    private static (int? Part, int? Line) CursorResume(string cursor)
    {
        var root = CursorText.Decode(cursor);
        return (root["a"]?.GetValue<int>(), root["b"]?.GetValue<int>());
    }

    [Fact]
    public async Task Oversized()
    {
        var bodyLines = new List<string>();
        for (var index = 0; index < 4200; index++)
            bodyLines.Add($"        v += {index};");
        var oversizedLines = new List<string>
        {
            "namespace Oversized;",
            "public static class Hub { public static void Go() { } }",
            "public class BigCaller",
            "{",
            "    public void Big()",
            "    {",
            "        var v = 0;"
        };
        oversizedLines.AddRange(bodyLines);
        oversizedLines.AddRange(["        Hub.Go();", "    }", "}", ""]);
        var source = string.Join('\n', oversizedLines);
        var snapshotId = await IndexFullAsync("Oversized", new Dictionary<string, string> { ["Oversized.cs"] = source });
        var anchor = SymbolIdOf(snapshotId, "M:Oversized.Hub.Go");
        var big = SymbolIdOf(snapshotId, "M:Oversized.BigCaller.Big");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", big), ("@dst", anchor)));
        var fullBody = await GetSymbolViewAsync(big, "body");
        Assert.True(Encoding.UTF8.GetByteCount(fullBody) > 60_000, "body is oversized");

        var cursor = (string?)null;
        var collectedBody = new StringBuilder();
        var pages = 0;
        var sawShortened = false;
        var resumeLines = new List<int>();
        do
        {
            var args = new List<string>
            {
                $"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
                "--dispatch=direct", "--evidence=member_body", "--limit=50"
            };
            if (cursor != null)
                args.Add($"--cursor={cursor}");
            using var document = await QueryJsonAsync([.. args]);
            var root = document.RootElement;
            var row = Assert.Single(root.GetProperty("rows").EnumerateArray());
            var relationCounts = root.GetProperty("counts").GetProperty("relationships");
            var lastPage = root.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null;
            Assert.Equal(1, relationCounts.GetProperty("matched").GetInt32());
            Assert.Equal(pages == 0 ? 1 : 0, relationCounts.GetProperty("shown").GetInt32());
            Assert.Equal(lastPage ? 0 : 1, relationCounts.GetProperty("remaining").GetInt32());
            var sources = SourcesOf(root);
            var bodyEntry = EvidenceOf(row, "body");
            Assert.NotNull(bodyEntry);
            if (bodyEntry!.Value.GetProperty("reason").ValueKind == JsonValueKind.Null)
                collectedBody.Append(TextOf(bodyEntry.Value, sources));
            if (row.TryGetProperty("shortened", out var shortened) && shortened.GetBoolean())
            {
                sawShortened = true;
                Assert.Equal(1, root.GetProperty("counts").GetProperty("relationships").GetProperty("shortened").GetInt32());
                Assert.Equal("size", root.GetProperty("page").GetProperty("page_end").GetString());
                var entrySource = sources[bodyEntry.Value.GetProperty("source_ids")[0].GetString()!];
                var ranges = entrySource.GetProperty("ranges").EnumerateArray().ToList();
                Assert.Contains(ranges, range => range.GetProperty("delivered").GetBoolean());
                Assert.Contains(ranges, range => !range.GetProperty("delivered").GetBoolean());
                var pendingStart = ranges.Where(range => !range.GetProperty("delivered").GetBoolean())
                    .Min(range => range.GetProperty("start_line").GetInt32());
                var next = root.GetProperty("page").GetProperty("next_cursor").GetString()!;
                var resume = CursorResume(next);
                Assert.Equal(0, resume.Part);
                Assert.Equal(pendingStart, resume.Line);
                resumeLines.Add(resume.Line!.Value);
            }
            cursor = root.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : root.GetProperty("page").GetProperty("next_cursor").GetString();
            pages++;
            Assert.True(pages <= 20, "cursor does not advance");
        } while (cursor != null);

        Assert.True(sawShortened);
        Assert.NotEmpty(resumeLines);
        Assert.Equal(fullBody, collectedBody.ToString());
    }

    [Fact]
    public async Task OversizedSingleLine()
    {
        var longLine = "    public void RunBig() { var x = \"" + new string('x', 60_000) + "\"; global::LongCli.Hub.Go(); }";
        var source = string.Join('\n',
            "namespace LongCli;",
            "public static class Hub { public static void Go() { } }",
            "public class Caller",
            "{",
            longLine,
            "}",
            "");
        var snapshotId = await IndexFullAsync("LongCli", new Dictionary<string, string> { ["LongCli.cs"] = source });
        var anchor = SymbolIdOf(snapshotId, "M:LongCli.Hub.Go");

        using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct", "--evidence=member_body", "--limit=50");
        var root = document.RootElement;
        var row = Assert.Single(root.GetProperty("rows").EnumerateArray());
        Assert.True(row.GetProperty("shortened").GetBoolean());
        Assert.Equal("size", root.GetProperty("page").GetProperty("page_end").GetString());
        var bodyEntry = EvidenceOf(row, "body");
        Assert.NotNull(bodyEntry);
        var sourceIds = bodyEntry!.Value.GetProperty("source_ids").EnumerateArray().Select(static id => id.GetString()!).ToList();
        var sourceId = Assert.Single(sourceIds);
        var bodySource = SourcesOf(root)[sourceId];
        Assert.Equal(string.Empty, bodySource.GetProperty("text").GetString());
        var pending = Assert.Single(bodySource.GetProperty("ranges").EnumerateArray());
        Assert.False(pending.GetProperty("delivered").GetBoolean());
        Assert.Equal(5, pending.GetProperty("start_line").GetInt32());
        Assert.Equal(5, pending.GetProperty("end_line").GetInt32());
        var next = root.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.NotNull(next);
        Assert.Equal(5, CursorResume(next!).Line);

        var page2Raw = await QueryRawAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct", "--evidence=member_body", "--limit=50", $"--cursor={next}");
        Assert.Null(page2Raw.Failure);
        Assert.True(Encoding.UTF8.GetByteCount(page2Raw.Stdout) <= PageByteCap.MaxBytes,
            $"Ungrouped page 2 was {Encoding.UTF8.GetByteCount(page2Raw.Stdout)} bytes.");
        using var page2Doc = JsonDocument.Parse(page2Raw.Stdout);
        var page2Row = Assert.Single(page2Doc.RootElement.GetProperty("rows").EnumerateArray());
        Assert.True(page2Row.GetProperty("shortened").GetBoolean());
        Assert.Empty(page2Row.GetProperty("evidence").EnumerateArray());

        using var groupedFirst = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct", "--group-by=project",
            "--evidence=member_body", "--evidence-name-contains=Run", "--limit=50");
        var groupedNext = groupedFirst.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.NotNull(groupedNext);
        var groupedPage2Raw = await QueryRawAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct", "--group-by=project",
            "--evidence=member_body", "--evidence-name-contains=Run", "--limit=50", $"--cursor={groupedNext}");
        Assert.Null(groupedPage2Raw.Failure);
        Assert.True(Encoding.UTF8.GetByteCount(groupedPage2Raw.Stdout) <= PageByteCap.MaxBytes,
            $"Grouped page 2 was {Encoding.UTF8.GetByteCount(groupedPage2Raw.Stdout)} bytes.");
        using var groupedPage2Doc = JsonDocument.Parse(groupedPage2Raw.Stdout);
        var groupedPage2Group = Assert.Single(groupedPage2Doc.RootElement.GetProperty("groups").EnumerateArray());
        var groupedPage2Row = Assert.Single(groupedPage2Group.GetProperty("rows").EnumerateArray());
        Assert.True(groupedPage2Row.GetProperty("shortened").GetBoolean());
        Assert.Empty(groupedPage2Row.GetProperty("evidence").EnumerateArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("project")]
    public async Task DroppedPageStillTooLargeNamesMetadataSize(string? groupBy)
    {
        var longLine = "    public void RunBig() { var x = \"" + new string('x', 60_000) + "\"; global::DropMeta.Hub.Go(); }";
        var source = string.Join('\n',
            "namespace DropMeta;",
            "public static class Hub { public static void Go() { } }",
            "public class Caller",
            "{",
            longLine,
            "}",
            "");
        var snapshotId = await IndexFullAsync("DropMeta", new Dictionary<string, string> { ["DropMeta.cs"] = source });
        var anchor = SymbolIdOf(snapshotId, "M:DropMeta.Hub.Go");

        var firstArgs = new List<string>
        {
            $"--symbol={anchor}",
            "--direction=incoming",
            "--relations=Calls",
            "--dispatch=direct",
            "--evidence=member_body",
            "--limit=50"
        };
        if (groupBy != null)
        {
            firstArgs.Add($"--group-by={groupBy}");
            firstArgs.Add("--evidence-name-contains=Run");
        }
        using var first = await QueryJsonAsync([.. firstArgs]);
        var cursor = first.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.NotNull(cursor);

        using var store = new SqliteIndexStore(DbPath);
        store.Open();
        var snapshot = store.LoadSnapshotMetadata(snapshotId);
        var (request, parseError) = QueryRequest.Parse(
            anchor, null, null, "incoming", "Calls", "direct", null, false, null, null,
            groupBy, "member_body", groupBy != null ? "Run" : null, "50", cursor, false);
        Assert.Null(parseError);
        var (binding, bindError) = request!.Bind(store, snapshotId, snapshot);
        Assert.Null(bindError);

        static int MeasureCompact(QueryResponse candidate) =>
            PageByteCap.Utf8Bytes(JsonSerializer.Serialize(candidate, LurpJsonOptions.Compact));

        var response = QueryHandler.BuildResponse(
            store, snapshotId, snapshot, request, binding!,
            new { state = "fresh" },
            MeasureCompact, 100, pinned: false, CancellationToken.None);

        var row = groupBy == null
            ? Assert.Single(response.rows!)
            : Assert.Single(Assert.Single(response.groups!).rows);
        Assert.True(row.shortened);
        Assert.Empty(row.evidence);
        Assert.Empty(response.sources ?? []);
        var droppedBytes = MeasureCompact(response);
        var ex = Assert.Throws<McpProtocolException>(() => McpToolResult.Success(new string('x', droppedBytes), 100));
        Assert.Contains($"{droppedBytes} UTF-8 bytes", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("signature", null)]
    [InlineData("site_line", null)]
    [InlineData("member_body", null)]
    [InlineData("signature", "project")]
    [InlineData("site_line", "project")]
    [InlineData("member_body", "project")]
    public async Task NonResumedFirstRowTooSmallBudgetErrorsInsteadOfDroppingEvidence(string evidence, string? groupBy)
    {
        var lines = new List<string>
        {
            "namespace FirstRow;",
            "public static class Hub { public static void Go(string s) { } }",
            "public class Caller",
            "{",
            "    public void RunBig(int " + new string('p', 2_000) + ")",
            "    {",
            "        global::FirstRow.Hub.Go(\"" + new string('x', 2_000) + "\");"
        };
        for (var index = 0; index < 200; index++)
            lines.Add($"        System.Console.WriteLine({index});");
        lines.AddRange(["    }", "    public void Second() { global::FirstRow.Hub.Go(\"\"); }", "}", ""]);
        var snapshotId = await IndexFullAsync("FirstRow",
            new Dictionary<string, string> { ["FirstRow.cs"] = string.Join('\n', lines) });
        var anchor = SymbolIdOf(snapshotId, "M:FirstRow.Hub.Go(System.String)");

        using var store = new SqliteIndexStore(DbPath);
        store.Open();
        var snapshot = store.LoadSnapshotMetadata(snapshotId);
        var (request, parseError) = QueryRequest.Parse(
            anchor, null, null, "incoming", "Calls", "direct", null, false, null, null,
            groupBy, evidence, groupBy != null ? "RunBig" : null, "1", null, false);
        Assert.Null(parseError);
        var (binding, bindError) = request!.Bind(store, snapshotId, snapshot);
        Assert.Null(bindError);

        static int MeasureCompact(QueryResponse candidate) =>
            PageByteCap.Utf8Bytes(JsonSerializer.Serialize(candidate, LurpJsonOptions.Compact));

        QueryResponse Build(int budget) => QueryHandler.BuildResponse(
            store, snapshotId, snapshot, request, binding!,
            new { state = "fresh" },
            MeasureCompact, budget, pinned: false, CancellationToken.None);

        QueryRow RowOf(QueryResponse response) => groupBy == null
            ? Assert.Single(response.rows!)
            : Assert.Single(Assert.Single(response.groups!).rows);

        var full = Build(PageByteCap.MaxBytes);
        var fullRow = RowOf(full);
        Assert.Contains("RunBig", fullRow.symbol.symbol_id, StringComparison.Ordinal);
        Assert.Null(fullRow.shortened);
        var fullBytes = MeasureCompact(full);
        var bareRow = fullRow with { evidence = [] };
        var bare = groupBy == null
            ? full with { rows = [bareRow], sources = [] }
            : full with { groups = [full.groups![0] with { rows = [bareRow] }], sources = [] };
        var budget = MeasureCompact(bare) + 50;
        Assert.True(budget < fullBytes);

        var response = Build(budget);
        var row = RowOf(response);
        Assert.NotEmpty(row.evidence);
        Assert.NotEmpty(response.sources!);
        var needed = MeasureCompact(response);
        var error = Assert.Throws<McpProtocolException>(() => McpToolResult.Success(new string('x', needed), budget));
        Assert.Contains($"{needed} UTF-8 bytes", error.Message, StringComparison.Ordinal);
        Assert.Contains($"{budget}-byte ceiling", error.Message, StringComparison.Ordinal);

        if (evidence == "member_body")
        {
            Assert.True(needed < fullBytes);
            Assert.True(row.shortened);
            Assert.Contains(row.evidence, static entry => entry.view == "signature");
            var pending = Assert.Single(response.sources!, static source => source.ranges != null);
            Assert.False(Assert.Single(pending.ranges!).delivered);
            Assert.Equal(6, CursorResume(response.page.next_cursor!).Line);
        }
        else
        {
            Assert.Equal(fullBytes, needed);
            Assert.Null(row.shortened);
        }

        var retried = Build(needed);
        Assert.Equal(needed, MeasureCompact(retried));
        Assert.NotEmpty(RowOf(retried).evidence);
    }

    [Fact]
    public async Task OversizedPartialType()
    {
        var methodLines = new List<string>();
        for (var index = 0; index < 2600; index++)
            methodLines.Add($"        x += {index};");
        var partOneLines = new List<string>
        {
            "namespace PartialBig;",
            "public partial class BigPartial",
            "{",
            "    public void One()",
            "    {",
            "        var x = 0;"
        };
        partOneLines.AddRange(methodLines);
        partOneLines.AddRange(["    }", "}", ""]);
        var partOne = string.Join('\n', partOneLines);
        var partTwoLines = new List<string>
        {
            "namespace PartialBig;",
            "public partial class BigPartial",
            "{",
            "    public void Two()",
            "    {",
            "        var y = 0;"
        };
        partTwoLines.AddRange(methodLines.Select(static line => line.Replace("x", "y", StringComparison.Ordinal)));
        partTwoLines.AddRange(["    }", "}", ""]);
        var partTwo = string.Join('\n', partTwoLines);
        var snapshotId = await IndexFullAsync("PartialBig", new Dictionary<string, string>
        {
            ["P1.cs"] = partOne,
            ["P2.cs"] = partTwo,
            ["Driver.cs"] = "namespace PartialBig;\npublic static class Driver { public static void Run() { } }\n"
        });
        var driver = SymbolIdOf(snapshotId, "M:PartialBig.Driver.Run");
        var type = SymbolIdOf(snapshotId, "T:PartialBig.BigPartial");
        Assert.Equal(2L, Sql<long>(
            "SELECT COUNT(*) FROM declarations d JOIN snapshot_symbols ss ON ss.symbol_id = d.symbol_id AND ss.snapshot_id = @s WHERE d.symbol_id = @p;",
            ("@s", snapshotId), ("@p", type)));
        SeedExplicit(snapshotId, AssemblyOf(driver),
            [(driver, type, "Calls", "src/PartialBig/Driver.cs", 2)]);
        var fullBody = await GetSymbolViewAsync(type, "body");
        Assert.True(Encoding.UTF8.GetByteCount(fullBody) > 40_000, "partial type body is oversized");

        var cursor = (string?)null;
        var pages = 0;
        var sawPartOne = false;
        var sawPartZero = false;
        var byDocument = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        var documentOrder = new List<string>();
        do
        {
            var args = new List<string>
            {
                $"--symbol={driver}", "--direction=outgoing", "--relations=Calls",
                "--dispatch=direct", "--evidence=member_body", "--limit=50"
            };
            if (cursor != null)
                args.Add($"--cursor={cursor}");
            using var document = await QueryJsonAsync([.. args]);
            var root = document.RootElement;
            var row = Assert.Single(root.GetProperty("rows").EnumerateArray());
            var sources = SourcesOf(root);
            var bodyEntry = EvidenceOf(row, "body");
            Assert.NotNull(bodyEntry);
            if (bodyEntry!.Value.GetProperty("source_ids").ValueKind == JsonValueKind.Array)
            {
                foreach (var id in bodyEntry.Value.GetProperty("source_ids").EnumerateArray())
                {
                    var source = sources[id.GetString()!];
                    var path = source.GetProperty("document").GetString()!;
                    if (!byDocument.TryGetValue(path, out var builder))
                    {
                        byDocument[path] = builder = new StringBuilder();
                        documentOrder.Add(path);
                    }
                    builder.Append(source.GetProperty("text").GetString());
                }
            }
            if (row.TryGetProperty("shortened", out var shortened) && shortened.GetBoolean())
                Assert.Equal("size", root.GetProperty("page").GetProperty("page_end").GetString());
            cursor = root.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : root.GetProperty("page").GetProperty("next_cursor").GetString();
            if (cursor != null)
            {
                var resume = CursorResume(cursor);
                if (resume.Part == 0)
                    sawPartZero = true;
                if (resume.Part == 1)
                    sawPartOne = true;
            }
            pages++;
            Assert.True(pages <= 30, "cursor does not advance");
        } while (cursor != null);

        Assert.True(sawPartZero);
        Assert.True(sawPartOne);
        var joined = string.Join("\n\n", documentOrder.Select(path => byDocument[path].ToString()));
        Assert.Equal(fullBody, joined);
    }

    private static string JoinedBody(JsonElement row, Dictionary<string, JsonElement> sources)
    {
        var entries = row.GetProperty("evidence").EnumerateArray()
            .Where(static entry => entry.GetProperty("view").GetString() == "body")
            .ToList();
        Assert.NotEmpty(entries);
        return string.Join("\n\n", entries.SelectMany(entry =>
            entry.GetProperty("source_ids").EnumerateArray().Select(id => sources[id.GetString()!].GetProperty("text").GetString()!)));
    }

    private async Task<(string SnapshotId, string AnchorId, string IgoId)> IndexMappingHubAsync()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Anchor.cs"] = string.Join('\n',
                "namespace Core;",
                "public interface IGo { void Go(); }",
                "public class Anchor : IGo { public void Go() { } }",
                "")
        });
        CreateProject("App", new Dictionary<string, string>
        {
            ["Callers.cs"] = string.Join('\n',
                "namespace App;",
                "public class Callers",
                "{",
                "    public void A1(global::Core.Anchor a) => a.Go();",
                "    public void A2(global::Core.Anchor a) => a.Go();",
                "    public void MappingConflictHandler(global::Core.Anchor a) => a.Go();",
                "    public void AContract(global::Core.IGo g) => g.Go();",
                "}",
                "")
        }, projectReferences: ["Core"]);
        CreateProject("Tools", new Dictionary<string, string>
        {
            ["Callers.cs"] = string.Join('\n',
                "namespace Tools;",
                "public class Callers",
                "{",
                "    public void T1(global::Core.Anchor a) => a.Go();",
                "    public void TContract(global::Core.IGo g) => g.Go();",
                "}",
                "")
        }, projectReferences: ["Core"]);
        var snapshotId = await RunFullIndexAsync(DbPath);
        return (snapshotId, SymbolIdOf(snapshotId, "M:Core.Anchor.Go"),
            SymbolIdOf(snapshotId, "M:Core.IGo.Go"));
    }

    private sealed record GroupRow(string Direction, string? Project, string? DispatchRoute,
        int Symbols, int Relationships, int Sites, bool Exact, bool SitesExact);

    private List<GroupRow> GroupOracle(string snapshotId, string anchorId, string igoId)
    {
        var rows = new List<GroupRow>();
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH raw AS (
                SELECT e.edge_id, e.provenance, e.source_symbol_id AS far,
                       substr(e.source_symbol_id, instr(e.source_symbol_id, '|') + 1) AS assembly,
                       CASE WHEN e.target_symbol_id = @a THEN 'direct' ELSE 'via_contract' END AS route
                FROM edges e
                WHERE e.snapshot_id = @s AND e.kind = 'Calls'
                  AND e.target_symbol_id IN (@a, @i)
                  AND e.source_symbol_id NOT IN (@a, @i)
            ),
            rel AS (
                SELECT edge_id, provenance, far, route,
                       CASE WHEN instr(assembly, ',') > 0
                            THEN substr(assembly, 1, instr(assembly, ',') - 1)
                            ELSE assembly END AS project
                FROM raw
            ),
            groups AS (
                SELECT project, route, COUNT(DISTINCT far) AS symbols, COUNT(DISTINCT edge_id) AS relationships
                FROM rel GROUP BY project, route
            )
            SELECT g.project, g.route, g.symbols, g.relationships,
                   (SELECT COUNT(*) FROM (
                       SELECT DISTINCT es.document_path, es.start_line, es.start_column, es.end_line, es.end_column
                       FROM rel r JOIN edge_sites es ON es.edge_id = r.edge_id AND es.provenance = r.provenance
                       WHERE r.project = g.project AND r.route = g.route AND es.is_cross_generated = 0)) AS sites
            FROM groups g
            ORDER BY g.project COLLATE BINARY, g.route COLLATE BINARY;
            """;
        command.Parameters.AddWithValue("@s", snapshotId);
        command.Parameters.AddWithValue("@a", anchorId);
        command.Parameters.AddWithValue("@i", igoId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(new GroupRow("incoming", reader.GetString(0), reader.GetString(1),
                reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), true, true));
        return rows;
    }

    [Fact]
    public async Task GroupedEvidence()
    {
        var (snapshotId, anchor, igo) = await IndexMappingHubAsync();
        var oracle = GroupOracle(snapshotId, anchor, igo);
        Assert.Equal(
            ["App direct 3 3 3", "App via_contract 1 1 1", "Tools direct 1 1 1", "Tools via_contract 1 1 1"],
            oracle.Select(static row => $"{row.Project} {row.DispatchRoute} {row.Symbols} {row.Relationships} {row.Sites}").ToArray());
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges e JOIN snapshot_symbols ss ON ss.symbol_id = e.source_symbol_id AND ss.snapshot_id = e.snapshot_id WHERE e.snapshot_id = @s AND e.target_symbol_id = @a AND e.kind = 'Calls' AND ss.fqn LIKE '%MappingConflict%';",
            ("@s", snapshotId), ("@a", anchor)));

        using var baseDocument = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--group-by=project,dispatch_route", "--limit=500");
        var baseRoot = baseDocument.RootElement;
        var baseGroups = baseRoot.GetProperty("groups").EnumerateArray().Select(group =>
            new GroupRow(group.GetProperty("direction").GetString()!, group.GetProperty("project").GetString(),
                group.GetProperty("dispatch_route").GetString(), group.GetProperty("symbols").GetInt32(),
                group.GetProperty("relationships").GetInt32(), group.GetProperty("sites").GetInt32(),
                group.GetProperty("exact").GetBoolean(), group.GetProperty("sites_exact").GetBoolean())).ToList();
        Assert.Equal(oracle, baseGroups);

        using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--group-by=project,dispatch_route",
            "--evidence=member_body", "--evidence-name-contains=MappingConflict", "--limit=500");
        var root = document.RootElement;
        var groups = root.GetProperty("groups").EnumerateArray().ToList();
        var evidenceGroups = groups.Select(group =>
            new GroupRow(group.GetProperty("direction").GetString()!, group.GetProperty("project").GetString(),
                group.GetProperty("dispatch_route").GetString(), group.GetProperty("symbols").GetInt32(),
                group.GetProperty("relationships").GetInt32(), group.GetProperty("sites").GetInt32(),
                group.GetProperty("exact").GetBoolean(), group.GetProperty("sites_exact").GetBoolean())).ToList();
        Assert.Equal(baseGroups, evidenceGroups);
        var listedRows = groups.SelectMany(static group => group.GetProperty("rows").EnumerateArray()).ToList();
        var row = Assert.Single(listedRows);
        var fqn = row.GetProperty("symbol").GetProperty("fqn").GetString()!;
        Assert.Contains("MappingConflictHandler", fqn, StringComparison.Ordinal);
        var sources = SourcesOf(root);
        var handlerId = row.GetProperty("symbol").GetProperty("symbol_id").GetString()!;
        Assert.Equal(await GetSymbolViewAsync(handlerId, "body"), JoinedBody(row, sources));
        Assert.Equal(baseRoot.GetProperty("counts").GetProperty("relationships").GetProperty("matched").GetInt32(),
            root.GetProperty("counts").GetProperty("relationships").GetProperty("matched").GetInt32());
        Assert.Equal(baseRoot.GetProperty("counts").GetProperty("relationships").GetProperty("shown").GetInt32(),
            root.GetProperty("counts").GetProperty("relationships").GetProperty("shown").GetInt32());
        Assert.Equal(baseRoot.GetProperty("counts").GetProperty("relationships").GetProperty("remaining").GetInt32(),
            root.GetProperty("counts").GetProperty("relationships").GetProperty("remaining").GetInt32());
    }

    [Fact]
    public async Task GroupedOversizedRow()
    {
        var bodyLines = new List<string>();
        for (var index = 0; index < 4200; index++)
            bodyLines.Add($"        v += {index};");
        var groupedLines = new List<string>
        {
            "namespace GroupBig;",
            "public static class Hub { public static void Go() { } }",
            "public class BigCaller",
            "{",
            "    public void MappingConflict()",
            "    {",
            "        var v = 0;"
        };
        groupedLines.AddRange(bodyLines);
        groupedLines.AddRange(["        Hub.Go();", "    }", "}", ""]);
        var source = string.Join('\n', groupedLines);
        var snapshotId = await IndexFullAsync("GroupBig", new Dictionary<string, string> { ["GroupBig.cs"] = source });
        var anchor = SymbolIdOf(snapshotId, "M:GroupBig.Hub.Go");
        var big = SymbolIdOf(snapshotId, "M:GroupBig.BigCaller.MappingConflict");
        Assert.Equal(1L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@src", big), ("@dst", anchor)));
        var fullBody = await GetSymbolViewAsync(big, "body");
        var cursor = (string?)null;
        var collected = new StringBuilder();
        var pages = 0;
        var sawShortened = false;
        do
        {
            var args = new List<string>
            {
                $"--symbol={anchor}", "--direction=incoming", "--relations=Calls",
                "--group-by=project,dispatch_route", "--evidence=member_body",
                "--evidence-name-contains=MappingConflict", "--limit=50"
            };
            if (cursor != null)
                args.Add($"--cursor={cursor}");
            using var document = await QueryJsonAsync([.. args]);
            var root = document.RootElement;
            var group = Assert.Single(root.GetProperty("groups").EnumerateArray());
            Assert.Equal(1, group.GetProperty("symbols").GetInt32());
            Assert.Equal(1, group.GetProperty("relationships").GetInt32());
            Assert.Equal(1, group.GetProperty("sites").GetInt32());
            var relationCounts = root.GetProperty("counts").GetProperty("relationships");
            var lastPage = root.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null;
            Assert.Equal(1, relationCounts.GetProperty("matched").GetInt32());
            Assert.Equal(pages == 0 ? 1 : 0, relationCounts.GetProperty("shown").GetInt32());
            Assert.Equal(lastPage ? 0 : 1, relationCounts.GetProperty("remaining").GetInt32());
            var row = Assert.Single(group.GetProperty("rows").EnumerateArray());
            var sources = SourcesOf(root);
            var bodyEntry = EvidenceOf(row, "body");
            Assert.NotNull(bodyEntry);
            if (bodyEntry!.Value.GetProperty("reason").ValueKind == JsonValueKind.Null)
                collected.Append(TextOf(bodyEntry.Value, sources));
            if (row.TryGetProperty("shortened", out var shortened) && shortened.GetBoolean())
            {
                sawShortened = true;
                Assert.Equal("size", root.GetProperty("page").GetProperty("page_end").GetString());
            }
            cursor = root.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
                ? null
                : root.GetProperty("page").GetProperty("next_cursor").GetString();
            pages++;
            Assert.True(pages <= 20, "cursor does not advance");
        } while (cursor != null);
        Assert.True(sawShortened);
        Assert.Equal(fullBody, collected.ToString());
    }

    [Fact]
    public async Task GroupedBoundaryRowsCounts()
    {
        var linesA = new List<string>
        {
            "namespace GroupSplit;",
            "public static class Hub { public static void Go() { } }",
            "public class CallerA",
            "{",
            "    public void RunA()",
            "    {",
            "        var a = 0;"
        };
        for (var index = 0; index < 1000; index++)
            linesA.Add($"        a += {index};");
        linesA.AddRange(["        Hub.Go();", "    }", "}", ""]);
        var linesB = new List<string>
        {
            "namespace GroupSplit;",
            "public class CallerB",
            "{",
            "    public void RunB()",
            "    {",
            "        var b = 0;"
        };
        for (var index = 0; index < 1000; index++)
            linesB.Add($"        b += {index};");
        linesB.AddRange(["        Hub.Go();", "    }", "}", ""]);
        var source = string.Join('\n', linesA) + string.Join('\n', linesB);
        var snapshotId = await IndexFullAsync("GroupSplit", new Dictionary<string, string> { ["GroupSplit.cs"] = source });
        var anchor = SymbolIdOf(snapshotId, "M:GroupSplit.Hub.Go");
        Assert.Equal(2L, Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @dst AND kind = 'Calls';",
            ("@s", snapshotId), ("@dst", anchor)));

        using var first = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct", "--group-by=project",
            "--evidence=member_body", "--evidence-name-contains=Run", "--limit=50");
        var firstRoot = first.RootElement;
        var firstGroup = Assert.Single(firstRoot.GetProperty("groups").EnumerateArray());
        Assert.Single(firstGroup.GetProperty("rows").EnumerateArray());
        var firstCounts = firstRoot.GetProperty("counts").GetProperty("relationships");
        Assert.Equal(2, firstCounts.GetProperty("matched").GetInt32());
        Assert.Equal(2, firstCounts.GetProperty("shown").GetInt32());
        Assert.Equal(2, firstCounts.GetProperty("remaining").GetInt32());
        var cursor = firstRoot.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.NotNull(cursor);

        using var second = await QueryJsonAsync($"--symbol={anchor}", "--direction=incoming",
            "--relations=Calls", "--dispatch=direct", "--group-by=project",
            "--evidence=member_body", "--evidence-name-contains=Run", "--limit=50", $"--cursor={cursor}");
        var secondRoot = second.RootElement;
        var secondGroup = Assert.Single(secondRoot.GetProperty("groups").EnumerateArray());
        Assert.Single(secondGroup.GetProperty("rows").EnumerateArray());
        var secondCounts = secondRoot.GetProperty("counts").GetProperty("relationships");
        Assert.Equal(2, secondCounts.GetProperty("matched").GetInt32());
        Assert.Equal(0, secondCounts.GetProperty("shown").GetInt32());
        Assert.Equal(0, secondCounts.GetProperty("remaining").GetInt32());
        Assert.Equal(JsonValueKind.Null, secondRoot.GetProperty("page").GetProperty("next_cursor").ValueKind);
    }

}
