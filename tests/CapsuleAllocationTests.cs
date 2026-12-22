using System.Globalization;
using System.Text;
using System.Text.Json;
using Lurp.Shared;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class CapsuleAllocationTests : IntegrationTestBase
{
    private const string Marker = "\n// … source truncated by byte budget …";

    private static string Lines(int count, Func<int, string> line) =>
        string.Join('\n', Enumerable.Range(0, count).Select(line));

    private static int EscapedBytes(string text) =>
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(text)) - 2;

    private async Task<string> IndexAsync(string source)
    {
        CreateProject("Core", new Dictionary<string, string> { ["Core.cs"] = source });
        return await RunFullIndexAsync(DbPath);
    }

    private ContextCapsule Assemble(string snapshot, string anchor, int? budget = null,
        ContextIntent intent = ContextIntent.Inspect)
    {
        using var store = OpenStore(DbPath);
        var capsule = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(intent, budget, 3), store, store);
        var size = ContextCapsuleJson.Measure(capsule);
        Assert.True(size <= capsule.Budget, $"capsule is {size} bytes, budget {capsule.Budget}");
        return capsule;
    }

    private void SeedEdges(string snapshot, string kind, string provenance, IEnumerable<(string Source, string Target)> edges)
    {
        using var store = OpenStore(DbPath);
        store.SaveEdges(snapshot, edges.Select(edge => new EdgeRecord
        {
            SourceSymbolId = edge.Source,
            TargetSymbolId = edge.Target,
            Kind = kind,
            Provenance = provenance,
            ExtractorVersion = "1.0.0",
            SourceDocumentPath = "src/Core/Core.cs",
            SourceStartLine = 1,
            SourceStartColumn = 1,
            SourceEndLine = 1,
            SourceEndColumn = 5
        }).ToList());
    }

    [Fact]
    public async Task LargeTypeAnchor_KeepsAnchorAndSections()
    {
        var interfaces = Lines(5, i => $"public interface IContract{i} {{ }}");
        var callers = Lines(5, i => $"    public static void C{i}(Big big) => big.Hit();");
        var filler = Lines(600, i => $"    // {i:D4} {new string('x', 90)}");
        var snapshot = await IndexAsync($$"""
            namespace Core;
            {{interfaces}}
            public partial class Big : IContract0, IContract1, IContract2, IContract3, IContract4
            {
            {{filler}}
                public void Hit() { }
            }
            public static class Callers
            {
            {{callers}}
            }
            """);

        var capsule = Assemble(snapshot, ResolveSymbolId(snapshot, "global::Core.Big"));

        Assert.Equal(40_000, capsule.Budget);
        Assert.StartsWith("T:Core.Big|", capsule.Anchor.SymbolId, StringComparison.Ordinal);
        Assert.Equal("global::Core.Big", capsule.Anchor.FullyQualifiedName);
        Assert.NotEmpty(capsule.Anchor.Kind);
        Assert.NotEmpty(capsule.Anchor.Locations);
        Assert.EndsWith(Marker, capsule.Anchor.Source, StringComparison.Ordinal);
        Assert.InRange(EscapedBytes(capsule.Anchor.Source), 19_000, 20_000);
        Assert.NotNull(capsule.Completeness);
        Assert.NotNull(capsule.Topology);
        Assert.NotEmpty(capsule.Contracts.Rows);
        Assert.NotEmpty(capsule.DirectCallers.Rows);
        Assert.Equal("summarized", Assert.Single(capsule.OmittedTiers, static entry => entry.Category == "anchor").Reason);
    }

    [Theory]
    [InlineData(true, 25_000, null)]
    [InlineData(false, 20_000, 25_000)]
    public async Task AnchorThatFitsIsNotCut(bool typeAnchor, int textLength, int? budget)
    {
        var text = new string('x', textLength);
        var declaration = typeAnchor
            ? $"public class Target\n{{\n    // {text}\n}}"
            : $"public void Hit()\n    {{\n        var text = \"{text}\";\n    }}";
        var snapshot = await IndexAsync(typeAnchor
            ? $"namespace Core;\n{declaration}\n"
            : $"namespace Core;\npublic class Target\n{{\n    {declaration}\n}}\n");

        var capsule = Assemble(snapshot,
            ResolveSymbolId(snapshot, typeAnchor ? "global::Core.Target" : "global::Core.Target.Hit"), budget);

        Assert.Equal(declaration, capsule.Anchor.Source.Trim());
        Assert.DoesNotContain(capsule.OmittedTiers, static entry => entry.Category == "anchor");
    }

    [Fact]
    public async Task RoundRobin_NoSectionStarves()
    {
        var pad = new string('p', 65);
        var callees = Lines(60, i => $"    public static void Callee{i:D2}{pad}() {{ }}");
        var calls = Lines(60, i => $"        Callees.Callee{i:D2}{pad}();");
        var callers = Lines(40, i => $"    public static void Caller{i:D2}() => Target.Hit();");
        var snapshot = await IndexAsync($$"""
            namespace Core;
            public static class Target
            {
                public static void Hit()
                {
            {{calls}}
                }
            }
            public static class Callees
            {
            {{callees}}
            }
            internal static class Callers
            {
            {{callers}}
            }
            """);

        var capsule = Assemble(snapshot, ResolveSymbolId(snapshot, "global::Core.Target.Hit"));

        Assert.Equal(40, capsule.DirectCallers.Total);
        Assert.Equal(60, capsule.DirectCallees.Total);
        Assert.InRange(capsule.DirectCallers.Returned, 1, 39);
        Assert.InRange(capsule.DirectCallees.Returned - capsule.DirectCallers.Returned, -1, 1);
        Assert.NotEmpty(capsule.DirectCallers.ContinueWith);
        Assert.NotEmpty(capsule.DirectCallees.ContinueWith);
    }

    [Fact]
    public async Task DirectCallersUseSiteLineEvidence()
    {
        var callers = Lines(10, i => $$"""
                public static void C{{i}}(Target target)
                {
                    var text = "{{new string('x', 2_500)}}";
                    target.Hit({{i}});
                }
            """);
        var snapshot = await IndexAsync($$"""
            namespace Core;
            public class Target { public void Hit(int value) { } }
            internal static class Callers
            {
            {{callers}}
            }
            """);

        var capsule = Assemble(snapshot, ResolveSymbolId(snapshot, "global::Core.Target.Hit"), 24_000);

        Assert.Equal(10, capsule.DirectCallers.Total);
        Assert.InRange(capsule.DirectCallers.Returned, 8, 10);
        var sources = capsule.DirectCallers.Sources.ToDictionary(static source => source.id, static source => source.text);
        Assert.All(capsule.DirectCallers.Rows, row =>
        {
            var entry = Assert.Single(row.evidence!);
            Assert.Equal("site_line", entry.view);
            var name = row.symbol.fqn!.Split('.')[^1];
            Assert.Equal($"target.Hit({name[1..]});", sources[Assert.Single(entry.source_ids!)].Trim());
        });
    }

    [Fact]
    public async Task RoundOneDoesNotSkipLaterSections()
    {
        var siblings = Lines(5, i => $"    public void S{i}() {{ }}");
        var snapshot = await IndexAsync($$"""
            namespace Core;
            public class Target
            {
                public void Hit() { }
            {{siblings}}
            }
            public static class BigCaller
            {
                public static void Run(Target target)
                {
                    var text = "{{new string('x', 11_000)}}"; target.Hit();
                }
            }
            public class Contract
            {
                public void Hit(string text = "{{new string('y', 9_000)}}") { }
            }
            """);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Target.Hit");
        var contract = ResolveSymbolId(snapshot, "global::Core.Contract.Hit");
        SeedEdges(snapshot, nameof(EdgeKind.Overrides), Provenance.CompilerProved, [(anchor, contract)]);

        var capsule = Assemble(snapshot, anchor, 24_000, ContextIntent.Diagnose);

        Assert.Equal(1, capsule.DirectCallers.Returned);
        Assert.Equal(1, capsule.Contracts.Total);
        Assert.Equal(0, capsule.Contracts.Returned);
        Assert.NotEmpty(capsule.SurroundingSource.Rows);
    }

    [Fact]
    public async Task RelevantTestsShareTheBudget()
    {
        var pad = new string('p', 150);
        var callees = Lines(30, i => $"    public static void Callee{i:D2}{pad}() {{ }}");
        var calls = Lines(30, i => $"        Callees.Callee{i:D2}{pad}();");
        var tests = Lines(7, i => $"    public void T{i}() {{ var text = \"{new string('t', 900)}\"; }}");
        var snapshot = await IndexAsync($$"""
            namespace Core;
            public static class Target
            {
                public static void Hit()
                {
            {{calls}}
                }
            }
            public static class Callees
            {
            {{callees}}
            }
            public class Tests
            {
            {{tests}}
            }
            """);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Target.Hit");
        SeedEdges(snapshot, nameof(EdgeKind.TestedBy), Provenance.FrameworkDerived,
            Enumerable.Range(0, 7).Select(i => (anchor, ResolveSymbolId(snapshot, $"global::Core.Tests.T{i}"))));

        var capsule = Assemble(snapshot, anchor);

        Assert.InRange(capsule.RelevantTests.Count, 1, 6);
        Assert.Equal("budget_exhausted",
            Assert.Single(capsule.OmittedTiers, static entry => entry.Category == "relevant_tests").Reason);
        Assert.Contains("relevant_tests", capsule.TruncatedCategories);
        foreach (var name in ContextAssembler.MappedSectionNames)
        {
            var shown = ContextAssembler.GetSectionRowCount(capsule, name);
            Assert.True(shown <= capsule.RelevantTests.Count + 1,
                string.Create(CultureInfo.InvariantCulture, $"{name} shows {shown}, relevant_tests {capsule.RelevantTests.Count}"));
        }
    }

    [Fact]
    public async Task ContractsStepsThroughItsRequests()
    {
        var pad = new string('p', 200);
        var interfaces = Lines(3, i => $"public interface IContract{i}{pad} {{ void M{i}(); }}");
        var bases = string.Join(", ", Enumerable.Range(0, 3).Select(i => $"IContract{i}{pad}"));
        var members = Lines(3, i => $"    public void M{i}() {{ }}");
        var snapshot = await IndexAsync($$"""
            namespace Core;
            {{interfaces}}
            public class Target : {{bases}}
            {
            {{members}}
            }
            """);
        var anchor = ResolveSymbolId(snapshot, "global::Core.Target");
        Assert.Equal(6, Assemble(snapshot, anchor, 100_000).Contracts.Returned);

        var capsule = Enumerable.Range(0, 60).Select(step => Assemble(snapshot, anchor, 5_000 + step * 250))
            .First(static candidate => candidate.Contracts.Returned == 4);

        Assert.Equal(["outgoing", "outgoing", "outgoing", "incoming"],
            capsule.Contracts.Rows.Select(static row => row.direction));
        var continuation = Assert.Single(capsule.Contracts.ContinueWith);
        Assert.Equal("incoming", continuation.Arguments["direction"]);
        Assert.True(continuation.Arguments.ContainsKey("cursor"));
    }

    [Fact]
    public async Task LastResortCutKeepsTheFirstLineOrRecordsExhausted()
    {
        var name = "Hit" + new string('h', 300);
        var body = Lines(400, i => $"        // {i:D4} {new string('x', 60)}");
        var snapshot = await IndexAsync($$"""
            namespace Core;
            public class Target
            {

                public void {{name}}()
                {
            {{body}}
                }
            }
            """);
        var anchor = ResolveSymbolId(snapshot, $"global::Core.Target.{name}");
        using var store = OpenStore(DbPath);
        var kept = 0;
        var lost = 0;
        for (var budget = 2_000; budget <= 8_000; budget += 100)
        {
            var capsule = ContextAssembler.ResolveAndAssemble(store, store, new ContextLookup(snapshot, anchor, null, null),
                new ContextAssemblyOptions(ContextIntent.Inspect, budget, 3), store, store);
            if (ContextCapsuleJson.Measure(capsule) > budget)
                continue;
            var hasFirstLine = capsule.Anchor.Source.Contains($"public void {name}()", StringComparison.Ordinal);
            var reason = Assert.Single(capsule.OmittedTiers, static entry => entry.Category == "anchor").Reason;
            Assert.Equal(hasFirstLine ? "summarized" : "budget_exhausted", reason);
            kept += hasFirstLine ? 1 : 0;
            lost += hasFirstLine ? 0 : 1;
        }
        Assert.True(kept > 0 && lost > 0, $"kept {kept}, lost {lost}");
    }

    [Theory]
    [InlineData("abc", 2, "ab")]
    [InlineData("a\nb", 2, "a")]
    [InlineData("a\nb", 3, "a\n")]
    [InlineData("é!", 5, "")]
    [InlineData("é!", 6, "é")]
    [InlineData("😀!", 11, "")]
    [InlineData("😀!", 12, "😀")]
    [InlineData("abc", 9, "abc")]
    [InlineData("abc", -1, "")]
    public void JsonStringPrefix_CountsEscapedBytesAndKeepsPairs(string text, int maxBytes, string expected) =>
        Assert.Equal(expected, PageByteCap.JsonStringPrefix(text, maxBytes));
}
