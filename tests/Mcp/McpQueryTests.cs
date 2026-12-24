using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Shared;
using Lurp.Tests.Docs;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using static Lurp.Tests.Mcp.McpReplyReader;

namespace Lurp.Tests.Mcp;

public sealed class McpQueryTests : IntegrationTestBase
{
    private const string AnchorSource = """
        namespace QueryProj;

        public interface IGo
        {
            void Go();
        }

        public class Anchor : IGo
        {
            public void Go() { }
        }
        """;

    private static string CallerSource()
    {
        var lines = new List<string>
        {
            "namespace QueryProj;",
            "",
            "public class Caller",
            "{",
            "    public void CallDirect(Anchor a)",
            "    {"
        };
        for (var index = 0; index < 80; index++)
            lines.Add($"        var direct{index} = {index};");
        lines.Add("        a.Go();");
        lines.Add("    }");
        lines.Add("");
        lines.Add("    public void CallInterface(IGo g)");
        lines.Add("    {");
        for (var index = 0; index < 80; index++)
            lines.Add($"        var contract{index} = {index};");
        lines.Add("        g.Go();");
        lines.Add("    }");
        lines.Add("}");
        return string.Join('\n', lines);
    }

    private async Task<(string SnapshotId, string AnchorId)> IndexFixtureAsync()
    {
        var snapshotId = await IndexFullAsync("QueryProj", new Dictionary<string, string>
        {
            ["Anchor.cs"] = AnchorSource,
            ["Caller.cs"] = CallerSource()
        });
        var anchorId = ResolveSymbolId(snapshotId, "global::QueryProj.Anchor.Go");
        var contractId = ResolveSymbolId(snapshotId, "global::QueryProj.IGo.Go");
        Assert.Equal(1L, Scalar(
            "SELECT COUNT(*) FROM snapshot_symbols WHERE snapshot_id = @s AND symbol_id = @a;",
            ("@s", snapshotId), ("@a", anchorId)));
        Assert.Equal(1L, Scalar(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", anchorId)));
        Assert.Equal(1L, Scalar(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND target_symbol_id = @a AND kind = 'Calls';",
            ("@s", snapshotId), ("@a", contractId)));
        return (snapshotId, anchorId);
    }

    private long Scalar(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private McpServeProcess StartServer() =>
        McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--solution={SolutionPath}", $"--output-dir={TestDir}"));

    private static async Task<(bool IsError, string? ErrorText, string? Text, JsonElement Payload)> SendQueryAsync(
        McpStdioClient client, object arguments, TimeSpan? timeout = null)
    {
        var response = await client.SendAsync("tools/call",
            new { name = "lurp_query", arguments }, timeout ?? TimeSpan.FromSeconds(60));
        Assert.False(response.TryGetProperty("error", out var protocolError),
            $"lurp_query returned a protocol error: {protocolError}");
        var result = response.GetProperty("result");
        var content = Assert.Single(result.GetProperty("content").EnumerateArray());
        Assert.Equal("text", content.GetProperty("type").GetString());
        var text = content.GetProperty("text").GetString()!;
        if (result.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True)
            return (true, text, null, default);
        var structured = result.GetProperty("structuredContent");
        Assert.Equal(structured.GetRawText(), text);
        return (false, null, text, structured.Clone());
    }

    private static async Task<(JsonElement Payload, string Text)> CallQueryAsync(
        McpStdioClient client, object arguments, TimeSpan? timeout = null)
    {
        var outcome = await SendQueryAsync(client, arguments, timeout);
        Assert.False(outcome.IsError, outcome.ErrorText);
        return (outcome.Payload, outcome.Text!);
    }

    private static async Task<string> CallQueryErrorAsync(McpStdioClient client, object arguments, TimeSpan? timeout = null)
    {
        var outcome = await SendQueryAsync(client, arguments, timeout);
        Assert.True(outcome.IsError, $"Expected a tool error but got: {outcome.Text}");
        return outcome.ErrorText!;
    }

    private static Dictionary<string, JsonElement> SourcesOf(JsonElement root)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var source in root.GetProperty("sources").EnumerateArray())
            result[source.GetProperty("id").GetString()!] = source.Clone();
        return result;
    }

    private static JsonElement? EvidenceOf(JsonElement row, string view)
    {
        foreach (var entry in row.GetProperty("evidence").EnumerateArray())
            if (entry.GetProperty("view").GetString() == view)
                return entry;
        return null;
    }

    private static JsonObject MinimalPageNode(string fullText)
    {
        var node = JsonNode.Parse(fullText)!.AsObject();
        var row = node["rows"]!.AsArray()[0]!.AsObject();
        row["evidence"] = new JsonArray();
        row["shortened"] = true;
        node["sources"] = new JsonArray();
        var counts = node["counts"]!.AsObject();
        counts["symbols"]!["shortened"] = 1;
        counts["relationships"]!["shortened"] = 1;
        var page = node["page"]!.AsObject();
        if (page["next_cursor"] != null)
            page["page_end"] = "size";
        return node;
    }

    private static string SizeError(int payloadBytes, int budget) =>
        $"max_bytes: the payload is {payloadBytes} UTF-8 bytes, over the {budget}-byte ceiling. Narrow the scope or raise max_bytes.";

    private static int PayloadBytesOf(string sizeError)
    {
        const string prefix = "max_bytes: the payload is ";
        Assert.StartsWith(prefix, sizeError, StringComparison.Ordinal);
        return int.Parse(sizeError[prefix.Length..].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void AssertCoverage(JsonElement payload)
    {
        Assert.Equal(JsonValueKind.Object, payload.GetProperty("anchor").ValueKind);
        Assert.Equal(JsonValueKind.Object, payload.GetProperty("counts").ValueKind);
        Assert.Equal(JsonValueKind.Object, payload.GetProperty("scan").ValueKind);
        Assert.Equal(JsonValueKind.Object, payload.GetProperty("unresolved").ValueKind);
        Assert.Equal(JsonValueKind.Array, payload.GetProperty("unmodeled").ValueKind);
        Assert.True(payload.TryGetProperty("page", out var page));
        Assert.True(page.TryGetProperty("next_cursor", out _));
        Assert.True(page.TryGetProperty("page_end", out _));
        Assert.Equal(JsonValueKind.Object, payload.GetProperty("counts").GetProperty("relationships").ValueKind);
    }

    [Fact]
    public async Task ToolAnswersLikeCli()
    {
        var (_, anchorId) = await IndexFixtureAsync();
        using var server = StartServer();
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("mcp-query", timeout);

        var cases = new (string Name, string[] Cli, object Mcp)[]
        {
            ("anchor-only",
                [$"--symbol={anchorId}"],
                new { symbol = anchorId }),
            ("selection",
                [$"--symbol={anchorId}", "--direction=incoming", "--relations=Calls"],
                new { symbol = anchorId, direction = "incoming", relations = new[] { "Calls" } }),
            ("grouped",
                [$"--symbol={anchorId}", "--direction=incoming", "--group-by=project,dispatch_route"],
                new { symbol = anchorId, direction = "incoming", group_by = new[] { "project", "dispatch_route" } }),
            ("evidence",
                [$"--symbol={anchorId}", "--direction=incoming", "--evidence=signature", "--evidence-name-contains=CallDirect"],
                new { symbol = anchorId, direction = "incoming", evidence = "signature", evidence_name_contains = "CallDirect" })
        };

        foreach (var testCase in cases)
        {
            var cliArgs = new List<string> { $"--output-dir={TestDir}", "--output=json", "--quiet" };
            cliArgs.AddRange(testCase.Cli);
            var cliJson = await CliModeRunner.RunAsync("query", [.. cliArgs]);
            using var cliDocument = JsonDocument.Parse(cliJson);
            var result = await server.Client.CallToolAsync("lurp_query", testCase.Mcp, timeout);
            var content = Assert.Single(result.GetProperty("content").EnumerateArray());
            Assert.Equal("text", content.GetProperty("type").GetString());
            var mcp = McpReplyReader.ReadQuery(content.GetProperty("text").GetString()!);
            var cli = cliDocument.RootElement;

            Assert.True(mcp.Pinned, $"{testCase.Name}: pinned must be true");
            Assert.Equal("fresh", mcp.FreshnessState);
            Assert.Equal(cli.GetProperty("snapshot_id").GetString(), mcp.SnapshotId);
            Assert.Equal(anchorId, mcp.AnchorSymbolId);
            Assert.Equal(cli.GetProperty("anchor").GetProperty("symbol_id").GetString(), mcp.AnchorSymbolId);
            Assert.Equal(cli.GetProperty("anchor").GetProperty("fqn").GetString(), mcp.AnchorFqn);
            Assert.Equal(cli.GetProperty("anchor").GetProperty("kind").GetString(), mcp.AnchorKind);

            switch (testCase.Name)
            {
                case "anchor-only":
                    Assert.NotNull(mcp.Facets);
                    Assert.NotEmpty(mcp.Facets!);
                    var cliFacets = cli.GetProperty("facets").EnumerateArray()
                        .Select(facet => new QueryFacetFact(
                            facet.GetProperty("direction").GetString()!,
                            facet.GetProperty("relation").GetString()!,
                            facet.GetProperty("symbols").GetInt32(),
                            facet.GetProperty("relationships").GetInt32(),
                            facet.GetProperty("sites").GetInt32()))
                        .ToArray();
                    Assert.Equal(cliFacets, mcp.Facets);
                    Assert.Null(mcp.Rows);
                    break;
                case "selection":
                    Assert.NotNull(mcp.Rows);
                    Assert.NotEmpty(mcp.Rows!);
                    Assert.Equal(CliQueryRows(cli), mcp.Rows);
                    Assert.Null(mcp.Facets);
                    break;
                case "grouped":
                    Assert.NotNull(mcp.Groups);
                    Assert.NotEmpty(mcp.Groups!);
                    var cliGroups = cli.GetProperty("groups").EnumerateArray()
                        .Select(group => new QueryGroupFact(
                            group.GetProperty("direction").GetString()!,
                            group.TryGetProperty("dispatch_route", out var dispatch) && dispatch.ValueKind == JsonValueKind.String ? dispatch.GetString()! : string.Empty,
                            group.TryGetProperty("project", out var projectName) && projectName.ValueKind == JsonValueKind.String ? projectName.GetString()! : string.Empty,
                            group.GetProperty("symbols").GetInt32(),
                            group.GetProperty("relationships").GetInt32(),
                            group.GetProperty("sites").GetInt32()))
                        .ToArray();
                    Assert.Equal(cliGroups, mcp.Groups);
                    Assert.Null(mcp.Rows);
                    break;
                case "evidence":
                    Assert.NotNull(mcp.Rows);
                    Assert.Single(mcp.Rows!);
                    Assert.Equal(CliQueryRows(cli), mcp.Rows);
                    Assert.NotNull(mcp.Sources);
                    Assert.NotEmpty(mcp.Sources!);
                    var cliSources = cli.GetProperty("sources").EnumerateArray()
                        .Select(source => new QuerySourceFact(
                            source.GetProperty("id").GetString()!,
                            source.GetProperty("document").GetString()!,
                            source.GetProperty("start_line").GetInt32(),
                            source.GetProperty("end_line").GetInt32(),
                            source.GetProperty("text").GetString()!))
                        .ToArray();
                    Assert.Equal(cliSources, mcp.Sources);
                    break;
            }
        }

        Assert.Equal(0, server.Close(120_000));
    }

    private static QueryRowFact[] CliQueryRows(JsonElement root) =>
        root.GetProperty("rows").EnumerateArray()
            .Select(row => new QueryRowFact(
                row.GetProperty("direction").GetString()!,
                row.GetProperty("dispatch_route").GetString()!,
                row.GetProperty("relation").GetString()!,
                row.GetProperty("provenance").GetString()!,
                row.GetProperty("symbol").GetProperty("symbol_id").GetString()!,
                row.GetProperty("site_count").GetInt32()))
            .ToArray();

    private McpSessionContext CreateInProcessSession() =>
        McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"],
            timeProvider: new FrozenTimeProvider());

    private static Task<(bool IsError, string? ErrorText, string? Text, JsonElement Payload)> SendQueryInProcessAsync(
        McpSessionContext session, Dictionary<string, object?> arguments)
    {
        try
        {
            var result = new QueryTool(session).LurpQuery(
                symbol: arguments.GetValueOrDefault("symbol") as string,
                direction: arguments.GetValueOrDefault("direction") as string,
                relations: arguments.GetValueOrDefault("relations") as string[],
                group_by: arguments.GetValueOrDefault("group_by") as string[],
                evidence: arguments.GetValueOrDefault("evidence") as string,
                evidence_name_contains: arguments.GetValueOrDefault("evidence_name_contains") as string,
                limit: arguments.GetValueOrDefault("limit") as int?,
                cursor: arguments.GetValueOrDefault("cursor") as string,
                snapshot_id: arguments.GetValueOrDefault("snapshot_id") as string,
                max_bytes: arguments.GetValueOrDefault("max_bytes") as int?);
            var text = McpToolText.Of(result);
            using var document = JsonDocument.Parse(text);
            return Task.FromResult((false, (string?)null, (string?)text, document.RootElement.Clone()));
        }
        catch (McpProtocolException ex)
        {
            return Task.FromResult((true, (string?)ex.Message, (string?)null, default(JsonElement)));
        }
    }

    private static async Task<(JsonElement Payload, string Text)> CallQueryInProcessAsync(
        McpSessionContext session, Dictionary<string, object?> arguments)
    {
        var outcome = await SendQueryInProcessAsync(session, arguments);
        Assert.False(outcome.IsError, outcome.ErrorText);
        return (outcome.Payload, outcome.Text!);
    }

    private static async Task<string> CallQueryErrorInProcessAsync(
        McpSessionContext session, Dictionary<string, object?> arguments)
    {
        var outcome = await SendQueryInProcessAsync(session, arguments);
        Assert.True(outcome.IsError, $"Expected a tool error but got: {outcome.Text}");
        return outcome.ErrorText!;
    }

    [Fact]
    public async Task MaxBytesFill()
    {
        var (_, anchorId) = await IndexFixtureAsync();
        await using var session = CreateInProcessSession();

        Dictionary<string, object?> Arguments(int? maxBytes = null, string? cursor = null)
        {
            var fields = new Dictionary<string, object?>
            {
                ["symbol"] = anchorId,
                ["direction"] = "incoming",
                ["relations"] = new[] { "Calls" },
                ["evidence"] = "member_body",
                ["limit"] = 1
            };
            if (maxBytes != null)
                fields["max_bytes"] = maxBytes;
            if (cursor != null)
                fields["cursor"] = cursor;
            return fields;
        }

        var (fullPayload, fullText) = await CallQueryInProcessAsync(session, Arguments());
        Assert.Equal(1, fullPayload.GetProperty("rows").GetArrayLength());
        var fullRow = fullPayload.GetProperty("rows")[0];
        Assert.False(fullRow.TryGetProperty("shortened", out var fullShortened) && fullShortened.GetBoolean());
        Assert.Equal(JsonValueKind.String, fullPayload.GetProperty("page").GetProperty("next_cursor").ValueKind);
        var fullBytes = Encoding.UTF8.GetByteCount(fullText);
        Assert.True(fullBytes < 40_000, $"Fixture full first row is {fullBytes} bytes, too large for this test.");

        var minimalNode = MinimalPageNode(fullText);
        var minimal = Encoding.UTF8.GetByteCount(minimalNode.ToJsonString(LurpJsonOptions.Compact));
        Assert.True(minimal < fullBytes);

        var bareError = await CallQueryErrorInProcessAsync(session, Arguments(minimal));
        var needed = PayloadBytesOf(bareError);
        Assert.Equal(SizeError(needed, minimal), bareError);
        Assert.InRange(needed, minimal + 1, fullBytes - 1);
        Assert.Equal(SizeError(needed, 1), await CallQueryErrorInProcessAsync(session, Arguments(1)));
        Assert.Equal(SizeError(needed, needed - 1), await CallQueryErrorInProcessAsync(session, Arguments(needed - 1)));

        var atNeeded = await CallQueryInProcessAsync(session, Arguments(needed));
        Assert.Equal(needed, Encoding.UTF8.GetByteCount(atNeeded.Text));
        var neededRow = Assert.Single(atNeeded.Payload.GetProperty("rows").EnumerateArray());
        Assert.True(neededRow.GetProperty("shortened").GetBoolean());
        Assert.NotNull(EvidenceOf(neededRow, "signature"));
        Assert.NotNull(EvidenceOf(neededRow, "body"));
        Assert.NotEmpty(atNeeded.Payload.GetProperty("sources").EnumerateArray());
        Assert.Equal("size", atNeeded.Payload.GetProperty("page").GetProperty("page_end").GetString());
        AssertCoverage(atNeeded.Payload);

        var resumedAtNeeded = await CallQueryInProcessAsync(session,
            Arguments(cursor: atNeeded.Payload.GetProperty("page").GetProperty("next_cursor").GetString()));
        Assert.Equal(neededRow.GetProperty("symbol").GetProperty("symbol_id").GetString(),
            resumedAtNeeded.Payload.GetProperty("rows")[0].GetProperty("symbol").GetProperty("symbol_id").GetString());

        var belowFull = await CallQueryInProcessAsync(session, Arguments(fullBytes - 1));
        Assert.True(Encoding.UTF8.GetByteCount(belowFull.Text) <= fullBytes - 1);
        Assert.True(belowFull.Payload.GetProperty("rows")[0].GetProperty("shortened").GetBoolean());
        var shortenedCursor = belowFull.Payload.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.NotNull(shortenedCursor);
        AssertCoverage(belowFull.Payload);

        var resumedShortened = await SendQueryInProcessAsync(session, Arguments(fullBytes - 1, shortenedCursor));
        Assert.False(resumedShortened.IsError, resumedShortened.ErrorText);
        Assert.True(Encoding.UTF8.GetByteCount(resumedShortened.Text!) <= fullBytes - 1);
        var resumedCursor = resumedShortened.Payload.GetProperty("page").GetProperty("next_cursor").ValueKind == JsonValueKind.Null
            ? null
            : resumedShortened.Payload.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.NotEqual(shortenedCursor, resumedCursor);
        AssertCoverage(resumedShortened.Payload);

        var sixteenThousand = await CallQueryInProcessAsync(session, Arguments(16_000));
        Assert.True(Encoding.UTF8.GetByteCount(sixteenThousand.Text) <= 16_000);
        AssertCoverage(sixteenThousand.Payload);

        var aboveMax = await CallQueryErrorInProcessAsync(session, Arguments(400_001));
        Assert.Contains("max_bytes", aboveMax, StringComparison.Ordinal);
        Assert.Contains("400000", aboveMax, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaxBytesKeepsFirstRowEvidence()
    {
        var (_, anchorId) = await IndexFixtureAsync();
        await using var session = CreateInProcessSession();

        Dictionary<string, object?> Arguments(string evidence, int? maxBytes = null)
        {
            var fields = new Dictionary<string, object?>
            {
                ["symbol"] = anchorId,
                ["direction"] = "incoming",
                ["relations"] = new[] { "Calls" },
                ["evidence"] = evidence,
                ["limit"] = 1
            };
            if (maxBytes != null)
                fields["max_bytes"] = maxBytes;
            return fields;
        }

        foreach (var evidence in new[] { "signature", "site_line" })
        {
            var (_, fullText) = await CallQueryInProcessAsync(session, Arguments(evidence));
            var minimalNode = MinimalPageNode(fullText);
            var minimal = Encoding.UTF8.GetByteCount(minimalNode.ToJsonString(LurpJsonOptions.Compact));
            var fullBytes = Encoding.UTF8.GetByteCount(fullText);
            Assert.True(minimal < fullBytes);
            foreach (var budget in new[] { minimal, fullBytes - 1 })
                Assert.Equal(SizeError(fullBytes, budget),
                    await CallQueryErrorInProcessAsync(session, Arguments(evidence, budget)));

            var atFull = await CallQueryInProcessAsync(session, Arguments(evidence, fullBytes));
            Assert.Equal(fullBytes, Encoding.UTF8.GetByteCount(atFull.Text));
            Assert.NotEmpty(atFull.Payload.GetProperty("rows")[0].GetProperty("evidence").EnumerateArray());
        }
    }

    [Fact]
    public async Task MaxBytesNoEvidenceDoesNotFabricateShortened()
    {
        var (_, anchorId) = await IndexFixtureAsync();
        await using var session = CreateInProcessSession();

        Dictionary<string, object?> Arguments(int? maxBytes = null)
        {
            var fields = new Dictionary<string, object?>
            {
                ["symbol"] = anchorId,
                ["direction"] = "incoming",
                ["relations"] = new[] { "Calls" },
                ["evidence"] = "none",
                ["limit"] = 1
            };
            if (maxBytes != null)
                fields["max_bytes"] = maxBytes;
            return fields;
        }

        var (fullPayload, fullText) = await CallQueryInProcessAsync(session, Arguments());
        var fullBytes = Encoding.UTF8.GetByteCount(fullText);
        Assert.Equal(1, fullPayload.GetProperty("rows").GetArrayLength());
        var row = fullPayload.GetProperty("rows")[0];
        Assert.False(row.TryGetProperty("shortened", out var shortened) && shortened.GetBoolean());
        Assert.Equal(0, fullPayload.GetProperty("counts").GetProperty("relationships").GetProperty("shortened").GetInt32());

        var error = await CallQueryErrorInProcessAsync(session, Arguments(fullBytes - 1));
        Assert.Contains($"{fullBytes} UTF-8 bytes", error, StringComparison.Ordinal);
        Assert.Contains($"{fullBytes - 1}-byte ceiling", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaxBytesSingleLineResumeProgress()
    {
        var longText = new string('x', 4_000);
        var caller = "public class Caller\n{\n    public void RunBig() { var x = \"" + longText +
                     "\"; global::LongLine.Hub.Go(); }\n}\n";
        var snapshotId = await IndexFullAsync("LongLine", new Dictionary<string, string>
        {
            ["LongLine.cs"] = "namespace LongLine;\npublic static class Hub { public static void Go() { } }\n" + caller
        });
        var anchorId = ResolveSymbolId(snapshotId, "global::LongLine.Hub.Go");
        await using var session = CreateInProcessSession();

        Dictionary<string, object?> Arguments(int? maxBytes = null, string? cursor = null)
        {
            var fields = new Dictionary<string, object?>
            {
                ["symbol"] = anchorId,
                ["direction"] = "incoming",
                ["relations"] = new[] { "Calls" },
                ["evidence"] = "member_body",
                ["limit"] = 1
            };
            if (maxBytes != null)
                fields["max_bytes"] = maxBytes;
            if (cursor != null)
                fields["cursor"] = cursor;
            return fields;
        }

        var (_, fullText) = await CallQueryInProcessAsync(session, Arguments());
        var fullBytes = Encoding.UTF8.GetByteCount(fullText);
        var budget = fullBytes - 1;
        var first = await CallQueryInProcessAsync(session, Arguments(budget));
        Assert.True(first.Payload.GetProperty("rows")[0].GetProperty("shortened").GetBoolean());
        Assert.Equal("size", first.Payload.GetProperty("page").GetProperty("page_end").GetString());
        var cursor = first.Payload.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.NotNull(cursor);
        var bodyEntry = EvidenceOf(first.Payload.GetProperty("rows")[0], "body");
        Assert.NotNull(bodyEntry);
        var sourceIds = bodyEntry!.Value.GetProperty("source_ids").EnumerateArray().Select(static id => id.GetString()!).ToList();
        var sourceId = Assert.Single(sourceIds);
        var source = SourcesOf(first.Payload)[sourceId];
        Assert.Equal(string.Empty, source.GetProperty("text").GetString());
        var pending = Assert.Single(source.GetProperty("ranges").EnumerateArray());
        Assert.False(pending.GetProperty("delivered").GetBoolean());
        var page1Bytes = Encoding.UTF8.GetByteCount(first.Text);
        Assert.True(page1Bytes < longText.Length);

        var delivered = await CallQueryInProcessAsync(session, Arguments(cursor: cursor));
        var deliveredRow = delivered.Payload.GetProperty("rows")[0];
        Assert.False(deliveredRow.TryGetProperty("shortened", out var deliveredShortened) && deliveredShortened.GetBoolean());
        var deliveredBody = EvidenceOf(deliveredRow, "body");
        Assert.NotNull(deliveredBody);
        var deliveredSourceIds = deliveredBody!.Value.GetProperty("source_ids").EnumerateArray().Select(static id => id.GetString()!).ToList();
        var deliveredSource = SourcesOf(delivered.Payload)[Assert.Single(deliveredSourceIds)];
        Assert.Contains(longText, deliveredSource.GetProperty("text").GetString(), StringComparison.Ordinal);
        if (deliveredSource.TryGetProperty("ranges", out var deliveredRanges) && deliveredRanges.ValueKind != JsonValueKind.Null)
            Assert.All(deliveredRanges.EnumerateArray(), range => Assert.True(range.GetProperty("delivered").GetBoolean()));
        Assert.Equal(JsonValueKind.Null, delivered.Payload.GetProperty("page").GetProperty("next_cursor").ValueKind);
        Assert.Equal(JsonValueKind.Null, delivered.Payload.GetProperty("page").GetProperty("page_end").ValueKind);

        var dropped = await CallQueryInProcessAsync(session, Arguments(page1Bytes, cursor));
        Assert.True(Encoding.UTF8.GetByteCount(dropped.Text) <= page1Bytes);
        var droppedRow = dropped.Payload.GetProperty("rows")[0];
        Assert.True(droppedRow.GetProperty("shortened").GetBoolean());
        Assert.Empty(droppedRow.GetProperty("evidence").EnumerateArray());
        Assert.Empty(dropped.Payload.GetProperty("sources").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, dropped.Payload.GetProperty("page").GetProperty("next_cursor").ValueKind);
        Assert.Equal(JsonValueKind.Null, dropped.Payload.GetProperty("page").GetProperty("page_end").ValueKind);
    }

    [Fact]
    public async Task MaxBytesGroupedBoundary()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Core;\npublic class Hub { public static void Go() { } }\n"
        });
        CreateProject("ProjA", new Dictionary<string, string>
        {
            ["CallerA.cs"] = "namespace ProjA;\npublic class CallerA { public void RunA() => global::Core.Hub.Go(); }\n"
        }, projectReferences: ["Core"]);
        CreateProject("ProjB", new Dictionary<string, string>
        {
            ["CallerB.cs"] = "namespace ProjB;\npublic class CallerB { public void RunB() => global::Core.Hub.Go(); }\n"
        }, projectReferences: ["Core"]);
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::Core.Hub.Go");
        await using var session = CreateInProcessSession();

        Dictionary<string, object?> Arguments(int? maxBytes = null, string? cursor = null)
        {
            var fields = new Dictionary<string, object?>
            {
                ["symbol"] = anchorId,
                ["direction"] = "incoming",
                ["relations"] = new[] { "Calls" },
                ["group_by"] = new[] { "project" },
                ["evidence"] = "signature",
                ["evidence_name_contains"] = "Run",
                ["limit"] = 50
            };
            if (maxBytes != null)
                fields["max_bytes"] = maxBytes;
            if (cursor != null)
                fields["cursor"] = cursor;
            return fields;
        }

        var (fullPayload, fullText) = await CallQueryInProcessAsync(session, Arguments());
        Assert.Equal(2, fullPayload.GetProperty("groups").GetArrayLength());
        var fullBytes = Encoding.UTF8.GetByteCount(fullText);
        var budget = fullBytes - 1;

        var outcome = await SendQueryInProcessAsync(session, Arguments(budget));
        Assert.False(outcome.IsError, outcome.ErrorText);
        Assert.True(Encoding.UTF8.GetByteCount(outcome.Text!) <= budget);
        var groups = outcome.Payload.GetProperty("groups").EnumerateArray().ToList();
        var onlyGroup = Assert.Single(groups);
        Assert.Equal("ProjA", onlyGroup.GetProperty("project").GetString());
        Assert.Equal("size", outcome.Payload.GetProperty("page").GetProperty("page_end").GetString());
        var cursor = outcome.Payload.GetProperty("page").GetProperty("next_cursor").GetString();
        Assert.NotNull(cursor);

        var second = await CallQueryInProcessAsync(session, Arguments(cursor: cursor));
        var secondGroup = Assert.Single(second.Payload.GetProperty("groups").EnumerateArray());
        Assert.Equal("ProjB", secondGroup.GetProperty("project").GetString());
        Assert.Equal(JsonValueKind.Null, second.Payload.GetProperty("page").GetProperty("page_end").ValueKind);
        Assert.Equal(JsonValueKind.Null, second.Payload.GetProperty("page").GetProperty("next_cursor").ValueKind);
    }

    [Fact]
    public async Task StaleSession()
    {
        var (snapshotId, anchorId) = await IndexFixtureAsync();
        using var server = StartServer();
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("mcp-query-stale", timeout);

        var first = await CallQueryAsync(server.Client, new { symbol = anchorId }, timeout);
        Assert.Equal("fresh", first.Payload.GetProperty("freshness").GetProperty("state").GetString());

        WriteFile("QueryProj", "Caller.cs", CallerSource() + "\n// edited\n");
        Touch(Path.Combine(TestDir, "src", "QueryProj", "Caller.cs"));
        await Task.Delay(1100);

        var stale = await CallQueryAsync(server.Client, new { symbol = anchorId }, timeout);
        Assert.Equal(snapshotId, stale.Payload.GetProperty("snapshot_id").GetString());
        Assert.True(stale.Payload.GetProperty("pinned").GetBoolean());
        Assert.Equal("stale", stale.Payload.GetProperty("freshness").GetProperty("state").GetString());

        Assert.Equal(0, server.Close(120_000));
    }

    [Fact]
    public async Task AutoAdvanceAndExplicitSnapshotId()
    {
        var (snapshot1, anchorId) = await IndexFixtureAsync();
        using var server = StartServer();
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("mcp-query-pinned", timeout);

        WriteFile("QueryProj", "Anchor.cs", AnchorSource.Replace("public void Go() { }", "public void Go() { var x = 1; }"));
        var snapshot2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshot1, snapshot2);

        var advanced = await CallQueryAsync(server.Client, new { symbol = anchorId }, timeout);
        Assert.Equal(snapshot2, advanced.Payload.GetProperty("snapshot_id").GetString());
        Assert.True(advanced.Payload.GetProperty("pinned").GetBoolean());
        Assert.Equal(snapshot1, advanced.Payload.GetProperty("snapshot_updated").GetProperty("from").GetString());
        Assert.Equal(snapshot2, advanced.Payload.GetProperty("snapshot_updated").GetProperty("to").GetString());

        var latest = await CallQueryAsync(server.Client, new { symbol = anchorId, snapshot_id = "latest" }, timeout);
        Assert.Equal(snapshot2, latest.Payload.GetProperty("snapshot_id").GetString());
        Assert.False(latest.Payload.TryGetProperty("snapshot_updated", out _));

        var historical = await CallQueryAsync(server.Client, new { symbol = anchorId, snapshot_id = snapshot1 }, timeout);
        Assert.Equal(snapshot1, historical.Payload.GetProperty("snapshot_id").GetString());
        Assert.False(historical.Payload.GetProperty("pinned").GetBoolean());
        Assert.False(historical.Payload.TryGetProperty("snapshot_updated", out _));

        var stillLatest = await CallQueryAsync(server.Client, new { symbol = anchorId }, timeout);
        Assert.Equal(snapshot2, stillLatest.Payload.GetProperty("snapshot_id").GetString());

        var unknown = await CallQueryErrorAsync(server.Client, new { symbol = anchorId, snapshot_id = "missing" }, timeout);
        Assert.Equal("snapshot 'missing' not found.", unknown);

        Assert.Equal(0, server.Close(120_000));
    }

    [Fact]
    public async Task EmptyScopeIsRejected()
    {
        var (_, anchorId) = await IndexFixtureAsync();
        using var server = StartServer();
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("mcp-query-empty-scope", timeout);

        var error = await CallQueryErrorAsync(server.Client,
            new { symbol = anchorId, direction = "incoming", scope = "" }, timeout);
        Assert.Equal("scope must name a document path prefix.", error);

        Assert.Equal(0, server.Close(120_000));
    }
}
