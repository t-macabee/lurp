using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;
using ModelContextProtocol;

namespace Lurp.Tests;

public sealed class UnreadableIndexFixture : IntegrationTestBase, IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Foo.cs"] = "namespace P; public class Foo { public void Bar() { Baz(); } public void Baz() { } }"
        });
        await RunFullIndexAsync(DbPath);
        SqliteConnection.ClearAllPools();
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        command.ExecuteNonQuery();
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

public sealed class UnreadableIndexTests(UnreadableIndexFixture fixture) : IntegrationTestBase, IClassFixture<UnreadableIndexFixture>
{
    private const string NotADatabase = "file is not a database";
    private const string Malformed = "database disk image is malformed";

    [Fact]
    public void ReadMode_NotADatabase()
    {
        CopyNotADatabase();
        AssertCliFails(NotADatabase, "--mode=query", "--symbol=P.Foo.Bar");
    }

    [Fact]
    public void ReadMode_Malformed()
    {
        CopyGood();
        Truncate();
        AssertCliFails(Malformed, "--mode=query", "--symbol=P.Foo.Bar");
    }

    [Fact]
    public void ReadMode_CorruptPageAfterSchemaRead()
    {
        CopyGood();
        ZeroPagesOf("snapshot_symbols");
        Assert.Equal(MigrationRunner.LatestVersion, new MigrationRunner(DbPath).GetCurrentSchemaVersion());
        AssertCliFails(Malformed, "--mode=query", "--symbol=P.Foo.Bar");
    }

    [Fact]
    public void Status_NotADatabase()
    {
        CopyNotADatabase();
        AssertCliFails(NotADatabase, "--mode=status");
    }

    [Fact]
    public void Index_NotADatabase()
    {
        CopyNotADatabase();
        AssertCliFails(NotADatabase, "--mode=index", $"--solution={fixture.SolutionPath}");
    }

    [Fact]
    public void PinSnapshot_NotADatabase()
    {
        CopyNotADatabase();
        AssertCliFails(NotADatabase, "--mode=pin-snapshot", "--clear");
    }

    [Fact]
    public void Serve_StartupNotADatabase()
    {
        CopyNotADatabase();
        var stdout = AssertCliFails(NotADatabase, "--mode=serve");
        Assert.Equal(string.Empty, stdout);
    }

    [Fact]
    public async Task Serve_PerCallMalformed()
    {
        CopyGood();
        using var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--output-dir={TestDir}"));
        var timeout = TimeSpan.FromSeconds(30);
        await server.Client.InitializeAsync("test", timeout);
        Truncate();

        var response = await server.Client.SendAsync("tools/call",
            new { name = "lurp_query", arguments = new { symbol = "P.Foo.Bar" } }, timeout);

        var result = response.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal(Message(Malformed), result.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task StatusTool_CorruptPageAfterSchemaRead()
    {
        CopyGood();
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}"], new CapturingOutputSink());
        ZeroPagesOf("binding_incompleteness");

        var exception = await Assert.ThrowsAsync<McpProtocolException>(() =>
            new StatusTool(session).LurpStatus(sections: "completeness"));

        Assert.Equal(Message(Malformed), exception.Message);
    }

    [Fact]
    public async Task Serve_DeletedIndexDb_NamesPathAndFix()
    {
        CopyGood();
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}"], new CapturingOutputSink());
        if (!OperatingSystem.IsWindows())
            await new StatusTool(session).LurpStatus();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            TestFiles.DeleteWhileOpen(DbPath + suffix);

        var status = await Assert.ThrowsAsync<McpProtocolException>(() => new StatusTool(session).LurpStatus());
        var search = Assert.Throws<McpProtocolException>(() => new SearchTool(session).LurpSearch(query: "Foo"));

        var expected = $"Index database not found at {DbPath}. Run 'lurp --mode=index' to rebuild it.";
        Assert.Equal(expected, status.Message);
        Assert.Equal(expected, search.Message);
        Assert.False(File.Exists(DbPath));
    }

    [Fact]
    public async Task RetractAnnotation_DeletedIndexDb_NamesPathAndDoesNotCreateDatabase()
    {
        CopyGood();
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}"], new CapturingOutputSink());
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            TestFiles.DeleteFile(DbPath + suffix);

        var exception = Assert.Throws<McpProtocolException>(() =>
            new RetractAnnotationTool(session).LurpRetractAnnotation(annotation_id: 1));

        Assert.Equal($"Index database not found at {DbPath}. Run 'lurp --mode=index' to rebuild it.", exception.Message);
        Assert.False(File.Exists(DbPath));
    }

    [Fact]
    public async Task Serve_CannotOpenExistingIndexDb_KeepsSqliteMessage()
    {
        CopyGood();
        await using var session = McpSessionContext.Create([$"--output-dir={TestDir}"], new CapturingOutputSink());
        const string message = "SQLite Error 14: 'unable to open database file'.";

        var exception = Assert.Throws<McpProtocolException>(() =>
            session.RunTool<int>(() => throw new SqliteException(message, 14), CancellationToken.None));

        Assert.Equal(message, exception.Message);
    }

    [Fact]
    public async Task IndexTool_NotADatabase()
    {
        CopyGood();
        await using var session = McpSessionContext.Create(
            [$"--output-dir={TestDir}", $"--solution={fixture.SolutionPath}"], new CapturingOutputSink());
        CopyNotADatabase();

        var tool = new IndexTool(session, new McpIndexSessionState());
        using var started = JsonDocument.Parse(McpToolText.Of(tool.LurpIndex()));
        var operationId = started.RootElement.GetProperty("operation_id").GetString()!;
        var root = started.RootElement.Clone();
        var watch = Stopwatch.StartNew();
        while (root.GetProperty("status").GetString() == "running" && watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(50);
            using var poll = JsonDocument.Parse(McpToolText.Of(tool.LurpIndex(operation_id: operationId)));
            root = poll.RootElement.Clone();
        }

        Assert.Equal("failed", root.GetProperty("status").GetString());
        Assert.Equal(Message(NotADatabase), root.GetProperty("error").GetString());
        Assert.DoesNotContain("SQLite Error", root.GetRawText());
    }

    [Fact]
    public async Task Index_CorruptionDuringRun()
    {
        CreateProject("P", new Dictionary<string, string>
        {
            ["Foo.cs"] = "namespace P; public class Foo { public void Bar() { Baz(); } public void Baz() { } }"
        });
        await AssertIndexFailsDuringRunAsync("full");

        await RunFullIndexAsync(DbPath, skipAnalyzers: true);
        WriteFile("P", "Foo.cs", "namespace P; public class Foo { public void Bar() { Baz(); Baz(); } public void Baz() { } public void More() { Bar(); } }");
        Touch(Path.Combine(TestDir, "src", "P", "Foo.cs"));
        var incrementalOutput = await AssertIndexFailsDuringRunAsync("incremental");
        Assert.Contains("Extracting replacement facts for affected projects", incrementalOutput);
    }

    [Theory]
    [InlineData(5, 5, false)]
    [InlineData(11, 267, true)]
    [InlineData(26, 26, true)]
    [InlineData(10, 10, false)]
    public void OnlyCodes11And26AreUnreadable(int code, int extendedCode, bool expected)
    {
        Assert.Equal(expected, IndexDatabaseErrors.IsUnreadable(new SqliteException("x", code, extendedCode)));
    }

    private async Task<string> AssertIndexFailsDuringRunAsync(string strategy)
    {
        var sink = new CapturingOutputSink();
        using var stderr = new StringWriter();
        var faults = 0;
        EdgeOperationsStore.EdgeSaveTestFault.Value = () =>
        {
            faults++;
            throw new SqliteException("SQLite Error 11: 'database disk image is malformed'.", 11);
        };
        int exitCode;
        try
        {
            exitCode = await Program.RunModeAsync(Program.FindMode("index")!,
                ["--mode=index", $"--solution={SolutionPath}", $"--output-dir={TestDir}", $"--strategy={strategy}"], sink, stderr);
        }
        finally
        {
            EdgeOperationsStore.EdgeSaveTestFault.Value = null;
        }

        var allErrors = sink.Stderr + stderr;
        Assert.Equal(1, faults);
        Assert.Equal(1, exitCode);
        Assert.DoesNotContain("SQLite Error", allErrors);
        Assert.Equal(2, allErrors.Split(Message(Malformed)).Length);
        return sink.Stdout;
    }

    private string Message(string reason) =>
        $"Index database at {DbPath} is not readable ({reason}). Delete {DbPath} and run 'lurp --mode=index' to rebuild it.";

    private string AssertCliFails(string reason, params string[] args)
    {
        var argv = LurpTool.Argv([.. args, $"--output-dir={TestDir}"]);
        var (exitCode, stdout, stderr) = TestProcess.Run(argv[0], argv[1..], TimeSpan.FromMinutes(2));
        Assert.Equal("ERROR: " + Message(reason), stderr.Trim());
        Assert.Equal(1, exitCode);
        return stdout;
    }

    private void CopyGood() => File.Copy(fixture.DbPath, DbPath, overwrite: true);

    private void CopyNotADatabase()
    {
        CopyGood();
        using var file = File.OpenWrite(DbPath);
        file.Write(Encoding.ASCII.GetBytes("this is not a databas"));
    }

    private void Truncate()
    {
        using var file = new FileStream(DbPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        file.SetLength(file.Length / 2);
    }

    private void ZeroPagesOf(string table)
    {
        var pageSize = Sql<int>("PRAGMA page_size;");
        var pages = Strings(
            "SELECT CAST(rootpage AS TEXT) FROM sqlite_master WHERE tbl_name = @table AND rootpage > 0;",
            ("@table", table));
        Assert.NotEmpty(pages);
        Assert.DoesNotContain("1", pages);
        Assert.DoesNotContain("2", pages);
        using var file = new FileStream(DbPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        foreach (var page in pages)
        {
            file.Position = (long.Parse(page, System.Globalization.CultureInfo.InvariantCulture) - 1) * pageSize;
            file.Write(new byte[pageSize]);
        }
    }
}
