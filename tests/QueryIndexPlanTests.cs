using Lurp.Storage;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Lurp.Tests;

/// <summary>
///     Pins the lookup keys of the production statements that filter on a column pair that no
///     index served before schema 59: <c>declarations(document_version_id)</c>,
///     <c>edges(snapshot_id, kind)</c> and <c>semantic_changes(to_snapshot_id, symbol_id)</c>.
///     The SQL texts are the stores' own, so a change to a store query fails this test instead
///     of pinning the old text. Each plan must hold with and without planner statistics.
/// </summary>
public sealed class QueryIndexPlanTests : IntegrationTestBase
{
    [Fact]
    public async Task Plans_WithAndWithoutStatistics_SearchByTheFilteredColumns()
    {
        // The declarations spread over many documents, as in a real solution: with one document
        // the planner's statistics say that every declaration has the same document version, and
        // a scan is as cheap as a seek. The chained file gives the edges.
        var files = new Dictionary<string, string>
        {
            ["Probe.cs"] = QueryPlanFixture.ChainedMethodsSource("QueryIndexPlanProbe")
        };
        for (var i = 0; i < DocumentCount; i++)
            files[$"Part{i}.cs"] = PartSource(i);
        CreateProject("QueryIndexPlanProbe", files);
        var snapshotId = await RunFullIndexAsync(DbPath);
        var symbolId = ResolveSymbolId(snapshotId, "global::QueryIndexPlanProbe.Probe.A");
        // An incremental run changes a few documents: one document version is the representative list.
        var documentVersionId = ReadDocumentVersionId(snapshotId, "Part0.cs");

        AssertPlansWithAndWithoutStatistics(connection =>
            AssertPlans(connection, snapshotId, symbolId, JsonSerializer.Serialize(new[] { documentVersionId })));
    }

    private const int DocumentCount = 100;

    private static string PartSource(int index)
    {
        var methods = string.Concat(Enumerable.Range(0, 10).Select(m => $"    internal void M{m}() {{ }}\n"));
        return $"namespace QueryIndexPlanProbe;\n\ninternal class Part{index}\n{{\n{methods}}}\n";
    }

    private static void AssertPlans(SqliteConnection connection, string snapshotId, string symbolId, string documentVersionIdsJson)
    {
        var declarationParameters = new Dictionary<string, object>
        {
            ["@snapshotId"] = snapshotId,
            ["@documentVersionIds"] = documentVersionIdsJson
        };
        var declarationCopyPlan = QueryPlanFixture.Explain(
            connection, DeclarationMaintenanceStore.CopySurvivingDeclarationsSql(),
            new Dictionary<string, object>
            {
                ["@fromSnapshotId"] = snapshotId,
                ["@toSnapshotId"] = snapshotId,
                ["@invalidatedDocumentVersionIds"] = documentVersionIdsJson
            });
        Assert.Contains(declarationCopyPlan, detail => detail.StartsWith("SEARCH sd_link USING", StringComparison.Ordinal));
        Assert.Contains(declarationCopyPlan, detail => detail.StartsWith("SEARCH d USING", StringComparison.Ordinal));
        Assert.DoesNotContain(declarationCopyPlan, detail => detail.StartsWith("SCAN d ", StringComparison.Ordinal));
        AssertSearchesDeclarationsByDocumentVersion(QueryPlanFixture.Explain(
            connection, DeclarationMaintenanceStore.SymbolIdsByDocumentVersionIdsSql(), declarationParameters));

        var containsPlan = QueryPlanFixture.Explain(connection, DeadCandidateStore.ContainsChildrenSql,
            new Dictionary<string, object> { ["@snapshotId"] = snapshotId, ["@kind"] = "Contains" });
        AssertEdgeStepSearchesBySnapshotAndKind(containsPlan);

        var byKindPlan = QueryPlanFixture.Explain(connection, EdgeOperationsStore.EdgesByKindSql,
            new Dictionary<string, object> { ["@snapshotId"] = snapshotId, ["@kind"] = "Calls" });
        AssertEdgeStepSearchesBySnapshotAndKind(byKindPlan);
        // Within one (snapshot_id, kind) key the index keeps rowid order, so ORDER BY edge_id needs no sort.
        Assert.DoesNotContain(byKindPlan, detail => detail.Contains("TEMP B-TREE", StringComparison.Ordinal));

        var conventionPlan = QueryPlanFixture.Explain(connection, DeadCandidateStore.ConventionFactsSql,
            new Dictionary<string, object>
            {
                ["@snapshotId"] = snapshotId,
                ["@mapsTo"] = "MapsTo",
                ["@inherits"] = "Inherits",
                ["@registers"] = "Registers",
                ["@handles"] = "Handles"
            });
        var conventionEdgeSteps = conventionPlan.Where(IsEdgeStep).ToList();
        Assert.Equal(2, conventionEdgeSteps.Count);
        // The convention_edges CTE reads the three kinds by (snapshot_id, kind).
        Assert.Contains(conventionEdgeSteps, detail =>
            detail.StartsWith("SEARCH edges USING", StringComparison.Ordinal) &&
            detail.Contains("(snapshot_id=? AND kind=?)", StringComparison.Ordinal));
        // The recursive Inherits join takes the more selective source-ID lookup, never the
        // snapshot alone.
        Assert.Contains(conventionEdgeSteps, detail =>
            detail.StartsWith("SEARCH e USING", StringComparison.Ordinal) &&
            detail.Contains("(snapshot_id=? AND source_symbol_id=?)", StringComparison.Ordinal));

        var semanticChangePlan = QueryPlanFixture.Explain(connection, SemanticDiffStore.SemanticChangesForSymbolSql,
            new Dictionary<string, object> { ["@toSnapshotId"] = snapshotId, ["@symbolId"] = symbolId });
        Assert.Contains(semanticChangePlan, detail =>
            detail.StartsWith("SEARCH semantic_changes USING", StringComparison.Ordinal) &&
            detail.Contains("(to_snapshot_id=? AND symbol_id=?)", StringComparison.Ordinal));
    }

    private static void AssertSearchesDeclarationsByDocumentVersion(List<string> plan)
    {
        Assert.Contains(plan, detail =>
            detail.StartsWith("SEARCH d USING", StringComparison.Ordinal) &&
            detail.Contains("(document_version_id=?)", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, detail => detail.StartsWith("SCAN d ", StringComparison.Ordinal));
    }

    private static void AssertEdgeStepSearchesBySnapshotAndKind(List<string> plan)
    {
        var edgeStep = Assert.Single(plan, IsEdgeStep);
        Assert.StartsWith("SEARCH edges USING", edgeStep, StringComparison.Ordinal);
        Assert.Contains("(snapshot_id=? AND kind=?)", edgeStep, StringComparison.Ordinal);
    }

    private static bool IsEdgeStep(string detail) =>
        detail.StartsWith("SEARCH edges ", StringComparison.Ordinal) ||
        detail.StartsWith("SCAN edges", StringComparison.Ordinal) ||
        detail.StartsWith("SEARCH e ", StringComparison.Ordinal) ||
        detail.StartsWith("SCAN e ", StringComparison.Ordinal);

    private string ReadDocumentVersionId(string snapshotId, string fileName)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT sd.document_version_id
            FROM snapshot_documents sd
            JOIN document_versions dv ON dv.document_version_id = sd.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            WHERE sd.snapshot_id = @snapshotId AND doc.relative_path LIKE '%' || @fileName;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@fileName", "/" + fileName);
        return Assert.IsType<string>(command.ExecuteScalar());
    }
}
