using System.Collections.Concurrent;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lurp.Tests;

public sealed class ReflectionCandidateScanTests : InMemoryTestBase
{
    [Fact]
    public async Task NoSeparateSyntaxScan()
    {
        var walked = new ConcurrentBag<SyntaxNode>();
        var fixture = new ExtractorGateFixture();
        ReflectionExtractor.CandidateScanObserver.Value = walked.Add;
        try
        {
            await fixture.InitializeAsync();
        }
        finally
        {
            ReflectionExtractor.CandidateScanObserver.Value = null;
            await fixture.DisposeAsync();
        }

        Assert.NotEmpty(walked);
        Assert.All(walked, static node => Assert.IsType<AttributeListSyntax>(node));
    }

    [Fact]
    public async Task AttributeArgumentsStillFound()
    {
        var extraction = await ExtractAsync(One("""
            using System;
            using System.Collections.Generic;
            using Xunit;
            namespace N;
            [AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
            public sealed class AttrAttribute : Attribute
            {
                public AttrAttribute(Type type) { }
                public AttrAttribute(string name) { }
            }
            public sealed class UseConfigAttribute(Type type) : Attribute { }
            public class RunConfig { }
            public class Target { }
            public class Local { }
            public class LocalParam { }
            [UseConfig(typeof(RunConfig))] public class Bench { }
            [Attr(nameof(Target))] public class C { }
            public class Tests
            {
                public static IEnumerable<object[]> Cases() => [];
                [MemberData("Cases")] public void T() { }
                public void Host()
                {
                    [Attr(typeof(Local))] void F() { }
                    void G([Attr(typeof(LocalParam))] int p) { }
                    F();
                    G(1);
                }
            }
            """));

        extraction.SingleEdge("ReflectionTypeRef", "global::N.Bench", "global::N.RunConfig");
        extraction.SingleEdge("ReflectionTypeRef", "global::N.Tests.Host", "global::N.Local");
        extraction.SingleEdge("ReflectionTypeRef", "global::N.Tests.Host", "global::N.LocalParam");
        extraction.SingleEdge("ReflectionMemberRef", "global::N.C", "global::N.Target");
        extraction.SingleEdge("ReflectionNameCandidate", "global::N.Tests.T", "global::N.Tests.Cases",
            Provenance.NameCandidate);
    }

    [Fact]
    public async Task TypeParameterAndLambdaAttributesStillFound()
    {
        var extraction = await ExtractAsync(One("""
            using System;
            namespace N;
            [AttributeUsage(AttributeTargets.All)]
            public sealed class AttrAttribute(Type type) : Attribute { }
            public class MethodTypeParam { }
            public class LocalTypeParam { }
            public class LocalReturn { }
            public class LambdaOwn { }
            public class LambdaParam { }
            public class Host
            {
                public void Generic<[Attr(typeof(MethodTypeParam))] T>() { }
                public void Locals()
                {
                    [return: Attr(typeof(LocalReturn))] int F<[Attr(typeof(LocalTypeParam))] T>() => 1;
                    var g = [Attr(typeof(LambdaOwn))] ([Attr(typeof(LambdaParam))] int p) => p;
                    g(F<int>());
                }
            }
            """));

        extraction.SingleEdge("ReflectionTypeRef", "global::N.Host.Generic<T>", "global::N.MethodTypeParam");
        extraction.SingleEdge("ReflectionTypeRef", "global::N.Host.Locals", "global::N.LocalReturn");
        extraction.SingleEdge("ReflectionTypeRef", "global::N.Host.Locals", "global::N.LocalTypeParam");
        extraction.SingleEdge("ReflectionTypeRef", "global::N.Host.Locals", "global::N.LambdaOwn");
        extraction.SingleEdge("ReflectionTypeRef", "global::N.Host.Locals", "global::N.LambdaParam");
    }

    [Fact]
    public async Task AttributesOutsideEveryOwnerStillCountFilteredTargets()
    {
        var extraction = await ExtractAsync(One("""
            using System;
            [assembly: N.Attr(typeof(Version))]
            namespace N;
            [AttributeUsage(AttributeTargets.All)]
            public sealed class AttrAttribute(Type type) : Attribute { }
            public class Box<[Attr(typeof(Uri))] T>
            {
                [field: Attr(typeof(Guid))] public int Auto { get; set; }
            }
            public delegate void Handler([Attr(typeof(TimeSpan))] int p);
            """));

        var external = await ExtractAsync(One("""
            using System;
            namespace N;
            [AttributeUsage(AttributeTargets.All)]
            public sealed class AttrAttribute(Type type) : Attribute { }
            public class Box<T>
            {
                public int Auto { get; set; }
            }
            public delegate void Handler(int p);
            """));

        Assert.Equal(FilteredExternal(external) + 4, FilteredExternal(extraction));
    }

    [Fact]
    public async Task NameOfIsBoundOnce()
    {
        var bound = new ConcurrentBag<InvocationExpressionSyntax>();
        NameOfReflectionExtractor.BindObserver.Value = bound.Add;
        Extraction extraction;
        try
        {
            extraction = await ExtractAsync(One("""
                namespace N;
                public class Target { }
                public class C { public string M() { return nameof(Target); } }
                """));
        }
        finally
        {
            NameOfReflectionExtractor.BindObserver.Value = null;
        }

        extraction.SingleEdge("ReflectionMemberRef", "global::N.C.M", "global::N.Target");
        Assert.Empty(bound);
    }

    private static int FilteredExternal(Extraction extraction) =>
        extraction.Result.BindingIncompleteness
            .Where(static record => record.Reason == BindingIncompletenessReason.FilteredExternal)
            .Sum(static record => record.Count);

    private static Dictionary<string, string> One(string source) => new() { ["Source.cs"] = source };
}
