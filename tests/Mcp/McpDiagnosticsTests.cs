using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using ModelContextProtocol;
using static Lurp.Tests.Mcp.McpReplyReader;

namespace Lurp.Tests.Mcp;

public sealed class McpDiagnosticsTests : IntegrationTestBase
{
    private async Task<string> IndexDiagnosticsFixtureAsync()
    {
        CreateProject("DiagProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace DiagProj {
                    public class Foo {
                        public void M1() { int unused1 = 0; }
                        public void M2() { int unused2 = 0; }
                        public void M3() { int unused3 = 0; }
                        public void M4() { int unused4 = 0; }
                        public void M5() { int unused5 = 0; }
                    }
                }
                """
        });
        return await RunFullIndexAsync(DbPath);
    }

    private McpSessionContext CreateSession() => McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);

    [Fact]
    public async Task Diagnostics_BasicRetrieval_NonEmpty()
    {
        var snapshotId = await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var facts = ReadDiagnostics(tool.LurpDiagnostics());
        Assert.Equal(snapshotId, facts.SnapshotId);
        Assert.True(facts.IsActive);
        Assert.NotNull(facts.FreshnessState);
        Assert.NotEmpty(facts.Diagnostics);
        foreach (var d in facts.Diagnostics)
        {
            Assert.False(string.IsNullOrEmpty(d.Severity));
            Assert.False(string.IsNullOrEmpty(d.Id));
            Assert.False(string.IsNullOrEmpty(d.Message));
        }
    }

    [Fact]
    public async Task Diagnostics_DefaultSeverityFilter_ExcludesHidden()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var defaultFacts = ReadDiagnostics(tool.LurpDiagnostics());
        var defaultCount = defaultFacts.Page.Total!.Value;
        var hiddenCount = ReadDiagnostics(tool.LurpDiagnostics(severity: "Hidden")).Page.Total!.Value;
        var allCount = ReadDiagnostics(tool.LurpDiagnostics(severity: "all")).Page.Total!.Value;

        var warnings = ReadDiagnostics(tool.LurpDiagnostics(id: "CS0219"));
        Assert.Equal(5, warnings.Page.Total!.Value);
        Assert.All(warnings.Diagnostics, row =>
        {
            Assert.Equal("CS0219", row.Id);
            Assert.Equal("Warning", row.Severity);
        });
        Assert.Equal([3, 4, 5, 6, 7], warnings.Diagnostics.Select(row => row.StartLine!.Value));
        Assert.Equal(defaultCount + hiddenCount, allCount);
        Assert.All(defaultFacts.Diagnostics, d => Assert.NotEqual("Hidden", d.Severity));
    }

    [Fact]
    public async Task Diagnostics_ExplicitSeverityHidden_IncludesHiddenRows()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var facts = ReadDiagnostics(tool.LurpDiagnostics(severity: "Hidden"));
        Assert.All(facts.Diagnostics, d => Assert.Equal("Hidden", d.Severity));
    }

    [Fact]
    public async Task Diagnostics_UnknownSeverity_DoesNotCarryTheParameterSuffix()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var ex = Assert.Throws<McpProtocolException>(
            () => McpToolText.Of(tool.LurpDiagnostics(severity: "bogus")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.DoesNotContain("(Parameter", ex.Message);
    }

    [Fact]
    public async Task Diagnostics_DocumentFilter_NarrowsToDocument()
    {
        var snapshotId = await IndexDiagnosticsFixtureAsync();
        string docPath;
        using (var store = OpenStore(DbPath))
            docPath = store.GetDocumentVersionIdsByPath(snapshotId).Keys.First(k => k.Contains("Models.cs"));

        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var facts = ReadDiagnostics(tool.LurpDiagnostics(document: docPath));
        Assert.All(facts.Diagnostics, d =>
        {
            if (d.Document != null)
                Assert.Equal(docPath, d.Document);
        });
    }

    [Fact]
    public async Task Diagnostics_PathNormalization_IsGitRelativeForwardSlashed()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var facts = ReadDiagnostics(tool.LurpDiagnostics());
        foreach (var d in facts.Diagnostics)
        {
            if (d.Document == null)
                continue;
            Assert.DoesNotContain("\\", d.Document);
            Assert.DoesNotContain(":", d.Document);
            Assert.StartsWith("src/", d.Document);
        }
    }

    [Fact]
    public async Task Diagnostics_LineNumbers_AreOneBased()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var facts = ReadDiagnostics(tool.LurpDiagnostics());
        foreach (var d in facts.Diagnostics)
        {
            if (d.StartLine.HasValue)
                Assert.True(d.StartLine.Value >= 1);
            if (d.EndLine.HasValue)
                Assert.True(d.EndLine.Value >= 1);
        }
    }

    [Fact]
    public async Task Diagnostics_ProjectFilter_NarrowsToProject()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var facts = ReadDiagnostics(tool.LurpDiagnostics(project: "DiagProj"));
        Assert.All(facts.Diagnostics, d => Assert.Equal("DiagProj", d.Project));
    }

    [Fact]
    public async Task Diagnostics_IdFilter_NarrowsToCode()
    {
        await IndexDiagnosticsFixtureAsync();
        string targetId;
        await using (var session = CreateSession())
        {
            var tool = new DiagnosticsTool(session);
            targetId = ReadDiagnostics(tool.LurpDiagnostics()).Diagnostics[0].Id;
        }

        await using var session2 = CreateSession();
        var tool2 = new DiagnosticsTool(session2);
        var facts = ReadDiagnostics(tool2.LurpDiagnostics(id: targetId));
        Assert.All(facts.Diagnostics, d => Assert.Equal(targetId, d.Id));
    }

    [Fact]
    public async Task Diagnostics_Pagination_WalkEqualsWhole()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var all = ReadDiagnostics(tool.LurpDiagnostics(limit: 500));
        var totalCount = all.Page.Total!.Value;
        Assert.True(totalCount >= 3);
        Assert.True(all.Diagnostics.Length >= 3);

        static string DiagKey(DiagnosticFact d) =>
            $"{d.Project}|{d.Id}|{d.Document}|{d.StartLine}|{d.StartColumn.HasValue}|{d.Message}";
        var expectedKeys = all.Diagnostics.Select(DiagKey).ToList();

        var collected = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = ReadDiagnostics(tool.LurpDiagnostics(limit: 2, cursor: cursor));
            Assert.Equal(totalCount, page.Page.Total!.Value);
            foreach (var d in page.Diagnostics)
                collected.Add(DiagKey(d));
            cursor = page.Page.NextCursor;
            pages++;
            if (pages < Math.Ceiling(totalCount / 2.0))
                Assert.False(string.IsNullOrEmpty(cursor));
            if (pages > 10) break;
        } while (!string.IsNullOrEmpty(cursor));

        Assert.Equal(expectedKeys.Count, collected.Count);
        Assert.Equal(expectedKeys, collected);
        Assert.Equal(collected.Count, collected.Distinct().Count());
        Assert.True(pages >= 2);
    }

    [Fact]
    public async Task Diagnostics_CursorFingerprintMismatch_ThrowsInvalidParams()
    {
        var snapshotId = await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var all = ReadDiagnostics(tool.LurpDiagnostics(limit: 500));
        Assert.True(all.Page.Total >= 3);

        var cursor = ReadDiagnostics(tool.LurpDiagnostics(project: "DiagProj", limit: 2)).Page.NextCursor;
        Assert.False(string.IsNullOrEmpty(cursor));

        var exProject = Assert.Throws<McpProtocolException>(
            () => McpToolText.Of(tool.LurpDiagnostics(project: "OtherProj", limit: 2, cursor: cursor)));
        Assert.Equal(McpErrorCode.InvalidParams, exProject.ErrorCode);
        Assert.Contains("Cursor does not match", exProject.Message);

        var exSeverity = Assert.Throws<McpProtocolException>(
            () => McpToolText.Of(tool.LurpDiagnostics(severity: "Error", limit: 2, cursor: cursor)));
        Assert.Equal(McpErrorCode.InvalidParams, exSeverity.ErrorCode);
        Assert.Contains("Cursor does not match", exSeverity.Message);

        var firstId = all.Diagnostics[0].Id;
        var exId = Assert.Throws<McpProtocolException>(
            () => McpToolText.Of(tool.LurpDiagnostics(id: firstId + "_NOPE", limit: 2, cursor: cursor)));
        Assert.Equal(McpErrorCode.InvalidParams, exId.ErrorCode);
        Assert.Contains("Cursor does not match", exId.Message);

        string docPath;
        using (var store = OpenStore(DbPath))
            docPath = store.GetDocumentVersionIdsByPath(snapshotId).Keys.First(k => k.Contains("Models.cs"));
        var exDoc = Assert.Throws<McpProtocolException>(
            () => McpToolText.Of(tool.LurpDiagnostics(document: docPath, limit: 2, cursor: cursor)));
        Assert.Equal(McpErrorCode.InvalidParams, exDoc.ErrorCode);
        Assert.Contains("Cursor does not match", exDoc.Message);

        var exGarbage = Assert.Throws<McpProtocolException>(
            () => McpToolText.Of(tool.LurpDiagnostics(limit: 2, cursor: "not-a-valid-cursor")));
        Assert.Equal(McpErrorCode.InvalidParams, exGarbage.ErrorCode);
    }

    [Fact]
    public async Task Diagnostics_LimitLessThanOne_ThrowsInvalidParams()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpDiagnostics(limit: 0)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }

    [Fact]
    public async Task Diagnostics_InSnapshot_ComputedCorrectly()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var facts = ReadDiagnostics(tool.LurpDiagnostics());
        foreach (var d in facts.Diagnostics)
        {
            if (d.Document == null)
                continue;
            Assert.False(d.External);
        }
    }

    [Fact]
    public async Task Diagnostics_UnusedUsing_SurfacesViaCompilerDiagnostic()
    {
        CreateProject("UnusedUsingProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                using System.Text;

                namespace UnusedUsingProj {
                    public class Foo {
                        public void M1() { }
                    }
                }
                """
        }, msbuildProperties: new Dictionary<string, string>
        {
            ["GenerateDocumentationFile"] = "true",
            ["NoWarn"] = "CS1591"
        });
        CreateProject("UnusedUsingNoDocsProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                using System.Text;

                namespace UnusedUsingNoDocsProj {
                    public class Foo {
                        public void M1() { }
                    }
                }
                """
        });
        await RunFullIndexAsync(DbPath);

        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var diags = ReadDiagnostics(tool.LurpDiagnostics(project: "UnusedUsingProj", severity: "all", limit: 500)).Diagnostics;
        var unused = diags.FirstOrDefault(d =>
            d.Id == "CS8019" && d.Document != null && d.Document.EndsWith("Models.cs", StringComparison.Ordinal));
        Assert.NotNull(unused);
        Assert.Equal("Hidden", unused!.Severity);
        Assert.Equal(1, unused.StartLine);

        var noDocs = ReadDiagnostics(tool.LurpDiagnostics(project: "UnusedUsingNoDocsProj", id: "CS8019", severity: "all", limit: 500));
        Assert.Empty(noDocs.Diagnostics);
    }

    [Fact]
    public async Task Diagnostics_UnusedUsing_AnalyzerIdIfPresentIsQueryableById()
    {
        CreateProject("AnalyzerCheckProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                using System.Text;

                namespace AnalyzerCheckProj {
                    public class Foo {
                        public void M1() { }
                    }
                }
                """
        });
        await RunFullIndexAsync(DbPath);

        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var ideId = ReadDiagnostics(tool.LurpDiagnostics(project: "AnalyzerCheckProj", severity: "all", limit: 500))
            .Diagnostics.Select(d => d.Id).FirstOrDefault(id => id.StartsWith("IDE", StringComparison.Ordinal));
        if (ideId == null)
            return;

        var filtered = ReadDiagnostics(tool.LurpDiagnostics(project: "AnalyzerCheckProj", id: ideId, severity: "all", limit: 500));
        Assert.NotEmpty(filtered.Diagnostics);
    }

    [Fact]
    public async Task Diagnostics_GeneratedDocument_ExcludedByDefault_IncludedWithFlag()
    {
        CreateProject("GenDiagProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace GenDiagProj {
                    public class Foo {
                        public void M1() { int unused = 0; }
                    }
                }
                """,
            ["FooContextModelSnapshot.cs"] = """
                namespace GenDiagProj {
                    public class FooContextModelSnapshot {
                        public void M1() { int unused = 0; }
                    }
                }
                """
        });
        await RunFullIndexAsync(DbPath);

        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var defaultDocs = ReadDiagnostics(tool.LurpDiagnostics(project: "GenDiagProj", id: "CS0219", limit: 500))
            .Diagnostics.Select(d => d.Document).ToList();
        Assert.DoesNotContain(defaultDocs, p => p != null && p.EndsWith("ModelSnapshot.cs", StringComparison.Ordinal));
        Assert.Contains(defaultDocs, p => p != null && p.EndsWith("Models.cs", StringComparison.Ordinal));

        var includedDocs = ReadDiagnostics(tool.LurpDiagnostics(project: "GenDiagProj", id: "CS0219", limit: 500, include_generated: true))
            .Diagnostics.Select(d => d.Document).ToList();
        Assert.Contains(includedDocs, p => p != null && p.EndsWith("ModelSnapshot.cs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Diagnostics_CursorFingerprint_ChangesWithIncludeGenerated()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var cursor = ReadDiagnostics(tool.LurpDiagnostics(limit: 2)).Page.NextCursor;
        Assert.False(string.IsNullOrEmpty(cursor));

        var ex = Assert.Throws<McpProtocolException>(
            () => McpToolText.Of(tool.LurpDiagnostics(limit: 2, cursor: cursor, include_generated: true)));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("Cursor does not match", ex.Message);
    }

    [Fact]
    public async Task Diagnostics_NullIncludeGenerated_MatchesFalseAndAbsent()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var absent = ReadDiagnostics(tool.LurpDiagnostics(id: "CS0219", limit: 2));
        var nullFacts = ReadDiagnostics(tool.LurpDiagnostics(id: "CS0219", limit: 2, include_generated: null));
        var falseFacts = ReadDiagnostics(tool.LurpDiagnostics(id: "CS0219", limit: 2, include_generated: false));

        Assert.Equal(5, absent.Page.Total!.Value);
        Assert.Equal(5, nullFacts.Page.Total!.Value);
        Assert.Equal(5, falseFacts.Page.Total!.Value);

        var cursor = absent.Page.NextCursor;
        Assert.False(string.IsNullOrEmpty(cursor));
        Assert.Equal(cursor, nullFacts.Page.NextCursor);
        Assert.Equal(cursor, falseFacts.Page.NextCursor);

        var continuedAbsent = ReadDiagnostics(tool.LurpDiagnostics(id: "CS0219", limit: 2, cursor: cursor));
        var continuedNull = ReadDiagnostics(tool.LurpDiagnostics(id: "CS0219", limit: 2, cursor: cursor, include_generated: null));
        Assert.Equal(continuedAbsent.Diagnostics, continuedNull.Diagnostics);

        var emptyDocument = ReadDiagnostics(tool.LurpDiagnostics(document: "", id: "CS0219"));
        Assert.Equal(5, emptyDocument.Page.Total!.Value);
    }

    [Fact]
    public void DiagnosticsTool_Registered_ReadOnly()
    {
        var tools = typeof(McpServeHandler).Assembly.GetTypes()
            .Where(t => t.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolTypeAttribute), false).Length > 0)
            .SelectMany(t => t.GetMethods())
            .Where(m => m.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolAttribute), false).Length > 0)
            .Select(m => ((ModelContextProtocol.Server.McpServerToolAttribute)m.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolAttribute), false)[0]).Name)
            .ToList();
        Assert.Contains("lurp_diagnostics", tools);
    }

    [Fact]
    public async Task Diagnostics_UnknownDocumentOrProject_IsInvalidParams()
    {
        var snapshotId = await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        var document = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpDiagnostics(document: "no/such.cs")));
        Assert.Equal(McpErrorCode.InvalidParams, document.ErrorCode);
        Assert.Equal($"Document 'no/such.cs' not found in snapshot '{snapshotId}'.", document.Message);

        var project = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpDiagnostics(project: "NoSuch")));
        Assert.Equal(McpErrorCode.InvalidParams, project.ErrorCode);
        Assert.Equal($"Project 'NoSuch' not found in snapshot '{snapshotId}'.", project.Message);

        var outputDir = $"--output-dir={Path.GetDirectoryName(DbPath)!}";
        var cliDocument = CapturingOutputSink.Capture(sink => DiagnosticsHandler.Run(["--document=no/such.cs", outputDir], sink));
        Assert.Equal($"ERROR: Document 'no/such.cs' not found in snapshot '{snapshotId}'.", cliDocument.Failure?.Message);
        var cliProject = CapturingOutputSink.Capture(sink => DiagnosticsHandler.Run(["--project=NoSuch", outputDir], sink));
        Assert.Equal($"ERROR: Project 'NoSuch' not found in snapshot '{snapshotId}'.", cliProject.Failure?.Message);
    }

    [Fact]
    public async Task Diagnostics_KnownFilterWithNoMatch_ReturnsAnEmptyPage()
    {
        await IndexDiagnosticsFixtureAsync();
        await using var session = CreateSession();
        var tool = new DiagnosticsTool(session);

        Assert.Equal(0, ReadDiagnostics(tool.LurpDiagnostics(document: "src/DiagProj/Models.cs", id: "CS9999")).Page.Total!.Value);
        Assert.Equal(0, ReadDiagnostics(tool.LurpDiagnostics(project: "DiagProj", id: "CS9999")).Page.Total!.Value);
    }
}
