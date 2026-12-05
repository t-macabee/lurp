using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Win32.SafeHandles;
using System.Composition;
using System.Reflection;
using System.Runtime.Loader;
using System.Security;

namespace Lurp.Workspace;

/// <summary>
///     Owns the process-wide Roslyn host services used by <see cref="WorkspaceLoader" />.
///     The services are cached because creating them is expensive. Each workspace gets its
///     own analyzer loader, but all loaders share one <see cref="AnalyzerLoadContextCache" />,
///     so the .NET SDK analyzers and source generators load and JIT-compile once per
///     process. The cache checks the stamp and read access of every loaded file on each
///     load, so a later index run in <c>lurp serve</c> never reuses an analyzer assembly
///     whose file changed or became unreadable since an earlier run.
/// </summary>
internal static class WorkspaceHostServices
{
    private static readonly Lazy<MefHostServices> s_services = new(Create, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static MefHostServices Services => s_services.Value;

    private static MefHostServices Create()
    {
        // MefHostServices.DefaultAssemblies only returns the default assemblies that
        // are already loaded. Name the ones MSBuildWorkspace needs explicitly so the
        // composition does not depend on load order.
        IEnumerable<Assembly> assemblies = MefHostServices.DefaultAssemblies
            .Add(typeof(Microsoft.CodeAnalysis.Workspace).Assembly)
            .Add(typeof(Microsoft.CodeAnalysis.CSharp.CSharpCompilation).Assembly)
            .Add(typeof(Microsoft.CodeAnalysis.CSharp.Formatting.CSharpFormattingOptions).Assembly)
            .Add(typeof(MSBuildWorkspace).Assembly)
            .Add(typeof(WorkspaceLoader).Assembly);
        return MefHostServices.Create(assemblies.Distinct());
    }
}

/// <summary>
///     Replaces Roslyn's default analyzer service for MSBuild workspaces. The default
///     service loads each analyzer DLL from disk into a non-collectible
///     <see cref="AssemblyLoadContext" />. On Windows that image mapping keeps the file
///     locked after the workspace is disposed, so a test or a rebuild cannot replace or
///     delete its own analyzer. This factory is exported at <see cref="ServiceLayer.Host" />
///     so it overrides <c>DefaultAnalyzerService</c> for any workspace created with
///     <see cref="WorkspaceHostServices.Services" />. MEF shares one factory, and so one
///     <see cref="AnalyzerLoadContextCache" />, across all of those workspaces.
/// </summary>
[ExportWorkspaceServiceFactory(typeof(IAnalyzerService), ServiceLayer.Host), Shared]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The shared cache lives as long as the process; no workspace owns or disposes it.")]
internal sealed class NonLockingAnalyzerServiceFactory : IWorkspaceServiceFactory
{
    private readonly AnalyzerLoadContextCache _cache = new();

    public NonLockingAnalyzerServiceFactory()
    {
    }

    public IWorkspaceService CreateService(HostWorkspaceServices workspaceServices) =>
        new NonLockingAnalyzerService(_cache.CreateLoader());
}

/// <summary>
///     One workspace's analyzer loader. <see cref="WorkspaceLoader" /> disposes it after the
///     workspace, because <c>Workspace.Dispose</c> does not dispose this service.
/// </summary>
internal sealed class NonLockingAnalyzerService(NonLockingAnalyzerAssemblyLoader loader) : IAnalyzerService, IDisposable
{
    public IAnalyzerAssemblyLoader GetLoader() => loader;

    public void Dispose() => loader.Dispose();
}

/// <summary>
///     One workspace's view of the <see cref="AnalyzerLoadContextCache" />. It keeps the
///     dependency paths that this workspace registered, so an analyzer never binds to a
///     dependency that only another workspace registered. Disposing the loader releases
///     the load contexts that it used.
/// </summary>
internal sealed class NonLockingAnalyzerAssemblyLoader : IAnalyzerAssemblyLoader, IDisposable
{
    private readonly AnalyzerLoadContextCache _cache;

    internal NonLockingAnalyzerAssemblyLoader(AnalyzerLoadContextCache cache) => _cache = cache;

    // The fields below are read and written only under the cache's lock.

    internal Dictionary<string, List<string>> RegisteredPathsBySimpleName { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, string> RegisteredNamesByPath { get; } = new(PathNormalizer.PathComparer);

    /// <summary>The current snapshot of the registrations; <see langword="null" /> after a change.</summary>
    internal DependencyBindings? Bindings { get; set; }

    /// <summary>The context this workspace uses for each analyzer directory.</summary>
    internal Dictionary<string, AnalyzerLoadContextCache.ContextEntry> EntriesByDirectory { get; } = new(PathNormalizer.PathComparer);

    /// <summary>Every context this workspace used, also the ones it moved away from.</summary>
    internal HashSet<AnalyzerLoadContextCache.ContextEntry> UsedEntries { get; } = [];

    internal bool IsDisposed { get; set; }

    public Assembly LoadFromPath(string fullPath) => _cache.LoadFromPath(this, fullPath);

    public void AddDependencyLocation(string fullPath) => _cache.AddDependencyLocation(this, fullPath);

    public void Dispose() => _cache.Release(this);
}

/// <summary>
///     An immutable snapshot of one workspace's registered dependency paths, by assembly
///     simple name and in registration order.
/// </summary>
internal sealed class DependencyBindings
{
    private readonly Dictionary<string, string[]> _pathsBySimpleName;

    private DependencyBindings(Dictionary<string, string[]> pathsBySimpleName) => _pathsBySimpleName = pathsBySimpleName;

    internal static DependencyBindings Create(Dictionary<string, List<string>> registrations) =>
        new(registrations.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.OrdinalIgnoreCase));

    /// <summary>The registered paths for <paramref name="simpleName" />, in registration order.</summary>
    internal IReadOnlyList<string> PathsFor(string simpleName) =>
        _pathsBySimpleName.TryGetValue(simpleName, out var paths) ? paths : [];

    /// <summary>Returns <see langword="true" /> when both snapshots bind <paramref name="simpleName" /> to the same paths in the same order.</summary>
    internal bool AgreesOn(DependencyBindings other, string simpleName) =>
        ReferenceEquals(this, other) || PathsFor(simpleName).SequenceEqual(other.PathsFor(simpleName), PathNormalizer.PathComparer);
}

/// <summary>
///     Loads analyzer and generator assemblies from a stream into collectible load
///     contexts, one for each analyzer directory and set of dependency bindings. A stream
///     load leaves no memory-mapped file behind, so the original DLL can be replaced or
///     deleted as soon as its context is unloaded. Dependencies resolve through the cache:
///     host/compiler assemblies first, then sibling analyzer files, then the paths that the
///     workspace registered through <see cref="AnalyzerFileReference" />, then satellite
///     resource assemblies.
///     <para>
///         The cache is shared by every workspace in the process. A workspace reuses a
///         context only when both bind the context's dependency names to the same registered
///         paths. The dependency names are the names that the context's assemblies reference
///         and the names that the runtime asked the context for. A name with a sibling file
///         in the directory resolves to that file first, so its registrations do not matter.
///         Registrations for other names do not prevent reuse, so the .NET SDK analyzers load
///         once even when solutions use different analyzer sets. While one workspace alone
///         uses a context, the context follows that workspace's registrations as they grow.
///         When a second workspace starts to use it, the context keeps the registrations it
///         has at that time; a name that the context first needs after that point binds
///         through them. A workspace keeps one context for each directory until a file of
///         that context changes.
///     </para>
///     <para>
///         Each context records the length and last-write time of every file it loaded: the
///         analyzer, its sibling dependencies, registered dependencies in other directories
///         and satellite assemblies. A load checks that every one of these files still has
///         its stamp and can still be opened for reading. If not, the load retires the context
///         and loads the file into a new context, so the original file-open error shows. A
///         retired context unloads when the last workspace that used it releases it, so a
///         workspace that still holds the old analyzer can finish resolving its lazy
///         dependencies.
///     </para>
///     <para>
///         When no workspace uses a directory, the cache keeps only the most recently used
///         context for it, for the next workspace. These contexts, and the assembly names
///         read from registered dependency paths, stay in memory for the life of the process.
///     </para>
/// </summary>
internal sealed class AnalyzerLoadContextCache : IDisposable
{
    private static readonly AssemblyLoadContext HostLoadContext =
        AssemblyLoadContext.GetLoadContext(typeof(AnalyzerLoadContextCache).Assembly) ?? AssemblyLoadContext.Default;

    private readonly Dictionary<string, List<ContextEntry>> _entriesByDirectory = new(PathNormalizer.PathComparer);
    private readonly Dictionary<DirectoryLoadContext, ContextEntry> _entriesByContext = [];
    private readonly Dictionary<string, (FileStamp Stamp, string SimpleName)> _assemblyNamesByPath = new(PathNormalizer.PathComparer);
    private readonly HashSet<NonLockingAnalyzerAssemblyLoader> _loaders = [];
    private readonly object _guard = new();
    private long _clock;
    private bool _disposed;

    internal NonLockingAnalyzerAssemblyLoader CreateLoader()
    {
        lock (_guard)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            NonLockingAnalyzerAssemblyLoader loader = new(this);
            _loaders.Add(loader);
            return loader;
        }
    }

    public void Dispose()
    {
        List<DirectoryLoadContext> contexts;
        lock (_guard)
        {
            if (_disposed)
                return;

            _disposed = true;
            contexts = [.. _entriesByContext.Keys];
            foreach (var entry in _entriesByContext.Values)
                entry.Clear();

            // A loader that is still alive must not keep the unloaded contexts reachable.
            foreach (var loader in _loaders)
                ClearLoaderLocked(loader);

            _loaders.Clear();
            _entriesByContext.Clear();
            _entriesByDirectory.Clear();
            _assemblyNamesByPath.Clear();
        }

        foreach (var context in contexts)
            context.Unload();
    }

    internal Assembly LoadFromPath(NonLockingAnalyzerAssemblyLoader loader, string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        var path = Path.GetFullPath(fullPath);
        var directory = Path.GetDirectoryName(path) ?? throw new ArgumentException("Analyzer path has no directory.", nameof(fullPath));

        // Retired contexts unload outside the lock, also when the load below throws.
        List<DirectoryLoadContext> contextsToUnload = [];
        try
        {
            lock (_guard)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ObjectDisposedException.ThrowIf(loader.IsDisposed, loader);
                return LoadFileLocked(AcquireEntryLocked(loader, directory, contextsToUnload), path);
            }
        }
        finally
        {
            foreach (var context in contextsToUnload)
                context.Unload();
        }
    }

    internal void AddDependencyLocation(NonLockingAnalyzerAssemblyLoader loader, string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        var path = Path.GetFullPath(fullPath);

        // A fresh loader cannot read the name of a missing or unreadable file and skips
        // it (the analyzer reference reports the load failure later). Check access before
        // the cached name is used, so a warm cache skips the same files.
        if (TryProbeFile(path) is not { } stamp)
            return;

        lock (_guard)
        {
            if (_disposed || loader.IsDisposed)
                return;

            // An unchanged file keeps its name; skip the file read.
            if (_assemblyNamesByPath.TryGetValue(path, out var known) && known.Stamp == stamp)
            {
                RegisterLocked(loader, path, known.SimpleName);
                return;
            }
        }

        // Reading the assembly name opens the file, so it stays outside the lock.
        string? simpleName;
        try
        {
            simpleName = AssemblyName.GetAssemblyName(path).Name;
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException or SecurityException)
        {
            return;
        }

        if (string.IsNullOrEmpty(simpleName))
            return;

        lock (_guard)
        {
            if (_disposed || loader.IsDisposed)
                return;

            _assemblyNamesByPath[path] = (stamp, simpleName);
            RegisterLocked(loader, path, simpleName);
        }
    }

    /// <summary>
    ///     Releases every context that <paramref name="loader" /> used. A retired context
    ///     unloads when no other workspace uses it. For each directory, only the most
    ///     recently used unused context stays cached.
    /// </summary>
    internal void Release(NonLockingAnalyzerAssemblyLoader loader)
    {
        List<DirectoryLoadContext> contextsToUnload = [];
        lock (_guard)
        {
            if (loader.IsDisposed)
                return;

            if (!_disposed)
            {
                HashSet<string> directories = new(PathNormalizer.PathComparer);
                foreach (var entry in loader.UsedEntries)
                {
                    if (ReferenceEquals(entry.LiveOwner, loader))
                    {
                        entry.FrozenBindings = GetBindingsLocked(loader);
                        entry.LiveOwner = null;
                    }

                    if (--entry.Users > 0)
                        continue;

                    if (entry.IsRetired)
                        RemoveLocked(entry, contextsToUnload);
                    else
                        directories.Add(entry.Directory);
                }

                foreach (var directory in directories)
                    TrimUnusedLocked(directory, contextsToUnload);
            }

            _loaders.Remove(loader);
            ClearLoaderLocked(loader);
        }

        foreach (var context in contextsToUnload)
            context.Unload();
    }

    private static void ClearLoaderLocked(NonLockingAnalyzerAssemblyLoader loader)
    {
        loader.IsDisposed = true;
        loader.UsedEntries.Clear();
        loader.EntriesByDirectory.Clear();
        loader.RegisteredPathsBySimpleName.Clear();
        loader.RegisteredNamesByPath.Clear();
        loader.Bindings = null;
    }

    private static void RegisterLocked(NonLockingAnalyzerAssemblyLoader loader, string path, string simpleName)
    {
        if (loader.RegisteredNamesByPath.TryGetValue(path, out var previous))
        {
            if (string.Equals(previous, simpleName, StringComparison.OrdinalIgnoreCase))
                return;

            // A replaced file can carry a different assembly name; drop the old mapping.
            var previousPaths = loader.RegisteredPathsBySimpleName[previous];
            previousPaths.RemoveAll(location => PathNormalizer.PathComparer.Equals(location, path));
            if (previousPaths.Count == 0)
                loader.RegisteredPathsBySimpleName.Remove(previous);
        }

        loader.RegisteredNamesByPath[path] = simpleName;
        if (!loader.RegisteredPathsBySimpleName.TryGetValue(simpleName, out var paths))
            loader.RegisteredPathsBySimpleName[simpleName] = paths = [];
        paths.Add(path);
        loader.Bindings = null;
    }

    private static DependencyBindings GetBindingsLocked(NonLockingAnalyzerAssemblyLoader loader) =>
        loader.Bindings ??= DependencyBindings.Create(loader.RegisteredPathsBySimpleName);

    private static DependencyBindings CurrentBindingsLocked(ContextEntry entry) =>
        entry.LiveOwner is { } owner ? GetBindingsLocked(owner) : entry.FrozenBindings;

    private ContextEntry AcquireEntryLocked(NonLockingAnalyzerAssemblyLoader loader, string directory, List<DirectoryLoadContext> contextsToUnload)
    {
        // A workspace keeps its context for a directory while the context's files are
        // unchanged, so all of its analyzers in that directory share one context.
        if (loader.EntriesByDirectory.TryGetValue(directory, out var own))
        {
            if (!own.IsRetired && IsEntryCurrent(own))
                return Touch(own);
            if (!own.IsRetired)
                RetireLocked(own, contextsToUnload);
        }

        var bindings = GetBindingsLocked(loader);
        ContextEntry? match = null;
        if (_entriesByDirectory.TryGetValue(directory, out var entries))
        {
            foreach (var candidate in entries.ToArray())
            {
                if (!BindingsAgreeLocked(candidate, bindings))
                    continue;

                if (IsEntryCurrent(candidate))
                {
                    match = candidate;
                    break;
                }

                RetireLocked(candidate, contextsToUnload);
            }
        }

        if (match is null)
        {
            match = new ContextEntry(new DirectoryLoadContext(directory, this), bindings);
            if (!_entriesByDirectory.TryGetValue(directory, out entries))
                _entriesByDirectory[directory] = entries = [];
            entries.Add(match);
            _entriesByContext.Add(match.Context, match);
        }

        loader.EntriesByDirectory[directory] = match;
        if (loader.UsedEntries.Add(match))
        {
            if (++match.Users == 1)
            {
                // The only user: the context follows this workspace's registrations.
                match.LiveOwner = loader;
            }
            else if (match.LiveOwner is { } owner)
            {
                // A second user: keep the bindings both workspaces agree on now.
                match.FrozenBindings = GetBindingsLocked(owner);
                match.LiveOwner = null;
            }
        }

        return Touch(match);

        ContextEntry Touch(ContextEntry entry)
        {
            entry.LastUsed = ++_clock;
            return entry;
        }
    }

    /// <summary>
    ///     Returns <see langword="true" /> when <paramref name="bindings" /> resolves every
    ///     dependency name of <paramref name="entry" /> as the entry does. A name with a
    ///     sibling file resolves to the sibling first, so its registrations do not matter.
    /// </summary>
    private static bool BindingsAgreeLocked(ContextEntry entry, DependencyBindings bindings)
    {
        var current = CurrentBindingsLocked(entry);
        foreach (var name in entry.DependencyNames)
            if (!current.AgreesOn(bindings, name) && !File.Exists(Path.Combine(entry.Directory, name + ".dll")))
                return false;

        return true;
    }

    private static bool IsEntryCurrent(ContextEntry entry)
    {
        foreach (var (loadedPath, expectedStamp) in entry.LoadedFileStamps)
            if (TryProbeFile(loadedPath) != expectedStamp)
                return false;

        return true;
    }

    /// <summary>
    ///     Removes <paramref name="entry" /> from the cache, so no workspace acquires it
    ///     again. The context unloads now when no workspace uses it, else on its last release.
    /// </summary>
    private void RetireLocked(ContextEntry entry, List<DirectoryLoadContext> contextsToUnload)
    {
        if (_entriesByDirectory.TryGetValue(entry.Directory, out var entries))
        {
            entries.Remove(entry);
            if (entries.Count == 0)
                _entriesByDirectory.Remove(entry.Directory);
        }

        entry.IsRetired = true;
        if (entry.Users == 0)
            RemoveLocked(entry, contextsToUnload);
    }

    private void RemoveLocked(ContextEntry entry, List<DirectoryLoadContext> contextsToUnload)
    {
        _entriesByContext.Remove(entry.Context);
        entry.Clear();
        contextsToUnload.Add(entry.Context);
    }

    private void TrimUnusedLocked(string directory, List<DirectoryLoadContext> contextsToUnload)
    {
        if (!_entriesByDirectory.TryGetValue(directory, out var entries))
            return;

        var unused = entries.Where(entry => entry.Users == 0).OrderByDescending(entry => entry.LastUsed).Skip(1).ToArray();
        foreach (var entry in unused)
            RetireLocked(entry, contextsToUnload);
    }

    /// <summary>
    ///     Loads <paramref name="path" /> into <paramref name="entry" />'s context. The lock
    ///     is re-entrant on the loading thread, which also covers a dependency that the
    ///     runtime resolves while the root assembly is being inspected. A file that cannot be
    ///     opened throws the original file-open error.
    /// </summary>
    private static Assembly LoadFileLocked(ContextEntry entry, string path)
    {
        if (entry.AssembliesByPath.TryGetValue(path, out var existing))
            return existing;

        using var stream = OpenForLoad(path);
        // Read the stamp of the opened file before its content: a change during the load
        // then shows up as a mismatch on the next check.
        var stamp = ReadStamp(stream.SafeFileHandle);
        var assembly = entry.Context.LoadFromStream(stream);
        entry.AssembliesByPath[path] = assembly;
        entry.LoadedFileStamps[path] = stamp;
        foreach (var reference in assembly.GetReferencedAssemblies())
            if (!string.IsNullOrEmpty(reference.Name))
                entry.DependencyNames.Add(reference.Name);
        return assembly;
    }

    private static FileStream OpenForLoad(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    /// <summary>
    ///     Returns the stamp of <paramref name="path" /> when the file can be opened for a
    ///     load, else <see langword="null" />. Opening the file follows symbolic links and
    ///     checks read access, which the stamp alone does not show.
    /// </summary>
    private static FileStamp? TryProbeFile(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return ReadStamp(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    private static FileStamp ReadStamp(SafeFileHandle handle) =>
        new(RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle));

    private Assembly? Resolve(DirectoryLoadContext context, AssemblyName assemblyName)
    {
        // The compiler's own assemblies (and other host assemblies) must unify with
        // the running process; a private copy of Microsoft.CodeAnalysis in an
        // analyzer directory would make every analyzer type incompatible.
        if (TryLoadHostAssembly(assemblyName) is { } hostAssembly)
            return hostAssembly;

        lock (_guard)
        {
            // An entry leaves the cache before its context unloads, so a context without
            // an entry is unloading and gets nothing more.
            if (_disposed || !_entriesByContext.TryGetValue(context, out var entry))
                return null;

            if (string.IsNullOrEmpty(assemblyName.Name))
                return null;

            // Also covers a name that an analyzer loads by name at run time.
            entry.DependencyNames.Add(assemblyName.Name);
            foreach (var path in CandidatePaths(entry, CurrentBindingsLocked(entry), assemblyName))
            {
                if (entry.AssembliesByPath.TryGetValue(path, out var loaded))
                    return loaded;
                if (!File.Exists(path))
                    continue;

                try
                {
                    return LoadFileLocked(entry, path);
                }
                catch (FileNotFoundException)
                {
                    // A sibling or registered path may have disappeared since the check.
                }
                catch (DirectoryNotFoundException)
                {
                }
            }

            // Returning null lets the runtime fall back to the host context.
            return null;
        }
    }

    private static Assembly? TryLoadHostAssembly(AssemblyName assemblyName)
    {
        try
        {
            return HostLoadContext.LoadFromAssemblyName(assemblyName);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null;
        }
    }

    private static IEnumerable<string> CandidatePaths(ContextEntry entry, DependencyBindings bindings, AssemblyName assemblyName)
    {
        var name = assemblyName.Name!;

        // A dependency shipped next to the analyzer is the common case.
        var sibling = Path.Combine(entry.Directory, name + ".dll");
        yield return sibling;

        // AnalyzerFileReference registers every analyzer path of the workspace. That also
        // makes a dependency in another directory visible to this load context.
        foreach (var path in bindings.PathsFor(name))
            if (!string.Equals(path, sibling, PathNormalizer.PathComparison))
                yield return path;

        // Satellite resource assemblies live under <directory>/<culture>/.
        if (assemblyName.CultureInfo is not { Name.Length: > 0 } culture)
            yield break;

        for (var current = culture; current is { Name.Length: > 0 }; current = current.Parent)
        {
            yield return Path.Combine(entry.Directory, current.Name, name + ".dll");
            if (ReferenceEquals(current, current.Parent))
                break;
        }
    }

    internal readonly record struct FileStamp(long Length, DateTime LastWriteTimeUtc);

    /// <summary>
    ///     The cache's record of one load context: the assemblies loaded into it, the stamp
    ///     of every file those came from, its bindings and its users. The record lives on the
    ///     cache and not on the collectible context, because a context that holds its own
    ///     assemblies through a strong reference never unloads.
    /// </summary>
    internal sealed class ContextEntry
    {
        internal ContextEntry(DirectoryLoadContext context, DependencyBindings bindings)
        {
            Context = context;
            FrozenBindings = bindings;
        }

        internal DirectoryLoadContext Context { get; }

        internal string Directory => Context.Directory;

        internal Dictionary<string, Assembly> AssembliesByPath { get; } = new(PathNormalizer.PathComparer);

        internal Dictionary<string, FileStamp> LoadedFileStamps { get; } = new(PathNormalizer.PathComparer);

        /// <summary>
        ///     The simple names that the loaded assemblies reference or that the runtime asked
        ///     for. Only the bindings of these names decide whether a workspace can reuse the context.
        /// </summary>
        internal HashSet<string> DependencyNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The bindings in use while <see cref="LiveOwner" /> is <see langword="null" />.</summary>
        internal DependencyBindings FrozenBindings { get; set; }

        /// <summary>The only workspace that uses the context, while its registrations still apply.</summary>
        internal NonLockingAnalyzerAssemblyLoader? LiveOwner { get; set; }

        internal int Users { get; set; }

        internal long LastUsed { get; set; }

        internal bool IsRetired { get; set; }

        internal void Clear()
        {
            AssembliesByPath.Clear();
            LoadedFileStamps.Clear();
            DependencyNames.Clear();
            LiveOwner = null;
        }
    }

    internal sealed class DirectoryLoadContext : AssemblyLoadContext
    {
        private readonly AnalyzerLoadContextCache _cache;

        internal DirectoryLoadContext(string directory, AnalyzerLoadContextCache cache)
            : base($"Lurp analyzer: {directory}", isCollectible: true)
        {
            Directory = directory;
            _cache = cache;
        }

        internal string Directory { get; }

        protected override Assembly? Load(AssemblyName assemblyName) => _cache.Resolve(this, assemblyName);
    }
}
