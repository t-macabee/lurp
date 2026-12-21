using Lurp.Storage.Migrations;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace Lurp.Storage;

public class MigrationRunner
{
    internal const int MinimumFactGeneration = 62;

    private readonly string _dbPath;

    public MigrationRunner(string dbPath)
    {
        _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
    }

    public static IReadOnlyList<int> MigrationVersions => [.. GetMigrations().Select(static migration => migration.Version)];

    /// <summary>
    ///     The schema version this build creates and reads: the highest registered migration
    ///     number. It is the one source of the schema version (D105); a new migration moves it.
    /// </summary>
    public static int LatestVersion { get; } = MigrationVersions.Max();

    public void RunMigrations()
    {
        var existingVersion = GetCurrentSchemaVersion();
        if (existingVersion > LatestVersion)
            throw new NewerSchemaException(_dbPath, existingVersion, LatestVersion);

        // Foreign keys are off for the whole run: SQLite ignores the pragma inside a transaction,
        // and a table rebuild fails with them on while child rows still name the old table.
        // The check below replaces the enforcement.
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = false,
            Pooling = false
        }.ConnectionString);
        connection.Open();

        // WAL is a database property, so setting it once here (index start is the
        // only migration entry point) lets readers run concurrently with the writer
        // instead of contending on the rollback journal. busy_timeout keeps a
        // concurrent writer waiting instead of failing with SQLITE_BUSY.
        using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "PRAGMA busy_timeout=30000;";
            setup.ExecuteNonQuery();
        }

        using (var journal = connection.CreateCommand())
        {
            journal.CommandText = "PRAGMA journal_mode=WAL;";
            journal.ExecuteNonQuery();
        }

        var currentVersion = GetCurrentSchemaVersion(connection);
        var migrations = GetMigrations().OrderBy(m => m.Version).ToList();
        var pending = migrations.Where(m => m.Version > currentVersion).ToList();

        if (pending.Count > 0)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                foreach (var migration in pending)
                {
                    migration.Up(connection);
                    UpdateSchemaVersion(connection, migration.Version, migration.GetType().Name, transaction);
                }

                ThrowOnForeignKeyViolation(connection, transaction);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
    }

    public int GetCurrentSchemaVersion()
    {
        // Reading the schema marker must also work when index.db is read-only
        // (e.g. a shared or archived database), so this probe never opens for
        // write. A missing file simply has no schema.
        if (!File.Exists(_dbPath))
            return 0;

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ConnectionString);
        connection.Open();
        using (var timeout = connection.CreateCommand())
        {
            timeout.CommandText = "PRAGMA busy_timeout=30000;";
            timeout.ExecuteNonQuery();
        }

        return GetCurrentSchemaVersion(connection);
    }

    internal static int GetCurrentSchemaVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();

        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='schema_metadata';";
        var tableExists = command.ExecuteScalar();
        if (tableExists == null || tableExists == DBNull.Value)
            return 0;

        command.CommandText = "SELECT version FROM schema_metadata ORDER BY version DESC LIMIT 1;";
        var result = command.ExecuteScalar();
        return result == null || result == DBNull.Value ? 0 : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static void UpdateSchemaVersion(SqliteConnection connection, int version, string migrationId, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                INSERT INTO schema_metadata (version, applied_at_utc, migration_id)
                VALUES (@version, @appliedAtUtc, @migrationId);
                """;
        command.Parameters.AddWithValue("@version", version);
        command.Parameters.AddWithValue("@appliedAtUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@migrationId", migrationId);
        command.ExecuteNonQuery();
    }

    private static void ThrowOnForeignKeyViolation(SqliteConnection connection, SqliteTransaction transaction)
    {
        var violations = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "PRAGMA foreign_key_check;";
            using var reader = command.ExecuteReader();
            while (violations.Count < 5 && reader.Read())
            {
                var rowid = reader.IsDBNull(1) ? "(no rowid)" : reader.GetInt64(1).ToString(CultureInfo.InvariantCulture);
                violations.Add($"{reader.GetString(0)} row {rowid} -> {reader.GetString(2)}");
            }
        }

        if (violations.Count > 0)
            throw new InvalidOperationException("Foreign key check failed after the migrations: " + string.Join("; ", violations));
    }

    private static List<IMigration> GetMigrations()
    {
        return
        [
            new Migration_001_InitialSchema(),
            new Migration_002_AddLineStarts(),
            new Migration_003_SymbolTables(),
            new Migration_004_FtsSearch(),
            new Migration_005_A5OperationalTables(),
            new Migration_006_ExpandEdges(),
            new Migration_007_SemanticChanges(),
            new Migration_008_GeneratedCodeAwareness(),
            new Migration_009_PerSnapshotSymbolData(),
            new Migration_010_AddLastChangedSnapshotId(),
            new Migration_011_SnapshotStatus(),
            new Migration_012_SnapshotTimings(),
            new Migration_013_ClearDefaultProjects(),
            new Migration_014_AddCrossGeneratedFlag(),
            new Migration_015_FixSnapshotStatusDefault(),
            new Migration_016_RecomposeDocumentVersionId(),
            new Migration_017_UniqueEdgeRelations(),
            new Migration_018_AddSkippedAdapters(),
            new Migration_019_SchemaHardening(),
            new Migration_020_EdgeTypeArguments(),
            new Migration_021_GraphNodeMembership(),
            new Migration_022_BindingIncompleteness(),
            new Migration_023_FailedSnapshotState(),
            new Migration_024_FailedSnapshotTombstone(),
            new Migration_025_CallReceiverConstraints(),
            new Migration_026_AnnotationDocumentPath(),
            new Migration_027_ProjectCompilationInputs(),
            new Migration_028_AnnotationDocumentIndex(),
            new Migration_029_AddSnapshotPins(),
            new Migration_030_EdgeSnapshotTargetIndex(),
            new Migration_031_SymbolTargetFrameworks(),
            new Migration_032_ProjectDocumentPaths(),
            new Migration_033_SnapshotMetrics(),
            new Migration_034_ProjectAssemblyName(),
            new Migration_035_DeclarationIndexes(),
            new Migration_036_DropUnusedEdgeIndexes(),
            new Migration_037_DocumentVersionsDocumentIdIndex(),
            new Migration_038_SnapshotDeclarations(),
            new Migration_039_DropWriteOnlyColumns(),
            new Migration_040_EdgeSites(),
            new Migration_041_SnapshotSelectedAt(),
            new Migration_042_SnapshotBuildStrategy(),
            new Migration_043_AnnotationUniqueIndex(),
            new Migration_044_DocumentIsGenerated(),
            new Migration_045_ProjectInternalsVisibleTo(),
            new Migration_046_ProjectFilePath(),
            new Migration_047_SnapshotSymbolBareFqn(),
            new Migration_048_RecomputeLineStarts(),
            new Migration_049_EdgeSitesDocumentIndex(),
            new Migration_050_EdgeSiteEvidence(),
            new Migration_051_MultiTfmDeclarationSpans(),
            new Migration_052_WeightedSymbolFts(),
            new Migration_053_SnapshotBuildInputs(),
            new Migration_054_AnalyzersSkipped(),
            new Migration_055_SnapshotExcludedSymbols(),
            new Migration_056_SnapshotConfigurationHash(),
            new Migration_057_WorkspaceAnnotations(),
            new Migration_058_DocumentOriginAndGeneratedCompleteness(),
            new Migration_059_QueryIndexes(),
            new Migration_060_StorageIndexes(),
            new Migration_061_ExtractionFacts(),
            new Migration_062_FailureSitesAndBoundaryIdentity()
        ];
    }
}
