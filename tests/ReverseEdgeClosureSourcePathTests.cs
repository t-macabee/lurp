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

    private void Execute(string sql, string symbolId) => ExecuteSql(sql, ("@symbolId", symbolId));

    private void ExecuteSql(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        Assert.True(command.ExecuteNonQuery() > 0, sql);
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
        Execute("DELETE FROM edge_sites WHERE edge_id IN (SELECT edge_id FROM edges WHERE source_symbol_id = @symbolId);", caller);
        // The source symbol still has its declaration, in PartA only.
        Assert.Equal([RelativePath("PartA.cs")], Closure());

        Execute("DELETE FROM snapshot_declarations WHERE declaration_id IN (SELECT declaration_id FROM declarations WHERE symbol_id = @symbolId);", caller);
        // The source symbol has no declaration, so both parts of its containing type count.
        Assert.Equal([RelativePath("PartA.cs"), RelativePath("PartB.cs")], Closure());

        ExecuteSql("DELETE FROM snapshot_declarations WHERE snapshot_id = @snapshotId;", ("@snapshotId", snapshot));
        Assert.Empty(Closure());
    }

    [Fact]
    public async Task IncomingEdgeSources_ReturnEveryDistinctSitePathIncludingWeakerGrades()
    {
        var files = new Dictionary<string, string>
        {
            ["Target.cs"] = $"namespace {Project}; public class Target {{ public void Hit() {{ }} }}",
            ["Caller.cs"] = $"namespace {Project}; public class Caller {{ public void Call(Target t) => t.Hit(); }}",
            ["A.cs"] = $"namespace {Project}; public class FileA {{ }}",
            ["B.cs"] = $"namespace {Project}; public class FileB {{ }}",
            ["C.cs"] = $"namespace {Project}; public class FileC {{ }}",
            ["OtherTarget.cs"] = $"namespace {Project}; public class OtherTarget {{ public void Hit() {{ }} }}",
            ["D.cs"] = $"namespace {Project}; public class FileD {{ public void Call(OtherTarget t) => t.Hit(); }}"
        };
        var snapshot = await IndexFullAsync(Project, files);
        var target = ResolveSymbolId(snapshot, $"global::{Project}.Target.Hit");
        var targetType = ResolveSymbolId(snapshot, $"global::{Project}.Target");
        var caller = ResolveSymbolId(snapshot, $"global::{Project}.Caller.Call");
        var pathA = RelativePath("A.cs");
        var pathB = RelativePath("B.cs");
        var pathC = RelativePath("C.cs");

        ExecuteSql(
            "DELETE FROM edges WHERE snapshot_id = @snapshotId AND target_symbol_id IN (@target, @targetType) AND NOT (source_symbol_id = @caller AND target_symbol_id = @target AND kind = 'Calls');",
            ("@snapshotId", snapshot), ("@target", target), ("@targetType", targetType), ("@caller", caller));
        ExecuteSql(
            """
            UPDATE edges
            SET source_document_path = @pathA,
                source_start_line = 0, source_start_column = 0, source_end_line = 0, source_end_column = 0,
                provenance = 'compiler_proved', extractor_version = 'operation-shapes-v3', is_cross_generated = 0
            WHERE source_symbol_id = @caller AND kind = 'Calls';
            """,
            ("@pathA", pathA), ("@caller", caller));
        ExecuteSql(
            """
            UPDATE edge_sites
            SET document_path = @pathA, provenance = 'compiler_proved',
                extractor_version = 'operation-shapes-v3', is_cross_generated = 0,
                start_line = 0, start_column = 0, end_line = 0, end_column = 0
            WHERE edge_id IN (SELECT edge_id FROM edges WHERE source_symbol_id = @caller AND kind = 'Calls');
            """,
            ("@pathA", pathA), ("@caller", caller));
        foreach (var (provenance, version, path, line) in new[]
                 {
                     ("compiler_proved", "operation-shapes-v3", pathA, 1),
                     ("compiler_proved", "operation-shapes-v3", pathB, 0),
                     ("convention", "di-v3", pathC, 0)
                 })
            ExecuteSql(
                """
                INSERT INTO edge_sites (edge_id, provenance, document_path, start_line, start_column, end_line, end_column,
                                        extractor_version, is_cross_generated)
                SELECT edge_id, @provenance, @path, @line, 0, @line, 0, @version, 0
                FROM edges
                WHERE source_symbol_id = @caller AND kind = 'Calls';
                """,
                ("@provenance", provenance), ("@path", path), ("@line", line), ("@version", version), ("@caller", caller));

        using var store = OpenStore(DbPath);
        var pairs = store.GetIncomingEdgeSources(snapshot, [target])
            .OrderBy(pair => pair.SourceDocumentPath, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(
            new[] { pathA, pathB, pathC }.Select(path => (caller, (string?)path)),
            pairs);
        Assert.DoesNotContain(pairs, pair => pair.SourceDocumentPath == RelativePath("D.cs"));

        var projectDocuments = new Dictionary<string, IReadOnlyList<string>>
        {
            [Project] = [.. files.Keys.Select(RelativePath)]
        };
        var closure = new ReverseEdgeClosure(store).FindAffectedDocPaths(snapshot,
            [RelativePath("Target.cs")], projectDocuments, projectDocuments,
            seedConventionScans: false, fallbackRatio: double.PositiveInfinity);
        Assert.False(closure.FellBackToProjectScope);
        Assert.Equal([pathA, pathB, pathC], closure.AffectedPaths.Order(StringComparer.Ordinal));

        ExecuteSql(
            "UPDATE edges SET source_document_path = NULL, source_start_line = NULL, source_start_column = NULL, source_end_line = NULL, source_end_column = NULL WHERE source_symbol_id = @caller AND kind = 'Calls';",
            ("@caller", caller));
        var nullPairs = store.GetIncomingEdgeSources(snapshot, [target])
            .OrderBy(pair => pair.SourceDocumentPath, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(
            new[] { (caller, (string?)null), (caller, (string?)pathA), (caller, (string?)pathB), (caller, (string?)pathC) },
            nullPairs);
        var nullClosure = new ReverseEdgeClosure(store).FindAffectedDocPaths(snapshot,
            [RelativePath("Target.cs")], projectDocuments, projectDocuments,
            seedConventionScans: false, fallbackRatio: double.PositiveInfinity);
        Assert.Equal(
            new[] { RelativePath("Caller.cs"), pathA, pathB, pathC }.Order(StringComparer.Ordinal),
            nullClosure.AffectedPaths.Order(StringComparer.Ordinal));

        ExecuteSql(
            "DELETE FROM edge_sites WHERE edge_id IN (SELECT edge_id FROM edges WHERE source_symbol_id = @caller AND kind = 'Calls');",
            ("@caller", caller));
        ExecuteSql(
            "UPDATE edges SET source_document_path = @pathA, source_start_line = 0, source_start_column = 0, source_end_line = 0, source_end_column = 0 WHERE source_symbol_id = @caller AND kind = 'Calls';",
            ("@pathA", pathA), ("@caller", caller));
        Assert.Equal([(caller, (string?)pathA)], store.GetIncomingEdgeSources(snapshot, [target]));
    }
}
