using Lurp.Storage;

namespace Lurp.Tests;

public sealed class RegistrationFactTests : InMemoryTestBase
{
    [Theory]
    [InlineData("p.GetRequiredService<Impl>()")]
    [InlineData("new Impl()")]
    public async Task DirectFactory(string expression)
    {
        var extraction = await ExtractAsync(new Dictionary<string, string>
        {
            ["Reg.cs"] = $$"""
                using Microsoft.Extensions.DependencyInjection;
                namespace N;
                public interface IFoo { }
                public sealed class Impl : IFoo { }
                public static class Reg
                {
                    public static void Setup(IServiceCollection s) => s.AddScoped<IFoo>(p => {{expression}});
                }
                """
        }, runAdapters: true);
        var rows = extraction.Result.Edges.Where(e => e.Kind == nameof(EdgeKind.Registers)).ToArray();
        Assert.Contains(rows, e => e.SourceSymbolId.Split('|')[0] == "T:N.IFoo");
        var expected = new[]
        {
            "M:N.Reg.Setup(Microsoft.Extensions.DependencyInjection.IServiceCollection) -> T:N.Impl framework_derived",
            "T:N.IFoo -> T:N.Impl framework_derived"
        };
        Assert.Equal(expected, rows.Select(e => $"{e.SourceSymbolId.Split('|')[0]} -> {e.TargetSymbolId.Split('|')[0]} {e.Provenance}").Order(StringComparer.Ordinal));
    }
}
