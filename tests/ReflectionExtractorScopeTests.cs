using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using DocumentId = Lurp.Workspace.DocumentId;
using Microsoft.CodeAnalysis.CSharp;

namespace Lurp.Tests;

/// <summary>
///     S01-F31: the reflection stage uses the one scope predicate
///     (<c>ExtractionUtils.IsInScope</c>): a syntax tree without a file path has no
///     document to scope by and stays in scope.
/// </summary>
public sealed class ReflectionExtractorScopeTests
{
    [Fact]
    public void TreeWithoutPath_UnderAScope_StaysInScope()
    {
        var tree = CSharpSyntaxTree.ParseText("class C { void M() { var t = typeof(C); } }");
        var compilation = CSharpCompilation.Create("P", [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var inputs = new ProjectExtractionInputs(
            compilation, "snap", new EdgeLocationResolver(new Dictionary<SyntaxTree, DocumentId>(), new HashSet<DocumentId>()),
            new HashSet<DocumentId> { new("Other.cs") }, null, []);

        var edges = new ReflectionExtractor(inputs).Extract();

        Assert.Single(edges, static e => e.Kind == "ReflectionTypeRef");
    }

    [Fact]
    public void NameOfOverloadGroup_OnlyInScopeTree_ExtractsEveryOverload()
    {
        var inTree = CSharpSyntaxTree.ParseText("""
            namespace In;
            public class C
            {
                public void Process(int value) { }
                public void Process(string value) { }
                public string Use() => nameof(Process);
            }
            """, path: "In.cs");
        var outTree = CSharpSyntaxTree.ParseText("""
            namespace Out;
            public class C
            {
                public void Process(int value) { }
                public void Process(string value) { }
                public string Use() => nameof(Process);
            }
            """, path: "Out.cs");
        var compilation = CSharpCompilation.Create("P", [inTree, outTree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var inputs = new ProjectExtractionInputs(
            compilation, "snap",
            new EdgeLocationResolver(
                new Dictionary<SyntaxTree, DocumentId> { [inTree] = new("In.cs"), [outTree] = new("Out.cs") },
                new HashSet<DocumentId>()),
            new HashSet<DocumentId> { new("In.cs") }, null, []);

        var edges = new ReflectionExtractor(inputs).Extract();

        var memberRefs = edges.Where(static e => e.Kind == "ReflectionMemberRef").ToList();
        Assert.Equal(2, memberRefs.Count);
        Assert.All(memberRefs, static e => Assert.Equal("In.cs", e.SourceDocumentPath));
        Assert.Equal(2, memberRefs.Select(static e => e.TargetSymbolId).Distinct(StringComparer.Ordinal).Count());
    }
}
