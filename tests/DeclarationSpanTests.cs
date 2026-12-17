using System.Text;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class DeclarationSpanTests : IntegrationTestBase
{
    [Fact]
    public void IndividualParts()
    {
        const string source = """
            class C(int n) {
                int a = 1, b, c = 3;
                int P { get => a; init { a = value; } }
                event Action E { add { } remove => Run(); }
                int Q { get; set; }
            }
            enum E { First = 5, Second }
            """;
        var tree = CSharpSyntaxTree.ParseText(source);
        var offsets = Utf8OffsetMap.Create(tree.GetText());
        var nodes = tree.GetRoot().DescendantNodes().Where(node =>
            node is VariableDeclaratorSyntax or AccessorDeclarationSyntax or EnumMemberDeclarationSyntax or ParameterListSyntax);
        var expected = new (string Header, string? Body, string Name)[]
        {
            ("(int n)", null, "C"), ("a", "= 1", "a"), ("b", null, "b"), ("c", "= 3", "c"),
            ("get", "=> a", "get"), ("init", "{ a = value; }", "init"), ("add", "{ }", "add"),
            ("remove", "=> Run()", "remove"), ("get;", null, "get"), ("set;", null, "set"),
            ("First", "= 5", "First"), ("Second", null, "Second")
        };
        Assert.Equal(expected.Length, nodes.Count());
        foreach (var (node, part) in nodes.Zip(expected))
        {
            var spans = DeclarationSpanComputer.ComputeSpans(node, offsets);
            Assert.Equal(node.ToString(), Read(spans.Full));
            Assert.Equal(part.Header, Read(spans.Signature));
            Assert.Equal(part.Body, Read(spans.Body));
            Assert.Equal(part.Name, Read(spans.Name));
        }

        string? Read(DeclarationSpan span) => span.Start is int start ? source[start..span.End!.Value] : null;
    }

    [Theory]
    [InlineData("void M() {")]
    [InlineData("int P => 1")]
    [InlineData("int P { get;")]
    public void MissingDelimiter(string source)
    {
        var member = SyntaxFactory.ParseMemberDeclaration(source)!;
        Assert.True(member.ContainsDiagnostics);
        var spans = DeclarationSpanComputer.ComputeSpans(member, Utf8OffsetMap.Create(member.SyntaxTree.GetText()));
        Assert.Equal((0, source.Length), (spans.Signature.Start, spans.Signature.End));
        Assert.Null(spans.Body.Start);
        Assert.Null(spans.Body.End);
    }

    [Fact]
    public async Task MemberSpanTests_AttendanceCli()
    {
        const string source = """
            enum AttendanceStatus {}
            class Attendance
            {
                int StudentId, LectureId;
                AttendanceStatus AttendanceStatus;

                protected Attendance()
                {
                }

                public Attendance(int studentId, int lectureId, AttendanceStatus status)
                {
                    StudentId = studentId;
                    LectureId = lectureId;
                    AttendanceStatus = status;
                }
            }
            """;
        CreateProject("App", new Dictionary<string, string> { ["Attendance.cs"] = source });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var outline = store.GetDeclarationsOutline("src/App/Attendance.cs", snapshot, false, 100, null)!.Items;
        var lines = source.Split('\n');
        foreach (var (suffix, start, end) in new[] { ("", 7, 9), ("(System.Int32,System.Int32,AttendanceStatus)", 11, 16) })
        {
            var member = Assert.Single(outline, item => SymbolId.DocCommentIdOf(item.SymbolId) == "M:Attendance.#ctor" + suffix);
            Assert.Equal((start, end), (member.StartLine, member.EndLine));
            var signature = lines[start - 1].TrimStart();
            var body = string.Join('\n', lines[start..end]).TrimStart();
            Assert.Equal(signature, await Read("signature"));
            Assert.Equal(body, await Read("body"));
            Assert.Equal(signature + "\n    " + body, await Read("declaration"));

            Task<string> Read(string view) => CliModeRunner.RunAsync("get-symbol",
                [$"--output-dir={TestDir}", $"--symbol={member.SymbolId}", $"--view={view}", "--quiet"]);
        }
    }

    [Theory]
    [InlineData("class Café(int value) : Base(value)", "\r\n    ", "{ }")]
    [InlineData("enum E : byte", "\n", "{ A }")]
    [InlineData("namespace A.B", "\n", "{ }")]
    [InlineData("int M()", "\n    ", "{ return 1; }", true)]
    [InlineData("int M()", " ", "=> 1", true)]
    [InlineData("int P", "\t", "=> 1", true)]
    public void SignatureEndsAtLastTokenBeforeBody(string signature, string separator, string body, bool isMember = false)
    {
        var declaration = signature + separator + body;
        if (body.StartsWith("=>", StringComparison.Ordinal))
            declaration += ";";

        var source = isMember ? $"class C {{ {declaration} }}" : declaration;
        var node = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot().Members.Single();
        if (isMember)
            node = ((ClassDeclarationSyntax)node).Members.Single();

        var spans = DeclarationSpanComputer.ComputeSpans(node, Utf8OffsetMap.Create(node.SyntaxTree.GetText()));
        var bytes = Encoding.UTF8.GetBytes(source);

        Assert.Equal(signature, Encoding.UTF8.GetString(bytes.AsSpan(spans.Signature.Start!.Value..spans.Signature.End!.Value)));
        Assert.Equal(body, Encoding.UTF8.GetString(bytes.AsSpan(spans.Body.Start!.Value..spans.Body.End!.Value)));
    }

    [Fact]
    public void MapDeclaration_ExclusiveEndAtNextLine_UsesPreviousLine()
    {
        var location = SourceLineMap.MapDeclaration("Test.cs", 0, 4, [0, 4], Encoding.UTF8.GetBytes("one\ntwo"),
            false, "doc", "sym");

        Assert.NotNull(location);
        Assert.Equal(1, location.EndLine);
        Assert.Equal(3, location.EndColumn);
    }

    [Fact]
    public async Task Outline_KeepsDocumentationComment_WhenItIsTheFirstAttachedComment()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["C.cs"] = """
                class C
                {
                    /// <summary>Documentation.</summary>
                    void Documented() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        const string path = "src/App/C.cs";
        var method = Assert.Single(store.GetDeclarationsOutline(path, snapshot, false, 100, null)!.Items,
            item => item.Kind == "Method");
        // The declaration starts on the `///` line, so the marker is part of the span.
        Assert.Equal(("Method", 3, 4), (method.Kind, method.StartLine, method.EndLine));

        var source = await CliModeRunner.RunAsync("get-symbol",
            [$"--output-dir={TestDir}", $"--symbol={method.SymbolId}", "--view=declaration"]);
        Assert.StartsWith("/// <summary>Documentation.</summary>", source);
    }

    [Fact]
    public async Task OutlineNavigateAndGetSymbol_UseAttachedCommentsAndExactEnds()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["C.cs"] = """
                class C
                {
                    void First() { }

                    // detached

                    // attached
                    /// <summary>Documentation.</summary>
                    void Second()
                    {
                    }

                    void Third() { }
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        const string path = "src/App/C.cs";
        var outline = store.GetDeclarationsOutline(path, snapshot, false, 100, null)!;
        var methods = outline.Items.Where(item => item.Kind == "Method").ToArray();
        Assert.Equal([(3, 3), (7, 11), (13, 13)], methods.Select(item => (item.StartLine, item.EndLine)).ToArray());

        Assert.Equal("T:C", SymbolId.DocCommentIdOf(store.NavigateToLocation(path, 4, snapshot)!.SymbolId));
        var second = store.NavigateToLocation(path, 7, snapshot)!;
        Assert.Equal("M:C.Second", SymbolId.DocCommentIdOf(second.SymbolId));
        Assert.Equal((7, 11), (second.StartLine, second.EndLine));

        var source = await CliModeRunner.RunAsync("get-symbol",
            [$"--output-dir={TestDir}", $"--symbol={second.SymbolId}", "--view=declaration"]);
        Assert.Contains("// attached", source);
        Assert.Contains("/// <summary>Documentation.</summary>", source);
        Assert.DoesNotContain("// detached", source);
        Assert.DoesNotContain("Third", source);

        var signature = await CliModeRunner.RunAsync("get-symbol",
            [$"--output-dir={TestDir}", $"--symbol={second.SymbolId}", "--view=signature", "--quiet"]);
        Assert.Equal(string.Join('\n', "// attached", "    /// <summary>Documentation.</summary>", "    void Second()"),
            signature.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task MultiTfm_KeepsDistinctSpansAndDeduplicatesIdenticalDeclarations()
    {
        const string path = "src/App/C.cs";
        CreateProject("App", new Dictionary<string, string>
        {
            ["C.cs"] = """
                class C
                {
                #if NET9_0
                    int Version() => 9;
                #elif NET10_0
                    int Version() => 10;
                #endif

                    void Shared() { }

                    void Sized()
                    {
                #if NET9_0
                    }
                #elif NET10_0
                        Shared();
                    }
                #endif
                }
                """
        }, targetFramework: "net9.0;net10.0");
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var outline = store.GetDeclarationsOutline(path, snapshot, false, 100, null)!;
        var versions = outline.Items.Where(item => SymbolId.DocCommentIdOf(item.SymbolId) == "M:C.Version").ToArray();
        Assert.Equal([(4, 4), (6, 6)], versions.Select(item => (item.StartLine, item.EndLine)).ToArray());
        var id = versions[0].SymbolId;
        Assert.Equal(id, versions[1].SymbolId);
        Assert.Equal("int Version() => 9;\n\nint Version() => 10;", store.GetSymbolSource(id, snapshot, ViewKind.Declaration));
        Assert.Equal(2, store.GetSymbolInfo(id, snapshot)!.DeclarationCount);
        var shared = Assert.Single(outline.Items, item => SymbolId.DocCommentIdOf(item.SymbolId) == "M:C.Shared");
        Assert.Equal(1, store.GetSymbolInfo(shared.SymbolId, snapshot)!.DeclarationCount);

        // Two TFM variants can start at the same token and end on different lines.
        var paged = new List<(int StartLine, int EndLine)>();
        OutlineCursor? cursor = null;
        do
        {
            var page = store.GetDeclarationsOutline(path, snapshot, false, 1, cursor)!;
            var item = Assert.Single(page.Items);
            if (SymbolId.DocCommentIdOf(item.SymbolId) == "M:C.Sized")
                paged.Add((item.StartLine, item.EndLine));
            cursor = page.NextCursor is { } token ? Assert.IsType<OutlineCursor>(OutlineCursor.TryDecode(token)) : null;
        } while (cursor != null);
        Assert.Equal([(11, 14), (11, 17)], paged);
    }
}
