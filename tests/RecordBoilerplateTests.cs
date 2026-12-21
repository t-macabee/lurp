using System.Text.Json;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class RecordBoilerplateTests : QueryFixture
{
    private static readonly string[] BoilerplateIds =
    [
        "M:Q.Req.Equals(Q.Req)",
        "M:Q.Req.op_Equality(Q.Req,Q.Req)",
        "M:Q.Req.op_Inequality(Q.Req,Q.Req)",
        "M:Q.Req.{Clone}$"
    ];

    private static Dictionary<string, string> Sources() => new()
    {
        ["Req.cs"] = string.Join('\n',
            "namespace Q;",
            "",
            "public record Req(int Id);",
            ""),
        ["Use.cs"] = string.Join('\n',
            "namespace Q;",
            "",
            "public class Use",
            "{",
            "    public bool Same(Req a, Req b) => a == b;",
            "    public Req Copy(Req a) => a with { Id = 2 };",
            "    public int Read(Req a) => a.Id;",
            "}",
            "")
    };

    private async Task<string> IndexAsync() => await IndexFullAsync(ProjectName, Sources());

    private static HashSet<string> RowSymbolIds(JsonDocument document) =>
        document.RootElement.GetProperty("rows").EnumerateArray()
            .Select(static row => row.GetProperty("symbol").GetProperty("symbol_id").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

    [Fact]
    public async Task StoredBoilerplateIsImplicitlyDeclared()
    {
        var snapshotId = await IndexAsync();
        foreach (var id in BoilerplateIds)
            Assert.Contains("\"is_implicitly_declared\":true", Sql<string>(
                "SELECT metadata_json FROM snapshot_symbols WHERE snapshot_id = @s AND symbol_id LIKE @p || '|%';",
                ("@s", snapshotId), ("@p", id)));
    }

    [Fact]
    public async Task ImpactFromAUsageOmitsSynthesizedMembers()
    {
        var snapshotId = await IndexAsync();

        foreach (var usage in new[] { "M:Q.Use.Copy(Q.Req)", "M:Q.Use.Same(Q.Req,Q.Req)" })
        {
            var anchor = SymbolIdOf(snapshotId, usage);
            using var document = JsonDocument.Parse(await CliModeRunner.RunAsync("impact",
                Args($"--symbol={anchor}", "--direction=downstream", "--max-depth=3")));
            var ids = document.RootElement.GetProperty("symbols").EnumerateArray()
                .Select(static symbol => symbol.GetProperty("symbol_id").GetString()!)
                .Select(static id => id[..id.IndexOf('|')])
                .ToList();

            Assert.Contains("T:Q.Req", ids);
            foreach (var boilerplate in BoilerplateIds)
                Assert.DoesNotContain(boilerplate, ids);
        }
    }

    [Fact]
    public async Task QueryAtAUsageDoesNotListCloneOrEqualityTargets()
    {
        var snapshotId = await IndexAsync();
        var copy = SymbolIdOf(snapshotId, "M:Q.Use.Copy(Q.Req)");
        var same = SymbolIdOf(snapshotId, "M:Q.Use.Same(Q.Req,Q.Req)");

        foreach (var anchor in new[] { copy, same })
        {
            using var document = await QueryJsonAsync($"--symbol={anchor}", "--direction=outgoing");
            var ids = RowSymbolIds(document).Select(static id => id[..id.IndexOf('|')]).ToList();
            foreach (var boilerplate in BoilerplateIds)
                Assert.DoesNotContain(boilerplate, ids);
        }
    }

    [Fact]
    public async Task QueryKeepsRecordPropertyAccessors()
    {
        var snapshotId = await IndexAsync();
        var read = SymbolIdOf(snapshotId, "M:Q.Use.Read(Q.Req)");

        using var document = await QueryJsonAsync($"--symbol={read}", "--direction=outgoing");
        var ids = RowSymbolIds(document).Select(static id => id[..id.IndexOf('|')]).ToList();

        Assert.Contains(ids, static id => id is "P:Q.Req.Id" or "M:Q.Req.get_Id");
    }

    [Fact]
    public async Task AnchoringOnASynthesizedMemberStillWorks()
    {
        var snapshotId = await IndexAsync();
        var equality = SymbolIdOf(snapshotId, "M:Q.Req.op_Equality(Q.Req,Q.Req)");

        using var document = await QueryJsonAsync($"--symbol={equality}", "--direction=incoming");
        var ids = RowSymbolIds(document).Select(static id => id[..id.IndexOf('|')]).ToList();

        Assert.Contains("M:Q.Use.Same(Q.Req,Q.Req)", ids);
    }
}
