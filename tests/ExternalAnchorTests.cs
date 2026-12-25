using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Tests.Mcp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ModelContextProtocol;

namespace Lurp.Tests;

public sealed class ExternalAnchorTests : QueryFixture
{
    private const string StubIdentity = "EfStub, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
    private const string DocId = "T:Microsoft.EntityFrameworkCore.DbUpdateException";
    private const string NodeId = DocId + "|external";
    private const string Fqn = "global::Microsoft.EntityFrameworkCore.DbUpdateException";

    private async Task<string> IndexCatchersAsync()
    {
        var stub = Path.Combine(TestDir, "lib", "EfStub.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(stub)!);
        EmitStub(stub);
        CreateProject(ProjectName, new Dictionary<string, string>
        {
            ["Data.cs"] = """
                using Microsoft.EntityFrameworkCore;
                namespace Q;
                public class Data
                {
                    public void Save()
                    {
                        try { System.Console.WriteLine(); }
                        catch (DbUpdateException) { }
                    }

                    public void Delete()
                    {
                        try { System.Console.WriteLine(); }
                        catch (DbUpdateException) { }
                    }

                    public void Over() { }
                    public void Over(int x) { }
                }

                public class DbUpdateExceptionLog { }
                """
        }, metadataReferences: [stub]);
        return await RunFullIndexAsync(DbPath);
    }

    [Fact]
    public async Task IncomingCatchers()
    {
        await IndexCatchersAsync();

        using var document = await QueryJsonAsync($"--symbol={DocId}", "--direction=incoming", "--relations=Catches");

        Assert.Equal(["M:Q.Data.Delete", "M:Q.Data.Save"], RowDocIds(document.RootElement));

        await using var session = StartSession();
        var reply = McpReplyReader.ReadQuery(new QueryTool(session).LurpQuery(symbol: DocId, direction: "incoming", relations: ["Catches"]));
        Assert.Equal(["M:Q.Data.Delete", "M:Q.Data.Save"], reply.Rows!.Select(r => r.SymbolId.Split('|')[0]).ToList());
    }

    [Fact]
    public async Task AnchorOnly()
    {
        await IndexCatchersAsync();

        using var document = await QueryJsonAsync($"--symbol={DocId}");
        var root = document.RootElement;

        var anchor = root.GetProperty("anchor");
        AssertExternalAnchor(root);
        Assert.Equal("ExternalType", anchor.GetProperty("kind").GetString());
        Assert.Equal(Fqn, anchor.GetProperty("fqn").GetString());
        Assert.Equal(JsonValueKind.Null, anchor.GetProperty("project").ValueKind);
        Assert.Equal(JsonValueKind.Null, anchor.GetProperty("signature").ValueKind);
        Assert.Equal(0, anchor.GetProperty("spans").GetArrayLength());
        Assert.Equal(0, anchor.GetProperty("line_count").GetInt32());
        Assert.Equal(2, FacetsOf(root)[("incoming", "Catches")].GetProperty("symbols").GetInt32());
        Assert.DoesNotContain(root.GetProperty("unmodeled").EnumerateArray(),
            static entry => entry.GetProperty("scope").GetString() == "caller_projects");

        using var declared = await QueryJsonAsync("--symbol=M:Q.Data.Save");
        Assert.False(declared.RootElement.GetProperty("anchor").TryGetProperty("external", out _));
    }

    [Fact]
    public async Task ResolvesStoredIdentityForm()
    {
        var snapshotId = await IndexCatchersAsync();

        using var byIdentity = await QueryJsonAsync($"--symbol={DocId}|{StubIdentity}");
        AssertExternalAnchor(byIdentity.RootElement);
        using var byNodeId = await QueryJsonAsync($"--symbol={NodeId}");
        AssertExternalAnchor(byNodeId.RootElement);

        var other = $"{DocId}|EfStub, Version=9.0.0.0, Culture=neutral, PublicKeyToken=null";
        var rejected = await QueryRawAsync($"--symbol={other}");
        Assert.Equal($"ERROR: Symbol '{other}' not found in snapshot '{snapshotId}'. {HandlerBootstrap.AcceptedSymbolFormsText}",
            rejected.Failure?.Message);
    }

    [Fact]
    public async Task ResolvesFullyQualifiedName()
    {
        await IndexCatchersAsync();

        using var bare = await QueryJsonAsync("--symbol=Microsoft.EntityFrameworkCore.DbUpdateException");
        AssertExternalAnchor(bare.RootElement);
        using var global = await QueryJsonAsync($"--symbol={Fqn}");
        AssertExternalAnchor(global.RootElement);
    }

    [Theory]
    [InlineData("outgoing")]
    [InlineData("both")]
    public async Task OutgoingIsRejected(string direction)
    {
        await IndexCatchersAsync();
        const string expected = "External type anchors support only direction=incoming.";

        var cli = await QueryRawAsync($"--symbol={DocId}", $"--direction={direction}");
        Assert.Equal("ERROR: " + expected, cli.Failure?.Message);

        await using var session = StartSession();
        var mcp = Assert.Throws<McpProtocolException>(() =>
            new QueryTool(session).LurpQuery(symbol: DocId, direction: direction));
        Assert.Equal(McpErrorCode.InvalidParams, mcp.ErrorCode);
        Assert.Equal(expected, mcp.Message);
    }

    [Fact]
    public async Task CliSummaryHasNoEmptyProject()
    {
        await IndexCatchersAsync();

        var summary = await CliModeRunner.RunAsync("query", [$"--output-dir={TestDir}", "--output=summary", $"--symbol={DocId}"]);

        Assert.Contains("ExternalType (external)", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("in ,", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchFindsExternalType()
    {
        await IndexCatchersAsync();
        await using var session = StartSession();
        var search = new SearchTool(session);

        var all = McpSearchHits(McpReplyReader.ReadSearch(search.LurpSearch(query: "DbUpdateException", type: "symbol")));
        Assert.Equal([("Type", "T:Q.DbUpdateExceptionLog"), ("ExternalType", NodeId)], all);

        var filtered = McpSearchHits(McpReplyReader.ReadSearch(search.LurpSearch(query: "dbupdateexception", type: "symbol", kind: "ExternalType")));
        Assert.Equal([("ExternalType", NodeId)], filtered);

        using var cli = JsonDocument.Parse(await CliModeRunner.RunAsync("search",
            [$"--output-dir={TestDir}", "--type=symbol", "--query=DbUpdateException", "--kind=ExternalType"]));
        Assert.Equal([("ExternalType", Fqn)], SearchHits(cli.RootElement));
        var hit = Assert.Single(cli.RootElement.GetProperty("results").EnumerateArray());
        Assert.Equal(NodeId, hit.GetProperty("symbol_id").GetString());
        Assert.Equal(DocId, hit.GetProperty("doc_comment_id").GetString());
        Assert.Equal(JsonValueKind.Null, hit.GetProperty("document_path").ValueKind);

        var byFqn = McpSearchHits(McpReplyReader.ReadSearch(search.LurpSearch(
            query: "Microsoft.EntityFrameworkCore.DbUpdateException", type: "symbol")));
        Assert.Equal([("ExternalType", NodeId)], byFqn);

        var typesOnly = McpSearchHits(McpReplyReader.ReadSearch(search.LurpSearch(query: "DbUpdateException", type: "symbol", kind: "Type")));
        Assert.Equal([("Type", "T:Q.DbUpdateExceptionLog")], typesOnly);
    }

    [Fact]
    public async Task SearchCursorReachesExternalTier()
    {
        await IndexCatchersAsync();
        await using var session = StartSession();
        var search = new SearchTool(session);

        var first = McpReplyReader.ReadSearch(search.LurpSearch(query: "DbUpdateException", type: "symbol", limit: 1));
        Assert.Equal([("Type", "T:Q.DbUpdateExceptionLog")], McpSearchHits(first));
        var cursor = first.Page.NextCursor;
        Assert.NotNull(cursor);

        var second = McpReplyReader.ReadSearch(search.LurpSearch(query: "DbUpdateException", type: "symbol", limit: 1, cursor: cursor));
        Assert.Equal([("ExternalType", NodeId)], McpSearchHits(second));
        Assert.Null(second.Page.NextCursor);
    }

    [Fact]
    public async Task OtherToolsPointToQuery()
    {
        await IndexCatchersAsync();

        var entry = Program.FindMode("get-symbol")!;
        string[] args = [$"--output-dir={TestDir}", $"--symbol={DocId}", "--view=metadata"];
        var cli = await CapturingOutputSink.CaptureAsync(async sink =>
        {
            CliFlagValidation.Validate(entry, args);
            await entry.Handler(args, sink);
        });
        Assert.Equal($"ERROR: '{NodeId}' is an external type outside the snapshot; use --mode=query --direction=incoming.",
            cli.Failure?.Message);

        const string expected = $"'{NodeId}' is an external type outside the snapshot; use lurp_query with direction=incoming.";
        await using var session = StartSession();
        var tool = new GetSymbolTool(session);
        var single = Assert.Throws<McpProtocolException>(() => tool.LurpGetSymbol(symbol: NodeId));
        Assert.Equal(McpErrorCode.InvalidParams, single.ErrorCode);
        Assert.Equal(expected, single.Message);

        var batch = McpToolText.Of(tool.LurpGetSymbol(symbols: [NodeId, "M:Q.Data.Save"]));
        Assert.Contains("lurp_query with direction=incoming", batch, StringComparison.Ordinal);
        Assert.DoesNotContain("--mode=query", batch, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeclaredSymbolAmbiguityIsKept()
    {
        var snapshotId = await IndexCatchersAsync();
        var overloads = Strings(
            "SELECT symbol_id FROM snapshot_symbols WHERE snapshot_id = @s AND symbol_id LIKE 'M:Q.Data.Over%' ORDER BY symbol_id;",
            ("@s", snapshotId));
        Assert.Equal(2, overloads.Count);

        var result = await QueryRawAsync("--symbol=Q.Data.Over");

        Assert.Equal(
            $"ERROR: Symbol 'Q.Data.Over' matches 2 symbols in snapshot '{snapshotId}'. Pass one of these ids: {string.Join(", ", overloads)}.",
            result.Failure?.Message);
    }

    private McpSessionContext StartSession() =>
        McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);

    private static void AssertExternalAnchor(JsonElement root)
    {
        var anchor = root.GetProperty("anchor");
        Assert.Equal(NodeId, anchor.GetProperty("symbol_id").GetString());
        Assert.True(anchor.GetProperty("external").GetBoolean());
    }

    private static List<string> RowDocIds(JsonElement root) =>
        root.GetProperty("rows").EnumerateArray()
            .Select(static row => row.GetProperty("symbol").GetProperty("symbol_id").GetString()!.Split('|')[0])
            .ToList();

    private static List<(string? Kind, string? SymbolId)> McpSearchHits(McpReplyReader.SearchFacts facts) =>
        facts.Symbols.Select(static hit => ((string?)hit.Kind, (string?)hit.SymbolId)).ToList();

    private static List<(string? Kind, string? Fqn)> SearchHits(JsonElement root) =>
        root.GetProperty("results").EnumerateArray()
            .Select(static hit => (hit.GetProperty("kind").GetString(), hit.GetProperty("fully_qualified_name").GetString()))
            .ToList();

    private static void EmitStub(string path)
    {
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator)
            .Where(static reference => reference.Length > 0)
            .Select(static reference => MetadataReference.CreateFromFile(reference));
        var compilation = CSharpCompilation.Create("EfStub",
            [CSharpSyntaxTree.ParseText("""
                [assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
                namespace Microsoft.EntityFrameworkCore;
                public class DbUpdateException : System.Exception { }
                """)],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }
}
