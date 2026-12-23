using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Shared;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class QuerySummaryTests : QueryFixture
{
    private static Dictionary<string, string> DispatchSources() => new()
    {
        ["Dispatch.cs"] = string.Join('\n',
            "namespace Q;",
            "public interface IGo { void Go(); }",
            "public class A : IGo { public void Go() { } }",
            "public class B : IGo { public void Go() { } }",
            "public class Caller { public void Run(IGo g) => g.Go(); }",
            "")
    };

    private async Task<string> SummaryAsync(params string[] extra) =>
        await CliModeRunner.RunAsync("query",
            [$"--output-dir={TestDir}", "--output=summary", .. extra]);

    [Fact]
    public async Task SummaryReportsPageUnitsAndRemaining()
    {
        var snapshotId = await IndexFullAsync(ProjectName, DispatchSources());
        var anchor = SymbolIdOf(snapshotId, "M:Q.Caller.Run(Q.IGo)");

        using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=outgoing",
            "--relations=Calls", "--limit=500");
        var root = document.RootElement;
        Assert.Equal(3, root.GetProperty("page").GetProperty("returned").GetInt32());
        Assert.Equal(1, root.GetProperty("counts").GetProperty("relationships").GetProperty("shown").GetInt32());

        var all = await SummaryAsync($"--symbol={anchor}", "--direction=outgoing", "--relations=Calls", "--limit=500");
        Assert.Contains("shown: 3 row(s), remaining: 0", all, StringComparison.Ordinal);

        var limited = await SummaryAsync($"--symbol={anchor}", "--direction=outgoing", "--relations=Calls", "--limit=1");
        Assert.Contains("shown: 1 row(s), remaining: 2", limited, StringComparison.Ordinal);

        var grouped = await SummaryAsync($"--symbol={anchor}", "--direction=outgoing", "--relations=Calls",
            "--group-by=dispatch_route", "--limit=1");
        Assert.Contains("shown: 1 group(s), remaining: 1", grouped, StringComparison.Ordinal);
    }

    [Fact]
    public void SummaryPrintsUnknownWhenPageRemainingIsNull()
    {
        var anchor = new QueryAnchor("M:Q.Caller.Run|asm", "Q.Caller.Run", "Method", "Q", null, [], 1);
        var counts = new QueryCounts(
            new QueryCount(10, 0, 3, 0, 7, true),
            new QueryCount(4, 0, 2, 0, 2, true),
            new QueryCount(5, 0, 1, 0, 4, true));
        var response = new QueryResponse(
            "snapshot",
            new { },
            null,
            anchor,
            null,
            new QueryUnresolved(0, 0, 0, true, []),
            [],
            new QueryScan(null, 0, 0, 0),
            counts,
            null,
            [],
            null,
            new PageEnvelope(7, null, null, null, null));
        var method = typeof(QueryHandler).GetMethod("WriteSummary", BindingFlags.Static | BindingFlags.NonPublic)!;
        var sink = new CapturingOutputSink();

        method.Invoke(null, [response, sink]);

        Assert.Contains("shown: 7 row(s), remaining: unknown", sink.Stdout, StringComparison.Ordinal);
    }
}
