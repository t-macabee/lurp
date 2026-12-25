using Lurp.Mcp;
using Lurp.Mcp.Formatting;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using static Lurp.Tests.Mcp.McpReplyReader;

namespace Lurp.Tests.Mcp;

public sealed class McpCollisionTests : IntegrationTestBase
{
    private const string CollidingDocId = "M:Collide.Shared.Run";
    private const string CollidingTypeDocId = "T:Collide.Shared";
    private const string UniqueDocId = "M:Collide.Shared.UniqueA";

    private async Task<string> IndexCollisionAsync()
    {
        CreateProject("CollideA", new Dictionary<string, string>
        {
            ["Shared.cs"] = """
                namespace Collide;
                public class Shared
                {
                    public void Run() { }
                    public void UniqueA() { }
                }
                """
        });
        CreateProject("CollideB", new Dictionary<string, string>
        {
            ["Shared.cs"] = """
                namespace Collide;
                public class Shared
                {
                    public void Run() { }
                }
                """
        });
        return await RunFullIndexAsync(DbPath);
    }

    [Fact]
    public void CompactSymbolId_KeepsFullIdOnlyForCollidingDocIds()
    {
        var full = CollidingDocId + "|CollideA, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
        var colliding = new HashSet<string>(StringComparer.Ordinal) { CollidingDocId };
        var other = new HashSet<string>(StringComparer.Ordinal) { "M:Collide.Shared.Other" };

        Assert.Equal(full, McpTextPrimitives.CompactSymbolId(full, colliding));
        Assert.Equal(CollidingDocId, McpTextPrimitives.CompactSymbolId(full, other));
        Assert.Equal(CollidingDocId, McpTextPrimitives.CompactSymbolId(full, new HashSet<string>(StringComparer.Ordinal)));
        Assert.Equal(CollidingDocId, McpTextPrimitives.CompactSymbolId(full));
    }

    [Fact]
    public async Task StoreAndSession_ReportCollidingDocCommentIds_CacheAndFallback()
    {
        await using var unindexed = McpSessionContext.Create(
            ["--enable-write-tools", $"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        var snapshot = await IndexCollisionAsync();
        using var store = OpenStore(DbPath);

        var storeColliding = store.GetCollidingDocCommentIds(snapshot);
        Assert.Contains(CollidingDocId, storeColliding);
        Assert.Contains(CollidingTypeDocId, storeColliding);
        Assert.DoesNotContain(UniqueDocId, storeColliding);

        var fallback = unindexed.GetCollidingDocIds(store, snapshot);
        Assert.Contains(CollidingDocId, fallback);
        Assert.Contains(CollidingTypeDocId, fallback);
        Assert.DoesNotContain(UniqueDocId, fallback);
        Assert.Same(fallback, unindexed.GetCollidingDocIds(store, snapshot));

        await using var preloaded = McpSessionContext.Create(
            [$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);
        var fromPreload = preloaded.GetCollidingDocIds(store, snapshot);
        Assert.Contains(CollidingDocId, fromPreload);
        Assert.Contains(CollidingTypeDocId, fromPreload);
        Assert.DoesNotContain(UniqueDocId, fromPreload);
    }

    [Fact]
    public async Task CollidingSymbolIds_StayFullAndResolveInFollowUpCalls()
    {
        await IndexCollisionAsync();
        await using var session = McpSessionContext.Create(
            [$"--solution={SolutionPath}", $"--output-dir={TestDir}"]);

        var search = ReadSearch(new SearchTool(session).LurpSearch(query: "Run", type: "symbol"));
        var hits = search.Symbols.Where(s => s.SymbolId.StartsWith(CollidingDocId + "|", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, hits.Length);
        Assert.All(hits, hit => Assert.Contains('|', hit.SymbolId));

        foreach (var hit in hits)
        {
            var resolved = ReadSymbol(new GetSymbolTool(session).LurpGetSymbol(symbol: hit.SymbolId, view: "summary"));
            Assert.Equal(hit.SymbolId, Assert.Single(resolved.Items).SymbolId);
        }

        var first = hits[0].SymbolId;
        Assert.Equal(first, ReadQuery(new QueryTool(session).LurpQuery(symbol: first)).AnchorSymbolId);
        Assert.Equal(first, ReadImpact(new ImpactTool(session).LurpImpact(symbol: first)).SymbolId);
        Assert.Equal(first, ReadContext(new ContextTool(session).LurpContext(symbol: first)).AnchorSymbolId);

        var unique = ReadSearch(new SearchTool(session).LurpSearch(query: "UniqueA", type: "symbol"));
        Assert.Contains(unique.Symbols, s => s.SymbolId == UniqueDocId);
    }
}
