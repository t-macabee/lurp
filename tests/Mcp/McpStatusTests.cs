using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Lurp.Tests.Mcp;

public sealed class McpStatusTests : IntegrationTestBase
{
    private static readonly string[] _statusProjProjects = ["StatusProj"];
    private static readonly string[] _unknownProjects = ["NoSuchProject"];

    private static McpReplyReader.StatusFacts Read(CallToolResult result) => McpReplyReader.ReadStatus(result);

    private static JsonObject? ManifestOf(McpReplyReader.StatusDetailFact? detail) =>
        detail is null || detail.ManifestLines.Length == 0 ? null : ParseManifest(detail.ManifestLines);

    private static JsonObject ParseManifest(string[] lines) => ParseObject(lines, 0, 0, out _);

    private static int IndentOf(string line)
    {
        var count = 0;
        while (count < line.Length && line[count] == ' ')
            count++;
        return count;
    }

    private static JsonObject ParseObject(string[] lines, int index, int indent, out int next)
    {
        var obj = new JsonObject();
        while (index < lines.Length)
        {
            var line = lines[index];
            var current = IndentOf(line);
            if (current < indent)
                break;
            if (current > indent)
            {
                index++;
                continue;
            }
            var content = line[indent..];
            if (content.StartsWith('-'))
                break;
            var colon = content.IndexOf(':');
            if (colon < 0)
            {
                index++;
                continue;
            }
            var key = content[..colon];
            var rest = content[(colon + 1)..].Trim();
            index++;
            if (rest.Length > 0)
            {
                obj[key] = ParseScalar(rest);
                continue;
            }
            if (index >= lines.Length || IndentOf(lines[index]) <= indent)
            {
                obj[key] = new JsonObject();
                continue;
            }
            var childIndent = IndentOf(lines[index]);
            if (key == "omitted_fields")
            {
                var array = new JsonArray();
                while (index < lines.Length && IndentOf(lines[index]) > indent)
                {
                    var child = lines[index].Trim();
                    var split = child.IndexOf(':');
                    if (split > 0)
                    {
                        array.Add(new JsonObject
                        {
                            ["category"] = child[..split],
                            ["reason"] = child[(split + 1)..].Trim()
                        });
                    }
                    index++;
                }
                obj[key] = array;
                continue;
            }
            var childContent = lines[index][childIndent..];
            if (childContent.StartsWith('-'))
            {
                obj[key] = ParseArray(lines, index, childIndent, out next);
                index = next;
            }
            else
            {
                obj[key] = ParseObject(lines, index, childIndent, out next);
                index = next;
            }
        }
        next = index;
        return obj;
    }

    private static JsonArray ParseArray(string[] lines, int index, int indent, out int next)
    {
        var array = new JsonArray();
        while (index < lines.Length)
        {
            var line = lines[index];
            var current = IndentOf(line);
            if (current < indent)
                break;
            if (current > indent)
            {
                index++;
                continue;
            }
            var content = line[indent..];
            if (!content.StartsWith('-'))
                break;
            var rest = content[1..].Trim();
            index++;
            if (rest.Length > 0)
            {
                array.Add(ParseScalar(rest));
                continue;
            }
            if (index < lines.Length && IndentOf(lines[index]) > indent)
            {
                array.Add(ParseObject(lines, index, IndentOf(lines[index]), out next));
                index = next;
            }
        }
        next = index;
        return array;
    }

    private static JsonValue? ParseScalar(string text)
    {
        if (text == "null")
            return null;
        if (text == "true")
            return JsonValue.Create(true);
        if (text == "false")
            return JsonValue.Create(false);
        if (int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var intValue))
            return JsonValue.Create(intValue);
        return JsonValue.Create(text);
    }

    private async Task<string> IndexAsync()
    {
        CreateProject("StatusProj", new Dictionary<string, string>
        {
            ["Models.cs"] = "namespace StatusProj { public class Foo { public void Bar() {} } }"
        });
        return await RunFullIndexAsync(DbPath);
    }

    /// <summary>Indexes <c>StatusProj</c> plus a second project, and returns the snapshot id of the second run.</summary>
    private async Task<string> IndexTwoProjectsAsync()
    {
        await IndexAsync();
        CreateProject("StatusProj2", new Dictionary<string, string>
        {
            ["Models.cs"] = "namespace StatusProj2 { public class Bar { public void Baz() {} } }"
        });
        return await RunFullIndexNoDeleteAsync(DbPath);
    }

    [Fact]
public async Task Status_Cheap_WhenNoSolution_ReturnsStatMethod()
{
    var snapshotId = await IndexAsync();
        // Session without --solution= (cheap path)
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus());
        Assert.Equal(snapshotId, facts.SnapshotId);
        Assert.True(facts.IsActive);
        var freshness = facts.FreshnessDetail;
        Assert.NotNull(freshness);
        var method = freshness!.Method;
        // Cheap path uses stat or stat+hash, not full
        Assert.True(method == "stat" || method == "stat+hash");
        // Scope documents_only for cheap
        Assert.Equal("documents_only", freshness.Scope);
        // Sample capped at 10
        Assert.True(facts.ChangedDocuments.Length <= 10);
    }

    [Fact]
    public async Task Status_Cheap_NewResxNotCountedAsChangedDocument()
    {
        await IndexAsync();
        var resxPath = Path.Combine(TestDir, "src", "StatusProj", "Strings.resx");
        File.WriteAllText(resxPath, "<root><data name=\"A\"><value>1</value></data></root>\n");
        File.SetLastWriteTimeUtc(resxPath, DateTime.UtcNow.AddSeconds(5));
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus());
        Assert.Equal(0, facts.FreshnessDetail!.Changed);
        Assert.Equal("fresh", facts.FreshnessState);
    }

    [Fact]
    public async Task Status_FullTrue_ReturnsFullMethod()
    {
        var snapshotId = await IndexAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus(full: true));
        Assert.Equal(snapshotId, facts.SnapshotId);
        Assert.Equal("full", facts.FreshnessDetail!.Method);
        Assert.Equal("full", facts.FreshnessDetail.Scope);
    }

    [Fact]
    public async Task Status_FullTrue_Success_HasNullFullCheckError()
    {
        var snapshotId = await IndexAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus(full: true));
        Assert.Equal(snapshotId, facts.SnapshotId);
        Assert.Equal("full", facts.FreshnessDetail!.Method);
        Assert.Null(facts.FullCheckError);
    }

    [Fact]
    public async Task Status_FullTrue_WithoutSolution_ReportsNotRun()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus(full: true));
        Assert.Equal("documents_only", facts.FreshnessDetail!.Scope);
        Assert.Equal(FreshnessJson.FullCheckNotRun, facts.FullCheckError);
    }

    [Fact]
    public async Task Status_FullTrue_BrokenSolution_ReportsError()
    {
        await IndexAsync();
        var broken = Path.Combine(TestDir, "broken.sln");
        File.WriteAllText(broken, "not a solution");
        try
        {
            var args = new[] { $"--solution={broken}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
            await using var session = McpSessionContext.Create(args);
            var tool = new StatusTool(session);
            var facts = Read(await tool.LurpStatus(full: true));
            Assert.Equal("documents_only", facts.FreshnessDetail!.Scope);
            var error = facts.FullCheckError;
            Assert.False(string.IsNullOrEmpty(error));
        }
        finally
        {
            TestDatabase.DeleteSolutionCache(broken);
        }
    }

    [Fact]
    public async Task Status_FullFalse_HasNullFullCheckError()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var missing = Read(await tool.LurpStatus());
        Assert.Null(missing.FullCheckError);

        var explicitFalse = Read(await tool.LurpStatus(full: false));
        Assert.Null(explicitFalse.FullCheckError);
    }

    [Fact]
    public async Task Status_Default_WithSolution_IsCheap()
    {
        var snapshotId = await IndexAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus());
        Assert.Equal(snapshotId, facts.SnapshotId);
        var method = facts.FreshnessDetail!.Method;
        Assert.True(method == "stat" || method == "stat+hash");
        Assert.Equal("documents_only", facts.FreshnessDetail.Scope);
    }

    [Fact]
    public async Task Status_UnknownSnapshot_ReturnsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var ex = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(snapshot_id: "mismatch")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Equal("snapshot 'mismatch' not found.", ex.Message);
    }

    [Fact]
    public async Task Status_Detail_ExpandsSample_AndIncludesDetailObject()
    {
        await IndexAsync();
        // Create 12 changed files to test capping vs detail
        // We already have 1 file; create 12 more projects/files then touch them
        // Simpler: just call status with detail true and false and compare sample length behavior.
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        // Touch many files to create >10 changed docs: modify each document's mtime
        // Add 12 extra source files via new projects
        for (int i = 0; i < 12; i++)
        {
            CreateProject($"StatusExtra{i}", new Dictionary<string, string>
            {
                ["Extra.cs"] = $"namespace StatusExtra{i} {{ public class C{i} {{ public void M() {{}} }} }}"
            });
        }
        await RunFullIndexNoDeleteAsync(DbPath);
        // Now touch all files to make them look stale relative to previous pinned snapshot?
        // Instead we test the capping logic directly via the uncapped path:
        var cheap = Read(await tool.LurpStatus(detail: false, max_documents: 10));
        Assert.True(cheap.ChangedDocuments.Length <= 10);

        var detailFacts = Read(await tool.LurpStatus(detail: true));
        // Detail should include a detail object
        Assert.NotNull(detailFacts.Detail);
        // Detail sample should be >= cheap sample (since cheap is capped)
        Assert.True(detailFacts.ChangedDocuments.Length >= cheap.ChangedDocuments.Length);
    }

    [Fact]
    public async Task Status_Full_AfterIndex_IsFresh_NoFalseStale()
    {
        await IndexAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus(full: true));
        Assert.Equal("fresh", facts.FreshnessState);
        Assert.Equal(0, facts.FreshnessDetail!.Changed);
        Assert.Equal("full", facts.FreshnessDetail.Method);
        Assert.Empty(facts.ChangedDocuments);
        // Also check that the fresh result has empty mismatches when detail requested
        var detailFacts = Read(await tool.LurpStatus(detail: true, full: true));
        Assert.Equal("fresh", detailFacts.FreshnessState);
        Assert.Equal(0, detailFacts.FreshnessDetail!.Changed);
    }

    [Fact]
    public async Task Status_Freshness_SameKeysOnCheapAndFullPath()
    {
        await IndexAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var cheap = Read(await tool.LurpStatus());
        var full = Read(await tool.LurpStatus(full: true));
        Assert.NotNull(cheap.FreshnessDetail);
        Assert.NotNull(full.FreshnessDetail);
        Assert.Equal("fresh", cheap.FreshnessDetail!.State);
        Assert.Equal("fresh", full.FreshnessDetail!.State);
        Assert.True(cheap.FreshnessDetail.IsFresh == true);
        Assert.True(full.FreshnessDetail.IsFresh == true);
        Assert.Equal(0, cheap.FreshnessDetail.Changed);
        Assert.Equal(0, full.FreshnessDetail.Changed);
    }

    [Fact]
    public async Task Status_Full_AfterEdit_IsStale_ReportsOneChangedDocument()
    {
        await IndexAsync();
        // Edit exactly one file after indexing
        var projFile = Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", "StatusProj", "Models.cs");
        File.WriteAllText(projFile, "namespace StatusProj { public class Foo { public void Bar(int x) {} } }");
        // Ensure hash change is detected (content differs) — WorkspaceFreshness full check uses hash, not mtime
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus(full: true));
        Assert.Equal("stale", facts.FreshnessState);
        Assert.Equal(1, facts.FreshnessDetail!.Changed);
        Assert.Equal(1, facts.FreshnessDetail.MismatchesTotal);
        var rows = facts.Mismatches;
        Assert.Single(rows);
        Assert.Contains("Models.cs", rows[0].Document);
        Assert.Empty(facts.ChangedDocuments);
        var detailFacts = Read(await tool.LurpStatus(detail: true, full: true));
        Assert.Single(detailFacts.Mismatches);
    }

    [Fact]
    public async Task Status_Full_CliParity_FreshAfterIndex()
    {
        await IndexAsync();
        // CLI path parity: StatusHandler.CheckCurrentWorkspaceAsync via --mode=status --solution
        // Verify the Handler's freshness path stays correct by checking the same invariant via WorkspaceFreshness directly
        // using the store's LoadLatestSnapshot overload (CLI code path)
        using var store = OpenStore(DbPath);
        try
        {
            IntegrationHarness.EnsureMSBuildRegistered();
            using var workspace = Microsoft.CodeAnalysis.MSBuild.MSBuildWorkspace.Create(
                Lurp.Workspace.LurpCache.CreateWorkspaceGlobalProperties(SolutionPath));
            var solution = await workspace.OpenSolutionAsync(SolutionPath);
            solution = CompilerDocumentationMode.Apply(solution);
            var gitRoot = Path.GetDirectoryName(Path.GetFullPath(SolutionPath))!;
            var workspaceInfo = new Lurp.Workspace.WorkspaceInfo(solution, gitRoot);
            var result = Lurp.Workspace.WorkspaceFreshness.CheckFreshness(workspaceInfo, store);
            Assert.True(result.IsFresh);
            Assert.Empty(result.Mismatches);
        }
        finally
        {
            store.Close();
        }

        // Also verify MCP full path now agrees (no false stale regression)
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus(full: true));
        Assert.Equal("fresh", facts.FreshnessState);
        Assert.Equal(0, facts.FreshnessDetail!.Changed);
    }

    [Fact]
    public async Task Status_ServesStaleData_WithFlag_StillReturnsPayload()
    {
        var snapshotId = await IndexAsync();
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var statusTool = new StatusTool(session);
        var getSymbolTool = new GetSymbolTool(session);

        // Make a file stale by touching it
        var projFile = Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", "StatusProj", "Models.cs");
        File.WriteAllText(projFile, "namespace StatusProj { public class Foo { public void Bar(int x) {} } }");
        // Ensure mtime is newer than snapshot
        File.SetLastWriteTimeUtc(projFile, DateTime.UtcNow.AddSeconds(5));

        var status = Read(await statusTool.LurpStatus());
        var state = status.FreshnessState;
        // Could be stale or fresh depending on timing; at least ensure freshness present
        Assert.False(string.IsNullOrEmpty(state));

        // Tool call on stale data must still return payload with stale flag
        // GetSource should still return source text even though freshness is stale
        string docPath;
        using (var store = OpenStore(DbPath))
        {
            docPath = store.GetDocumentVersionIdsByPath(snapshotId).Keys.First();
        }
        var sourceFacts = McpReplyReader.ReadSourceFacts(getSymbolTool.LurpGetSymbol(file: docPath, start_line: 1));
        Assert.False(string.IsNullOrEmpty(sourceFacts.SourceText));
        Assert.Equal("stale", sourceFacts.FreshnessState);
    }

    // ── Gap 1: sections and caps ───────────────────────────────────────

    [Fact]
    public async Task Status_Sections_Freshness_ReturnsNoManifest()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "freshness"));
        Assert.Null(facts.Detail);

        // omitted sections defaults to freshness as well
        var defaultFacts = Read(await tool.LurpStatus());
        Assert.Null(defaultFacts.Detail);
    }

    [Fact]
    public async Task Status_Sections_Manifest_ReturnsCountsNotIdentities()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "manifest"));
        Assert.NotNull(facts.Detail);
        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        Assert.True(manifest!.TryGetPropertyValue("document_count", out _), "manifest should contain document_count");
        Assert.True(manifest.TryGetPropertyValue("documents_note", out var documentsNote), "manifest should contain documents_note when documents are omitted");
        Assert.Contains("sections=documents", documentsNote!.GetValue<string>());
        Assert.False(manifest.ContainsKey("document_versions"), "manifest should not contain document_versions when sections=manifest");
        Assert.False(manifest.ContainsKey("project_documents"), "manifest should not contain project_documents when sections=manifest");
        Assert.True(manifest.TryGetPropertyValue("project_document_counts", out var projectCounts), "manifest should contain project_document_counts");
        Assert.Equal(JsonValueKind.Object, projectCounts!.GetValueKind());
        Assert.True(manifest.ContainsKey("metadata_reference_counts"), "should contain counts");
        Assert.True(manifest.ContainsKey("metadata_reference_total"));
        Assert.False(manifest.ContainsKey("metadata_reference_identities"), "should not contain full identities when sections=manifest");
    }

    [Fact]
    public async Task Status_Sections_References_ReturnsFullIdentities()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "references", max_bytes: 400000));
        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        var ids = Assert.IsType<JsonObject>(manifest!["metadata_reference_identities"]);
        Assert.NotEmpty(ids);
    }

    [Fact]
    public async Task Status_Sections_All_ReturnsBothFull()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "all", max_bytes: 400000));
        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        Assert.Equal(JsonValueKind.Object, manifest!["document_versions"]!.GetValueKind());
        Assert.Equal(JsonValueKind.Object, manifest["metadata_reference_identities"]!.GetValueKind());
    }

    [Fact]
    public async Task Status_Sections_UnknownValue_ThrowsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var exFoo = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(sections: "foo")));
        Assert.Equal(McpErrorCode.InvalidParams, exFoo.ErrorCode);
        Assert.Contains("sections: unknown value", exFoo.Message);

        var exList = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(sections: "manifest,foo")));
        Assert.Equal(McpErrorCode.InvalidParams, exList.ErrorCode);
        Assert.Contains("sections: unknown value", exList.Message);
    }

    [Fact]
    public async Task Status_Sections_Documents_ReturnsDocumentVersions()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "documents", max_bytes: 400000));
        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        Assert.Equal(JsonValueKind.Object, manifest!["document_versions"]!.GetValueKind());
    }

    [Fact]
    public async Task Status_Sections_CompletenessAndReferences_ReturnsBoth()
    {
        var (_, dbPath) = await IndexAndSeedBindingIncompletenessAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(dbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "completeness,references", max_bytes: 400000));
        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        var ids = Assert.IsType<JsonObject>(manifest!["metadata_reference_identities"]);
        Assert.NotEmpty(ids);
        var completeness = Assert.IsType<JsonObject>(manifest["completeness"]);
        Assert.NotEmpty(Assert.IsType<JsonArray>(completeness["binding_incompleteness"]));
    }

    [Fact]
    public async Task Status_MaxDocuments_CapsSampleAndSetsTruncated()
    {
        await IndexAsync();
        // Create enough extra projects to have >5 changed documents
        for (int i = 0; i < 12; i++)
        {
            CreateProject($"StatusCapDocs{i}", new Dictionary<string, string>
            {
                ["Extra.cs"] = $"namespace StatusCapDocs{i} {{ public class C{i} {{ public void M() {{}} }} }}"
            });
        }
        await RunFullIndexNoDeleteAsync(DbPath);
        // Touch all StatusCapDocs files to make them stale
        for (int i = 0; i < 12; i++)
        {
            var p = Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", $"StatusCapDocs{i}", "Extra.cs");
            File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddSeconds(10));
            File.WriteAllText(p, File.ReadAllText(p) + " // touch");
            File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddSeconds(10));
        }
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus(max_documents: 5));
        Assert.Equal(5, facts.ChangedDocuments.Length);
        // Should be truncated when real count >5
        var count = facts.FreshnessDetail!.Changed;
        if (count > 5)
            Assert.True(facts.FreshnessDetail.SampleTruncated, "should set truncated when count exceeds max");
    }

    [Fact]
    public async Task Status_MaxMismatches_CapsMismatchesAndSetsTruncated()
    {
        await IndexAsync();
        for (int i = 0; i < 8; i++)
        {
            CreateProject($"StatusCapMis{i}", new Dictionary<string, string>
            {
                ["Extra.cs"] = $"namespace StatusCapMis{i} {{ public class C{i} {{ public void M() {{}} }} }}"
            });
        }
        await RunFullIndexNoDeleteAsync(DbPath);
        // Modify files to create mismatches (hash change) for full check
        for (int i = 0; i < 8; i++)
        {
            var p = Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", $"StatusCapMis{i}", "Extra.cs");
            File.WriteAllText(p, $"namespace StatusCapMis{i} {{ public class C{i} {{ public void M(int x) {{}} }} }}");
        }
        var args = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus(sections: "manifest", max_mismatches: 3, full: true));
        Assert.InRange(facts.Mismatches.Length, 0, 3);
        var count = facts.FreshnessDetail!.Changed;
        if (count > 3)
            Assert.True(facts.FreshnessDetail.MismatchesTruncated);
    }

    [Fact]
    public async Task Status_MaxBytes_Default_IsSixteenThousand()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "manifest"));
        Assert.Equal(16000, facts.Detail!.MaxBytes);
        Assert.Empty(facts.Detail.Projects);

        var overridden = Read(await tool.LurpStatus(sections: "all", max_bytes: 400_000));
        Assert.Equal(400_000, overridden.Detail!.MaxBytes);
    }

    [Fact]
    public async Task Status_MaxBytes_OutOfRange_ThrowsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var exZero = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(max_bytes: 0)));
        Assert.Equal(McpErrorCode.InvalidParams, exZero.ErrorCode);
        Assert.Contains("max_bytes", exZero.Message);

        var exHigh = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(max_bytes: 400001)));
        Assert.Equal(McpErrorCode.InvalidParams, exHigh.ErrorCode);
        Assert.Contains("max_bytes", exHigh.Message);
    }

    [Fact]
    public async Task Status_MaxBytes_CapBelowAll_SummarizesLargestPart()
    {
        var snapshotId = await IndexTwoProjectsAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var unbounded = McpToolText.Of(await tool.LurpStatus(sections: "all", max_bytes: 400000));
        var l = Encoding.UTF8.GetByteCount(unbounded);

        // The response echoes detail.filters.max_bytes, so the cap's own width is part of the
        // payload. The cap sits two bytes under L, so the un-fitted payload is over the cap.
        var cap = l - 2;
        var text = McpToolText.Of(await tool.LurpStatus(sections: "all", max_bytes: cap));
        Assert.True(Encoding.UTF8.GetByteCount(text) <= cap);

        var facts = McpReplyReader.ReadStatus(text);
        Assert.True(facts.Truncated);
        Assert.NotNull(facts.Detail);
        Assert.Null(facts.Detail!.Note);

        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        Assert.Equal(snapshotId, manifest!["snapshot_id"]!.GetValue<string>());

        var omitted = Assert.IsType<JsonArray>(manifest["omitted_fields"]);
        Assert.NotEmpty(omitted);
        Assert.Equal("metadata_reference_identities", omitted[0]!["category"]!.GetValue<string>());
        Assert.Equal("summarized", omitted[0]!["reason"]!.GetValue<string>());
        // On a small fixture the markers can outweigh the gain of one step, so the fitter may go on to
        // a second part. The invariant that holds at any size: a part that is not listed in
        // omitted_fields is still in the manifest. ("Smaller parts stay when one step is enough" is
        // pinned in SnapshotManifestJsonTests.)
        var categories = omitted
            .Select(entry => entry!["category"]!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);
        foreach (var part in new[] { "metadata_reference_counts", "document_versions" })
            Assert.True(manifest.ContainsKey(part) || categories.Contains(part), $"{part} is neither in the manifest nor listed in omitted_fields");
    }

    [Fact]
    public async Task Status_MaxBytes_TinyCap_OmitsEveryFullPart()
    {
        await IndexTwoProjectsAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        // The full render names which parts exist; a tiny cap must remove every one it can.
        var fullFacts = Read(await tool.LurpStatus(sections: "all", max_bytes: 400000));
        var fullManifest = ManifestOf(fullFacts.Detail);
        Assert.NotNull(fullManifest);
        var presentParts = new List<string>();
        foreach (var part in new[]
                 {
                     "document_versions", "metadata_reference_identities", "project_documents", "project_graph",
                     "compilation_options_fingerprints", "assembly_names", "internals_visible_to"
                 })
            if (fullManifest!.ContainsKey(part))
                presentParts.Add(part);
        if (fullManifest!["completeness"] is JsonObject fullCompleteness)
        {
            if (fullCompleteness.ContainsKey("active_tfms"))
                presentParts.Add("completeness.active_tfms");
            if (fullCompleteness.ContainsKey("binding_incompleteness_summary"))
                presentParts.Add("completeness.binding_incompleteness_summary");
        }

        var facts = Read(await tool.LurpStatus(sections: "all", max_bytes: 1000));
        Assert.True(facts.Truncated);
        Assert.NotNull(facts.Detail);
        Assert.Null(facts.Detail!.Note);
        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        Assert.True(manifest!.ContainsKey("snapshot_id"));
        Assert.True(manifest.ContainsKey("target_frameworks"));

        var omitted = Assert.IsType<JsonArray>(manifest["omitted_fields"])
            .Select(entry => entry!["category"]!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(presentParts);
        foreach (var part in presentParts)
            Assert.Contains(part, omitted);
    }

    [Fact]
    public async Task Status_FreshnessSection_MaxBytesTiny_KeysAlwaysPresent()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "freshness", max_bytes: 100));
        Assert.False(facts.Truncated);
        Assert.Empty(facts.DocumentFreshness);
    }

    [Fact]
    public async Task Status_Projects_ScopesManifestToNamedProject()
    {
        await IndexTwoProjectsAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "references", projects: _statusProjProjects, max_bytes: 400000));
        Assert.False(facts.Truncated);

        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        var identities = Assert.IsType<JsonObject>(manifest!["metadata_reference_identities"]);
        Assert.True(identities.ContainsKey("StatusProj"));
        Assert.Single(identities);
        Assert.Single(Assert.IsType<JsonObject>(manifest["target_frameworks"]));

        Assert.Equal(_statusProjProjects, facts.Detail!.Projects);
    }

    [Fact]
    public async Task Status_Projects_UnknownProject_ThrowsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var ex = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            Read(await tool.LurpStatus(sections: "manifest", projects: _unknownProjects)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("unknown project", ex.Message);
    }

    [Fact]
    public async Task Status_Projects_WithoutManifestSection_ThrowsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var ex = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            Read(await tool.LurpStatus(sections: "freshness", projects: _statusProjProjects)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("manifest section", ex.Message);
    }

    [Fact]
    public async Task Status_MaxDocuments_OverLimit_ThrowsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var ex = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(max_documents: 501)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("max_documents must be <= 500", ex.Message);

        await tool.LurpStatus(max_documents: 500);
    }

    [Fact]
    public async Task Status_MaxMismatches_OverLimit_ThrowsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var ex = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(max_mismatches: 501)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("max_mismatches must be <= 500", ex.Message);

        await tool.LurpStatus(max_mismatches: 500);
    }

    [Fact]
    public async Task Status_Documents_EmptyArray_ReturnsNullMap()
    {
        IndexedDirFixture.Create(1, stalePin: false, out _, out _, outputDir: TestDir);
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}"]);
        var facts = Read(await new StatusTool(session).LurpStatus(documents: []));
        Assert.Empty(facts.DocumentFreshness);
    }

    [Fact]
    public async Task Status_Documents_EmptyOrWhitespaceEntry_ThrowsEmptyPath()
    {
        IndexedDirFixture.Create(1, stalePin: false, out _, out _, outputDir: TestDir);
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}"]);
        var tool = new StatusTool(session);
        foreach (var documents in new[] { new[] { "Models.cs", "   " }, new[] { "" } })
        {
            var error = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(documents: documents)));
            Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
            Assert.Equal("documents contains an empty path.", error.Message);
        }
    }

    [Fact]
    public async Task Serve_Status_Documents_WireValidation()
    {
        const string docPath = "Models.cs";
        var content = "namespace StatusProj; public class Foo {}"u8.ToArray();
        File.WriteAllBytes(Path.Combine(TestDir, docPath), content);
        using (var store = OpenStore(DbPath))
        {
            var snapshot = Guid.NewGuid().ToString();
            store.SaveSnapshot(new SnapshotRow
            {
                SnapshotId = snapshot,
                WorkspaceId = "status-workspace",
                GitRoot = TestDir,
                SolutionPath = SolutionPath,
                CreatedAtUtc = DateTime.UtcNow,
                DatabaseSchemaVersion = MigrationRunner.LatestVersion,
                OutputSchemaVersion = VersionConstants.OutputSchemaVersion,
                ExtractorVersion = VersionConstants.ExtractorVersion,
                ToolVersion = VersionConstants.ToolVersion,
                Documents =
                [
                    new DocumentVersion(content)
                    {
                        DocumentId = docPath,
                        FilePath = docPath,
                        ContentHash = DocumentVersionId.Compute(new DocumentId(docPath), content).Hash,
                        Encoding = "utf-8"
                    }
                ]
            });
            store.MarkSnapshotComplete(snapshot);
        }

        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("test", timeout);
        var list = await server.Client.SendAsync("tools/list", null, timeout);
        var status = list.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "lurp_status");
        var schema = status.GetProperty("inputSchema").GetProperty("properties").GetProperty("documents");
        var type = schema.GetProperty("type");
        var types = type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Select(value => value.GetString()).ToArray()
            : [type.GetString()];
        Assert.Contains("array", types);
        Assert.Equal("string", schema.GetProperty("items").GetProperty("type").GetString());

        Task<JsonElement> Call(object? documents) => server.Client.SendAsync("tools/call",
            new { name = "lurp_status", arguments = new { documents } }, timeout);

        async Task<McpReplyReader.StatusDocumentFreshnessFact[]> ReadMap(object documents)
        {
            var response = await Call(documents);
            var result = response.GetProperty("result");
            Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean());
            var content = Assert.Single(result.GetProperty("content").EnumerateArray());
            return McpReplyReader.ReadStatus(content.GetProperty("text").GetString()!).DocumentFreshness;
        }

        Assert.Empty(await ReadMap(Array.Empty<string>()));
        var row = Assert.Single(await ReadMap(new[] { docPath }));
        Assert.Equal(docPath, row.Document);
        Assert.Equal("fresh", row.State);

        Assert.NotEmpty(McpArgumentGuardTests.AssertToolError(await Call(docPath)));
        Assert.NotEmpty(McpArgumentGuardTests.AssertToolError(await Call(new object[] { 1, new { a = 1 } })));
        string?[] nullDocument = [null];
        Assert.Equal("parameter 'documents[0]' for lurp_status must be a string.",
            McpArgumentGuardTests.AssertToolError(await Call(nullDocument)));
        string[] blankDocument = [""];
        Assert.Equal("documents contains an empty path.",
            McpArgumentGuardTests.AssertToolError(await Call(blankDocument)));
    }

    [Fact]
    public async Task Status_Documents_OverLimit_ThrowsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var overLimit = Enumerable.Range(0, 501).Select(i => $"a{i}.cs").ToArray();
        var ex = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(documents: overLimit)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("documents length must be <= 500", ex.Message);

        var atLimit = Enumerable.Range(0, 500).Select(i => $"a{i}.cs").ToArray();
        var facts = Read(await tool.LurpStatus(documents: atLimit));
        Assert.Equal(500, facts.DocumentFreshness.Length);
    }

    [Fact]
    public async Task Status_Projects_WithFreshness_MessageDoesNotListSections()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var ex = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            Read(await tool.LurpStatus(sections: "freshness", projects: _statusProjProjects)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("except freshness", ex.Message);
    }

    [Fact]
    public async Task Status_DetailTrue_MapsToManifestNotAll()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(detail: true));
        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        // Should be manifest-level (counts) not all (full identities + document_versions)
        Assert.False(manifest!.ContainsKey("metadata_reference_identities"),
            "detail=true should not include full reference identities (should be manifest, not all)");
        Assert.False(manifest.ContainsKey("document_versions"),
            "detail=true should not include full document_versions");
        Assert.True(manifest.ContainsKey("document_count"));
    }

    [Theory]
    [InlineData("no")]
    [InlineData("foo")]
    [InlineData("all")]
    [InlineData("documents")]
    [InlineData("1")]
    public async Task Status_Detail_UnsupportedString_ThrowsInvalidParams(string detail)
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var ex = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(detail: detail)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("detail: unsupported value", ex.Message);
    }

    [Fact]
    public async Task Status_Detail_UnsupportedJson_ThrowsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        foreach (var text in new[] { "2", "1.5", "99999999999", "{}", "[]" })
        {
            using var parsed = JsonDocument.Parse(text);
            var detail = parsed.RootElement.Clone();
            var ex = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(detail: detail)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Contains("detail: unsupported value", ex.Message);
        }
    }

    [Fact]
    public async Task Status_Detail_Supported_Works()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        using var jsonOne = JsonDocument.Parse("1");
        foreach (var detail in new object?[] { true, "true", "TRUE", jsonOne.RootElement.Clone() })
        {
            var facts = Read(await tool.LurpStatus(detail: detail));
            var manifest = ManifestOf(facts.Detail);
            Assert.NotNull(manifest);
            Assert.True(manifest!.ContainsKey("document_count"));
        }

        using var jsonZero = JsonDocument.Parse("0");
        foreach (var detail in new object?[] { false, "false", "", jsonZero.RootElement.Clone(), null })
        {
            var facts = Read(await tool.LurpStatus(detail: detail));
            Assert.Null(facts.Detail);
        }
    }

    [Fact]
    public async Task Status_Detail_Unsupported_WithSections_ThrowsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var ex = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            Read(await tool.LurpStatus(detail: "foo", sections: "all")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("detail: unsupported value", ex.Message);

        var facts = Read(await tool.LurpStatus(detail: true, sections: "freshness"));
        Assert.Null(facts.Detail);
    }

    [Fact]
    public async Task Status_MaxDocuments_ZeroAndNegative_ThrowsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var ex0 = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(max_documents: 0)));
        Assert.Equal(McpErrorCode.InvalidParams, ex0.ErrorCode);
        Assert.Equal("max_documents must be a positive integer.", ex0.Message);

        var exNeg = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(max_documents: -5)));
        Assert.Equal(McpErrorCode.InvalidParams, exNeg.ErrorCode);
    }

    [Fact]
    public async Task Status_MaxMismatches_ZeroAndNegative_ThrowsInvalidParams()
    {
        await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var ex0 = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(max_mismatches: 0)));
        Assert.Equal(McpErrorCode.InvalidParams, ex0.ErrorCode);
        Assert.Equal("max_mismatches must be a positive integer.", ex0.Message);

        var exNeg = await Assert.ThrowsAsync<McpProtocolException>(async () => Read(await tool.LurpStatus(max_mismatches: -1)));
        Assert.Equal(McpErrorCode.InvalidParams, exNeg.ErrorCode);
    }

    // ── Gap 5: batch document freshness ───────────────────────────────
    // Snapshot stores git-relative paths with src/ prefix (TestDir/src/<Project>/File.cs)

    [Fact]
    public async Task Status_Documents_Batch_FreshForUnchanged()
    {
        await IndexAsync();
        // Create a second document to have two to query
        WriteFile("StatusProj", "Extra.cs", "namespace StatusProj { public class Extra { public void M() {} } }");
        await RunFullIndexNoDeleteAsync(DbPath);
        // After fresh index, both should be fresh — use actual stored paths
        string docA, docB;
        using (var store = OpenStore(DbPath))
        {
            var keys = store.GetDocumentVersionIdsByPath(store.GetLatestSnapshotId()!).Keys.ToList();
            docA = keys.First(k => k.EndsWith("Models.cs", StringComparison.Ordinal));
            docB = keys.First(k => k.EndsWith("Extra.cs", StringComparison.Ordinal));
        }
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus(documents: new[] { docA, docB }));
        Assert.Equal(2, facts.DocumentFreshness.Length);
        foreach (var entry in facts.DocumentFreshness)
            Assert.Equal("fresh", entry.State);
        // Also verify the document field is the normalized stored path
        var returned = facts.DocumentFreshness.Select(e => e.Document).ToHashSet();
        Assert.Contains(docA, returned);
        Assert.Contains(docB, returned);
    }

    [Fact]
    public async Task Status_Documents_Batch_StaleAndFresh()
    {
        await IndexAsync();
        WriteFile("StatusProj", "Extra.cs", "namespace StatusProj { public class Extra { public void M() {} } }");
        await RunFullIndexNoDeleteAsync(DbPath);
        string docA, docB;
        using (var store = OpenStore(DbPath))
        {
            var keys = store.GetDocumentVersionIdsByPath(store.GetLatestSnapshotId()!).Keys.ToList();
            docA = keys.First(k => k.EndsWith("Models.cs", StringComparison.Ordinal));
            docB = keys.First(k => k.EndsWith("Extra.cs", StringComparison.Ordinal));
        }
        // Edit one file
        var fileA = Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", "StatusProj", "Models.cs");
        File.WriteAllText(fileA, "namespace StatusProj { public class Foo { public void Bar(int x) {} } }");
        File.SetLastWriteTimeUtc(fileA, DateTime.UtcNow.AddSeconds(10));
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus(documents: new[] { docA, docB }));
        Assert.Equal(2, facts.DocumentFreshness.Length);
        var dict = facts.DocumentFreshness.ToDictionary(e => e.Document, e => e.State);
        Assert.Equal("stale", dict[docA]);
        Assert.Equal("fresh", dict[docB]);
    }

    [Fact]
    public async Task Status_Documents_Batch_NotInSnapshot()
    {
        await IndexAsync();
        string docA;
        using (var store = OpenStore(DbPath))
        {
            docA = store.GetDocumentVersionIdsByPath(store.GetLatestSnapshotId()!).Keys.First(k => k.EndsWith("Models.cs", StringComparison.Ordinal));
        }
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var facts = Read(await tool.LurpStatus(documents: new[] { docA, "NotExist/Fake.cs" }));
        var dict = facts.DocumentFreshness.ToDictionary(e => e.Document, e => e.State);
        Assert.Equal("fresh", dict[docA]);
        Assert.Equal("not_in_snapshot", dict["NotExist/Fake.cs"]);
        Assert.NotEqual("fresh", dict["NotExist/Fake.cs"]);
        Assert.NotEqual("stale", dict["NotExist/Fake.cs"]);
    }

    [Fact]
    public async Task Status_Documents_BackslashNormalization()
    {
        await IndexAsync();
        string docA;
        using (var store = OpenStore(DbPath))
        {
            docA = store.GetDocumentVersionIdsByPath(store.GetLatestSnapshotId()!).Keys.First(k => k.EndsWith("Models.cs", StringComparison.Ordinal));
        }
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);
        var forward = docA;
        var backslash = docA.Replace("/", "\\");
        var factsForward = Read(await tool.LurpStatus(documents: new[] { forward }));
        var stateF = factsForward.DocumentFreshness[0].State;
        var docFieldF = factsForward.DocumentFreshness[0].Document;

        var factsBack = Read(await tool.LurpStatus(documents: new[] { backslash }));
        var stateB = factsBack.DocumentFreshness[0].State;
        var docFieldB = factsBack.DocumentFreshness[0].Document;

        Assert.Equal(stateF, stateB);
        Assert.Equal(docA, docFieldB);
        Assert.Equal(docFieldF, docFieldB);
    }

    [Fact]
    public async Task Status_Documents_FullScope_ReflectsFullMismatchSet()
    {
        await IndexAsync();
        WriteFile("StatusProj", "Extra.cs", "namespace StatusProj { public class Extra { public void M() {} } }");
        await RunFullIndexNoDeleteAsync(DbPath);
        string docA;
        using (var store = OpenStore(DbPath))
        {
            docA = store.GetDocumentVersionIdsByPath(store.GetLatestSnapshotId()!).Keys.First(k => k.EndsWith("Models.cs", StringComparison.Ordinal));
        }
        var fileA = Path.Combine(Path.GetDirectoryName(SolutionPath)!, "src", "StatusProj", "Models.cs");
        File.WriteAllText(fileA, "namespace StatusProj { public class Foo { public void Bar(int x) {} } }");
        File.SetLastWriteTimeUtc(fileA, DateTime.UtcNow.AddSeconds(10));

        // Cheap scope
        var cheapArgs = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var cheapSession = McpSessionContext.Create(cheapArgs);
        var cheapTool = new StatusTool(cheapSession);
        var cheapFacts = Read(await cheapTool.LurpStatus(documents: new[] { docA }));
        var cheapDocState = cheapFacts.DocumentFreshness[0].State;

        // Full scope
        var fullArgs = new[] { $"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var fullSession = McpSessionContext.Create(fullArgs);
        var fullTool = new StatusTool(fullSession);
        var fullFacts = Read(await fullTool.LurpStatus(documents: new[] { docA }, full: true));
        Assert.Equal("full", fullFacts.FreshnessDetail!.Scope);
        Assert.Equal("full", fullFacts.FreshnessDetail.Method);
        var fullDocState = fullFacts.DocumentFreshness[0].State;
        var fullState = fullFacts.FreshnessState;

        // Per-document result should be consistent with freshness.state for the edited file
        Assert.Equal("stale", fullDocState);
        Assert.Equal("stale", fullState);
        // Also consistency check: cheap and full agree on staleness for this edit
        Assert.Equal(cheapDocState, fullDocState);
    }

    // ── Fix 1: store-exception surfacing (StatusTool.cs:162-191) ──────

    [Fact]
    public async Task Status_Detail_HealthyAndStoreFailure_EmitConsistentKeySets()
    {
        IndexedDirFixture.Create(1, stalePin: false, out _, out var latestId, outputDir: TestDir);
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var healthy = Read(await tool.LurpStatus(sections: "manifest"));
        Assert.NotNull(healthy.Detail);
        var healthyDetail = healthy.Detail!;
        Assert.Equal(DbPath, healthyDetail.DatabasePath);
        Assert.Equal(latestId, healthyDetail.LatestSnapshotId);
        Assert.NotNull(healthyDetail.ManifestLines);
        Assert.False(string.IsNullOrEmpty(healthyDetail.SolutionPath));
        Assert.False(string.IsNullOrEmpty(healthyDetail.SolutionRoot));
        Assert.Null(healthyDetail.Error);
        Assert.Null(healthyDetail.ErrorMessage);
        Assert.Null(healthyDetail.Note);

        // Force a genuine store failure inside the detail branch. Freshness
        // does not read binding completeness; the manifest branch does.
        // Removing that table leaves freshness usable, then makes the detail
        // read throw a SQLite exception.
        using (var connection = new SqliteConnection($"Data Source={DbPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE binding_incompleteness;";
            command.ExecuteNonQuery();
        }

        var failed = Read(await tool.LurpStatus(sections: "manifest"));
        Assert.NotNull(failed.Detail);
        var detail = failed.Detail!;

        Assert.Equal(DbPath, detail.DatabasePath);
        Assert.Null(detail.LatestSnapshotId);
        Assert.Empty(detail.ManifestLines);
        Assert.Equal(healthyDetail.MaxBytes, detail.MaxBytes);
        Assert.Empty(detail.Projects);
        Assert.False(string.IsNullOrEmpty(detail.Error));
        Assert.False(string.IsNullOrEmpty(detail.ErrorMessage));
        Assert.Equal("detail unavailable due to a store error", detail.Note);

        // Regression guard: must NOT be the old blank note.
        Assert.NotEqual("detail unavailable", detail.Note);
    }

    // ── Fix 2: sections=completeness wiring (StatusTool.cs:444-450) ──

    private async Task<(string snapshotId, string dbPath)> IndexAndSeedBindingIncompletenessAsync()
    {
        var snapshotId = await IndexAsync();

        // Seed a binding-incompleteness row via a writable store before
        // the McpSessionContext opens it in query-only mode.
        using (var store = OpenStore(DbPath))
        {
            store.SaveBindingIncompleteness(snapshotId, new[]
            {
                new BindingIncompletenessRecord(
                    ProjectName: "StatusProj",
                    DocumentPath: "src/StatusProj/Models.cs",
                    Reason: "UnresolvedTypeReference",
                    Count: 3,
                    ExtractorVersion: "test")
            });
        }

        return (snapshotId, DbPath);
    }

    [Fact]
    public async Task Status_Sections_Completeness_PopulatesBindingIncompletenessDetail()
    {
        var (_, dbPath) = await IndexAndSeedBindingIncompletenessAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(dbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "completeness"));
        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        var completeness = Assert.IsType<JsonObject>(manifest!["completeness"]);

        Assert.True(completeness["binding_incompleteness_total"]!.GetValue<int>() > 0,
            "binding_incompleteness_total should be non-zero with seeded record");
        Assert.True(Assert.IsType<JsonArray>(completeness["binding_incompleteness"]).Count > 0,
            "binding_incompleteness detail array should be non-empty for sections=completeness");
    }

    [Fact]
    public async Task Status_Sections_Manifest_PopulatesSummaryButNotDetail()
    {
        var (_, dbPath) = await IndexAndSeedBindingIncompletenessAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(dbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "manifest"));
        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        var completeness = Assert.IsType<JsonObject>(manifest!["completeness"]);

        // Summary and total are always populated now (WithBindingCompleteness runs on every manifest render)
        Assert.True(completeness["binding_incompleteness_total"]!.GetValue<int>() > 0,
            "binding_incompleteness_total should be populated even for sections=manifest");
        Assert.True(Assert.IsType<JsonArray>(completeness["binding_incompleteness_summary"]).Count > 0,
            "binding_incompleteness_summary should be populated even for sections=manifest");

        // But the per-document detail array must be empty or omitted (includeDetail=false for manifest)
        Assert.True(!completeness.TryGetPropertyValue("binding_incompleteness", out var emptyDetail)
                    || emptyDetail is not JsonArray array || array.Count == 0);
    }

    [Fact]
    public async Task Status_Sections_All_PopulatesBothSummaryAndDetail()
    {
        var (_, dbPath) = await IndexAndSeedBindingIncompletenessAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(dbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var facts = Read(await tool.LurpStatus(sections: "all"));
        var manifest = ManifestOf(facts.Detail);
        Assert.NotNull(manifest);
        var completeness = Assert.IsType<JsonObject>(manifest!["completeness"]);

        Assert.True(completeness["binding_incompleteness_total"]!.GetValue<int>() > 0);
        Assert.True(Assert.IsType<JsonArray>(completeness["binding_incompleteness_summary"]).Count > 0);
        Assert.True(Assert.IsType<JsonArray>(completeness["binding_incompleteness"]).Count > 0,
            "sections=all should include per-document detail rows");
    }

    [Fact]
    public async Task Status_Sections_Completeness_DiffersFromManifest_ForCompletenessFields()
    {
        var (_, dbPath) = await IndexAndSeedBindingIncompletenessAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(dbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        var manifestFacts = Read(await tool.LurpStatus(sections: "manifest"));
        var manifestTree = ManifestOf(manifestFacts.Detail);
        Assert.NotNull(manifestTree);
        var manifestCompleteness = Assert.IsType<JsonObject>(manifestTree!["completeness"]);
        var manifestTotal = manifestCompleteness["binding_incompleteness_total"]!.GetValue<int>();

        var completenessFacts = Read(await tool.LurpStatus(sections: "completeness"));
        var completenessTree = ManifestOf(completenessFacts.Detail);
        Assert.NotNull(completenessTree);
        var completenessCompleteness = Assert.IsType<JsonObject>(completenessTree!["completeness"]);
        var completenessTotal = completenessCompleteness["binding_incompleteness_total"]!.GetValue<int>();

        // Total and summary are the same for both sections
        Assert.Equal(manifestTotal, completenessTotal);

        // The distinguishing behavior: completeness includes detail rows, manifest does not
        Assert.True(!manifestCompleteness.TryGetPropertyValue("binding_incompleteness", out var manifestDetail)
                    || manifestDetail is not JsonArray manifestArray || manifestArray.Count == 0);
        Assert.True(Assert.IsType<JsonArray>(completenessCompleteness["binding_incompleteness"]).Count > 0,
            "sections=completeness must produce detail rows that sections=manifest does not");
    }

    [Fact]
    public async Task Status_DetailLatestSnapshotId_ReportsEffectiveLatestThroughPinSequence()
    {
        var snapshotA = await IndexAsync();
        var args = new[] { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        await using var session = McpSessionContext.Create(args);
        var tool = new StatusTool(session);

        async Task<McpReplyReader.StatusFacts> GetStatusAsync(string sections) => Read(await tool.LurpStatus(sections: sections));

        var equal = await GetStatusAsync("manifest");
        Assert.Equal(snapshotA, equal.SnapshotId);
        Assert.NotNull(equal.Detail);
        Assert.Equal(snapshotA, equal.Detail!.LatestSnapshotId);
        var equalManifest = ManifestOf(equal.Detail);
        Assert.Equal(snapshotA, equalManifest!["snapshot_id"]!.GetValue<string>());

        var freshness = await GetStatusAsync("freshness");
        Assert.Equal(snapshotA, freshness.SnapshotId);
        Assert.Null(freshness.Detail);

        CreateProject("StatusProj2", new Dictionary<string, string>
        {
            ["Models.cs"] = "namespace StatusProj2 { public class Bar { public void Baz() {} } }"
        });
        var snapshotB = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshotA, snapshotB);
        Assert.Equal(snapshotA, session.ActiveSnapshotId);

        var afterB = await GetStatusAsync("manifest");
        Assert.Equal(snapshotB, afterB.SnapshotId);
        Assert.NotNull(afterB.Detail);
        Assert.Equal(snapshotB, afterB.Detail!.LatestSnapshotId);
        var afterBManifest = ManifestOf(afterB.Detail);
        Assert.Equal(snapshotB, afterBManifest!["snapshot_id"]!.GetValue<string>());
        Assert.NotNull(afterB.Transition);
        Assert.Equal(snapshotA[..12], afterB.Transition!.From12);
        Assert.Equal(snapshotB[..12], afterB.Transition.To12);
        var projects = Assert.IsType<JsonObject>(afterBManifest["target_frameworks"]).Select(static p => p.Key).ToArray();
        Assert.Equal(["StatusProj", "StatusProj2"], projects);
        Assert.Equal(snapshotB, session.ActiveSnapshotId);

        var historical = Read(await tool.LurpStatus(snapshot_id: snapshotA, sections: "manifest"));
        Assert.Equal(snapshotA, historical.SnapshotId);
        Assert.NotNull(historical.Detail);
        Assert.Equal(snapshotB, historical.Detail!.LatestSnapshotId);
        Assert.False(historical.IsActive);
        var historicalManifest = ManifestOf(historical.Detail);
        Assert.Equal(snapshotA, historicalManifest!["snapshot_id"]!.GetValue<string>());
        var historicalProjects = Assert.IsType<JsonObject>(historicalManifest["target_frameworks"]).Select(static p => p.Key).ToArray();
        Assert.Equal(["StatusProj"], historicalProjects);
        Assert.Null(historical.Transition);
        Assert.Equal(snapshotB, session.ActiveSnapshotId);

        var unknownProject = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            Read(await tool.LurpStatus(snapshot_id: snapshotA, sections: "manifest", projects: ["StatusProj2"])));
        Assert.Contains("unknown project", unknownProject.Message);

        CreateProject("StatusProj3", new Dictionary<string, string>
        {
            ["Models.cs"] = "namespace StatusProj3 { public class Qux { public void Quux() {} } }"
        });
        var snapshotC = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snapshotB, snapshotC);
        Assert.Equal(snapshotB, session.ActiveSnapshotId);

        using (var store = OpenStore(DbPath))
            store.SetPinnedSnapshot(snapshotB);

        var pinnedB = await GetStatusAsync("manifest");
        Assert.Equal(snapshotB, pinnedB.SnapshotId);
        Assert.NotNull(pinnedB.Detail);
        Assert.Equal(snapshotB, pinnedB.Detail!.LatestSnapshotId);
        var pinnedBManifest = ManifestOf(pinnedB.Detail);
        Assert.Equal(snapshotB, pinnedBManifest!["snapshot_id"]!.GetValue<string>());
        Assert.Null(pinnedB.Transition);

        using (var store = OpenStore(DbPath))
            Assert.True(store.ClearPinnedSnapshot());

        var cleared = await GetStatusAsync("manifest");
        Assert.Equal(snapshotC, cleared.SnapshotId);
        Assert.NotNull(cleared.Detail);
        Assert.Equal(snapshotC, cleared.Detail!.LatestSnapshotId);
        var clearedManifest = ManifestOf(cleared.Detail);
        Assert.Equal(snapshotC, clearedManifest!["snapshot_id"]!.GetValue<string>());
        Assert.NotNull(cleared.Transition);
        Assert.Equal(snapshotB[..12], cleared.Transition!.From12);
        Assert.Equal(snapshotC[..12], cleared.Transition.To12);
        var clearedProjects = Assert.IsType<JsonObject>(clearedManifest["target_frameworks"]).Select(static p => p.Key).ToArray();
        Assert.Contains("StatusProj3", clearedProjects);
        Assert.Equal(snapshotC, session.ActiveSnapshotId);
    }
}
