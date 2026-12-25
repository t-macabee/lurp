using System.Globalization;
using System.Text.RegularExpressions;
using Lurp.Handlers;
using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Workspace;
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

    private async Task<(string Snapshot, string Anchor, string Test)> IndexBriefingFixtureAsync()
    {
        CreateProject("CtxProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace CtxProj {
                    public class Contract { public void Bar() { } }
                    public class Foo {
                        public void Bar() { Helper.Run(); }
                        public void Sibling() { }
                    }
                    public static class Helper { public static void Run() { } }
                    public class Caller1 { public void Call(Foo f) => f.Bar(); }
                    public class Caller2 { public void Call(Foo f) => f.Bar(); }
                    public class Caller3 { public void Call(Foo f) => f.Bar(); }
                    public class Tests { public void BarTest() { } }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::CtxProj.Foo.Bar");
        var test = ResolveSymbolId(snapshot, "global::CtxProj.Tests.BarTest");
        var contract = ResolveSymbolId(snapshot, "global::CtxProj.Contract.Bar");
        using var store = OpenStore(DbPath);
        store.SaveEdges(snapshot,
        [
            new EdgeRecord
            {
                SourceSymbolId = anchor,
                TargetSymbolId = test,
                Kind = "TestedBy",
                Provenance = "compiler_proved",
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = "src/CtxProj/Models.cs",
                SourceStartLine = 4,
                SourceStartColumn = 9,
                SourceEndLine = 4,
                SourceEndColumn = 12
            },
            new EdgeRecord
            {
                SourceSymbolId = anchor,
                TargetSymbolId = contract,
                Kind = "Overrides",
                Provenance = "compiler_proved",
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = "src/CtxProj/Models.cs",
                SourceStartLine = 4,
                SourceStartColumn = 9,
                SourceEndLine = 4,
                SourceEndColumn = 12
            }
        ]);
        return (snapshot, anchor, test);
    }

    [Fact]
    public async Task DefaultBriefing_ReturnsCountsAndContinueHints_WithoutDumpingSections()
    {
        await IndexBriefingFixtureAsync();
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            var text = McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo.Bar"));
            var facts = ReadContext(text);
            Assert.Equal(8_000, facts.Budget);
            Assert.False(facts.Truncated);
            Assert.True(facts.EnvelopeBytes <= 8_000);
            Assert.Contains("public void Bar()", facts.AnchorSource, StringComparison.Ordinal);

            var callers = facts.Sections["direct_callers"];
            Assert.Equal(0, callers.Returned);
            Assert.Equal(3, callers.Total);
            Assert.Equal(3, callers.Remaining);
            Assert.Empty(callers.Rows);
            Assert.Empty(callers.Sources);
            var callerContinue = Assert.Single(callers.Continuations);
            Assert.Equal("lurp_query", callerContinue.Tool);
            Assert.False(callerContinue.RawArgs.ContainsKey("cursor"));

            Assert.Equal(0, facts.Sections["contracts"].Returned);
            Assert.Equal(1, facts.Sections["contracts"].Total);
            Assert.Single(facts.Sections["contracts"].Continuations);
            Assert.Equal(0, facts.Sections["direct_callees"].Returned);
            Assert.Equal(1, facts.Sections["direct_callees"].Total);
            Assert.Equal(0, facts.Sections["surrounding_source"].Returned);
            Assert.Equal(2, facts.Sections["surrounding_source"].Total);
            var tests = facts.Sections["relevant_tests"];
            Assert.Equal(0, tests.Returned);
            Assert.Equal(1, tests.Total);
            Assert.Equal(1, tests.Remaining);
            var testContinue = Assert.Single(tests.Continuations);
            Assert.Equal("lurp_context", testContinue.Tool);
            Assert.Equal("relevant_tests", testContinue.RawArgs["sections"]);

            Assert.NotNull(facts.Topology);
            Assert.Equal(3, facts.Topology!.InSymbols);
            Assert.Empty(facts.IncomingPaths);
            Assert.Empty(facts.OutgoingPaths);
            Assert.Empty(facts.LikelyChangeSites);
            Assert.NotNull(facts.Completeness);

            var queryTool = new QueryTool(session);
            var continued = McpReplyReader.ReadQuery(McpToolText.Of(queryTool.LurpQuery(
                symbol: (string?)callerContinue.ToMcpArguments()["symbol"],
                direction: (string?)callerContinue.ToMcpArguments()["direction"],
                relations: (string[]?)callerContinue.ToMcpArguments()["relations"],
                dispatch: (string[]?)callerContinue.ToMcpArguments()["dispatch"],
                evidence: (string?)callerContinue.ToMcpArguments()["evidence"],
                exclude_tests: (bool?)callerContinue.ToMcpArguments().GetValueOrDefault("exclude_tests"))));
            Assert.Equal(3, continued.Rows!.Length);
        }
    }

    [Fact]
    public async Task SectionsParameter_ExpandsOnlyRequestedSections_AndAllExpandsAll()
    {
        await IndexBriefingFixtureAsync();
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            var selectedText = McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo.Bar", sections: "direct_callers,contracts"));
            var selected = ReadContext(selectedText);
            Assert.Equal(16_000, selected.Budget);
            Assert.Equal(3, selected.Sections["direct_callers"].Returned);
            Assert.NotEmpty(selected.Sections["direct_callers"].Rows);
            Assert.NotEmpty(selected.Sections["direct_callers"].Sources);
            Assert.Equal(1, selected.Sections["contracts"].Returned);
            Assert.False(selected.Sections.ContainsKey("direct_callees"));
            Assert.False(selected.Sections.ContainsKey("surrounding_source"));
            Assert.False(selected.Sections.ContainsKey("relevant_tests"));
            Assert.Empty(selected.RelevantTestItems);
            Assert.Null(selected.Topology);
            Assert.Empty(selected.IncomingPaths);
            foreach (var absent in new[] { "direct_callees", "surrounding_source", "relevant_tests" })
                Assert.DoesNotContain(selected.OmittedTiers, entry => entry.Category == absent);

            var mixedText = McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo.Bar", sections: "DIRECT_CALLERS, contracts"));
            Assert.Equal(selectedText, mixedText);

            var all = ReadContext(McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo.Bar", sections: "all")));
            Assert.Equal(1, all.Sections["contracts"].Returned);
            Assert.Equal(1, all.Sections["direct_callees"].Returned);
            Assert.Equal(3, all.Sections["direct_callers"].Returned);
            Assert.Equal(2, all.Sections["surrounding_source"].Returned);
            Assert.Single(all.RelevantTestItems);
            Assert.NotNull(all.Topology);
            Assert.NotEmpty(all.IncomingPaths);
            Assert.NotEmpty(all.LikelyChangeSites);
        }
    }

    [Fact]
    public async Task SectionsParameter_InvalidOrEmpty_ThrowsInvalidParams()
    {
        await IndexBriefingFixtureAsync();
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            var vocabulary = "contracts, direct_callees, direct_callers, registered_implementations, relevant_tests, surrounding_source, paths or all";
            foreach (var invalid in new[] { "", "   ", "," })
            {
                var ex = Assert.Throws<McpProtocolException>(() => tool.LurpContext(symbol: "CtxProj.Foo.Bar", sections: invalid));
                Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
                Assert.Equal($"sections: value must not be empty. Use {vocabulary}.", ex.Message);
            }
            foreach (var (invalid, bad) in new[] { ("bogus", "bogus"), ("direct_callers,unknown", "unknown") })
            {
                var ex = Assert.Throws<McpProtocolException>(() => tool.LurpContext(symbol: "CtxProj.Foo.Bar", sections: invalid));
                Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
                Assert.Equal($"sections: unknown value '{bad}'. Use {vocabulary}.", ex.Message);
            }
        }
    }

    [Fact]
    public async Task SmallContentBudget_MeasuresRenderedCompactText_WithoutFalseJsonMetadataFailure()
    {
        CreateProject("CtxProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace CtxProj {
                    public class Foo {
                        public void Bar(string name) { System.Type.GetType(name); }
                    }
                    public class Caller1 { public void Call(Foo f) => f.Bar("a"); }
                    public class Caller2 { public void Call(Foo f) => f.Bar("b"); }
                    public class Caller3 { public void Call(Foo f) => f.Bar("c"); }
                    public class Caller4 { public void Call(Foo f) => f.Bar("d"); }
                    public class Caller5 { public void Call(Foo f) => f.Bar("e"); }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using (var store = OpenStore(DbPath))
        {
            var anchor = ResolveSymbolId(snapshot, "global::CtxProj.Foo.Bar");
            var jsonCapsule = ContextAssembler.ResolveAndAssemble(store, store,
                new ContextLookup(snapshot, anchor, null, null),
                new ContextAssemblyOptions(ContextIntent.Inspect, 200_000, 3), store, store, store);
            Assert.True(ContextCapsuleJson.Measure(jsonCapsule) > 3_000);
        }
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            foreach (var sections in new string?[] { null, "direct_callers" })
            {
                var text = McpToolText.Of(tool.LurpContext(symbol: "CtxProj.Foo.Bar", sections: sections, content_budget: 2_000));
                var facts = ReadContext(text);
                Assert.True(facts.EnvelopeBytes <= 2_000, $"envelope {facts.EnvelopeBytes} exceeds 2000");
                Assert.Equal(2_000, facts.Budget);
                Assert.Contains("Type.GetType", facts.AnchorSource, StringComparison.Ordinal);
                Assert.NotNull(facts.Completeness);
                Assert.NotEmpty(facts.Uncertainties);
            }
        }
    }

    [Fact]
    public async Task DefaultBriefing_WhenMandatoryMetadataExceedsBudget_ThrowsContentBudgetError()
    {
        var files = Enumerable.Range(0, 180).ToDictionary(
            i => $"HugePartialDeclarationPart{i:D3}.cs",
            i => $"namespace Big;\npublic partial class Huge {{}}\n");
        CreateProject("Big", files);
        await RunFullIndexAsync(DbPath);
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            var ex = Assert.Throws<McpProtocolException>(() => tool.LurpContext(symbol: "Big.Huge"));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            var match = Regex.Match(ex.Message,
                @"^content_budget: the mandatory capsule metadata is (\d+) UTF-8 bytes, over the 8000-byte ceiling\. Raise content_budget\.$");
            Assert.True(match.Success, ex.Message);
            var bytes = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            Assert.True(bytes > 8_000, $"mandatory metadata is {bytes} bytes, expected over 8000");
        }
    }

    [Fact]
    public async Task BudgetCutRelevantTestsSection_DoesNotEmitContinueHint()
    {
        var testName = new string('T', 800);
        CreateProject("CtxProj", new Dictionary<string, string>
        {
            ["Models.cs"] = $$"""
                namespace CtxProj {
                    public class Foo { public void Bar() { } }
                    public class Tests { public void {{testName}}() { new Foo().Bar(); } }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::CtxProj.Foo.Bar");
        var test = ResolveSymbolId(snapshot, $"global::CtxProj.Tests.{testName}");
        using (var store = OpenStore(DbPath))
        {
            store.SaveEdges(snapshot,
            [
                new EdgeRecord
                {
                    SourceSymbolId = anchor,
                    TargetSymbolId = test,
                    Kind = "TestedBy",
                    Provenance = "compiler_proved",
                    ExtractorVersion = "1.0.0",
                    SourceDocumentPath = "src/CtxProj/Models.cs",
                    SourceStartLine = 3,
                    SourceStartColumn = 40,
                    SourceEndLine = 3,
                    SourceEndColumn = 43
                }
            ]);
        }
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            var text = McpToolText.Of(tool.LurpContext(
                symbol: "CtxProj.Foo.Bar", sections: "relevant_tests", content_budget: 1_000));
            var facts = ReadContext(text);
            Assert.Empty(facts.RelevantTestItems);
            Assert.Contains(facts.OmittedTiers, entry => entry.Category == "relevant_tests" && entry.Reason == "budget_exhausted");
            Assert.DoesNotContain("sections=relevant_tests", text, StringComparison.Ordinal);
            Assert.DoesNotContain("relevant_tests (0/", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LargeTypeAnchorBriefing_TrimsAnchorToHalfBudget_PreservesMetadataAndEmitsContinue()
    {
        var methods = string.Join('\n', Enumerable.Range(1, 145).Select(i =>
            $"    public void Step{i:D3}() {{ var text = \"{new string('x', 80)}\"; }}"));
        CreateProject("CtxProj", new Dictionary<string, string>
        {
            ["BigService.cs"] = $$"""
                namespace CtxProj {
                public sealed class BigService {
                {{methods}}
                }
                public class Caller1 { public void Run() { } }
                public class Caller2 { public void Run() { } }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var type = ResolveSymbolId(snapshot, "global::CtxProj.BigService");
        var caller1 = ResolveSymbolId(snapshot, "global::CtxProj.Caller1.Run");
        var caller2 = ResolveSymbolId(snapshot, "global::CtxProj.Caller2.Run");
        using (var store = OpenStore(DbPath))
        {
            store.SaveEdges(snapshot,
            [
                new EdgeRecord
                {
                    SourceSymbolId = caller1, TargetSymbolId = type, Kind = "Calls", Provenance = "compiler_proved",
                    ExtractorVersion = "1.0.0", SourceDocumentPath = "src/CtxProj/BigService.cs",
                    SourceStartLine = 149, SourceStartColumn = 9, SourceEndLine = 149, SourceEndColumn = 12
                },
                new EdgeRecord
                {
                    SourceSymbolId = caller2, TargetSymbolId = type, Kind = "Calls", Provenance = "compiler_proved",
                    ExtractorVersion = "1.0.0", SourceDocumentPath = "src/CtxProj/BigService.cs",
                    SourceStartLine = 150, SourceStartColumn = 9, SourceEndLine = 150, SourceEndColumn = 12
                }
            ]);
        }
        var (session, tool) = CreateSessionTool();
        await using (session)
        {
            var facts = ReadContext(McpToolText.Of(tool.LurpContext(symbol: "CtxProj.BigService")));
            Assert.True(facts.EnvelopeBytes <= 8_000, $"envelope {facts.EnvelopeBytes} exceeds 8000");
            Assert.True(facts.Truncated);
            Assert.Contains(facts.OmittedTiers, entry => entry.Category == "anchor" && entry.Reason == "summarized");
            Assert.EndsWith("// … source truncated by byte budget …", facts.AnchorSource, StringComparison.Ordinal);
            Assert.NotNull(facts.AnchorContinue);
            Assert.Equal("lurp_get_symbol", facts.AnchorContinue!.Tool);
            Assert.Equal("src/CtxProj/BigService.cs", facts.AnchorContinue.RawArgs["file"]);
            var startLine = int.Parse(facts.AnchorContinue.RawArgs["start_line"], CultureInfo.InvariantCulture);
            Assert.True(startLine > 1);
            Assert.NotNull(facts.Completeness);
            Assert.NotNull(facts.Topology);
            Assert.Equal(2, facts.Sections["direct_callers"].Total);

            var symbolTool = new GetSymbolTool(session);
            var args = facts.AnchorContinue.ToMcpArguments();
            var rest = McpToolText.Of(symbolTool.LurpGetSymbol(
                file: (string?)args["file"],
                start_line: (int?)args["start_line"],
                end_line: (int?)args.GetValueOrDefault("end_line")));
            Assert.Contains("Step145", rest, StringComparison.Ordinal);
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
