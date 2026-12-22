using System.Text.Json;
using Lurp.Handlers;

namespace Lurp.Tests;

public sealed class SearchKindTests : IntegrationTestBase
{
    private async Task IndexKindFixtureAsync()
    {
        CreateProject("KindProj", new Dictionary<string, string>
        {
            ["Calc.cs"] = "namespace KindProj; public static class Calc { public static int Add(int a) => a; }"
        });
        await RunFullIndexAsync(DbPath);
    }

    [Fact]
    public async Task Search_KindIsCaseInsensitive()
    {
        await IndexKindFixtureAsync();
        var stdout = await CliModeRunner.RunAsync("search", [
            $"--output-dir={Path.GetDirectoryName(DbPath)!}",
            "--type=symbol",
            "--query=Add",
            "--kind=method"
        ]);

        using var doc = JsonDocument.Parse(stdout);
        var results = doc.RootElement.GetProperty("results");
        Assert.Equal(1, results.GetArrayLength());
        var item = results[0];
        Assert.Equal("global::KindProj.Calc.Add", item.GetProperty("fully_qualified_name").GetString());
        Assert.Equal("Method", item.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Search_UnknownKind_FailsAndListsTheKinds()
    {
        await IndexKindFixtureAsync();
        var entry = Program.FindMode("search")!;
        var sink = new CapturingOutputSink();
        string[] args =
        [
            $"--output-dir={Path.GetDirectoryName(DbPath)!}",
            "--query=Add",
            "--kind=NamedType"
        ];

        var ex = await Assert.ThrowsAsync<CliExitException>(async () =>
        {
            CliFlagValidation.Validate(entry, args);
            await entry.Handler(args, sink);
        });

        Assert.Equal(1, ex.ExitCode);
        Assert.Equal("ERROR: --kind must be one of: Type, Method, Property, Field, Event, ExternalType (case-insensitive). Got 'NamedType'.", ex.Message);
    }

    private async Task IndexTruncationFixtureAsync()
    {
        var files = new Dictionary<string, string>();
        for (var i = 1; i <= 5; i++)
            files[$"BothSrc{i}.cs"] = SourceOnlyFile($"BothSrc{i}", "Bothflow");
        for (var i = 1; i <= 4; i++)
            files[$"FullSrc{i}.cs"] = SourceOnlyFile($"FullSrc{i}", "Fullflow");
        for (var i = 1; i <= 6; i++)
            files[$"Plain{i}.cs"] = SourceOnlyFile($"Plain{i}", "Srconly");
        files["BothSym.cs"] = SymbolFile("Bothflow", 7);
        files["FullSym.cs"] = SymbolFile("Fullflow", 5);
        files["SymSym.cs"] = SymbolFile("Symonly", 7);
        CreateProject("TruncProj", files);
        await RunFullIndexAsync(DbPath);
    }

    private static string SourceOnlyFile(string className, string term) =>
        $"namespace TruncProj; public static class {className} {{ public static string M() => \"{term}\"; }}";

    private static string SymbolFile(string prefix, int count)
    {
        var types = Enumerable.Range(0, count)
            .Select(i => $"public static class {prefix}{(char)('A' + i)} {{ }}");
        return "namespace TruncProj;\n" + string.Join("\n", types);
    }

    private async Task<JsonDocument> RunSearchAsync(params string[] args)
    {
        var all = new List<string> { $"--output-dir={Path.GetDirectoryName(DbPath)!}" };
        all.AddRange(args);
        var stdout = await CliModeRunner.RunAsync("search", all.ToArray());
        return JsonDocument.Parse(stdout);
    }

    private static int CountOfType(JsonElement root, string type) =>
        root.GetProperty("results").EnumerateArray()
            .Count(r => r.GetProperty("type").GetString() == type);

    private static void AssertTruncated(JsonElement root, bool expected)
    {
        Assert.False(root.TryGetProperty("truncated", out _));
        var page = root.GetProperty("page");
        Assert.Equal(expected ? "limit" : null, page.GetProperty("page_end").GetString());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("next_cursor").ValueKind);
    }

    [Fact]
    public async Task Search_AllBothScopesOverflow_ReportsTruncatedInEveryOutputMode()
    {
        await IndexTruncationFixtureAsync();

        using var doc = await RunSearchAsync("--query=Bothflow", "--type=all", "--limit=5");
        var root = doc.RootElement;
        Assert.Equal(10, root.GetProperty("results").GetArrayLength());
        Assert.Equal(5, CountOfType(root, "source"));
        Assert.Equal(5, CountOfType(root, "symbol"));
        AssertTruncated(root, true);

        var jsonl = await CliModeRunner.RunAsync("search", [
            $"--output-dir={Path.GetDirectoryName(DbPath)!}",
            "--query=Bothflow", "--type=all", "--limit=5", "--output=jsonl"]);
        var lines = jsonl.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        using var metaDoc = JsonDocument.Parse(lines[0]);
        var meta = metaDoc.RootElement.GetProperty("meta");
        Assert.Equal(10, meta.GetProperty("page").GetProperty("returned").GetInt32());
        Assert.Equal("limit", meta.GetProperty("page").GetProperty("page_end").GetString());
        Assert.Equal(JsonValueKind.Null, meta.GetProperty("page").GetProperty("next_cursor").ValueKind);
        Assert.Equal(11, lines.Length);

        var summary = await CliModeRunner.RunAsync("search", [
            $"--output-dir={Path.GetDirectoryName(DbPath)!}",
            "--query=Bothflow", "--type=all", "--limit=5", "--output=summary"]);
        Assert.Contains("-- 10 result(s)", summary);
        Assert.Contains("truncated", summary);
    }

    [Fact]
    public async Task Search_AllTruncated_SignalCases()
    {
        await IndexTruncationFixtureAsync();

        using (var doc = await RunSearchAsync("--query=Srconly", "--type=all", "--limit=5", "--snippet-tokens=1"))
        {
            var root = doc.RootElement;
            Assert.Equal(5, root.GetProperty("results").GetArrayLength());
            Assert.Equal(5, CountOfType(root, "source"));
            Assert.Contains("Srconly", root.GetProperty("results")[0].GetProperty("snippet").GetString());
            AssertTruncated(root, true);
        }

        using (var doc = await RunSearchAsync("--query=Symonly", "--type=all", "--limit=5"))
        {
            var root = doc.RootElement;
            Assert.Equal(6, root.GetProperty("results").GetArrayLength());
            Assert.Equal(1, CountOfType(root, "source"));
            Assert.Equal(5, CountOfType(root, "symbol"));
            AssertTruncated(root, true);
        }

        using (var doc = await RunSearchAsync("--query=Fullflow", "--type=all", "--limit=5"))
        {
            var root = doc.RootElement;
            Assert.Equal(10, root.GetProperty("results").GetArrayLength());
            AssertTruncated(root, false);
        }

        using (var doc = await RunSearchAsync("--query=Absentneedle", "--type=all", "--limit=5"))
        {
            var root = doc.RootElement;
            Assert.Equal(0, root.GetProperty("results").GetArrayLength());
            AssertTruncated(root, false);
        }

        using (var doc = await RunSearchAsync("--query=Symonly", "--type=all", "--limit=5", "--kind=Method"))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("results").GetArrayLength());
            AssertTruncated(root, false);
        }

        using (var doc = await RunSearchAsync("--query=Srconly", "--type=source", "--limit=5"))
        {
            var root = doc.RootElement;
            Assert.Equal(5, root.GetProperty("results").GetArrayLength());
            Assert.False(root.TryGetProperty("truncated", out _));
            Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("next_cursor").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("page_end").ValueKind);
        }

        string cursor;
        var firstPageFqns = new List<string>();
        using (var doc = await RunSearchAsync("--query=Symonly", "--type=symbol", "--limit=5"))
        {
            var root = doc.RootElement;
            Assert.Equal(5, root.GetProperty("results").GetArrayLength());
            Assert.False(root.TryGetProperty("truncated", out _));
            Assert.Equal("limit", root.GetProperty("page").GetProperty("page_end").GetString());
            cursor = root.GetProperty("page").GetProperty("next_cursor").GetString()!;
            Assert.False(string.IsNullOrEmpty(cursor));
            firstPageFqns.AddRange(root.GetProperty("results").EnumerateArray()
                .Select(r => r.GetProperty("fully_qualified_name").GetString()!));
        }

        using (var doc = await RunSearchAsync("--query=Symonly", "--type=symbol", "--limit=5", $"--cursor={cursor}"))
        {
            var root = doc.RootElement;
            Assert.Equal(2, root.GetProperty("results").GetArrayLength());
            Assert.False(root.TryGetProperty("truncated", out _));
            Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("next_cursor").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("page").GetProperty("page_end").ValueKind);
            firstPageFqns.AddRange(root.GetProperty("results").EnumerateArray()
                .Select(r => r.GetProperty("fully_qualified_name").GetString()!));
        }
        Assert.Equal(7, firstPageFqns.Distinct(StringComparer.Ordinal).Count());

        using (var doc = await RunSearchAsync("--query=Bothflow", "--type=all", "--limit=2147483647"))
        {
            var root = doc.RootElement;
            Assert.Equal(13, root.GetProperty("results").GetArrayLength());
            Assert.Equal(6, CountOfType(root, "source"));
            Assert.Equal(7, CountOfType(root, "symbol"));
            AssertTruncated(root, false);
        }
    }
}
