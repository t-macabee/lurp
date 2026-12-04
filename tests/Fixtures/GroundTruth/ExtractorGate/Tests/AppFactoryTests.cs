using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace ExtractorGate.Tests;

public sealed class AppFactory : WebApplicationFactory<ExtractorGate.App.ItemsController> { }

public class AppFactoryTests : IClassFixture<AppFactory>
{
    [Fact]
    public void Starts() { }
}
