using System.Text.Json;

namespace Lurp.Tests;

/// <summary>
///     Reads an impact response: a symbol's witness path names its hops by index into the
///     page-level <c>hops</c> table (the response root, or the JSONL meta record).
/// </summary>
public static class ImpactJson
{
    public static JsonElement[] WitnessHops(JsonElement hopTableOwner, JsonElement symbol)
    {
        var table = hopTableOwner.GetProperty("hops");
        var path = symbol.GetProperty("witness_path");
        var hops = path.GetProperty("hop_indexes").EnumerateArray()
            .Select(index => table[index.GetInt32()])
            .ToArray();
        Assert.Equal(path.GetProperty("total_steps").GetInt32(), hops.Length);
        return hops;
    }
}
