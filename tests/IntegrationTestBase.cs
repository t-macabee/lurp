using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text;

namespace Lurp.Tests;

/// <summary>
///     Pattern A test infrastructure: on-disk MSBuild solution indexed through the
///     full pipeline (IndexRunner full / IncrementalIndexer incremental).
/// </summary>
public abstract class IntegrationTestBase : IDisposable
{
    public string DbPath { get; }
    public string SolutionPath { get; }
    public string TestDir { get; }

    static IntegrationTestBase()
    {
        IntegrationHarness.EnsureMSBuildRegistered();
    }

    protected IntegrationTestBase()
    {
        TestDir = Path.Combine(Path.GetTempPath(), $"lurp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(TestDir);
        SolutionPath = Path.Combine(TestDir, "Test.slnx");
        DbPath = Path.Combine(TestDir, "index.db");
    }

    public void Dispose()
    {
        TestDatabase.DeleteSolutionCache(SolutionPath);
        TestDatabase.DeleteDirectory(TestDir);
        GC.SuppressFinalize(this);
    }

    // Without framework references, the project has no corlib and the workspace is unreadable.
    internal static void WriteUnreadableSolution(string solutionDir) =>
        WriteSolution(solutionDir, "Blind",
            new Dictionary<string, string> { ["Marker.cs"] = "namespace Blind; public class Marker { }" },
            msbuildProperties: new Dictionary<string, string> { ["DisableImplicitFrameworkReferences"] = "true" });

    /// <summary>Writes one .csproj + source files and appends the project to the .slnx.</summary>
    public void CreateProject(
        string projectName,
        IReadOnlyDictionary<string, string> sourceFiles,
        string[]? packageReferences = null,
        string[]? projectReferences = null,
        string[]? frameworkReferences = null,
        IReadOnlyDictionary<string, string>? msbuildProperties = null,
        string? targetFramework = "net10.0",
        IReadOnlyList<string>? metadataReferences = null)
    {
        WriteSolution(TestDir, projectName, sourceFiles,
            packageReferences, projectReferences, frameworkReferences, msbuildProperties, targetFramework,
            metadataReferences);
    }

    /// <summary>
    ///     Writes one .csproj, its source files and the project's folder entry in
    ///     <c>{solutionDir}/Test.slnx</c>. A <paramref name="targetFramework" /> of
    ///     <c>null</c> omits <c>&lt;TargetFramework&gt;</c> entirely, which is the one
    ///     shape MSBuildWorkspace cannot evaluate (and therefore falls back to C# 7.3).
    /// </summary>
    public static void WriteSolution(
        string solutionDir,
        string projectName,
        IReadOnlyDictionary<string, string> sourceFiles,
        string[]? packageReferences = null,
        string[]? projectReferences = null,
        string[]? frameworkReferences = null,
        IReadOnlyDictionary<string, string>? msbuildProperties = null,
        string? targetFramework = "net10.0",
        IReadOnlyList<string>? metadataReferences = null)
    {
        var solutionPath = Path.Combine(solutionDir, "Test.slnx");
        var projDir = Path.Combine(solutionDir, "src", projectName);
        Directory.CreateDirectory(projDir);

        var sb = new StringBuilder();
        sb.AppendLine("""<Project Sdk="Microsoft.NET.Sdk">""");
        sb.AppendLine("  <PropertyGroup>");
        if (targetFramework != null)
            if (targetFramework.Contains(';'))
                sb.AppendLine(CultureInfo.InvariantCulture, $"    <TargetFrameworks>{targetFramework}</TargetFrameworks>");
            else
                sb.AppendLine(CultureInfo.InvariantCulture, $"    <TargetFramework>{targetFramework}</TargetFramework>");
        sb.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
        sb.AppendLine("    <Nullable>enable</Nullable>");
        if (msbuildProperties is { Count: > 0 })
            foreach (var (name, value) in msbuildProperties)
                sb.AppendLine(CultureInfo.InvariantCulture, $"    <{name}>{value}</{name}>");
        sb.AppendLine("  </PropertyGroup>");
        if (packageReferences is { Length: > 0 })
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (var package in packageReferences)
            {
                var (name, version) = SplitPackage(package);
                sb.AppendLine(version == null
                    ? $"    <PackageReference Include=\"{name}\" />"
                    : $"    <PackageReference Include=\"{name}\" Version=\"{version}\" />");
            }

            sb.AppendLine("  </ItemGroup>");
        }

        if (frameworkReferences is { Length: > 0 })
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (var reference in frameworkReferences)
                sb.AppendLine(CultureInfo.InvariantCulture, $"    <FrameworkReference Include=\"{reference}\" />");
            sb.AppendLine("  </ItemGroup>");
        }

        if (projectReferences is { Length: > 0 })
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (var reference in projectReferences)
                sb.AppendLine(CultureInfo.InvariantCulture, $"    <ProjectReference Include=\"..\\{reference}\\{reference}.csproj\" />");
            sb.AppendLine("  </ItemGroup>");
        }

        if (metadataReferences is { Count: > 0 })
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (var reference in metadataReferences)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    <Reference Include=\"{Path.GetFileNameWithoutExtension(reference)}\">");
                sb.AppendLine(CultureInfo.InvariantCulture, $"      <HintPath>{reference}</HintPath>");
                sb.AppendLine("    </Reference>");
            }

            sb.AppendLine("  </ItemGroup>");
        }

        sb.AppendLine("</Project>");
        File.WriteAllText(Path.Combine(projDir, $"{projectName}.csproj"), sb.ToString());

        foreach (var (fileName, content) in sourceFiles)
            File.WriteAllText(Path.Combine(projDir, fileName), content);

        var slnxContent = File.Exists(solutionPath) ? File.ReadAllText(solutionPath) : "<Solution>\n</Solution>";
        slnxContent = slnxContent.Replace("</Solution>",
            $"  <Folder Name=\"/src/{projectName}/\">\n    <Project Path=\"src/{projectName}/{projectName}.csproj\" />\n  </Folder>\n</Solution>");
        File.WriteAllText(solutionPath, slnxContent);
    }

    private static (string Name, string? Version) SplitPackage(string package)
    {
        var at = package.IndexOf('@');
        return at < 0
            ? (package, null)
            : (package[..at], package[(at + 1)..]);
    }

    /// <summary>Overwrites a source file under the project's directory.</summary>
    public void WriteFile(string projectName, string fileName, string content)
    {
        File.WriteAllText(Path.Combine(TestDir, "src", projectName, fileName), content);
    }

    /// <summary>Moves the file's last write time forward so the change detector sees an edit.</summary>
    public static void Touch(string fullPath)
    {
        File.SetLastWriteTimeUtc(fullPath, DateTime.UtcNow.AddSeconds(10));
    }

    /// <summary>Deletes a source file under the project's directory.</summary>
    public void DeleteFile(string projectName, string fileName)
    {
        TestFiles.DeleteFile(Path.Combine(TestDir, "src", projectName, fileName));
    }

    public static SqliteIndexStore OpenStore(string dbPath)
    {
        var store = new SqliteIndexStore(dbPath);
        store.Open();
        store.RunMigrations();
        return store;
    }

    /// <summary>
    ///     Runs <c>dotnet restore</c> on the temp solution so package references
    ///     resolve inside MSBuildWorkspace (which never restores by itself).
    /// </summary>
    public void RestoreSolution() => TestProcess.RestoreSolution(SolutionPath);

    public async Task<string> RunFullIndexAsync(string dbPath, bool skipAnalyzers = false)
    {
        if (File.Exists(dbPath))
            TestFiles.DeleteFile(dbPath);

        return await RunFullIndexNoDeleteAsync(dbPath, skipAnalyzers: skipAnalyzers);
    }

    public async Task<string> IndexFullAsync(string projectName, IReadOnlyDictionary<string, string> sourceFiles)
    {
        CreateProject(projectName, sourceFiles);
        return await RunFullIndexAsync(DbPath);
    }

    /// <summary>
    ///     Runs a full index into an existing database without deleting it first,
    ///     so deterministic-identity reuse detection (a second index over an
    ///     identical workspace writing no new snapshot) can be exercised across
    ///     two full runs. <paramref name="force" /> requests <c>--force</c>
    ///     semantics: re-extract even when the identical snapshot already exists.
    /// </summary>
    public async Task<string> RunFullIndexNoDeleteAsync(string dbPath, bool force = false, bool skipAnalyzers = false)
    {
        using var store = OpenStore(dbPath);

        await IndexRunner.RunAsync(
            store, SolutionPath,
            [], "full",
            false, null, false, force, skipAnalyzers, CancellationToken.None);

        var snapshot = store.LoadLatestSnapshot()
                       ?? throw new InvalidOperationException($"No snapshot found in {dbPath} after full index.");
        return snapshot.SnapshotId;
    }

    public async Task<(string SnapshotId, string Output)> RunIndexAsync(string? strategy = null, bool force = false, bool skipAnalyzers = false)
    {
        using var store = OpenStore(DbPath);
        var sink = new CapturingOutputSink();
        await IndexRunner.RunAsync(
            store, SolutionPath,
            [], strategy,
            false, sink, false, force, skipAnalyzers, CancellationToken.None);

        var workspaceId = WorkspaceId.Create(TestDir, Path.GetFullPath(SolutionPath)).Value;
        var snapshotId = store.GetSelectedLatestSnapshotId(workspaceId)
                         ?? throw new InvalidOperationException($"No snapshot found in {DbPath} after index.");
        return (snapshotId, sink.Output.ToString());
    }

    public async Task<string> RunIncrementalIndexAsync()
    {
        return (await RunIncrementalIndexWithResultAsync()).NewSnapshotId;
    }

    public async Task<IncrementalIndexer.IncrementalResult> RunIncrementalIndexWithResultAsync()
    {
        using var store = OpenStore(DbPath);

        using var workspace = MSBuildWorkspace.Create(LurpCache.CreateWorkspaceGlobalProperties(SolutionPath));
        var solution = await workspace.OpenSolutionAsync(SolutionPath);
        solution = CompilerDocumentationMode.Apply(solution);
        var workspaceInfo = new WorkspaceInfo(solution, TestDir);

        var previousManifest = store.LoadLatestSnapshot(workspaceInfo.Id.Value)
                               ?? throw new InvalidOperationException(
                                   "No previous snapshot found. Cannot run incremental index.");

        var incrementalIndexer = new IncrementalIndexer(store, []);

        var result = await incrementalIndexer.RunIncrementalAsync(solution, workspaceInfo, previousManifest);

        store.PruneOldSnapshots(3);
        return result;
    }

    /// <summary>Resolves a symbol's snapshot symbol_id by exact FQN match.</summary>
    public string ResolveSymbolId(string snapshotId, string fqn)
    {
        using var store = OpenStore(DbPath);
        try
        {
            foreach (var id in store.GetSymbolIdsInSnapshot(snapshotId))
            {
                var info = store.GetSymbolInfo(id, snapshotId);
                if (info?.FullyQualifiedName == fqn)
                    return id;
            }
        }
        finally
        {
            store.Close();
        }

        throw new InvalidOperationException($"No symbol with FQN '{fqn}' found in snapshot {snapshotId}.");
    }


    internal T Sql<T>(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        var raw = command.ExecuteScalar() ?? throw new InvalidOperationException($"No row for: {sql}");
        return (T)Convert.ChangeType(raw, typeof(T), CultureInfo.InvariantCulture);
    }

    internal List<string> Strings(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        var values = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            values.Add(reader.GetString(0));
        return values;
    }

    internal void InsertSyntheticSymbols(string snapshotId, IReadOnlyList<string> symbolIds, string assemblyIdentity)
    {
        using var connection = OpenDbConnection();
        using var off = connection.CreateCommand();
        off.CommandText = "PRAGMA foreign_keys = OFF;";
        off.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction();
        using var symbols = connection.CreateCommand();
        symbols.Transaction = transaction;
        symbols.CommandText = "INSERT OR IGNORE INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind) VALUES (@id, @doc, @asm, 'Method');";
        var id = symbols.Parameters.Add("@id", SqliteType.Text);
        var doc = symbols.Parameters.Add("@doc", SqliteType.Text);
        symbols.Parameters.AddWithValue("@asm", assemblyIdentity);
        using var links = connection.CreateCommand();
        links.Transaction = transaction;
        links.CommandText = "INSERT OR IGNORE INTO snapshot_symbols (snapshot_id, symbol_id, fqn, metadata_json, bare_fqn) VALUES (@s, @id, @fqn, NULL, @fqn);";
        links.Parameters.AddWithValue("@s", snapshotId);
        var linkId = links.Parameters.Add("@id", SqliteType.Text);
        var fqn = links.Parameters.Add("@fqn", SqliteType.Text);
        foreach (var source in symbolIds.Distinct(StringComparer.Ordinal))
        {
            id.Value = source;
            linkId.Value = source;
            var name = source[..source.IndexOf('|', StringComparison.Ordinal)];
            doc.Value = name;
            fqn.Value = "global::" + name[2..];
            symbols.ExecuteNonQuery();
            links.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal void SeedCalls(string snapshotId, IReadOnlyList<(string Source, string Target)> calls, string assemblyIdentity,
        string kind = "Calls")
    {
        InsertSyntheticSymbols(snapshotId, calls.Select(static call => call.Source).ToList(), assemblyIdentity);
        using var store = OpenStore(DbPath);
        var records = new List<EdgeRecord>(calls.Count);
        for (var index = 0; index < calls.Count; index++)
            records.Add(new EdgeRecord
            {
                SourceSymbolId = calls[index].Source,
                TargetSymbolId = calls[index].Target,
                Kind = kind,
                Provenance = "compiler_proved",
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = "src/Q/Anchor.cs",
                SourceStartLine = index + 1,
                SourceStartColumn = 1,
                SourceEndLine = index + 1,
                SourceEndColumn = 5
            });
        store.SaveEdges(snapshotId, records);
    }

    internal void RefreshPlannerStatistics()
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA analysis_limit=1000; ANALYZE;";
        command.ExecuteNonQuery();
    }

    internal static string SyntheticId(string prefix, int index, string assemblyIdentity) =>
        $"M:Q.{prefix}.S{index.ToString("D5", CultureInfo.InvariantCulture)}|{assemblyIdentity}";

    internal static string AssemblyOf(string symbolId) => symbolId[(symbolId.IndexOf('|', StringComparison.Ordinal) + 1)..];

    /// <summary>Opens a non-pooled connection to the database at <see cref="DbPath" />.</summary>
    public SqliteConnection OpenDbConnection()
    {
        return TestDatabase.Open(DbPath);
    }

    /// <summary>Number of planner statistics rows (sqlite_stat1) in the database at <see cref="DbPath" />.</summary>
    public long CountPlannerStatisticsRows()
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_stat1;";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Number of snapshot_timings rows for the given snapshot and step in the database at <see cref="DbPath" />.</summary>
    public long CountStepRows(string snapshotId, string stepName)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM snapshot_timings WHERE snapshot_id = @snapshotId AND step_name = @stepName;";
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        command.Parameters.AddWithValue("@stepName", stepName);
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Number of snapshot_timings rows for the given step across all snapshots in the database at <see cref="DbPath" />.</summary>
    public long CountStepRowsInDatabase(string stepName)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM snapshot_timings WHERE step_name = @stepName;";
        command.Parameters.AddWithValue("@stepName", stepName);
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    ///     Drops the planner statistics of the database at <see cref="DbPath" />, so the next
    ///     connection plans as on a database indexed before the product wrote statistics.
    /// </summary>
    public void DropPlannerStatistics()
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE sqlite_stat1;";
        command.ExecuteNonQuery();
    }

    /// <summary>Asserts the plans with planner statistics, then again after they are dropped.</summary>
    public void AssertPlansWithAndWithoutStatistics(Action<SqliteConnection> assertPlans)
    {
        Assert.True(CountPlannerStatisticsRows() > 0);
        using (var connection = OpenDbConnection())
        {
            assertPlans(connection);
        }

        DropPlannerStatistics();

        // A new connection reads the schema again, so the planner loads the dropped statistics as absent.
        using var noStatsConnection = OpenDbConnection();
        assertPlans(noStatsConnection);
    }

    /// <summary>All edges of a snapshot matching the given kind/provenance.</summary>
    public List<EdgeRecord> QueryEdges(string snapshotId, string kind, string provenance)
    {
        using var store = OpenStore(DbPath);
        try
        {
            return [.. store.GetEdges(snapshotId)
                .Where(e => e.Kind == kind && e.Provenance == provenance)];
        }
        finally
        {
            store.Close();
        }
    }
}