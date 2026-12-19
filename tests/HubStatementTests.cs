using System.Text.Json;
using System.Text.RegularExpressions;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class HubStatementTests : IntegrationTestBase
{
    private static Dictionary<string, string> Fixture(int count, bool separateFiles, bool reversed)
    {
        var callers = Enumerable.Range(0, count).ToList();
        if (reversed)
            callers.Reverse();
        if (!separateFiles)
        {
            var methods = string.Join('\n', callers.Select(i =>
                $"        public static void M{i:D4}() => Hub.Anchor.Go();"));
            return new Dictionary<string, string>
            {
                ["Calls.cs"] = $$"""
                    namespace Hub;
                    public static class Anchor { public static void Go() { } }
                    public static class Callers
                    {
                    {{methods}}
                    }
                    """
            };
        }

        var files = new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Hub; public static class Anchor { public static void Go() { } }"
        };
        foreach (var i in callers)
            files[$"C{i:D4}.cs"] = $"namespace Hub; public static class C{i:D4} {{ public static void M() => Anchor.Go(); }}";
        return files;
    }

    private static string ExpectedDocCommentIds(int count, bool separateFiles)
    {
        var ids = Enumerable.Range(0, count)
            .Select(i => separateFiles ? $"M:Hub.C{i:D4}.M" : $"M:Hub.Callers.M{i:D4}")
            .Order(StringComparer.Ordinal)
            .ToList();
        return string.Join("\u001f", ids);
    }

    private sealed record Counts(
        int OpenPragmas, int SchemaProbes, int ReadableChecks, int Resolutions, int MetadataReads,
        int AnchorInfo, int CandidateInfo, int GeneratedBatches, int Parts, int DocumentLoads,
        int IncomingWaves, int AccessorWaves, int FreshnessReads, int Unknown, int Total)
    {
        public int Ceiling => SchemaProbes + ReadableChecks + Resolutions + MetadataReads + AnchorInfo +
                              CandidateInfo + GeneratedBatches + Parts + DocumentLoads + IncomingWaves +
                              AccessorWaves + FreshnessReads;
    }

    private static Counts Classify(IReadOnlyList<string> statements, int callerCount)
    {
        var normalized = statements.Select(statement => Regex.Replace(statement, @"\s+", " ").Trim()).ToList();
        var open = 0;
        var schema = 0;
        var readable = 0;
        var resolution = 0;
        var metadata = 0;
        var anchorInfo = 0;
        var candidateInfo = 0;
        var generated = 0;
        var parts = 0;
        var documents = 0;
        var incoming = 0;
        var accessors = 0;
        var freshness = 0;
        var unknown = 0;
        var headerSeen = 0;
        var refsSeen = 0;
        var projectsSeen = 0;
        var infoSeen = 0;
        foreach (var sql in normalized)
        {
            if (sql.StartsWith("PRAGMA ", StringComparison.Ordinal))
            {
                open++;
                continue;
            }
            if (sql.Contains("FROM sqlite_master WHERE type='table' AND name='schema_metadata'", StringComparison.Ordinal) ||
                sql.Contains("SELECT version FROM schema_metadata", StringComparison.Ordinal))
            {
                schema++;
                continue;
            }
            if (sql.Contains("SELECT status FROM snapshots WHERE snapshot_id =", StringComparison.Ordinal))
            {
                readable++;
                continue;
            }
            if (sql.Contains("FROM symbols s JOIN snapshot_symbols ss", StringComparison.Ordinal) &&
                !sql.Contains("json_each(", StringComparison.Ordinal) &&
                (sql.Contains("AND ss.fqn =", StringComparison.Ordinal) ||
                 sql.Contains("AND s.doc_comment_id =", StringComparison.Ordinal) ||
                 sql.Contains("AND s.symbol_id =", StringComparison.Ordinal)))
            {
                resolution++;
                continue;
            }
            if (sql.Contains("FROM snapshots s JOIN workspaces w", StringComparison.Ordinal) && sql.Contains("WHERE s.snapshot_id =", StringComparison.Ordinal))
            {
                if (headerSeen++ == 0) metadata++;
                else freshness++;
                continue;
            }
            if (sql.Contains("FROM project_references pr JOIN projects p", StringComparison.Ordinal))
            {
                if (refsSeen++ == 0) metadata++;
                else freshness++;
                continue;
            }
            if (sql.Contains("FROM projects WHERE snapshot_id =", StringComparison.Ordinal))
            {
                if (projectsSeen++ == 0) metadata++;
                else freshness++;
                continue;
            }
            if (sql.Contains("FROM snapshot_documents sd JOIN document_versions dv", StringComparison.Ordinal))
            {
                freshness++;
                continue;
            }
            if (sql.Contains("SELECT json_extract(j.value, '$[0]'), e.target_symbol_id", StringComparison.Ordinal))
            {
                accessors++;
                continue;
            }
            if (sql.Contains("COUNT(sdecl.declaration_id) AS decl_count", StringComparison.Ordinal) &&
                sql.Contains("FROM json_each(", StringComparison.Ordinal))
            {
                if (infoSeen++ == 0) anchorInfo++;
                else candidateInfo++;
                continue;
            }
            if (sql.Contains("SELECT ss.symbol_id, COALESCE(d.is_generated, 0) = 0", StringComparison.Ordinal) &&
                sql.Contains("length(dv.content)", StringComparison.Ordinal))
            {
                generated++;
                continue;
            }
            if (sql.Contains("SELECT d.symbol_id, d.document_version_id, doc.relative_path", StringComparison.Ordinal))
            {
                parts++;
                continue;
            }
            if (sql.Contains("SELECT dv.document_version_id, dv.content, dv.line_starts", StringComparison.Ordinal))
            {
                documents++;
                continue;
            }
            if (sql.Contains("FROM edges WHERE snapshot_id =", StringComparison.Ordinal) &&
                sql.Contains("target_symbol_id", StringComparison.Ordinal))
            {
                incoming++;
                continue;
            }
            unknown++;
        }

        return new Counts(open, schema, readable, resolution, metadata, anchorInfo, candidateInfo, generated,
            parts, documents, incoming, accessors, freshness, unknown, normalized.Count);
    }

    private async Task AssertWarmRequestCeiling(int callerCount, bool separateFiles, bool reversed)
    {
        CreateProject("Hub", Fixture(callerCount, separateFiles, reversed));
        await RunFullIndexAsync(DbPath);
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new ContextTool(session);
        var prewarmed = session.OpenReadStore();
        var connection = WriteObserver.GetStoreConnection(prewarmed);
        using var trace = new StatementTrace(connection);
        trace.Start();
        prewarmed.Dispose();

        var expected = ExpectedDocCommentIds(callerCount, separateFiles);
        var firstDepthCosts = new Dictionary<(int Limit, int Page), Counts>();
        foreach (var maxHops in new[] { 1, 3 })
        {
            var costByPage = new Dictionary<(int Limit, int Page), Counts>();
            foreach (var limit in new[] { 1, 25 })
            {
                string? cursor = null;
                var pageIndex = 0;
                var ids = new List<string>();
                var totalStatements = 0;
                while (true)
                {
                    session.InvalidateFreshnessCache();
                    trace.Clear();
                    var json = McpToolText.Of(tool.LurpContext(
                        symbol: "global::Hub.Anchor.Go", tier: "direct_callers",
                        tier_limit: limit, max_hops: maxHops, cursor: cursor));
                    var statements = trace.Statements.ToList();
                    using var document = JsonDocument.Parse(json);
                    var page = document.RootElement.GetProperty("tier_page");
                    Assert.Equal(callerCount, page.GetProperty("page").GetProperty("total").GetInt32());
                    var pageIds = page.GetProperty("items").EnumerateArray()
                        .Select(item => SymbolId.DocCommentIdOf(item.GetProperty("symbol_id").GetString()!))
                        .ToList();
                    Assert.InRange(pageIds.Count, 1, limit);
                    ids.AddRange(pageIds);
                    var counts = Classify(statements, callerCount);
                    var incomingBound = IncomingWaveBound(callerCount);
                    Assert.True(counts.OpenPragmas == 0,
                        $"Warm request opened a connection: {string.Join(" | ", statements)}");
                    Assert.True(counts.SchemaProbes <= 2, $"Schema probes {counts.SchemaProbes}: {string.Join(" | ", statements)}");
                    Assert.True(counts.ReadableChecks <= 1, $"Readable checks {counts.ReadableChecks}: {string.Join(" | ", statements)}");
                    Assert.True(counts.Resolutions <= 1, $"Resolutions {counts.Resolutions}: {string.Join(" | ", statements)}");
                    Assert.True(counts.MetadataReads <= 3, $"Metadata reads {counts.MetadataReads}: {string.Join(" | ", statements)}");
                    Assert.True(counts.AnchorInfo == 1, $"Anchor info {counts.AnchorInfo}: {string.Join(" | ", statements)}");
                    Assert.True(counts.CandidateInfo == 1, $"Candidate info {counts.CandidateInfo}: {string.Join(" | ", statements)}");
                    Assert.True(counts.GeneratedBatches == 1, $"Generated batches {counts.GeneratedBatches}: {string.Join(" | ", statements)}");
                    Assert.True(counts.Parts == 1, $"Parts batches {counts.Parts}: {string.Join(" | ", statements)}");
                    Assert.True(counts.DocumentLoads == 1, $"Document loads {counts.DocumentLoads}: {string.Join(" | ", statements)}");
                    Assert.True(counts.IncomingWaves >= 1 && counts.IncomingWaves <= incomingBound,
                        $"Incoming waves {counts.IncomingWaves} (bound {incomingBound}): {string.Join(" | ", statements)}");
                    Assert.True(counts.AccessorWaves == 0, $"Accessor waves {counts.AccessorWaves}: {string.Join(" | ", statements)}");
                    Assert.True(counts.FreshnessReads <= 4, $"Freshness reads {counts.FreshnessReads}: {string.Join(" | ", statements)}");
                    Assert.True(counts.Unknown == 0, $"Unknown statements: {string.Join(" | ", statements)}");
                    var ceiling = 2 + 1 + 1 + 3 + 1 + 1 + 1 + 1 + 1 + incomingBound + 4;
                    Assert.True(counts.Total <= ceiling,
                        $"Total {counts.Total} exceeds ceiling {ceiling}: {string.Join(" | ", statements)}");
                    costByPage[(limit, pageIndex)] = counts;
                    totalStatements += counts.Total;
                    pageIndex++;
                    cursor = page.GetProperty("page").GetProperty("next_cursor").GetString();
                    if (cursor == null)
                        break;
                }
                Assert.Equal(callerCount, ids.Count);
                Assert.Equal(expected, string.Join("\u001f", ids));
                Assert.Equal(limit == 25 ? (callerCount + 24) / 25 : callerCount, pageIndex);
                var pageCeiling = 2 + 1 + 1 + 3 + 1 + 1 + 1 + 1 + 1 +
                    IncomingWaveBound(callerCount) + 4;
                Assert.True(totalStatements <= pageIndex * pageCeiling);
            }
            if (maxHops == 1)
                firstDepthCosts = costByPage;
            else
            {
                Assert.Equal(firstDepthCosts.Count, costByPage.Count);
                foreach (var (key, value) in firstDepthCosts)
                {
                    var other = costByPage[key];
                    Assert.Equal(
                        (value.SchemaProbes, value.ReadableChecks, value.Resolutions, value.MetadataReads,
                            value.AnchorInfo, value.CandidateInfo, value.GeneratedBatches, value.Parts,
                            value.DocumentLoads, value.IncomingWaves, value.AccessorWaves, value.FreshnessReads,
                            value.Unknown, value.Total),
                        (other.SchemaProbes, other.ReadableChecks, other.Resolutions, other.MetadataReads,
                            other.AnchorInfo, other.CandidateInfo, other.GeneratedBatches, other.Parts,
                            other.DocumentLoads, other.IncomingWaves, other.AccessorWaves, other.FreshnessReads,
                            other.Unknown, other.Total));
                }
            }
        }
    }

    private static int IncomingWaveBound(int callerCount) =>
        callerCount <= 256 ? 1 : (callerCount + 255) / 256 + 1;

    [Theory]
    [InlineData(3, false, false)]
    [InlineData(3, true, false)]
    [InlineData(703, false, false)]
    [InlineData(703, true, false)]
    public async Task WarmRequest_OneFileAndSeparateFiles_StayWithinOperationCeiling(int count, bool separateFiles, bool reversed)
    {
        await AssertWarmRequestCeiling(count, separateFiles, reversed);
    }

    [Theory]
    [InlineData(3, false, true)]
    [InlineData(3, true, true)]
    public async Task ReversedInsertion_KeepsOrdinalOrderAndSameCost(int count, bool separateFiles, bool reversed)
    {
        await AssertWarmRequestCeiling(count, separateFiles, reversed);
    }

    [Fact]
    public async Task VisibilityAndAccessorFixture_CountsGeneratedAndAccessorSupportWavesSeparately()
    {
        CreateProject("HubProp", new Dictionary<string, string>
        {
            ["Prop.cs"] = """
                namespace HubProp;
                public class Holder
                {
                    public int Value { get; set; }
                    public int Read(Holder other) => other.Value;
                    public void Write(Holder other) { other.Value = 1; }
                }
                """,
            ["Gen.g.cs"] = """
                // <auto-generated/>
                namespace HubProp;
                public static class GeneratedReader
                {
                    public static int Read(Holder holder) => holder.Value;
                }
                """
        });
        await RunFullIndexAsync(DbPath);
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new ContextTool(session);
        var prewarmed = session.OpenReadStore();
        var connection = WriteObserver.GetStoreConnection(prewarmed);
        using var trace = new StatementTrace(connection);
        trace.Start();
        prewarmed.Dispose();

        foreach (var includeGenerated in new[] { false, true })
        {
            session.InvalidateFreshnessCache();
            trace.Clear();
            var json = McpToolText.Of(tool.LurpContext(
                symbol: "P:HubProp.Holder.Value", tier: "direct_callers",
                tier_limit: 25, max_hops: 1, include_generated: includeGenerated));
            var statements = trace.Statements.ToList();
            using var document = JsonDocument.Parse(json);
            var page = document.RootElement.GetProperty("tier_page");
            var ids = page.GetProperty("items").EnumerateArray()
                .Select(item => SymbolId.DocCommentIdOf(item.GetProperty("symbol_id").GetString()!))
                .ToList();
            var counts = Classify(statements, 3);
            Assert.True(counts.AccessorWaves == 1,
                $"Accessor support wave expected once: {string.Join(" | ", statements)}");
            Assert.True(counts.GeneratedBatches == (includeGenerated ? 0 : 2),
                $"Accessor visibility and support visibility batches: {string.Join(" | ", statements)}");
            Assert.True(counts.AnchorInfo == 1, $"Anchor info expected once: {string.Join(" | ", statements)}");
            Assert.True(counts.CandidateInfo == 2,
                $"Accessor and neighbor metadata waves expected separately: {string.Join(" | ", statements)}");
            Assert.True(counts.Parts == 1, $"Parts expected once: {string.Join(" | ", statements)}");
            Assert.True(counts.DocumentLoads == 1, $"Document load expected once: {string.Join(" | ", statements)}");
            Assert.True(counts.Unknown == 0, $"Unknown statements: {string.Join(" | ", statements)}");
            if (includeGenerated)
                Assert.Contains(ids, id => id.StartsWith("M:HubProp.GeneratedReader.Read", StringComparison.Ordinal));
            else
                Assert.DoesNotContain(ids, id => id.StartsWith("M:HubProp.GeneratedReader.Read", StringComparison.Ordinal));
            Assert.Contains(ids, id => id.StartsWith("M:HubProp.Holder.Read", StringComparison.Ordinal));
            Assert.True(counts.Total <= 2 + 1 + 1 + 3 + 1 + 2 + (includeGenerated ? 0 : 2) + 1 + 1 + 1 + 1 + 4,
                $"Total {counts.Total} exceeds support ceiling: {string.Join(" | ", statements)}");
        }
    }
}
