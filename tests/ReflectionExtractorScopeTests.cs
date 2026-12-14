using Lurp.Storage;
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


public sealed class ReflectionExtractorScopeTests_EfCore : IntegrationTestBase
{
    [Fact]
    public async Task QueryableInclude_WithEfCore10_ScopesToTheBoundEntity()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                            using System.Linq;
                            using Microsoft.EntityFrameworkCore;
                            namespace App;
                            public class BaseOrder { public string BaseNav { get; set; } = ""; }
                            public class Order : BaseOrder
                            {
                                public int Id { get; set; }
                                public string Customer { get; set; } = "";
                                public string Code { get; set; } = "";
                            }
                            public class SpecialOrder : Order { }
                            public class Invoice
                            {
                                public int Id { get; set; }
                                public string Customer { get; set; } = "";
                            }
                            public static class Config
                            {
                                public static IQueryable<Order> Static(IQueryable<Order> q) =>
                                    EntityFrameworkQueryableExtensions.Include(q, "Customer");
                                public static IQueryable<Order> Reduced(IQueryable<Order> q) => q.Include("Customer");
                                public static IQueryable<Order> Named(IQueryable<Order> q) =>
                                    EntityFrameworkQueryableExtensions.Include(navigationPropertyPath: "Code", source: q);
                                public static IQueryable<SpecialOrder> Inherited(IQueryable<SpecialOrder> q) => q.Include("BaseNav");
                                public static IQueryable<Invoice> Reverse(IQueryable<Invoice> q) => q.Include("Customer");
                                public static IQueryable<T> Unresolved<T>(IQueryable<T> q) => q.Include("Customer");
                            }
                            """
        }, ["Microsoft.EntityFrameworkCore@10.0.1"]);
        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, $"global::App.{name}");
        var edges = QueryEdges(snapshot, "ReflectionNameCandidate", Provenance.NameCandidate)
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId))
            .Order()
            .ToList();
        Assert.Equal(
            new[]
            {
                (Id("Config.Static"), Id("Order.Customer")),
                (Id("Config.Reduced"), Id("Order.Customer")),
                (Id("Config.Named"), Id("Order.Code")),
                (Id("Config.Inherited"), Id("BaseOrder.BaseNav")),
                (Id("Config.Reverse"), Id("Invoice.Customer"))
            }.Order(),
            edges);
        Assert.Empty(QueryEdges(snapshot, "ReflectionMemberRef", Provenance.CompilerProved));
    }
}
