using System.Collections.Immutable;
using Lurp.Helpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Lurp.Tests;

public sealed class CompilationHelperAnalyzerTests
{
    [Fact]
    public async Task GetDiagnostics_AnalyzerReferenceThrows_KeepsCompilerDiagnosticsAndWarns()
    {
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), "Poisoned", "Poisoned", LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                analyzerReferences: [new ThrowingAnalyzerReference()]))
            .AddDocument(DocumentId.CreateNewId(projectId), "C.cs", SourceText.From("class C { void M() { int unused; } }"));
        var project = solution.GetProject(projectId)!;
        var compilation = (await project.GetCompilationAsync())!;
        var warnings = new List<string>();

        var diagnostics = CompilationHelper.GetDiagnostics(project, compilation, warnings.Add);

        Assert.Contains(diagnostics, d => d.Id == "CS0168");
        var warning = Assert.Single(warnings);
        Assert.Contains("Poisoned", warning);
        Assert.Contains("poisoned analyzer", warning);
    }

    [Fact]
    public async Task GetDiagnostics_PartialTypeSymbolEnd_RunsAfterMemberOperations()
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateProject(workspace, new SymbolEndAnalyzer(),
            "public partial class Source { public partial event System.Action Changed; }",
            """
            public partial class Source
            {
                public partial event System.Action Changed
                {
                    add { OnSubscribe(); }
                    remove { }
                }
                private static void OnSubscribe() { }
            }
            """);
        var compilation = (await project.GetCompilationAsync())!;

        for (var i = 0; i < 10; i++)
        {
            var rows = CompilationHelper.GetDiagnostics(project, compilation, Assert.Fail);
            Assert.DoesNotContain(rows, row => row.Id is "LURPLATE" or "AD0001");
        }
    }

    [Fact]
    public async Task GetDiagnostics_ReturnsRecordsInCanonicalOrder()
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateProject(workspace, new ReverseOrderAnalyzer(),
            "class A {}\nclass C {}", "class B { void M() { int unused; } }");
        var compilation = (await project.GetCompilationAsync())!;

        var rows = CompilationHelper.GetDiagnostics(project, compilation, Assert.Fail);

        (string?, string, int?, int?)[] expected =
        [
            ("A.cs", "LURPORDER", 0, 6),
            ("A.cs", "LURPORDER", 1, 6),
            ("B.cs", "CS0168", 0, 25)
        ];
        Assert.Equal(expected, rows.Select(r => (r.DocumentPath, r.Id, r.StartLine, r.StartColumn)));
    }

    private static Project CreateProject(AdhocWorkspace workspace, DiagnosticAnalyzer analyzer, string a, string b)
    {
        var id = ProjectId.CreateNewId();
        return workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(id, VersionStamp.Create(), "Test", "Test", LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                metadataReferences: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
                analyzerReferences: [new AnalyzerImageReference([analyzer])]))
            .AddDocument(DocumentId.CreateNewId(id), "A.cs", SourceText.From(a), filePath: "A.cs")
            .AddDocument(DocumentId.CreateNewId(id), "B.cs", SourceText.From(b), filePath: "B.cs")
            .GetProject(id)!;
    }

#pragma warning disable RS1001, RS2008
    private sealed class SymbolEndAnalyzer : DiagnosticAnalyzer
    {
        private static readonly DiagnosticDescriptor Late = new("LURPLATE", "Late invocation",
            "Invocation after symbol end", "Test", DiagnosticSeverity.Warning, true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Late];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSymbolStartAction(start =>
            {
                var ended = false;
                start.RegisterOperationAction(operation =>
                {
                    if (Volatile.Read(ref ended))
                        operation.ReportDiagnostic(Diagnostic.Create(Late, operation.Operation.Syntax.GetLocation()));
                }, OperationKind.Invocation);
                start.RegisterSymbolEndAction(_ => Volatile.Write(ref ended, true));
            }, SymbolKind.NamedType);
        }
    }

    private sealed class ReverseOrderAnalyzer : DiagnosticAnalyzer
    {
        private static readonly DiagnosticDescriptor Order = new("LURPORDER", "Order",
            "Order", "Test", DiagnosticSeverity.Warning, true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Order];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxTreeAction(tree =>
            {
                if (tree.Tree.FilePath != "A.cs")
                    return;

                foreach (var line in tree.Tree.GetText(tree.CancellationToken).Lines.Reverse())
                    tree.ReportDiagnostic(Diagnostic.Create(Order, tree.Tree.GetLocation(new TextSpan(line.Start + 6, 1))));
            });
        }
    }

#pragma warning restore RS1001, RS2008

    private sealed class ThrowingAnalyzerReference : AnalyzerReference
    {
        public override string? FullPath => null;
        public override object Id => "throwing";
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => throw new InvalidOperationException("poisoned analyzer");
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => throw new InvalidOperationException("poisoned analyzer");
    }
}
