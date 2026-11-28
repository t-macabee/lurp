using Lurp.Handlers;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class AnnotationLifecycleTests : IntegrationTestBase
{
    private const string OriginalSource = "namespace P; public class Retained { } public class Removed { }";
    private const string EditedSource = "namespace P; public class Retained { } public class Added { }";

    [Fact]
    public async Task ReusedSnapshot_ShowsCurrentWorkspaceNotes()
    {
        var (original, retainedId, _) = await SeedAnnotationsAsync();
        WriteFile("P", "Types.cs", EditedSource);
        var (newer, _) = await RunIndexAsync(strategy: "incremental");
        using (var store = OpenStore(DbPath))
            store.SaveUserAnnotation(newer, retainedId, "note", "new note");

        WriteFile("P", "Types.cs", OriginalSource);
        var (reused, _) = await RunIndexAsync(strategy: "incremental");

        Assert.Equal(original, reused);
        using var result = OpenStore(DbPath);
        Assert.Contains(result.GetAnnotations(reused, retainedId), a => a.Value == "new note");
    }

    [Fact]
    public async Task RestoredSymbol_RecoversWorkspaceNote()
    {
        var (original, _, removedId) = await SeedAnnotationsAsync();
        WriteFile("P", "Types.cs", EditedSource);
        var (withoutSymbol, _) = await RunIndexAsync(strategy: "incremental");
        using (var store = OpenStore(DbPath))
            Assert.Empty(store.GetAnnotations(withoutSymbol, removedId));

        WriteFile("P", "Types.cs", "namespace P; public class Retained { } public class Added { } public class Removed { }");
        var (restored, _) = await RunIndexAsync(strategy: "incremental");

        Assert.NotEqual(original, restored);
        Assert.NotEqual(withoutSymbol, restored);
        using var result = OpenStore(DbPath);
        Assert.Contains(result.GetAnnotations(restored, removedId), a => a.Value == "remove");
    }

    [Fact]
    public async Task DuplicateUserNote_ReturnsSameId()
    {
        var (snapshot, retainedId, _) = await SeedAnnotationsAsync();
        using var store = OpenStore(DbPath);
        var first = store.SaveUserAnnotation(snapshot, retainedId, "note", "unique");
        var second = store.SaveUserAnnotation(snapshot, retainedId, "note", "unique");
        Assert.Equal(first, second);
        Assert.Single(store.GetAnnotations(snapshot, retainedId), a => a.Value == "unique");
    }

    [Fact]
    public async Task MixedAnnotations_PageAndRetractAcrossSnapshots()
    {
        var (original, retainedId, _) = await SeedAnnotationsAsync();
        WriteFile("P", "Types.cs", EditedSource);
        var (newer, _) = await RunIndexAsync(strategy: "incremental");
        using var store = OpenStore(DbPath);
        var userId = store.SaveUserAnnotation(newer, retainedId, "note", "new workspace note");
        var all = new List<AnnotationRecord>();
        AnnotationCursor? cursor = null;
        do
        {
            var page = store.GetAnnotationsPage(original, retainedId, null, null, 1, cursor);
            all.AddRange(page.Items);
            cursor = page.NextCursor is null ? null : AnnotationCursor.TryDecode(page.NextCursor);
        } while (cursor is not null);
        Assert.Equal(new[] { "document annotation", "keep", "new workspace note" }, all.Select(a => a.Value).Order().ToArray());
        Assert.Equal(all.Count, all.Select(a => a.AnnotationId).Distinct().Count());
        Assert.True(store.TryRetractAnnotation(original, userId));
        Assert.DoesNotContain(store.GetAnnotations(newer, retainedId), a => a.AnnotationId == userId);
        Assert.Contains(store.GetAnnotations(original, retainedId), a => a.Value == "document annotation");
    }

    [Fact]
    public async Task WorkspaceNotes_SurviveReuseRebuildAndPrune_AndRetraction()
    {
        var (original, retainedId, _) = await SeedAnnotationsAsync();
        long firstId, secondId;
        using (var store = OpenStore(DbPath))
            firstId = store.GetAnnotations(original, retainedId).First(a => a.Value == "keep").AnnotationId;
        WriteFile("P", "Types.cs", EditedSource);
        var (newer, _) = await RunIndexAsync(strategy: "incremental");
        using (var store = OpenStore(DbPath))
            secondId = store.SaveUserAnnotation(newer, retainedId, "note", "N2");
        WriteFile("P", "Types.cs", OriginalSource);
        var (reused, _) = await RunIndexAsync(strategy: "incremental");
        Assert.Equal(original, reused);
        using (var store = OpenStore(DbPath))
        {
            Assert.Contains(store.GetAnnotations(reused, retainedId), a => a.AnnotationId == firstId);
            Assert.Contains(store.GetAnnotations(reused, retainedId), a => a.AnnotationId == secondId);
            Assert.True(store.TryRetractAnnotation(reused, firstId));
        }
        WriteFile("P", "Types.cs", EditedSource);
        var (reusedNewer, _) = await RunIndexAsync(strategy: "incremental");
        Assert.Equal(newer, reusedNewer);
        using (var store = OpenStore(DbPath))
        {
            Assert.DoesNotContain(store.GetAnnotations(reusedNewer, retainedId), a => a.Value == "keep");
            Assert.Contains(store.GetAnnotations(reusedNewer, retainedId), a => a.AnnotationId == secondId);
        }
        WriteFile("P", "Types.cs", OriginalSource);
        await RunIndexAsync(strategy: "full", force: true);
        for (var i = 0; i < 3; i++)
        {
            WriteFile("P", "Types.cs", OriginalSource + $" public class Extra{i} {{ }}");
            await RunIndexAsync(strategy: "incremental");
        }
        using (var store = OpenStore(DbPath))
            Assert.Null(store.LoadSnapshot(newer));
        WriteFile("P", "Types.cs", OriginalSource);
        var (latest, _) = await RunIndexAsync(strategy: "incremental");
        using var result = OpenStore(DbPath);
        Assert.Contains(result.GetAnnotations(latest, retainedId), a => a.AnnotationId == secondId);
        Assert.DoesNotContain(result.GetAnnotations(latest, retainedId), a => a.Value == "keep");
    }

    [Fact]
    public async Task IncrementalIndex_HidesAnnotationsForRemovedSymbols()
    {
        var (original, retainedId, removedId) = await SeedAnnotationsAsync();
        WriteFile("P", "Types.cs", EditedSource);

        var incremental = await RunIncrementalIndexWithResultAsync();

        Assert.NotEqual(original, incremental.NewSnapshotId);
        using var store = OpenStore(DbPath);
        Assert.DoesNotContain(removedId, store.GetSymbolIdsInSnapshot(incremental.NewSnapshotId));
        Assert.Equal(["keep"], store.GetAnnotations(incremental.NewSnapshotId)
            .Where(a => a.DocumentPath is null).Select(a => a.Value));
        Assert.Contains(store.GetAnnotations(original), a => a.SymbolId == removedId && a.Value == "remove");
        Assert.Contains(retainedId, store.GetSymbolIdsInSnapshot(incremental.NewSnapshotId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullIndex_ShowsUserAnnotationsForLiveSymbols(bool force)
    {
        var (original, retainedId, removedId) = await SeedAnnotationsAsync();
        if (!force)
            WriteFile("P", "Types.cs", EditedSource);

        var (rebuilt, output) = await RunIndexAsync(strategy: "full", force: force);

        Assert.Contains("full rebuild", output);
        if (force)
            Assert.Equal(original, rebuilt);
        else
            Assert.NotEqual(original, rebuilt);

        using var store = OpenStore(DbPath);
        var retained = store.GetAnnotations(rebuilt, retainedId);
        Assert.Equal(["keep"], retained.Select(a => a.Value));
        Assert.All(retained, a => Assert.Null(a.DocumentPath));
        if (force)
            Assert.Equal("remove", Assert.Single(store.GetAnnotations(rebuilt, removedId)).Value);
        else
        {
            Assert.Empty(store.GetAnnotations(rebuilt, removedId));
            Assert.Contains(store.GetAnnotations(original), a => a.SymbolId == removedId);
        }
    }

    [Fact]
    public async Task FullIndex_PreservesAnnotationsWhenReplacingAnIncrementalSnapshot()
    {
        await SeedAnnotationsAsync();
        WriteFile("P", "Types.cs", EditedSource);
        var (incremental, _) = await RunIndexAsync(strategy: "incremental");
        long annotationId;
        using (var store = OpenStore(DbPath))
        {
            var addedId = HandlerBootstrap.ResolveSymbolArg(store, "P.Added", incremental);
            annotationId = store.SaveUserAnnotation(incremental, addedId, "note", "added after incremental index");
        }

        var (rebuilt, output) = await RunIndexAsync(strategy: "full");

        Assert.Equal(incremental, rebuilt);
        Assert.Contains("full rebuild", output);
        using var rebuiltStore = OpenStore(DbPath);
        var rebuiltAddedId = HandlerBootstrap.ResolveSymbolArg(rebuiltStore, "P.Added", rebuilt);
        var annotation = Assert.Single(rebuiltStore.GetAnnotations(rebuilt, rebuiltAddedId));
        Assert.Equal("added after incremental index", annotation.Value);
        Assert.Equal(annotationId, annotation.AnnotationId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedFullForceRebuild_PreservesNotesThroughCleanupAndRetry(bool beforeExtraction)
    {
        var (original, retainedId, removedId) = await SeedAnnotationsAsync();
        using (var store = OpenStore(DbPath))
        {
            await Assert.ThrowsAsync<IOException>(() => IndexRunner.RunAsync(
                store, SolutionPath, [], "full", output: new InterruptRebuildSink(beforeExtraction), force: true));
        }

        // A different successful build cleans up incomplete payloads and superseded failures.
        WriteFile("P", "Types.cs", EditedSource);
        var (different, _) = await RunIndexAsync(strategy: "full");
        Assert.NotEqual(original, different);
        using (var store = OpenStore(DbPath))
        {
            Assert.Equal(["keep", "document annotation"],
                store.GetAnnotations(original, retainedId).Select(a => a.Value));
            store.SaveUserAnnotation(different, retainedId, "note", "only on the other snapshot");
        }

        WriteFile("P", "Types.cs", OriginalSource);
        var (retried, _) = await RunIndexAsync(strategy: "full", force: true);

        Assert.Equal(original, retried);
        using var rebuilt = OpenStore(DbPath);
        Assert.Equal(["keep", "only on the other snapshot"], rebuilt.GetAnnotations(retried, retainedId).Select(a => a.Value));
        Assert.Equal("remove", Assert.Single(rebuilt.GetAnnotations(retried, removedId)).Value);
    }

    private sealed class InterruptRebuildSink(bool beforeExtraction) : IOutputSink
    {
        private bool _savingManifest;

        public void Write(string message)
        {
            if (!beforeExtraction && message == "Building search index... ")
                throw new IOException("Interrupted before search index completion.");
            if (message == "Saving snapshot to database... ")
                _savingManifest = true;
        }

        public void WriteLine(string message = "")
        {
            if (beforeExtraction && _savingManifest && message == "done.")
                throw new IOException("Interrupted after manifest commit.");
        }

        public void WriteErrorLine(string message = "") { }
    }

    private async Task<(string SnapshotId, string RetainedId, string RemovedId)> SeedAnnotationsAsync()
    {
        var snapshot = await IndexFullAsync("P", new Dictionary<string, string> { ["Types.cs"] = OriginalSource });
        using var store = OpenStore(DbPath);
        var retainedId = HandlerBootstrap.ResolveSymbolArg(store, "P.Retained", snapshot);
        var removedId = HandlerBootstrap.ResolveSymbolArg(store, "P.Removed", snapshot);
        store.SaveUserAnnotation(snapshot, retainedId, "note", "keep");
        store.SaveUserAnnotation(snapshot, retainedId, "note", "keep");
        store.SaveUserAnnotation(snapshot, removedId, "note", "remove");
        store.SaveAnnotations(snapshot, [new AnnotationRecord(retainedId, "note", "document annotation", "src/P/Types.cs")]);
        return (snapshot, retainedId, removedId);
    }
}
