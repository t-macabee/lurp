using Xunit;

namespace ExtractorGate.Tests;

public static class MethodGroupHelper
{
    public static void Invoke()
    {
        new ExtractorGate.App.MethodGroupTarget().Invoke();
    }
}

public class MethodGroupTests
{
    [Fact]
    public void Direct()
    {
        Assert.Throws<System.InvalidOperationException>(
            new ExtractorGate.App.MethodGroupTarget().Invoke);
    }

    [Fact]
    public void ViaHelper()
    {
        Assert.Throws<System.InvalidOperationException>(MethodGroupHelper.Invoke);
    }
}
