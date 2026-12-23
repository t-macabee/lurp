using Lurp.Adapters;
using Lurp.Storage;

namespace Lurp.Tests;

[Trait("Category", "Slow")]
[Collection("GroundTruth")]
public sealed class AdapterGateOutputTests(ExtractorGateFixture gate)
{
    [Fact]
    public void AspNetCoreAdapter_WritesRoutesAndMiddlewareEdges()
    {
        var adapterVersion = new AspNetCoreAdapter().Version;
        var kinds = gate.Results
            .SelectMany(result => result.Edges)
            .Where(edge => string.Equals(edge.ExtractorVersion, adapterVersion, StringComparison.Ordinal))
            .Select(edge => edge.Kind)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal([nameof(EdgeKind.RoutesTo), nameof(EdgeKind.Constructs), nameof(EdgeKind.Calls)], kinds);
    }

    /// <summary>
    ///     The per-extractor gate rows hash edges only, so this pins the annotations of the
    ///     serializer-call rule on the corpus. <c>Seed.Read</c> deserializes <c>SeedEntry[]</c>:
    ///     <c>Id</c> has a public setter, <c>Name</c> a private one. <c>Seed.Write</c> serializes
    ///     <c>Product</c>: <c>Name</c> has a public getter, <c>StaticCount</c> is static.
    /// </summary>
    [Fact]
    public void SerializationAdapter_WritesImplicitFactsForSerializerCalls()
    {
        var bound = gate.Results
            .SelectMany(result => result.Annotations)
            .Where(a => a is { Kind: "serialization_contract", Value: "implicit_read" or "implicit_write" or "implicit_ctor" or "implicit" })
            .Select(a => (Symbol: a.SymbolId.Split('|')[0], Document: Path.GetFileName(a.DocumentPath), a.Value))
            .OrderBy(a => a.Symbol, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(
            [
                ("M:ExtractorGate.App.SeedOptions.#ctor", "Product.cs", "implicit_ctor"),
                ("M:ExtractorGate.App.SeedRow.#ctor(System.Int32)", "Product.cs", "implicit_ctor"),
                ("M:ExtractorGate.App.SeedRows.#ctor", "Product.cs", "implicit_ctor"),
                ("P:ExtractorGate.App.Item.Id", "ItemsController.cs", "implicit_write"),
                ("P:ExtractorGate.App.Product.Name", "Product.cs", "implicit_write"),
                ("P:ExtractorGate.App.SeedEntry.Id", "Product.cs", "implicit_read"),
                ("P:ExtractorGate.App.SeedOptions.Limit", "Product.cs", "implicit_read"),
                ("P:ExtractorGate.App.SeedRow.Id", "Product.cs", "implicit_read")
            ],
            bound);
    }

    /// <summary>
    ///     Pins the TestedBy rows of the corpus. The four <c>CalculatorTests</c> methods construct
    ///     <c>Calculator</c> (in the body, through <c>CalculatorHelper</c>, or through <c>MemberData</c>).
    ///     <c>AppFactoryTests.Starts</c> has an empty body; its <c>IClassFixture&lt;AppFactory&gt;</c> derives
    ///     from <c>WebApplicationFactory&lt;ItemsController&gt;</c>, so the test starts <c>ItemsController</c>'s app (T10).
    ///     The NUnit namespace fixture constructs <c>Calculator</c> for the nested test.
    /// </summary>
    [Fact]
    public void TestAdapter_WritesTestedByForBodiesAndFactoryEntryPoints()
    {
        var testedBy = gate.Results
            .SelectMany(result => result.Edges)
            .Where(edge => edge.Kind == nameof(EdgeKind.TestedBy))
            .Select(edge => (
                Production: edge.SourceSymbolId.Split('|')[0],
                Test: edge.TargetSymbolId.Split('|')[0],
                edge.Provenance))
            .Order()
            .ToList();

        Assert.Equal(
            [
                ("T:ExtractorGate.App.Calculator", "M:ExtractorGate.Tests.CalculatorTests.Add", Provenance.FrameworkDerived),
                ("T:ExtractorGate.App.Calculator", "M:ExtractorGate.Tests.CalculatorTests.AddFromData(System.Object)", Provenance.Convention),
                ("T:ExtractorGate.App.Calculator", "M:ExtractorGate.Tests.CalculatorTests.AddSlow", Provenance.FrameworkDerived),
                ("T:ExtractorGate.App.Calculator", "M:ExtractorGate.Tests.CalculatorTests.AddViaHelper", Provenance.FrameworkDerived),
                ("T:ExtractorGate.App.Calculator", "M:ExtractorGate.Tests.Setup.Nested.NamespaceTests.Runs", Provenance.Convention),
                ("T:ExtractorGate.App.ItemsController", "M:ExtractorGate.Tests.AppFactoryTests.Starts", Provenance.FrameworkDerived),
                ("T:ExtractorGate.App.MethodGroupTarget", "M:ExtractorGate.Tests.MethodGroupTests.Direct", Provenance.Convention),
                ("T:ExtractorGate.App.MethodGroupTarget", "M:ExtractorGate.Tests.MethodGroupTests.ViaHelper", Provenance.Convention),
                ("T:ExtractorGate.App.ProviderReader", "M:ExtractorGate.Tests.ProviderDataTests.DataCase(System.Int32)", Provenance.Convention),
                ("T:ExtractorGate.App.ReadOnlyTarget", "M:ExtractorGate.Tests.AccessorTests.Getter", Provenance.FrameworkDerived),
                ("T:ExtractorGate.App.WriteOnlyTarget", "M:ExtractorGate.Tests.AccessorTests.Setter", Provenance.FrameworkDerived)
            ],
            testedBy);
    }

    [Fact]
    public void TestAdapter_WritesDependencyOnNamespaceSetup()
    {
        const string test = "M:ExtractorGate.Tests.Setup.Nested.NamespaceTests.Runs";
        const string fixture = "T:ExtractorGate.Tests.Setup.NamespaceSetup";
        var dependency = Assert.Single(gate.Results.SelectMany(result => result.Edges),
            edge => edge.Kind == nameof(EdgeKind.References) &&
                edge.SourceSymbolId.Split('|')[0] == test && edge.TargetSymbolId.Split('|')[0] == fixture);
        Assert.Equal(Provenance.FrameworkDerived, dependency.Provenance);
    }
}
