using Lurp.Handlers;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using ModelContextProtocol;
using static Lurp.Tests.Mcp.McpReplyReader;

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
            var text = McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo.Bar"));
            var facts = ReadContext(text);
            Assert.StartsWith("context snapshot=", text, StringComparison.Ordinal);
            Assert.DoesNotContain("tier_page", text, StringComparison.Ordinal);
            Assert.Equal("M:CtxProj.Foo.Bar", facts.AnchorSymbolId);
            Assert.True(facts.IsActive);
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
                var text = McpToolText.Of(tool.LurpContext(symbol: form));
                var facts = ReadContext(text);
                Assert.Equal(snapshotId, facts.SnapshotId);
                Assert.Equal("M:CtxProj.Foo.Bar", facts.AnchorSymbolId);
                capsules.Add(text);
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
            var facts = ReadContext(tool.LurpContext(file: "src/CtxProj/Models.cs", line: 9999));
            Assert.Equal(snapshotId, facts.SnapshotId);
            Assert.True(facts.IsActive);
            Assert.Equal("gap", facts.AnchorKind);
            Assert.Null(facts.Topology);
            Assert.NotEmpty(facts.OmittedTiers);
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
            var text = McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo.Bar"));
            Assert.DoesNotContain("uncertainties_omitted", text, StringComparison.Ordinal);
            Assert.DoesNotContain("second_degree_context", text, StringComparison.Ordinal);
            var facts = ReadContext(text);
            foreach (var group in facts.Uncertainties)
            {
                Assert.False(string.IsNullOrEmpty(group.Kind));
                Assert.True(group.Count >= group.Items.Length && group.Items.Length > 0);
                Assert.NotNull(group.Items);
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
