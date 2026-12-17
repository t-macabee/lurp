using System.Text.Json;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

[Trait("Category", "Slow")]
public sealed class IncrementalConstantFactTests : IntegrationTestBase
{
    [Fact]
    public async Task MetadataRoute()
    {
        CreateProject("Limits", new Dictionary<string, string>
        {
            ["Limits.cs"] = "public class Limits { public const int MaxCount = 20; }",
            ["Derived.cs"] = "public class Derived { public const int Twice = Limits.MaxCount * 2; }",
            ["Other.cs"] = "public class Other { public const int Stable = 7; }"
        });
        var first = await RunFullIndexAsync(DbPath);
        WriteFile("Limits", "Limits.cs", "public class Limits { public const int MaxCount = 25; }");
        var second = await RunIncrementalIndexAsync();
        Assert.NotEqual(first, second);
        WriteFile("Limits", "Limits.cs", "public class Limits { }");
        WriteFile("Limits", "Derived.cs", "public class Derived { public const int Twice = 50; }");
        var third = await RunIncrementalIndexAsync();
        using var store = OpenStore(DbPath);
        string Id(string name) => Assert.Single(store.GetSymbolIdsInSnapshot(first), id => id.StartsWith("F:" + name + "|", StringComparison.Ordinal));
        var limit = Id("Limits.MaxCount");
        var twice = Id("Derived.Twice");
        var stable = Id("Other.Stable");
        Assert.Null(store.GetSymbolInfo(limit, third));
        var changes = new SemanticDiffer(store, store, store).ComputeDiff(first, second).Item1;
        var values = changes.Where(c => c.ChangeType == ChangeType.MetadataChanged).ToArray();
        Assert.Equal(2, values.Length);
        var saved = store.GetSemanticChanges(first, second).Where(c => c.ChangeType == ChangeType.MetadataChanged);
        Assert.Equal(values.Select(c => c.ChangeId).Order(), saved.Select(c => c.ChangeId).Order());
        foreach (var (id, before, after) in new[] { (limit, 20, 25), (twice, 40, 50) })
        {
            var delta = Assert.Single(values, c => c.SymbolId == id);
            var detail = JsonSerializer.Deserialize<JsonElement>(delta.DetailJson!);
            Assert.Equal("constant_value", detail.GetProperty("field").GetString());
            Assert.Equal(before, detail.GetProperty("before").GetInt32());
            Assert.Equal(after, detail.GetProperty("after").GetInt32());
            Assert.Equal(before, Value(id, first));
            Assert.Equal(after, Value(id, second));
        }
        Assert.Equal(50, Value(twice, third));
        foreach (var snapshot in new[] { first, second, third })
            Assert.Equal(7, Value(stable, snapshot));

        int Value(string id, string snapshot) =>
            JsonSerializer.Deserialize<JsonElement>(store.GetSymbolInfo(id, snapshot)!.MetadataJson!)
                .GetProperty("constant_value").GetInt32();
    }

    [Fact]
    public async Task NullAndAbsent()
    {
        CreateProject("Limits", new Dictionary<string, string> { ["A.cs"] = "public class A { public const string Name = null; }" });
        var first = await RunFullIndexAsync(DbPath);
        WriteFile("Limits", "A.cs", "public class A { public const string Name = \"new\"; }");
        var second = await RunIncrementalIndexAsync();
        using var store = OpenStore(DbPath);
        var id = Assert.Single(store.GetSymbolIdsInSnapshot(first), s => s.StartsWith("F:A.Name|", StringComparison.Ordinal));
        var differ = new SemanticDiffer(store, store, store);
        var delta = Assert.Single(differ.ComputeDiff(first, second).Item1, c => c.SymbolId == id && c.ChangeType == ChangeType.MetadataChanged);
        var detail = JsonSerializer.Deserialize<JsonElement>(delta.DetailJson!);
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("before").ValueKind);
        Assert.Equal("new", detail.GetProperty("after").GetString());
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE snapshot_symbols SET metadata_json=json_remove(metadata_json,'$.constant_value') WHERE snapshot_id=$snapshot AND symbol_id=$id";
        command.Parameters.AddWithValue("$snapshot", first);
        command.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, command.ExecuteNonQuery());
        Assert.DoesNotContain(differ.ComputeDiff(first, second).Item1, c => c.ChangeType == ChangeType.MetadataChanged);
    }
}
