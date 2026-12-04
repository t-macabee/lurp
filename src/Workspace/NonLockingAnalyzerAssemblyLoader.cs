using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.MSBuild;
using System.Composition;
using System.Reflection;
using System.Runtime.Loader;
using System.Security;

namespace Lurp.Workspace;

/// <summary>
///     Owns the process-wide Roslyn host services used by <see cref="WorkspaceLoader" />.
///     The services are cached because creating them is expensive; the analyzer service
///     factory itself creates a fresh loader for each workspace, so a later index run in
///     <c>lurp serve</c> never reuses an analyzer assembly from an earlier run.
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
///     <see cref="WorkspaceHostServices.Services" />.
/// </summary>
[ExportWorkspaceServiceFactory(typeof(IAnalyzerService), ServiceLayer.Host), Shared]
internal sealed class NonLockingAnalyzerServiceFactory : IWorkspaceServiceFactory
{
    public NonLockingAnalyzerServiceFactory()
    {
    }

    public IWorkspaceService CreateService(HostWorkspaceServices workspaceServices) => new NonLockingAnalyzerService();
}

/// <summary>One workspace's analyzer loader; disposed with that workspace.</summary>
internal sealed class NonLockingAnalyzerService : IAnalyzerService, IDisposable
{
    private readonly NonLockingAnalyzerAssemblyLoader _loader = new();

    public NonLockingAnalyzerService()
    {
    }

    public IAnalyzerAssemblyLoader GetLoader() => _loader;

    public void Dispose() => _loader.Dispose();
}

/// <summary>
///     Loads analyzer and generator assemblies from a stream into per-directory,
///     collectible load contexts. A stream load leaves no memory-mapped file behind, so
///     the original DLL can be replaced or deleted as soon as the context is disposed.
///     Dependencies resolve through the same loader: host/compiler assemblies first, then
///     sibling analyzer files, then paths registered by <see cref="AnalyzerFileReference" />,
///     then satellite resource assemblies.
/// </summary>
internal sealed class NonLockingAnalyzerAssemblyLoader : IAnalyzerAssemblyLoader, IDisposable
{
    private static readonly AssemblyLoadContext HostLoadContext =
        AssemblyLoadContext.GetLoadContext(typeof(NonLockingAnalyzerAssemblyLoader).Assembly) ?? AssemblyLoadContext.Default;

    private readonly Dictionary<string, DirectoryLoadContext> _contextsByDirectory = new(PathNormalizer.PathComparer);
    private readonly Dictionary<string, List<string>> _dependencyLocationsBySimpleName = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _guard = new();
    private bool _disposed;

    public Assembly LoadFromPath(string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        var path = Path.GetFullPath(fullPath);

        lock (_guard)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return LoadFromPathLocked(path);
        }
    }

    public void AddDependencyLocation(string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        var path = Path.GetFullPath(fullPath);

        // The default loader ignores an unreadable file here (the analyzer reference
        // reports the load failure later), so keep that behavior.
        AssemblyName? name;
        try
        {
            name = AssemblyName.GetAssemblyName(path);
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException or SecurityException)
        {
            return;
        }

        lock (_guard)
        {
            if (_disposed || string.IsNullOrEmpty(name.Name))
                return;

            if (!_dependencyLocationsBySimpleName.TryGetValue(name.Name, out var locations))
                _dependencyLocationsBySimpleName[name.Name] = locations = [];
            if (!locations.Contains(path, PathNormalizer.PathComparer))
                locations.Add(path);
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
            contexts = [.. _contextsByDirectory.Values];
            _contextsByDirectory.Clear();
            _dependencyLocationsBySimpleName.Clear();
        }

        foreach (var context in contexts)
            context.Unload();
    }

    private Assembly LoadFromPathLocked(string path)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new ArgumentException("Analyzer path has no directory.", nameof(path));
        var context = GetOrCreateContextLocked(directory);
        return LoadFileLocked(context, path);
    }

    private DirectoryLoadContext GetOrCreateContextLocked(string directory)
    {
        if (_contextsByDirectory.TryGetValue(directory, out var context))
            return context;

        context = new DirectoryLoadContext(directory, this);
        _contextsByDirectory.Add(directory, context);
        return context;
    }

    /// <summary>
    ///     Loads <paramref name="path" /> into <paramref name="context" />. The lock is
    ///     re-entrant on the loading thread, which also covers a dependency that the
    ///     runtime resolves while the root assembly is being inspected.
    /// </summary>
    private static Assembly LoadFileLocked(DirectoryLoadContext context, string path)
    {
        if (context.AssembliesByPath.TryGetValue(path, out var existing))
            return existing;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        var assembly = context.LoadFromStream(stream);
        context.AssembliesByPath[path] = assembly;
        return assembly;
    }

    private Assembly? Resolve(DirectoryLoadContext context, AssemblyName assemblyName)
    {
        lock (_guard)
        {
            if (_disposed)
                return null;

            // The compiler's own assemblies (and other host assemblies) must unify with
            // the running process; a private copy of Microsoft.CodeAnalysis in an
            // analyzer directory would make every analyzer type incompatible.
            if (TryLoadHostAssembly(assemblyName) is { } hostAssembly)
                return hostAssembly;

            var name = assemblyName.Name;
            if (string.IsNullOrEmpty(name))
                return null;

            foreach (var path in CandidatePathsLocked(context.Directory, assemblyName))
            {
                if (context.AssembliesByPath.TryGetValue(path, out var loaded))
                    return loaded;
                if (!File.Exists(path))
                    continue;

                try
                {
                    return LoadFileLocked(context, path);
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

    private IEnumerable<string> CandidatePathsLocked(string directory, AssemblyName assemblyName)
    {
        var name = assemblyName.Name!;

        // A dependency shipped next to the analyzer is the common case.
        var sibling = Path.Combine(directory, name + ".dll");
        yield return sibling;

        // AnalyzerFileReference registers every analyzer path. That also makes a
        // dependency in another directory visible to this load context.
        if (_dependencyLocationsBySimpleName.TryGetValue(name, out var registered))
            foreach (var path in registered)
                if (!string.Equals(path, sibling, PathNormalizer.PathComparison))
                    yield return path;

        // Satellite resource assemblies live under <directory>/<culture>/.
        if (assemblyName.CultureInfo is not { Name.Length: > 0 } culture)
            yield break;

        for (var current = culture; current is { Name.Length: > 0 }; current = current.Parent)
        {
            yield return Path.Combine(directory, current.Name, name + ".dll");
            if (ReferenceEquals(current, current.Parent))
                break;
        }
    }

    private sealed class DirectoryLoadContext : AssemblyLoadContext
    {
        private readonly NonLockingAnalyzerAssemblyLoader _loader;

        internal DirectoryLoadContext(string directory, NonLockingAnalyzerAssemblyLoader loader)
            : base($"Lurp analyzer: {directory}", isCollectible: true)
        {
            Directory = directory;
            _loader = loader;
        }

        internal string Directory { get; }

        internal Dictionary<string, Assembly> AssembliesByPath { get; } = new(PathNormalizer.PathComparer);

        protected override Assembly? Load(AssemblyName assemblyName) => _loader.Resolve(this, assemblyName);

    }
}
