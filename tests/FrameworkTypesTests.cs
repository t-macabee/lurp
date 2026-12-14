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
    public void IsMvcController_FollowsMvcDiscoveryRules()
    {
        var compilation = CSharpCompilation.Create("MvcProbe",
            [CSharpSyntaxTree.ParseText("""
                namespace Microsoft.AspNetCore.Mvc
                {
                    public class ControllerBase { }
                    public class Controller : ControllerBase { }
                    public class ControllerAttribute : System.Attribute { }
                    public class NonControllerAttribute : System.Attribute { }
                }
                public class PlainController { }
                [Microsoft.AspNetCore.Mvc.Controller] public class ByAttribute { }
                [Microsoft.AspNetCore.Mvc.NonController] public class ExcludedController { }
                [Microsoft.AspNetCore.Mvc.NonController] public class DerivedExcludedController : ExcludedController { }
                public class InheritedAttributeController : BaseAttributed { }
                [Microsoft.AspNetCore.Mvc.Controller] public class BaseAttributed { }
                public abstract class AbstractController { }
                internal class InternalController { }
                public class GenericController<T> { }
                public class Outer { public class NestedController { } }
                """)], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        static INamedTypeSymbol Type(CSharpCompilation compilation, string name) =>
            compilation.GetTypeByMetadataName(name) ?? throw new InvalidOperationException(name);

        Assert.True(FrameworkTypes.IsMvcController(Type(compilation, "PlainController")));
        Assert.True(FrameworkTypes.IsMvcController(Type(compilation, "ByAttribute")));
        Assert.True(FrameworkTypes.IsMvcController(Type(compilation, "InheritedAttributeController")));
        Assert.False(FrameworkTypes.IsMvcController(Type(compilation, "ExcludedController")));
        Assert.False(FrameworkTypes.IsMvcController(Type(compilation, "DerivedExcludedController")));
        Assert.False(FrameworkTypes.IsMvcController(Type(compilation, "AbstractController")));
        Assert.False(FrameworkTypes.IsMvcController(Type(compilation, "InternalController")));
        Assert.False(FrameworkTypes.IsMvcController(Type(compilation, "GenericController`1")));
        Assert.False(FrameworkTypes.IsMvcController(Type(compilation, "Outer+NestedController")));
    }

    [Fact]
    public void Is_ConstructedGenericType_UsesTheOriginalDefinition()
    {
        var constructed = Type("N.Outer`1").Construct(Compilation.GetSpecialType(SpecialType.System_Int32));

        Assert.True(FrameworkTypes.Is(constructed, "N.Outer`1"));
    }
}
