using System.Text;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

public sealed class ExceptionFactTests : IntegrationTestBase
{
    private string EmitExternal()
    {
        var runtimeRoot = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", ".."));
        var packRoot = Path.Combine(runtimeRoot, "packs", "Microsoft.NETCore.App.Ref");
        var targetFramework = $"net{Environment.Version.Major}.0";
        var referencePack = Directory.EnumerateDirectories(packRoot)
            .Select(version => Path.Combine(version, "ref", targetFramework))
            .Where(Directory.Exists)
            .OrderByDescending(path => Version.Parse(Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path))!)))
            .First();
        var references = Directory.EnumerateFiles(referencePack, "*.dll")
            .Select(p => MetadataReference.CreateFromFile(p)).ToArray();
        var source = """
            namespace ExternalErrors;
            public class BoomException : System.Exception { }
            public class GenericBoomException<T> : System.Exception { }
            public class ConflictException : System.Exception { }
            public class GenericConflictException<T> : System.Exception { }
            public class ConstraintException : System.Exception
            {
                public string ConstraintName => "ux_name";
            }
            """;
        var compilation = CSharpCompilation.Create("ExternalErrors",
            [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(TestDir, "ExternalErrors.dll");
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return path;
    }

    private static CSharpCompilation CompileWithExternal(string source, string externalPath)
    {
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator).Where(File.Exists)
            .Select(p => MetadataReference.CreateFromFile(p))
            .Append(MetadataReference.CreateFromFile(externalPath))
            .ToArray();
        return CSharpCompilation.Create("App", [CSharpSyntaxTree.ParseText(source, path: "src/App/CatchCases.cs")],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static (int Line, int Column) PositionOf(string text, int index)
    {
        var line = 0;
        var lineStart = 0;
        for (var i = 0; i < index; i++)
        {
            if (text[i] != '\n')
                continue;
            line++;
            lineStart = i + 1;
        }
        return (line, index - lineStart);
    }

    private static string? RawSiteValue(string dbPath, string snapshotId, string sourceDocId, string targetDocId, string kind, string column)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT es.{column}
            FROM edges e
            JOIN edge_sites es ON es.edge_id = e.edge_id
            WHERE e.snapshot_id = @snapshot
              AND e.source_symbol_id LIKE @source || '%'
              AND e.target_symbol_id LIKE @target || '%'
              AND e.kind = @kind
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("@snapshot", snapshotId);
        command.Parameters.AddWithValue("@source", sourceDocId);
        command.Parameters.AddWithValue("@target", targetDocId);
        command.Parameters.AddWithValue("@kind", kind);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static long Scalar(string dbPath, string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string IdOf(SqliteIndexStore store, string snapshot, string docPrefix)
    {
        return Assert.Single(store.GetSymbolIdsInSnapshot(snapshot), id => id.Split('|')[0].StartsWith(docPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExternalThrow()
    {
        var external = EmitExternal();
        CreateProject("App", new Dictionary<string, string>
        {
            ["Thrower.cs"] = """
                using ExternalErrors;
                namespace App;
                public class LocalException : System.Exception { }
                public class Thrower
                {
                    public void Direct() { throw new BoomException(); }
                    public void Generic() { throw new GenericBoomException<int>(); }
                    public void Local() { throw new LocalException(); }
                    public void Rethrow() { try { Local(); } catch { throw; } }
                    public void Null() { throw null!; }
                }
                """,
            ["Factory.cs"] = """
                using ExternalErrors;
                namespace App;
                public static class Factory { public static BoomException Make() => new BoomException(); }
                """,
            ["ThrowOnly.cs"] = """
                namespace App;
                public class ThrowOnly { public void Direct() => throw Factory.Make(); }
                """,
            ["Unrelated.cs"] = "namespace App; public class Unrelated { public int Value => 1; }"
        }, metadataReferences: [external]);
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        using (var store = OpenStore(DbPath))
        {
            var ids = store.GetSymbolIdsInSnapshot(snapshot);
            string Id(string doc) => Assert.Single(ids, id => id.Split('|')[0] == doc);
            var direct = Id("M:App.Thrower.Direct");
            var generic = Id("M:App.Thrower.Generic");
            var local = Id("M:App.Thrower.Local");
            var rethrow = Id("M:App.Thrower.Rethrow");
            var nullThrow = Id("M:App.Thrower.Null");
            var throwOnly = Id("M:App.ThrowOnly.Direct");
            var localException = Id("T:App.LocalException");
            var edges = store.GetEdges(snapshot);

            var boom = Assert.Single(edges, e => e.SourceSymbolId == direct && e.Kind == "Throws");
            Assert.Contains("T:ExternalErrors.BoomException|", boom.TargetSymbolId);
            Assert.Equal(1L, Scalar(DbPath,
                "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @s AND node_id = @n;",
                ("@s", snapshot), ("@n", boom.TargetSymbolId)));
            Assert.DoesNotContain(edges, e => e.SourceSymbolId == direct && e.Kind == "Constructs" && e.TargetSymbolId == boom.TargetSymbolId);
            Assert.Equal("compiler_proved", boom.Provenance);

            var genericThrow = Assert.Single(edges, e => e.SourceSymbolId == generic && e.Kind == "Throws");
            Assert.Contains("T:ExternalErrors.GenericBoomException`1|", genericThrow.TargetSymbolId);
            Assert.DoesNotContain("System.Int32", genericThrow.TargetSymbolId, StringComparison.Ordinal);
            Assert.Equal(1L, Scalar(DbPath,
                "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @s AND node_id = @n;",
                ("@s", snapshot), ("@n", genericThrow.TargetSymbolId)));

            var localThrow = Assert.Single(edges, e => e.SourceSymbolId == local && e.Kind == "Throws");
            Assert.Equal(localException, localThrow.TargetSymbolId);
            Assert.Equal(0L, Scalar(DbPath,
                "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @s AND node_id = @n;",
                ("@s", snapshot), ("@n", localException)));

            Assert.DoesNotContain(edges, e => e.SourceSymbolId == rethrow && e.Kind == "Throws");
            Assert.DoesNotContain(edges, e => e.SourceSymbolId == nullThrow && e.Kind == "Throws");

            var throwOnlyEdge = Assert.Single(edges, e => e.SourceSymbolId == throwOnly && e.Kind == "Throws");
            Assert.Contains("BoomException|", throwOnlyEdge.TargetSymbolId);
            var throwOnlyRows = store.GetBindingIncompleteness(snapshot)
                .Where(r => r.DocumentPath == "src/App/ThrowOnly.cs" && r.Reason == BindingIncompletenessReason.FilteredExternal).ToList();
            Assert.Empty(throwOnlyRows);

            var source = File.ReadAllText(Path.Combine(TestDir, "src", "App", "Thrower.cs"));
            Assert.Contains("throw new BoomException()", source, StringComparison.Ordinal);
            Assert.Equal("src/App/Thrower.cs", boom.SourceDocumentPath);
            Assert.NotNull(boom.SourceStartLine);
        }

        WriteFile("App", "Thrower.cs", """
            using ExternalErrors;
            namespace App;
            public class LocalException : System.Exception { }
            public class Thrower
            {
                public void Generic() { throw new GenericBoomException<int>(); }
                public void Local() { throw new LocalException(); }
                public void Rethrow() { try { Local(); } catch { throw; } }
                public void Null() { throw null!; }
            }
            """);
        IntegrationTestBase.Touch(Path.Combine(TestDir, "src", "App", "Thrower.cs"));
        var incremental = await RunIncrementalIndexAsync();
        var cleanDb = Path.Combine(TestDir, "clean-throw.db");
        var clean = await RunFullIndexAsync(cleanDb);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, incremental, cleanDb, clean);
        using (var store = OpenStore(DbPath))
        {
            var edges = store.GetEdges(incremental);
            var badTarget = Assert.Single(edges, e => e.Kind == "Throws" && e.TargetSymbolId.Contains("BoomException|", StringComparison.Ordinal)).TargetSymbolId;
            Assert.Equal(1L, Scalar(DbPath,
                "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @s AND node_id = @n;",
                ("@s", incremental), ("@n", badTarget)));
        }

        WriteFile("App", "Thrower.cs", """
            namespace App;
            public class LocalException : System.Exception { }
            public class Thrower
            {
                public void Local() { throw new LocalException(); }
                public void Rethrow() { try { Local(); } catch { throw; } }
                public void Null() { throw null!; }
            }
            """);
        IntegrationTestBase.Touch(Path.Combine(TestDir, "src", "App", "Thrower.cs"));
        DeleteFile("App", "ThrowOnly.cs");
        DeleteFile("App", "Factory.cs");
        var retired = await RunIncrementalIndexAsync();
        var cleanDb2 = Path.Combine(TestDir, "clean-throw-2.db");
        var clean2 = await RunFullIndexAsync(cleanDb2);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, retired, cleanDb2, clean2);
        using (var store = OpenStore(DbPath))
        {
            Assert.DoesNotContain(store.GetEdges(retired), e => e.Kind == "Throws" && e.TargetSymbolId.Contains("BoomException|", StringComparison.Ordinal));
            Assert.DoesNotContain(store.GetSymbolIdsInSnapshot(retired), id => id.StartsWith("T:ExternalErrors.BoomException|", StringComparison.Ordinal));
        }
        Assert.Equal(0L, Scalar(DbPath, "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @s AND node_id LIKE 'T:ExternalErrors.BoomException|%';", ("@s", retired)));
    }

    [Fact]
    public async Task TypedCatchAndFilter()
    {
        var external = EmitExternal();
        var catchSource = """
            using ExternalErrors;
            namespace App;
            public class CatchCases
            {
                public static bool Flag;
                public static bool IsUniqueViolation(ConflictException e) => Flag;
                public void Unfiltered() { try { } catch (ConflictException) { } }
                public void Filtered()
                {
                    try { }
                    catch (ConflictException e) when (
                        /* ünïcode 😀 */
                        Flag &&
                        IsUniqueViolation(e) &&
                        (string.Empty != "ü😀"))/*FILTER_END*/
                    {
                    }
                }
                public void NestedFilter()
                {
                    try { } catch (ConflictException x) when (IsUniqueViolation(new ConflictException())) { }
                }
                public void Generic() { try { } catch (GenericConflictException<string>) { } }
                public void Constraint(ConstraintException e)
                {
                    try { }
                    catch (ConstraintException x)
                    {
                        var n = x.ConstraintName;
                        System.Console.WriteLine(n);
                    }
                }
                public void Bare() { try { } catch { } }
                public void Rethrow() { try { } catch { throw; } }
                public void Local() { try { } catch (LocalException) { } }
                public void Broken() { try { } catch (MissingException) { } }
            }
            public class LocalException : System.Exception { }
            """;
        var compilation = CompileWithExternal(catchSource, external);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var anchored = catchSource.IndexOf("catch (ConflictException e)", StringComparison.Ordinal);
        var whenStart = catchSource.IndexOf("when (", anchored, StringComparison.Ordinal);
        var filterEnd = catchSource.IndexOf("/*FILTER_END*/", whenStart, StringComparison.Ordinal);
        var start = PositionOf(catchSource, whenStart);
        var end = PositionOf(catchSource, filterEnd);
        var expectedFilterJson = JsonSerializer.Serialize(new[] { start.Line, start.Column, end.Line, end.Column });
        var filteredClause = tree.GetRoot().DescendantNodes().OfType<CatchClauseSyntax>()
            .Single(c => c.Filter != null && c.SpanStart == anchored);
        var filterLineSpan = filteredClause.Filter!.GetLocation().GetLineSpan();
        Assert.Equal((start.Line, start.Column, end.Line, end.Column),
            (filterLineSpan.StartLinePosition.Line, filterLineSpan.StartLinePosition.Character,
             filterLineSpan.EndLinePosition.Line, filterLineSpan.EndLinePosition.Character));
        var boundCatchType = Assert.IsAssignableFrom<INamedTypeSymbol>(model.GetSymbolInfo(filteredClause.Declaration!.Type).Symbol);
        Assert.Equal("ExternalErrors.ConflictException", boundCatchType.ToDisplayString());
        Assert.Equal("ExternalErrors", boundCatchType.ContainingAssembly.Name);

        CreateProject("App", new Dictionary<string, string>
        {
            ["CatchCases.cs"] = catchSource,
            ["GenCatch.g.cs"] = """
                using ExternalErrors;
                namespace App;
                public class GenCatch { public void Run() { try { } catch (ConflictException) { } } }
                """,
            ["Unrelated.cs"] = "namespace App; public class Unrelated { public int Value => 1; }"
        }, metadataReferences: [external]);
        var appDir = Path.Combine(TestDir, "src", "App");
        Directory.CreateDirectory(Path.Combine(appDir, "obj"));
        File.WriteAllText(Path.Combine(appDir, "obj", "GenExcluded.cs"),
            "using ExternalErrors; namespace App; public class GenExcluded { public void Run() { try { } catch (ConflictException) { } } }");
        var csproj = Path.Combine(appDir, "App.csproj");
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace("</Project>",
            "<ItemGroup><Compile Include=\"obj/GenExcluded.cs\" /></ItemGroup></Project>", StringComparison.Ordinal));
        RestoreSolution();

        var snapshot = await RunFullIndexAsync(DbPath);
        using (var store = OpenStore(DbPath))
        {
            var ids = store.GetSymbolIdsInSnapshot(snapshot);
            string Id(string doc) => Assert.Single(ids, id => id.Split('|')[0] == doc);
            var edges = store.GetEdges(snapshot);
            var conflictId = Assert.Single(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Unfiltered") && e.Kind == "Catches").TargetSymbolId;
            Assert.Contains("T:ExternalErrors.ConflictException|", conflictId);
            var filtered = Assert.Single(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Filtered") && e.Kind == "Catches");
            Assert.Equal(conflictId, filtered.TargetSymbolId);
            Assert.Equal(expectedFilterJson, RawSiteValue(DbPath, snapshot, "M:App.CatchCases.Filtered|", conflictId[..conflictId.IndexOf('|')], "Catches", "catch_filter_json"));
            Assert.Null(RawSiteValue(DbPath, snapshot, "M:App.CatchCases.Unfiltered|", conflictId[..conflictId.IndexOf('|')], "Catches", "catch_filter_json"));
            Assert.Equal("src/App/CatchCases.cs", filtered.SourceDocumentPath);
            Assert.Equal("src/App/CatchCases.cs", Assert.Single(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Unfiltered") && e.Kind == "Catches").SourceDocumentPath);
            Assert.Equal(1L, Scalar(DbPath,
                "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @s AND node_id = @n;",
                ("@s", snapshot), ("@n", conflictId)));

            Assert.Contains(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Filtered") && e.Kind == "Calls" &&
                e.TargetSymbolId.StartsWith("M:App.CatchCases.IsUniqueViolation(ExternalErrors.ConflictException)|", StringComparison.Ordinal));
            Assert.Contains(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Filtered") && e.Kind == "Reads" &&
                e.TargetSymbolId.StartsWith("F:App.CatchCases.Flag|", StringComparison.Ordinal));

            var generic = Assert.Single(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Generic") && e.Kind == "Catches");
            Assert.Contains("T:ExternalErrors.GenericConflictException`1|", generic.TargetSymbolId);
            Assert.DoesNotContain("System.String", generic.TargetSymbolId, StringComparison.Ordinal);

            var local = Assert.Single(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Local") && e.Kind == "Catches");
            Assert.Equal(Id("T:App.LocalException"), local.TargetSymbolId);
            Assert.Equal(0L, Scalar(DbPath,
                "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @s AND node_id = @n;",
                ("@s", snapshot), ("@n", local.TargetSymbolId)));

            Assert.DoesNotContain(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Bare") && e.Kind == "Catches");
            Assert.DoesNotContain(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Rethrow") && e.Kind == "Catches");
            Assert.DoesNotContain(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Broken") && e.Kind == "Catches");
            Assert.Contains(store.GetDiagnostics(snapshot), d => d.DocumentPath == "src/App/CatchCases.cs" && d.Severity == "Error");
            var constraintCatch = Assert.Single(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Constraint(ExternalErrors.ConstraintException)") && e.Kind == "Catches");
            Assert.Contains("T:ExternalErrors.ConstraintException|", constraintCatch.TargetSymbolId);
            Assert.DoesNotContain(edges, e => e.SourceSymbolId == Id("M:App.CatchCases.Constraint(ExternalErrors.ConstraintException)") && e.Kind == "Reads" && e.TargetSymbolId.Contains("ConstraintName", StringComparison.Ordinal));

            var gen = Assert.Single(edges, e => e.SourceSymbolId == Id("M:App.GenCatch.Run") && e.Kind == "Catches");
            Assert.True(gen.IsCrossGenerated);
            Assert.Equal(1L, Scalar(DbPath,
                "SELECT es.is_cross_generated FROM edge_sites es JOIN edges e ON e.edge_id = es.edge_id WHERE e.snapshot_id = @s AND e.source_symbol_id = @src AND e.kind = 'Catches';",
                ("@s", snapshot), ("@src", Id("M:App.GenCatch.Run"))));
            Assert.DoesNotContain(edges, e => e.SourceSymbolId.StartsWith("M:App.GenExcluded.", StringComparison.Ordinal));
            Assert.NotNull(store.GetSymbolInfo(Id("M:App.CatchCases.Filtered"), snapshot));
        }

        WriteFile("App", "Unrelated.cs", "namespace App; public class Unrelated { public int Value => 2; }");
        IntegrationTestBase.Touch(Path.Combine(TestDir, "src", "App", "Unrelated.cs"));
        var carried = await RunIncrementalIndexAsync();
        var cleanDb = Path.Combine(TestDir, "clean-catch.db");
        var clean = await RunFullIndexAsync(cleanDb);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, carried, cleanDb, clean);
        using (var store = OpenStore(DbPath))
        {
            var filtered = Assert.Single(store.GetEdges(carried), e => e.SourceSymbolId.StartsWith("M:App.CatchCases.Filtered|", StringComparison.Ordinal) && e.Kind == "Catches");
            Assert.Equal(expectedFilterJson, RawSiteValue(DbPath, carried, "M:App.CatchCases.Filtered|", filtered.TargetSymbolId[..filtered.TargetSymbolId.IndexOf('|')], "Catches", "catch_filter_json"));
        }

        var editedSource = catchSource.Replace("Flag &&\n            IsUniqueViolation(e) &&", "!Flag &&\n            IsUniqueViolation(e) &&", StringComparison.Ordinal);
        WriteFile("App", "CatchCases.cs", editedSource);
        IntegrationTestBase.Touch(Path.Combine(TestDir, "src", "App", "CatchCases.cs"));
        var edited = await RunIncrementalIndexAsync();
        var cleanDb2 = Path.Combine(TestDir, "clean-catch-2.db");
        var clean2 = await RunFullIndexAsync(cleanDb2);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, edited, cleanDb2, clean2);
        using (var store = OpenStore(DbPath))
        {
            var filtered = Assert.Single(store.GetEdges(edited), e => e.SourceSymbolId.StartsWith("M:App.CatchCases.Filtered|", StringComparison.Ordinal) && e.Kind == "Catches");
            Assert.Equal(expectedFilterJson, RawSiteValue(DbPath, edited, "M:App.CatchCases.Filtered|", filtered.TargetSymbolId[..filtered.TargetSymbolId.IndexOf('|')], "Catches", "catch_filter_json"));
        }
    }

    [Fact]
    public async Task ExceptionReaders()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Reader.cs"] = """
                namespace App;
                internal class MyEx : System.Exception { }
                internal class DeadEx : System.Exception { }
                internal class Handler
                {
                    public static int Flag;
                    public int Value
                    {
                        get
                        {
                            try { return Flag; }
                            catch (MyEx) { return 2; }
                        }
                    }
                    public void Run()
                    {
                        try { }
                        catch (MyEx) { }
                    }
                    public int Read(Handler h) => h.Value;
                }
                """,
            ["Other.cs"] = "namespace App; internal class Other { }"
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using (var store = OpenStore(DbPath))
        {
            var ids = store.GetSymbolIdsInSnapshot(snapshot);
            string Id(string doc) => Assert.Single(ids, id => id.Split('|')[0] == doc);
            var run = Id("M:App.Handler.Run");
            var myEx = Id("T:App.MyEx");
            var value = Id("P:App.Handler.Value");
            var read = Id("M:App.Handler.Read(App.Handler)");
            var edges = store.GetEdges(snapshot);
            Assert.Single(edges, e => e.SourceSymbolId == run && e.TargetSymbolId == myEx && e.Kind == "Catches");
            Assert.Single(edges, e => e.SourceSymbolId == run && e.TargetSymbolId == myEx && e.Kind == "References");

            Assert.Contains("Catches", ImpactReachability.DefaultTraversalKinds);
            var reachability = new ImpactReachability(store, snapshot);
            var byCatch = reachability.Trace(run, ImpactDirection.Downstream, 2, new HashSet<string> { "Catches" });
            var reached = Assert.Single(byCatch.Symbols);
            Assert.Equal(myEx, reached.SymbolId);
            Assert.Equal("Catches", reached.ParentHop.EdgeKind);
            var upstream = reachability.Trace(myEx, ImpactDirection.Upstream, 2, new HashSet<string> { "Catches" });
            Assert.Contains(upstream.Symbols, s => s.SymbolId == run);

            var page = ContextAssembler.BuildTierPage(store, store, store, snapshot, SymbolId.Parse(read), "direct_callees", 2, false, 0, 100);
            Assert.Contains(page.Items, item => item.SymbolId == value);

            var dead = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);
            Assert.DoesNotContain(dead.Candidates, c => c.SymbolId == myEx);
            Assert.Contains(dead.Candidates, c => c.SymbolId == Id("T:App.DeadEx"));
            Assert.Equal(
                ["Calls", "MethodGroupRef", "Constructs", "Reads", "Writes", "Handles", "RoutesTo", "Registers", "MapsTo", "MayDispatchTo", "StaticallyCalls", "TestedBy", "ReflectionTypeRef", "ReflectionMemberRef", "ReflectionNameCandidate"],
                DeadCandidateLiveness.LiveEdgeKinds);
            Assert.Equal(["References", "Returns", "Inherits", "Implements", "Throws"], DeadCandidateLiveness.TypeUseEdgeKinds);
            Assert.DoesNotContain("Catches", DeadCandidateLadder.Ladder);
            Assert.Contains("incoming_edge_kinds_checked[15]", DeadCandidateLadder.Response);
            Assert.Contains("type_use_edge_kinds_checked[5]", DeadCandidateLadder.Response);

            var cliPayload = DeadCandidatePayload.Envelope(dead, DeadCandidatePayload.Filters(null, null, null, false, false, false), snapshot, null);
            var json = JsonSerializer.Serialize(cliPayload, LurpJsonOptions.Compact);
            Assert.Contains("\"incoming_edge_kinds_checked\":[\"Calls\",\"MethodGroupRef\",\"Constructs\",\"Reads\",\"Writes\",\"Handles\",\"RoutesTo\",\"Registers\",\"MapsTo\",\"MayDispatchTo\",\"StaticallyCalls\",\"TestedBy\",\"ReflectionTypeRef\",\"ReflectionMemberRef\",\"ReflectionNameCandidate\"]", json, StringComparison.Ordinal);
            Assert.Contains("\"type_use_edge_kinds_checked\":[\"References\",\"Returns\",\"Inherits\",\"Implements\",\"Throws\"]", json, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AccessorThrowSupport()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Accessor.cs"] = """
                namespace App;
                internal class MyEx : System.Exception { }
                internal class Holder
                {
                    public int Value
                    {
                        get => throw default(MyEx)!;
                    }
                    public int this[MyEx ex] => throw ex;
                }
                internal class Caller
                {
                    public int ReadValue(Holder h) => h.Value;
                    public int ReadIndexer(Holder h, MyEx ex) => h[ex];
                }
                """,
            ["Other.cs"] = "namespace App; internal class Other { }"
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var ids = store.GetSymbolIdsInSnapshot(snapshot);
        string Id(string doc) => Assert.Single(ids, id => id.Split('|')[0] == doc);
        var value = Id("P:App.Holder.Value");
        var indexer = Id("P:App.Holder.Item(App.MyEx)");
        var edges = store.GetEdges(snapshot);
        var valueGetter = Id("M:App.Holder.get_Value");
        Assert.Contains(edges, e => e.SourceSymbolId == valueGetter && e.Kind == "Throws");
        Assert.DoesNotContain(edges, e => e.SourceSymbolId == valueGetter && e.Kind is "Calls" or "Constructs" or "Reads" or "Writes");
        var valuePage = ContextAssembler.BuildTierPage(store, store, store, snapshot, SymbolId.Parse(Id("M:App.Caller.ReadValue(App.Holder)")), "direct_callees", 2, false, 0, 100);
        Assert.Contains(valuePage.Items, item => item.SymbolId == value);
        var indexerPage = ContextAssembler.BuildTierPage(store, store, store, snapshot, SymbolId.Parse(Id("M:App.Caller.ReadIndexer(App.Holder,App.MyEx)")), "direct_callees", 2, false, 0, 100);
        Assert.Contains(indexerPage.Items, item => item.SymbolId == indexer);
    }

    [Fact]
    public void ExceptionBoundaryStructure()
    {
        var root = TestRepoRoot.Find();
        var paths = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator).Where(File.Exists).Select(p => MetadataReference.CreateFromFile(p))
            .Concat(Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")
                .Where(p => !Path.GetFileName(p).StartsWith("Lurp.Tests", StringComparison.Ordinal))
                .Select(p => MetadataReference.CreateFromFile(p)))
            .Append(MetadataReference.CreateFromFile(typeof(SqliteIndexStore).Assembly.Location))
            .ToList();
        var lurp = Path.Combine(Path.GetDirectoryName(typeof(SqliteIndexStore).Assembly.Location)!, "Lurp.dll");
        if (File.Exists(lurp)) references.Add(MetadataReference.CreateFromFile(lurp));
        var trees = paths.Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path)).ToList();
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
        var compilation = CSharpCompilation.Create("Lurp.ExceptionBoundary", trees.Append(globalUsings), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var operation = trees.Single(t => t.FilePath.EndsWith("OperationShapeExtractor.cs", StringComparison.Ordinal));
        var model = compilation.GetSemanticModel(operation);
        var emitCalls = operation.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression is IdentifierNameSyntax { Identifier.ValueText: "Emit" })
            .Where(i => i.Ancestors().OfType<MethodDeclarationSyntax>().Any(m => m.Identifier.ValueText is "AddThrows" or "AddCatch"))
            .ToList();
        Assert.Equal(2, emitCalls.Count);
        foreach (var call in emitCalls)
        {
            var bound = model.GetSymbolInfo(call).Symbol as IMethodSymbol;
            Assert.NotNull(bound);
            Assert.Equal("Emit", bound!.Name);
            var boundaryArg = call.ArgumentList.Arguments.Single(a => a.NameColon?.Name.Identifier.ValueText == "targetIsBoundary");
            Assert.Contains("IsOutsideSolution", boundaryArg.Expression.ToString(), StringComparison.Ordinal);
        }
        var classifier = trees.Single(t => t.FilePath.EndsWith("OrphanEdgeClassifier.cs", StringComparison.Ordinal));
        var classifierModel = compilation.GetSemanticModel(classifier);
        var filter = classifier.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "Filter" && m.ParameterList.Parameters.Any(p => p.Identifier.ValueText == "carriedEdges"));
        var referencesToPredicate = filter.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression is IdentifierNameSyntax { Identifier.ValueText: "IsExceptionRelation" })
            .ToList();
        Assert.NotEmpty(referencesToPredicate);
        Assert.All(referencesToPredicate, call => Assert.NotNull(classifierModel.GetSymbolInfo(call).Symbol));
        var emitMethod = operation.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "Emit");
        Assert.Contains(emitMethod.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            call => call.Expression.ToString().EndsWith("MakeEdge", StringComparison.Ordinal) &&
                    call.ArgumentList.Arguments.Any(a => a.NameColon?.Name.Identifier.ValueText == "targetIsBoundary"));
    }
}
