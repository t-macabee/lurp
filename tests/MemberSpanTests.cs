using System.Text;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class MemberSpanTests : InMemoryTestBase
{
    [Fact]
    public async Task Attendance()
    {
        const string first = "protected Attendance()";
        const string second = "public Attendance(int studentId, int lectureId, AttendanceStatus status)";
        const string block = "{\n        StudentId = studentId;\n        LectureId = lectureId;\n        AttendanceStatus = status;\n    }";
        const string source = "enum AttendanceStatus {} class Attendance { int StudentId, LectureId; AttendanceStatus AttendanceStatus;\n    " +
                              first + "\n    {\n    }\n    " + second + "\n    " + block + "\n}";
        var constructors = CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<ConstructorDeclarationSyntax>();
        Assert.Equal(3, Assert.Single(constructors, c => c.ParameterList.Parameters.Count == 3).Body!.Statements.Count);
        var facts = await ExtractAsync(new Dictionary<string, string> { ["Attendance.cs"] = source });
        foreach (var (suffix, signature, body) in new[] { ("(System.Int32,System.Int32,AttendanceStatus)", second, block), ("", first, "{\n    }") })
        {
            var member = Assert.Single(facts.Result.Declarations, d => d.SymbolId.DocCommentId == "M:Attendance.#ctor" + suffix);
            Assert.Equal(signature + "\n    " + body, Slice(member.FullSpan));
            Assert.Equal(signature, Slice(member.SignatureSpan));
            Assert.Equal(body, Slice(member.BodySpan));
            Assert.Equal("Attendance", Slice(member.NameSpan));
        }

        string Slice(DeclarationSpan span) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(source)[span.Start!.Value..span.End!.Value]);
    }

    [Theory]
    [InlineData("C()", ": this(1) { }", "", "C")]
    [InlineData("static C()", "=> Run()", ";", "C")]
    [InlineData("~C()", "{ }", "", "C")]
    [InlineData("public static C operator +(C a, C b)", "=> a", ";", "+")]
    [InlineData("public static implicit operator int(C a)", "=> 1", ";", "int")]
    [InlineData("int this[int i]", "{ get => i; }", "", "this")]
    [InlineData("int P", "{ get; init; } = 1", ";", "P")]
    [InlineData("event Action E", "{ add {} remove {} }", "", "E")]
    [InlineData("event Action E", "= null!", ";", "E")]
    [InlineData("[A] const string Café", "= \"雪\"", ";", "Café")]
    [InlineData("int F;", null, "", "F")]
    [InlineData("abstract void M();", null, "", "M")]
    [InlineData("partial void M()", "{ }", "", "M")]
    [InlineData("int I.P", "=> 1", ";", "P")]
    public void Ranges(string header, string? body, string suffix, string name)
    {
        const string docs = "/// č\r\n";
        var full = docs + header + (body == null ? "" : "\r\n  " + body) + suffix;
        var source = "class C {\r\n// 雪\r\n\r\n" + full + "\r\n}";
        var tree = CSharpSyntaxTree.ParseText(source);
        var member = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single().Members.Single();
        var node = member is BaseFieldDeclarationSyntax field ? (Microsoft.CodeAnalysis.SyntaxNode)field.Declaration.Variables.Single() : member;
        var spans = DeclarationSpanComputer.ComputeSpans(node, Utf8OffsetMap.Create(tree.GetText()));
        Assert.Equal(full, Slice(spans.Full));
        Assert.Equal(docs + header, Slice(spans.Signature));
        Assert.Equal(body, Slice(spans.Body));
        Assert.Equal(name, Slice(spans.Name));

        string? Slice(DeclarationSpan span) => span.Start == null ? null : Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(source)[span.Start.Value..span.End!.Value]);
    }

    [Theory]
    [InlineData("X = 20", "X = 25", false, false, true)]
    [InlineData("X = 20", "int X = 20;", false, true, false)]
    [InlineData("X = 20", "int X = 25;", false, true, true)]
    [InlineData("int X = 20;", "int  X = 25;", true, true, true)]
    [InlineData("int X = 20;", "int  X = 20;", true, true, false)]
    [InlineData("int X;", "int X = 20;", false, true, true)]
    [InlineData("int X = 20;", "int X;", true, false, true)]
    public void MemberAttribution(string before, string after, bool splitBefore, bool splitAfter, bool changed)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            using var store = new SqliteIndexStore(path);
            store.Open();
            store.RunMigrations();
            Save("old", before, splitBefore);
            Save("new", after, splitAfter);
            var (changes, skipped) = new SemanticDiffer(store, store, store).ComputeDiff("old", "new");
            Assert.Equal(0, skipped);
            Assert.Equal(changed ? new[] { ChangeType.BodyOnlyChanged } : [], changes.Select(c => c.ChangeType));
            store.SaveSemanticChanges("old", "new", changes);
            Assert.Equal(changes.Select(c => c.ChangeId), store.GetSemanticChanges("old", "new").Select(c => c.ChangeId));

            void Save(string id, string source, bool split)
            {
                CreateSnapshotWithDocument(store, id, source);
                var name = source.IndexOf('X');
                store.SaveDeclarations(id, [new SymbolDeclaration
                {
                    SymbolId = new SymbolId("F:C.X", "asm"),
                    Kind = IndexedSymbolKind.Field,
                    DocumentVersionId = "doc-" + id + ":hash1",
                    FullSpan = new DeclarationSpan(0, source.Length),
                    SignatureSpan = new DeclarationSpan(0, split ? name + 1 : source.Length),
                    NameSpan = new DeclarationSpan(name, name + 1),
                    BodySpan = split ? new DeclarationSpan(source.IndexOf('='), source.Length - 1) : new DeclarationSpan(null, null)
                }]);
            }
        }
        finally
        {
            TestDatabase.Delete(path);
        }
    }

    private static void CreateSnapshotWithDocument(SqliteIndexStore store, string snapshotId,
        string source)
    {
        var sourceBytes = Encoding.UTF8.GetBytes(source);

        var manifest = new SnapshotRow
        {
            SnapshotId = snapshotId,
            WorkspaceId = "workspace:///root/proj",
            GitRoot = "/root",
            SolutionPath = "/root/proj",
            SdkVersion = "10.0.301",
            CompilerVersion = "4.12.0.0",
            CreatedAtUtc = DateTime.UtcNow,
            Documents =
            [
                new(sourceBytes)
                {
                    DocumentId = "doc-" + snapshotId, FilePath = "src/C.cs", ContentHash = "hash1", Encoding = "utf-8",
                    LineStarts = "[0]"
                }
            ]
        };
        store.SaveSnapshot(manifest);
    }

}
