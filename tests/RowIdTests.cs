using System.Text.Json;

namespace Lurp.Tests;

public sealed class RowIdTests : QueryFixture
{
    private static readonly Dictionary<string, string> Sources = new()
    {
        ["Rows.cs"] = string.Join('\n',
            "namespace Q;",
            "public class B { public void N() { } }",
            "public class A { public void M(B b) => b.N(); }",
            "public interface I { void N(); }",
            "public class Impl : I { public void N() { } }",
            "public class ContractCaller { public void M(I i) => i.N(); }",
            "public class Base { public virtual void N() { } }",
            "public class Derived : Base { public override void N() { } }",
            "public class OverrideCaller { public void M(Base b) => b.N(); }",
            "")
    };

    private async Task<JsonElement> SingleRowAsync(string anchor, string direction, string dispatch, string farSymbol)
    {
        using var document = await QueryJsonAsync($"--symbol={anchor}", $"--direction={direction}",
            "--relations=Calls", $"--dispatch={dispatch}", "--limit=50");
        return Assert.Single(document.RootElement.GetProperty("rows").EnumerateArray(),
            row => row.GetProperty("symbol").GetProperty("symbol_id").GetString() == farSymbol).Clone();
    }

    private static void AssertIds(JsonElement row, string? source, string? target)
    {
        AssertId(row, "relationship_source_id", source);
        AssertId(row, "relationship_target_id", target);
    }

    private static void AssertId(JsonElement row, string name, string? expected)
    {
        var present = row.TryGetProperty(name, out var value);
        Assert.Equal(expected != null, present);
        if (expected != null)
            Assert.Equal(expected, value.GetString());
    }

    [Fact]
    public async Task DirectIncomingRowKeepsTargetOnly()
    {
        var snapshotId = await IndexFullAsync(ProjectName, Sources);
        var caller = SymbolIdOf(snapshotId, "M:Q.A.M(Q.B)");
        var anchor = SymbolIdOf(snapshotId, "M:Q.B.N");

        AssertIds(await SingleRowAsync(anchor, "incoming", "direct", caller), null, anchor);
    }

    [Fact]
    public async Task DirectOutgoingRowKeepsSourceOnly()
    {
        var snapshotId = await IndexFullAsync(ProjectName, Sources);
        var anchor = SymbolIdOf(snapshotId, "M:Q.A.M(Q.B)");
        var callee = SymbolIdOf(snapshotId, "M:Q.B.N");

        AssertIds(await SingleRowAsync(anchor, "outgoing", "direct", callee), anchor, null);
    }

    [Fact]
    public async Task BridgeRowKeepsBothWhenNeitherIsTheSymbol()
    {
        var snapshotId = await IndexFullAsync(ProjectName, Sources);
        var implementation = SymbolIdOf(snapshotId, "M:Q.Impl.N");
        var contract = SymbolIdOf(snapshotId, "M:Q.I.N");
        var contractCaller = SymbolIdOf(snapshotId, "M:Q.ContractCaller.M(Q.I)");
        var baseMember = SymbolIdOf(snapshotId, "M:Q.Base.N");
        var derivedMember = SymbolIdOf(snapshotId, "M:Q.Derived.N");
        var overrideCaller = SymbolIdOf(snapshotId, "M:Q.OverrideCaller.M(Q.Base)");

        var incoming = await SingleRowAsync(implementation, "incoming", "polymorphic", contractCaller);
        Assert.Equal("via_contract", incoming.GetProperty("dispatch_route").GetString());
        AssertIds(incoming, null, contract);

        var outgoing = await SingleRowAsync(overrideCaller, "outgoing", "polymorphic", derivedMember);
        Assert.Equal("via_override", outgoing.GetProperty("dispatch_route").GetString());
        AssertIds(outgoing, overrideCaller, baseMember);
    }
}
