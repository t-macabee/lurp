using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

/// <summary>
///     How the reverse-edge closure finds the document of an incoming edge: the stored source
///     document path, else the declaration paths of the source symbol, else those of its
///     containing type. A declaration path counts only when the declaration is one that
///     <c>GetDeclarationLocations</c> maps to a location with <c>includeGenerated: false</c>.
///     A fresh index gives every edge a path and every symbol a readable declaration, so each
///     test removes that data with SQL after the index run.
/// </summary>
public sealed class ReverseEdgeClosureSourcePathTests : IntegrationTestBase
{
    private const string Project = "ClosurePaths";

    private static string RelativePath(string fileName) => $"src/{Project}/{fileName}";

    private void Execute(string sql, string symbolId)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@symbolId", symbolId);
        Assert.True(command.ExecuteNonQuery() > 0, $"no row changed for {symbolId}: {sql}");
    }

    [Fact]
    public async Task DeclarationDocumentPaths_KeepOnlyDeclarationsThatMapToALocation()
    {
        const string ofSymbol = "WHERE symbol_id = @symbolId";
        const string ofDocument = "WHERE document_version_id IN (SELECT document_version_id FROM declarations WHERE symbol_id = @symbolId)";
        // One file per case: content and line_starts belong to the whole document version.
        var cases = new (string Name, string? Mutation)[]
        {
            ("Normal", null),
            ("Generated", $"UPDATE declarations SET is_generated = 1 {ofSymbol};"),
            ("NullStart", $"UPDATE declarations SET full_start = NULL {ofSymbol};"),
            ("NullEnd", $"UPDATE declarations SET full_end = NULL {ofSymbol};"),
            ("NullLineStarts", $"UPDATE document_versions SET line_starts = NULL {ofDocument};"),
            ("EmptyLineStarts", $"UPDATE document_versions SET line_starts = '' {ofDocument};"),
            ("NullContent", $"UPDATE document_versions SET content = NULL {ofDocument};")
        };
        var snapshot = await IndexFullAsync(Project, cases.ToDictionary(
            c => $"{c.Name}.cs",
            c => $"namespace {Project}; public class {c.Name} {{ public void M() {{ }} }}"));
        var ids = cases.ToDictionary(c => c.Name, c => ResolveSymbolId(snapshot, $"global::{Project}.{c.Name}.M"));

        using var store = OpenStore(DbPath);
        // Premise: before the mutations every case has a path, so each mutation causes its exclusion.
        Assert.Equal(cases.Length, store.GetDeclarationDocumentPaths(snapshot, ids.Values).Count);

        // The columns allow these values, and a trigger blocks updates, so the test drops it.
        using (var connection = OpenDbConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TRIGGER trg_document_versions_immutable;";
            command.ExecuteNonQuery();
        }

        foreach (var (name, mutation) in cases)
            if (mutation != null)
                Execute(mutation, ids[name]);

        var paths = store.GetDeclarationDocumentPaths(snapshot, ids.Values);

        var only = Assert.Single(paths);
        Assert.Equal(ids["Normal"], only.Key);
        Assert.Equal([RelativePath("Normal.cs")], only.Value);
        Assert.All(cases, c => Assert.Equal(
            store.GetDeclarationLocations(ids[c.Name], snapshot, includeGenerated: false).Select(location => location.DocumentPath),
            paths.GetValueOrDefault(ids[c.Name]) ?? []));
    }

    [Fact]
    public async Task Closure_ResolvesAnEdgeWithNoPath_ByDeclaration_ThenByContainingType()
    {
        var files = new Dictionary<string, string>
        {
            ["Target.cs"] = $"namespace {Project}; public class Target {{ public void Hit() {{ }} }}",
            ["PartA.cs"] = $"namespace {Project}; public partial class Caller {{ public void Call(Target t) => t.Hit(); }}",
            ["PartB.cs"] = $"namespace {Project}; public partial class Caller {{ }}"
        };
        var snapshot = await IndexFullAsync(Project, files);
        var caller = ResolveSymbolId(snapshot, $"global::{Project}.Caller.Call");
        var projectDocuments = new Dictionary<string, IReadOnlyList<string>>
        {
            [Project] = [.. files.Keys.Select(RelativePath)]
        };

        using var store = OpenStore(DbPath);

        // The project-scope fallback is off: it would add every document and hide a lost path.
        List<string> Closure() =>
        [
            .. new ReverseEdgeClosure(store).FindAffectedDocPaths(snapshot,
                    [RelativePath("Target.cs")], projectDocuments, projectDocuments,
                    seedConventionScans: false, fallbackRatio: double.PositiveInfinity)
                .AffectedPaths.Order(StringComparer.Ordinal)
        ];

        Execute("UPDATE edges SET source_document_path = NULL WHERE source_symbol_id = @symbolId;", caller);
        // The source symbol still has its declaration, in PartA only.
        Assert.Equal([RelativePath("PartA.cs")], Closure());

        Execute("DELETE FROM snapshot_declarations WHERE declaration_id IN (SELECT declaration_id FROM declarations WHERE symbol_id = @symbolId);", caller);
        // The source symbol has no declaration, so both parts of its containing type count.
        Assert.Equal([RelativePath("PartA.cs"), RelativePath("PartB.cs")], Closure());
    }
}
