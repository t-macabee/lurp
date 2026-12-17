using Lurp.Storage;
using System.Text.Json;

namespace Lurp.Tests;

public sealed class RegistrationFactTestsFactories : InMemoryTestBase
{
    [Theory]
    [InlineData("s.AddScoped<IFoo>(p => (new Impl()))", "factory_new")]
    [InlineData("s.AddScoped<Impl>(p => new())", "factory_new")]
    [InlineData("s.TryAddScoped<IFoo>(p => p.GetRequiredService<Impl>())", "factory_get_required_service")]
    [InlineData("s.AddKeyedScoped<IFoo>(1, (p, key) => p.GetRequiredService<Impl>())", "factory_get_required_service")]
    [InlineData("s.AddSingleton<IFoo>(p => ServiceProviderServiceExtensions.GetRequiredService<Impl>(p))", "factory_get_required_service")]
    [InlineData("s.Add(ServiceDescriptor.Scoped<IFoo>(p => new Impl()))", "factory_new")]
    [InlineData("s.TryAdd(new ServiceDescriptor(typeof(IFoo), p => new Impl(), ServiceLifetime.Scoped))", "factory_new")]
    [InlineData("s.AddScoped<IFoo>(p => other.GetRequiredService<Impl>())", "factory_unknown")]
    [InlineData("s.AddScoped<IFoo>(p => GetRequiredService<Impl>(p))", "factory_unknown")]
    [InlineData("s.AddScoped<IFoo>(p => (IFoo)new Impl())", "factory_unknown")]
    [InlineData("s.AddScoped<IFoo>(p => p == null ? new Impl() : new Impl())", "factory_unknown")]
    [InlineData("s.AddScoped<IFoo>(p => Wrap(new Impl()))", "factory_unknown")]
    [InlineData("s.AddScoped<IFoo>(p => { return new Impl(); })", "factory_unknown")]
    [InlineData("s.AddScoped<IFoo>(factory)", "factory_unknown")]
    [InlineData("s.AddScoped<IFoo>(Make)", "factory_unknown")]
    [InlineData("s.AddScoped<IFoo>(p => p.GetRequiredService<IFoo>())", "factory_unknown")]
    [InlineData("s.AddScoped<IFoo>(p => new Generic<T>())", "factory_unknown")]
    [InlineData("s.AddScoped<Func<IFoo>>(p => () => new Impl())", "factory_unknown")]
    [InlineData("s.AddSingleton<System.Threading.Tasks.Task<IFoo>>(async p => new Impl())", "factory_unknown")]
    public async Task FactoryRoot(string registration, string form)
    {
        var extraction = await ExtractAsync(new Dictionary<string, string>
        {
            ["Reg.cs"] = $$"""
                using System;
                using Microsoft.Extensions.DependencyInjection;
                using Microsoft.Extensions.DependencyInjection.Extensions;
                namespace N;
                public interface IFoo { }
                public sealed class Impl : IFoo { }
                public sealed class Generic<T> : IFoo { }
                public static class Reg
                {
                    static T GetRequiredService<T>(IServiceProvider p) => default!;
                    static Impl Wrap(Impl x) => x;
                    static Impl Make(IServiceProvider p) => new Impl();
                    public static void Setup<T>(IServiceCollection s, IServiceProvider other, Func<IServiceProvider, IFoo> factory)
                    {
                        {{registration}};
                    }
                }
                """
        }, runAdapters: true);
        var rows = extraction.Result.Edges.Where(e => e.Kind == "Registers").ToArray();
        var unknown = form == "factory_unknown";
        Assert.Equal(unknown ? 1 : 2, rows.Length);
        var payload = Assert.Single(rows.Select(e => e.RegistrationJson).Distinct());
        using var json = JsonDocument.Parse(Assert.IsType<string>(payload));
        var descriptor = Assert.Single(json.RootElement.EnumerateArray());
        Assert.Equal(form, descriptor.GetProperty("form").GetString());
        Assert.StartsWith("M:N.Reg.Setup", descriptor.GetProperty("owner_id").GetString(), StringComparison.Ordinal);
        if (registration.StartsWith("s.Add(", StringComparison.Ordinal))
            Assert.StartsWith("M:System.Collections.Generic.ICollection", descriptor.GetProperty("method_id").GetString(), StringComparison.Ordinal);
        if (unknown)
        {
            Assert.Null(descriptor.GetProperty("implementation_id").GetString());
            Assert.Equal(rows[0].SourceSymbolId, rows[0].TargetSymbolId);
            Assert.Equal(Provenance.RuntimeUnknown, rows[0].Provenance);
            return;
        }
        Assert.StartsWith("T:N.Impl|", descriptor.GetProperty("implementation_id").GetString(), StringComparison.Ordinal);
        Assert.Contains(rows, e => e.SourceSymbolId == descriptor.GetProperty("service_id").GetString());
        Assert.Contains(rows, e => e.SourceSymbolId == descriptor.GetProperty("owner_id").GetString());
        Assert.All(rows, e => Assert.Equal(descriptor.GetProperty("implementation_id").GetString(), e.TargetSymbolId));
    }
}
