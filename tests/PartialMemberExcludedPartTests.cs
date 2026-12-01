using Lurp.Parity.Shared;

namespace Lurp.Tests;

/// <summary>
///     D9, D4: a partial member whose defining part is in a file that the snapshot does not
///     store (an <c>obj/</c> compile item) and whose implementing part is in a stored file.
///     A full index and an incremental index store the same rows, all located in the stored part.
///     Lines and columns are zero-based and come from the source text below.
/// </summary>
public sealed class PartialMemberExcludedPartTests : IntegrationTestBase
{
    private const string Method = "M:Core.C.M(Core.Dep)|";
    private const string TestMethod = "M:Tests.CTests.CallsM|";

    private const string Implementation = """
                                          namespace Core;

                                          public partial class C
                                          {
                                              public partial Result M(Dep d) => Helper();
                                              [System.Text.Json.Serialization.JsonPropertyName("named")]
                                              public partial int Named { get => 1; }
                                              private static Result Helper() => new();
                                          }
                                          """;

    private const string TestImplementation = """
                                              namespace Tests;

                                              public partial class CTests
                                              {
                                                  public partial void CallsM() => new Core.C().M(new Core.Dep());
                                              }
                                              """;

    [Theory]
    [InlineData("Core", "C.cs", "=> new();", "=> new Result();")]
    [InlineData("Tests", "CTests.cs", "=> new Core.C()", "=> _ = new Core.C()")]
    public async Task ExcludedDefiningPart_IncrementalMatchesFull(string project, string file, string before, string after)
    {
        CreateProject("Core", new Dictionary<string, string>
        {
            ["Types.cs"] = "namespace Core; public sealed class Dep { } public sealed class Result { }",
            ["C.cs"] = Implementation
        });
        AddUnstoredPart("Core", "C.Decl.cs", """
                                             namespace Core;

                                             public partial class C
                                             {
                                                 public partial Result M(Dep d);
                                                 public partial int Named { get; }
                                             }
                                             """);
        CreateProject("Tests", new Dictionary<string, string> { ["CTests.cs"] = TestImplementation },
            packageReferences: ["xunit@2.9.3"], projectReferences: ["Core"]);
        AddUnstoredPart("Tests", "CTests.Decl.cs", """
                                                   namespace Tests;

                                                   public partial class CTests
                                                   {
                                                       [Xunit.Fact]
                                                       public partial void CallsM();
                                                   }
                                                   """);
        RestoreSolution();
        var first = await RunFullIndexAsync(DbPath);

        var source = project == "Core" ? Implementation : TestImplementation;
        Assert.Contains(before, source, StringComparison.Ordinal);
        WriteFile(project, file, source.Replace(before, after, StringComparison.Ordinal));
        var incremental = await RunIncrementalIndexAsync();
        var cleanDbPath = Path.Combine(TestDir, "clean.db");
        var full = await RunFullIndexAsync(cleanDbPath);
        Assert.NotEqual(first, incremental);

        Assert.Multiple(
            () => Assert.Equal([], SnapshotComparison.Compare(DbPath, incremental, cleanDbPath, full)),
            () => AssertStoredRows("incremental", DbPath, incremental),
            () => AssertStoredRows("full", cleanDbPath, full));
    }

    [Fact]
    public async Task ExcludedImplementingType_DoesNotContributeDispatchEdges()
    {
        const string baseSource = "namespace Core; public class Base { public int M() => 1; }";
        const string source = "M:Core.IFoo.M|";
        const string target = "M:Core.Base.M|";

        CreateProject("Core", new Dictionary<string, string>
        {
            ["IFoo.cs"] = "namespace Core; public interface IFoo { int M(); }",
            ["Base.cs"] = baseSource
        });
        AddUnstoredPart("Core", "ExcludedDerived.cs", "namespace Core; public class ExcludedDerived : Base, IFoo { }");
        RestoreSolution();
        var first = await RunFullIndexAsync(DbPath);

        WriteFile("Core", "Base.cs", baseSource.Replace("=> 1", "=> 2", StringComparison.Ordinal));
        var incremental = await RunIncrementalIndexAsync();
        var cleanDbPath = Path.Combine(TestDir, "clean.db");
        var full = await RunFullIndexAsync(cleanDbPath);
        Assert.NotEqual(first, incremental);

        Assert.Multiple(
            () => Assert.Equal([], SnapshotComparison.Compare(DbPath, incremental, cleanDbPath, full)),
            () => AssertRows("initial", "dispatch sites", [], Sites(DbPath, first, "MayDispatchTo", source, target, "s.start_line")),
            () => AssertRows("incremental", "dispatch sites", [], Sites(DbPath, incremental, "MayDispatchTo", source, target, "s.start_line")),
            () => AssertRows("full", "dispatch sites", [], Sites(cleanDbPath, full, "MayDispatchTo", source, target, "s.start_line")));
    }

    private static void AssertStoredRows(string run, string dbPath, string snapshot)
    {
        const string code = "src/Core/C.cs";
        const string tests = "src/Tests/CTests.cs";

        Assert.Multiple(
            () => AssertRows(run, "declarations of M", [$"{code} partial=1"], Query(dbPath, snapshot, """
                SELECT d.relative_path || ' partial=' || x.is_partial
                FROM snapshot_declarations sd
                JOIN declarations x USING (declaration_id)
                JOIN document_versions v USING (document_version_id)
                JOIN documents d USING (document_id)
                WHERE sd.snapshot_id = @snapshot AND x.symbol_id LIKE @first || '%'
                """, Method)),
            () => AssertRows(run, "Returns site", [$"{code} 4"],
                Sites(dbPath, snapshot, "Returns", Method, "T:Core.Result|", "s.start_line")),
            () => AssertRows(run, "parameter type site", [$"{code} 4:28-4:31"],
                Sites(dbPath, snapshot, "References", Method, "T:Core.Dep|",
                    "s.start_line || ':' || s.start_column || '-' || s.end_line || ':' || s.end_column")),
            () => AssertRows(run, "Declares site", [$"{code} 4"],
                Sites(dbPath, snapshot, "Declares", "T:Core.C|", Method, "s.start_line")),
            () => AssertRows(run, "TestedBy site", [$"{tests} 4"],
                Sites(dbPath, snapshot, "TestedBy", "T:Core.C|", TestMethod, "s.start_line")),
            () => AssertRows(run, "excluded symbols", [], Query(dbPath, snapshot, """
                SELECT symbol_id FROM snapshot_excluded_symbols
                WHERE snapshot_id = @snapshot AND (symbol_id LIKE @first || '%' OR symbol_id LIKE @second || '%')
                """, Method, TestMethod)));
    }

    private static void AssertRows(string run, string what, string[] expected, List<string> actual) =>
        Assert.True(expected.SequenceEqual(actual),
            $"{run}, {what}: expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");

    /// <summary>One row per site of the edge; an edge with no site gives <c>no site</c>.</summary>
    private static List<string> Sites(string dbPath, string snapshot, string kind, string source, string target,
        string position) =>
        Query(dbPath, snapshot, $"""
            SELECT IFNULL(s.document_path || ' ' || {position}, 'no site')
            FROM edges e LEFT JOIN edge_sites s USING (edge_id)
            WHERE e.snapshot_id = @snapshot AND e.kind = '{kind}'
              AND e.source_symbol_id LIKE @first || '%' AND e.target_symbol_id LIKE @second || '%'
            ORDER BY 1
            """, source, target);

    private static List<string> Query(string dbPath, string snapshot, string sql, string first, string second = "")
    {
        using var connection = TestDatabase.Open(dbPath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@snapshot", snapshot);
        command.Parameters.AddWithValue("@first", first);
        command.Parameters.AddWithValue("@second", second);
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(reader.GetString(0));
        return rows;
    }

    /// <summary>Add a part under <c>obj/</c> as an explicit compile item, so the snapshot does not store it.</summary>
    private void AddUnstoredPart(string project, string file, string content)
    {
        var directory = Path.Combine(TestDir, "src", project);
        Directory.CreateDirectory(Path.Combine(directory, "obj", "Decl"));
        File.WriteAllText(Path.Combine(directory, "obj", "Decl", file), content);
        var projectPath = Path.Combine(directory, $"{project}.csproj");
        File.WriteAllText(projectPath, File.ReadAllText(projectPath).Replace("</Project>",
            $"""<ItemGroup><Compile Include="obj/Decl/{file}" /></ItemGroup></Project>""", StringComparison.Ordinal));
    }
}
