using System.Globalization;
using System.Text.RegularExpressions;
using Lurp.Storage;
using Lurp.Storage.Migrations;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class AnnotationCursorPlanTests : IDisposable
{
    private const string SnapshotId = "s1";
    private const long LateCursor = 3001;
    private const long ExtractorRawBound = 1500;
    private const long WorkspaceRawBound = 1501;
    private readonly List<string> _paths = [];

    public void Dispose()
    {
        foreach (var path in _paths)
            TestDatabase.Delete(path);
    }

    private string NewPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lurp-annotation-plan-{Guid.NewGuid():N}.db");
        _paths.Add(path);
        return path;
    }

    private static void CreateSeededDatabase(string path, int version)
    {
        Storage60PlanTests.CreateSeededDatabase(path, version);
        using var connection = TestDatabase.Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM annotations;
            DELETE FROM workspace_annotations;

            WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < 2000)
            INSERT INTO annotations (annotation_id, snapshot_id, symbol_id, kind, value, document_path)
            SELECT x, 's' || (1 + (x % 10)),
                   'sym-' || ((x % 1000) + 1), 'kind-' || ((x % 5) + 1),
                   'value-' || x, 'src/doc-' || ((x % 200) + 1) || '.cs'
            FROM n;

            WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < 2000)
            INSERT INTO workspace_annotations (annotation_id, workspace_id, symbol_id, kind, value)
            SELECT x, 'w', 'sym-' || ((x % 1000) + 1), 'kind-' || ((x % 5) + 1), 'value-' || x
            FROM n;
            """;
        command.ExecuteNonQuery();
        SqliteConnection.ClearAllPools();
    }

    private static void ApplyProductStatistics(string path)
    {
        using var store = new SqliteIndexStore(path);
        store.Open();
        store.RefreshPlannerStatistics();
        store.Close();
    }

    private static string CreateFreshNoStats()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lurp-annotation-plan-{Guid.NewGuid():N}.db");
        CreateSeededDatabase(path, 61);
        return path;
    }

    private static AnnotationCursor Cursor(string snapshotId, string fingerprint, long lastId) =>
        new(snapshotId, fingerprint, lastId) { Consumed = 0 };

    private static (string CountSql, string PageSql) CaptureStatements(string path, long? cursorId)
    {
        using var store = new SqliteIndexStore(path);
        store.Open();
        using var trace = new StatementTrace(WriteObserver.GetStoreConnection(store));
        trace.Start();
        AnnotationCursor? cursor = cursorId is null
            ? null
            : Cursor(SnapshotId, AnnotationCursor.ComputeFingerprint(null, null, null), cursorId.Value);
        var page = store.GetAnnotationsPage(SnapshotId, null, null, null, 25, cursor);
        Assert.Equal(2200, page.TotalCount);
        Assert.Equal(2, trace.Statements.Count);
        var countSql = trace.Statements.Single(sql => sql.Contains("SELECT COUNT(*)", StringComparison.Ordinal));
        var pageSql = trace.Statements.Single(sql => sql.Contains("LIMIT", StringComparison.Ordinal));
        return (countSql, pageSql);
    }

    private static bool HasExtractorRawBound(string sql) =>
        Regex.IsMatch(sql,
            @"FROM\s+annotations\s+WHERE\s+snapshot_id\s*=\s*(?:'[^']*'|@[A-Za-z_][A-Za-z0-9_]*)\s+AND\s+annotation_id\s*>\s*(?:-?\d+|@[A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static bool HasWorkspaceRawBound(string sql) =>
        Regex.IsMatch(sql,
            @"WHERE\s+s\.snapshot_id\s*=\s*(?:'[^']*'|@[A-Za-z_][A-Za-z0-9_]*)\s+AND\s+u\.annotation_id\s*>\s*(?:-?\d+|@[A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private static bool HasAnyRawBound(string sql) => HasExtractorRawBound(sql) || HasWorkspaceRawBound(sql);

    private static long RawBound(string sql, bool extractor)
    {
        var pattern = extractor
            ? @"FROM\s+annotations\s+WHERE\s+snapshot_id\s*=\s*'[^']*'\s+AND\s+annotation_id\s*>\s*(-?\d+)"
            : @"WHERE\s+s\.snapshot_id\s*=\s*'[^']*'\s+AND\s+u\.annotation_id\s*>\s*(-?\d+)";
        var match = Regex.Match(sql, pattern, RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.True(match.Success, $"Missing raw bound in {sql}");
        return long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData(0L, 0L, 0L)]
    [InlineData(1L, 0L, 1L)]
    [InlineData(2L, 1L, 1L)]
    [InlineData(11001L, 5500L, 5501L)]
    [InlineData(long.MaxValue, 4611686018427387903L, 4611686018427387904L)]
    public void BoundPageCommand_HasBothRawCursorBounds(long cursorId, long extractorBound, long workspaceBound)
    {
        var path = CreateFreshNoStats();
        var (_, pageSql) = CaptureStatements(path, cursorId);
        Assert.True(HasExtractorRawBound(pageSql), $"Bound page SQL lacks raw extractor bound: {pageSql}");
        Assert.True(HasWorkspaceRawBound(pageSql), $"Bound page SQL lacks raw workspace bound: {pageSql}");
        Assert.Equal(extractorBound, RawBound(pageSql, extractor: true));
        Assert.Equal(workspaceBound, RawBound(pageSql, extractor: false));
        Assert.True(pageSql.Contains("AND annotation_id > ", StringComparison.Ordinal));
    }

    [Fact]
    public void TotalAndFirstAndNegativeCursors_OmitRawBounds()
    {
        var path = CreateFreshNoStats();
        var (countSql, _) = CaptureStatements(path, LateCursor);
        Assert.False(HasAnyRawBound(countSql), $"Total count SQL must not carry cursor bounds: {countSql}");

        var (_, firstPageSql) = CaptureStatements(path, null);
        Assert.False(HasAnyRawBound(firstPageSql), $"First page SQL must not carry bounds: {firstPageSql}");

        var (_, negativeCursorSql) = CaptureStatements(path, -1);
        Assert.False(HasAnyRawBound(negativeCursorSql), $"Negative cursor SQL must not carry raw bounds: {negativeCursorSql}");
        Assert.Contains("annotation_id > -1", negativeCursorSql, StringComparison.Ordinal);
    }

    [Fact]
    public void LateCursorPlans_StartIndexSearchesInThreeStatisticsStates()
    {
        var freshNoStats = NewPath();
        CreateSeededDatabase(freshNoStats, 61);
        Assert.Equal(0L, StatisticsRows(freshNoStats, "idx_annotations_extractor_fact"));

        var freshStats = NewPath();
        CreateSeededDatabase(freshStats, 61);
        ApplyProductStatistics(freshStats);
        Assert.True(StatisticsRows(freshStats, "idx_annotations_extractor_fact") > 0);

        var upgraded = NewPath();
        CreateSeededDatabase(upgraded, 59);
        ApplyProductStatistics(upgraded);
        new MigrationRunner(upgraded).RunMigrations();
        Assert.Equal(0L, StatisticsRows(upgraded, "idx_annotations_extractor_fact"));

        var states = new[]
        {
            ("noStats", freshNoStats, true),
            ("stats", freshStats, true),
            ("upgraded", upgraded, false)
        };
        foreach (var (state, path, expectRange) in states)
        {
            var (_, pageSql) = CaptureStatements(path, LateCursor);
            Assert.True(HasExtractorRawBound(pageSql));
            Assert.True(HasWorkspaceRawBound(pageSql));
            using var connection = TestDatabase.Open(path);
            var (parameterizedSql, parameters) = ParameterizeBoundPageSql(pageSql);
            var plan = QueryPlanFixture.Explain(connection, parameterizedSql, parameters);
            Assert.DoesNotContain(plan, detail => detail.Contains("SCAN annotations", StringComparison.Ordinal));
            Assert.DoesNotContain(plan, detail => detail.Contains("SCAN u", StringComparison.Ordinal));
            Assert.True(plan.Any(detail =>
                    detail.StartsWith("SEARCH annotations USING ", StringComparison.Ordinal)),
                state + ": " + parameterizedSql + " || " + string.Join(" | ", plan));
            if (expectRange)
            {
                Assert.True(plan.Any(detail =>
                        detail.StartsWith("SEARCH annotations USING ", StringComparison.Ordinal) &&
                        (detail.Contains("rowid>", StringComparison.Ordinal) ||
                         detail.Contains("annotation_id>", StringComparison.Ordinal))),
                    state + ": " + parameterizedSql + " || " + string.Join(" | ", plan));
            }
            Assert.True(plan.Any(detail =>
                    detail.StartsWith("SEARCH u USING ", StringComparison.Ordinal) ||
                    detail.StartsWith("SEARCH workspace_annotations USING ", StringComparison.Ordinal)),
                state + ": " + parameterizedSql + " || " + string.Join(" | ", plan));
        }
    }

    private static (string Sql, Dictionary<string, object> Parameters) ParameterizeBoundPageSql(string expandedSql)
    {
        var result = expandedSql;
        var parameters = new Dictionary<string, object>(StringComparer.Ordinal);
        string Replace(string text, string pattern, string placeholder, object value)
        {
            parameters[placeholder] = value;
            return Regex.Replace(text, pattern, placeholder);
        }
        result = result.Replace("'s1'", "@snapshotId", StringComparison.Ordinal);
        parameters["@snapshotId"] = "s1";
        result = Replace(result, @"(?<!\d)\b1500\b", "@lastExtractorAnnotationId", ExtractorRawBound);
        result = Replace(result, @"(?<!\d)\b1501\b", "@lastWorkspaceAnnotationId", WorkspaceRawBound);
        result = Replace(result, @"(?<!\d)\b3001\b", "@lastAnnotationId", LateCursor);
        result = Replace(result, @"(?<!\d)\b26\b", "@limitPlusOne", 26L);
        return (result, parameters);
    }

    private static long StatisticsRows(string path, string indexName)
    {
        using var connection = TestDatabase.Open(path);
        using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'sqlite_stat1';";
            if (Convert.ToInt64(exists.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
                return 0;
        }
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_stat1 WHERE idx = @idx;";
        command.Parameters.AddWithValue("@idx", indexName);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    [Fact]
    public void Bytecode_ComparesRawIdsBeforeProjection_AndFirstPageOmitsBounds()
    {
        var path = CreateFreshNoStats();
        var (_, boundSql) = CaptureStatements(path, LateCursor);
        var (_, firstSql) = CaptureStatements(path, null);
        using var connection = TestDatabase.Open(path);

        var bound = ExplainProgram(connection, boundSql);
        Assert.True(HasPreProjectionRawComparison(bound, ExtractorRawBound, "Multiply"),
            "Extractor raw bound comparison must precede public ID projection in bytecode.");
        Assert.True(HasPreProjectionRawComparison(bound, WorkspaceRawBound, "Subtract"),
            "Workspace raw bound comparison must precede public ID projection in bytecode.");

        var first = ExplainProgram(connection, firstSql);
        Assert.DoesNotContain(first, op => op.Opcode == "Integer" &&
            (Convert.ToInt64(op.P1, CultureInfo.InvariantCulture) == ExtractorRawBound ||
             Convert.ToInt64(op.P1, CultureInfo.InvariantCulture) == WorkspaceRawBound));
    }

    private static (int Address, string Opcode, object? P1, object? P2, object? P3, object? P4, object? P5)[] ExplainProgram(
        SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN " + sql.TrimEnd().TrimEnd(';');
        using var reader = command.ExecuteReader();
        var result = new List<(int, string, object?, object?, object?, object?, object?)>();
        while (reader.Read())
        {
            result.Add((
                reader.GetInt32(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetValue(2),
                reader.IsDBNull(3) ? null : reader.GetValue(3),
                reader.IsDBNull(4) ? null : reader.GetValue(4),
                reader.IsDBNull(5) ? null : reader.GetValue(5),
                reader.IsDBNull(6) ? null : reader.GetValue(6)));
        }
        return [.. result];
    }

    private static bool HasPreProjectionRawComparison(
        (int Address, string Opcode, object? P1, object? P2, object? P3, object? P4, object? P5)[] program,
        long rawValue,
        string projectionOpcode)
    {
        var projectionAddress = program
            .Where(op => op.Opcode == projectionOpcode)
            .Select(op => (int?)op.Address)
            .DefaultIfEmpty(null)
            .First();
        Assert.NotNull(projectionAddress);
        var registers = new HashSet<int>();
        foreach (var op in program)
        {
            if (op.Opcode == "Integer" && op.P1 is not null and not DBNull &&
                Convert.ToInt64(op.P1, CultureInfo.InvariantCulture) == rawValue && op.P2 is not null)
                registers.Add(Convert.ToInt32(op.P2, CultureInfo.InvariantCulture));
        }
        Assert.NotEmpty(registers);
        foreach (var op in program.Where(op => op.Address < projectionAddress!.Value))
        {
            if (op.Opcode is "SeekGT" or "SeekGE" or "IdxGT" or "IdxGE")
            {
                if (op.P3 is null || op.P4 is null)
                    continue;
                var start = Convert.ToInt32(op.P3, CultureInfo.InvariantCulture);
                var count = Convert.ToInt32(op.P4.ToString(), CultureInfo.InvariantCulture);
                for (var register = start; register < start + count; register++)
                    if (registers.Contains(register))
                        return true;
            }
            else if (op.Opcode is "Le" or "Lt" or "Ge" or "Gt" or "Eq" or "Ne")
            {
                if (op.P1 is not null && registers.Contains(Convert.ToInt32(op.P1, CultureInfo.InvariantCulture)))
                    return true;
                if (op.P2 is not null && registers.Contains(Convert.ToInt32(op.P2, CultureInfo.InvariantCulture)))
                    return true;
            }
        }
        return false;
    }

}
