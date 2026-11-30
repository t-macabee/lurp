using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using DocumentId = Lurp.Workspace.DocumentId;

namespace Lurp.Tests;

/// <summary>
///     B98 proof: the edge-location owners must give one answer for one location.
/// </summary>
public sealed class EdgeLocationOwnerProofTests : IDisposable
{
    private readonly string _gitRoot = Path.Combine(Path.GetTempPath(), $"lurp-loc-{Guid.NewGuid():N}");

    public EdgeLocationOwnerProofTests()
    {
        Directory.CreateDirectory(_gitRoot);
    }

    public void Dispose()
    {
        TestDatabase.DeleteDirectory(_gitRoot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrimaryDeclaration_PrefersTheHandWrittenPart(bool generatedFirst)
    {
        var handWritten = CSharpSyntaxTree.ParseText("partial class Initial : System.Object { }", path: Path.Combine(_gitRoot, "Migrations", "Initial.cs"));
        var generatedTree = CSharpSyntaxTree.ParseText("partial class Initial { }", path: Path.Combine(_gitRoot, "A.cs"));
        SyntaxTree[] trees = generatedFirst ? [generatedTree, handWritten] : [handWritten, generatedTree];
        var compilation = CSharpCompilation.Create("P", trees);

        var generated = new DocumentId("~generated/P/Assembly/Generator/A.cs");
        var locations = new EdgeLocationResolver(new Dictionary<SyntaxTree, DocumentId>
        {
            [handWritten] = new("Migrations/Initial.cs"),
            [generatedTree] = generated
        }, new HashSet<DocumentId> { generated });
        var primary = locations.PrimaryDeclaration(compilation.GetTypeByMetadataName("Initial")!);

        Assert.Equal(handWritten.FilePath, primary!.SyntaxTree.FilePath);
    }

    [Fact]
    public void PrimaryDeclaration_AllPartsGenerated_UsesOrdinalDocumentIdOrder()
    {
        var b = CSharpSyntaxTree.ParseText("partial class G { }", path: "cache/A.g.cs");
        var a = CSharpSyntaxTree.ParseText("partial class G { }", path: "cache/B.g.cs");
        var compilation = CSharpCompilation.Create("P", [b, a]);

        var aId = new DocumentId("Gen/A.g.cs");
        var bId = new DocumentId("Gen/B.g.cs");
        var locations = new EdgeLocationResolver(new Dictionary<SyntaxTree, DocumentId>
        {
            [a] = aId,
            [b] = bId
        }, new HashSet<DocumentId> { aId, bId });
        var primary = locations.PrimaryDeclaration(compilation.GetTypeByMetadataName("G")!);

        Assert.Equal(a.FilePath, primary!.SyntaxTree.FilePath);
    }
}

public sealed class EdgeLocationGeneratorProofTests : IntegrationTestBase
{
    [Fact]
    public async Task SourceGeneratedTree_EveryEdgeSourcePath_IsAStoredDocumentPath()
    {
        CreateProject("Gen", new Dictionary<string, string>
        {
            ["Model.cs"] = """
                           using System.Text.Json.Serialization;

                           namespace Gen;

                           public class Order
                           {
                               public int Id { get; set; }
                               public string? Name { get; set; }
                           }

                           [JsonSerializable(typeof(Order))]
                           public partial class OrderContext : JsonSerializerContext { }
                           """
        });
        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT extractor_version, kind, source_document_path, COUNT(*)
            FROM edges
            WHERE snapshot_id = @snapshotId
              AND source_document_path IS NOT NULL
              AND source_document_path NOT IN (SELECT relative_path FROM documents)
            GROUP BY extractor_version, kind, source_document_path
            ORDER BY extractor_version, kind, source_document_path;
            """;
        command.Parameters.AddWithValue("@snapshotId", snapshotId);
        var rows = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                rows.Add($"{reader.GetString(0)} {reader.GetString(1)} {reader.GetString(2)} x{reader.GetInt64(3)}");

        Assert.True(rows.Count == 0, "Edge source paths that are not stored documents:\n" + string.Join("\n", rows));
    }
}
