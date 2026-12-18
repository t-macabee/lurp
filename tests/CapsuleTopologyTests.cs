using System.Text;
using System.Text.Json;
using Lurp.Parity.Shared;

namespace Lurp.Tests;

public sealed class CapsuleTopologyTests : IntegrationTestBase
{
    private const string DocumentPath = "src/TopoFixture/Topo.cs";
    private const int CalleeLine = 5;
    private const int GapLine = 9;
    private const int PastLastDeclarationLine = 15;
    private const string Source = """
        namespace TopoFixture;

        public static class Work
        {
            public static void Callee() { }

            public static void Caller() { Callee(); }
        }

        public static class Other
        {
            public static void Unused() { }
        }
        """;

    private async Task<string> IndexAsync()
    {
        CreateProject("TopoFixture", new Dictionary<string, string> { ["Topo.cs"] = Source });
        return await RunFullIndexAsync(DbPath);
    }

    private async Task<McpServeProcess> StartServerAsync()
    {
        var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--solution={SolutionPath}", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("capsule-topology", TimeSpan.FromSeconds(30));
        return server;
    }

    private static async Task<JsonElement> CallContextAsync(McpServeProcess server, object arguments)
    {
        var result = await server.Client.CallToolAsync("lurp_context", arguments, TimeSpan.FromSeconds(30));
        return result.GetProperty("structuredContent").Clone();
    }

    private static async Task<JsonElement> SendContextAsync(McpServeProcess server, object arguments)
    {
        return (await server.Client.SendAsync("tools/call", new { name = "lurp_context", arguments }, TimeSpan.FromSeconds(30))).Clone();
    }

    private static string ToolErrorText(JsonElement response)
    {
        Assert.False(response.TryGetProperty("error", out _), $"Expected a tool result: {response}");
        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean(), response.GetRawText());
        var content = Assert.Single(result.GetProperty("content").EnumerateArray());
        Assert.Equal("text", content.GetProperty("type").GetString());
        return content.GetProperty("text").GetString()!;
    }

    private long CountSpanCoveringLine(string snapshotId, int line)
    {
        var lines = Source.Split('\n');
        Assert.InRange(line, 1, lines.Length);
        var prefix = string.Join("\n", lines.Take(line - 1)) + (line > 1 ? "\n" : "");
        var lineStart = Encoding.UTF8.GetByteCount(prefix);
        var lineEnd = line < lines.Length
            ? lineStart + Encoding.UTF8.GetByteCount(lines[line - 1] + "\n")
            : lineStart + Encoding.UTF8.GetByteCount(lines[line - 1]);
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM declarations d
            JOIN snapshot_declarations sdecl ON sdecl.declaration_id = d.declaration_id AND sdecl.snapshot_id = @snapshot
            JOIN document_versions dv ON dv.document_version_id = d.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            JOIN snapshot_documents sd ON sd.document_version_id = d.document_version_id AND sd.snapshot_id = @snapshot
            WHERE doc.relative_path = @path
              AND d.full_start IS NOT NULL AND d.full_end IS NOT NULL
              AND d.full_start < @lineEnd AND d.full_end > @lineStart;
            """;
        command.Parameters.AddWithValue("@snapshot", snapshotId);
        command.Parameters.AddWithValue("@path", DocumentPath);
        command.Parameters.AddWithValue("@lineStart", lineStart);
        command.Parameters.AddWithValue("@lineEnd", lineEnd);
        return (long)command.ExecuteScalar()!;
    }

    private long CountDocumentDeclarations(string snapshotId)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM declarations d
            JOIN snapshot_declarations sdecl ON sdecl.declaration_id = d.declaration_id AND sdecl.snapshot_id = @snapshot
            JOIN document_versions dv ON dv.document_version_id = d.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            JOIN snapshot_documents sd ON sd.document_version_id = d.document_version_id AND sd.snapshot_id = @snapshot
            WHERE doc.relative_path = @path;
            """;
        command.Parameters.AddWithValue("@snapshot", snapshotId);
        command.Parameters.AddWithValue("@path", DocumentPath);
        return (long)command.ExecuteScalar()!;
    }

    private string FindSymbolId(string snapshotId, string fqn)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT symbol_id FROM snapshot_symbols WHERE snapshot_id = @snapshot AND fqn = @fqn;";
        command.Parameters.AddWithValue("@snapshot", snapshotId);
        command.Parameters.AddWithValue("@fqn", fqn);
        return (string)command.ExecuteScalar()!;
    }

    private long CountIncomingOracleSymbols(string snapshotId, string anchorId)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(DISTINCT e.source_symbol_id)
            FROM edges e
            JOIN snapshot_symbols ss ON ss.snapshot_id = e.snapshot_id AND ss.symbol_id = e.source_symbol_id
            WHERE e.snapshot_id = @snapshot
              AND e.target_symbol_id = @anchor
              AND e.kind NOT IN ('Declares', 'Contains', 'TestedBy');
            """;
        command.Parameters.AddWithValue("@snapshot", snapshotId);
        command.Parameters.AddWithValue("@anchor", anchorId);
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task GapCapsuleHasNullTopology()
    {
        var snapshotId = await IndexAsync();
        var lines = Source.Split('\n');
        Assert.Equal("", lines[GapLine - 1]);
        Assert.True(CountDocumentDeclarations(snapshotId) > 0);
        Assert.Equal(0, CountSpanCoveringLine(snapshotId, GapLine));
        Assert.True(CountSpanCoveringLine(snapshotId, CalleeLine) > 0);

        using var server = await StartServerAsync();
        var payload = await CallContextAsync(server, new { file = DocumentPath, line = GapLine });
        Assert.Equal(snapshotId, payload.GetProperty("snapshot_id").GetString());
        var capsule = payload.GetProperty("capsule");
        Assert.Equal("gap", capsule.GetProperty("anchor").GetProperty("kind").GetString());
        Assert.True(capsule.TryGetProperty("topology", out var topology), "topology field is missing.");
        Assert.Equal(JsonValueKind.Null, topology.ValueKind);
        Assert.Contains(capsule.GetProperty("omitted_tiers").EnumerateArray(),
            entry => entry.GetProperty("category").GetString() == "direct_callers"
                     && entry.GetProperty("reason").GetString() == "unresolved");
    }

    [Fact]
    public async Task NormalCapsuleKeepsTopology()
    {
        var snapshotId = await IndexAsync();
        var anchorId = FindSymbolId(snapshotId, "global::TopoFixture.Work.Callee");
        var oracleIncoming = CountIncomingOracleSymbols(snapshotId, anchorId);
        Assert.Equal(1, oracleIncoming);

        using var server = await StartServerAsync();
        var payload = await CallContextAsync(server, new { symbol = anchorId });
        var capsule = payload.GetProperty("capsule");
        Assert.NotEqual("gap", capsule.GetProperty("anchor").GetProperty("kind").GetString());
        var topology = capsule.GetProperty("topology");
        Assert.Equal(JsonValueKind.Object, topology.ValueKind);
        var current = topology.GetProperty("current");
        Assert.Equal(1, current.GetProperty("incoming_symbol_count").GetInt32());
        Assert.Equal(oracleIncoming, current.GetProperty("incoming_witness_path_count").GetInt32());
        Assert.Equal(oracleIncoming, current.GetProperty("total_hop_count").GetInt32());
        Assert.Equal(oracleIncoming, capsule.GetProperty("incoming_paths").GetArrayLength());
    }

    [Fact]
    public async Task GapCapsuleEdgeCases()
    {
        var snapshotId = await IndexAsync();
        using (var server = await StartServerAsync())
        {
            var pastLast = await CallContextAsync(server, new { file = DocumentPath, line = PastLastDeclarationLine });
            var pastCapsule = pastLast.GetProperty("capsule");
            Assert.Equal("gap", pastCapsule.GetProperty("anchor").GetProperty("kind").GetString());
            Assert.True(pastCapsule.TryGetProperty("topology", out var pastTopology));
            Assert.Equal(JsonValueKind.Null, pastTopology.ValueKind);

            var tierResponse = await SendContextAsync(server, new { file = DocumentPath, line = GapLine, tier = "direct_callers" });
            Assert.Equal($"no symbol found at {DocumentPath}:{GapLine}; tier needs an anchor symbol.", ToolErrorText(tierResponse));

            var missingResponse = await SendContextAsync(server, new { symbol = "TopoFixture.Nope" });
            Assert.StartsWith($"Symbol 'TopoFixture.Nope' not found in snapshot '{snapshotId}'.", ToolErrorText(missingResponse));
        }

        var sourcePath = Path.Combine(TestDir, "src", "TopoFixture", "Topo.cs");
        File.AppendAllText(sourcePath, "\n// edited after indexing\n");
        using (var staleServer = await StartServerAsync())
        {
            var stale = await CallContextAsync(staleServer, new { file = DocumentPath, line = GapLine });
            Assert.Equal("stale", stale.GetProperty("freshness").GetProperty("state").GetString());
            var staleCapsule = stale.GetProperty("capsule");
            Assert.Equal("gap", staleCapsule.GetProperty("anchor").GetProperty("kind").GetString());
            Assert.True(staleCapsule.TryGetProperty("topology", out var staleTopology));
            Assert.Equal(JsonValueKind.Null, staleTopology.ValueKind);
        }
    }
}
