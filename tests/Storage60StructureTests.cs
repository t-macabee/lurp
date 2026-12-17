using System.Text.Json;
using Lurp.Storage;
using Lurp.Storage.Migrations;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class Storage60StructureTests : IntegrationTestBase
{
    private static readonly string[] RetiredTerms =
    [
        "symbol_target_frameworks", "idx_symbol_tfm_snapshot_tfm",
        "idx_snapshot_timings_step_name", "idx_snapshot_graph_nodes_node_id",
        "idx_diagnostics_project", "idx_annotations_symbol_id",
        "idx_edges_snapshot_target"
    ];

    private static readonly string[] PlanProbeSymbols = ["sym-1"];

    [Fact]
    public void OneRegisteredVersionAndOnlyTheCurrentStorageObjects()
    {
        Assert.Equal(61, MigrationRunner.LatestVersion);
        Assert.Single(MigrationRunner.MigrationVersions, version => version == 61);
        Assert.Equal(Enumerable.Range(1, 61), MigrationRunner.MigrationVersions.Order());

        new MigrationRunner(DbPath).RunMigrations();
        using var connection = TestDatabase.OpenReadOnly(DbPath);

        Assert.Equal(0L, Scalar(connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'symbol_target_frameworks';"));
        foreach (var retired in new[]
                 {
                     "idx_symbol_tfm_snapshot_tfm", "idx_snapshot_timings_step_name",
                     "idx_snapshot_graph_nodes_node_id", "idx_diagnostics_project",
                     "idx_annotations_symbol_id", "idx_edges_snapshot_target"
                 })
            Assert.Equal(0L, Scalar(connection,
                $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = '{retired}';"));

        Assert.Equal(1L, Scalar(connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_annotations_extractor_fact';"));

        Assert.Throws<SqliteException>(() =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM symbol_target_frameworks;";
            command.ExecuteScalar();
        });

        Assert.Equal(0L, Scalar(connection,
            "SELECT COUNT(*) FROM snapshot_symbols WHERE snapshot_id = 'none' AND symbol_id = 'none';"));
        Assert.Equal(0L, Scalar(connection,
            "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = 'none' AND node_id = 'none';"));
    }

    [Fact]
    public void ForcedIndexHintsPrepareAndUseTheIntendedIndexes()
    {
        Storage60PlanTests.CreateSeededDatabase(DbPath, 61);
        using var connection = TestDatabase.Open(DbPath);
        _ = new EdgeOperationsStore(connection);

        var byKindPlan = QueryPlanFixture.Explain(connection, EdgeOperationsStore.EdgesByKindSql,
            new Dictionary<string, object> { ["@snapshotId"] = "s1", ["@kind"] = "Calls" });
        Assert.Contains(byKindPlan, detail =>
            detail.StartsWith("SEARCH edges USING INDEX idx_edges_snapshot_kind (snapshot_id=? AND kind=?)", StringComparison.Ordinal));

        var conventionPlan = QueryPlanFixture.Explain(connection, DeadCandidateStore.ConventionFactsSql,
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1", ["@mapsTo"] = "MapsTo", ["@inherits"] = "Inherits",
                ["@registers"] = "Registers", ["@handles"] = "Handles"
            });
        Assert.Contains(conventionPlan, detail =>
            detail.StartsWith("SEARCH edges USING INDEX idx_edges_snapshot_kind (snapshot_id=? AND kind=?)", StringComparison.Ordinal));
        Assert.Contains(conventionPlan, detail =>
            detail.StartsWith("SEARCH e USING", StringComparison.Ordinal) &&
            detail.Contains("(snapshot_id=? AND source_symbol_id=?)", StringComparison.Ordinal));

        var childrenPlan = QueryPlanFixture.Explain(connection, DeadCandidateStore.ContainsChildrenSql,
            new Dictionary<string, object> { ["@snapshotId"] = "s1", ["@kind"] = "Contains" });
        Assert.Contains(childrenPlan, detail =>
            detail.StartsWith("SEARCH edges USING INDEX idx_edges_snapshot_kind (snapshot_id=? AND kind=?)", StringComparison.Ordinal));

        var incomingPlan = QueryPlanFixture.Explain(connection, EdgeOperationsStore.IncomingEdgeSourcesSql,
            new Dictionary<string, object>
            {
                ["@snapshotId"] = "s1",
                ["@symbolIds"] = JsonSerializer.Serialize(PlanProbeSymbols)
            });
        Assert.Equal(2, incomingPlan.Count(detail => detail.Contains("idx_edges_target_kind_source", StringComparison.Ordinal)));

        Assert.Throws<SqliteException>(() =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM edges INDEXED BY idx_edges_snapshot_target WHERE snapshot_id = 's1';";
            command.Prepare();
        });
        using (var positive = connection.CreateCommand())
        {
            positive.CommandText = "SELECT * FROM edges INDEXED BY idx_edges_target_kind_source WHERE snapshot_id = 's1';";
            positive.Prepare();
        }
    }

    [Fact]
    public void RetiredNamesInProductionConstants()
    {
        var allTrees = SourceTrees();
        var compilation = BuildCompilation(allTrees);
        var productionTrees = allTrees.Where(tree =>
            !tree.Path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        Assert.Empty(FindRetiredStrings(productionTrees, compilation));

        var synthetic = CSharpSyntaxTree.ParseText("""
            namespace Synthetic;
            public static class Names
            {
                public const string A = "symbol_target_" + "frameworks";
                public const string B = $"{"idx_edges_snapshot"}_target";
            }
            """, path: "Synthetic.cs");
        var syntheticCompilation = BuildCompilation(allTrees.Append((synthetic.FilePath, synthetic)));
        var syntheticHits = FindRetiredStrings([(synthetic.FilePath, synthetic)], syntheticCompilation);
        Assert.Equal(2, syntheticHits.Count);

        var migrationTrees = allTrees.Where(tree =>
            tree.Path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var migrationHits = FindRetiredStrings(migrationTrees, compilation);
        Assert.Contains(migrationHits, hit => hit.Contains("symbol_target_frameworks", StringComparison.Ordinal));
        Assert.Contains(migrationHits, hit => hit.Contains("idx_edges_snapshot_target", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveStatementsNeverNameRetiredObjects()
    {
        Step3ScaleFixture.Create(this);
        using var store = OpenStore(DbPath);
        var connection = WriteObserver.GetStoreConnection(store);
        using var trace = new StatementTrace(connection);
        trace.Start();

        var sink = new CapturingOutputSink();
        var fullSnapshot = await IndexRunner.RunAsync(store, SolutionPath, [], "full", false, sink, false, false, CancellationToken.None);
        Step3ScaleFixture.EditV2(this);
        var incrementalSnapshot = await IndexRunner.RunAsync(store, SolutionPath, [], "incremental", false, sink, false, false, CancellationToken.None);
        Assert.NotEqual(fullSnapshot, incrementalSnapshot);

        store.DeleteSnapshotData(fullSnapshot);
        Assert.Null(store.LoadSnapshot(fullSnapshot));

        var latest = store.LoadLatestSnapshot() ?? throw new InvalidOperationException("No snapshot after incremental index.");
        const string stagingId = "staging-promotion";
        store.SaveSnapshot(MakeSnapshot(stagingId, latest.WorkspaceId, latest.GitRoot, latest.SolutionPath, DateTime.UtcNow.AddHours(1)));
        store.PromoteAndCompleteIndex(stagingId, incrementalSnapshot, CancellationToken.None);
        Assert.Null(store.LoadSnapshot(stagingId));
        Assert.NotNull(store.LoadSnapshot(incrementalSnapshot));
        Assert.Equal(SnapshotStatusValues.Complete, store.GetSnapshotStatus(incrementalSnapshot, latest.WorkspaceId));

        var incomplete = MakeSnapshot("incomplete-probe", latest.WorkspaceId, latest.GitRoot, latest.SolutionPath, DateTime.UtcNow.AddHours(2));
        store.SaveSnapshot(incomplete);
        store.DeleteIncompleteSnapshots();
        Assert.Null(store.LoadSnapshot("incomplete-probe"));

        var pruneOld = MakeSnapshot("prune-old", latest.WorkspaceId, latest.GitRoot, latest.SolutionPath, DateTime.UtcNow.AddDays(-1));
        store.SaveSnapshot(pruneOld);
        store.MarkSnapshotComplete(pruneOld.SnapshotId);
        store.PruneOldSnapshots(1);
        Assert.Null(store.LoadSnapshot("prune-old"));
        Assert.NotNull(store.LoadSnapshot(incrementalSnapshot));

        var statements = trace.Statements.ToList();
        Assert.DoesNotContain(statements, sql => RetiredTerms.Any(term => sql.Contains(term, StringComparison.Ordinal)));
        Assert.Contains(statements, sql => sql.Contains("snapshot_symbols", StringComparison.Ordinal));
        Assert.Contains(statements, sql => sql.Contains("snapshot_graph_nodes", StringComparison.Ordinal));
        Assert.Contains(statements, sql => sql.StartsWith("DELETE FROM snapshots", StringComparison.Ordinal));

        trace.Clear();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT 1 AS symbol_target_frameworks;";
            command.ExecuteScalar();
        }
        Assert.Contains(trace.Statements, sql => RetiredTerms.Any(term => sql.Contains(term, StringComparison.Ordinal)));
    }

    private static List<(string Path, SyntaxTree Tree)> SourceTrees()
    {
        var root = TestRepoRoot.Find();
        return Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Append(Path.Combine(root, "scripts", "parity", "shared", "SnapshotComparison.cs"))
            .Select(path => (Path: path, Tree: CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path)))
            .ToList();
    }

    private static CSharpCompilation BuildCompilation(IEnumerable<(string Path, SyntaxTree Tree)> trees)
    {
        var references = new List<MetadataReference>();
        var trusted = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (!string.IsNullOrEmpty(trusted))
            references.AddRange(trusted.Split(Path.PathSeparator).Where(File.Exists)
                .Select(static path => MetadataReference.CreateFromFile(path)));
        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")
                     .Where(static path => !Path.GetFileName(path).StartsWith("Lurp.Tests", StringComparison.Ordinal)))
            references.Add(MetadataReference.CreateFromFile(path));
        references.Add(MetadataReference.CreateFromFile(typeof(SqliteIndexStore).Assembly.Location));
        var lurpAssembly = Path.Combine(Path.GetDirectoryName(typeof(SqliteIndexStore).Assembly.Location)!, "Lurp.dll");
        if (File.Exists(lurpAssembly))
            references.Add(MetadataReference.CreateFromFile(lurpAssembly));
        var globalUsings = CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.Globalization;
            global using System.IO;
            global using System.Linq;
            global using System.Reflection;
            global using System.Text;
            global using System.Text.Json;
            global using System.Threading;
            global using System.Threading.Tasks;
            global using Lurp.Adapters;
            global using Lurp.Helpers;
            global using Lurp.Mcp;
            global using Lurp.Shared;
            global using Lurp.Storage;
            global using Lurp.Workspace;
            """);
        return CSharpCompilation.Create("Lurp.Storage60Structure",
            trees.Select(static tree => tree.Tree).Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static List<string> FindRetiredStrings(IEnumerable<(string Path, SyntaxTree Tree)> trees, CSharpCompilation compilation)
    {
        var hits = new List<string>();
        foreach (var (path, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                string? value = null;
                if (node is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
                    value = literal.Token.Value as string;
                else if (node is InterpolatedStringTextSyntax text)
                    value = text.TextToken.ValueText;
                else if (node is ExpressionSyntax expression)
                {
                    var constant = model.GetConstantValue(expression);
                    if (constant.HasValue && constant.Value is string constantValue)
                        value = constantValue;
                }
                if (value is null)
                    continue;
                foreach (var term in RetiredTerms)
                    if (value.Contains(term, StringComparison.Ordinal))
                        hits.Add($"{Path.GetFileName(path)}: {term}");
            }
        }
        return hits;
    }

    private static SnapshotRow MakeSnapshot(string id, string workspaceId, string gitRoot, string solutionPath, DateTime createdAtUtc)
    {
        return new SnapshotRow
        {
            SnapshotId = id,
            WorkspaceId = workspaceId,
            GitRoot = gitRoot,
            SolutionPath = solutionPath,
            SdkVersion = "10.0.100",
            CompilerVersion = "4.0",
            CreatedAtUtc = createdAtUtc,
            DatabaseSchemaVersion = MigrationRunner.LatestVersion,
            OutputSchemaVersion = VersionConstants.OutputSchemaVersion,
            ExtractorVersion = VersionConstants.ExtractorVersion,
            ToolVersion = VersionConstants.ToolVersion,
            PreviousSnapshotId = null,
            Projects = [],
            Documents = [],
            SkippedAdapters = []
        };
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
