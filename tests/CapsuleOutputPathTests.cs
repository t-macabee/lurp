using Lurp.Handlers;

namespace Lurp.Tests;

public sealed class CapsuleOutputPathTests
{
    [Fact]
    public void CaseDistinctSymbolIdsHaveCaseDistinctPaths()
    {
        var upper = ContextHandler.GetCapsuleOutputPath(".", "M:Dto.Get|App");
        var lower = ContextHandler.GetCapsuleOutputPath(".", "M:Dto.get|App");

        Assert.False(string.Equals(upper, lower, StringComparison.OrdinalIgnoreCase));
        Assert.EndsWith("-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("M:Dto.Get|App")))[..16] + ".json", upper);
    }
}
