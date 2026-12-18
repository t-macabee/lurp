using System.Reflection;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lurp.Tests.Mcp;

public sealed class McpToolResultTests : IntegrationTestBase
{
    private sealed record Row(string document_path, int start_line, string line_text, string result_id, string kind);

    private sealed record Payload(string text, string? missing, int n);

    [Fact]
    public void AllTools_ReturnCallToolResultDirectly()
    {
        foreach (var type in McpServeHandler.ReadToolTypes.Concat(McpServeHandler.WriteToolTypes))
        {
            var method = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Single(m => m.GetCustomAttribute<McpServerToolAttribute>() != null);
            var returnType = method.ReturnType;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
                returnType = returnType.GetGenericArguments()[0];
            Assert.True(returnType == typeof(CallToolResult),
                $"{type.Name}.{method.Name} returns {method.ReturnType.Name}, expected CallToolResult.");
            var attribute = method.GetCustomAttribute<McpServerToolAttribute>()!;
            Assert.True(attribute.UseStructuredContent);
            Assert.NotNull(attribute.OutputSchemaType);
        }
    }

    [Fact]
    public void McpToolResult_HasNoReparseFilter()
    {
        Assert.Null(typeof(McpToolResult).GetMethod("Filter", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static));
    }

    [Fact]
    public void Success_SingleTextAndStructuredContentFromOneEscapedValue()
    {
        var payload = new Payload("café \"x\" \\ <tag> & emoji 😀", null, 3);
        var result = McpToolResult.Success(payload);

        const string expected = """{"text":"caf\u00E9 \u0022x\u0022 \\ \u003Ctag\u003E \u0026 emoji \uD83D\uDE00","missing":null,"n":3}""";
        Assert.True(result.IsError != true);
        var structured = McpToolText.StructuredOf(result);
        Assert.Equal(expected, structured.GetRawText());
        Assert.Equal(expected, McpToolText.Of(result));
        Assert.Equal("café \"x\" \\ <tag> & emoji 😀", structured.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, structured.GetProperty("missing").ValueKind);
        Assert.Equal(3, structured.GetProperty("n").GetInt32());
    }

    [Fact]
    public void Success_FromElement_DoesNotDeserializeThePayloadAgain()
    {
        var rows = Enumerable.Range(0, 2000)
            .Select(i => new Row($"src/Proj/File{i}.cs", i, "line text é \"quoted\" \\ slash", $"id-{i}-xxxxxxxxxxxxxxxxxxxx", "method"))
            .ToList();
        var element = JsonSerializer.SerializeToElement(new { items = rows, count = rows.Count }, LurpJsonOptions.Compact);
        var textLength = element.GetRawText().Length;

        _ = McpToolResult.Success(element);
        _ = McpToolResult.Success(element);
        var allocated = AllocationProbe.Measure(() => _ = McpToolResult.Success(element));

        var result = McpToolResult.Success(element);
        Assert.Equal(element.GetRawText(), McpToolText.Of(result));
        Assert.True(allocated < textLength * 2L + 200_000,
            $"allocated bytes when wrapping a {textLength}-character element: {allocated}");
    }

    [Fact]
    public async Task DirectTools_ProduceBothSuccessFieldsFromOneValue()
    {
        var (_, documentPath) = await IndexAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);

        AssertBothFields(new GetSymbolTool(session).LurpGetSymbol(symbol: "ResultProj.Foo.Bar", view: "summary"));
        AssertBothFields(new FindSymbolTool(session).LurpFindSymbol(symbol: "ResultProj.Foo.Bar"));
        AssertBothFields(new SearchTool(session).LurpSearch(query: "Foo", type: "symbol"));
        AssertBothFields(new OutlineTool(session).LurpOutline(document: documentPath));
        AssertBothFields(new GetSourceTool(session).LurpGetSource(document: documentPath));
        AssertBothFields(new NavigateTool(session).LurpNavigate(file: documentPath, line: 3));
        AssertBothFields(new DiagnosticsTool(session).LurpDiagnostics());
        AssertBothFields(new AnnotationsTool(session).LurpGetAnnotations());
        AssertBothFields(new DeadCandidatesTool(session).LurpDeadCandidates());
        AssertBothFields(new QueryTool(session).LurpQuery(symbol: "ResultProj.Foo.Bar", direction: "incoming"));
        AssertBothFields(new TimingsTool(session).LurpTimings());
        AssertBothFields(new RefreshTool(session).LurpRefresh());

        var grep = AssertBothFields(new GrepTool(session).LurpGrep(query: "café"));
        Assert.Contains("café", grep.GetProperty("results")[0].GetProperty("line_text").GetString());
        Assert.Contains("\\u00E9", McpToolText.Of(new GrepTool(session).LurpGrep(query: "café")));

        var context = AssertBothFields(new ContextTool(session).LurpContext(symbol: "ResultProj.Foo.Bar"));
        Assert.Equal(JsonValueKind.Object, context.GetProperty("capsule").ValueKind);
        Assert.Equal(JsonValueKind.Null, context.GetProperty("tier_page").ValueKind);
        Assert.False(context.GetProperty("capsule").TryGetProperty("completeness", out var completeness)
            && completeness.ValueKind == JsonValueKind.Null);
        Assert.Contains("\"tier_page\":null", McpToolText.Of(new ContextTool(session).LurpContext(symbol: "ResultProj.Foo.Bar")));

        var tierPage = AssertBothFields(new ContextTool(session).LurpContext(symbol: "ResultProj.Foo.Bar", tier: "direct_callers"));
        Assert.Equal(JsonValueKind.Null, tierPage.GetProperty("capsule").ValueKind);
        Assert.Equal(JsonValueKind.Object, tierPage.GetProperty("tier_page").ValueKind);
        Assert.False(tierPage.GetProperty("tier_page").GetProperty("budget_applied").GetBoolean());

        var status = AssertBothFields(await new StatusTool(session).LurpStatus(sections: "manifest"));
        Assert.Equal(JsonValueKind.Object, status.GetProperty("detail").GetProperty("manifest").ValueKind);
    }

    [Fact]
    public async Task DirectTool_ErrorsStillThrowAndCancellationStillCancels()
    {
        _ = await IndexAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);

        var mismatch = await Assert.ThrowsAsync<McpProtocolException>(
            async () => await new StatusTool(session).LurpStatus(snapshot_id: "mismatch"));
        Assert.Equal(McpErrorCode.InvalidParams, mismatch.ErrorCode);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(
            () => new SearchTool(session).LurpSearch(query: "Foo", cancellationToken: cancelled.Token));
    }

    private async Task<(string SnapshotId, string DocumentPath)> IndexAsync()
    {
        CreateProject("ResultProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace ResultProj {
                    public class Foo {
                        public string Café() => "café 😀 \"quoted\"";
                        public void Bar() {}
                        public void Caller() { Bar(); }
                    }
                }
                """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        string documentPath;
        using (var store = OpenStore(DbPath))
            documentPath = store.GetDocumentVersionIdsByPath(snapshotId).Keys.First(k => k.Contains("Models.cs"));
        return (snapshotId, documentPath);
    }

    private static JsonElement AssertBothFields(CallToolResult result)
    {
        Assert.True(result.IsError != true);
        var structured = McpToolText.StructuredOf(result);
        var text = McpToolText.Of(result);
        Assert.Equal(structured.GetRawText(), text);
        using var parsed = JsonDocument.Parse(text);
        Assert.True(JsonElement.DeepEquals(parsed.RootElement, structured));
        return structured;
    }
}
