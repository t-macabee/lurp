using Lurp.Handlers;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using ModelContextProtocol;

namespace Lurp.Tests.Mcp;

public sealed class McpContextTests : IntegrationTestBase
{
    private async Task<string> IndexFixtureAndGetSnapshot()
    {
        CreateProject("CtxProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace CtxProj {
                    public class Foo {
                        public void Bar() {}
                        public void Caller() { Bar(); }
                    }
                    public class Tests {
                        public void TestBar() { new Foo().Bar(); }
                    }
                }
                """
        });
        return await RunFullIndexAsync(DbPath);
    }

    private (McpSessionContext session, ContextTool tool) CreateSessionTool()
    {
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        var session = McpSessionContext.Create(args);
        var tool = new ContextTool(session);
        return (session, tool);
    }

    [Fact]
    public async Task Context_EnvelopeHasCoreKeys_AndNoTierPage()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            using var capsule = JsonDocument.Parse(McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo.Bar")));
            string[] expectedKeys = ["snapshot_id", "freshness", "pinned", "capsule"];
            Assert.Equal(expectedKeys, capsule.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.False(capsule.RootElement.TryGetProperty("tier_page", out _));
            Assert.Equal(JsonValueKind.Object, capsule.RootElement.GetProperty("capsule").ValueKind);
        }
    }

    [Fact]
    public async Task ThreeSymbolForms_ResolveIdentically()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            var symbolId = ResolveSymbolId(snapshotId, "global::CtxProj.Foo.Bar");
            Assert.Contains('|', symbolId);
            var forms = new[] { symbolId, "M:CtxProj.Foo.Bar", "CtxProj.Foo.Bar" };
            var capsules = new List<string>();
            foreach (var form in forms)
            {
                using var document = JsonDocument.Parse(McpToolText.Of(tool.LurpContext(symbol: form)));
                Assert.Equal(snapshotId, document.RootElement.GetProperty("snapshot_id").GetString());
                var capsule = document.RootElement.GetProperty("capsule");
                Assert.Equal(symbolId, capsule.GetProperty("anchor").GetProperty("symbol_id").GetString());
                capsules.Add(capsule.GetRawText());
            }
            Assert.Equal(capsules[0], capsules[1]);
            Assert.Equal(capsules[0], capsules[2]);
        }
    }

    [Fact]
    public async Task GapCapsule_OnUnresolvedFileLine_ReturnsSuccess()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            var json = McpToolText.Of(tool.LurpContext(file: "src/CtxProj/Models.cs", line: 9999));
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(snapshotId, doc.RootElement.GetProperty("snapshot_id").GetString());
            Assert.True(doc.RootElement.GetProperty("pinned").GetBoolean());
            var capsule = doc.RootElement.GetProperty("capsule");
            Assert.Equal("gap", capsule.GetProperty("anchor").GetProperty("kind").GetString());
            Assert.Equal(JsonValueKind.Null, capsule.GetProperty("topology").ValueKind);
            Assert.True(capsule.TryGetProperty("omitted_tiers", out var omitted));
            Assert.True(omitted.GetArrayLength() > 0);
        }
    }

    [Fact]
    public async Task MismatchedSnapshotId_ReturnsInvalidParams()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() =>
                McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo.Bar", snapshot_id: "mismatch-snapshot-id")));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal("snapshot 'mismatch-snapshot-id' not found.", ex.Message);
        }
    }

    [Fact]
    public async Task Context_HalfAnchorPair_IsInvalidParams()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            var cases = new[]
            {
                () => McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo", file: "src/CtxProj/Models.cs")),
                () => McpToolText.Of(tool.LurpContext(file: "src/CtxProj/Models.cs")),
                () => McpToolText.Of(tool.LurpContext(line: 2))
            };
            foreach (var call in cases)
            {
                var ex = Assert.Throws<McpProtocolException>(call);
                Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
                Assert.Equal("file and line must be given together.", ex.Message);
            }
        }
    }

    [Fact]
    public async Task Context_Capsule_GroupsUncertaintiesByKind()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            using var doc = JsonDocument.Parse(McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo.Bar")));
            var capsule = doc.RootElement.GetProperty("capsule");
            Assert.False(capsule.TryGetProperty("uncertainties_omitted", out _));
            Assert.False(capsule.TryGetProperty("second_degree_context", out _));
            foreach (var group in capsule.GetProperty("uncertainties").EnumerateArray())
            {
                Assert.Equal(JsonValueKind.String, group.GetProperty("kind").ValueKind);
                Assert.Equal(JsonValueKind.Number, group.GetProperty("count").ValueKind);
                Assert.Equal(JsonValueKind.Array, group.GetProperty("items").ValueKind);
            }
        }
    }

    [Fact]
    public async Task Context_PreCancelledToken_Throws()
    {
        await IndexFixtureAndGetSnapshot();
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() =>
                McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo", cancellationToken: cts.Token)));
        }
    }

    [Fact]
    public async Task Context_UnknownFile_IsInvalidParams()
    {
        var snapshotId = await IndexFixtureAndGetSnapshot();
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpContext(file: "no/such.cs", line: 1)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal($"Document 'no/such.cs' not found in snapshot '{snapshotId}'.", ex.Message);

            var cli = CapturingOutputSink.Capture(sink => ContextHandler.Run(
                ["--file=no/such.cs", "--line=1", $"--output-dir={Path.GetDirectoryName(DbPath)!}"], sink));
            Assert.Equal($"ERROR: Document 'no/such.cs' not found in snapshot '{snapshotId}'.", cli.Failure?.Message);
        }
    }
}
