using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lurp.Tests;

/// <summary>
///     The audit §9 invariant T1 closes: every read mode signals freshness, and
///     <c>--require-fresh</c> refuses a stale read. The raw-source modes
///     (<c>get-source</c>, the five source views of <c>get-symbol</c>) have no JSON
///     envelope, so their freshness travels on stderr plus the exit code only; the
///     JSON-envelope modes (<c>navigate</c>, <c>get-symbol --view=metadata</c>)
///     additionally embed the block in the payload.
/// </summary>
public sealed class ReadModeFreshnessTests : IntegrationTestBase
{
    private const string Project = "Core";
    private const string Document = "src/Core/Widget.cs";
    private const string SymbolFqn = "global::Core.Widget";

    private const string OriginalSource = """
                                                    namespace Core;

                                                    public class Widget
                                                    {
                                                        public int Value { get; set; }

                                                        public void DoWork()
                                                        {
                                                        }
                                                    }
                                                    """;

    private const string MutatedSource = """
                                                   namespace Core;

                                                   public class Widget
                                                   {
                                                       public int Value { get; set; }

                                                       public void DoWork()
                                                       {
                                                           System.Console.WriteLine("mutated");
                                                       }
                                                   }
                                                   """;

    private void Seed()
    {
        CreateProject(Project, new Dictionary<string, string> { ["Widget.cs"] = OriginalSource });
    }

    /// <summary>
    ///     Mutates the fixture file on disk without re-indexing, then pins its
    ///     mtime strictly after the snapshot's build time so the stat-only freshness
    ///     check deterministically reports it as changed regardless of filesystem
    ///     timestamp granularity.
    /// </summary>
    private void MutateWidget()
    {
        WriteFile(Project, "Widget.cs", MutatedSource);
        File.SetLastWriteTimeUtc(Path.Combine(TestDir, "src", Project, "Widget.cs"), DateTime.UtcNow.AddSeconds(10));
    }

    private string[] HandlerArgs(string mode, string[] modeArgs, bool quiet, bool requireFresh)
    {
        var list = new List<string> { "--mode=" + mode, "--output-dir=" + TestDir };
        list.AddRange(modeArgs);
        if (quiet)
            list.Add("--quiet");
        if (requireFresh)
            list.Add("--require-fresh");
        return [.. list];
    }

    /// <summary>
    ///     Runs a handler in-process with stdout/stderr captured. A
    ///     <see cref="CliExitException" /> (the only exit mechanism a handler uses) is
    ///     returned in the result rather than thrown, so tests can assert exit code 2.
    /// </summary>
    private static string FreshnessState(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("freshness").GetProperty("state").GetString()!;
    }

    /// <summary>
    ///     The payload minus the <c>freshness</c> block. <c>checked_at_utc</c>
    ///     changes on every call by design, so byte comparison only makes sense for the
    ///     non-freshness fields.
    /// </summary>
    private static string PayloadWithoutFreshness(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var node = JsonNode.Parse(doc.RootElement.GetRawText())!;
        node.AsObject().Remove("freshness");
        return node.ToJsonString();
    }

    private string ReadIndexedDocument(string snapshotId)
    {
        using var store = OpenStore(DbPath);
        return store.GetSource(Document, snapshotId)!;
    }

    private string ReadIndexedDeclarationSource(string symbolId, string snapshotId)
    {
        using var store = OpenStore(DbPath);
        return store.GetSymbolSource(symbolId, snapshotId, ViewKind.Declaration)!;
    }

    // ---- Registry invariant (the durable one) ----

    [Fact]
    public void EveryReadMode_Registry_DeclaresFreshnessFlags()
    {
        var required = new[] { "search", "grep", "find-symbol", "impact", "query", "context", "get-source", "get-symbol", "navigate", "outline", "diagnostics", "get-annotations", "dead-candidates" };
        // index/annotate/retract-annotation/pin-snapshot/timings/diff/status/serve are not
        // snapshot-read freshness modes. The partition assertion below forces any brand-new
        // mode to be classified one way or the other, so a new read mode added without
        // freshness fails the build.
        var exempt = new[] { "index", "annotate", "retract-annotation", "pin-snapshot", "timings", "diff", "status", "serve" };

        var registryNames = Program.ModeRegistry.Select(e => e.Name).ToArray();
        var classified = required.Concat(exempt).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(registryNames.OrderBy(n => n, StringComparer.Ordinal), classified);

        foreach (var mode in required)
        {
            var entry = Program.FindMode(mode)!;
            Assert.Contains("--freshness=", entry.Flags);
            Assert.Contains("--require-fresh", entry.Flags);
            Assert.Contains("--quiet", entry.Flags);
        }
    }

    // ---- Behavioral, per mode ----

    [Fact]
    public async Task GetSource_StaleSource_ReportsStaleAndHonorsRequireFresh()
    {
        Seed();
        var snapshotId = await RunFullIndexAsync(DbPath);
        var baseline = ReadIndexedDocument(snapshotId);

        var fresh = CapturingOutputSink.Capture(sink => GetSourceHandler.Run(Args(false, false), sink));
        Assert.Contains("freshness: state=fresh", fresh.Stderr);
        Assert.Equal(baseline, fresh.Stdout);

        MutateWidget();

        var stale = CapturingOutputSink.Capture(sink => GetSourceHandler.Run(Args(false, false), sink));
        Assert.Contains("freshness: state=stale", stale.Stderr);
        Assert.Equal(baseline, stale.Stdout); // the fix labels staleness; it does not re-serve

        var quietStale = CapturingOutputSink.Capture(sink => GetSourceHandler.Run(Args(true, false), sink));
        Assert.DoesNotContain("freshness:", quietStale.Stderr);
        Assert.Equal(baseline, quietStale.Stdout);

        var rejected = CapturingOutputSink.Capture(sink => GetSourceHandler.Run(Args(false, true), sink));
        Assert.NotNull(rejected.Failure);
        Assert.Equal(2, rejected.Failure!.ExitCode);
        Assert.Equal(string.Empty, rejected.Stdout); // no stale bytes emitted

        var quietRejected = CapturingOutputSink.Capture(sink => GetSourceHandler.Run(Args(true, true), sink));
        Assert.NotNull(quietRejected.Failure);
        Assert.Equal(2, quietRejected.Failure!.ExitCode);
        Assert.DoesNotContain("freshness:", quietRejected.Stderr);
        Assert.Equal(string.Empty, quietRejected.Stdout);

        string[] Args(bool quiet, bool requireFresh)
        {
            return HandlerArgs("get-source", [$"--document={Document}"], quiet, requireFresh);
        }
    }

    [Fact]
    public async Task GetSymbol_MetadataAndSourceViews_ReportStaleAndHonorRequireFresh()
    {
        Seed();
        var snapshotId = await RunFullIndexAsync(DbPath);
        var symbolId = ResolveSymbolId(snapshotId, SymbolFqn);

        var freshMeta = CapturingOutputSink.Capture(sink => GetSymbolHandler.Run(Args(false, false, "metadata"), sink));
        Assert.Contains("freshness: state=fresh", freshMeta.Stderr);
        Assert.Equal("fresh", FreshnessState(freshMeta.Stdout));

        MutateWidget();

        var staleMeta = CapturingOutputSink.Capture(sink => GetSymbolHandler.Run(Args(false, false, "metadata"), sink));
        Assert.Contains("freshness: state=stale", staleMeta.Stderr);
        Assert.Equal("stale", FreshnessState(staleMeta.Stdout));
        Assert.Equal(PayloadWithoutFreshness(freshMeta.Stdout), PayloadWithoutFreshness(staleMeta.Stdout));

        // The five raw-source views are byte-exact by contract: same indexed bytes,
        // staleness travels on stderr plus the exit code only.
        var baselineDeclaration = ReadIndexedDeclarationSource(symbolId, snapshotId);
        var staleSource = CapturingOutputSink.Capture(sink => GetSymbolHandler.Run(Args(false, false, "declaration"), sink));
        Assert.Contains("freshness: state=stale", staleSource.Stderr);
        Assert.Equal(baselineDeclaration, staleSource.Stdout);

        var rejected = CapturingOutputSink.Capture(sink => GetSymbolHandler.Run(Args(false, true, "metadata"), sink));
        Assert.NotNull(rejected.Failure);
        Assert.Equal(2, rejected.Failure!.ExitCode);
        Assert.Equal(string.Empty, rejected.Stdout);

        var quietRejected = CapturingOutputSink.Capture(sink => GetSymbolHandler.Run(Args(true, true, "metadata"), sink));
        Assert.NotNull(quietRejected.Failure);
        Assert.Equal(2, quietRejected.Failure!.ExitCode);
        Assert.DoesNotContain("freshness:", quietRejected.Stderr);
        Assert.Equal(string.Empty, quietRejected.Stdout);

        string[] Args(bool quiet, bool requireFresh, string view)
        {
            return HandlerArgs("get-symbol", [$"--symbol={symbolId}", $"--view={view}"], quiet, requireFresh);
        }
    }

    [Fact]
    public async Task Navigate_StaleSource_ReportsStaleAndHonorsRequireFresh()
    {
        Seed();
        await RunFullIndexAsync(DbPath); // freshness is checked against the latest snapshot the handler resolves

        var fresh = CapturingOutputSink.Capture(sink => NavigateHandler.Run(Args(false, false), sink));
        Assert.Contains("freshness: state=fresh", fresh.Stderr);
        Assert.Equal("fresh", FreshnessState(fresh.Stdout));

        MutateWidget();

        var stale = CapturingOutputSink.Capture(sink => NavigateHandler.Run(Args(false, false), sink));
        Assert.Contains("freshness: state=stale", stale.Stderr);
        Assert.Equal("stale", FreshnessState(stale.Stdout));
        Assert.Equal(PayloadWithoutFreshness(fresh.Stdout), PayloadWithoutFreshness(stale.Stdout));

        var rejected = CapturingOutputSink.Capture(sink => NavigateHandler.Run(Args(false, true), sink));
        Assert.NotNull(rejected.Failure);
        Assert.Equal(2, rejected.Failure!.ExitCode);
        Assert.Equal(string.Empty, rejected.Stdout);

        var quietRejected = CapturingOutputSink.Capture(sink => NavigateHandler.Run(Args(true, true), sink));
        Assert.NotNull(quietRejected.Failure);
        Assert.Equal(2, quietRejected.Failure!.ExitCode);
        Assert.DoesNotContain("freshness:", quietRejected.Stderr);
        Assert.Equal(string.Empty, quietRejected.Stdout);

        string[] Args(bool quiet, bool requireFresh)
        {
            return HandlerArgs("navigate", [$"--file={Document}", "--line=3"], quiet, requireFresh);
        }
    }

    [Fact]
    public async Task HashFreshness_DetectsChangedContentWithPreservedMtime()
    {
        Seed();
        await RunFullIndexAsync(DbPath);

        // Replace the content but date the file before the snapshot, so the stat-only
        // shortcut sees no change while the hash still differs.
        WriteFile(Project, "Widget.cs", MutatedSource);
        File.SetLastWriteTimeUtc(Path.Combine(TestDir, "src", Project, "Widget.cs"), DateTime.UtcNow.AddYears(-1));

        var auto = CapturingOutputSink.Capture(sink => NavigateHandler.Run(HandlerArgs("navigate", [$"--file={Document}", "--line=3", "--freshness=auto"], false, false), sink));
        Assert.Contains("freshness: state=fresh", auto.Stderr);
        Assert.Equal("fresh", FreshnessState(auto.Stdout));

        var hash = CapturingOutputSink.Capture(sink => NavigateHandler.Run(HandlerArgs("navigate", [$"--file={Document}", "--line=3", "--freshness=hash"], false, false), sink));
        Assert.Contains("freshness: state=stale", hash.Stderr);
        Assert.Equal("stale", FreshnessState(hash.Stdout));
        using var doc = JsonDocument.Parse(hash.Stdout);
        var sample = doc.RootElement.GetProperty("freshness").GetProperty("changed_documents_sample");
        Assert.Contains(Document, sample.EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Cheap_AfterAnIndexRunReusesTheSnapshot_IsFresh()
    {
        Seed();
        var snapshot1 = await RunFullIndexAsync(DbPath);
        DateTime selected1;
        using (var store = OpenStore(DbPath))
            selected1 = store.LoadSnapshotMetadata(snapshot1)!.SelectedAtUtc;

        var widgetPath = Path.Combine(TestDir, "src", Project, "Widget.cs");
        var touchTime = DateTime.UtcNow;
        if (touchTime <= selected1)
            touchTime = selected1.AddMilliseconds(50);
        File.SetLastWriteTimeUtc(widgetPath, touchTime);
        while (DateTime.UtcNow <= touchTime)
            await Task.Delay(10);

        using (var store = OpenStore(DbPath))
        {
            var sink = new CapturingOutputSink();
            await IndexRunner.RunAsync(store, SolutionPath, [], "incremental", false, sink, false, false, CancellationToken.None);
            var snapshot2 = store.GetLatestSnapshotId()!;
            Assert.Equal(snapshot1, snapshot2);

            var selected2 = store.LoadSnapshotMetadata(snapshot2)!.SelectedAtUtc;
            Assert.True(selected2 > selected1);

            var stamp = WorkspaceFreshness.CheckFreshnessCheap(store, snapshot2, FreshnessMode.Auto);
            Assert.Equal("fresh", stamp.State);
            Assert.Equal(0, stamp.ChangedDocumentCount);
        }
    }

    [Theory]
    [InlineData(FreshnessMode.Auto)]
    [InlineData(FreshnessMode.Hash)]
    public async Task Cheap_NewSourceFile_IsStale(FreshnessMode mode)
    {
        Seed();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var newFilePath = Path.Combine(TestDir, "src", Project, "NewFile.cs");
        File.WriteAllText(newFilePath, "namespace Core; class NewFile { }\n");
        File.SetLastWriteTimeUtc(newFilePath, DateTime.UtcNow.AddSeconds(5));

        using var store = OpenStore(DbPath);
        var stamp = WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, mode);
        Assert.Equal("stale", stamp.State);
        Assert.Equal(1, stamp.ChangedDocumentCount);
        Assert.Equal(["src/Core/NewFile.cs"], stamp.ChangedDocumentsSample);
    }

    [Fact]
    public async Task Cheap_FileMovedInWithAnOldTime_IsStale()
    {
        Seed();
        var snapshotId = await RunFullIndexAsync(DbPath);

        DateTime selectedAtUtc;
        using (var store = OpenStore(DbPath))
            selectedAtUtc = store.LoadSnapshotMetadata(snapshotId)!.SelectedAtUtc;

        var projectDir = Path.Combine(TestDir, "src", Project);
        var movedPath = Path.Combine(projectDir, "Moved.cs");
        File.WriteAllText(movedPath, "namespace Core; class Moved { }\n");
        File.SetLastWriteTimeUtc(movedPath, selectedAtUtc.AddDays(-1));
        Directory.SetLastWriteTimeUtc(projectDir, DateTime.UtcNow.AddSeconds(5));

        using (var store = OpenStore(DbPath))
        {
            var stamp = WorkspaceFreshness.CheckFreshnessCheap(store, snapshotId, FreshnessMode.Auto);
            Assert.Equal("stale", stamp.State);
            Assert.Equal(1, stamp.ChangedDocumentCount);
            Assert.Equal(["src/Core/Moved.cs"], stamp.ChangedDocumentsSample);
        }
    }

    [Fact]
    public async Task EveryReadMode_NewSourceFile_ReportsStaleAndChecksFreshnessFlags()
    {
        Seed();
        var snapshotId = await RunFullIndexAsync(DbPath);
        var symbolId = ResolveSymbolId(snapshotId, SymbolFqn);

        var newFilePath = Path.Combine(TestDir, "src", Project, "NewFile.cs");
        File.WriteAllText(newFilePath, "namespace Core; class NewFile { }\n");
        File.SetLastWriteTimeUtc(newFilePath, DateTime.UtcNow.AddSeconds(5));

        var modeSpecs = new Dictionary<string, (string[] Args, bool HasJsonFreshnessBlock)>(StringComparer.Ordinal)
        {
            ["search"] = (["--query=Widget"], true),
            ["grep"] = (["--query=Widget"], true),
            ["find-symbol"] = ([$"--symbol={symbolId}"], true),
            ["impact"] = ([$"--symbol={symbolId}"], true),
            ["query"] = ([$"--symbol={symbolId}"], true),
            ["context"] = ([$"--symbol={symbolId}", "--tier=direct_callees"], true),
            ["get-source"] = ([$"--document={Document}"], false),
            ["get-symbol"] = ([$"--symbol={symbolId}", "--view=metadata"], true),
            ["navigate"] = ([$"--file={Document}", "--line=3"], true),
            ["outline"] = ([$"--document={Document}"], true),
            ["diagnostics"] = ([], true),
            ["get-annotations"] = ([$"--symbol={symbolId}"], true),
            ["dead-candidates"] = ([], true)
        };

        var requireFreshModes = Program.ModeRegistry
            .Where(static e => e.Flags.Contains("--require-fresh"))
            .Select(static e => e.Name)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(requireFreshModes, modeSpecs.Keys.OrderBy(static n => n, StringComparer.Ordinal).ToArray());

        foreach (var (mode, (modeArgs, hasJsonFreshness)) in modeSpecs)
        {
            var entry = Program.FindMode(mode)!;

            var normalSink = new CapturingOutputSink();
            var normalArgs = HandlerArgs(mode, modeArgs, quiet: false, requireFresh: false);
            await entry.Handler(normalArgs, normalSink);

            Assert.Contains("freshness: state=stale", normalSink.Stderr);
            Assert.Contains("changedDocuments=1", normalSink.Stderr);

            if (hasJsonFreshness)
                Assert.Equal("stale", FreshnessState(normalSink.Stdout));

            var requireFreshSink = new CapturingOutputSink();
            var requireFreshArgs = HandlerArgs(mode, modeArgs, quiet: false, requireFresh: true);
            var ex = await Assert.ThrowsAsync<CliExitException>(() => entry.Handler(requireFreshArgs, requireFreshSink));
            Assert.Equal(2, ex.ExitCode);

            var conflictSink = new CapturingOutputSink();
            var conflict = await Assert.ThrowsAsync<CliExitException>(() =>
                entry.Handler([.. requireFreshArgs, "--freshness=off"], conflictSink));
            Assert.Equal(1, conflict.ExitCode);
            Assert.Equal("ERROR: --require-fresh cannot be combined with --freshness=off.", conflict.Message);
            Assert.Empty(conflictSink.Stdout);
        }
    }
}