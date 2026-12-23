using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using ModelContextProtocol;

namespace Lurp.Tests.Mcp;

public sealed class McpGetSourceTests : IntegrationTestBase
{
    private const string Document = "src/WinProj/Five.cs";
    private const string MissingDocument = "src/WinProj/Missing.cs";
    private const string WideDocument = "src/WideProj/Repo.cs";
    private const int WideMethodCount = 110;
    private const int WideDeclarationCount = WideMethodCount + 1;

    [Fact]
    public async Task GetSource_StartLineBeyondEndAndMissingDocument_UseExpectedMessages()
    {
        CreateProject("WinProj", new Dictionary<string, string>
        {
            ["Five.cs"] = "// l1\n// l2\n// l3\n// l4\n// l5\n"
        });
        var snapshotId = await RunFullIndexAsync(DbPath);

        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var getSource = new GetSourceTool(session);

        var rangeEx = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(getSource.LurpGetSource(document: Document, start_line: 99)));
        Assert.Equal(McpErrorCode.InvalidParams, rangeEx.ErrorCode);
        Assert.Equal($"start_line 99 is beyond the last line (6) of '{Document}'.", rangeEx.Message);

        var missingEx = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(getSource.LurpGetSource(document: MissingDocument)));
        Assert.Equal(McpErrorCode.InvalidParams, missingEx.ErrorCode);
        Assert.Equal($"Document '{MissingDocument}' not found in snapshot '{snapshotId}'.", missingEx.Message);
    }

    [Fact]
    public async Task GetSource_OutlineExceedsMaxBytes_FitsOutlineAndSetsCursor()
    {
        var source = await IndexWideInterfaceAsync();
        await using var session = CreateSession();
        var getSource = new GetSourceTool(session);

        var json = McpToolText.Of(getSource.LurpGetSource(
            document: WideDocument, start_line: 1, end_line: 6, outline: true, max_bytes: 40000));

        Assert.True(Encoding.UTF8.GetByteCount(json) <= 40000);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("truncated").GetBoolean());
        Assert.Equal(6, root.GetProperty("end_line").GetInt32());
        Assert.Equal(string.Concat(source.Split('\n').Take(6).Select(line => line + "\n")), root.GetProperty("source").GetString());

        var kept = root.GetProperty("outline").GetArrayLength();
        Assert.InRange(kept, 50, 99);
        var page = root.GetProperty("outline_page");
        Assert.Equal(kept, page.GetProperty("returned").GetInt32());
        Assert.Equal(WideDeclarationCount, page.GetProperty("total").GetInt32());
        Assert.Equal(WideDeclarationCount - kept, page.GetProperty("remaining").GetInt32());
        Assert.Equal("size", page.GetProperty("page_end").GetString());
        AssertOutlineResumes(session, root);
    }

    [Fact]
    public async Task GetSource_WholeFileAndOutlineExceedMaxBytes_ShareTheBudget()
    {
        await IndexWideInterfaceAsync();
        await using var session = CreateSession();
        var getSource = new GetSourceTool(session);

        var json = McpToolText.Of(getSource.LurpGetSource(document: WideDocument, outline: true, max_bytes: 40000));

        Assert.InRange(Encoding.UTF8.GetByteCount(json), 38000, 40000);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("truncated").GetBoolean());
        Assert.InRange(Encoding.UTF8.GetByteCount(root.GetProperty("source").GetString()!), 15000, 25000);
        Assert.InRange(root.GetProperty("outline").GetArrayLength(), 20, 99);
        Assert.Equal("size", root.GetProperty("outline_page").GetProperty("page_end").GetString());
        AssertOutlineResumes(session, root);
    }

    [Fact]
    public async Task GetSource_NoOutlineRowFits_ReturnsSourceAndACursorToTheFirstRow()
    {
        await IndexWideInterfaceAsync();
        await using var session = CreateSession();
        var getSource = new GetSourceTool(session);

        using var bare = JsonDocument.Parse(McpToolText.Of(getSource.LurpGetSource(
            document: WideDocument, start_line: 1, end_line: 2)));
        var budget = Encoding.UTF8.GetByteCount(bare.RootElement.GetRawText()) + 450;
        var json = McpToolText.Of(getSource.LurpGetSource(
            document: WideDocument, start_line: 1, end_line: 2, outline: true, max_bytes: budget));

        Assert.True(Encoding.UTF8.GetByteCount(json) <= budget);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("truncated").GetBoolean());
        Assert.Equal(0, root.GetProperty("outline").GetArrayLength());
        Assert.Equal(WideDeclarationCount, root.GetProperty("outline_page").GetProperty("remaining").GetInt32());
        Assert.Equal("size", root.GetProperty("outline_page").GetProperty("page_end").GetString());
        AssertOutlineResumes(session, root);
    }

    private McpSessionContext CreateSession() =>
        McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);

    private async Task<string> IndexWideInterfaceAsync()
    {
        var text = new StringBuilder("namespace WideProj;\n\npublic interface IBigRepository\n{\n");
        for (var i = 0; i < WideMethodCount; i++)
            text.Append(CultureInfo.InvariantCulture, $"    System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<string>> FindEntitiesMatchingCriteriaNumber{i:D3}Async(System.Collections.Generic.IReadOnlyDictionary<string, string> criteria, System.Threading.CancellationToken cancellationToken);\n");
        text.Append("}\n");
        CreateProject("WideProj", new Dictionary<string, string> { ["Repo.cs"] = text.ToString() });
        await RunFullIndexAsync(DbPath);
        return text.ToString();
    }

    private static void AssertOutlineResumes(McpSessionContext session, JsonElement root)
    {
        var names = Names(root.GetProperty("outline"));
        var cursor = root.GetProperty("outline_page").GetProperty("next_cursor").GetString();
        var outline = new OutlineTool(session);
        while (cursor is not null)
        {
            using var next = JsonDocument.Parse(McpToolText.Of(outline.LurpOutline(document: WideDocument, cursor: cursor)));
            names.AddRange(Names(next.RootElement.GetProperty("declarations")));
            var page = next.RootElement.GetProperty("page");
            Assert.Equal(WideDeclarationCount - names.Count, page.GetProperty("remaining").GetInt32());
            cursor = page.GetProperty("next_cursor").GetString();
        }

        var expected = Enumerable.Range(0, WideMethodCount).Select(i => $"FindEntitiesMatchingCriteriaNumber{i:D3}Async").ToList();
        Assert.Equal(WideDeclarationCount, names.Count);
        Assert.Contains("IBigRepository", names[0]);
        Assert.All(expected.Zip(names.Skip(1)), pair => Assert.Contains(pair.First, pair.Second));
    }

    private static List<string> Names(JsonElement rows) =>
        rows.EnumerateArray().Select(row => row.GetProperty("fully_qualified_name").GetString()!).ToList();
}
