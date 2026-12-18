using Lurp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.MSBuild;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Lurp.Tests;

/// <summary>
///     The shared analyzer cache must reuse an analyzer assembly while its files and the
///     workspace's dependency bindings are unchanged, replace it when any loaded file
///     changes or becomes unreadable, and let the old collectible load context unload once
///     no workspace loader that used it is still active. Each workspace loader binds only
///     the dependencies that it registered itself; the expected bindings are those of a
///     fresh loader with the same registrations. The fixtures are
///     two small assemblies emitted per test: <c>A.dll</c> (type <c>A.Entry</c>) and its
///     dependency <c>A.Helpers.dll</c>. <c>Entry.Own()</c> returns a tag compiled into
///     <c>A.dll</c>. <c>Entry.Run()</c> calls the helper, so the runtime resolves the
///     helper lazily through the loader when <c>Run</c> first runs.
/// </summary>
public sealed class NonLockingAnalyzerAssemblyLoaderTests : IDisposable
{
    private static readonly DateTime StampBase = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly MetadataReference[] FrameworkReferences =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) is "System.Runtime.dll" or "System.Private.CoreLib.dll")
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
    ];

    private static int s_revision;

    private readonly string _root = Directory.CreateTempSubdirectory("lurp-analyzer-loader-").FullName;
    private readonly AnalyzerLoadContextCache _cache = new();
    private readonly NonLockingAnalyzerAssemblyLoader _loader;

    public NonLockingAnalyzerAssemblyLoaderTests() => _loader = _cache.CreateLoader();

    public void Dispose()
    {
        _cache.Dispose();
        try
        {
            TestFiles.DeleteDirectory(_root);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void TwoWorkspaces_HaveOwnLoadersThatShareTheAssemblies()
    {
        if (MSBuildRegistration.Instance is null)
            MSBuildRegistration.RegisterOrThrow();

        var path = CreateAnalyzer("workspaces", ownTag: "v1", helpersTag: "h1");
        using var first = MSBuildWorkspace.Create(WorkspaceHostServices.Services);
        using var second = MSBuildWorkspace.Create(WorkspaceHostServices.Services);
        using var firstService = Assert.IsType<NonLockingAnalyzerService>(first.Services.GetRequiredService<IAnalyzerService>());
        using var secondService = Assert.IsType<NonLockingAnalyzerService>(second.Services.GetRequiredService<IAnalyzerService>());

        Assert.NotSame(firstService, secondService);
        Assert.NotSame(firstService.GetLoader(), secondService.GetLoader());
        Assert.IsType<NonLockingAnalyzerAssemblyLoader>(firstService.GetLoader());

        // Equal (empty) registrations: the process-wide cache gives both workspaces one assembly.
        Assert.Same(firstService.GetLoader().LoadFromPath(path), secondService.GetLoader().LoadFromPath(path));
    }

    [Fact]
    public void WorkspacesWithEqualRegistrations_ShareTheAssembly()
    {
        var helpersPath = Path.Combine(NewDirectory("shared-dependency"), "A.Helpers.dll");
        var path = Path.Combine(NewDirectory("shared-analyzer"), "A.dll");
        EmitHelpers(helpersPath, "h1");
        EmitEntry(path, "v1", helpersPath);

        _loader.AddDependencyLocation(helpersPath);
        var first = _loader.LoadFromPath(path);
        using var second = _cache.CreateLoader();
        second.AddDependencyLocation(helpersPath);

        Assert.Same(first, second.LoadFromPath(path));
        Assert.Equal("h1", Invoke(first, "Run"));
    }

    [Fact]
    public void UnchangedAnalyzer_ReturnsTheSameAssemblyOnRepeatedLoads()
    {
        var path = CreateAnalyzer("same", ownTag: "v1", helpersTag: "h1");

        var first = _loader.LoadFromPath(path);
        var second = _loader.LoadFromPath(path);

        Assert.Same(first, second);
        Assert.Equal("v1", Invoke(first, "Own"));
    }

    [Fact]
    public void ModifiedAnalyzer_ReturnsTheNewAssemblyAndUnloadsTheOldContext()
    {
        var path = CreateAnalyzer("modified", ownTag: "v1", helpersTag: "h1");
        var (oldContext, oldTag) = LoadInEndedWorkspace(path, "Own");
        Assert.Equal("v1", oldTag);

        Replace(path, p => EmitEntry(p, "v2", Path.Combine(Path.GetDirectoryName(p)!, "A.Helpers.dll")));
        var (newContext, newTag) = LoadAndRun(_loader, path, "Own");

        Assert.Equal("v2", newTag);
        AssertUnloads(oldContext);
        AssertStaysLoaded(newContext);
    }

    [Fact]
    public void ModifiedSiblingDependency_RotatesTheContext()
    {
        var directory = NewDirectory("sibling");
        var helpersPath = Path.Combine(directory, "A.Helpers.dll");
        var path = Path.Combine(directory, "A.dll");
        EmitHelpers(helpersPath, "h1");
        EmitEntry(path, "v1", helpersPath);

        // Run() makes the runtime load the sibling through the loader, so the entry records it.
        var (oldContext, oldTag) = LoadInEndedWorkspace(path, "Run");
        Assert.Equal("h1", oldTag);

        var analyzerBytes = File.ReadAllBytes(path);
        var analyzerStamp = File.GetLastWriteTimeUtc(path);
        Replace(helpersPath, p => EmitHelpers(p, "h2"));
        Assert.Equal(analyzerBytes, File.ReadAllBytes(path));
        Assert.Equal(analyzerStamp, File.GetLastWriteTimeUtc(path));

        var (newContext, newTag) = LoadAndRun(_loader, path, "Run");

        Assert.Equal("h2", newTag);
        AssertUnloads(oldContext);
        AssertStaysLoaded(newContext);
    }

    [Fact]
    public void ModifiedRegisteredDependencyInAnotherDirectory_RotatesTheContext()
    {
        var analyzerDirectory = NewDirectory("registered-analyzer");
        var dependencyDirectory = NewDirectory("registered-dependency");
        var helpersPath = Path.Combine(dependencyDirectory, "A.Helpers.dll");
        var path = Path.Combine(analyzerDirectory, "A.dll");
        EmitHelpers(helpersPath, "h1");
        EmitEntry(path, "v1", helpersPath);
        Assert.False(File.Exists(Path.Combine(analyzerDirectory, "A.Helpers.dll")));

        var (oldContext, oldTag) = LoadInEndedWorkspace(path, "Run", helpersPath);
        Assert.Equal("h1", oldTag);

        Replace(helpersPath, p => EmitHelpers(p, "h2"));
        _loader.AddDependencyLocation(helpersPath);
        var (newContext, newTag) = LoadAndRun(_loader, path, "Run");

        Assert.Equal("h2", newTag);
        AssertUnloads(oldContext);
        AssertStaysLoaded(newContext);
    }

    [Fact]
    public void RetiredContext_UnloadsOnlyAfterItsLastWorkspaceReleasesIt()
    {
        var path = CreateAnalyzer("scopes", ownTag: "v1", helpersTag: "h1");
        var held = new HeldAssembly();

        // Workspace 1 loads v1 and does not run Run(), so the helper is still unresolved.
        var workspace1 = _cache.CreateLoader();
        var context1 = LoadHeld(workspace1, path, held);

        // Workspace 2 loads v2. That retires context 1 while workspace 1 still uses it.
        Replace(path, p => EmitEntry(p, "v2", Path.Combine(Path.GetDirectoryName(p)!, "A.Helpers.dll")));
        var workspace2 = _cache.CreateLoader();
        var (context2, tag2) = LoadAndRun(workspace2, path, "Own");
        Assert.Equal("v2", tag2);

        // The retired v1 still resolves its lazy dependency, with no InvalidOperationException.
        Assert.Equal("h1", InvokeHeld(held, "Run"));
        Assert.Equal("v1", InvokeHeld(held, "Own"));
        AssertStaysLoaded(context1);

        // Only workspace 1 used context 1, so its release unloads it while 2 and 3 stay active.
        var workspace3 = _cache.CreateLoader();
        workspace1.Dispose();
        held.Assembly = null;
        AssertUnloads(context1);
        AssertStaysLoaded(context2);

        // Workspace 2 still uses context 2, so a retirement now waits for its release.
        Replace(path, p => EmitEntry(p, "v3", Path.Combine(Path.GetDirectoryName(p)!, "A.Helpers.dll")));
        var (context3, tag3) = LoadAndRun(workspace3, path, "Own");
        Assert.Equal("v3", tag3);
        AssertStaysLoaded(context2);

        workspace2.Dispose();
        AssertUnloads(context2);
        AssertStaysLoaded(context3);

        // The unused current context stays cached for the next workspace.
        workspace3.Dispose();
        AssertStaysLoaded(context3);
    }

    [Fact]
    public void DeletedAnalyzer_ThrowsFileNotFoundAndUnloadsTheOldContext()
    {
        var path = CreateAnalyzer("deleted", ownTag: "v1", helpersTag: "h1");
        var (oldContext, _) = LoadInEndedWorkspace(path, "Own");

        TestFiles.DeleteFile(path);

        var exception = Assert.Throws<FileNotFoundException>(() => _loader.LoadFromPath(path));
        Assert.Equal(path, exception.FileName);
        AssertUnloads(oldContext);
    }

    [Fact]
    public async Task ConcurrentRegistrationAndLoads_ReturnOneAssemblyPerUnchangedPath()
    {
        const int count = 4;
        const int threads = 8;
        const int iterations = 150;
        var analyzerDirectory = NewDirectory("concurrent-analyzers");
        var dependencyDirectory = NewDirectory("concurrent-dependencies");
        var analyzerPaths = new string[count];
        var dependencyPaths = new string[count];
        for (var i = 0; i < count; i++)
        {
            dependencyPaths[i] = Path.Combine(dependencyDirectory, $"D{i}.dll");
            analyzerPaths[i] = Path.Combine(analyzerDirectory, $"X{i}.dll");
            Emit($"D{i}", $"public static class Dep {{ public static string Value => \"d{i}\"; }}", [], dependencyPaths[i]);
            Emit($"X{i}", "public static class Run { public static string Value() => Dep.Value; }",
                [MetadataReference.CreateFromFile(dependencyPaths[i])], analyzerPaths[i]);
        }

        var loaded = new ConcurrentBag<(string Path, Assembly Assembly)>();
        using var barrier = new Barrier(threads);
        var tasks = Enumerable.Range(0, threads).Select(thread => Task.Run(() =>
        {
            barrier.SignalAndWait();
            for (var n = 0; n < iterations; n++)
            {
                var index = (thread + n) % count;
                _loader.AddDependencyLocation(dependencyPaths[(index + n) % count]);
                loaded.Add((analyzerPaths[index], _loader.LoadFromPath(analyzerPaths[index])));
            }
        })).ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(threads * iterations, loaded.Count);
        foreach (var group in loaded.GroupBy(item => item.Path))
        {
            var first = group.First().Assembly;
            Assert.All(group, item => Assert.Same(first, item.Assembly));
        }

        Assert.Equal(count, loaded.Select(item => item.Path).Distinct().Count());
        for (var i = 0; i < count; i++)
            Assert.Equal($"d{i}", InvokeType(loaded.First(item => item.Path == analyzerPaths[i]).Assembly, "Run", "Value"));
    }

    [Fact]
    public void CacheDispose_UnloadsActiveAndPendingContexts()
    {
        var cache = new AnalyzerLoadContextCache();
        var loader = cache.CreateLoader();
        var replacedPath = CreateAnalyzer("dispose-replaced", ownTag: "v1", helpersTag: "h1");
        var steadyPath = CreateAnalyzer("dispose-steady", ownTag: "s1", helpersTag: "h1");

        // The active loader still uses the replaced context, so it is pending at Dispose.
        var (pendingContext, _) = LoadAndRun(loader, replacedPath, "Own");
        Replace(replacedPath, p => EmitEntry(p, "v2", Path.Combine(Path.GetDirectoryName(p)!, "A.Helpers.dll")));
        var (activeContext, activeTag) = LoadAndRun(loader, replacedPath, "Own");
        var (steadyContext, _) = LoadAndRun(loader, steadyPath, "Own");
        Assert.Equal("v2", activeTag);
        AssertStaysLoaded(pendingContext);

        cache.Dispose();

        AssertUnloads(pendingContext);
        AssertUnloads(activeContext);
        AssertUnloads(steadyContext);

        // Releasing a loader after Dispose is harmless, and the cache refuses new work.
        Assert.Throws<ObjectDisposedException>(() => loader.LoadFromPath(replacedPath));
        loader.Dispose();
        Assert.Throws<ObjectDisposedException>(() => cache.CreateLoader());
    }

    [Fact]
    public void WorkspacesWithOwnHelperCopies_BindEachAnalyzerToItsOwnWorkspaceHelper()
    {
        var firstHelper = EmitReviewHelper(NewDirectory("helper-first"), "first");
        var secondHelper = EmitReviewHelper(NewDirectory("helper-second"), "second");
        var firstAnalyzer = EmitReviewAnalyzer(NewDirectory("generator-first"), "G1", firstHelper);
        var secondAnalyzer = EmitReviewAnalyzer(NewDirectory("generator-second"), "G2", secondHelper);

        using (var first = _cache.CreateLoader())
        {
            first.AddDependencyLocation(firstHelper);
            first.AddDependencyLocation(firstAnalyzer);
            Assert.Equal("first", InvokeType(first.LoadFromPath(firstAnalyzer), "Gen", "Run"));
        }

        // The second workspace registers only its own helper, so a fresh loader binds "second".
        using (var second = _cache.CreateLoader())
        {
            second.AddDependencyLocation(secondHelper);
            second.AddDependencyLocation(secondAnalyzer);
            Assert.Equal("second", InvokeType(second.LoadFromPath(secondAnalyzer), "Gen", "Run"));
        }
    }

    [Fact]
    public void SameAnalyzerWithOtherHelperRegistration_DoesNotReuseTheContext()
    {
        var analyzerDirectory = NewDirectory("bindings-analyzer");
        var firstHelper = Path.Combine(NewDirectory("bindings-h1"), "A.Helpers.dll");
        var secondHelper = Path.Combine(NewDirectory("bindings-h2"), "A.Helpers.dll");
        var path = Path.Combine(analyzerDirectory, "A.dll");
        EmitHelpers(firstHelper, "h1");
        EmitHelpers(secondHelper, "h2");
        EmitEntry(path, "v1", firstHelper);

        _loader.AddDependencyLocation(firstHelper);
        var first = _loader.LoadFromPath(path);
        Assert.Equal("h1", Invoke(first, "Run"));

        // Both workspaces stay active, so each keeps its own context.
        using var secondLoader = _cache.CreateLoader();
        secondLoader.AddDependencyLocation(secondHelper);
        var second = secondLoader.LoadFromPath(path);

        Assert.NotSame(first, second);
        Assert.Equal("h2", Invoke(second, "Run"));
        Assert.Equal("h1", Invoke(first, "Run"));
    }

    [Fact]
    public void RegistrationsForNamesTheAnalyzerDoesNotUse_DoNotPreventReuse()
    {
        var helpersPath = Path.Combine(NewDirectory("unrelated-dependency"), "A.Helpers.dll");
        var path = Path.Combine(NewDirectory("unrelated-analyzer"), "A.dll");
        var unrelatedPath = Path.Combine(NewDirectory("unrelated-other"), "Other.dll");
        EmitHelpers(helpersPath, "h1");
        EmitEntry(path, "v1", helpersPath);
        Emit("Other", "public static class Other { }", [], unrelatedPath);

        _loader.AddDependencyLocation(helpersPath);
        var first = _loader.LoadFromPath(path);
        Assert.Equal("h1", Invoke(first, "Run"));

        // A.dll references only A.Helpers (and the framework), so Other.dll does not matter.
        using var second = _cache.CreateLoader();
        second.AddDependencyLocation(helpersPath);
        second.AddDependencyLocation(unrelatedPath);

        Assert.Same(first, second.LoadFromPath(path));
    }

    [Fact]
    public void OtherRegistrationsForASiblingName_DoNotPreventReuse()
    {
        var path = CreateAnalyzer("sibling-registered", ownTag: "v1", helpersTag: "h1");
        var siblingPath = Path.Combine(Path.GetDirectoryName(path)!, "A.Helpers.dll");
        var otherCopy = Path.Combine(NewDirectory("sibling-registered-copy"), "A.Helpers.dll");
        EmitHelpers(otherCopy, "copy");

        _loader.AddDependencyLocation(siblingPath);
        var first = _loader.LoadFromPath(path);

        // The sibling resolves first in a fresh loader too, so the other copy cannot bind.
        using var second = _cache.CreateLoader();
        second.AddDependencyLocation(otherCopy);
        var reused = second.LoadFromPath(path);

        Assert.Same(first, reused);
        Assert.Equal("h1", Invoke(reused, "Run"));
    }

    [Fact]
    public void UnusedContextsForOneDirectory_KeepOnlyTheMostRecentlyUsed()
    {
        var path = Path.Combine(NewDirectory("trim-analyzer"), "A.dll");
        var firstHelper = Path.Combine(NewDirectory("trim-h1"), "A.Helpers.dll");
        var secondHelper = Path.Combine(NewDirectory("trim-h2"), "A.Helpers.dll");
        EmitHelpers(firstHelper, "h1");
        EmitHelpers(secondHelper, "h2");
        EmitEntry(path, "v1", firstHelper);

        var first = _cache.CreateLoader();
        first.AddDependencyLocation(firstHelper);
        var (firstContext, firstTag) = LoadAndRun(first, path, "Run");
        var second = _cache.CreateLoader();
        second.AddDependencyLocation(secondHelper);
        var (secondContext, secondTag) = LoadAndRun(second, path, "Run");
        Assert.Equal(("h1", "h2"), (firstTag, secondTag));

        first.Dispose();
        AssertStaysLoaded(firstContext);

        // Both contexts are now unused; the older one unloads, the newer one stays cached.
        second.Dispose();
        AssertUnloads(firstContext);
        AssertStaysLoaded(secondContext);

        using var third = _cache.CreateLoader();
        third.AddDependencyLocation(secondHelper);
        var (thirdContext, _) = LoadAndRun(third, path, "Run");
        Assert.True(thirdContext.TryGetTarget(out var reused) && secondContext.TryGetTarget(out var kept) && ReferenceEquals(reused, kept));
    }

    [SkippableFact]
    public void UnreadableCachedAnalyzer_ThrowsTheFileOpenError()
    {
        var path = CreateAnalyzer("unreadable-root", ownTag: "v1", helpersTag: "h1");
        Assert.Equal("v1", Invoke(_loader.LoadFromPath(path), "Own"));

        WithUnreadableFile(path, () =>
        {
            Assert.Throws<UnauthorizedAccessException>(() => _loader.LoadFromPath(path));
            using var next = _cache.CreateLoader();
            Assert.Throws<UnauthorizedAccessException>(() => next.LoadFromPath(path));
        });
    }

    [SkippableFact]
    public void UnreadableCachedSiblingDependency_FailsWithTheFileOpenError()
    {
        var path = CreateAnalyzer("unreadable-sibling", ownTag: "v1", helpersTag: "h1");
        using (var first = _cache.CreateLoader())
            Assert.Equal("h1", Invoke(first.LoadFromPath(path), "Run"));

        var helpersPath = Path.Combine(Path.GetDirectoryName(path)!, "A.Helpers.dll");
        WithUnreadableFile(helpersPath, () =>
        {
            using var next = _cache.CreateLoader();
            var assembly = next.LoadFromPath(path);
            var exception = Assert.ThrowsAny<Exception>(() => Invoke(assembly, "Run"));
            Assert.Contains(ExceptionChain(exception), inner => inner is UnauthorizedAccessException);
        });
    }

    [SkippableFact]
    public void UnreadableCachedRegisteredDependency_IsNotBound()
    {
        var analyzerDirectory = NewDirectory("unreadable-registered-analyzer");
        var helpersPath = Path.Combine(NewDirectory("unreadable-registered-dependency"), "A.Helpers.dll");
        var path = Path.Combine(analyzerDirectory, "A.dll");
        EmitHelpers(helpersPath, "h1");
        EmitEntry(path, "v1", helpersPath);

        using (var first = _cache.CreateLoader())
        {
            first.AddDependencyLocation(helpersPath);
            Assert.Equal("h1", Invoke(first.LoadFromPath(path), "Run"));
        }

        // A fresh loader cannot read the helper's name, so it skips the registration and
        // the runtime cannot find A.Helpers.
        WithUnreadableFile(helpersPath, () =>
        {
            using var next = _cache.CreateLoader();
            next.AddDependencyLocation(helpersPath);
            var assembly = next.LoadFromPath(path);
            var exception = Assert.ThrowsAny<Exception>(() => Invoke(assembly, "Run"));
            Assert.Contains(ExceptionChain(exception),
                inner => inner is FileNotFoundException { FileName: { } name } && name.StartsWith("A.Helpers", StringComparison.Ordinal));
        });
    }

    private static void WithUnreadableFile(string path, Action action)
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip.If(true, "Linux file permissions are required.");
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            try
            {
                using var stream = File.OpenRead(path);
                Skip.If(true, "The test process can read the file despite its permissions.");
            }
            catch (UnauthorizedAccessException)
            {
            }

            action();
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static IEnumerable<Exception> ExceptionChain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            yield return current;
    }

    private static string EmitReviewHelper(string directory, string tag)
    {
        var path = Path.Combine(directory, "Review.Helper.dll");
        Emit("Review.Helper", $"public static class Helper {{ public static string Tag() => \"{tag}\"; }}", [], path);
        return path;
    }

    private static string EmitReviewAnalyzer(string directory, string name, string helperPath)
    {
        var path = Path.Combine(directory, name + ".dll");
        Emit(name, "public static class Gen { public static string Run() => Helper.Tag(); }",
            [MetadataReference.CreateFromFile(helperPath)], path);
        return path;
    }

    private sealed class HeldAssembly
    {
        internal Assembly? Assembly { get; set; }
    }

    /// <summary>
    ///     Loads <paramref name="path" /> in a workspace that ends at once, as an earlier index
    ///     run does. The next workspace's load then finds the context unused.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (WeakReference<AssemblyLoadContext> Context, string Result) LoadInEndedWorkspace(
        string path, string method, string? dependencyPath = null)
    {
        using var loader = _cache.CreateLoader();
        if (dependencyPath is not null)
            loader.AddDependencyLocation(dependencyPath);
        return LoadAndRun(loader, path, method);
    }

    // The helpers below are never inlined, so no local of a test method keeps an
    // assembly or its load context alive across the GC calls.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<AssemblyLoadContext> Context, string Result) LoadAndRun(
        NonLockingAnalyzerAssemblyLoader loader, string path, string method)
    {
        var assembly = loader.LoadFromPath(path);
        var context = AssemblyLoadContext.GetLoadContext(assembly)!;
        return (new WeakReference<AssemblyLoadContext>(context), Invoke(assembly, method));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<AssemblyLoadContext> LoadHeld(
        NonLockingAnalyzerAssemblyLoader loader, string path, HeldAssembly held)
    {
        held.Assembly = loader.LoadFromPath(path);
        return new WeakReference<AssemblyLoadContext>(AssemblyLoadContext.GetLoadContext(held.Assembly)!);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string InvokeHeld(HeldAssembly held, string method) => Invoke(held.Assembly!, method);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string Invoke(Assembly assembly, string method) => InvokeType(assembly, "A.Entry", method);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string InvokeType(Assembly assembly, string typeName, string method) =>
        (string)assembly.GetType(typeName, throwOnError: true)!.GetMethod(method)!.Invoke(null, null)!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlive(WeakReference<AssemblyLoadContext> context) => context.TryGetTarget(out _);

    private static void AssertUnloads(WeakReference<AssemblyLoadContext> context)
    {
        for (var attempt = 0; attempt < 20 && IsAlive(context); attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(IsAlive(context), "The load context was not collected.");
    }

    private static void AssertStaysLoaded(WeakReference<AssemblyLoadContext> context)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.True(IsAlive(context), "The load context was collected too early.");
    }

    private string NewDirectory(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private string CreateAnalyzer(string name, string ownTag, string helpersTag)
    {
        var directory = NewDirectory(name);
        var helpersPath = Path.Combine(directory, "A.Helpers.dll");
        var path = Path.Combine(directory, "A.dll");
        EmitHelpers(helpersPath, helpersTag);
        EmitEntry(path, ownTag, helpersPath);
        return path;
    }

    /// <summary>
    ///     Rewrites a file and gives it a last-write time that no earlier write used, so
    ///     the file stamp changes even when the new file has the same length.
    /// </summary>
    private static void Replace(string path, Action<string> emit)
    {
        emit(path);
        File.SetLastWriteTimeUtc(path, StampBase.AddMinutes(Interlocked.Increment(ref s_revision)));
    }

    private static void EmitHelpers(string path, string tag) =>
        Emit("A.Helpers", $"namespace A {{ public static class Helpers {{ public static string Tag() => \"{tag}\"; }} }}", [], path);

    private static void EmitEntry(string path, string ownTag, string helpersPath) =>
        Emit("A", $$"""
            namespace A
            {
                public static class Entry
                {
                    public static string Own() => "{{ownTag}}";
                    public static string Run() => Helpers.Tag();
                }
            }
            """, [MetadataReference.CreateFromFile(helpersPath)], path);

    private static void Emit(string assemblyName, string source, IEnumerable<MetadataReference> references, string path)
    {
        var compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source)],
            [.. FrameworkReferences, .. references],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }
}
