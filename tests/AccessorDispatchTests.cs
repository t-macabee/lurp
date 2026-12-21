using System.Text.Json;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class AccessorDispatchTests : QueryFixture
{
    private static List<string> RowTargets(JsonElement root, string relation) =>
        root.GetProperty("rows").EnumerateArray()
            .Where(row => row.GetProperty("relation").GetString() == relation)
            .Select(static row => row.GetProperty("symbol").GetProperty("symbol_id").GetString()!)
            .ToList();

    private static string DocId(string symbolId) => symbolId.Split('|')[0];

    private long DispatchCount(string snapshotId, string source, string target) =>
        Sql<long>(
            "SELECT COUNT(*) FROM edges WHERE snapshot_id = @s AND source_symbol_id = @src AND target_symbol_id = @dst AND kind = 'MayDispatchTo';",
            ("@s", snapshotId), ("@src", source), ("@dst", target));

    private DeadCandidateEntry? Candidate(string snapshotId, string docCommentId)
    {
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshotId, null, null, null, false, false, false, 200, null);
        return page.Candidates.SingleOrDefault(candidate => DocId(candidate.SymbolId) == docCommentId);
    }

    [Fact]
    public async Task PropertyReadGivesOneRowPerImplementation()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Users.cs"] = string.Join('\n',
                "namespace Q;",
                "public interface IUser { string UserId { get; } }",
                "public class A : IUser { public string UserId => \"a\"; }",
                "public class B : IUser { public string UserId => \"b\"; }",
                "public class C : IUser { public string UserId => \"c\"; }",
                "public class Reader { public string Run(IUser u) => u.UserId; }",
                "")
        });
        var run = SymbolIdOf(snapshotId, "M:Q.Reader.Run(Q.IUser)");

        using var document = await QueryJsonAsync($"--symbol={run}", "--direction=outgoing", "--relations=Reads", "--limit=500");
        var root = document.RootElement;
        var targets = RowTargets(root, "Reads").Select(DocId).ToList();

        using var anchorDocument = await QueryJsonAsync($"--symbol={run}");
        Assert.Equal(4, FacetsOf(anchorDocument.RootElement)[("outgoing", "Reads")].GetProperty("symbols").GetInt32());
        Assert.Equal(
            ["P:Q.A.UserId", "P:Q.B.UserId", "P:Q.C.UserId", "P:Q.IUser.UserId"],
            targets.Order(StringComparer.Ordinal).ToList());
        Assert.DoesNotContain(targets, target => target.Contains("get_UserId", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VirtualPropertyGivesOneRowPerOverride()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Shapes.cs"] = string.Join('\n',
                "namespace Q;",
                "public class Base { public virtual int X => 0; }",
                "public class D1 : Base { public override int X => 1; }",
                "public class D2 : Base { public override int X => 2; }",
                "public class Reader { public int Run(Base b) => b.X; }",
                "")
        });
        var run = SymbolIdOf(snapshotId, "M:Q.Reader.Run(Q.Base)");

        using var document = await QueryJsonAsync($"--symbol={run}", "--direction=outgoing", "--relations=Reads", "--limit=500");
        var root = document.RootElement;
        var targets = RowTargets(root, "Reads").Select(DocId).ToList();

        using var anchorDocument = await QueryJsonAsync($"--symbol={run}");
        Assert.Equal(3, FacetsOf(anchorDocument.RootElement)[("outgoing", "Reads")].GetProperty("symbols").GetInt32());
        Assert.Equal(["P:Q.Base.X", "P:Q.D1.X", "P:Q.D2.X"], targets.Order(StringComparer.Ordinal).ToList());
        Assert.DoesNotContain(targets, target => target.Contains("get_X", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImplementingGetterStaysLive()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Users.cs"] = string.Join('\n',
                "namespace Q;",
                "internal interface IUser { string UserId { get; } }",
                "internal class A : IUser { public string UserId => \"a\"; }",
                "internal class B : IUser { public string UserId => \"b\"; }",
                "internal class C : IUser { public string UserId => \"c\"; }",
                "internal class Reader { public string Run(IUser u) => u.UserId; }",
                "public static class Entry { public static string Go() => new Reader().Run(new A()) + new Reader().Run(new B()) + new Reader().Run(new C()); }",
                "")
        });

        foreach (var name in new[] { "A", "B", "C" })
        {
            var getter = SymbolIdOf(snapshotId, $"M:Q.{name}.get_UserId");
            Assert.Equal(0L, DispatchCount(snapshotId, SymbolIdOf(snapshotId, "M:Q.IUser.get_UserId"), getter));
            var candidate = Candidate(snapshotId, $"M:Q.{name}.get_UserId");
            Assert.True(candidate == null || candidate.Status != DeadCandidateStatus.ProvedDead,
                $"{name}.get_UserId is proved_dead.");
        }
    }

    [Fact]
    public async Task UnmatchedSetterGetsNoDispatchLiveness()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["A.cs"] = string.Join('\n',
                "namespace Q;",
                "internal interface IA { int X { get; } }",
                "internal class A : IA { public int X { get; set; } }",
                "internal class Reader { public int Run(IA a) => a.X; }",
                "public static class Entry { public static int Go() => new Reader().Run(new A()); }",
                "")
        });

        var setter = Candidate(snapshotId, "M:Q.A.set_X(System.Int32)");
        Assert.NotNull(setter);
        Assert.Equal(DeadCandidateStatus.ProvedDead, setter.Status);
        var getter = Candidate(snapshotId, "M:Q.A.get_X");
        Assert.True(getter == null || getter.Status != DeadCandidateStatus.ProvedDead);
    }

    [Fact]
    public async Task InitImplementationStaysLive()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["C.cs"] = string.Join('\n',
                "namespace Q;",
                "internal interface I { int X { get; init; } }",
                "internal class C : I { public int X { get; init; } }",
                "internal class Reader { public int Run(I i) => i.X; }",
                "public static class Entry { public static int Go() => new Reader().Run(new C()); }",
                "")
        });

        var setter = Candidate(snapshotId, "M:Q.C.set_X(System.Int32)");
        Assert.True(setter == null || setter.Status != DeadCandidateStatus.ProvedDead,
            "C.set_X is proved_dead.");
    }

    [Fact]
    public async Task StaticAbstractOperatorKeepsDispatch()
    {
        var snapshotId = await IndexFullAsync(ProjectName, new Dictionary<string, string>
        {
            ["Add.cs"] = string.Join('\n',
                "namespace Q;",
                "public interface IAdd<T> where T : IAdd<T> { static abstract T operator +(T a, T b); }",
                "public struct N : IAdd<N> { public static N operator +(N a, N b) => a; }",
                "public static class Math2 { public static T Sum<T>(T a, T b) where T : IAdd<T> => a + b; }",
                "")
        });

        var source = SymbolIdOf(snapshotId, "M:Q.IAdd`1.op_Addition(`0,`0)");
        var target = SymbolIdOf(snapshotId, "M:Q.N.op_Addition(Q.N,Q.N)");
        Assert.Equal(1L, DispatchCount(snapshotId, source, target));
    }
}
