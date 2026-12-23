using System.Globalization;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Workspace;
using ModelContextProtocol;
using Lurp.Parity.Shared;

namespace Lurp.Tests.Mcp;

public sealed class RequestErrorParityTests : IntegrationTestBase
{
    private async Task IndexFixtureAsync()
    {
        CreateProject("ReqProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace ReqProj;

                public class Foo
                {
                    public void Bar() { }
                }
                """
        });
        await RunFullIndexAsync(DbPath);
    }

    [Fact]
    public async Task ImpactAndContext_InvalidInputs_GiveTheSameErrorOnBothSurfaces()
    {
        await IndexFixtureAsync();
        var outputDir = Path.GetDirectoryName(DbPath)!;
        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={outputDir}"]);
        var impactTool = new ImpactTool(session);
        var contextTool = new ContextTool(session);
        var sink = new CapturingOutputSink();

        void AssertSame(string flagName, string propertyName, string template, Action cliCall, Action mcpCall)
        {
            var cliEx = Assert.Throws<CliExitException>(cliCall);
            Assert.Equal("ERROR: " + string.Format(CultureInfo.InvariantCulture, template, flagName), cliEx.Message);

            var mcpEx = Assert.Throws<McpProtocolException>(mcpCall);
            Assert.Equal(McpErrorCode.InvalidParams, mcpEx.ErrorCode);
            Assert.Equal(string.Format(CultureInfo.InvariantCulture, template, propertyName), mcpEx.Message);
        }

        AssertSame(
            "--max-depth", "max_depth",
            "{0} must be a positive integer.",
            () => ImpactHandler.Run(["--symbol=ReqProj.Foo.Bar", "--max-depth=0", $"--output-dir={outputDir}"], sink),
            () => McpToolText.Of(impactTool.LurpImpact(symbol: "ReqProj.Foo.Bar", max_depth: 0)));

        AssertSame(
            "--kinds", "kinds",
            "{0} contains an empty item.",
            () => ImpactHandler.Run(["--symbol=ReqProj.Foo.Bar", "--kinds=Calls,", $"--output-dir={outputDir}"], sink),
            () => McpToolText.Of(impactTool.LurpImpact(symbol: "ReqProj.Foo.Bar", kinds: ["Calls,"])));

        AssertSame(
            "--provenance", "provenance",
            $"Unknown provenance 'bogus' in {{0}}. Use one of: {string.Join(", ", Provenance.All)} (case-insensitive).",
            () => ImpactHandler.Run(["--symbol=ReqProj.Foo.Bar", "--provenance=bogus", $"--output-dir={outputDir}"], sink),
            () => McpToolText.Of(impactTool.LurpImpact(symbol: "ReqProj.Foo.Bar", provenance: ["bogus"])));

        AssertSame(
            "--direction", "direction",
            "Invalid direction 'x'. Use 'upstream' or 'downstream'.",
            () => ImpactHandler.Run(["--symbol=ReqProj.Foo.Bar", "--direction=x", $"--output-dir={outputDir}"], sink),
            () => McpToolText.Of(impactTool.LurpImpact(symbol: "ReqProj.Foo.Bar", direction: "x")));

        AssertSame(
            "--intent", "intent",
            "{0} must be one of: inspect, modify, diagnose.",
            () => ContextHandler.Run(["--symbol=ReqProj.Foo.Bar", "--intent=x", $"--output-dir={outputDir}"], sink),
            () => McpToolText.Of(contextTool.LurpContext(symbol: "ReqProj.Foo.Bar", intent: "x")));

        AssertSame(
            "--max-hops", "max_hops",
            "{0} must be a positive integer.",
            () => ContextHandler.Run(["--symbol=ReqProj.Foo.Bar", "--max-hops=0", $"--output-dir={outputDir}"], sink),
            () => McpToolText.Of(contextTool.LurpContext(symbol: "ReqProj.Foo.Bar", max_hops: 0)));
    }

    [Fact]
    public async Task Query_UnknownFile_IsDocumentNotFoundOnBothSurfaces()
    {
        await IndexFixtureAsync();
        var outputDir = Path.GetDirectoryName(DbPath)!;
        string snapshotId;
        using (var store = OpenStore(DbPath))
            snapshotId = store.GetLatestSnapshotId()!;
        const string missing = "no/such.cs";

        var cli = CapturingOutputSink.Capture(sink => QueryHandler.Run(
            [$"--file={missing}", "--line=1", $"--output-dir={outputDir}"], sink));
        Assert.Equal($"ERROR: Document '{missing}' not found in snapshot '{snapshotId}'.", cli.Failure?.Message);

        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={outputDir}"]);
        var queryTool = new QueryTool(session);
        var mcp = Assert.Throws<McpProtocolException>(() =>
            McpToolText.Of(queryTool.LurpQuery(file: missing, line: 1)));
        Assert.Equal(McpErrorCode.InvalidParams, mcp.ErrorCode);
        Assert.Equal($"Document '{missing}' not found in snapshot '{snapshotId}'.", mcp.Message);
    }

    private const string RetiredTierMcpMessage =
        "lurp_context tier continuation was removed in contract 12; use a section's continue_with lurp_query request instead.";

    private const string RetiredTierCliMessage =
        "ERROR: lurp_context tier continuation was removed in contract 12; continue a cut section with --mode=query, using the arguments in its continue_with lurp_query request.";

    [Theory]
    [InlineData("--tier=direct_callers", "tier", "direct_callers")]
    [InlineData("--tier-limit=5", "tier_limit", 5)]
    [InlineData("--cursor=abc", "cursor", "abc")]
    public async Task Context_RetiredTierArguments_NameTheReplacementOnBothSurfaces(string flag, string property, object value)
    {
        await IndexFixtureAsync();
        var outputDir = Path.GetDirectoryName(DbPath)!;
        var argv = LurpTool.Argv(["--mode=context", "--symbol=ReqProj.Foo.Bar", flag, $"--output-dir={outputDir}"]);
        var cli = TestProcess.Run(argv[0], argv[1..], TimeSpan.FromMinutes(2));
        Assert.Equal(1, cli.ExitCode);
        Assert.Equal(string.Empty, cli.Stdout);
        Assert.Equal(RetiredTierCliMessage, cli.Stderr.Trim());

        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--solution={SolutionPath}", $"--output-dir={outputDir}"));
        await server.Client.InitializeAsync("retired-tier", TimeSpan.FromSeconds(30));
        var arguments = new Dictionary<string, object?> { ["symbol"] = "ReqProj.Foo.Bar", [property] = value };
        var response = await server.Client.SendAsync("tools/call",
            new { name = "lurp_context", arguments }, TimeSpan.FromSeconds(30));
        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal(RetiredTierMcpMessage, Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString());
    }

    [Fact]
    public async Task Context_EmptyCapsuleOnlyArguments_AreAbsentOnCli()
    {
        await IndexFixtureAsync();
        var outputDir = Path.GetDirectoryName(DbPath)!;

        var absent = CapturingOutputSink.Capture(sink =>
            ContextHandler.Run(["--symbol=ReqProj.Foo.Bar", "--output=json", $"--output-dir={outputDir}"], sink));
        var empty = CapturingOutputSink.Capture(sink =>
            ContextHandler.Run(["--symbol=ReqProj.Foo.Bar", "--content-budget=", "--affected-project=", "--output=json", $"--output-dir={outputDir}"], sink));

        Assert.Null(absent.Failure);
        Assert.Null(empty.Failure);
        Assert.False(string.IsNullOrWhiteSpace(absent.Stdout));
        Assert.Equal(absent.Stdout, empty.Stdout);
    }
}
