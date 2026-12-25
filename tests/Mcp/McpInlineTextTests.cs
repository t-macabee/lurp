using System.Text.Json.Nodes;
using Lurp.Mcp.Formatting;
using Lurp.Shared;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests.Mcp;

public sealed class McpInlineTextTests
{
    private static readonly FreshnessStamp Fresh =
        new("fresh", "stat", 0, [], new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "snap", "documents_only");

    private static void AssertSingleLine(string text)
    {
        Assert.DoesNotContain('\r', text);
        Assert.DoesNotContain('\n', text);
    }

    [Fact]
    public void Search_Query_Newlines_StayOnHeaderLine()
    {
        var text = McpSearchFormatter.Format(
            "snap", Fresh, true, "foo\r\nbar", "all", [], [], 0, PageEnvelope.Keyset(0, 0, null, null), null);
        var lines = text.Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Contains("query=\"foo bar\" type=all", lines[0]);
        AssertSingleLine(lines[0]);
    }

    [Fact]
    public void GetSymbol_ItemError_Requested_Newlines_StayOnItemLine()
    {
        var item = new RenderedSymbolItem(null, ["bad\r\nsym"], "not found", [], [], null, false, null, null);
        var text = McpGetSymbolFormatter.FormatSymbols(
            "snap", Fresh, true, false, [item], PageEnvelope.Keyset(1, 1, null, null), null);
        var lines = text.Split('\n');
        var errorLine = Assert.Single(lines, l => l.StartsWith("item_error requested=", StringComparison.Ordinal));
        Assert.Contains("requested=\"bad sym\": not found", errorLine);
        AssertSingleLine(errorLine);
        Assert.Equal(3, lines.Length);
    }

    [Fact]
    public void Status_ManifestString_Newlines_StayOnScalarLine()
    {
        var detail = new StatusDetailInfo(
            null, null, null, new JsonObject { ["note"] = "line1\r\nline2" }, null, 0, null, null, null, null, null);
        var text = McpStatusFormatter.FormatUnindexed(1, "no snapshot", detail);
        var lines = text.Split('\n');
        var manifestLine = Assert.Single(lines, l => l == "  note: line1 line2");
        Assert.DoesNotContain('\r', text);
        Assert.Contains("manifest:", lines);
        Assert.Equal(lines.Length, text.Split('\n').Length);
        AssertSingleLine(manifestLine);
    }

    [Fact]
    public void FormatContinue_StringArgument_Newlines_StayOnLine()
    {
        var text = McpTextPrimitives.FormatContinue("lurp_search", [("query", "foo\r\nbar")]);
        Assert.Equal("continue: lurp_search query=\"foo bar\"", text);
        AssertSingleLine(text);
    }

    [Fact]
    public void Context_Completeness_BareTfmsListAndSingleSpaceRows()
    {
        var anchor = new CapsuleAnchor("M:Hub.Run", "Hub.Run", "Method", "") { SnapshotId = "snap" };
        var capsule = new ContextCapsule(anchor)
        {
            Budget = 1000,
            Completeness = new SnapshotCompleteness
            {
                ActiveTfms = new Dictionary<string, string> { ["Hub"] = "net10.0", ["With Space"] = "net 10" },
                BindingIncompletenessTotal = 2,
                BindingIncompletenessSummary = [new BindingIncompletenessSummary("MyProj", "UnresolvedType", 2)],
                BindingIncompleteness = [new BindingIncompletenessRecord("MyProj", null, "UnresolvedType", 2, "v", "some detail")]
            }
        };
        var text = McpContextFormatter.Format(capsule, Fresh, true, null);
        var lines = text.Split('\n');
        Assert.Contains("completeness: tfms=Hub=net10.0,\"With Space\"=\"net 10\" incomplete=2 (UnresolvedType=2)", lines);
        Assert.Contains("  MyProj UnresolvedType: some detail", lines);
        var facts = McpReplyReader.ReadContext(text);
        Assert.NotNull(facts.Completeness);
        Assert.Equal("net10.0", facts.Completeness.Tfms["Hub"]);
        Assert.Equal("net 10", facts.Completeness.Tfms["With Space"]);
        Assert.Equal(["MyProj UnresolvedType: some detail"], facts.Completeness.DetailLines);
    }
}
