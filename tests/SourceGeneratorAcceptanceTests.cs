using System.Text.Json;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using Lurp.Workspace;
using static Lurp.Tests.SourceGeneratorFixture;
using Xunit.Abstractions;

namespace Lurp.Tests;

public sealed class SourceGeneratorAcceptanceTests(SourceGeneratorFixture fixture, ITestOutputHelper output)
    : IClassFixture<SourceGeneratorFixture>
{
    private const string Inputs = "Web/GeneratedInputs.cs";
    private const string PartialDefinition = "Web/ManualPartial.cs";
    private const string PartialImplementation = "Web/ManualPartial.Implementation.cs";
    private const string OptionsValue = "P:AppOptions.Value" + WebAssembly;
    private const string Setter = "M:AppOptions.set_Value(System.String)" + WebAssembly;
    private const string BindCaller = "M:GeneratedInputs.BindCaller(Microsoft.Extensions.Configuration.IConfiguration)" + WebAssembly;

    [Fact]
    public async Task A1_GeneratedDocumentsMatchCompilerOutput()
    {
        var expected = await RunOracleAsync(fixture.Tree.SolutionPath);
        var index = fixture.Index;
        using var store = index.OpenStore();

        // Check inventory first so schema 57 fails on missing documents.
        var inventory = store.GetDocumentVersionIdsByPath(index.Snapshot);
        // The oracle is the compiler's source-generator output. MSBuild-written intermediate items
        // share the ~generated prefix but come from MSBuild targets, not from generators.
        var actual = inventory.Keys.Where(id => id.Contains("/~generated/", StringComparison.Ordinal) &&
                                                !id.Contains($"/{GeneratedDocumentIdentity.MsBuildIntermediateGenerator}/",
                                                    StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
        Assert.Equal(expected.Select(document => document.Id), actual);
        Assert.Equal(expected.Select(document => $"{document.Id}:{document.Hash}"),
            expected.Select(document => inventory[document.Id]));

        var generatorRows = index.ReadStrings("""
            SELECT d.relative_path || ':' || dv.content_hash || ':' || dv.is_generated
            FROM snapshot_documents sd
            JOIN document_versions dv ON dv.document_version_id = sd.document_version_id
            JOIN documents d ON d.document_id = dv.document_id
            WHERE sd.snapshot_id = @snapshot AND dv.origin = 'generator'
            ORDER BY d.relative_path;
            """);
        Assert.Equal(expected.Select(document => $"{document.Id}:{document.Hash}:1"), generatorRows);
    }

    [Fact]
    public void G05_GeneratedSitesUseDocumentIds()
    {
        var index = fixture.Index;
        using var connection = TestDatabase.OpenReadOnly(index.DbPath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH locations(table_name, path) AS (
              SELECT 'edge_sites', s.document_path
              FROM edge_sites s JOIN edges e ON e.edge_id = s.edge_id
              WHERE e.snapshot_id = @snapshot
              UNION ALL
              SELECT 'edges', source_document_path FROM edges WHERE snapshot_id = @snapshot
              UNION ALL
              SELECT 'binding_incompleteness', document_path FROM binding_incompleteness WHERE snapshot_id = @snapshot
              UNION ALL
              SELECT 'diagnostics', document_path FROM diagnostics WHERE snapshot_id = @snapshot
            )
            SELECT table_name, path FROM locations
            WHERE path IS NOT NULL
            ORDER BY table_name, path;
            """;
        command.Parameters.AddWithValue("@snapshot", index.Snapshot);
        var cacheRoot = OperatingSystem.IsLinux() ? Path.Combine(index.Cache, "lurp") : LurpCache.CacheRoot();
        var absoluteCache = PathNormalizer.ToForwardSlash(cacheRoot) + "/";
        var relativeCache = PathNormalizer.ToGitRelative(cacheRoot, fixture.Tree.Root) + "/";
        using var reader = command.ExecuteReader();
        var leaks = new List<string>();
        while (reader.Read())
        {
            var storedPath = reader.GetString(1);
            var path = PathNormalizer.ToForwardSlash(storedPath);
            if (path.StartsWith(absoluteCache, PathNormalizer.PathComparison) ||
                path.StartsWith(relativeCache, PathNormalizer.PathComparison))
            {
                leaks.Add($"{reader.GetString(0)}: {storedPath}");
            }
        }
        Assert.True(leaks.Count == 0, string.Join(Environment.NewLine, leaks.Take(10)));
    }

    [Fact]
    public void A2_GeneratedUsesProtectOptionsAndPayloadFromProvedDead()
    {
        var index = fixture.Index;
        using var store = index.OpenStore();
        var page = store.GetDeadCandidatesPage(index.Snapshot, "Web", Inputs, null,
            includePublic: true, includeGenerated: true, includeTests: false, limit: 1000, cursor: null);
        string[] used =
        [
            OptionsValue,
            "M:AppOptions.get_Value" + WebAssembly,
            Setter,
            "M:Payload.#ctor(System.String)" + WebAssembly
        ];
        var provedDead = page.Candidates.Where(candidate => used.Contains(candidate.SymbolId)
                && candidate.Status == DeadCandidateStatus.ProvedDead)
            .Select(candidate => candidate.SymbolId).ToArray();

        foreach (var id in used)
            Assert.NotNull(store.GetSymbolInfo(id, index.Snapshot));

        Assert.Empty(provedDead);
    }

    [Theory]
    [InlineData("P:PayloadJson.Default", "PayloadJson.g.cs")]
    [InlineData("P:PayloadJson.Payload", "PayloadJson.Payload.g.cs")]
    [InlineData("M:AppOptionsValidator.Validate(System.String,AppOptions)", "Validators.g.cs")]
    [InlineData("M:Microsoft.Extensions.Configuration.Binder.SourceGeneration.BindingExtensions.Get``1(Microsoft.Extensions.Configuration.IConfiguration)", "BindingExtensions.g.cs")]
    public void A3_GetSymbolShowsGeneratedDeclarationsOnlyWithFlag(string docCommentId, string hint)
    {
        var index = fixture.Index;
        // Use the file-local ID to locate the interceptor. Its raw ID is not the D5 ID.
        var symbol = hint == "BindingExtensions.g.cs" ? Interceptor : docCommentId;
        var flag = $"--symbol={symbol}";
        using var found = GetSymbolMetadataJson(index, flag, "--include-generated");
        var location = Assert.Single(found.RootElement.GetProperty("locations").EnumerateArray());
        var path = location.GetProperty("document_path").GetString();
        Assert.StartsWith("Web/~generated/Web/", path, StringComparison.Ordinal);
        Assert.EndsWith("/" + hint, path, StringComparison.Ordinal);
        if (hint == "BindingExtensions.g.cs")
            Assert.Equal(Interceptor, found.RootElement.GetProperty("symbol_id").GetString());

        var hidden = SourceGeneratorTree.Command("get-symbol", index.OutputDir, index.Cache, "--view=metadata", flag);
        Assert.True(hidden.ExitCode == 1, hidden.Stdout + hidden.Stderr);
    }

    private static JsonDocument GetSymbolMetadataJson(GeneratorIndex index, params string[] args)
    {
        var result = SourceGeneratorTree.Command("get-symbol", index.OutputDir, index.Cache, ["--view=metadata", .. args]);
        Assert.True(result.ExitCode == 0, $"Exit {result.ExitCode}\n{result.Stderr}\n{result.Stdout}");
        return JsonDocument.Parse(result.Stdout);
    }

    [Fact]
    public void A4_ImpactFollowsTheCompilerInterceptorToTheCaller()
    {
        using var response = fixture.Index.Json("impact", $"--symbol={Setter}",
            "--direction=upstream", "--max-depth=4", "--limit=100");
        var reached = response.RootElement.GetProperty("symbols").EnumerateArray().ToArray();
        var caller = Assert.Single(reached, row => row.GetProperty("symbol_id").GetString() == BindCaller);
        Assert.Equal(4, caller.GetProperty("depth").GetInt32());
        var hops = ImpactJson.WitnessHops(response.RootElement, caller);
        Assert.Collection(hops,
            hop => AssertHop(hop, "BindingExtensions.BindCore", OptionsValue, "Writes", Binder, 72),
            hop => AssertHop(hop, "BindingExtensions.GetCore", hops[0].GetProperty("source_symbol_id").GetString(), "Calls", Binder, 59),
            hop => AssertHop(hop, "BindingExtensions.Get``1", hops[1].GetProperty("source_symbol_id").GetString(), "Calls", Binder, 39),
            hop => AssertHop(hop, "GeneratedInputs.BindCaller", Interceptor, "Calls", Inputs, 20));
        Assert.Equal("compiler_proved", hops[3].GetProperty("provenance").GetString());

        static void AssertHop(JsonElement hop, string source, string? target,
            string kind, string document, int line)
        {
            Assert.Contains(source, hop.GetProperty("source_symbol_id").GetString(), StringComparison.Ordinal);
            Assert.Equal(target, hop.GetProperty("target_symbol_id").GetString());
            Assert.Equal(kind, hop.GetProperty("edge_kind").GetString());
            Assert.Contains(hop.GetProperty("sites").EnumerateArray(), site =>
                site.GetProperty("document").GetString() == document && site.GetProperty("line").GetInt32() == line);
        }
    }

    [Theory]
    [InlineData("M:GeneratedInputs.Rx", Inputs, WebRegex)]
    [InlineData("P:GeneratedInputs.RxProperty", Inputs, WebRegex)]
    [InlineData("E:ManualPartial.Changed", PartialDefinition, PartialImplementation)]
    public void A5_PartialMemberHasBothParts(string member, string definition, string implementation)
    {
        var index = fixture.Index;
        using var store = index.OpenStore();
        var id = member + WebAssembly;
        var info = Assert.IsType<IndexedSymbolInfo>(store.GetSymbolInfo(id, index.Snapshot));
        var locations = store.GetDeclarationLocations(id, index.Snapshot, includeGenerated: true);
        Assert.Equal(new[] { definition, implementation }.Order(StringComparer.Ordinal),
            locations.Select(location => location.DocumentPath).Order(StringComparer.Ordinal));
        Assert.True(info.IsPartial);
    }

    [Theory]
    [InlineData("M:ManualPartial.get_Block", "M:ManualPartial.ReadBlock", 5)]
    [InlineData("M:ManualPartial.get_Expression", "M:ManualPartial.ReadExpression", 8)]
    [InlineData("M:ManualPartial.add_Changed(System.Action)", "M:ManualPartial.Subscribe", 12)]
    public void A6_PartialAccessorCallsFromItsImplementation(string accessor, string callee, int line)
    {
        var index = fixture.Index;
        using var store = index.OpenStore();
        var calls = FakeEdgePages.ReadOutgoing(store, index.Snapshot, accessor + WebAssembly)
            .Where(edge => edge.Kind == "Calls");
        var call = Assert.Single(calls);
        Assert.Equal(callee + WebAssembly, call.TargetSymbolId);
        var sites = store.GetEdgeSites(index.Snapshot, [(call.SourceSymbolId, call.TargetSymbolId, call.Kind)]);
        Assert.Contains(Assert.Single(sites).Value, site =>
            site.DocumentPath == PartialImplementation && site.StartLine + 1 == line);
    }

    [Fact]
    public async Task A10_UnchangedTreeIsFresh()
    {
        var index = fixture.Index;
        await using var session = McpSessionContext.Create([$"--output-dir={index.OutputDir}"]);
        using var status = JsonDocument.Parse(McpToolText.Of(await new StatusTool(session).LurpStatus()));
        var cheap = status.RootElement.GetProperty("freshness");
        Assert.Equal("documents_only", cheap.GetProperty("scope").GetString());
        Assert.Equal("fresh", cheap.GetProperty("state").GetString());
        Assert.Equal(0, cheap.GetProperty("changed_document_count").GetInt32());

        using var required = GetSymbolMetadataJson(index, "--symbol=P:AppOptions.Value",
            "--freshness=hash", "--require-fresh");
        Assert.Equal("fresh", required.RootElement.GetProperty("freshness").GetProperty("state").GetString());
        using var full = index.Json("status", $"--solution={fixture.Tree.SolutionPath}");
        Assert.True(full.RootElement.GetProperty("freshness_checked").GetBoolean());
        Assert.True(full.RootElement.GetProperty("is_fresh").GetBoolean(), full.RootElement.ToString());

        var physicalPath = Path.Combine(fixture.Tree.Root, WebRegex);
        Directory.CreateDirectory(Path.GetDirectoryName(physicalPath)!);
        try
        {
            File.WriteAllText(physicalPath, "internal class PhysicalFile { }");
            using var store = index.OpenStore();
            var stamp = WorkspaceFreshness.CheckFreshnessCheap(store, index.Snapshot, FreshnessMode.Hash);
            Assert.Equal("stale", stamp.State);
            Assert.Contains(WebRegex, stamp.ChangedDocumentsSample);
        }
        finally
        {
            TestFiles.DeleteFile(physicalPath);
            var generatedDirectory = Path.Combine(fixture.Tree.Root, "Web", "~generated");
            if (Directory.Exists(generatedDirectory))
                TestFiles.DeleteDirectory(generatedDirectory);
        }
    }

    [Fact]
    public void A12_OrphanCleanupKeepsEdgesWithGeneratorEndpoints()
    {
        var index = fixture.Index;
        output.WriteLine(index.Log);
        Assert.Contains("other=0)", index.Log, StringComparison.Ordinal);
        using var store = index.OpenStore();

        // These source reads bind to JSON generator declarations.
        var reads = FakeEdgePages.ReadOutgoing(store, index.Snapshot, "M:GeneratedInputs.JsonCaller" + WebAssembly)
            .Where(edge => edge.Kind == "Reads").Select(edge => edge.TargetSymbolId).ToArray();
        Assert.Contains("P:PayloadJson.Default" + WebAssembly, reads);
        Assert.Contains("P:PayloadJson.Payload" + WebAssembly, reads);

        // The regex implementation reads a field in the regex generator namespace.
        Assert.Contains(FakeEdgePages.ReadOutgoing(store, index.Snapshot, "M:GeneratedInputs.Rx" + WebAssembly), edge =>
            edge.Kind == "Reads"
            && edge.TargetSymbolId.StartsWith("F:System.Text.RegularExpressions.Generated.", StringComparison.Ordinal)
            && store.GetDeclarationLocations(edge.TargetSymbolId, index.Snapshot, includeGenerated: true)
                .Any(location => location.DocumentPath == WebRegex));
    }

    [Fact]
    public void A15_FileLocalHelpersHaveSeparateIdsAndCalls()
    {
        var index = fixture.Index;
        using var store = index.OpenStore();
        var ids = index.ReadStrings("""
            SELECT s.symbol_id FROM snapshot_symbols ss JOIN symbols s USING (symbol_id)
            WHERE ss.snapshot_id = @snapshot AND (s.doc_comment_id = 'T:Helper' OR s.doc_comment_id LIKE 'T:Helper;file=%')
            ORDER BY s.symbol_id;
            """);
        Assert.Equal(
            ["T:Helper;file=Web/FirstHelper.cs" + WebAssembly, "T:Helper;file=Web/SecondHelper.cs" + WebAssembly],
            ids);

        AssertHelper(ids[0], "Web/FirstHelper.cs", "M:Helper.Read;file=Web/FirstHelper.cs", "M:FirstHelperCaller.Call");
        AssertHelper(ids[1], "Web/SecondHelper.cs", "M:Helper.Read;file=Web/SecondHelper.cs", "M:SecondHelperCaller.Call");
        return;

        void AssertHelper(string type, string document, string method, string caller)
        {
            var location = Assert.Single(store.GetDeclarationLocations(type, index.Snapshot, includeGenerated: true));
            Assert.Equal(document, location.DocumentPath);
            var edge = Assert.Single(FakeEdgePages.ReadIncoming(store, index.Snapshot, method + WebAssembly),
                edge => edge.Kind == "Calls");
            Assert.Equal(caller + WebAssembly, edge.SourceSymbolId);
            var sites = store.GetEdgeSites(index.Snapshot, [(edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind)]);
            Assert.Equal(document, Assert.Single(Assert.Single(sites).Value).DocumentPath);
        }
    }
}
