using System.Collections.Concurrent;
using Lurp.Shared;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Lurp.Tests;

public sealed class Phase1dPassProofTests : InMemoryTestBase
{
    private static CSharpCompilation BuildCompilation(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator)
            .Where(static path => !string.IsNullOrEmpty(path))
            .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create("Phase1dPassProof", [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static ProjectExtractionInputs Inputs(CSharpCompilation compilation) =>
        new(compilation, "test-snapshot",
            new EdgeLocationResolver(new Dictionary<SyntaxTree, Lurp.Workspace.DocumentId>(), new HashSet<Lurp.Workspace.DocumentId>()), null, null, []);

    private sealed class CountingConsumer : IExecutableBodyConsumer
    {
        internal List<(string Owner, int Start, int Length, int Operations, int Invocations)> Roots { get; } = [];
        internal List<ExecutableBodyRoot> RootInstances { get; } = [];
        internal List<(string Owner, string? Attribute)> Attributes { get; } = [];
        internal List<IOperation> AllOperations { get; } = [];
        internal bool Completed { get; private set; }

        public void OnAttribute(ISymbol owner, AttributeData attribute) =>
            Attributes.Add((owner.Name, attribute.AttributeClass?.Name));

        public void OnBodyRoot(ExecutableBodyRoot root)
        {
            Roots.Add((root.Owner.Name, root.Node.Span.Start, root.Node.Span.Length, root.Operations.Count, root.Invocations.Count));
            RootInstances.Add(root);
            AllOperations.AddRange(root.Operations);
        }

        public void OnComplete() => Completed = true;
    }

    private sealed class ThrowingConsumer : IExecutableBodyConsumer
    {
        internal int BodyRootCalls { get; private set; }
        internal bool Completed { get; private set; }

        public void OnAttribute(ISymbol owner, AttributeData attribute)
        {
        }

        public void OnBodyRoot(ExecutableBodyRoot root)
        {
            BodyRootCalls++;
            throw new InvalidOperationException("consumer boom");
        }

        public void OnComplete() => Completed = true;
    }

    private const string PassSource = """
                                      using System;
                                      namespace N;
                                      public class C
                                      {
                                          [Obsolete]
                                          public void A() { B(); }
                                          public void B() { }
                                          public int F = G();
                                          public static int G() => 1;
                                      }
                                      """;

    [Fact]
    public void Pass_CountsEachRootAndOperationOnce_ForEveryConsumer()
    {
        var pass = new ExecutableBodyPass(Inputs(BuildCompilation(PassSource)));
        var first = new CountingConsumer();
        var second = new CountingConsumer();
        var firstRegistration = pass.Add(first);
        var secondRegistration = pass.Add(second);

        pass.Run();

        Assert.Null(firstRegistration.Failure);
        Assert.Null(secondRegistration.Failure);
        Assert.True(firstRegistration.Completed);
        Assert.True(secondRegistration.Completed);
        Assert.True(first.Completed);
        Assert.True(second.Completed);
        Assert.Equal(["A", "B", "G", "F"], first.Roots.Select(static root => root.Owner).ToList());
        Assert.Equal(first.Roots, second.Roots);
        Assert.Equal([1, 0, 0, 1], first.Roots.Select(static root => root.Invocations).ToList());
        Assert.Equal(4, first.Roots.Select(static root => (root.Start, root.Length)).Distinct().Count());
        Assert.Equal(first.AllOperations.Count,
            first.AllOperations.Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.Equal(first.AllOperations.Count, second.AllOperations.Count);
        Assert.Equal(first.RootInstances.Count, second.RootInstances.Count);
        for (var i = 0; i < first.RootInstances.Count; i++)
            Assert.Same(first.RootInstances[i], second.RootInstances[i]);
        Assert.Equal(new List<(string, string?)> { ("A", "ObsoleteAttribute") }, first.Attributes);
        Assert.Equal(first.Attributes, second.Attributes);
    }

    [Fact]
    public void Pass_ConsumerFault_IsIsolatedToThatConsumer()
    {
        var pass = new ExecutableBodyPass(Inputs(BuildCompilation(PassSource)));
        var counting = new CountingConsumer();
        var throwing = new ThrowingConsumer();
        var countingRegistration = pass.Add(counting);
        var throwingRegistration = pass.Add(throwing);

        pass.Run();

        Assert.Equal("consumer boom", throwingRegistration.Failure?.Message);
        Assert.False(throwingRegistration.Completed);
        Assert.False(throwing.Completed);
        Assert.Equal(1, throwing.BodyRootCalls);
        Assert.Null(countingRegistration.Failure);
        Assert.True(countingRegistration.Completed);
        Assert.Equal(["A", "B", "G", "F"], counting.Roots.Select(static root => root.Owner).ToList());
    }

    [Fact]
    public void Pass_DriverFault_IsRecordedAgainstEveryConsumer()
    {
        CompilationFactExtractor.BodyRootTestFault.Value = (owner, _) =>
        {
            if (owner.Name == "B")
                throw new InvalidOperationException("body root boom");
        };
        try
        {
            var pass = new ExecutableBodyPass(Inputs(BuildCompilation(PassSource)));
            var first = new CountingConsumer();
            var second = new CountingConsumer();
            var firstRegistration = pass.Add(first);
            var secondRegistration = pass.Add(second);

            pass.Run();

            Assert.Equal("body root boom", firstRegistration.Failure?.Message);
            Assert.Equal("body root boom", secondRegistration.Failure?.Message);
            Assert.False(firstRegistration.Completed);
            Assert.False(secondRegistration.Completed);
            Assert.False(first.Completed);
            Assert.False(second.Completed);
            Assert.Equal(["A"], first.Roots.Select(static root => root.Owner).ToList());
            Assert.Equal(["A"], second.Roots.Select(static root => root.Owner).ToList());
        }
        finally
        {
            CompilationFactExtractor.BodyRootTestFault.Value = null;
        }
    }

    [Fact]
    public void TargetOnlyConsumer_ReportsTargetsWithoutBuildingEdges()
    {
        var compilation = BuildCompilation("""
                                           namespace N;
                                           public class Callee { public void Work() { } }
                                           public class Caller { public void Run(Callee c) { c.Work(); } }
                                           """);
        var inputs = Inputs(compilation);
        var context = new MemberEdgeExtractionContext(inputs);
        var run = Assert.Single(compilation.GetTypeByMetadataName("N.Caller")!.GetMembers("Run"));
        var (owner, node) = Assert.Single(ExecutableRoots.BodiesForOwner(context, run));

        var targets = new List<(string Kind, string TargetName)>();
        var targetOnly = new OperationShapeBodyConsumer(
            new OperationShapeExtractor(context),
            onTarget: (_, _, kind, target, _) => targets.Add((kind, target.Name)),
            targetOnly: true);
        ExecutableBodyPass.DispatchRoot(context, owner, node, targetOnly);

        Assert.Empty(targetOnly.Edges);
        Assert.Contains(("Calls", "Work"), targets);

        var emittingTargets = new List<(string Kind, string TargetName)>();
        var emitting = new OperationShapeBodyConsumer(
            new OperationShapeExtractor(context),
            onTarget: (_, _, kind, target, _) => emittingTargets.Add((kind, target.Name)));
        ExecutableBodyPass.DispatchRoot(context, owner, node, emitting);

        Assert.NotEmpty(emitting.Edges);
        Assert.Contains(emitting.Edges, static edge => edge.Kind == "Calls");
        Assert.Equal(targets, emittingTargets);
    }

    [Fact]
    public void ConversionHelpers_NullIdentityNestedAndExplicitInsideImplicit()
    {
        var source = """
                     namespace N;
                     public class Holder
                     {
                         public void M(object o) { }
                         public void Run()
                         {
                             string s = "x";
                             object boxed = "y";
                             M(s);
                             M((string)boxed);
                             object o = (int?)5;
                         }
                     }
                     """;
        var compilation = BuildCompilation(source);
        var model = compilation.GetSemanticModel(compilation.SyntaxTrees.Single());
        var root = compilation.SyntaxTrees.Single().GetRoot();

        Assert.Null(ExtractionUtils.WithoutImplicitConversions(null));
        Assert.Null(ExtractionUtils.WithoutConversions(null));

        var literalArgument = root.DescendantNodes().OfType<LiteralExpressionSyntax>().First();
        var literal = Assert.IsAssignableFrom<ILiteralOperation>(model.GetOperation(literalArgument));
        Assert.Same(literal, ExtractionUtils.WithoutImplicitConversions(literal));
        Assert.Same(literal, ExtractionUtils.WithoutConversions(literal));

        var firstM = root.DescendantNodes().OfType<InvocationExpressionSyntax>().First(static node => node.Expression.ToString() == "M");
        var implicitArgument = Assert.IsAssignableFrom<IInvocationOperation>(model.GetOperation(firstM)).Arguments.Single().Value;
        Assert.IsAssignableFrom<IConversionOperation>(implicitArgument);
        var local = Assert.IsAssignableFrom<ILocalReferenceOperation>(ExtractionUtils.WithoutImplicitConversions(implicitArgument));
        Assert.Equal("s", local.Local.Name);
        Assert.Same(local, ExtractionUtils.WithoutConversions(implicitArgument));

        var secondM = root.DescendantNodes().OfType<InvocationExpressionSyntax>().Skip(1).First(static node => node.Expression.ToString() == "M");
        var explicitInsideImplicit = Assert.IsAssignableFrom<IInvocationOperation>(model.GetOperation(secondM)).Arguments.Single().Value;
        var explicitConversion = Assert.IsAssignableFrom<IConversionOperation>(ExtractionUtils.WithoutImplicitConversions(explicitInsideImplicit));
        Assert.False(explicitConversion.IsImplicit);
        Assert.Equal("string", explicitConversion.Type?.ToDisplayString());
        var operand = Assert.IsAssignableFrom<ILocalReferenceOperation>(ExtractionUtils.WithoutConversions(explicitInsideImplicit));
        Assert.Equal("boxed", operand.Local.Name);

        var declarator = root.DescendantNodes().OfType<VariableDeclaratorSyntax>().Single(static node => node.Identifier.Text == "o");
        var initializerValue = Assert.IsAssignableFrom<IVariableDeclaratorOperation>(model.GetOperation(declarator)).Initializer!.Value;
        var assignmentConversion = Assert.IsAssignableFrom<IConversionOperation>(initializerValue);
        Assert.True(assignmentConversion.IsImplicit);
        Assert.Equal("object", assignmentConversion.Type?.ToDisplayString());
        var nestedExplicit = Assert.IsAssignableFrom<IConversionOperation>(ExtractionUtils.WithoutImplicitConversions(initializerValue));
        Assert.False(nestedExplicit.IsImplicit);
        Assert.Equal("int?", nestedExplicit.Type?.ToDisplayString());
        Assert.IsAssignableFrom<ILiteralOperation>(ExtractionUtils.WithoutConversions(initializerValue));
    }

    [Fact]
    public async Task Reflection_ScansEachTreeOnce()
    {
        var scans = new ConcurrentBag<SyntaxTree>();
        ReflectionExtractor.CandidateScanObserver.Value = tree => scans.Add(tree);
        try
        {
            await ExtractAsync(new Dictionary<string, string>
            {
                ["One.cs"] = """
                             using System;
                             namespace N;
                             public class Target { public void Run() { } }
                             public class User { public void Use() { var m = typeof(Target).GetMethod("Run"); } }
                             """,
                ["Two.cs"] = """
                             using System;
                             namespace N;
                             public class Other
                             {
                                 public void Use() { var m = typeof(Target).GetMethod("Run"); }
                             }
                             """
            });
        }
        finally
        {
            ReflectionExtractor.CandidateScanObserver.Value = null;
        }

        Assert.Equal(2, scans.Count);
        Assert.Equal(2, scans.Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.Equal(
            ["One.cs", "Two.cs"],
            scans.Select(static tree => Path.GetFileName(tree.FilePath)).OrderBy(static name => name, StringComparer.Ordinal).ToList());
    }
}
