using ModelContextProtocol;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Tests.Mcp;

namespace Lurp.Tests;

public sealed class DeadCandidatesEnvelopeTests : IntegrationTestBase
{
    [Fact]
    public async Task CliAndMcp_HaveTheSameEnvelopeKeys()
    {
        CreateProject("EnvelopeProj", new Dictionary<string, string>
        {
            ["Sample.cs"] = """
                            namespace EnvelopeProj;

                            internal sealed class Sample
                            {
                                internal void Unused() { }
                            }
                            """
        });
        await RunFullIndexAsync(DbPath);

        var cliJsonResult = CapturingOutputSink.Capture(sink => DeadCandidatesHandler.Run([
            "--mode=dead-candidates",
            "--output=json",
            $"--output-dir={TestDir}"
        ], sink));
        Assert.Null(cliJsonResult.Failure);

        var cliJsonlResult = CapturingOutputSink.Capture(sink => DeadCandidatesHandler.Run([
            "--mode=dead-candidates",
            "--output=jsonl",
            $"--output-dir={TestDir}"
        ], sink));
        Assert.Null(cliJsonlResult.Failure);

        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);
        var tool = new DeadCandidatesTool(session);

        using var cliDoc = JsonDocument.Parse(cliJsonResult.Stdout);
        var cliKeys = cliDoc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        var firstJsonlLine = cliJsonlResult.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0];
        using var jsonlDoc = JsonDocument.Parse(firstJsonlLine);
        Assert.Equal("meta", jsonlDoc.RootElement.GetProperty("type").GetString());
        var jsonlMetaKeys = jsonlDoc.RootElement.GetProperty("meta").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        var mcp = McpReplyReader.ReadDeadCandidates(tool.LurpDeadCandidates());
        var cli = cliDoc.RootElement;
        Assert.Equal(cli.GetProperty("snapshot_id").GetString(), mcp.SnapshotId);
        Assert.Equal(cli.GetProperty("dead_count").GetInt32(), mcp.DeadCount);
        Assert.Equal(cli.GetProperty("uncertain_count").GetInt32(), mcp.UncertainCount);
        Assert.Equal(cli.GetProperty("unresolved_count").GetInt32(), mcp.UnresolvedCount);
        Assert.Equal(cli.GetProperty("page").GetProperty("total").GetInt32(), mcp.Total);
        var cliCandidates = cli.GetProperty("candidates").EnumerateArray()
            .Select(candidate => (
                candidate.GetProperty("symbol_id").GetString()!,
                candidate.GetProperty("status").GetString()!,
                candidate.GetProperty("reason").GetString()!))
            .ToArray();
        Assert.Equal(cliCandidates, mcp.Candidates);

        Assert.Contains("candidates", cliKeys);
        Assert.DoesNotContain("candidates", jsonlMetaKeys);
        var cliWithoutCandidates = cliKeys.Where(k => k != "candidates").ToHashSet(StringComparer.Ordinal);
        Assert.Equal(cliWithoutCandidates, jsonlMetaKeys);
    }

    [Fact]
    public async Task DeadCandidates_UnknownProject_IsInvalidParams()
    {
        CreateProject("RoslynName", new Dictionary<string, string>
        {
            ["Sample.cs"] = "namespace N; internal sealed class Sample { internal void Unused() { } }"
        }, msbuildProperties: new Dictionary<string, string> { ["AssemblyName"] = "Assembly.Name" });
        var snapshotId = await RunFullIndexAsync(DbPath);

        await using var session = McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);
        var tool = new DeadCandidatesTool(session);

        foreach (var unknown in new[] { "NoSuch", "RoslynName" })
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpDeadCandidates(project: unknown)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Equal($"Project '{unknown}' not found in snapshot '{snapshotId}'.", ex.Message);

            var cli = CapturingOutputSink.Capture(sink => DeadCandidatesHandler.Run([$"--project={unknown}", $"--output-dir={TestDir}"], sink));
            Assert.Equal($"ERROR: Project '{unknown}' not found in snapshot '{snapshotId}'.", cli.Failure?.Message);
        }

        using var known = JsonDocument.Parse(McpToolText.Of(tool.LurpDeadCandidates(project: "assembly.name")));
        Assert.True(known.RootElement.GetProperty("page").GetProperty("total").GetInt32() > 0);

        using var emptyKnown = JsonDocument.Parse(McpToolText.Of(tool.LurpDeadCandidates(project: "Assembly.Name", kind: "Event")));
        Assert.Equal(0, emptyKnown.RootElement.GetProperty("page").GetProperty("total").GetInt32());

        using var document = JsonDocument.Parse(McpToolText.Of(tool.LurpDeadCandidates(document: "no/such.cs")));
        Assert.Equal(0, document.RootElement.GetProperty("page").GetProperty("total").GetInt32());

        var diagnostics = new DiagnosticsTool(session);
        using var byProjectName = JsonDocument.Parse(McpToolText.Of(diagnostics.LurpDiagnostics(project: "RoslynName", id: "CS9999")));
        Assert.Equal(0, byProjectName.RootElement.GetProperty("page").GetProperty("total").GetInt32());
        Assert.Throws<McpProtocolException>(() => McpToolText.Of(diagnostics.LurpDiagnostics(project: "Assembly.Name", id: "CS9999")));
    }
}
