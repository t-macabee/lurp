using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Parity.Shared;
using Lurp.Storage;

namespace Lurp.Tests;

public sealed class UncertaintyGroupTests : IntegrationTestBase
{
    private static string ManyReflectionSource(int count)
    {
        var source = new StringBuilder();
        source.AppendLine("namespace Fixture;");
        source.AppendLine();
        source.AppendLine("public static class ReflectionHost");
        source.AppendLine("{");
        source.AppendLine("    public static void All(string name)");
        source.AppendLine("    {");
        for (var i = 0; i < count; i++)
            source.AppendLine(CultureInfo.InvariantCulture, $"        M{i:D2}(name);");
        source.AppendLine("    }");
        for (var i = 0; i < count; i++)
            source.AppendLine(CultureInfo.InvariantCulture, $"    public static void M{i:D2}(string name) => System.Type.GetType(name);");
        source.AppendLine("}");
        return source.ToString();
    }

    private async Task<McpServeProcess> StartServerAsync()
    {
        var server = McpServeProcess.Start(LurpTool.Argv("--mode=serve", $"--solution={SolutionPath}", $"--output-dir={TestDir}"));
        await server.Client.InitializeAsync("uncertainty-groups", TimeSpan.FromSeconds(30));
        return server;
    }

    private static async Task<JsonElement> CallCapsuleAsync(McpServeProcess server, string symbol, int contentBudget, bool? includeGenerated = null, int? maxHops = null)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["symbol"] = symbol,
            ["content_budget"] = contentBudget,
            ["max_hops"] = maxHops ?? 2
        };
        if (contentBudget > 40000)
            arguments["max_bytes"] = contentBudget;
        if (includeGenerated.HasValue)
            arguments["include_generated"] = includeGenerated.Value;
        var result = await server.Client.CallToolAsync("lurp_context", arguments, TimeSpan.FromSeconds(60));
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.GetRawText());
        return result.GetProperty("structuredContent").GetProperty("capsule").Clone();
    }

    private long CountSql(string sql, string snapshotId, params (string Name, object Value)[] extra)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@snapshot", snapshotId);
        foreach (var (name, value) in extra)
            command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private void ExecuteSql(string sql, string snapshotId)
    {
        using var connection = OpenDbConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@snapshot", snapshotId);
        command.ExecuteNonQuery();
    }

    private static Dictionary<string, JsonElement[]> Groups(JsonElement capsule)
    {
        var uncertainties = capsule.GetProperty("uncertainties");
        Assert.Equal(JsonValueKind.Array, uncertainties.ValueKind);
        var elements = uncertainties.EnumerateArray().Select(static element => element.Clone()).ToArray();
        if (elements.Length == 0)
            return [];
        var omitted = capsule.TryGetProperty("uncertainties_omitted", out var value) ? value.GetRawText() : "absent";
        var flat = string.Join(",", elements.Select(element =>
            element.TryGetProperty("relationship_kind", out var kind) ? kind.GetString() : element.GetRawText()));
        Assert.True(elements.All(static element => element.TryGetProperty("kind", out var kind)
                                                 && kind.ValueKind == JsonValueKind.String
                                                 && element.TryGetProperty("count", out var count)
                                                 && count.ValueKind == JsonValueKind.Number
                                                 && element.TryGetProperty("items", out var items)
                                                 && items.ValueKind == JsonValueKind.Array),
            $"uncertainties are not kind groups (uncertainties_omitted={omitted}): {flat}");
        return elements.ToDictionary(static element => element.GetProperty("kind").GetString()!, static element => element.GetProperty("items").EnumerateArray().Select(static item => item.Clone()).ToArray());
    }

    private static JsonElement Group(JsonElement capsule, string kind)
    {
        var uncertainties = capsule.GetProperty("uncertainties");
        var matches = uncertainties.EnumerateArray()
            .Where(group => group.GetProperty("kind").GetString() == kind)
            .Select(static group => group.Clone())
            .ToList();
        Assert.True(matches.Count == 1, $"Expected one group '{kind}', found {matches.Count}.");
        return matches[0];
    }

    [Fact]
    public async Task CutKeepsEveryKind()
    {
        CreateProject("Fixture", new Dictionary<string, string>
        {
            ["Reflection.cs"] = ManyReflectionSource(30)
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        ExecuteSql("DELETE FROM binding_incompleteness WHERE snapshot_id = @snapshot;", snapshotId);
        using (var store = OpenStore(DbPath))
        {
            store.SaveBindingIncompleteness(snapshotId,
            [
                new BindingIncompletenessRecord("Fixture", "src/Fixture/Reflection.cs", "compiler_error", 3, "0.0.0"),
                new BindingIncompletenessRecord("Fixture", "src/Fixture/Reflection.cs", "analyzer_load_failed", 1, "0.0.0")
            ]);
        }
        Assert.Equal(30, CountSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = @snapshot AND kind = 'ReflectionTargetUnknown';", snapshotId));
        Assert.Equal(2, CountSql("SELECT COUNT(*) FROM binding_incompleteness WHERE snapshot_id = @snapshot;", snapshotId));

        using var server = await StartServerAsync();
        var capsule = await CallCapsuleAsync(server, "Fixture.ReflectionHost.All", 8000, maxHops: 1);

        var groups = Groups(capsule);
        var omittedText = capsule.TryGetProperty("uncertainties_omitted", out var omittedValue) ? omittedValue.GetRawText() : "absent";
        Assert.True(groups.ContainsKey("ReflectionTargetUnknown") && groups.ContainsKey("binding_incompleteness"),
            $"Expected reflection and binding groups (uncertainties_omitted={omittedText}, uncertainties={capsule.GetProperty("uncertainties").GetRawText()}), found: {string.Join(",", groups.Keys)}");
        var reflection = Group(capsule, "ReflectionTargetUnknown");
        var binding = Group(capsule, "binding_incompleteness");
        Assert.Equal(30, reflection.GetProperty("count").GetInt32());
        Assert.Equal(2, binding.GetProperty("count").GetInt32());
        var shown = reflection.GetProperty("items").GetArrayLength() + binding.GetProperty("items").GetArrayLength();
        Assert.True(shown < 32, $"Expected a cut, but all {shown} items were shown.");
        Assert.False(capsule.TryGetProperty("uncertainties_omitted", out _), "uncertainties_omitted is still present.");
        Assert.Contains(capsule.GetProperty("omitted_tiers").EnumerateArray(),
            entry => entry.GetProperty("category").GetString() == "uncertainties"
                     && entry.GetProperty("reason").GetString() == "budget_exhausted");
    }

    [Fact]
    public async Task Counts()
    {
        CreateProject("Fixture", new Dictionary<string, string>
        {
            ["Fixture.cs"] = """
                using System;
                using System.Threading;
                using System.Threading.Tasks;
                using MediatR;
                using Microsoft.Extensions.DependencyInjection;
                using Scrutor;

                namespace Fixture;

                public class NamedTarget { }

                public interface IInherited { void Run(); }
                public class Plain { public void Run() { } }
                public class Late : Plain, IInherited { }

                public class VirtualBase { public virtual void Act() { } }
                public class VirtualDerived : VirtualBase
                {
                    public override void Act() { base.Act(); }
                }

                public interface IScanned { void Go(); }
                public class Scanned : IScanned { public void Go() { } }

                public class Ping : IRequest<string> { }
                public class PingHandler : IRequestHandler<Ping, string>
                {
                    public Task<string> Handle(Ping request, CancellationToken ct) => Task.FromResult("pong");
                }
                public static class Setup
                {
                    public static void Register(IServiceCollection services)
                    {
                        services.Scan(scan => scan.FromAssemblyOf<Scanned>().AddClasses(c => c.AssignableTo<IScanned>()).AsImplementedInterfaces());
                        services.AddLogging();
                    }
                }

                public class FixtureHost : IPipelineBehavior<Ping, string>
                {
                    public Task<string> Handle(Ping request, RequestHandlerDelegate<string> next, CancellationToken ct)
                        => next();

                    public static void Anchor(IServiceCollection services, IInherited value, string name)
                    {
                        Type.GetType("Fixture.NamedTarget");
                        Type.GetType(name);
                        value.Run();
                        new VirtualDerived().Act();
                        Setup.Register(services);
                        new PingHandler().Handle(new Ping(), default);
                        GeneratedHelper.Ping();
                    }
                }
                """,
            ["Generated.g.cs"] = """
                namespace Fixture;
                public static class GeneratedHelper { public static void Ping() { } }
                """
        }, packageReferences: ["Scrutor@4.2.2", "MediatR@12.4.1"], frameworkReferences: ["Microsoft.AspNetCore.App"]);
        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        ExecuteSql("DELETE FROM binding_incompleteness WHERE snapshot_id = @snapshot;", snapshotId);
        using (var store = OpenStore(DbPath))
        {
            store.SaveBindingIncompleteness(snapshotId,
            [
                new BindingIncompletenessRecord("Fixture", "src/Fixture/Fixture.cs", "compiler_error", 2, "0.0.0"),
                new BindingIncompletenessRecord("Fixture", "src/Fixture/Fixture.cs", "analyzer_load_failed", 1, "0.0.0")
            ]);
        }

        Assert.Equal(1, CountSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = @snapshot AND kind = 'ReflectionNameCandidate';", snapshotId));
        Assert.Equal(1, CountSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = @snapshot AND kind = 'ReflectionTargetUnknown';", snapshotId));
        Assert.Equal(1, CountSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = @snapshot AND kind = 'MayDispatchTo' AND provenance <> 'compiler_proved';", snapshotId));
        Assert.Equal(1, CountSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = @snapshot AND kind = 'Registers' AND provenance = 'convention';", snapshotId));
        Assert.Equal(1, CountSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = @snapshot AND kind = 'Registers' AND provenance = 'runtime_unknown';", snapshotId));
        Assert.Equal(2, CountSql("SELECT COUNT(*) FROM binding_incompleteness WHERE snapshot_id = @snapshot;", snapshotId));
        Assert.Equal(1, CountSql("SELECT COUNT(*) FROM annotations WHERE snapshot_id = @snapshot AND kind = 'unmodeled_mediatr_pattern';", snapshotId));
        Assert.Equal(2, CountSql("SELECT COUNT(*) FROM declarations WHERE is_generated = 1;", snapshotId));

        using var server = await StartServerAsync();
        var capsule = await CallCapsuleAsync(server, "Fixture.FixtureHost.Anchor", 200_000, maxHops: 2);
        var groups = capsule.GetProperty("uncertainties").EnumerateArray().ToList();
        var expected = new (string Kind, int Count)[]
        {
            ("ReflectionNameCandidate", 1),
            ("ReflectionTargetUnknown", 1),
            ("MayDispatchTo", 1),
            ("receiver_constraints_unavailable", 1),
            ("Registers", 2),
            ("binding_incompleteness", 2),
            ("unmodeled_mediatr_pattern", 1),
            ("generated_excluded", 2)
        };
        Assert.Equal(expected.Select(static item => item.Kind), groups.Select(static group => group.GetProperty("kind").GetString()));
        Assert.Equal(expected.Select(static item => item.Count), groups.Select(static group => group.GetProperty("count").GetInt32()));
        Assert.Equal(expected.Sum(static item => item.Count), groups.Sum(static group => group.GetProperty("count").GetInt32()));
        var items = groups.SelectMany(static group => group.GetProperty("items").EnumerateArray()).ToList();
        Assert.All(items, item => Assert.Contains(groups, group =>
            group.GetProperty("items").EnumerateArray().Any(element => element.GetRawText() == item.GetRawText())
            && group.GetProperty("kind").GetString() == item.GetProperty("relationship_kind").GetString()));
        Assert.Contains(items, static item => item.GetProperty("relationship_kind").GetString() == "generated_excluded"
                                              && item.GetProperty("description").GetString()!.Contains("GeneratedHelper", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HeadersOnly()
    {
        CreateProject("Fixture", new Dictionary<string, string>
        {
            ["Fixture.cs"] = """
                using System;
                namespace Fixture;
                public static class FixtureHost
                {
                    public static void Anchor(string name)
                    {
                        Type.GetType("Fixture.NamedTarget");
                        Type.GetType(name);
                    }
                }
                public class NamedTarget { }
                """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        ExecuteSql("DELETE FROM binding_incompleteness WHERE snapshot_id = @snapshot;", snapshotId);
        using (var store = OpenStore(DbPath))
        {
            store.SaveBindingIncompleteness(snapshotId,
            [
                new BindingIncompletenessRecord("Fixture", "src/Fixture/Fixture.cs", "compiler_error", 1, "0.0.0")
            ]);
        }
        Assert.Equal(1, CountSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = @snapshot AND kind = 'ReflectionNameCandidate';", snapshotId));
        Assert.Equal(1, CountSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = @snapshot AND kind = 'ReflectionTargetUnknown';", snapshotId));
        Assert.Equal(1, CountSql("SELECT COUNT(*) FROM binding_incompleteness WHERE snapshot_id = @snapshot;", snapshotId));

        using var server = await StartServerAsync();
        var capsule = await CallCapsuleAsync(server, "Fixture.FixtureHost.Anchor", 3400, maxHops: 1);

        var expected = new (string Kind, int Count)[]
        {
            ("ReflectionNameCandidate", 1),
            ("ReflectionTargetUnknown", 1),
            ("binding_incompleteness", 1)
        };
        var groups = capsule.GetProperty("uncertainties").EnumerateArray().ToList();
        Assert.Equal(expected.Select(static item => item.Kind), groups.Select(static group => group.GetProperty("kind").GetString()));
        Assert.Equal(expected.Select(static item => item.Count), groups.Select(static group => group.GetProperty("count").GetInt32()));
        Assert.All(groups, static group => Assert.Equal(0, group.GetProperty("items").GetArrayLength()));
        Assert.Contains(capsule.GetProperty("omitted_tiers").EnumerateArray(),
            entry => entry.GetProperty("category").GetString() == "uncertainties"
                     && entry.GetProperty("reason").GetString() == "budget_exhausted");
    }

    [Fact]
    public async Task GeneratedExclusionFollowsIncludeGenerated()
    {
        CreateProject("Fixture", new Dictionary<string, string>
        {
            ["Fixture.cs"] = """
                namespace Fixture;
                public static class FixtureHost
                {
                    public static void Anchor() => GeneratedHelper.Ping();
                }
                """,
            ["Generated.g.cs"] = """
                namespace Fixture;
                public static class GeneratedHelper { public static void Ping() { } }
                """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        Assert.Equal(2, CountSql("SELECT COUNT(*) FROM declarations WHERE is_generated = 1;", snapshotId));

        using var server = await StartServerAsync();
        var excluded = await CallCapsuleAsync(server, "Fixture.FixtureHost.Anchor", 50_000, includeGenerated: false, maxHops: 1);
        var included = await CallCapsuleAsync(server, "Fixture.FixtureHost.Anchor", 50_000, includeGenerated: true, maxHops: 1);

        var excludedGroup = Group(excluded, "generated_excluded");
        Assert.Equal(2, excludedGroup.GetProperty("count").GetInt32());
        Assert.Equal(2, excludedGroup.GetProperty("items").GetArrayLength());
        Assert.Contains(excludedGroup.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("symbol_ids").EnumerateArray().Single().GetString()!.Contains("GeneratedHelper.Ping", StringComparison.Ordinal));
        Assert.Contains(excludedGroup.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("symbol_ids").EnumerateArray().Single().GetString()!.StartsWith("T:Fixture.GeneratedHelper|", StringComparison.Ordinal));
        Assert.DoesNotContain(included.GetProperty("uncertainties").EnumerateArray(),
            group => group.GetProperty("kind").GetString() == "generated_excluded");
    }
    [Fact]
    public async Task BudgetKeepsReserveSplitBetweenUncertaintiesAndVerification()
    {
        CreateProject("Fixture", new Dictionary<string, string>
        {
            ["Reflection.cs"] = ManyReflectionSource(30) + """

                public static class ReflectionChecks
                {
                    public static void Check() => ReflectionHost.M01("");
                }
                """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchorId = ResolveSymbolId(snapshotId, "global::Fixture.ReflectionHost.All");
        var checkId = ResolveSymbolId(snapshotId, "global::Fixture.ReflectionChecks.Check");
        using (var store = OpenStore(DbPath))
        {
            store.SaveEdges(snapshotId,
            [
                new EdgeRecord
                {
                    SourceSymbolId = anchorId,
                    TargetSymbolId = checkId,
                    Kind = nameof(EdgeKind.TestedBy),
                    Provenance = Provenance.CompilerProved,
                    ExtractorVersion = "1.0.0",
                    SourceDocumentPath = "src/Fixture/Reflection.cs",
                    SourceStartLine = 1,
                    SourceStartColumn = 1,
                    SourceEndLine = 1,
                    SourceEndColumn = 5
                }
            ]);
        }

        using var server = await StartServerAsync();
        var capsule = await CallCapsuleAsync(server, "Fixture.ReflectionHost.All", 8000, maxHops: 1);
        Assert.NotEmpty(capsule.GetProperty("suggested_verification").EnumerateArray());
        Assert.Contains(capsule.GetProperty("uncertainties").EnumerateArray(),
            static group => group.GetProperty("items").GetArrayLength() > 0);
        Assert.Contains(capsule.GetProperty("uncertainties").EnumerateArray(),
            static group => group.GetProperty("items").GetArrayLength() < group.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task AllItemsShownWhenTheyFit()
    {
        CreateProject("Fixture", new Dictionary<string, string>
        {
            ["Fixture.cs"] = """
                using System;
                namespace Fixture;
                public static class FixtureHost
                {
                    public static void Literal() => Type.GetType("Fixture.NamedTarget");
                    public static void Variable(string name) => Type.GetType(name);
                    public static void Run(string name)
                    {
                        Literal();
                        Variable(name);
                    }
                }
                public class NamedTarget { }
                """
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        ExecuteSql("DELETE FROM binding_incompleteness WHERE snapshot_id = @snapshot;", snapshotId);
        Assert.Equal(1, CountSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = @snapshot AND kind = 'ReflectionNameCandidate';", snapshotId));
        Assert.Equal(2, CountSql("SELECT COUNT(*) FROM edges WHERE snapshot_id = @snapshot AND kind = 'ReflectionTargetUnknown';", snapshotId));

        using var server = await StartServerAsync();
        var capsule = await CallCapsuleAsync(server, "Fixture.FixtureHost.Run", 200_000, maxHops: 1);
        var expected = new (string Kind, int Count)[]
        {
            ("ReflectionNameCandidate", 1),
            ("ReflectionTargetUnknown", 2)
        };
        var groups = capsule.GetProperty("uncertainties").EnumerateArray().ToList();
        Assert.Equal(expected.Select(static item => item.Kind), groups.Select(static group => group.GetProperty("kind").GetString()));
        Assert.Equal(expected.Select(static item => item.Count), groups.Select(static group => group.GetProperty("count").GetInt32()));
        Assert.All(groups, group => Assert.Equal(group.GetProperty("count").GetInt32(), group.GetProperty("items").GetArrayLength()));
        var items = groups.SelectMany(static group => group.GetProperty("items").EnumerateArray()).ToList();
        Assert.Equal(3, items.Count);
        Assert.Single(items, static item => item.GetProperty("relationship_kind").GetString() == "ReflectionNameCandidate"
                                           && item.GetProperty("description").GetString()!.Contains("NamedTarget", StringComparison.Ordinal));
        Assert.Equal(2, items.Count(static item => item.GetProperty("relationship_kind").GetString() == "ReflectionTargetUnknown"));
    }

    [Fact]
    public async Task SummaryCountsAllUncertainties()
    {
        CreateProject("Fixture", new Dictionary<string, string>
        {
            ["Reflection.cs"] = ManyReflectionSource(15)
        });
        var snapshotId = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshotId, "global::Fixture.ReflectionHost.All");
        var sink = new CapturingOutputSink();
        Lurp.Handlers.ContextHandler.Run(
        [
            "--mode=context",
            $"--db={DbPath}",
            $"--snapshot={snapshotId}",
            $"--symbol={anchor}",
            "--content-budget=6000",
            "--max-hops=2",
            "--output=summary",
            $"--output-dir={TestDir}"
        ], sink);
        var lines = sink.Stdout.Split('\n', StringSplitOptions.TrimEntries);
        var writtenLine = Assert.Single(lines, l => l.StartsWith("written:", StringComparison.Ordinal));
        var capsulePath = writtenLine["written:".Length..].Trim();
        using var document = JsonDocument.Parse(File.ReadAllText(capsulePath));
        var groups = document.RootElement.GetProperty("uncertainties").EnumerateArray().ToList();
        var total = groups.Sum(static g => g.GetProperty("count").GetInt32());
        var shown = groups.Sum(static g => g.GetProperty("items").GetArrayLength());
        Assert.True(shown < total, $"Expected trimmed uncertainties, got {shown}/{total}");
        var line = Assert.Single(lines, l => l.Contains("uncertainties:", StringComparison.Ordinal));
        Assert.Contains($"uncertainties: {shown}/{total}", line, StringComparison.Ordinal);
    }

}
