using System.Text;
using System.Text.Json;
using Lurp.Parity.Shared;
using Lurp.Shared;

namespace Lurp.Tests.Mcp;

public sealed class McpStdioPurityTests : IntegrationTestBase
{
    private static string AssertTextOnlyReply(string name, JsonElement result)
    {
        Assert.False(result.TryGetProperty("structuredContent", out _), $"{name}: structuredContent must not be emitted");
        var content = result.GetProperty("content");
        Assert.Equal(1, content.GetArrayLength());
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        var text = content[0].GetProperty("text").GetString()!;
        Assert.False(string.IsNullOrEmpty(text), $"{name}: content[0].text is empty");
        Assert.DoesNotContain("\r", text, StringComparison.Ordinal);
        return text;
    }

    [Fact]
    public async Task StdioPurity_FullToolSurface_NoStdoutLeak_AndJsonOnly()
    {
        // Build small fast fixture with 2 snapshots for diff
        CreateProject("PurityProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace PurityProj {
                    public class Foo {
                        public void Bar() {}
                        public void Caller() { Bar(); }
                    }
                    public class BarUtil {
                        public void Use() { new Foo().Bar(); }
                    }
                }
                """,
            ["Extra.cs"] = """
                namespace PurityProj {
                    public class Extra {
                        public void ExtraMethod() {}
                    }
                }
                """
        });
        var snap1 = await RunFullIndexAsync(DbPath);

        // Second snapshot for diff
        WriteFile("PurityProj", "Extra.cs", """
            namespace PurityProj {
                public class Extra {
                    public void ExtraMethod() {}
                    public void AddedInSecond() {}
                }
            }
            """);
        var snap2 = await RunIncrementalIndexAsync();

        // Gather known identifiers from snap2 (pinned)
        string symbolId;
        string docPath;
        using (var store = OpenStore(DbPath))
        {
            var ids = store.GetSymbolIdsInSnapshot(snap2);
            symbolId = ids.First(id => {
                var info = store.GetSymbolInfo(id, snap2);
                return info != null && info.FullyQualifiedName != null && info.FullyQualifiedName.Contains("PurityProj.Foo");
            });
            var docs = store.GetDocumentVersionIdsByPath(snap2);
            // Pick a doc that exists
            docPath = docs.Keys.First(k => k.Contains("Models.cs"));
            // Prefer forward slash form
            docPath = docPath.Replace("\\", "/");
        }

        var outputDir = Path.GetDirectoryName(DbPath)!;

        var stdoutLines = new List<string>();
        var stdoutLock = new object();

        var server = McpServeProcess.Start(
            LurpTool.Argv("--mode=serve", "--enable-write-tools", $"--output-dir={outputDir}", $"--solution={SolutionPath}"),
            line =>
            {
                lock (stdoutLock)
                    stdoutLines.Add(line);
            });

        try
        {
            var timeout = TimeSpan.FromSeconds(15);

            // Initialize
            var initResp = await server.Client.InitializeAsync("test", timeout);
            Assert.True(initResp.TryGetProperty("result", out _), "initialize must return result");

            // Helper to call tool
            async Task<string> CallTool(string name, object? args)
            {
                var toolParams = new { name = name, arguments = args ?? new { } };
                var resp = await server.Client.SendAsync("tools/call", toolParams, timeout);
                Assert.True(resp.TryGetProperty("result", out var result), $"tools/call {name} must have result");
                if (result.TryGetProperty("isError", out var isErr) && isErr.ValueKind == JsonValueKind.True)
                    throw new InvalidOperationException($"Tool {name} returned isError=true: {result.GetRawText()}");
                return AssertTextOnlyReply(name, result);
            }

            // 1. lurp_search
            {
                var text = await CallTool("lurp_search", new { query = "Foo", type = "all" });
                var facts = McpReplyReader.ReadSearch(text);
                Assert.True(facts.Sources.Length + facts.Symbols.Length > 0, "searching for the fixture's Foo returned nothing");
            }

            // 3. lurp_get_symbol
            {
                var text = await CallTool("lurp_get_symbol", new { symbol = symbolId, view = "summary" });
                Assert.NotEmpty(McpReplyReader.ReadSymbol(text).SnapshotId);
            }

            // 4. lurp_get_symbol file outline and navigation
            {
                var outlineText = await CallTool("lurp_get_symbol", new { file = docPath });
                Assert.NotEmpty(McpReplyReader.ReadOutline(outlineText).Declarations);
                var navigateText = await CallTool("lurp_get_symbol", new { file = docPath, line = 3 });
                var navigate = McpReplyReader.ReadSymbol(navigateText);
                Assert.NotEmpty(navigate.SnapshotId);
                Assert.True(navigate.HasTargetLine);
            }

            // 7. lurp_context
            {
                var text = await CallTool("lurp_context", new { symbol = symbolId });
                var context = McpReplyReader.ReadContext(text);
                Assert.DoesNotContain("estimated_tokens", text, StringComparison.Ordinal);
                Assert.DoesNotContain("estimated_artifact_tokens", text, StringComparison.Ordinal);
                Assert.DoesNotContain("token_estimate", text, StringComparison.Ordinal);
                Assert.True(context.EnvelopeBytes <= context.Budget);
            }

            // 8. lurp_impact
            {
                var text = await CallTool("lurp_impact", new { symbol = symbolId, direction = "downstream", max_depth = 3 });
                _ = McpReplyReader.ReadImpact(text);
            }

            // 9. lurp_diff (from snap1 to snap2)
            {
                var text = await CallTool("lurp_diff", new { from_snapshot = snap1, to_snapshot = snap2 });
                _ = McpReplyReader.ReadDiff(text);
            }

            // 10. lurp_status
            {
                var text = await CallTool("lurp_status", new { detail = true });
                var status = McpReplyReader.ReadStatus(text);
                Assert.NotEmpty(status.SnapshotId!);
                Assert.NotNull(status.FreshnessDetail);
            }

            // Prepare file change for lurp_index incremental
            WriteFile("PurityProj", "Extra.cs", """
                namespace PurityProj {
                    public class Extra {
                        public void ExtraMethod() {}
                        public void AddedInSecond() {}
                        public void AddedForIndex() {}
                    }
                }
                """);

            // 13. lurp_index incremental through to completion
            string? newSnapshotId = null;
            string operationId;
            {
                var text = await CallTool("lurp_index", new { strategy = "incremental" });
                var index = McpReplyReader.ReadIndex(text);
                Assert.False(string.IsNullOrEmpty(index.OperationId));
                Assert.Equal("running", index.Status);
                operationId = index.OperationId;
            }

            // Poll for completion (up to 60s)
            var pollTimeout = TimeSpan.FromSeconds(60);
            var pollStart = DateTime.UtcNow;
            while (DateTime.UtcNow - pollStart < pollTimeout)
            {
                await Task.Delay(500);
                var text = await CallTool("lurp_index", new { operation_id = operationId });
                var index = McpReplyReader.ReadIndex(text);
                if (index.Status == "completed")
                {
                    newSnapshotId = index.ResultSnapshotId;
                    break;
                }
                else if (index.Status == "failed")
                {
                    throw new InvalidOperationException($"lurp_index failed: {index.Error ?? text}");
                }
                else if (index.Status == "cancelled")
                {
                    throw new InvalidOperationException("lurp_index was cancelled unexpectedly");
                }
            }
            Assert.False(string.IsNullOrEmpty(newSnapshotId), "lurp_index did not complete with new snapshot within timeout");
            Assert.NotEqual(snap2, newSnapshotId);

            {
                var text = await CallTool("lurp_status", new { });
                var status = McpReplyReader.ReadStatus(text);
                Assert.Equal(newSnapshotId, status.SnapshotId);
                Assert.Equal(snap2[..12], status.Transition!.From12);
                Assert.Equal(newSnapshotId![..12], status.Transition.To12);
            }

            server.Close(3000);

            // Final purity assertions
            string[] stdoutCopy;
            lock (stdoutLock) stdoutCopy = stdoutLines.ToArray();
            var stderrCombined = server.Stderr;

            Assert.True(stdoutCopy.Length > 0, $"No stdout captured. stderr: {stderrCombined}");
            foreach (var line in stdoutCopy)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var ex = Record.Exception(() => JsonDocument.Parse(line));
                Assert.True(ex == null, $"Stdout line is not valid JSON (stdout purity violated): {line}\nStderr: {stderrCombined}");
            }

            Assert.Contains("mcp: active snapshot", stderrCombined);
            var stdoutCombined = string.Join("\n", stdoutCopy);
            Assert.DoesNotContain("mcp: active snapshot", stdoutCombined);

            // Stdout purity is already proven by the per-line JsonDocument.Parse above;
            // the following ensures the pinned line is on stderr only, not stdout.
            // Progress text like "Loading solution" is expected inside the JSON result's
            // content[0].text (structured via McpIndexOutputSink) and is not a leak when
            // wrapped in JSON — the leak would be a raw non-JSON line on stdout.
        }
        finally
        {
            server.Dispose();
        }
    }
}
