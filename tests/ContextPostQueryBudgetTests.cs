using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lurp.Mcp;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Tests.Mcp;

namespace Lurp.Tests;

public sealed class ContextPostQueryBudgetTests : IntegrationTestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private async Task<McpServeProcess> StartAsync()
    {
        var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--solution={SolutionPath}", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("context-post-query-budget", Timeout);
        return server;
    }

    private static async Task<JsonElement> SendAsync(McpServeProcess server, string tool, object arguments) =>
        (await server.Client.SendAsync("tools/call", new { name = tool, arguments }, Timeout)).Clone();

    private static bool IsSuccess(JsonElement response)
    {
        if (response.TryGetProperty("error", out _))
            return false;
        var result = response.GetProperty("result");
        return !(result.TryGetProperty("isError", out var isError) && isError.GetBoolean());
    }

    private static JsonElement Result(JsonElement response)
    {
        Assert.True(IsSuccess(response), response.GetRawText());
        return response.GetProperty("result");
    }

    private static string ToolError(JsonElement response)
    {
        if (response.TryGetProperty("error", out var error))
            return error.GetProperty("message").GetString()!;
        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean(), response.GetRawText());
        return Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
    }

    private static string CapsuleText(JsonElement response) =>
        McpToolText.FromStdioResult(Result(response));

    private static McpReplyReader.ContextFacts Capsule(JsonElement response) =>
        McpReplyReader.ReadContext(CapsuleText(response));

    private static Dictionary<string, object?> ArgumentsOf(McpReplyReader.ContinueFact continuation) =>
        continuation.ToMcpArguments();

    private static int Returned(McpReplyReader.ContextFacts capsule, string name) =>
        capsule.Sections.TryGetValue(name, out var section) ? section.Returned : 0;

    private static async Task<List<string>> WalkQueryAsync(McpServeProcess server, Dictionary<string, object?> arguments)
    {
        var ids = new List<string>();
        var current = new Dictionary<string, object?>(arguments);
        while (true)
        {
            var text = McpToolText.FromStdioResult(Result(await SendAsync(server, "lurp_query", current)));
            var facts = McpReplyReader.ReadQuery(text);
            ids.AddRange(facts.Rows!.Select(static row => row.SymbolId));
            if (facts.Page.NextCursor == null)
                return ids;
            current["cursor"] = facts.Page.NextCursor;
        }
    }

    [Fact]
    public async Task SurroundingSourceContinueWithMatchesQuery()
    {
        var methods = string.Join('\n', Enumerable.Range(0, 40).Select(i => $"    public void M{i:D2}() {{ }}"));
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = $$"""
                namespace Core;
                public class Many
                {
                {{methods}}
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Many.M20");
        using var server = await StartAsync();
        var capsule = Capsule(await SendAsync(server, "lurp_context",
            new { symbol = anchor, sections = "all", content_budget = 2500, max_bytes = 40_000 }));
        var section = capsule.Sections["surrounding_source"];
        Assert.Equal(40, section.Total);
        Assert.True(section.Returned < 40);
        var rows = section.Rows.Select(static row => row.SymbolId).ToList();
        var continuation = Assert.Single(section.Continuations);
        var continued = await WalkQueryAsync(server, ArgumentsOf(continuation));
        var union = rows.Concat(continued).ToList();
        Assert.Equal(40, union.Count);
        Assert.Equal(40, union.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(McpReplyReader.CompactId(anchor), union);
    }

    [Fact]
    public async Task DirectCalleesExcludeTestsContinueWithParity()
    {
        var calls = string.Join('\n', Enumerable.Range(0, 30).Select(i => $"        Prod.ProdHelper.P{i:D2}();"));
        var prodMethods = string.Join('\n', Enumerable.Range(0, 30).Select(i =>
            $"    public static void P{i:D2}(int a00 = 0, int a01 = 0, int a02 = 0, int a03 = 0, int a04 = 0, int a05 = 0, int a06 = 0, int a07 = 0) {{ }}"));
        CreateProject("Prod", new Dictionary<string, string>
        {
            ["Prod.cs"] = $$"""
                namespace Prod;
                public static class ProdHelper
                {
                {{prodMethods}}
                }
                """
        });
        CreateProject("Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                namespace Tests;
                public static class TestHelper
                {
                    public static void Work() { }
                }
                """
        }, packageReferences: ["xunit@2.9.3"]);
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = $$"""
                namespace Core;
                public class Target
                {
                    public void Hit()
                    {
                {{calls}}
                    }
                }
                """
        }, projectReferences: ["Prod"]);
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Target.Hit");
        var testWork = ResolveSymbolId(snapshot, "global::Tests.TestHelper.Work");
        SeedBridgeEdges(snapshot, (anchor, testWork, "Calls"));
        using var server = await StartAsync();
        var capsule = Capsule(await SendAsync(server, "lurp_context",
            new { symbol = anchor, sections = "all", content_budget = 4000, max_bytes = 40_000 }));
        var section = capsule.Sections["direct_callees"];
        Assert.Equal(30, section.Total);
        Assert.True(section.Returned is >= 1 and < 30, $"{section.Returned}/{section.Total}");
        var rows = section.Rows.Select(static row => row.SymbolId).ToList();
        Assert.DoesNotContain(rows, static id => id.Contains("Tests.TestHelper", StringComparison.Ordinal));
        var continuation = Assert.Single(section.Continuations);
        Assert.True(continuation.ToMcpArguments().TryGetValue("exclude_tests", out var excludeTests));
        Assert.True(excludeTests is true);
        var continued = await WalkQueryAsync(server, ArgumentsOf(continuation));
        var union = rows.Concat(continued).ToList();
        Assert.Equal(30, union.Count);
        Assert.DoesNotContain(union, static id => id.Contains("Tests.TestHelper", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HubWithManyRelevantTestsKeepsMappedSectionsAndMetadata()
    {
        var testMethods = string.Join('\n', Enumerable.Range(0, 80).Select(i =>
            $"    public void T{i:D2}() {{ var padding = \"{new string('t', 500)}\"; }}"));
        var callers = string.Join('\n', Enumerable.Range(0, 5).Select(i =>
            $"    public static void C{i:D2}(Target t) => t.Hit();"));
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = $$"""
                namespace Core;
                public class Target { public void Hit() { } }
                public class Callers
                {
                {{callers}}
                }
                public class Contract { public void Huge(int p0, int p1, int p2) { } }
                public class Tests
                {
                {{testMethods}}
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Target.Hit");
        var contract = ResolveSymbolId(snapshot, "global::Core.Contract.Huge");
        var testIds = Enumerable.Range(0, 80).Select(i => ResolveSymbolId(snapshot, $"global::Core.Tests.T{i:D2}")).ToList();
        var edges = testIds.Select(id => (anchor, id, "TestedBy")).ToList();
        edges.Add((anchor, contract, "Overrides"));
        SeedBridgeEdges(snapshot, [.. edges]);
        using var server = await StartAsync();
        var capsule = Capsule(await SendAsync(server, "lurp_context",
            new { symbol = anchor, sections = "all", intent = "diagnose", content_budget = 3000, max_bytes = 40_000 }));
        Assert.NotNull(capsule.Topology);
        Assert.NotNull(capsule.Completeness);
        var contracts = capsule.Sections["contracts"];
        Assert.Equal(1, contracts.Total);
        Assert.Equal(1, contracts.Returned);
        Assert.True(Returned(capsule, "direct_callers") > 0);
        Assert.True(capsule.RelevantTestItems.Length < 80);
        Assert.Contains(capsule.OmittedTiers,
            entry => entry.Category == "relevant_tests" && entry.Reason == "budget_exhausted");
    }

    [Fact]
    public async Task HighBudgetFillsPastFiftyRows()
    {
        CreateProject("Hub", new Dictionary<string, string>
        {
            ["Hub.cs"] = BuildHubSource(60)
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Hub.Target.Hit");
        using var server = await StartAsync();
        var capsule = Capsule(await SendAsync(server, "lurp_context",
            new { symbol = anchor, sections = "all", content_budget = 200_000, max_bytes = 200_000 }));
        var callers = capsule.Sections["direct_callers"];
        Assert.Equal(60, callers.Total);
        Assert.Equal(60, callers.Returned);
        Assert.Equal(0, callers.Remaining ?? 0);
        Assert.Empty(callers.Continuations);
        Assert.DoesNotContain(capsule.OmittedTiers, static entry =>
            entry.Category == "direct_callers" && entry.Reason == "summarized");
    }

    [Fact]
    public async Task MinimumBudgetIsConsistentAcrossNeighborBudgets()
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = """
                namespace Core;
                public class Target
                {
                    public void Hit() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Target.Hit");
        using var server = await StartAsync();
        async Task<JsonElement> Call(int budget) =>
            await SendAsync(server, "lurp_context", new { symbol = anchor, content_budget = budget, max_bytes = 50_000 });
        var high = 50_000;
        Assert.True(IsSuccess(await Call(high)));
        var low = 1;
        Assert.False(IsSuccess(await Call(low)));
        while (high - low > 1)
        {
            var mid = low + (high - low) / 2;
            if (IsSuccess(await Call(mid)))
                high = mid;
            else
                low = mid;
        }
        var minimum = high;
        for (var budget = Math.Max(1, minimum - 8); budget < minimum; budget++)
        {
            var response = await Call(budget);
            if (IsSuccess(response))
            {
                Assert.True(budget >= minimum);
                continue;
            }
            var message = ToolError(response);
            var match = Regex.Match(message, @"is (\d+) UTF-8 bytes, over the (\d+)-byte ceiling");
            Assert.True(match.Success, message);
            var mandatory = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            Assert.True(mandatory <= minimum,
                $"budget {budget} reported mandatory {mandatory}, but budget {minimum} succeeded");
        }
    }

    [Fact]
    public async Task SourceCapContinuesAfterShownRows()
    {
        const int fillerBytes = 2_500_000;
        var filler = "// " + new string('x', fillerBytes) + "\n";
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Anchor.cs"] = "namespace Core;\npublic static class Hub { public static void Go() { } }\n"
        });
        CreateProject("BigA", new Dictionary<string, string>
        {
            ["BigA.cs"] = filler + "namespace BigA;\npublic class CallerA\n{\n    public void RunA() => global::Core.Hub.Go();\n}\n"
        }, projectReferences: ["Core"]);
        CreateProject("BigB", new Dictionary<string, string>
        {
            ["BigB.cs"] = filler + "namespace BigB;\npublic class CallerB\n{\n    public void RunB() => global::Core.Hub.Go();\n}\n"
        }, projectReferences: ["Core"]);
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Hub.Go");
        using var server = await StartAsync();
        var capsule = Capsule(await SendAsync(server, "lurp_context",
            new { symbol = anchor, sections = "all", content_budget = 100_000, max_bytes = 400_000 }));
        var section = capsule.Sections["direct_callers"];
        Assert.Equal(2, section.Total);
        Assert.Equal(1, section.Returned);
        Assert.Equal(1, section.Remaining);
        var rows = section.Rows.Select(static row => row.SymbolId).ToList();
        var continuation = Assert.Single(section.Continuations);
        var continued = await WalkQueryAsync(server, ArgumentsOf(continuation));
        Assert.Equal(2, rows.Concat(continued).Distinct(StringComparer.Ordinal).Count());
    }

    private async Task<string> BuildStarvationFixtureAsync()
    {
        var smallCallers = string.Join('\n', Enumerable.Range(0, 5).Select(i =>
            $"    public static void C{i:D2}(Target t) => t.Hit();"));
        var handlers = string.Join('\n', Enumerable.Range(0, 5).Select(i =>
            $"    public static void H{i:D2}() {{ }}"));
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = $$"""
                namespace Core;
                public class Target
                {
                    public void Hit() { }
                }
                public class BigCaller
                {
                    public void Run()
                    {
                        var text = "{{new string('x', 8000)}}"; new Target().Hit();
                    }
                }
                public static class SmallCallers
                {
                {{smallCallers}}
                }
                public static class Handlers
                {
                {{handlers}}
                }
                public class Contract
                {
                    public void Hit() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Target.Hit");
        var contract = ResolveSymbolId(snapshot, "global::Core.Contract.Hit");
        var edges = Enumerable.Range(0, 5)
            .Select(i => (ResolveSymbolId(snapshot, $"global::Core.Handlers.H{i:D2}"), anchor, "Handles"))
            .ToList();
        edges.Add((anchor, contract, "Overrides"));
        SeedBridgeEdges(snapshot, [.. edges]);
        return anchor;
    }

    [Fact]
    public async Task ListWhoseNextRowDoesNotFitClosesAndOthersFill()
    {
        var anchor = await BuildStarvationFixtureAsync();
        using var server = await StartAsync();
        foreach (var budget in new[] { 4000, 6000 })
        {
            var response = await SendAsync(server, "lurp_context",
                new { symbol = anchor, sections = "all", intent = "diagnose", content_budget = budget, max_bytes = 40_000 });
            var text = CapsuleText(response);
            var capsule = McpReplyReader.ReadContext(text);
            var measured = System.Text.Encoding.UTF8.GetByteCount(text);
            Assert.True(measured <= budget, $"budget {budget}: measured {measured} bytes");
            Assert.True(Returned(capsule, "registered_implementations") > 0,
                $"budget {budget}: registered_implementations returned 0");
            Assert.Equal(1, Returned(capsule, "contracts"));
            Assert.Equal(1, Returned(capsule, "surrounding_source"));
            Assert.Equal(0, Returned(capsule, "direct_callers"));
        }
    }

    [Fact]
    public async Task RejectedTrialRestoresFullIncomingPaths()
    {
        const int largeBody = 200_000;
        var smallCallers = string.Join('\n', Enumerable.Range(0, 10).Select(i =>
            $"    public static void C{i:D2}(Target t) => t.Hit();"));
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Core.cs"] = $$"""
                namespace Core;
                public class Target { public void Hit() { } }
                public static class BigCaller
                {
                    public static void Run(Target t)
                    {
                        var text = "{{new string('x', largeBody)}}"; t.Hit();
                    }
                }
                """,
            ["Callers.cs"] = $$"""
                namespace Core;
                public static class SmallCallers
                {
                {{smallCallers}}
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Target.Hit");
        using var server = await StartAsync();
        var scope = "src/Core/Core.cs";
        var high = Capsule(await SendAsync(server, "lurp_context",
            new { symbol = anchor, sections = "all", scope, content_budget = 400_000, max_bytes = 400_000 }));
        var fullPaths = high.IncomingPaths.Length;
        Assert.True(fullPaths > 3, $"expected more than 3 incoming paths, got {fullPaths}");
        Assert.Equal(1, Returned(high, "direct_callers"));
        async Task<bool> HasFullPathsAt(int budget)
        {
            var response = await SendAsync(server, "lurp_context",
                new { symbol = anchor, sections = "all", scope, content_budget = budget, max_bytes = 400_000 });
            if (!IsSuccess(response))
                return false;
            return Capsule(response).IncomingPaths.Length == fullPaths;
        }
        var low = 1;
        var upper = 400_000;
        Assert.False(await HasFullPathsAt(low));
        Assert.True(await HasFullPathsAt(upper));
        while (upper - low > 1)
        {
            var middle = low + ((upper - low) / 2);
            if (await HasFullPathsAt(middle))
                upper = middle;
            else
                low = middle;
        }
        var capsule = Capsule(await SendAsync(server, "lurp_context",
            new { symbol = anchor, sections = "all", scope, content_budget = upper, max_bytes = 400_000 }));
        Assert.Equal(0, Returned(capsule, "direct_callers"));
        Assert.Equal(fullPaths, capsule.IncomingPaths.Length);
        Assert.DoesNotContain(capsule.OmittedTiers, static entry =>
            entry.Category == "incoming_paths" && entry.Reason == "summarized");
    }

    [Fact]
    public async Task CutSectionAlwaysRecordsBudgetExhausted()
    {
        var anchor = await BuildStarvationFixtureAsync();
        var sections = new[] { "contracts", "direct_callees", "direct_callers", "registered_implementations", "surrounding_source" };
        using var server = await StartAsync();
        var checkedAny = false;
        foreach (var budget in new[] { 2500, 4000, 6000 })
        {
            var response = await SendAsync(server, "lurp_context",
                new { symbol = anchor, sections = "all", intent = "diagnose", content_budget = budget, max_bytes = 40_000 });
            if (!IsSuccess(response))
                continue;
            checkedAny = true;
            var capsule = Capsule(response);
            foreach (var name in sections)
            {
                if (!capsule.Sections.TryGetValue(name, out var section) || section.Continuations.Length == 0)
                    continue;
                Assert.Contains(capsule.OmittedTiers, entry =>
                    entry.Category == name && entry.Reason == "budget_exhausted");
            }
        }
        Assert.True(checkedAny);
    }

    private void SeedBridgeEdges(string snapshotId, params (string Source, string Target, string Kind)[] edges)
    {
        using var store = OpenStore(DbPath);
        var records = new List<EdgeRecord>();
        for (var index = 0; index < edges.Length; index++)
        {
            records.Add(new EdgeRecord
            {
                SourceSymbolId = edges[index].Source,
                TargetSymbolId = edges[index].Target,
                Kind = edges[index].Kind,
                Provenance = edges[index].Kind is "Handles" or "RoutesTo" ? "framework_derived" : "compiler_proved",
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = "src/Core/Core.cs",
                SourceStartLine = index + 1,
                SourceStartColumn = 1,
                SourceEndLine = index + 1,
                SourceEndColumn = 5
            });
        }
        store.SaveEdges(snapshotId, records);
    }

    private static string BuildHubSource(int callers)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("namespace Hub;");
        sb.AppendLine("public class Target { public void Hit() { } }");
        sb.AppendLine("public static class Callers {");
        for (var i = 0; i < callers; i++)
            sb.AppendLine(CultureInfo.InvariantCulture, $"    public static void C{i:D4}(Target t) => t.Hit();");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
