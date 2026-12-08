using Lurp.Adapters;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Lurp.Tests;

public sealed class FrameworkTypesTests
{
    private static readonly CSharpCompilation Compilation = CSharpCompilation.Create("FrameworkTypesProbe",
        [CSharpSyntaxTree.ParseText("""
            namespace N { public class Outer<T> { public class Inner { } } }
            namespace A.B { public class C { } }
            public class Top { }
            """)]);

    private static INamedTypeSymbol Type(string metadataName) =>
        Compilation.GetTypeByMetadataName(metadataName) ?? throw new InvalidOperationException(metadataName);

    // Expected names follow the runtime metadata form: namespace, then containing types
    // joined by '+', each with its arity suffix.
    [Theory]
    [InlineData("N.Outer`1+Inner", "N.Outer`1+Inner", true)]
    [InlineData("N.Outer`1+Inner", "N.Outer+Inner", false)]
    [InlineData("N.Outer`1+Inner", "Outer`1+Inner", false)]
    [InlineData("N.Outer`1+Inner", "M.N.Outer`1+Inner", false)]
    [InlineData("N.Outer`1+Inner", "N.Outer`1.Inner", false)]
    [InlineData("N.Outer`1+Inner", "Inner", false)]
    [InlineData("N.Outer`1", "N.Outer`1", true)]
    [InlineData("N.Outer`1", "N.Outer", false)]
    [InlineData("A.B.C", "A.B.C", true)]
    [InlineData("A.B.C", "B.C", false)]
    [InlineData("A.B.C", "XA.B.C", false)]
    [InlineData("A.B.C", "A.BC", false)]
    [InlineData("Top", "Top", true)]
    [InlineData("Top", ".Top", false)]
    [InlineData("Top", "N.Top", false)]
    public void Is_ComparesTheFullMetadataName(string typeMetadataName, string candidate, bool expected)
    {
        Assert.Equal(expected, FrameworkTypes.Is(Type(typeMetadataName), candidate));
    }

    [Fact]
    public void Is_ConstructedGenericType_UsesTheOriginalDefinition()
    {
        var constructed = Type("N.Outer`1").Construct(Compilation.GetSpecialType(SpecialType.System_Int32));

        Assert.True(FrameworkTypes.Is(constructed, "N.Outer`1"));
    }
}
