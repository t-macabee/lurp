using Lurp.Storage;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Lurp.Tests;

internal static class Step3ScaleFixture
{
    public const string Library = "Lib";
    public const string AppA = "AppA";
    public const string AppB = "AppB";
    public const string Quiet = "Quiet";
    public const string Side = "Side";

    public const string LibApiPath = "src/Lib/Api.cs";
    public const string StableAPath = "src/AppA/StableA.cs";
    public const string StableBPath = "src/AppB/StableB.cs";
    public const string CallerAPath = "src/AppA/CallerA.cs";
    public const string CallerBPath = "src/AppB/CallerB.cs";
    public const string SideModelPath = "src/Side/SideModel.cs";
    public const string ExcludedGenPath = "src/Lib/obj/GenC.cs";

    public static void Create(IntegrationTestBase test, bool includeQuiet = false)
    {
        test.CreateProject(Library, new Dictionary<string, string>
        {
            ["Api.cs"] = """
                namespace Lib;

                public class Api
                {
                    public int Old(int x) => x + 1;
                    public void ToRemove() { }
                    public string Name => "api";
                }
                """,
            ["PartialOne.cs"] = "namespace Lib; public partial class PartialThing { public int One() => 1; }",
            ["PartialTwo.cs"] = "namespace Lib; public partial class PartialThing { public int Two() => 2; }",
            ["Annotated.cs"] = """
                namespace Lib;

                public class CallbackBase
                {
                    public void OnSerialized() { }
                }

                public class CallbackThing : CallbackBase, System.Text.Json.Serialization.IJsonOnSerialized
                {
                }
                """,
            ["Model.cs"] = """
                namespace Lib;

                public class Model
                {
                    public int Id { get; set; }
                    public string Label { get; set; } = "";
                }
                """
        });

        AppendGenCompileItem(test.TestDir);
        var libObjDir = Path.Combine(test.TestDir, "src", Library, "obj");
        Directory.CreateDirectory(libObjDir);
        File.WriteAllText(Path.Combine(libObjDir, "GenC.cs"), """
            namespace Lib;

            public static class GenC
            {
                public static int Hidden() => 3;
            }
            """);

        test.CreateProject(AppA, new Dictionary<string, string>
        {
            ["StableA.cs"] = """
                namespace AppA;

                public class StableA
                {
                    public int Use(Lib.Api api) => api.Old(1) + api.Name.Length;
                }
                """,
            ["CallerA.cs"] = """
                namespace AppA;

                public class CallerA
                {
                    public int Run()
                    {
                        System.Console.WriteLine("probe-a");
                        System.Func<int, int> twice = x => x * 2;
                        var anon = new { Value = 1 };
                        var api = new Lib.Api();
                        return api.Old(twice(2)) + anon.Value + Lib.GenC.Hidden();
                    }
                }
                """,
            ["DiagA.cs"] = "namespace AppA; public class DiagA { public void M() { int unused = 1; } }"
        }, projectReferences: [Library]);

        test.CreateProject(AppB, new Dictionary<string, string>
        {
            ["StableB.cs"] = """
                namespace AppB;

                public class StableB
                {
                    public int Use(Lib.Api api) => api.Old(2) + api.Name.Length;
                }
                """,
            ["CallerB.cs"] = """
                namespace AppB;

                public class CallerB
                {
                    public int Run()
                    {
                        System.Console.WriteLine("probe-b");
                        System.Func<int, int> twice = x => x * 2;
                        var anon = new { Value = 2 };
                        var api = new Lib.Api();
                        return api.Old(twice(3)) + anon.Value + Lib.GenC.Hidden();
                    }
                }
                """,
            ["DiagB.cs"] = "namespace AppB; public class DiagB { public void M() { int unused = 1; } }"
        }, projectReferences: [Library]);

        if (includeQuiet)
        {
            test.CreateProject(Quiet, new Dictionary<string, string>
            {
                ["Quiet.cs"] = "namespace Quiet;"
            }, projectReferences: [Library]);
        }

        test.CreateProject(Side, new Dictionary<string, string>
        {
            ["SideModel.cs"] = """
                namespace Side;

                public class SideModel
                {
                    public int Value() => 42;
                }
                """,
            ["SideController.cs"] = """
                using Microsoft.AspNetCore.Mvc;

                namespace Side;

                [Route("api/[controller]")]
                public class SideController : ControllerBase
                {
                    [HttpGet("ping")]
                    public int Ping() => new SideModel().Value();
                }
                """,
            ["SideDiag.cs"] = "namespace Side; public class SideDiag { public void M() { int unused = 1; } }"
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);

        test.RestoreSolution();
    }

    private static void AppendGenCompileItem(string testDir)
    {
        var csproj = Path.Combine(testDir, "src", Library, $"{Library}.csproj");
        var text = File.ReadAllText(csproj).Replace(
            "</Project>",
            """
              <ItemGroup>
                <Compile Include="obj/GenC.cs" />
              </ItemGroup>
            </Project>
            """, StringComparison.Ordinal);
        File.WriteAllText(csproj, text);
    }

    public static void EditV2(IntegrationTestBase test)
    {
        test.WriteFile(Library, "Api.cs", """
            namespace Lib;

            public class Api
            {
                public int Old(int x) => x + 1;
                public int New(int x) => x * 2;
                public string Name => "api";
            }
            """);
        IntegrationTestBase.Touch(Path.Combine(test.TestDir, "src", Library, "Api.cs"));

        test.WriteFile(AppA, "CallerA.cs", """
            namespace AppA;

            public class CallerA
            {
                public int Run()
                {
                    System.Console.WriteLine("probe-a");
                    System.Func<int, int> twice = x => x * 2;
                    var anon = new { Value = 1 };
                    var api = new Lib.Api();
                    return api.Old(twice(2)) + api.New(1) + anon.Value + Lib.GenC.Hidden();
                }
            }
            """);
        IntegrationTestBase.Touch(Path.Combine(test.TestDir, "src", AppA, "CallerA.cs"));

        test.WriteFile(AppB, "CallerB.cs", """
            namespace AppB;

            public class CallerB
            {
                public int Run()
                {
                    System.Console.WriteLine("probe-b");
                    System.Func<int, int> twice = x => x * 2;
                    var anon = new { Value = 2 };
                    var api = new Lib.Api();
                    return api.Old(twice(3)) + api.New(2) + anon.Value + Lib.GenC.Hidden();
                }
            }
            """);
        IntegrationTestBase.Touch(Path.Combine(test.TestDir, "src", AppB, "CallerB.cs"));
    }

    public static HashSet<string> DeriveDependentProjects(SqliteIndexStore store, string snapshotId, string root)
    {
        var references = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var connection = WriteObserver.GetStoreConnection(store);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT p.name, pr.referenced_project_name
                FROM projects p
                LEFT JOIN project_references pr ON pr.project_id = p.project_id
                WHERE p.snapshot_id = @snapshotId;
                """;
            command.Parameters.AddWithValue("@snapshotId", snapshotId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var name = reader.GetString(0);
                if (!references.TryGetValue(name, out var set))
                    references[name] = set = new HashSet<string>(StringComparer.Ordinal);
                if (!reader.IsDBNull(1))
                    set.Add(reader.GetString(1));
            }
        }

        var affected = new HashSet<string>(StringComparer.Ordinal) { root };
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (project, refs) in references)
                if (!affected.Contains(project) && refs.Overlaps(affected))
                {
                    affected.Add(project);
                    changed = true;
                }
        }
        return affected;
    }

    public static Dictionary<string, long> TableCounts(SqliteIndexStore store)
    {
        return WriteObserver.ReadCountsWithSeparateReader(store.DbPath);
    }

    public static Dictionary<string, int> ParseDropSummary(string output)
    {
        var line = output.Split('\n').SingleOrDefault(l => l.Contains("edges_dropped_outside_snapshot_scope:", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Missing drop summary line.");
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        var start = line.IndexOf("edges_dropped_outside_snapshot_scope:", StringComparison.Ordinal);
        var text = line[start..];
        var open = text.IndexOf('(');
        var close = text.IndexOf(')');
        if (open >= 0 && close > open)
        {
            foreach (var part in text[(open + 1)..close].Split(','))
            {
                var pieces = part.Split('=');
                if (pieces.Length == 2)
                    result[pieces[0].Trim()] = int.Parse(pieces[1].Trim(), CultureInfo.InvariantCulture);
            }
        }
        return result;
    }

    public static List<string> ReadVector(SqliteIndexStore store, string snapshotId, string sql, params (string Name, string Value)[] parameters)
    {
        var connection = WriteObserver.GetStoreConnection(store);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        var rows = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(reader.GetString(0));
        return rows;
    }

    public static Dictionary<string, string> ReadPairs(SqliteIndexStore store, string sql, params (string Name, string Value)[] parameters)
    {
        var connection = WriteObserver.GetStoreConnection(store);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows[reader.GetString(0)] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        return rows;
    }

    public static List<string> EdgeKeysInSnapshot(SqliteIndexStore store, string snapshotId)
    {
        return ReadVector(store, snapshotId, """
            SELECT snapshot_id || char(31) || source_symbol_id || char(31) || target_symbol_id || char(31) || kind
            FROM edges
            WHERE snapshot_id = @snapshotId;
            """);
    }

    public static List<string> SiteKeysInSnapshot(SqliteIndexStore store, string snapshotId)
    {
        return ReadVector(store, snapshotId, """
            SELECT e.snapshot_id || char(31) || e.source_symbol_id || char(31) || e.target_symbol_id || char(31) || e.kind ||
                   char(31) || es.provenance || char(31) || es.document_path || char(31) || es.start_line ||
                   char(31) || es.start_column || char(31) || es.end_line || char(31) || es.end_column
            FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id
            WHERE e.snapshot_id = @snapshotId;
            """);
    }

    public static List<string> DeclarationLinkKeysForPath(SqliteIndexStore store, string snapshotId, string path)
    {
        return ReadVector(store, snapshotId, """
            SELECT sd.snapshot_id || char(31) || sd.declaration_id
            FROM snapshot_declarations sd
            JOIN declarations d ON d.declaration_id = sd.declaration_id
            JOIN document_versions dv ON dv.document_version_id = d.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            WHERE sd.snapshot_id = @snapshotId AND doc.relative_path = @path;
            """, ("@path", path));
    }

    public static List<string> SymbolFtsKeysForPath(SqliteIndexStore store, string snapshotId, string path)
    {
        return ReadVector(store, snapshotId, """
            SELECT DISTINCT sf.snapshot_id || char(31) || sf.symbol_id
            FROM symbol_fts sf
            JOIN snapshot_symbols ss ON ss.snapshot_id = sf.snapshot_id AND ss.symbol_id = sf.symbol_id
            JOIN declarations d ON d.symbol_id = sf.symbol_id
            JOIN document_versions dv ON dv.document_version_id = d.document_version_id
            JOIN documents doc ON doc.document_id = dv.document_id
            WHERE sf.snapshot_id = @snapshotId AND doc.relative_path = @path;
            """, ("@path", path));
    }

    public static List<string> SourceFtsKeyForPath(SqliteIndexStore store, string snapshotId, string path)
    {
        return ReadVector(store, snapshotId, """
            SELECT snapshot_id || char(31) || document_path
            FROM source_fts
            WHERE snapshot_id = @snapshotId AND document_path = @path;
            """, ("@path", path));
    }
}
