using System.Text;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Shared;
using Lurp.Tests.Docs;
using ModelContextProtocol;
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

    private static async Task<(bool IsError, string? ErrorText, string? Text, QueryFacts? Facts)> SendQueryAsync(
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
            return (true, text, null, null);
        Assert.False(result.TryGetProperty("structuredContent", out _));
        return (false, null, text, ReadQuery(text));
    }

    private static async Task<(QueryFacts Facts, string Text)> CallQueryAsync(
        McpStdioClient client, object arguments, TimeSpan? timeout = null)
    {
        var outcome = await SendQueryAsync(client, arguments, timeout);
        Assert.False(outcome.IsError, outcome.ErrorText);
        return (outcome.Facts!, outcome.Text!);
    }

    private static async Task<string> CallQueryErrorAsync(McpStdioClient client, object arguments, TimeSpan? timeout = null)
    {
        var outcome = await SendQueryAsync(client, arguments, timeout);
        Assert.True(outcome.IsError, $"Expected a tool error but got: {outcome.Text}");
        return outcome.ErrorText!;
    }

    private static Dictionary<string, QuerySourceFact> SourcesOf(QueryFacts facts)
    {
        var result = new Dictionary<string, QuerySourceFact>(StringComparer.Ordinal);
        foreach (var source in facts.Sources ?? [])
            result[source.Id] = source;
        return result;
    }

    private static QueryEvidenceFact? EvidenceOf(QueryRowFact row, string view) =>
        row.Evidence.FirstOrDefault(e => e.View == view);

    private static string SizeError(int payloadBytes, int budget) =>
        $"max_bytes: the payload is {payloadBytes} UTF-8 bytes, over the {budget}-byte ceiling. Narrow the scope or raise max_bytes.";

    private static int PayloadBytesOf(string sizeError)
    {
        const string prefix = "max_bytes: the payload is ";
        Assert.StartsWith(prefix, sizeError, StringComparison.Ordinal);
        return int.Parse(sizeError[prefix.Length..].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void AssertCoverage(QueryFacts facts)
    {
        Assert.NotNull(facts.Anchor);
        Assert.NotNull(facts.Counts);
        Assert.NotNull(facts.Scan);
        Assert.NotNull(facts.Unresolved);
        Assert.NotNull(facts.Unmodeled);
        Assert.NotNull(facts.Page);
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
            Assert.False(result.TryGetProperty("structuredContent", out _));
            var mcp = ReadQuery(content.GetProperty("text").GetString()!);
            var cli = cliDocument.RootElement;

            Assert.True(mcp.IsActive, $"{testCase.Name}: pinned must be true");
            Assert.Equal("fresh", mcp.FreshnessState);
            Assert.Equal(cli.GetProperty("snapshot_id").GetString(), mcp.SnapshotId);
            Assert.Equal(CompactId(anchorId), mcp.AnchorSymbolId);
            Assert.Equal(CompactId(cli.GetProperty("anchor").GetProperty("symbol_id").GetString()!), mcp.AnchorSymbolId);
            Assert.Equal(StripGlobal(cli.GetProperty("anchor").GetProperty("fqn").GetString()), mcp.AnchorFqn);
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
                    Assert.Equal(CliQueryRows(cli), mcp.Rows!.Select(RowSummary).ToArray());
                    Assert.Null(mcp.Facets);
                    break;
                case "grouped":
                    Assert.NotNull(mcp.Groups);
                    Assert.NotEmpty(mcp.Groups!);
                    var cliGroups = cli.GetProperty("groups").EnumerateArray()
                        .Select(group => new QueryGroupFact(
                            group.GetProperty("direction").GetString()!,
                            NormalizeRoute(group.TryGetProperty("dispatch_route", out var dispatch) && dispatch.ValueKind == JsonValueKind.String ? dispatch.GetString()! : string.Empty),
                            group.TryGetProperty("project", out var projectName) && projectName.ValueKind == JsonValueKind.String ? projectName.GetString()! : string.Empty,
                            group.GetProperty("symbols").GetInt32(),
                            group.GetProperty("relationships").GetInt32(),
                            group.GetProperty("sites").GetInt32()))
                        .ToArray();
                    var mcpGroups = mcp.Groups!.Select(g => g with { DispatchRoute = NormalizeRoute(g.DispatchRoute) }).ToArray();
                    Assert.Equal(cliGroups, mcpGroups);
                    Assert.Null(mcp.Rows);
                    break;
                case "evidence":
                    Assert.NotNull(mcp.Rows);
                    Assert.Single(mcp.Rows!);
                    Assert.Equal(CliQueryRows(cli), mcp.Rows!.Select(RowSummary).ToArray());
                    Assert.NotNull(mcp.Sources);
                    Assert.NotEmpty(mcp.Sources!);
                    var cliSources = cli.GetProperty("sources").EnumerateArray()
                        .Select(source => (
                            source.GetProperty("id").GetString()!,
                            source.GetProperty("document").GetString()!,
                            source.GetProperty("start_line").GetInt32(),
                            source.GetProperty("end_line").GetInt32(),
                            source.GetProperty("text").GetString()!))
                        .ToArray();
                    var mcpSources = mcp.Sources!.Select(source => (
                        source.Id, source.Document, source.StartLine, source.EndLine, source.Text)).ToArray();
                    Assert.Equal(cliSources, mcpSources);
                    break;
            }
        }

        Assert.Equal(0, server.Close(120_000));
    }

    private static string NormalizeRoute(string route) => route == "direct" ? string.Empty : route;

    private static (string Direction, string DispatchRoute, string Relation, string Provenance, string SymbolId, int SiteCount)[] CliQueryRows(JsonElement root) =>
        root.GetProperty("rows").EnumerateArray()
            .Select(row => (
                Direction: row.GetProperty("direction").GetString()!,
                DispatchRoute: row.GetProperty("dispatch_route").GetString()!,
                Relation: row.GetProperty("relation").GetString()!,
                Provenance: row.GetProperty("provenance").GetString()!,
                SymbolId: CompactId(row.GetProperty("symbol").GetProperty("symbol_id").GetString()!),
                SiteCount: row.GetProperty("site_count").GetInt32()))
            .ToArray();

    private static (string Direction, string DispatchRoute, string Relation, string Provenance, string SymbolId, int SiteCount) RowSummary(QueryRowFact row) =>
        (row.Direction, row.DispatchRoute, row.Relation, row.Provenance, row.SymbolId, row.SiteCount);

    private McpSessionContext CreateInProcessSession() =>
        McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={TestDir}"],
            timeProvider: new FrozenTimeProvider());

    private static Task<(bool IsError, string? ErrorText, string? Text, QueryFacts? Facts)> SendQueryInProcessAsync(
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
            return Task.FromResult((false, (string?)null, (string?)text, (QueryFacts?)ReadQuery(text)));
        }
        catch (McpProtocolException ex)
        {
            return Task.FromResult((true, (string?)ex.Message, (string?)null, (QueryFacts?)null));
        }
    }

    private static async Task<(QueryFacts Facts, string Text)> CallQueryInProcessAsync(
        McpSessionContext session, Dictionary<string, object?> arguments)
    {
        var outcome = await SendQueryInProcessAsync(session, arguments);
        Assert.False(outcome.IsError, outcome.ErrorText);
        return (outcome.Facts!, outcome.Text!);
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

        var (fullFacts, fullText) = await CallQueryInProcessAsync(session, Arguments());
        Assert.Single(fullFacts.Rows!);
        var fullRow = fullFacts.Rows![0];
        Assert.False(fullRow.Shortened);
        Assert.NotNull(fullFacts.Page.NextCursor);
        var fullBytes = Encoding.UTF8.GetByteCount(fullText);
        Assert.True(fullBytes < 40_000);

        var bareError = await CallQueryErrorInProcessAsync(session, Arguments(1));
        var needed = PayloadBytesOf(bareError);
        Assert.Equal(SizeError(needed, 1), bareError);
        Assert.True(needed > 1 && needed <= fullBytes);

        var atNeeded = await CallQueryInProcessAsync(session, Arguments(needed));
        Assert.Equal(needed, Encoding.UTF8.GetByteCount(atNeeded.Text));
        AssertCoverage(atNeeded.Facts);
        var neededRow = Assert.Single(atNeeded.Facts.Rows!);
        Assert.NotNull(EvidenceOf(neededRow, "signature"));
        Assert.NotNull(EvidenceOf(neededRow, "body"));
        Assert.NotEmpty(atNeeded.Facts.Sources!);

        var shortened = await SendQueryInProcessAsync(session, Arguments(needed - 1));
        if (!shortened.IsError)
        {
            Assert.True(Encoding.UTF8.GetByteCount(shortened.Text!) <= needed - 1);
            var row = Assert.Single(shortened.Facts!.Rows!);
            Assert.True(row.Shortened);
            var cursor = shortened.Facts.Page.NextCursor;
            Assert.NotNull(cursor);
            var resumed = await CallQueryInProcessAsync(session, Arguments(cursor: cursor));
            Assert.Equal(row.SymbolId, resumed.Facts.Rows![0].SymbolId);
        }

        var belowFull = await CallQueryInProcessAsync(session, Arguments(fullBytes - 1));
        Assert.True(Encoding.UTF8.GetByteCount(belowFull.Text) <= fullBytes - 1);
        var shortenedCursor = belowFull.Facts.Page.NextCursor;
        Assert.NotNull(shortenedCursor);
        var resumedShortened = await SendQueryInProcessAsync(session, Arguments(fullBytes - 1, shortenedCursor));
        Assert.False(resumedShortened.IsError, resumedShortened.ErrorText);
        Assert.True(Encoding.UTF8.GetByteCount(resumedShortened.Text!) <= fullBytes - 1);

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
            var fullBytes = Encoding.UTF8.GetByteCount(fullText);
            Assert.Equal(SizeError(fullBytes, fullBytes - 1),
                await CallQueryErrorInProcessAsync(session, Arguments(evidence, fullBytes - 1)));

            var atFull = await CallQueryInProcessAsync(session, Arguments(evidence, fullBytes));
            Assert.Equal(fullBytes, Encoding.UTF8.GetByteCount(atFull.Text));
            Assert.NotEmpty(atFull.Facts.Rows![0].Evidence);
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

        var (fullFacts, fullText) = await CallQueryInProcessAsync(session, Arguments());
        var fullBytes = Encoding.UTF8.GetByteCount(fullText);
        var row = Assert.Single(fullFacts.Rows!);
        Assert.False(row.Shortened);
        Assert.Equal(0, fullFacts.Counts!.Relationships.Shortened);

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
        var (firstFacts, firstText) = await CallQueryInProcessAsync(session, Arguments(budget));
        Assert.True(firstFacts.Rows![0].Shortened);
        Assert.Equal("size", firstFacts.Page.PageEnd);
        var cursor = firstFacts.Page.NextCursor;
        Assert.NotNull(cursor);
        var bodyEntry = EvidenceOf(firstFacts.Rows[0], "body");
        Assert.NotNull(bodyEntry);
        var sourceId = Assert.Single(bodyEntry!.SourceIds!);
        var source = SourcesOf(firstFacts)[sourceId];
        Assert.Equal(string.Empty, source.Text);
        var pending = Assert.Single(source.Ranges);
        Assert.False(pending.Delivered);
        var page1Bytes = Encoding.UTF8.GetByteCount(firstText);
        Assert.True(page1Bytes < longText.Length);

        var (deliveredFacts, _) = await CallQueryInProcessAsync(session, Arguments(cursor: cursor));
        var deliveredRow = deliveredFacts.Rows![0];
        Assert.False(deliveredRow.Shortened);
        var deliveredBody = EvidenceOf(deliveredRow, "body");
        Assert.NotNull(deliveredBody);
        var deliveredSource = SourcesOf(deliveredFacts)[Assert.Single(deliveredBody!.SourceIds!)];
        Assert.Contains(longText, deliveredSource.Text, StringComparison.Ordinal);
        Assert.All(deliveredSource.Ranges, range => Assert.True(range.Delivered));
        Assert.Null(deliveredFacts.Page.NextCursor);
        Assert.Null(deliveredFacts.Page.PageEnd);

        var (droppedFacts, droppedText) = await CallQueryInProcessAsync(session, Arguments(page1Bytes, cursor));
        Assert.True(Encoding.UTF8.GetByteCount(droppedText) <= page1Bytes);
        var droppedRow = droppedFacts.Rows![0];
        Assert.True(droppedRow.Shortened);
        Assert.Empty(droppedRow.Evidence);
        Assert.Empty(droppedFacts.Sources ?? []);
        Assert.Null(droppedFacts.Page.NextCursor);
        Assert.Null(droppedFacts.Page.PageEnd);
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

        var (fullFacts, fullText) = await CallQueryInProcessAsync(session, Arguments());
        Assert.Equal(2, fullFacts.Groups!.Length);
        var fullBytes = Encoding.UTF8.GetByteCount(fullText);
        var budget = fullBytes - 1;

        var outcome = await SendQueryInProcessAsync(session, Arguments(budget));
        Assert.False(outcome.IsError, outcome.ErrorText);
        Assert.True(Encoding.UTF8.GetByteCount(outcome.Text!) <= budget);
        var onlyGroup = Assert.Single(outcome.Facts!.Groups!);
        Assert.Equal("ProjA", onlyGroup.Project);
        Assert.Equal("size", outcome.Facts.Page.PageEnd);
        var cursor = outcome.Facts.Page.NextCursor;
        Assert.NotNull(cursor);

        var (secondFacts, _) = await CallQueryInProcessAsync(session, Arguments(cursor: cursor));
        var secondGroup = Assert.Single(secondFacts.Groups!);
        Assert.Equal("ProjB", secondGroup.Project);
        Assert.Null(secondFacts.Page.PageEnd);
        Assert.Null(secondFacts.Page.NextCursor);
    }

    [Fact]
    public async Task StaleSession()
    {
        var (snapshotId, anchorId) = await IndexFixtureAsync();
        using var server = StartServer();
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("mcp-query-stale", timeout);

        var first = await CallQueryAsync(server.Client, new { symbol = anchorId }, timeout);
        Assert.Equal("fresh", first.Facts.FreshnessState);

        WriteFile("QueryProj", "Caller.cs", CallerSource() + "\n// edited\n");
        Touch(Path.Combine(TestDir, "src", "QueryProj", "Caller.cs"));
        await Task.Delay(1100);

        var stale = await CallQueryAsync(server.Client, new { symbol = anchorId }, timeout);
        Assert.Equal(snapshotId, stale.Facts.SnapshotId);
        Assert.True(stale.Facts.IsActive);
        Assert.Equal("stale", stale.Facts.FreshnessState);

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
        Assert.Equal(snapshot2, advanced.Facts.SnapshotId);
        Assert.True(advanced.Facts.IsActive);
        Assert.Equal(snapshot1[..12], advanced.Facts.Transition!.From12);
        Assert.Equal(snapshot2[..12], advanced.Facts.Transition.To12);

        var latest = await CallQueryAsync(server.Client, new { symbol = anchorId, snapshot_id = "latest" }, timeout);
        Assert.Equal(snapshot2, latest.Facts.SnapshotId);
        Assert.Null(latest.Facts.Transition);

        var historical = await CallQueryAsync(server.Client, new { symbol = anchorId, snapshot_id = snapshot1 }, timeout);
        Assert.Equal(snapshot1, historical.Facts.SnapshotId);
        Assert.False(historical.Facts.IsActive);
        Assert.Null(historical.Facts.Transition);

        var stillLatest = await CallQueryAsync(server.Client, new { symbol = anchorId }, timeout);
        Assert.Equal(snapshot2, stillLatest.Facts.SnapshotId);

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
