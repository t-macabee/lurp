using Lurp.Storage;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Lurp.Tests;

/// <summary>
///     Phase 1 golden tests for the reflection extractors: typeof, nameof, and
///     string-literal name candidates. Pattern B (in-memory compilation).
/// </summary>
public sealed class GoldenReflectionTests : InMemoryTestBase
{
    private const string Doc = "Source.cs";

    private static Dictionary<string, string> One(string source)
    {
        return new Dictionary<string, string> { [Doc] = source };
    }

    [Fact]
    public async Task Activator_ReportsUnknownTargetsOnly()
    {
        var extraction = await ExtractAsync(One("""
            using System;
            using System.Collections.Generic;
            using System.Reflection;

            namespace N;
            public class Foo { }
            public class Box<T> { }
            public static class Use
            {
                public static object Generic() => Activator.CreateInstance<Foo>();
                public static object Constructed<T>() => Activator.CreateInstance<Box<T>>();
                public static object TypeOf() => Activator.CreateInstance(type: (Type)typeof(Foo));
                public static object Variable(Type t) => Activator.CreateInstance(t);
                public static object GenericParameter<T>() => Activator.CreateInstance<T>();
                public static object TypeOfParameter<T>() => Activator.CreateInstance(typeof(T));
                public static object Unbound() => Activator.CreateInstance(typeof(List<>));
                public static object ArrayArgument() => Activator.CreateInstance<Foo[]>();
                public static object ArrayOperand() => Activator.CreateInstance(typeof(Foo[]));
                public static object TypeExpression() => Activator.CreateInstance(typeof(Foo).GetTypeInfo());
                public static object StringName() => Activator.CreateInstance("App", "N.Foo");
            }
            """));

        extraction.AssertDocIdEdgeSetOf("ReflectionTargetUnknown", Provenance.RuntimeUnknown,
            ("M:N.Use.Variable(System.Type)", "M:N.Use.Variable(System.Type)"),
            ("M:N.Use.GenericParameter``1", "M:N.Use.GenericParameter``1"),
            ("M:N.Use.TypeOfParameter``1", "M:N.Use.TypeOfParameter``1"),
            ("M:N.Use.Unbound", "M:N.Use.Unbound"),
            ("M:N.Use.ArrayArgument", "M:N.Use.ArrayArgument"),
            ("M:N.Use.ArrayOperand", "M:N.Use.ArrayOperand"),
            ("M:N.Use.TypeExpression", "M:N.Use.TypeExpression"),
            ("M:N.Use.StringName", "M:N.Use.StringName"));
        extraction.AssertDocIdEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("M:N.Use.StringName", "T:N.Foo"));
    }

    private static void AssertReflectionContract(EdgeRecord edge, string kind, string provenance, string sourceFqn)
    {
        Assert.Equal(kind, edge.Kind);
        Assert.Equal(provenance, edge.Provenance);
        Assert.Equal("reflection-v6", edge.ExtractorVersion);
        Assert.NotNull(edge.SourceDocumentPath);
        Assert.EndsWith(Doc, edge.SourceDocumentPath);
        Assert.Equal(sourceFqn, edge.SourceSymbolId);
    }

    private static void AssertNoNameCandidate(Extraction extraction, string sourceFqn)
    {
        var sourceId = extraction.ResolveId(sourceFqn);
        Assert.DoesNotContain(extraction.Result.Edges,
            e => e.Kind == "ReflectionNameCandidate" && e.SourceSymbolId == sourceId);
    }

    private static void AssertNoNameCandidateTo(Extraction extraction, string sourceFqn, string targetFqn)
    {
        var sourceId = extraction.ResolveId(sourceFqn);
        var targetId = extraction.ResolveId(targetFqn);
        Assert.DoesNotContain(extraction.Result.Edges,
            e => e.Kind == "ReflectionNameCandidate" && e.SourceSymbolId == sourceId && e.TargetSymbolId == targetId);
    }

    private static SymbolInfo NameOfArgument(string source, string argumentText)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator)
            .Where(static path => !string.IsNullOrEmpty(path))
            .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("NameOfProbe", [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var model = compilation.GetSemanticModel(tree);
        foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is IdentifierNameSyntax identifier
                && identifier.Identifier.Text.Equals("nameof", StringComparison.Ordinal)
                && invocation.ArgumentList.Arguments.Count == 1
                && invocation.ArgumentList.Arguments[0].Expression.ToString().Equals(argumentText, StringComparison.Ordinal))
                return model.GetSymbolInfo(invocation.ArgumentList.Arguments[0].Expression);
        }

        throw new InvalidOperationException($"No nameof({argumentText}) in the probe source.");
    }

    private static (SymbolInfo Info, IOperation? Operation) InvocationBinding(string source, string invocationText)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator)
            .Where(static path => !string.IsNullOrEmpty(path))
            .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("InvocationProbe", [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var model = compilation.GetSemanticModel(tree);
        var invocation = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(node => node.ToString().Equals(invocationText, StringComparison.Ordinal));
        return (model.GetSymbolInfo(invocation), model.GetOperation(invocation));
    }

    private static List<EdgeRecord> MemberRefsFrom(Extraction extraction, string sourceFqn)
    {
        var sourceId = extraction.ResolveId(sourceFqn);
        return extraction.Result.Edges
            .Where(e => e.Kind == "ReflectionMemberRef" && e.SourceSymbolId == sourceId)
            .ToList();
    }

    private static string DocIdOf(string symbolId) => symbolId[..symbolId.IndexOf('|', StringComparison.Ordinal)];

    [Fact]
    public async Task ReflectionTypeRef_TypeofExpression()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace N;
                                                public class Target { }
                                                public class User
                                                {
                                                    public void Use() { var t = typeof(Target); }
                                                }
                                                """));

        var edge = extraction.SingleEdge("ReflectionTypeRef", "global::N.User.Use", "global::N.Target");
        AssertReflectionContract(edge, "ReflectionTypeRef", Provenance.CompilerProved,
            extraction.ResolveId("global::N.User.Use"));
    }

    [Fact]
    public async Task ReflectionMemberRef_NameofExpression()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace N;
                                                public class Target
                                                {
                                                    public string Name { get; set; }
                                                }
                                                public class User
                                                {
                                                    public void Use() { var n = nameof(Target.Name); }
                                                }
                                                """));

        var edge = extraction.SingleEdge("ReflectionMemberRef", "global::N.User.Use", "global::N.Target.Name");
        AssertReflectionContract(edge, "ReflectionMemberRef", Provenance.CompilerProved,
            extraction.ResolveId("global::N.User.Use"));
    }

    [Fact]
    public async Task NameOfExpression_DoesNotRecordUnsupportedSyntax()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace N;
                                                public class Target
                                                {
                                                    public string Name { get; set; }
                                                }
                                                public class User
                                                {
                                                    public void Use() { var n = nameof(Target.Name); }
                                                }
                                                """));

        // nameof(...) is fully handled by NameOfReflectionExtractor, so
        // CallsEdgeExtractor must not record it as an unsupported_syntax
        // binding-incompleteness region (which would falsely mark the document's
        // binding region unobservable and flip its empty tiers to "unresolved").
        Assert.DoesNotContain(extraction.Result.BindingIncompleteness,
            r => r.Reason == "unsupported_syntax" && r.DocumentPath?.EndsWith(Doc, StringComparison.Ordinal) == true);

        // The reflection member-reference edge is still emitted for the nameof.
        var edge = extraction.SingleEdge("ReflectionMemberRef", "global::N.User.Use", "global::N.Target.Name");
        AssertReflectionContract(edge, "ReflectionMemberRef", Provenance.CompilerProved,
            extraction.ResolveId("global::N.User.Use"));
    }

    [Fact]
    public async Task ReflectionMemberRef_NameOfOverloadGroup_GivesEveryOverloadRegardlessOfOrder()
    {
        string[] sources =
        [
            """
            namespace N;
            public class C
            {
                public void Process(int value) { }
                public void Process(string value) { }
                public string Use() => nameof(Process);
            }
            """,
            """
            namespace N;
            public class C
            {
                public void Process(string value) { }
                public void Process(int value) { }
                public string Use() => nameof(Process);
            }
            """
        ];

        foreach (var source in sources)
        {
            var info = NameOfArgument(source, "Process");
            Assert.Equal(CandidateReason.MemberGroup, info.CandidateReason);
            Assert.Null(info.Symbol);
            Assert.Equal(2, info.CandidateSymbols.Length);

            var extraction = await ExtractAsync(One(source));
            var edges = MemberRefsFrom(extraction, "global::N.C.Use");
            Assert.Equal(2, edges.Count);
            Assert.Equal(
                ["M:N.C.Process(System.Int32)", "M:N.C.Process(System.String)"],
                edges.Select(e => DocIdOf(e.TargetSymbolId)).OrderBy(docId => docId, StringComparer.Ordinal).ToList());
            Assert.All(edges, edge => AssertReflectionContract(edge, "ReflectionMemberRef", Provenance.CompilerProved,
                extraction.ResolveId("global::N.C.Use")));
            Assert.DoesNotContain(extraction.Result.BindingIncompleteness,
                r => r.DocumentPath?.EndsWith(Doc, StringComparison.Ordinal) == true &&
                     r.Reason is BindingIncompletenessReason.AmbiguousOverload
                         or BindingIncompletenessReason.CompilerError
                         or BindingIncompletenessReason.UnresolvedMetadata
                         or BindingIncompletenessReason.UnsupportedSyntax);
        }
    }

    [Fact]
    public async Task ReflectionMemberRef_NameOfOverloadGroup_ReceiverChainCountedOnce()
    {
        const string source = """
                              namespace N;
                              public class Target
                              {
                                  public void Process(int value) { }
                                  public void Process(string value) { }
                              }
                              public class C
                              {
                                  private readonly Target _holder = new();
                                  public string Use() => nameof(_holder.Process);
                              }
                              """;

        var info = NameOfArgument(source, "_holder.Process");
        Assert.Equal(CandidateReason.MemberGroup, info.CandidateReason);
        Assert.Null(info.Symbol);
        Assert.Equal(2, info.CandidateSymbols.Length);

        var extraction = await ExtractAsync(One(source));
        var edges = MemberRefsFrom(extraction, "global::N.C.Use");
        Assert.Equal(3, edges.Count);
        Assert.Equal(
            ["F:N.C._holder", "M:N.Target.Process(System.Int32)", "M:N.Target.Process(System.String)"],
            edges.Select(e => DocIdOf(e.TargetSymbolId)).OrderBy(docId => docId, StringComparer.Ordinal).ToList());
        var useId = extraction.ResolveId("global::N.C.Use");
        Assert.DoesNotContain(extraction.Result.Edges,
            edge => edge.SourceSymbolId == useId && edge.Kind is "Reads" or "Writes");
    }

    [Fact]
    public async Task ReflectionMemberRef_NameOfAmbiguousImport_RecordsOneSiteAndNoProvedEdge()
    {
        const string source = """
                              namespace A { public class Shared { } }
                              namespace B { public class Shared { } }
                              namespace N
                              {
                                  using A;
                                  using B;
                                  public class C { public string Use() => nameof(Shared); }
                              }
                              """;

        var info = NameOfArgument(source, "Shared");
        Assert.Equal(CandidateReason.Ambiguous, info.CandidateReason);
        Assert.Null(info.Symbol);
        Assert.Equal(2, info.CandidateSymbols.Length);

        var extraction = await ExtractAsync(One(source));
        Assert.Empty(MemberRefsFrom(extraction, "global::N.C.Use"));

        var record = Assert.Single(extraction.Result.BindingIncompleteness,
            r => r.DocumentPath?.EndsWith(Doc, StringComparison.Ordinal) == true &&
                 r.Reason == BindingIncompletenessReason.AmbiguousOverload);
        Assert.Equal(1, record.Count);
    }

    [Fact]
    public async Task ReflectionMemberRef_NameOfMissingMember_RecordsOneSiteAndNoProvedEdge()
    {
        const string source = """
                              namespace N;
                              public class C { public string Use() => nameof(Missing); }
                              """;

        var info = NameOfArgument(source, "Missing");
        Assert.Null(info.Symbol);
        Assert.Empty(info.CandidateSymbols);

        var extraction = await ExtractAsync(One(source));
        Assert.Empty(MemberRefsFrom(extraction, "global::N.C.Use"));

        var record = Assert.Single(extraction.Result.BindingIncompleteness,
            r => r.DocumentPath?.EndsWith(Doc, StringComparison.Ordinal) == true &&
                 r.Reason == BindingIncompletenessReason.CompilerError);
        Assert.Equal(1, record.Count);
    }

    [Fact]
    public async Task ReflectionMemberRef_NameOfSingleAndExternalMembers_AndNonNameOfCall()
    {
        const string source = """
                              using System;
                              namespace N;
                              public class C
                              {
                                  public void Process(int value) { }
                                  public void Single() { }
                                  public string UseSingle() => nameof(Single);
                                  public string UseExternal() => nameof(DateTime.Now);
                                  public void CallOnly() => Process(1);
                              }
                              """;

        var singleInfo = NameOfArgument(source, "Single");
        Assert.Equal(CandidateReason.MemberGroup, singleInfo.CandidateReason);
        Assert.Null(singleInfo.Symbol);
        Assert.Single(singleInfo.CandidateSymbols);
        Assert.NotNull(NameOfArgument(source, "DateTime.Now").Symbol);

        var extraction = await ExtractAsync(One(source));

        var single = extraction.SingleEdge("ReflectionMemberRef", "global::N.C.UseSingle", "global::N.C.Single");
        AssertReflectionContract(single, "ReflectionMemberRef", Provenance.CompilerProved,
            extraction.ResolveId("global::N.C.UseSingle"));

        var external = MemberRefsFrom(extraction, "global::N.C.UseExternal");
        var externalEdge = Assert.Single(external);
        Assert.Equal(Provenance.CompilerProved, externalEdge.Provenance);
        var filtered = Assert.Single(extraction.Result.BindingIncompleteness,
            r => r.DocumentPath?.EndsWith(Doc, StringComparison.Ordinal) == true &&
                 r.Reason == BindingIncompletenessReason.FilteredExternal);
        Assert.True(filtered.Count >= 1, $"expected a filtered_external site, found {filtered.Count}");

        Assert.Empty(MemberRefsFrom(extraction, "global::N.C.CallOnly"));
    }

    [Fact]
    public async Task ReflectionMemberRef_NameOfExternalOverloadGroup_GivesEveryCandidateOnce()
    {
        const string source = """
                              using System;
                              namespace N;
                              public class C { public string Use() => nameof(String.Concat); }
                              """;

        var info = NameOfArgument(source, "String.Concat");
        Assert.Equal(CandidateReason.MemberGroup, info.CandidateReason);
        Assert.Null(info.Symbol);
        Assert.True(info.CandidateSymbols.Length > 2,
            $"expected an external overload group, found {info.CandidateSymbols.Length} candidates");

        var extraction = await ExtractAsync(One(source));
        var edges = MemberRefsFrom(extraction, "global::N.C.Use");
        Assert.Equal(info.CandidateSymbols.Length, edges.Count);
        Assert.Equal(edges.Count, edges.Select(e => e.TargetSymbolId).Distinct(StringComparer.Ordinal).Count());
        Assert.All(edges, edge => Assert.Equal(Provenance.CompilerProved, edge.Provenance));

        var filtered = Assert.Single(extraction.Result.BindingIncompleteness,
            r => r.DocumentPath?.EndsWith(Doc, StringComparison.Ordinal) == true &&
                 r.Reason == BindingIncompletenessReason.FilteredExternal);
        Assert.True(filtered.Count >= 1, $"expected a filtered_external site, found {filtered.Count}");
    }

    [Fact]
    public async Task ReflectionEdges_AreOwnedByTheMemberThatRunsTheCode()
    {
        var extraction = await ExtractAsync(One("""
                                                using System;
                                                namespace N;
                                                public class Pb8Idx { } public class Pb8Op { } public class Pb8Tail { } public class Pb8Ev { }
                                                public class Pb8OnType { } public class Pb8OnMethod { } public class Pb8Multi1 { } public class Pb8Multi2 { }
                                                public class Pb8Acc { } public class Pb8Prop { } public class Pb8Init { }
                                                public sealed class Pb8Attr : Attribute { public Pb8Attr(Type t) { } }
                                                [Pb8Attr(typeof(Pb8OnType))]
                                                public class Refl8
                                                {
                                                    public Type this[int i] => typeof(Pb8Idx);
                                                    public static Type operator +(Refl8 a, Refl8 b) => typeof(Pb8Op);
                                                    ~Refl8() { var t = typeof(Pb8Tail); }
                                                    public event Action Ev { add { var t = typeof(Pb8Ev); } remove { } }
                                                    public object F1 = typeof(Pb8Multi1), F2 = typeof(Pb8Multi2);
                                                    public Type P2 { get { return typeof(Pb8Acc); } }
                                                    public Type P1 => typeof(Pb8Prop);
                                                    public Type P3 { get; } = typeof(Pb8Init);
                                                    [Pb8Attr(typeof(Pb8OnMethod))]
                                                    public void Mark() { }
                                                    public string N1 => nameof(P2);
                                                    public object M1 => typeof(Refl8).GetMethod("Mark");
                                                }
                                                """));

        // D8, D20: the member that runs the code owns the fact. An accessor owns its body (an
        // expression-bodied property or indexer included), each variable owns its own initializer,
        // a property owns its initializer, the type owns a type attribute, and a member owns its
        // attribute.
        extraction.AssertDocIdEdgeSet("ReflectionTypeRef",
            ("M:N.Refl8.get_Item(System.Int32)", "T:N.Pb8Idx"),
            ("M:N.Refl8.op_Addition(N.Refl8,N.Refl8)", "T:N.Pb8Op"),
            ("M:N.Refl8.Finalize", "T:N.Pb8Tail"),
            ("M:N.Refl8.add_Ev(System.Action)", "T:N.Pb8Ev"),
            ("T:N.Refl8", "T:N.Pb8OnType"),
            ("F:N.Refl8.F1", "T:N.Pb8Multi1"),
            ("F:N.Refl8.F2", "T:N.Pb8Multi2"),
            ("M:N.Refl8.get_P2", "T:N.Pb8Acc"),
            ("M:N.Refl8.get_P1", "T:N.Pb8Prop"),
            ("P:N.Refl8.P3", "T:N.Pb8Init"),
            ("M:N.Refl8.Mark", "T:N.Pb8OnMethod"),
            ("M:N.Refl8.get_M1", "T:N.Refl8"));
        extraction.AssertDocIdEdgeSet("ReflectionMemberRef", ("M:N.Refl8.get_N1", "P:N.Refl8.P2"));
        extraction.AssertDocIdEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("M:N.Refl8.get_M1", "M:N.Refl8.Mark"));
        extraction.AssertDocIdEdgeSetOf("ReflectionTargetUnknown", Provenance.RuntimeUnknown,
            ("M:N.Refl8.get_M1", "M:N.Refl8.get_M1"));
    }

    [Fact]
    public async Task UnresolvableInvocation_StillRecordsCompilerError()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace N;
                                                public class User
                                                {
                                                    public void Use() { MissingMethod(); }
                                                }
                                                """));

        // A genuinely unresolvable invocation must still record a binding
        // incompleteness for the document — compiler_error (CS0103), not
        // unsupported_syntax — proving the nameof skip does not over-broaden
        // to every invocation without a method symbol.
        Assert.Contains(extraction.Result.BindingIncompleteness,
            r => r.DocumentPath?.EndsWith(Doc, StringComparison.Ordinal) == true && r.Reason == "compiler_error");
    }

    [Fact]
    public async Task BareStringLiteral_DoesNotEmitCandidate()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace N;
                                                public class Target { }
                                                public class User
                                                {
                                                    public void Use() { var name = "Target"; }
                                                }
                                                """));

        AssertNoNameCandidate(extraction, "global::N.User.Use");
    }

    [Fact]
    public async Task TypeGetType_MatchesTheNamespaceQualifiedName()
    {
        var extraction = await ExtractAsync(One("""
                                                using System;
                                                namespace N;
                                                public class Target { }
                                                public class User
                                                {
                                                    public void Use() { var t = Type.GetType("N.Target"); }
                                                    public void UseSimpleName() { var t = Type.GetType("Target"); }
                                                }
                                                """));

        // D144 (.NET docs, Type.GetType(String)): the name is namespace-qualified; a simple name
        // finds only a type of the global namespace, so "Target" does not bind N.Target.
        var edge = extraction.SingleEdge("ReflectionNameCandidate", "global::N.User.Use", "global::N.Target",
            Provenance.NameCandidate);
        AssertReflectionContract(edge, "ReflectionNameCandidate", Provenance.NameCandidate,
            extraction.ResolveId("global::N.User.Use"));
        AssertNoNameCandidate(extraction, "global::N.User.UseSimpleName");
    }

    [Fact]
    public async Task AllThreeReflectionKinds_FromOneSource()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace N;
                                                public class Target
                                                {
                                                    public string Name { get; set; }
                                                    public void Run() { }
                                                }
                                                public class User
                                                {
                                                    public void Use()
                                                    {
                                                        var t = typeof(Target);
                                                        var n = nameof(Target.Name);
                                                        var m = typeof(Target).GetMethod("Run");
                                                    }
                                                }
                                                """));

        var sourceId = extraction.ResolveId("global::N.User.Use");
        var targetTypeId = extraction.ResolveId("global::N.Target");
        var typeRefs = extraction.Result.Edges
            .Where(e => e.Kind == "ReflectionTypeRef" && e.SourceSymbolId == sourceId && e.TargetSymbolId == targetTypeId)
            .ToList();
        Assert.Equal(2, typeRefs.Count);
        Assert.All(typeRefs, edge => Assert.Equal("compiler_proved", edge.Provenance));

        var memberRef = extraction.SingleEdge("ReflectionMemberRef", "global::N.User.Use", "global::N.Target.Name");
        Assert.Equal("compiler_proved", memberRef.Provenance);

        var nameCandidate = extraction.SingleEdge("ReflectionNameCandidate", "global::N.User.Use", "global::N.Target.Run",
            Provenance.NameCandidate);
        Assert.Equal("reflection-v6", nameCandidate.ExtractorVersion);
    }

    [Fact]
    public async Task GetMethodLiteral_InsideCollectionInitializer_RecordsNameCandidate()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.Collections.Generic;
                                                using System.Reflection;
                                                namespace N;
                                                public class Target { public void Run() { } }
                                                public class User
                                                {
                                                    public void Use()
                                                    {
                                                        var list = new List<MethodInfo?> { typeof(Target).GetMethod("Run") };
                                                    }
                                                }
                                                """));

        var edge = extraction.SingleEdge("ReflectionNameCandidate", "global::N.User.Use", "global::N.Target.Run",
            Provenance.NameCandidate);
        AssertReflectionContract(edge, "ReflectionNameCandidate", Provenance.NameCandidate,
            extraction.ResolveId("global::N.User.Use"));
    }

    [Fact]
    public async Task GetMethodNonLiteral_InsideCollectionInitializer_RecordsTargetUnknown()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.Collections.Generic;
                                                using System.Reflection;
                                                namespace N;
                                                public class Target { public void Run() { } }
                                                public class User
                                                {
                                                    public void Use(string name)
                                                    {
                                                        var list = new List<MethodInfo?> { typeof(Target).GetMethod(name) };
                                                    }
                                                }
                                                """));

        extraction.SingleEdge("ReflectionTargetUnknown", "global::N.User.Use", "global::N.User.Use",
            Provenance.RuntimeUnknown);
    }

    [Fact]
    public async Task PropertyChangedConstruction_InsideCollectionInitializer_RecordsNameCandidate()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.Collections.Generic;
                                                using System.ComponentModel;
                                                namespace N;
                                                public class Vm
                                                {
                                                    public string Title { get; set; } = "";
                                                    public void Use()
                                                    {
                                                        var list = new List<PropertyChangedEventArgs> { new PropertyChangedEventArgs("Title") };
                                                    }
                                                }
                                                """));

        var edge = extraction.SingleEdge("ReflectionNameCandidate", "global::N.Vm.Use", "global::N.Vm.Title",
            Provenance.NameCandidate);
        AssertReflectionContract(edge, "ReflectionNameCandidate", Provenance.NameCandidate,
            extraction.ResolveId("global::N.Vm.Use"));
    }

    [Fact]
    public async Task PropertyChangedLiteral_NamesOnlyAProperty()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.ComponentModel;
                                                namespace N;
                                                public class AccessController
                                                {
                                                    public void Login()
                                                    {
                                                        var x = new PropertyChangedEventArgs("Login");
                                                    }
                                                    public void Logout()
                                                    {
                                                        var y = new PropertyChangedEventArgs("Logout");
                                                    }
                                                }
                                                """));

        // D143 (.NET docs, PropertyChangedEventArgs.PropertyName): the name is the name of a
        // property. Login and Logout are methods, so neither literal is a candidate.
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate);
    }

    [Fact]
    public async Task NameCandidate_ToItsOwnOwner_IsRecorded()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.ComponentModel;
                                                namespace N;
                                                public class Refl38
                                                {
                                                    public void Run() { typeof(Refl38).GetMethod("Run"); }
                                                    public void Other() { typeof(Refl38).GetMethod("Run"); }
                                                }
                                                public class Vm38 : INotifyPropertyChanged
                                                {
                                                    public event PropertyChangedEventHandler? PropertyChanged;
                                                    public string Name
                                                    {
                                                        get => "";
                                                        set { PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Name")); }
                                                    }
                                                    public void Touch() { PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Name")); }
                                                }
                                                """));

        // D13, D134: no extractor drops an edge from a member to itself; the readers ignore it.
        // D20: the setter owns its body, so its candidate starts at the setter.
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.Refl38.Other", "global::N.Refl38.Run"),
            ("global::N.Refl38.Run", "global::N.Refl38.Run"),
            ("global::N.Vm38.Name.set", "global::N.Vm38.Name"),
            ("global::N.Vm38.Touch", "global::N.Vm38.Name"));
    }

    [Fact]
    public async Task ShortMemberName_IsACandidate()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace Microsoft.EntityFrameworkCore.Metadata.Builders
                                                {
                                                    public class EntityTypeBuilder<T>
                                                    {
                                                        public void HasKey(params string[] names) { }
                                                    }
                                                }
                                                namespace N
                                                {
                                                    using Microsoft.EntityFrameworkCore.Metadata.Builders;
                                                    public class Order
                                                    {
                                                        public int Id { get; set; }
                                                        public int X { get; set; }
                                                    }
                                                    public class User
                                                    {
                                                        public void Use() { var p = typeof(Order).GetProperty("X"); }
                                                        public void Configure(EntityTypeBuilder<Order> b) { b.HasKey("Id"); }
                                                    }
                                                }
                                                """));

        // D17: no length cutoff. GetProperty("X") binds the property X (.NET reflection docs), and
        // EF Core HasKey("Id") names the key property Id.
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.User.Configure", "global::N.Order.Id"),
            ("global::N.User.Use", "global::N.Order.X"));
    }

    [Fact]
    public async Task MemberLookups_MatchCaseAndMemberKind()
    {
        var extraction = await ExtractAsync(One("""
                                                using System;
                                                using System.Reflection;
                                                namespace N;
                                                public class K12
                                                {
                                                    public void Run() { }
                                                    public string Code { get; set; } = "";
                                                    public int Counter;
                                                    public event Action? Changed;
                                                    public class Inner { }
                                                }
                                                public class User
                                                {
                                                    public void Case() { typeof(K12).GetMethod("run"); typeof(K12).GetMethod("RUN"); }
                                                    public void IgnoreCase() { typeof(K12).GetMethod("run", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase); }
                                                    public void MethodOnProperty() { typeof(K12).GetMethod("Code"); }
                                                    public void PropertyOnMethod() { typeof(K12).GetProperty("Run"); }
                                                    public void MethodOnField() { typeof(K12).GetMethod("Counter"); }
                                                    public void Kinds()
                                                    {
                                                        typeof(K12).GetMethod("Run");
                                                        typeof(K12).GetProperty("Code");
                                                        typeof(K12).GetField("Counter");
                                                        typeof(K12).GetEvent("Changed");
                                                        typeof(K12).GetNestedType("Inner");
                                                    }
                                                    public void AnyKind() { typeof(K12).GetMember("Counter"); }
                                                }
                                                """));

        // D21 (.NET reflection docs): the name matches case-sensitively unless the call passes
        // BindingFlags.IgnoreCase, and GetMethod, GetProperty, GetField, GetEvent and GetNestedType
        // each bind only their member kind. GetMember binds any member.
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.User.AnyKind", "global::N.K12.Counter"),
            ("global::N.User.IgnoreCase", "global::N.K12.Run"),
            ("global::N.User.Kinds", "global::N.K12.Changed"),
            ("global::N.User.Kinds", "global::N.K12.Code"),
            ("global::N.User.Kinds", "global::N.K12.Counter"),
            ("global::N.User.Kinds", "global::N.K12.Inner"),
            ("global::N.User.Kinds", "global::N.K12.Run"));
    }

    [Fact]
    public async Task RuntimeNameApis_AreSinksByTheirBoundMethod()
    {
        var extraction = await ExtractAsync(One("""
                                                using System;
                                                using System.Reflection;
                                                namespace N;
                                                public interface IRefl { }
                                                public class Refl : IRefl
                                                {
                                                    public void Target() { }
                                                    public int Value { get; set; }
                                                }
                                                public class Base10 { public void Inherited() { } }
                                                public class Der10 : Base10 { }
                                                public class Type2 { public object GetType(string name) => name; }
                                                public class Holder
                                                {
                                                    public Type2 Type => new Type2();
                                                    public void MakeGenericMethod(System.Type t) { }
                                                    public void Fake() { Type.GetType("N.Refl"); MakeGenericMethod(typeof(int)); }
                                                }
                                                public class User
                                                {
                                                    public void Iface() { typeof(Refl).GetInterface("IRefl"); }
                                                    public void Runtime() { typeof(Refl).GetRuntimeMethod("Target", Type.EmptyTypes); typeof(Refl).GetRuntimeProperty("Value"); }
                                                    public void Declared() { typeof(Refl).GetTypeInfo().GetDeclaredMethod("Target"); typeof(Der10).GetTypeInfo().GetDeclaredMethod("Inherited"); }
                                                    public void Inherit() { typeof(Der10).GetMethod("Inherited"); }
                                                    public void ByName() { Type.GetType("N.Refl"); Type.GetType("Refl"); Type.GetType("N.Refl, App"); }
                                                }
                                                """));

        // D36, D143: a sink is the bound runtime API (Type.GetInterface, RuntimeReflectionExtensions,
        // TypeInfo.GetDeclared*), not a member name in the syntax, so Holder's own GetType and
        // MakeGenericMethod are no sinks. GetMethod also finds an inherited public method; a
        // GetDeclared* call finds only a member that the type declares (.NET reflection docs).
        // D144: Type.GetType reads a namespace-qualified name, optionally assembly-qualified.
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.User.ByName", "global::N.Refl"),
            ("global::N.User.Declared", "global::N.Refl.Target"),
            ("global::N.User.Iface", "global::N.IRefl"),
            ("global::N.User.Inherit", "global::N.Base10.Inherited"),
            ("global::N.User.Runtime", "global::N.Refl.Target"),
            ("global::N.User.Runtime", "global::N.Refl.Value"));
        extraction.AssertEdgeSetOf("ReflectionTargetUnknown", Provenance.RuntimeUnknown,
            ("global::N.User.ByName", "global::N.User.ByName"),
            ("global::N.User.Declared", "global::N.User.Declared"),
            ("global::N.User.Iface", "global::N.User.Iface"),
            ("global::N.User.Inherit", "global::N.User.Inherit"),
            ("global::N.User.Runtime", "global::N.User.Runtime"));
    }

    [Fact]
    public async Task TypeGetProperty_WithoutKnownType_EmitsAllMatchingMembersInSymbolIdOrder()
    {
        var extraction = await ExtractAsync(One("""
                                                using System;
                                                namespace N;
                                                public class TypeA
                                                {
                                                    public string Name { get; set; }
                                                }
                                                public class TypeB
                                                {
                                                    public string Name { get; set; }
                                                }
                                                public class User
                                                {
                                                    public void Use(Type t)
                                                    {
                                                        var s = t.GetProperty("Name");
                                                    }
                                                }
                                                """));

        var userUseId = extraction.ResolveId("global::N.User.Use");
        var edges = extraction.Result.Edges
            .Where(e => e.Kind == "ReflectionNameCandidate" && e.SourceSymbolId == userUseId)
            .ToList();

        Assert.Equal(2, edges.Count);
        Assert.All(edges, e =>
        {
            AssertReflectionContract(e, "ReflectionNameCandidate", Provenance.NameCandidate, userUseId);
        });

        var idA = extraction.ResolveId("global::N.TypeA.Name");
        var idB = extraction.ResolveId("global::N.TypeB.Name");

        var expectedIds = new[] { idA, idB }.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedIds[0], edges[0].TargetSymbolId);
        Assert.Equal(expectedIds[1], edges[1].TargetSymbolId);
    }

    [Fact]
    public async Task TypeMemberLookups_OnTypeof_LimitCandidatesToTheKnownType()
    {
        var extraction = await ExtractAsync(One("""
                                                using System;
                                                namespace N;
                                                public class Owner
                                                {
                                                    public class Inner { }
                                                    public void Run() { }
                                                    public string Code { get; set; }
                                                }
                                                public class Other
                                                {
                                                    public class Inner { }
                                                    public void Run() { }
                                                    public string Code { get; set; }
                                                }
                                                public class User
                                                {
                                                    public void Use()
                                                    {
                                                        var m = typeof(Owner).GetMethod("Run");
                                                        var p = typeof(Owner).GetProperty("Code");
                                                        var t = typeof(Owner).GetNestedType("Inner");
                                                    }
                                                }
                                                """));

        var userId = extraction.ResolveId("global::N.User.Use");
        var edges = extraction.Result.Edges
            .Where(e => e.Kind == "ReflectionNameCandidate" && e.SourceSymbolId == userId)
            .ToList();

        Assert.Equal(3, edges.Count);
        Assert.Contains(edges, e => e.TargetSymbolId == extraction.ResolveId("global::N.Owner.Run"));
        Assert.Contains(edges, e => e.TargetSymbolId == extraction.ResolveId("global::N.Owner.Code"));
        Assert.Contains(edges, e => e.TargetSymbolId == extraction.ResolveId("global::N.Owner.Inner"));
        Assert.DoesNotContain(edges, e => e.TargetSymbolId == extraction.ResolveId("global::N.Other.Run"));
        Assert.DoesNotContain(edges, e => e.TargetSymbolId == extraction.ResolveId("global::N.Other.Code"));
        Assert.DoesNotContain(edges, e => e.TargetSymbolId == extraction.ResolveId("global::N.Other.Inner"));
    }

    [Fact]
    public async Task ReflectionNameCandidate_MemberOfNestedType()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace N;
                                                public class Owner
                                                {
                                                    public class Inner
                                                    {
                                                        public void Run() { }
                                                    }
                                                }
                                                public class User
                                                {
                                                    public void Use()
                                                    {
                                                        var m = typeof(Owner.Inner).GetMethod("Run");
                                                    }
                                                }
                                                """));

        extraction.SingleEdge("ReflectionNameCandidate", "global::N.User.Use", "global::N.Owner.Inner.Run",
            Provenance.NameCandidate);
    }

    [Fact]
    public async Task PropertyChangedEventArgs_LimitsCandidateToContainingType()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.ComponentModel;
                                                namespace N;
                                                public class User
                                                {
                                                    public string Name { get; set; }
                                                    public void Use()
                                                    {
                                                        var e = new PropertyChangedEventArgs("Name");
                                                    }
                                                }
                                                public class Target
                                                {
                                                    public string Name { get; set; }
                                                }
                                                """));

        var edge = extraction.SingleEdge("ReflectionNameCandidate", "global::N.User.Use", "global::N.User.Name",
            Provenance.NameCandidate);
        AssertReflectionContract(edge, "ReflectionNameCandidate", Provenance.NameCandidate,
            extraction.ResolveId("global::N.User.Use"));
        AssertNoNameCandidateTo(extraction, "global::N.User.Use", "global::N.Target.Name");
    }

    [Fact]
    public async Task CallerMemberNameArgument_LimitsCandidateToContainingType()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.Runtime.CompilerServices;
                                                namespace N;
                                                public class User
                                                {
                                                    public string Name { get; set; }
                                                    public void Notify([CallerMemberName] string propertyName = null)
                                                    {
                                                    }
                                                    public void Use()
                                                    {
                                                        Notify("Name");
                                                    }
                                                }
                                                public class Target
                                                {
                                                    public string Name { get; set; }
                                                }
                                                """));

        var edge = extraction.SingleEdge("ReflectionNameCandidate", "global::N.User.Use", "global::N.User.Name",
            Provenance.NameCandidate);
        AssertReflectionContract(edge, "ReflectionNameCandidate", Provenance.NameCandidate,
            extraction.ResolveId("global::N.User.Use"));
        AssertNoNameCandidateTo(extraction, "global::N.User.Use", "global::N.Target.Name");
    }

    [Fact]
    public async Task EntityBuilderStringApi_LimitsCandidateToEntityType()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace Microsoft.EntityFrameworkCore.Metadata.Builders
                                                {
                                                    public class EntityTypeBuilder<T>
                                                    {
                                                        public void Property(string name) { }
                                                        public void HasKey(params string[] names) { }
                                                    }
                                                }
                                                namespace N
                                                {
                                                    using Microsoft.EntityFrameworkCore.Metadata.Builders;
                                                    public class Order
                                                    {
                                                        public int Key { get; set; }
                                                        public string Code { get; set; }
                                                    }
                                                    public class Other
                                                    {
                                                        public int Key { get; set; }
                                                        public string Code { get; set; }
                                                    }
                                                    public class Config
                                                    {
                                                        public void Configure(EntityTypeBuilder<Order> b)
                                                        {
                                                            b.Property("Code");
                                                            b.HasKey("Key");
                                                        }
                                                    }
                                                }
                                                """));

        var codeEdge = extraction.SingleEdge("ReflectionNameCandidate", "global::N.Config.Configure",
            "global::N.Order.Code", Provenance.NameCandidate);
        AssertReflectionContract(codeEdge, "ReflectionNameCandidate", Provenance.NameCandidate,
            extraction.ResolveId("global::N.Config.Configure"));

        extraction.SingleEdge("ReflectionNameCandidate", "global::N.Config.Configure", "global::N.Order.Key",
            Provenance.NameCandidate);
        AssertNoNameCandidateTo(extraction, "global::N.Config.Configure", "global::N.Other.Code");
        AssertNoNameCandidateTo(extraction, "global::N.Config.Configure", "global::N.Other.Key");
    }

    [Fact]
    public async Task QueryableIncludeArgument_LimitsCandidateToReceiverElementType()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.Linq;
                                                namespace Microsoft.EntityFrameworkCore
                                                {
                                                    public static class EntityFrameworkQueryableExtensions
                                                    {
                                                        public static void Include<T>(this IQueryable<T> source, string navigationPropertyPath) { }
                                                    }
                                                }
                                                namespace N
                                                {
                                                    using System.Linq;
                                                    using Microsoft.EntityFrameworkCore;
                                                    public class Order
                                                    {
                                                        public string Code { get; set; }
                                                    }
                                                    public class Other
                                                    {
                                                        public string Code { get; set; }
                                                    }
                                                    public class Config
                                                    {
                                                        public void Configure(IQueryable<Order> orders)
                                                        {
                                                            orders.Include("Code");
                                                        }
                                                    }
                                                }
                                                """));

        extraction.SingleEdge("ReflectionNameCandidate", "global::N.Config.Configure", "global::N.Order.Code",
            Provenance.NameCandidate);
        AssertNoNameCandidateTo(extraction, "global::N.Config.Configure", "global::N.Other.Code");
    }

    [Fact]
    public async Task QueryableInclude_StaticReducedAndNamedArgumentsUseBoundEntity()
    {
        var extraction = await ExtractAsync(One("""
                                                using System;
                                                using System.Linq;
                                                using System.Linq.Expressions;
                                                namespace Microsoft.EntityFrameworkCore
                                                {
                                                    public static class EntityFrameworkQueryableExtensions
                                                    {
                                                        public static IQueryable<T> Include<T>(this IQueryable<T> source, string navigationPropertyPath) => source;
                                                        public static IQueryable<T> Include<T, TProperty>(this IQueryable<T> source, Expression<Func<T, TProperty>> navigationPropertyPath) => source;
                                                    }
                                                }
                                                namespace N
                                                {
                                                    using Microsoft.EntityFrameworkCore;
                                                    public class Another { public string Customer { get; set; } = ""; }
                                                    public class Invoice { public string Customer { get; set; } = ""; }
                                                    public class BaseOrder { public string BaseNav { get; set; } = ""; }
                                                    public class Order : BaseOrder
                                                    {
                                                        public string Customer { get; set; } = "";
                                                        public string Code { get; set; } = "";
                                                    }
                                                    public class SpecialOrder : Order { }
                                                    public static class WrongExtensions
                                                    {
                                                        public static IQueryable<T> Include<T>(IQueryable<T> source, string name) => source;
                                                    }
                                                    public class Config
                                                    {
                                                        public void Reduced(IQueryable<Order> q) => q.Include("Customer");
                                                        public void Static(IQueryable<Order> q) => EntityFrameworkQueryableExtensions.Include(q, "Customer");
                                                        public void Qualified(IQueryable<Order> q) => EntityFrameworkQueryableExtensions.Include<Order>(q, "Code");
                                                        public void Named(IQueryable<Order> q) =>
                                                            EntityFrameworkQueryableExtensions.Include(navigationPropertyPath: "Customer", source: q);
                                                        public void Inherited(IQueryable<SpecialOrder> q) => q.Include("BaseNav");
                                                        public void Reverse(IQueryable<Invoice> q) => q.Include("Customer");
                                                        public void Wrong(IQueryable<Order> q) => WrongExtensions.Include(q, "Customer");
                                                        public void Lambda(IQueryable<Order> q) => q.Include(o => o.Customer);
                                                        public void Unresolved<T>(IQueryable<T> q) => q.Include("Customer");
                                                    }
                                                }
                                                """));

        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.Config.Reduced", "global::N.Order.Customer"),
            ("global::N.Config.Static", "global::N.Order.Customer"),
            ("global::N.Config.Qualified", "global::N.Order.Code"),
            ("global::N.Config.Named", "global::N.Order.Customer"),
            ("global::N.Config.Inherited", "global::N.BaseOrder.BaseNav"),
            ("global::N.Config.Reverse", "global::N.Invoice.Customer"));
        Assert.DoesNotContain(extraction.Result.Edges, edge => edge.Kind == "ReflectionMemberRef");
    }

    [Fact]
    public async Task UntypedEntityBuilderSnapshot_DoesNotEmitCandidate()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace Microsoft.EntityFrameworkCore.Metadata.Builders
                                                {
                                                    public class EntityTypeBuilder
                                                    {
                                                        public void Property(string name) { }
                                                    }
                                                }
                                                namespace N
                                                {
                                                    using Microsoft.EntityFrameworkCore.Metadata.Builders;
                                                    public class Order
                                                    {
                                                        public int Key { get; set; }
                                                    }
                                                    public class Snapshot
                                                    {
                                                        public void Build(EntityTypeBuilder b)
                                                        {
                                                            b.Property("Key");
                                                        }
                                                    }
                                                }
                                                """));

        AssertNoNameCandidate(extraction, "global::N.Snapshot.Build");
    }

    [Fact]
    public async Task ForeignKeyAndInverseProperty_LimitCandidatesToContainingType()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.ComponentModel.DataAnnotations.Schema;
                                                namespace N;
                                                public class User
                                                {
                                                    public int UserKey { get; set; }
                                                    [ForeignKey("UserKey")]
                                                    public int? ManagerKey { get; set; }
                                                }
                                                public class Profile
                                                {
                                                    public string Bio { get; set; }
                                                    [InverseProperty("Bio")]
                                                    public User Owner { get; set; }
                                                }
                                                public class Other
                                                {
                                                    public int UserKey { get; set; }
                                                    public string Bio { get; set; }
                                                }
                                                """));

        extraction.SingleEdge("ReflectionNameCandidate", "global::N.User.ManagerKey", "global::N.User.UserKey",
            Provenance.NameCandidate);
        extraction.SingleEdge("ReflectionNameCandidate", "global::N.Profile.Owner", "global::N.Profile.Bio",
            Provenance.NameCandidate);
        AssertNoNameCandidateTo(extraction, "global::N.User.ManagerKey", "global::N.Other.UserKey");
        AssertNoNameCandidateTo(extraction, "global::N.Profile.Owner", "global::N.Other.Bio");
    }

    [Fact]
    public async Task MemberDataAttribute_LimitsCandidateToTestClassOrMemberType()
    {
        var extraction = await ExtractAsync(One("""
                                                using Xunit;
                                                namespace N;
                                                public class DataSource
                                                {
                                                    public static object[] Cases() { return new object[] { 1 }; }
                                                }
                                                public class OtherData
                                                {
                                                    public static object[] Cases() { return new object[] { 2 }; }
                                                }
                                                public class Tests
                                                {
                                                    public static object[] Cases() { return new object[] { 3 }; }

                                                    [MemberData("Cases")]
                                                    public void UseLocalData() { }

                                                    [MemberData("Cases", MemberType = typeof(DataSource))]
                                                    public void UseExternalData() { }
                                                }
                                                """));

        extraction.SingleEdge("ReflectionNameCandidate", "global::N.Tests.UseLocalData", "global::N.Tests.Cases",
            Provenance.NameCandidate);
        extraction.SingleEdge("ReflectionNameCandidate", "global::N.Tests.UseExternalData", "global::N.DataSource.Cases",
            Provenance.NameCandidate);
        AssertNoNameCandidateTo(extraction, "global::N.Tests.UseExternalData", "global::N.Tests.Cases");
        AssertNoNameCandidateTo(extraction, "global::N.Tests.UseLocalData", "global::N.DataSource.Cases");
        AssertNoNameCandidateTo(extraction, "global::N.Tests.UseExternalData", "global::N.OtherData.Cases");
        AssertNoNameCandidateTo(extraction, "global::N.Tests.UseLocalData", "global::N.OtherData.Cases");
    }

    [Fact]
    public async Task MemberDataEscapedNamedArgument()
    {
        var extraction = await ExtractAsync(One("""
                                                using Xunit;
                                                namespace N;
                                                public class Tests
                                                {
                                                    public static object[] Cases() { return new object[] { 1 }; }

                                                    [MemberData(@memberName: "Cases")]
                                                    public void UseLocalData() { }
                                                }
                                                """));

        var sourceId = extraction.ResolveId("global::N.Tests.UseLocalData");
        var edge = Assert.Single(extraction.Result.Edges,
            e => e.Kind == "ReflectionNameCandidate" && e.SourceSymbolId == sourceId);
        Assert.Equal(extraction.ResolveId("global::N.Tests.Cases"), edge.TargetSymbolId);
    }

    [Fact]
    public async Task MemberDataEscapedMemberType()
    {
        var extraction = await ExtractAsync(One("""
                                                using Xunit;
                                                namespace N;
                                                public class DataSource
                                                {
                                                    public static object[] Cases() { return new object[] { 1 }; }
                                                }
                                                public class Tests
                                                {
                                                    [MemberData("Cases", @MemberType = typeof(DataSource))]
                                                    public void UseExternalData() { }
                                                }
                                                """));

        var sourceId = extraction.ResolveId("global::N.Tests.UseExternalData");
        var edge = Assert.Single(extraction.Result.Edges,
            e => e.Kind == "ReflectionNameCandidate" && e.SourceSymbolId == sourceId);
        Assert.Equal(extraction.ResolveId("global::N.DataSource.Cases"), edge.TargetSymbolId);
    }

    [Fact]
    public async Task FrameworkNames_BindInheritedMembersOfTheirKind()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.ComponentModel;
                                                using System.ComponentModel.DataAnnotations.Schema;
                                                using Xunit;
                                                namespace N;
                                                public class BaseEntity { public int OwnerId { get; set; } }
                                                public class Owner { }
                                                public class Pet : BaseEntity
                                                {
                                                    [ForeignKey("OwnerId")]
                                                    public Owner? Owner { get; set; }
                                                }
                                                public record PetRec(int OwnerRecId, [property: ForeignKey("OwnerRecId")] Owner? O);
                                                public class DataBase { public static object[][] Rows => []; }
                                                public class MemberDataTests : DataBase
                                                {
                                                    [Theory]
                                                    [MemberData("Rows")]
                                                    public void Check(int x) { }
                                                }
                                                public class VmBase { public string Title { get; set; } = ""; }
                                                public class Vm : VmBase, INotifyPropertyChanged
                                                {
                                                    public event PropertyChangedEventHandler? PropertyChanged;
                                                    public void Raise()
                                                    {
                                                        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Title"));
                                                        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Raise"));
                                                    }
                                                }
                                                """));

        // D36: EF Core resolves [ForeignKey] on the entity with its inherited properties, xUnit
        // MemberData walks the base types, and a [property:] attribute on a positional record
        // parameter applies to the generated property. D143: PropertyChangedEventArgs names a
        // property, so "Raise" (a method) is no candidate.
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.MemberDataTests.Check", "global::N.DataBase.Rows"),
            ("global::N.Pet.Owner", "global::N.BaseEntity.OwnerId"),
            ("global::N.PetRec.O", "global::N.PetRec.OwnerRecId"),
            ("global::N.Vm.Raise", "global::N.VmBase.Title"));
    }

    [Fact]
    public async Task MvcActionNameApis_LimitCandidatesToControllerTypes()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace Microsoft.AspNetCore.Mvc
                                                {
                                                    public class ControllerBase
                                                    {
                                                        public void RedirectToAction(string actionName) { }
                                                        public void CreatedAtAction(string actionName, object value) { }
                                                        public void AcceptedAtAction(string actionName, object value) { }
                                                    }
                                                    public interface IUrlHelper
                                                    {
                                                        void Action(string action);
                                                    }
                                                }
                                                namespace Microsoft.AspNetCore.Mvc.Rendering
                                                {
                                                    public interface IHtmlHelper
                                                    {
                                                        void ActionLink(string linkText, string actionName);
                                                    }
                                                }
                                                namespace N
                                                {
                                                    using Microsoft.AspNetCore.Mvc;
                                                    using Microsoft.AspNetCore.Mvc.Rendering;
                                                    public class HomeController : ControllerBase
                                                    {
                                                        public void Login() { }
                                                        public void ForgotPassword() { }
                                                    }
                                                    public class Other
                                                    {
                                                        public void Login() { }
                                                        public void ForgotPassword() { }
                                                    }
                                                    public class Caller
                                                    {
                                                        public void Use(ControllerBase controller, IUrlHelper url, IHtmlHelper html)
                                                        {
                                                            controller.RedirectToAction("Login");
                                                            controller.CreatedAtAction("ForgotPassword", new object());
                                                            url.Action("Login");
                                                            html.ActionLink("Go home", "ForgotPassword");
                                                        }
                                                    }
                                                }
                                                """));

        var callerUseId = extraction.ResolveId("global::N.Caller.Use");
        var edges = extraction.Result.Edges
            .Where(e => e.Kind == "ReflectionNameCandidate" && e.SourceSymbolId == callerUseId)
            .ToList();

        Assert.Contains(edges, e => e.TargetSymbolId == extraction.ResolveId("global::N.HomeController.Login"));
        Assert.Contains(edges, e => e.TargetSymbolId == extraction.ResolveId("global::N.HomeController.ForgotPassword"));
        Assert.DoesNotContain(edges, e => e.TargetSymbolId == extraction.ResolveId("global::N.Other.Login"));
        Assert.DoesNotContain(edges, e => e.TargetSymbolId == extraction.ResolveId("global::N.Other.ForgotPassword"));
    }

    // The stub overloads carry the parameter names of ASP.NET Core MVC: ControllerBase takes
    // controllerName, the IUrlHelper and IHtmlHelper extensions take controller and controllerName.
    private const string MvcActionStubs = """
                                          namespace Microsoft.AspNetCore.Mvc
                                          {
                                              public class ControllerBase
                                              {
                                                  public IUrlHelper Url { get; set; } = null!;
                                                  public void RedirectToAction(string actionName) { }
                                                  public void RedirectToAction(string actionName, object routeValues) { }
                                                  public void RedirectToAction(string actionName, string controllerName) { }
                                                  public void RedirectToAction(string actionName, string controllerName, object routeValues) { }
                                              }
                                              public interface IUrlHelper { }
                                              public static class UrlHelperExtensions
                                              {
                                                  public static string Action(this IUrlHelper helper, string action) => "";
                                                  public static string Action(this IUrlHelper helper, string action, string controller) => "";
                                              }
                                          }
                                          """;

    [Fact]
    public async Task MvcActionName_WithoutController_BindsToTheCurrentController()
    {
        // MVC uses the ambient controller for missing, null, and empty controller route values.
        // A receiver typed as ControllerBase can refer to any controller.
        var extraction = await ExtractAsync(One(MvcActionStubs + """
                                                                 namespace N
                                                                 {
                                                                     using Microsoft.AspNetCore.Mvc;
                                                                     public class HomeController : ControllerBase
                                                                     {
                                                                         public void Index() { }
                                                                         public void NoController() => RedirectToAction("Index");
                                                                         public void NullController() => RedirectToAction("Index", null, new { id = 1 });
                                                                         public void EmptyController() => RedirectToAction("Index", "");
                                                                         public void UnknownReceiver(ControllerBase other) => other.RedirectToAction("Index");
                                                                         public void RouteValues() => RedirectToAction("Index", new { id = 1 });
                                                                         public void UrlAction() => Url.Action("Index");
                                                                     }
                                                                     public class OtherController : ControllerBase
                                                                     {
                                                                         public void Index() { }
                                                                     }
                                                                 }
                                                                 """));

        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.HomeController.NoController", "global::N.HomeController.Index"),
            ("global::N.HomeController.NullController", "global::N.HomeController.Index"),
            ("global::N.HomeController.EmptyController", "global::N.HomeController.Index"),
            ("global::N.HomeController.UnknownReceiver", "global::N.HomeController.Index"),
            ("global::N.HomeController.UnknownReceiver", "global::N.OtherController.Index"),
            ("global::N.HomeController.RouteValues", "global::N.HomeController.Index"),
            ("global::N.HomeController.UrlAction", "global::N.HomeController.Index"));
    }

    [Fact]
    public async Task MvcActionName_InABaseController_BindsToEachDerivedController()
    {
        // At run time the call in the base runs on the derived controller that handles the
        // request, so each derived controller is a candidate. A controller outside the
        // hierarchy is not.
        var extraction = await ExtractAsync(One(MvcActionStubs + """
                                                                 namespace N
                                                                 {
                                                                     using Microsoft.AspNetCore.Mvc;
                                                                     public abstract class BaseController : ControllerBase
                                                                     {
                                                                         public void Back() => RedirectToAction("Index");
                                                                     }
                                                                     public class AController : BaseController
                                                                     {
                                                                         public void Index() { }
                                                                     }
                                                                     public class BController : BaseController
                                                                     {
                                                                         public void Index() { }
                                                                     }
                                                                     public class UnrelatedController : ControllerBase
                                                                     {
                                                                         public void Index() { }
                                                                     }
                                                                 }
                                                                 """));

        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.BaseController.Back", "global::N.AController.Index"),
            ("global::N.BaseController.Back", "global::N.BController.Index"));
    }

    [Fact]
    public async Task MvcActionName_WithAControllerLiteral_BindsToThatController()
    {
        // MVC names a controller class by its name without the "Controller" suffix and
        // compares route values ignoring case. A derived controller has its own name.
        var extraction = await ExtractAsync(One(MvcActionStubs + """
                                                                 namespace N
                                                                 {
                                                                     using Microsoft.AspNetCore.Mvc;
                                                                     public class HomeController : ControllerBase
                                                                     {
                                                                         public void Index() { }
                                                                     }
                                                                     public class SpecialHomeController : HomeController
                                                                     {
                                                                         public new void Index() { }
                                                                     }
                                                                     public class OtherController : ControllerBase
                                                                     {
                                                                         public void Index() { }
                                                                         public void Literal() => RedirectToAction("Index", "Home");
                                                                         public void Named() => RedirectToAction(controllerName: "home", actionName: "Index");
                                                                         public void UrlLiteral() => Url.Action("Index", "Home");
                                                                         public void Missing() => RedirectToAction("Index", "Nowhere");
                                                                     }
                                                                 }
                                                                 """));

        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.OtherController.Literal", "global::N.HomeController.Index"),
            ("global::N.OtherController.Named", "global::N.HomeController.Index"),
            ("global::N.OtherController.UrlLiteral", "global::N.HomeController.Index"));
    }

    [Fact]
    public async Task MvcActionName_ConcreteTargetsUseMvcControllerDiscovery()
    {
        var stubs = """
            namespace Microsoft.AspNetCore.Mvc
            {
                public class ControllerBase
                {
                    public IUrlHelper Url { get; set; } = null!;
                    public void RedirectToAction(string actionName, string controllerName) { }
                }
                public interface IUrlHelper { }
                public static class UrlHelperExtensions
                {
                    public static string Action(this IUrlHelper helper, string action, string controller) => "";
                }
                public class ControllerAttribute : System.Attribute { }
                public class NonControllerAttribute : System.Attribute { }
            }
            namespace N
            {
                using Microsoft.AspNetCore.Mvc;
                public class PlainController { public void List() { } }
                [Controller] public class Attributed { public void List() { } }
                [NonController] public class ExcludedController { public void List() { } }
                public abstract class PlainBase { public void List() { } }
                public class InheritedController : PlainBase { }
                public abstract class AbstractController { public void List() { } }
                internal class InternalController { public void List() { } }
                public class GenericController<T> { public void List() { } }
                public class Outer { public class NestedController { public void List() { } } }
                public class UnrelatedHost { public void List() { } }
                public abstract class AmbientBase : ControllerBase
                {
                    public void Back() => RedirectToAction("List", controllerName: "");
                }
                public class AmbientController : AmbientBase { public void List() { } }
                public class Caller : ControllerBase
                {
                    public void Use()
                    {
                        RedirectToAction("List", "Plain");
                        RedirectToAction("List", "Attributed");
                        RedirectToAction("List", "Inherited");
                        RedirectToAction("List", "Excluded");
                        RedirectToAction("List", "Abstract");
                        RedirectToAction("List", "Internal");
                        RedirectToAction("List", "Generic");
                        RedirectToAction("List", "Nested");
                        RedirectToAction("List", "Unrelated");
                        Url.Action("List", "Plain");
                    }
                }
            }
            """;
        var extraction = await ExtractAsync(One(stubs));

        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.Caller.Use", "global::N.PlainController.List"),
            ("global::N.Caller.Use", "global::N.Attributed.List"),
            ("global::N.Caller.Use", "global::N.PlainBase.List"),
            ("global::N.AmbientBase.Back", "global::N.AmbientController.List"));
    }

    [Fact]
    public async Task PropertyChangedTargetTypedAndNamedArguments_UseBoundCreationOperation()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.ComponentModel;
                                                namespace N;
                                                public class OtherArgs { public OtherArgs(string value) { } }
                                                public class BaseVm : INotifyPropertyChanged
                                                {
                                                    public event PropertyChangedEventHandler? PropertyChanged;
                                                    public string BaseTitle { get; set; } = "";
                                                    public void BaseRaise() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("BaseTitle"));
                                                }
                                                [System.Diagnostics.DebuggerDisplay("Title")]
                                                public class Vm : BaseVm
                                                {
                                                    public string Title { get; set; } = "";
                                                    public string Name { get; set; } = "";
                                                    public string Field = "";
                                                    public void Explicit() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Title"));
                                                    public void TargetTyped() => PropertyChanged?.Invoke(this, new("Title"));
                                                    public void Named() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName: "Name"));
                                                    public void DerivedInherited() => PropertyChanged?.Invoke(this, new("BaseTitle"));
                                                    public void NonLiteral(string name) => PropertyChanged?.Invoke(this, new(name));
                                                    public void FieldOnly() => PropertyChanged?.Invoke(this, new("Field"));
                                                    public void WrongType() { _ = new OtherArgs("Title"); }
                                                    public void Unrelated() => PropertyChanged?.Invoke(this, new("Missing"));
                                                    public void MissingTarget() { var x = new("Title"); }
                                                }
                                                """));

        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.BaseVm.BaseRaise", "global::N.BaseVm.BaseTitle"),
            ("global::N.Vm.Explicit", "global::N.Vm.Title"),
            ("global::N.Vm.TargetTyped", "global::N.Vm.Title"),
            ("global::N.Vm.Named", "global::N.Vm.Name"),
            ("global::N.Vm.DerivedInherited", "global::N.BaseVm.BaseTitle"));
    }

    [Fact]
    public async Task JsonElementGetProperty_DoesNotEmitCandidate()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.Text.Json;
                                                namespace N;
                                                public class Source
                                                {
                                                    public string Name { get; set; }
                                                }
                                                public class User
                                                {
                                                    public void Use(JsonElement element)
                                                    {
                                                        var x = element.GetProperty("Name");
                                                    }
                                                }
                                                """));

        AssertNoNameCandidate(extraction, "global::N.User.Use");
    }

    [Fact]
    public async Task NonBindingAttributeArgument_DoesNotEmitCandidate()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.Text.Json.Serialization;
                                                namespace N;
                                                public class Target
                                                {
                                                    public string Username { get; set; }
                                                }
                                                public class User
                                                {
                                                    [JsonPropertyName("Username")]
                                                    public string Name { get; set; }
                                                }
                                                """));

        AssertNoNameCandidate(extraction, "global::N.User.Name");
    }

    [Fact]
    public async Task MessageConstant_DoesNotEmitCandidate()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace N;
                                                public class Target
                                                {
                                                    public string Status { get; set; }
                                                }
                                                public static class Messages
                                                {
                                                    public const string ReportColumnStatus = "Status";
                                                }
                                                """));

        Assert.DoesNotContain(extraction.Result.Edges, e => e.Kind == "ReflectionNameCandidate");
    }

    [Fact]
    public async Task DictionaryKey_DoesNotEmitCandidate()
    {
        var extraction = await ExtractAsync(One("""
                                                using System.Collections.Generic;
                                                namespace N;
                                                public class Target
                                                {
                                                    public string Status { get; set; }
                                                }
                                                public class User
                                                {
                                                    public void Use(Dictionary<string, string> map, string value)
                                                    {
                                                        map["Status"] = value;
                                                    }
                                                }
                                                """));

        AssertNoNameCandidate(extraction, "global::N.User.Use");
    }

    [Fact]
    public async Task PatternAndSwitchConstant_DoesNotEmitCandidate()
    {
        var extraction = await ExtractAsync(One("""
                                                namespace N;
                                                public class Request
                                                {
                                                    public string ActionName { get; set; }
                                                }
                                                public class HomeController
                                                {
                                                    public void Login() { }
                                                }
                                                public class User
                                                {
                                                    public bool IsLogin(Request request) => request is { ActionName: "Login" };
                                                    public int Map(string value) => value switch { "Login" => 1, _ => 0 };
                                                }
                                                """));

        AssertNoNameCandidate(extraction, "global::N.User.IsLogin");
        AssertNoNameCandidate(extraction, "global::N.User.Map");
    }

    [Fact]
    public async Task ReflectionTypeRef_RepeatedTypeOf_GivesOneRecordForEachSite()
    {
        // Line 6: "        var a = typeof(X);" -> typeof(X) spans col 16..25.
        // Line 7: "        var b = typeof(X);" -> typeof(X) spans col 16..25.
        var extraction = await ExtractAsync(One("""
            namespace N;
            public class X { }
            public class C
            {
                public void Use()
                {
                    var a = typeof(X);
                    var b = typeof(X);
                }
            }
            """));

        var sourceId = extraction.ResolveId("global::N.C.Use");
        var targetId = extraction.ResolveId("global::N.X");
        var sites = extraction.Result.Edges
            .Where(e => e.Kind == "ReflectionTypeRef" && e.SourceSymbolId == sourceId && e.TargetSymbolId == targetId)
            .OrderBy(e => e.SourceStartLine)
            .Select(e => (e.SourceStartLine, e.SourceStartColumn, e.SourceEndLine, e.SourceEndColumn))
            .ToList();

        Assert.Equal(
            [
                ((int?)6, (int?)16, (int?)6, (int?)25),
                ((int?)7, (int?)16, (int?)7, (int?)25)
            ],
            sites);
    }

    [Fact]
    public async Task ReflectionMemberRef_RepeatedNameOf_GivesOneRecordForEachSite()
    {
        // Line 6: "        var a = nameof(X);" -> nameof(X) spans col 16..25.
        // Line 7: "        var b = nameof(X);" -> nameof(X) spans col 16..25.
        var extraction = await ExtractAsync(One("""
            namespace N;
            public class X { }
            public class C
            {
                public void Use()
                {
                    var a = nameof(X);
                    var b = nameof(X);
                }
            }
            """));

        var sourceId = extraction.ResolveId("global::N.C.Use");
        var targetId = extraction.ResolveId("global::N.X");
        var sites = extraction.Result.Edges
            .Where(e => e.Kind == "ReflectionMemberRef" && e.SourceSymbolId == sourceId && e.TargetSymbolId == targetId)
            .OrderBy(e => e.SourceStartLine)
            .Select(e => (e.SourceStartLine, e.SourceStartColumn, e.SourceEndLine, e.SourceEndColumn))
            .ToList();

        Assert.Equal(
            [
                ((int?)6, (int?)16, (int?)6, (int?)25),
                ((int?)7, (int?)16, (int?)7, (int?)25)
            ],
            sites);
    }

    [Fact]
    public async Task ReflectionNameCandidate_RepeatedStringLiteral_GivesOneRecordForEachSite()
    {
        // Line 7: '        typeof(Target).GetMethod("Run");' -> "Run" spans col 33..38.
        // Line 8: '        typeof(Target).GetMethod("Run");' -> "Run" spans col 33..38.
        var extraction = await ExtractAsync(One("""
            using System;
            namespace N;
            public class Target { public void Run() { } }
            public class User
            {
                public void Use()
                {
                    typeof(Target).GetMethod("Run");
                    typeof(Target).GetMethod("Run");
                }
            }
            """));

        var sourceId = extraction.ResolveId("global::N.User.Use");
        var targetId = extraction.ResolveId("global::N.Target.Run");
        var sites = extraction.Result.Edges
            .Where(e => e.Kind == "ReflectionNameCandidate" && e.SourceSymbolId == sourceId && e.TargetSymbolId == targetId)
            .OrderBy(e => e.SourceStartLine)
            .Select(e => (e.SourceStartLine, e.SourceStartColumn, e.SourceEndLine, e.SourceEndColumn))
            .ToList();

        Assert.Equal(
            [
                ((int?)7, (int?)33, (int?)7, (int?)38),
                ((int?)8, (int?)33, (int?)8, (int?)38)
            ],
            sites);
    }

    [Fact]
    public async Task ReflectionTargetUnknown_RepeatedUnknownPattern_GivesOneRecordForEachSite()
    {
        // Line 6: "        Type.GetType(name);" -> Type.GetType(name) spans col 8..26 (18 chars).
        // Line 7: "        Type.GetType(name);" -> Type.GetType(name) spans col 8..26 (18 chars).
        var extraction = await ExtractAsync(One("""
            using System;
            namespace N;
            public class User
            {
                public void Use(string name)
                {
                    Type.GetType(name);
                    Type.GetType(name);
                }
            }
            """));

        var sourceId = extraction.ResolveId("global::N.User.Use");
        var sites = extraction.Result.Edges
            .Where(e => e.Kind == "ReflectionTargetUnknown" && e.SourceSymbolId == sourceId)
            .OrderBy(e => e.SourceStartLine)
            .Select(e => (e.SourceStartLine, e.SourceStartColumn, e.SourceEndLine, e.SourceEndColumn))
            .ToList();

        Assert.Equal(
            [
                ((int?)6, (int?)8, (int?)6, (int?)26),
                ((int?)7, (int?)8, (int?)7, (int?)26)
            ],
            sites);
    }

    [Fact]
    public async Task ReflectionMemberRef_UserCallNamedNameof_IsNotANameOfOperator()
    {
        const string source = """
                              namespace N;
                              public class Shadow
                              {
                                  private readonly int field = 1;
                                  private string nameof(int x) => "";
                                  public string Use() => nameof(field);
                              }
                              """;

        var binding = InvocationBinding(source, "nameof(field)");
        var method = Assert.IsAssignableFrom<IMethodSymbol>(binding.Info.Symbol);
        Assert.Equal("nameof", method.Name);
        Assert.Equal(OperationKind.Invocation, binding.Operation?.Kind);

        var extraction = await ExtractAsync(One(source));
        var useId = extraction.ResolveId("global::N.Shadow.Use");
        var edges = extraction.Result.Edges.Where(edge => edge.SourceSymbolId == useId).ToList();
        var call = Assert.Single(edges, edge => edge.Kind == "Calls");
        Assert.Equal("M:N.Shadow.nameof(System.Int32)", DocIdOf(call.TargetSymbolId));
        var read = Assert.Single(edges, edge => edge.Kind == "Reads");
        Assert.Equal("F:N.Shadow.field", DocIdOf(read.TargetSymbolId));
        Assert.DoesNotContain(edges, edge => edge.Kind == "ReflectionMemberRef");
    }

    [Fact]
    public async Task MvcActionName_AmbientCallInPlainControllerScopesToItself()
    {
        const string source = """
                              namespace Microsoft.AspNetCore.Mvc
                              {
                                  public interface IUrlHelper { }
                                  public static class UrlHelperExtensions
                                  {
                                      public static string Action(this IUrlHelper helper, string action) => "";
                                  }
                              }
                              namespace N
                              {
                                  using Microsoft.AspNetCore.Mvc;
                                  public class AmbientController
                                  {
                                      public void List() { }
                                      public string Use(IUrlHelper url) => url.Action("List");
                                  }
                                  public class StoreController { public void List() { } }
                                  public class OtherController { public void List() { } }
                              }
                              """;

        var extraction = await ExtractAsync(One(source));
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.AmbientController.Use", "global::N.AmbientController.List"));
    }

    [Fact]
    public async Task MvcActionName_AbstractControllerContextSelectsEligibleControllersOnly()
    {
        const string source = """
                              namespace Microsoft.AspNetCore.Mvc
                              {
                                  public class ControllerBase
                                  {
                                      public void RedirectToAction(string actionName) { }
                                  }
                                  public class NonControllerAttribute : System.Attribute { }
                              }
                              namespace N
                              {
                                  using Microsoft.AspNetCore.Mvc;
                                  public abstract class ParentController : ControllerBase
                                  {
                                      public void Back() => RedirectToAction("Open");
                                  }
                                  public class GoodController : ParentController
                                  {
                                      public void Open() { }
                                  }
                                  [NonController]
                                  public class BadController : ParentController
                                  {
                                      public void Open() { }
                                  }
                                  public class UnrelatedController : ControllerBase
                                  {
                                      public void Open() { }
                                  }
                              }
                              """;

        var extraction = await ExtractAsync(One(source));
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.ParentController.Back", "global::N.GoodController.Open"));
    }

    [Fact]
    public async Task MvcActionName_HiddenLocalMethodsAreNotTheMvcApi()
    {
        const string source = """
                              namespace Microsoft.AspNetCore.Mvc
                              {
                                  public class ControllerBase
                                  {
                                      public virtual void RedirectToAction(string actionName, string controllerName) { }
                                      public virtual void CreatedAtAction(string actionName, string controllerName) { }
                                      public virtual void AcceptedAtAction(string actionName, string controllerName) { }
                                  }
                              }
                              namespace N
                              {
                                  using Microsoft.AspNetCore.Mvc;
                                  public class HidingController : ControllerBase
                                  {
                                      public new string RedirectToAction(string actionName, string controllerName) => "";
                                      public new string CreatedAtAction(string actionName, string controllerName) => "";
                                      public new string AcceptedAtAction(string actionName, string controllerName) => "";
                                      public string ShadowRedirect() => RedirectToAction("List", "Store");
                                      public string ShadowCreated() => CreatedAtAction("List", "Store");
                                      public string ShadowAccepted() => AcceptedAtAction("List", "Store");
                                  }
                                  public class InheritedCaller : ControllerBase
                                  {
                                      public void InheritedRedirect() => RedirectToAction("List", "Store");
                                      public void InheritedCreated() => CreatedAtAction("List", "Store");
                                      public void InheritedAccepted() => AcceptedAtAction("List", "Store");
                                  }
                                  public class OverrideController : ControllerBase
                                  {
                                      public override void RedirectToAction(string actionName, string controllerName) { }
                                      public void OverrideCall() => RedirectToAction("List", "Store");
                                  }
                                  public class StoreController { public void List() { } }
                              }
                              """;

        var extraction = await ExtractAsync(One(source));
        extraction.AssertEdgeSet("Calls",
            ("global::N.HidingController.ShadowRedirect", "global::N.HidingController.RedirectToAction"),
            ("global::N.HidingController.ShadowCreated", "global::N.HidingController.CreatedAtAction"),
            ("global::N.HidingController.ShadowAccepted", "global::N.HidingController.AcceptedAtAction"),
            ("global::N.InheritedCaller.InheritedRedirect", "global::Microsoft.AspNetCore.Mvc.ControllerBase.RedirectToAction"),
            ("global::N.InheritedCaller.InheritedCreated", "global::Microsoft.AspNetCore.Mvc.ControllerBase.CreatedAtAction"),
            ("global::N.InheritedCaller.InheritedAccepted", "global::Microsoft.AspNetCore.Mvc.ControllerBase.AcceptedAtAction"),
            ("global::N.OverrideController.OverrideCall", "global::N.OverrideController.RedirectToAction"));
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.InheritedCaller.InheritedRedirect", "global::N.StoreController.List"),
            ("global::N.InheritedCaller.InheritedCreated", "global::N.StoreController.List"),
            ("global::N.InheritedCaller.InheritedAccepted", "global::N.StoreController.List"),
            ("global::N.OverrideController.OverrideCall", "global::N.StoreController.List"));
    }

    [Fact]
    public async Task MvcActionName_RenamedFrameworkOverridesUseFrameworkParameterRoles()
    {
        const string source = """
                              using Microsoft.AspNetCore.Mvc;

                              namespace N;

                              [Route("store")]
                              public class StoreController : ControllerBase
                              {
                                  [HttpGet("list")]
                                  public void List() { }
                              }

                              public class OtherController : ControllerBase
                              {
                                  public void List() { }
                              }

                              public class RenameController : ControllerBase
                              {
                                  public void List() { }

                                  public override RedirectToActionResult RedirectToAction(
                                      string? destination, string? location, object? values, string? fragment)
                                      => base.RedirectToAction(destination, location, values, fragment);

                                  public override RedirectToActionResult RedirectToAction(
                                      string? destination, object? values)
                                      => base.RedirectToAction(destination, values);

                                  public override CreatedAtActionResult CreatedAtAction(
                                      string? destination, string? location, object? values, object? payload)
                                      => base.CreatedAtAction(destination, location, values, payload);

                                  public override AcceptedAtActionResult AcceptedAtAction(
                                      string? destination, string? location)
                                      => base.AcceptedAtAction(destination, location);

                                  public object CallOverride() => RedirectToAction("List", "Store", null, null);

                                  public object CallBase() => base.RedirectToAction("List", "Store", null, null);

                                  public object CallNamedReordered()
                                      => RedirectToAction(fragment: null, values: null, location: "Store", destination: "List");

                                  public object CallEscapedLocation()
                                      => RedirectToAction(fragment: null, values: null, @location: "Store", destination: "List");

                                  public object CallEscapedDestination()
                                      => RedirectToAction(fragment: null, values: null, location: "Store", @destination: "List");

                                  public object CallCreatedOverride() => CreatedAtAction("List", "Store", null, null);

                                  public object CallAcceptedOverride() => AcceptedAtAction("List", "Store");

                                  public object CallRouteValuesOverride() => RedirectToAction("List", new { id = 1 });
                              }

                              public class ControllerOnlyRenameController : ControllerBase
                              {
                                  public override RedirectToActionResult RedirectToAction(
                                      string? actionName, string? host, object? routeValues, string? fragment)
                                      => base.RedirectToAction(actionName, host, routeValues, fragment);

                                  public object CallPositional() => RedirectToAction("List", "Store", null, null);

                                  public object CallNamedReordered()
                                      => RedirectToAction(host: "Store", routeValues: null, fragment: null, actionName: "List");
                              }
                              """;

        var extraction = await ExtractAsync(One(source), runAdapters: true,
            additionalReferences: AspNetCoreMetadataReferences());
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.RenameController.CallOverride", "global::N.StoreController.List"),
            ("global::N.RenameController.CallBase", "global::N.StoreController.List"),
            ("global::N.RenameController.CallNamedReordered", "global::N.StoreController.List"),
            ("global::N.RenameController.CallEscapedLocation", "global::N.StoreController.List"),
            ("global::N.RenameController.CallEscapedDestination", "global::N.StoreController.List"),
            ("global::N.RenameController.CallCreatedOverride", "global::N.StoreController.List"),
            ("global::N.RenameController.CallAcceptedOverride", "global::N.StoreController.List"),
            ("global::N.RenameController.CallRouteValuesOverride", "global::N.RenameController.List"),
            ("global::N.ControllerOnlyRenameController.CallPositional", "global::N.StoreController.List"),
            ("global::N.ControllerOnlyRenameController.CallNamedReordered", "global::N.StoreController.List"));
        Assert.Equal(10, extraction.EdgesOf("ReflectionNameCandidate", Provenance.NameCandidate).Count);
        extraction.AssertEdgeSet("Calls",
            ("global::N.RenameController.CallOverride", "global::N.RenameController.RedirectToAction"),
            ("global::N.RenameController.CallNamedReordered", "global::N.RenameController.RedirectToAction"),
            ("global::N.RenameController.CallEscapedLocation", "global::N.RenameController.RedirectToAction"),
            ("global::N.RenameController.CallEscapedDestination", "global::N.RenameController.RedirectToAction"),
            ("global::N.RenameController.CallCreatedOverride", "global::N.RenameController.CreatedAtAction"),
            ("global::N.RenameController.CallAcceptedOverride", "global::N.RenameController.AcceptedAtAction"),
            ("global::N.RenameController.CallRouteValuesOverride", "global::N.RenameController.RedirectToAction"),
            ("global::N.ControllerOnlyRenameController.CallPositional", "global::N.ControllerOnlyRenameController.RedirectToAction"),
            ("global::N.ControllerOnlyRenameController.CallNamedReordered", "global::N.ControllerOnlyRenameController.RedirectToAction"));
        var callBaseId = extraction.ResolveId("global::N.RenameController.CallBase");
        Assert.Contains(extraction.EdgesOf("Calls"), edge => edge.SourceSymbolId == callBaseId &&
            edge.TargetSymbolId.Contains("Microsoft.AspNetCore.Mvc.ControllerBase.RedirectToAction"));
        var route = Assert.Single(extraction.EdgesOf("RoutesTo", Provenance.FrameworkDerived));
        Assert.Equal("route://GET /store/list", route.SourceSymbolId);
        Assert.Equal(extraction.ResolveId("global::N.StoreController.List"), route.TargetSymbolId);
    }

    [Fact]
    public async Task MvcActionName_AmbientCallInPlainAbstractBaseSelectsDiscoverableDescendantsOnly()
    {
        const string source = """
                              using Microsoft.AspNetCore.Mvc;

                              namespace N;

                              public abstract class PlainParent
                              {
                                  public string OpenViaUrl(IUrlHelper url) => url.Action("Open");
                              }

                              public class PlainChildController : PlainParent
                              {
                                  public void Open() { }
                              }

                              public class GoodController
                              {
                                  public void Open() { }
                              }

                              public class StoreController
                              {
                                  public void Open() { }
                              }
                              """;

        var extraction = await ExtractAsync(One(source),
            additionalReferences: AspNetCoreMetadataReferences());
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.PlainParent.OpenViaUrl", "global::N.PlainChildController.Open"));
    }

    [Fact]
    public async Task MvcActionName_PlainAbstractBaseAmbientScopeCoversDescendantsInheritedConcreteDynamicAndUtility()
    {
        const string source = """
                              using Microsoft.AspNetCore.Mvc;

                              namespace N;

                              public abstract class PlainParent
                              {
                                  public string OpenViaUrl(IUrlHelper url) => url.Action("Open");
                                  public string InheritedViaUrl(IUrlHelper url) => url.Action("Inherited");
                                  public void Inherited() { }
                              }

                              public class PlainChildController : PlainParent
                              {
                                  public void Open() { }
                              }

                              public class SecondChildController : PlainParent
                              {
                                  public void Open() { }
                              }

                              [NonController]
                              public class ExcludedChildController : PlainParent
                              {
                                  public void Open() { }
                              }

                              public class GoodController
                              {
                                  public void Open() { }
                                  public void Inherited() { }
                              }

                              public class StoreController
                              {
                                  public void Open() { }
                              }

                              public class ConcreteController
                              {
                                  public void Open() { }
                                  public string Use(IUrlHelper url) => url.Action("Open");
                              }

                              [Route("routed")]
                              public class RoutedController : ControllerBase
                              {
                                  [HttpGet("open")]
                                  public void Open() { }
                              }

                              public class Utility
                              {
                                  public string Help(IUrlHelper url) => url.Action("Open");
                                  public string Dynamic(IUrlHelper url, string controller) => url.Action("Open", controller);
                              }
                              """;

        var extraction = await ExtractAsync(One(source), runAdapters: true,
            additionalReferences: AspNetCoreMetadataReferences());
        extraction.AssertEdgeSetOf("ReflectionNameCandidate", Provenance.NameCandidate,
            ("global::N.PlainParent.OpenViaUrl", "global::N.PlainChildController.Open"),
            ("global::N.PlainParent.OpenViaUrl", "global::N.SecondChildController.Open"),
            ("global::N.PlainParent.InheritedViaUrl", "global::N.PlainParent.Inherited"),
            ("global::N.ConcreteController.Use", "global::N.ConcreteController.Open"),
            ("global::N.Utility.Help", "global::N.PlainChildController.Open"),
            ("global::N.Utility.Help", "global::N.SecondChildController.Open"),
            ("global::N.Utility.Help", "global::N.GoodController.Open"),
            ("global::N.Utility.Help", "global::N.StoreController.Open"),
            ("global::N.Utility.Help", "global::N.ConcreteController.Open"),
            ("global::N.Utility.Help", "global::N.RoutedController.Open"),
            ("global::N.Utility.Dynamic", "global::N.PlainChildController.Open"),
            ("global::N.Utility.Dynamic", "global::N.SecondChildController.Open"),
            ("global::N.Utility.Dynamic", "global::N.GoodController.Open"),
            ("global::N.Utility.Dynamic", "global::N.StoreController.Open"),
            ("global::N.Utility.Dynamic", "global::N.ConcreteController.Open"),
            ("global::N.Utility.Dynamic", "global::N.RoutedController.Open"));
        var route = Assert.Single(extraction.EdgesOf("RoutesTo", Provenance.FrameworkDerived));
        Assert.Equal("route://GET /routed/open", route.SourceSymbolId);
        Assert.Equal(extraction.ResolveId("global::N.RoutedController.Open"), route.TargetSymbolId);
    }

    private static MetadataReference[] AspNetCoreMetadataReferences()
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var pack = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", "packs", "Microsoft.AspNetCore.App.Ref"));
        Assert.True(Directory.Exists(pack), $"ASP.NET Core targeting pack not found at {pack}.");
        var framework = Directory.EnumerateDirectories(pack)
            .Select(path => (Path: path, Version: Version.TryParse(Path.GetFileName(path), out var version) ? version : null))
            .Where(item => item.Version != null)
            .OrderByDescending(item => item.Version)
            .Select(item => Path.Combine(item.Path, "ref", "net10.0"))
            .First(Directory.Exists);
        var platformNames = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(Path.GetFileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFiles(framework, "*.dll")
            .Where(path => !platformNames.Contains(Path.GetFileName(path)))
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToArray();
    }
}
