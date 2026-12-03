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
            .Where(a => a is { Kind: "serialization_contract", Value: "implicit" })
            .Select(a => (Symbol: a.SymbolId.Split('|')[0], Document: Path.GetFileName(a.DocumentPath)))
            .OrderBy(a => a.Symbol, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(
            [("P:ExtractorGate.App.Product.Name", "Product.cs"), ("P:ExtractorGate.App.SeedEntry.Id", "Product.cs")],
            bound);
    }
}
