using Xunit;

namespace ExtractorGate.Tests;

public class AccessorTargetHost
{
    public int P
    {
        get => ExtractorGate.App.ReadOnlyTarget.Run();
        set => ExtractorGate.App.WriteOnlyTarget.Run();
    }
}

public class AccessorTests
{
    private readonly AccessorTargetHost _host = new();

    [Fact]
    public void Getter()
    {
        _ = _host.P;
    }

    [Fact]
    public void Setter()
    {
        _host.P = 1;
    }
}
