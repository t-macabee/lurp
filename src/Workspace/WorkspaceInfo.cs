using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lurp.Workspace;

public sealed class WorkspaceInfo
{
    internal const string UnknownValue = "unknown";
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false, true);
    private static readonly Encoding Utf16Le = new UnicodeEncoding(false, false, true);
    private static readonly Encoding Utf16Be = new UnicodeEncoding(true, false, true);
    private readonly Solution _solution;

    internal static Version CurrentCompilerVersion { get; } = typeof(CSharpCompilation).Assembly.GetName().Version
                                                              ?? new Version(0, 0);

    public WorkspaceInfo(Solution solution, string gitRoot, IOutputSink? output = null)
        : this(solution, gitRoot, output, []) { }

    internal WorkspaceInfo(Solution solution, string gitRoot, IOutputSink? output, IReadOnlyList<string> unloadedProjects,
        IReadOnlyDictionary<string, int>? analyzerLoadFailures = null)
    {
        var sink = output ?? ConsoleOutputSink.Instance;
        _solution = solution;
        Id = WorkspaceId.Create(gitRoot, solution.FilePath ?? "");

        var (documents, contents, generatedDocs, projectDocuments, excludedDocuments, intermediateDocuments) =
            BuildDocumentMap(solution, gitRoot, sink);
        Documents = documents;
        DocumentContents = contents;
        GeneratedDocuments = generatedDocs;
        _intermediateDocumentIds = intermediateDocuments;

        SdkVersion = QuerySdkVersion(sink);

        CompilerVersion = CurrentCompilerVersion;

        TargetFrameworks = BuildTargetFrameworkMap(solution, gitRoot, sink);

        AssemblyNames = BuildAssemblyNameMap(solution);

        ProjectPaths = BuildProjectPathMap(solution, gitRoot);
        UnloadedProjects = unloadedProjects;
        AnalyzerLoadFailures = analyzerLoadFailures ?? new Dictionary<string, int>();

        InternalsVisibleTo = BuildInternalsVisibleToMap(solution);

        ProjectDocuments = projectDocuments.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<string>)[.. kvp.Value.Distinct(StringComparer.Ordinal).OrderBy(static path => path, StringComparer.Ordinal)],
            StringComparer.Ordinal);

        ExcludedDocuments = excludedDocuments.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<string>)[.. kvp.Value.Distinct(StringComparer.Ordinal).OrderBy(static path => path, StringComparer.Ordinal)]);

        var projectIdToName = solution.Projects.ToDictionary(static p => p.Id, static p => p.Name);
        var excludedByName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (projectId, paths) in ExcludedDocuments)
        {
            if (!projectIdToName.TryGetValue(projectId, out var name))
                continue;
            if (!excludedByName.TryGetValue(name, out var list))
                excludedByName[name] = list = [];
            list.AddRange(paths);
        }

        _excludedDocumentsByName = excludedByName.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<string>)[.. kvp.Value.Distinct(StringComparer.Ordinal).OrderBy(static path => path, StringComparer.Ordinal)],
            StringComparer.Ordinal);

        ExcludedDocumentsFingerprints = solution.Projects.Select(project => project.Name).Distinct(StringComparer.Ordinal).ToDictionary(
            name => name,
            name => FingerprintExcludedDocuments(GetExcludedDocuments(null, name), gitRoot),
            StringComparer.Ordinal);

        ProjectGraph = BuildProjectGraph(solution);

        MetadataReferenceIdentities = BuildMetadataReferenceIdentities(solution);

        AnalyzerReferenceIdentities = BuildAnalyzerReferenceIdentities(solution);

        AnalyzerConfigHashes = BuildTextDocumentHashes(solution, gitRoot, project => project.AnalyzerConfigDocuments);

        AdditionalFileHashes = BuildTextDocumentHashes(solution, gitRoot, project => project.AdditionalDocuments);

        CompilationOptionsFingerprints = BuildCompilationOptionsFingerprints(solution);

        ExtractorVersion = VersionConstants.ExtractorVersion;
    }

    public WorkspaceId Id { get; }

    public IReadOnlyDictionary<DocumentId, DocumentVersionId> Documents { get; private set; }

    public IReadOnlyDictionary<DocumentId, (byte[] Content, string Encoding, string LineStarts)> DocumentContents { get; private set; }

    public string SdkVersion { get; }

    public Version CompilerVersion { get; }

    public IReadOnlyDictionary<string, string> TargetFrameworks { get; }

    /// <summary>
    ///     Project name to <see cref="Project.AssemblyName" />. The assembly name is the
    ///     identity a dead-candidate's <c>assembly_identity</c> and a binding-incompleteness
    ///     record's <c>project_name</c> carry, and it differs from the project name whenever
    ///     <c>AssemblyName</c> is set in the project file (B18).
    /// </summary>
    public IReadOnlyDictionary<string, string> AssemblyNames { get; }

    public IReadOnlyDictionary<string, string> ProjectPaths { get; }

    public IReadOnlyList<string> UnloadedProjects { get; }

    /// <summary>
    ///     Roslyn project name to the number of analyzer or generator assemblies that the hosted
    ///     Roslyn did not load. Persisted as project-scoped <c>analyzer_load_failed</c> rows.
    /// </summary>
    public IReadOnlyDictionary<string, int> AnalyzerLoadFailures { get; }

    /// <summary>
    ///     D48 / D171: per-project sorted, distinct <c>InternalsVisibleTo</c> target assembly
    ///     simple names (or <c>*</c> when a target cannot be named from syntax). A project with
    ///     no target has no entry.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> InternalsVisibleTo { get; }

    public IReadOnlyDictionary<string, ImmutableHashSet<string>> ProjectGraph { get; }

    public IReadOnlyDictionary<string, ImmutableArray<string>> MetadataReferenceIdentities { get; }

    /// <summary>
    ///     Per-project identity tokens for analyzer and source-generator assemblies
    ///     (<c>file name|sha256=content hash</c>), sorted and distinct. Analyzer
    ///     references are not metadata references, so
    ///     <see cref="MetadataReferenceIdentities" /> does not see them; a changed
    ///     analyzer assembly changes the stored diagnostics and must change the identity.
    /// </summary>
    public IReadOnlyDictionary<string, ImmutableArray<string>> AnalyzerReferenceIdentities { get; }

    /// <summary>
    ///     Per-project analyzer-config documents (<c>.editorconfig</c>,
    ///     <c>.globalconfig</c>) mapped from their git-root-relative path to the
    ///     SHA-256 of their content. These documents carry the diagnostic severities
    ///     the analyzer pass uses.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> AnalyzerConfigHashes { get; }

    /// <summary>
    ///     Per-project additional files mapped from path to content hash, as in
    ///     <see cref="AnalyzerConfigHashes" />. Source generators and analyzers read
    ///     them, so a changed file can change generated documents and diagnostics.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> AdditionalFileHashes { get; }

    public IReadOnlyDictionary<string, string> CompilationOptionsFingerprints { get; }

    public string ExtractorVersion { get; }

    public IReadOnlySet<DocumentId> GeneratedDocuments { get; private set; }

    internal IReadOnlySet<DocumentId> GeneratorOriginDocuments { get; private set; } = ImmutableHashSet<DocumentId>.Empty;

    internal IReadOnlyDictionary<SyntaxTree, (DocumentId Id, string Generator)> GeneratedTrees { get; private set; } =
        ImmutableDictionary<SyntaxTree, (DocumentId, string)>.Empty;

    private ConditionalWeakTable<Compilation, Dictionary<SyntaxTree, DocumentId>> _documentIdsByCompilation = new();

    internal IReadOnlyDictionary<SyntaxTree, DocumentId> GetDocumentIds(Compilation compilation, ProjectId? projectId) =>
        _documentIdsByCompilation.GetValue(compilation, current => BuildCompilationDocumentMap(current, projectId));

    private Dictionary<SyntaxTree, DocumentId> BuildCompilationDocumentMap(Compilation compilation, ProjectId? projectId)
    {
        var map = new Dictionary<SyntaxTree, DocumentId>();
        var root = PathNormalizer.NormalizeRoot(Id.GitRoot);
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (ResolveDocumentId(tree, root, projectId) is { } id)
                map.Add(tree, id);
        }

        return map;
    }

    internal DocumentId? ResolveDocumentId(SyntaxTree tree) =>
        ResolveDocumentId(tree, PathNormalizer.NormalizeRoot(Id.GitRoot));

    private DocumentId? ResolveDocumentId(SyntaxTree tree, string root, ProjectId? projectId = null)
    {
        if (GeneratedTrees.TryGetValue(tree, out var generated))
            return generated.Id;
        return string.IsNullOrEmpty(tree.FilePath)
            ? null
            : ResolveDocumentPath(tree.FilePath, root, projectId ?? _solution.GetDocument(tree)?.Project.Id);
    }

    /// <summary>
    ///     The indexed document id of a compile item's file path, or <see langword="null" />
    ///     when the item is not indexed. An MSBuild-written item in the intermediate directory
    ///     resolves to its <c>~generated/.../msbuild/obj/...</c> id.
    /// </summary>
    internal DocumentId? ResolveDocumentPath(string filePath, ProjectId projectId) =>
        ResolveDocumentPath(filePath, PathNormalizer.NormalizeRoot(Id.GitRoot), projectId);

    private DocumentId? ResolveDocumentPath(string filePath, string root, ProjectId? projectId)
    {
        if (projectId != null &&
            _intermediateDocumentIds.TryGetValue((projectId, Path.GetFullPath(filePath)), out var intermediate))
            return intermediate;

        var id = DocumentId.FromSourcePath(filePath, root);
        return Documents.ContainsKey(id) && !GeneratorOriginDocuments.Contains(id) ? id : null;
    }

    /// <summary>
    ///     Maps each MSBuild intermediate compile item from its project and full path to its stable document ID.
    /// </summary>
    private readonly Dictionary<(ProjectId ProjectId, string FullPath), DocumentId> _intermediateDocumentIds;

    private sealed class IntermediateDocumentKeyComparer : IEqualityComparer<(ProjectId ProjectId, string FullPath)>
    {
        public bool Equals((ProjectId ProjectId, string FullPath) x, (ProjectId ProjectId, string FullPath) y) =>
            x.ProjectId == y.ProjectId && PathNormalizer.PathComparer.Equals(x.FullPath, y.FullPath);

        public int GetHashCode((ProjectId ProjectId, string FullPath) key) =>
            HashCode.Combine(key.ProjectId, PathNormalizer.PathComparer.GetHashCode(key.FullPath));
    }

    public bool GeneratedTreesIncluded { get; private set; }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> ProjectDocuments { get; private set; }

    private readonly Dictionary<string, IReadOnlyList<string>> _excludedDocumentsByName;

    public IReadOnlyDictionary<ProjectId, IReadOnlyList<string>> ExcludedDocuments { get; }

    public IReadOnlyDictionary<string, string?> ExcludedDocumentsFingerprints { get; }

    internal async Task<WorkspaceInfo> WithGeneratedDocumentsAsync(
        IEnumerable<Project> projects, SnapshotManifest? previous = null, CancellationToken cancellationToken = default)
    {
        var documents = new Dictionary<DocumentId, DocumentVersionId>(Documents);
        var contents = new Dictionary<DocumentId, (byte[] Content, string Encoding, string LineStarts)>(DocumentContents);
        var generated = new HashSet<DocumentId>(GeneratedDocuments);
        var membership = new Dictionary<string, IReadOnlyList<string>>(ProjectDocuments, StringComparer.Ordinal);
        var claims = new Dictionary<DocumentId, string>();
        var trees = new Dictionary<SyntaxTree, (DocumentId Id, string Generator)>();
        var scopedProjects = projects.ToArray();

        if (previous != null)
        {
            var scopedNames = scopedProjects.Select(project => project.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var (project, paths) in previous.ProjectDocuments)
            {
                if (scopedNames.Contains(project) || !membership.ContainsKey(project))
                    continue;

                var carriedPaths = new List<string>();
                foreach (var path in paths)
                {
                    var id = new DocumentId(path);
                    if (!previous.GeneratorOriginDocuments.Contains(id))
                        continue;

                    AddGeneratedDocument(id, previous.DocumentVersions[id],
                        $"stored generator document '{id}' in project '{project}'");
                    carriedPaths.Add(path);
                }

                AddMembership(project, carriedPaths);
            }
        }

        foreach (var project in scopedProjects.Where(static project => project.Language == LanguageNames.CSharp))
        {
            var generatedPaths = new List<string>();
            await foreach (var entry in ReadGeneratedDocumentsAsync(project, cancellationToken))
            {
                AddGeneratedDocument(entry.Id, entry.Version, entry.Description);
                trees.Add(entry.Tree, (entry.Id, entry.Generator));
                contents.Add(entry.Id, (entry.Content, "utf-8", LineBreaks.ComputeLineStartsJson(entry.Content)));
                generatedPaths.Add(entry.Id.RelativePath);
            }

            AddMembership(project.Name, generatedPaths);
        }

        var result = (WorkspaceInfo)MemberwiseClone();
        result.Documents = documents;
        result.DocumentContents = contents;
        result.GeneratedDocuments = generated;
        result.GeneratorOriginDocuments = claims.Keys.ToHashSet();
        result.GeneratedTrees = trees;
        result._documentIdsByCompilation = new();
        result.ProjectDocuments = membership;
        result.GeneratedTreesIncluded = true;
        return result;

        void AddGeneratedDocument(DocumentId id, DocumentVersionId version, string description)
        {
            if (claims.TryGetValue(id, out var first))
                throw new InvalidOperationException($"Document ID collision at '{id}' between {first} and {description}.");
            if (documents.ContainsKey(id))
                throw new InvalidOperationException(
                    $"Document ID collision at '{id}' between source document '{id}' and {description}.");

            claims.Add(id, description);
            documents.Add(id, version);
            generated.Add(id);
        }

        void AddMembership(string project, List<string> paths)
        {
            if (paths.Count > 0)
                membership[project] = [.. membership[project].Concat(paths).Order(StringComparer.Ordinal)];
        }
    }

    internal async Task LoadCarriedGeneratedTreesAsync(IEnumerable<Project> projects, CancellationToken cancellationToken)
    {
        var contents = new Dictionary<DocumentId, (byte[] Content, string Encoding, string LineStarts)>(DocumentContents);
        var trees = new Dictionary<SyntaxTree, (DocumentId Id, string Generator)>(GeneratedTrees);

        foreach (var project in projects.Where(static project => project.Language == LanguageNames.CSharp))
        {
            // Membership is keyed by project name. When two projects share a name, their
            // generated documents share one list; scope the expected set to this project's
            // directory-derived id prefix so the other project's documents are not required here.
            var prefix = GeneratedDocumentIdentity.ProjectPrefix(project, Id.GitRoot);
            var expected = ProjectDocuments[project.Name].Select(path => new DocumentId(path))
                .Where(GeneratorOriginDocuments.Contains)
                .Where(id => prefix == null || id.RelativePath.StartsWith(prefix, StringComparison.Ordinal))
                .ToHashSet();

            await foreach (var entry in ReadGeneratedDocumentsAsync(project, cancellationToken))
            {
                if (!expected.Remove(entry.Id) || Documents[entry.Id] != entry.Version)
                    throw RequireFullGeneratedInventory(project.Name);
                trees.Add(entry.Tree, (entry.Id, entry.Generator));
                contents.Add(entry.Id, (entry.Content, "utf-8", LineBreaks.ComputeLineStartsJson(entry.Content)));
            }

            if (expected.Count > 0)
                throw RequireFullGeneratedInventory(project.Name);
        }

        DocumentContents = contents;
        GeneratedTrees = trees;
        _documentIdsByCompilation = new();

        static FullRebuildRequiredException RequireFullGeneratedInventory(string project) =>
            new([new SnapshotMismatch(MismatchKind.VersionChanged,
                $"Generated documents changed outside the generator scope in project '{project}'.", null, null)]);
    }

    private async IAsyncEnumerable<GeneratedDocumentEntry> ReadGeneratedDocumentsAsync(
        Project project, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var document in await project.GetSourceGeneratedDocumentsAsync(cancellationToken))
        {
            var (id, generator) = GeneratedDocumentIdentity.Create(project, document, Id.GitRoot);
            var description = $"generator document with hint '{document.HintName}' in project '{project.Name}' at '{document.FilePath}'";
            var text = await document.GetTextAsync(cancellationToken);
            if (!TryNormalizeSourceBytes(Encoding.UTF8.GetBytes(text.ToString()), out var normalized))
                throw new InvalidOperationException($"Cannot normalize the text of {description}.");

            var tree = await document.GetSyntaxTreeAsync(cancellationToken)
                ?? throw new InvalidOperationException($"Cannot read the syntax tree of {description}.");
            yield return new GeneratedDocumentEntry(id, DocumentVersionId.Compute(id, normalized), normalized,
                tree, generator, description);
        }
    }

    private sealed record GeneratedDocumentEntry(
        DocumentId Id, DocumentVersionId Version, byte[] Content, SyntaxTree Tree, string Generator, string Description);

    internal static string? FingerprintExcludedDocuments(IReadOnlyList<string> paths, string root)
    {
        if (paths.Count == 0) return "";
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var path in paths.OrderBy(static p => p, StringComparer.Ordinal))
            {
                var pathBytes = Encoding.UTF8.GetBytes(path);
                hash.AppendData(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(pathBytes.Length)));
                hash.AppendData(pathBytes);
                hash.AppendData(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, path))));
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal IReadOnlyList<string> GetExcludedDocuments(Project? project, string projectName)
    {
        if (project != null)
            return ExcludedDocuments.TryGetValue(project.Id, out var byId) ? byId : [];

        return _excludedDocumentsByName.TryGetValue(projectName, out var byName) ? byName : [];
    }

    private static (Dictionary<DocumentId, DocumentVersionId> Hashes, Dictionary<DocumentId, (byte[] Content, string Encoding, string LineStarts)> Contents,
        IReadOnlySet<DocumentId> GeneratedDocuments, Dictionary<string, List<string>> ProjectDocuments, Dictionary<ProjectId, List<string>> ExcludedDocuments,
        Dictionary<(ProjectId ProjectId, string FullPath), DocumentId> IntermediateDocuments)
        BuildDocumentMap(Solution solution, string gitRoot, IOutputSink sink)
    {
        var map = new Dictionary<DocumentId, DocumentVersionId>();
        var contentMap = new Dictionary<DocumentId, (byte[] Content, string Encoding, string LineStarts)>();
        var generatedDocs = new HashSet<DocumentId>();
        var projectDocuments = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var excludedDocuments = new Dictionary<ProjectId, List<string>>();
        var intermediateDocuments = new Dictionary<(ProjectId ProjectId, string FullPath), DocumentId>(
            new IntermediateDocumentKeyComparer());
        var intermediateIds = new HashSet<DocumentId>();
        var normalizedRoot = PathNormalizer.NormalizeRoot(gitRoot);

        var skipped = new List<string>();

        foreach (var project in solution.Projects)
        {
            var documentationMode = project.ParseOptions?.DocumentationMode ?? DocumentationMode.Parse;
            var intermediateDirectory = project.CompilationOutputInfo.AssemblyPath is { Length: > 0 } assemblyPath
                ? Path.GetDirectoryName(Path.GetFullPath(assemblyPath))
                : null;
            var documentPaths = new List<string>();
            var excludedPaths = new List<string>();
            foreach (var document in project.Documents)
            {
                if (document.FilePath == null) continue;

                var fullPath = Path.GetFullPath(document.FilePath);
                var intermediatePath = IntermediateRelativePath(fullPath, intermediateDirectory);
                var docId = intermediatePath != null
                    ? GeneratedDocumentIdentity.CreateIntermediate(project, intermediatePath, gitRoot)
                    : DocumentId.FromSourcePath(document.FilePath, normalizedRoot);
                var relPath = docId.RelativePath;

                // An item that MSBuild wrote into the intermediate directory is part of the compilation
                // and is indexed as a generated document. Other build output items (bin/, and obj/ outside
                // the intermediate directory) are skipped; repository-local ones are recorded as excluded.
                if (intermediatePath == null && BuildOutputPaths.IsBuildOutputPath(relPath))
                {
                    if (!PathNormalizer.IsOutsideRoot(relPath))
                        excludedPaths.Add(relPath);
                    continue;
                }

                if (intermediatePath != null ? map.ContainsKey(docId) : intermediateIds.Contains(docId))
                    throw new InvalidOperationException(
                        $"Document ID collision at '{docId}' between a source document and the MSBuild intermediate item '{fullPath}' in project '{project.Name}'.");

                var rawBytes = File.ReadAllBytes(document.FilePath);
                if (!TryNormalizeSourceBytes(rawBytes, out var normalized))
                {
                    // Not valid UTF-8/UTF-16 text (binary content, wrong encoding,
                    // truncated multi-byte sequence). Indexing the whole workspace
                    // must not die on one bad file: drop it from the document set
                    // and warn once at the end. Every downstream consumer of Documents /
                    // DocumentContents already tolerates a missing DocumentId.
                    skipped.Add(relPath);
                    continue;
                }

                var hash = DocumentVersionId.Compute(docId, normalized);
                var lineStarts = LineBreaks.ComputeLineStartsJson(normalized);

                map[docId] = hash;
                contentMap[docId] = (normalized, "utf-8", lineStarts);
                documentPaths.Add(relPath);

                if (intermediatePath != null)
                {
                    intermediateDocuments.Add((project.Id, fullPath), docId);
                    intermediateIds.Add(docId);
                    generatedDocs.Add(docId);
                }
                else if (GeneratedCode.IsGenerated(relPath, normalized, documentationMode))
                    generatedDocs.Add(docId);
            }

            if (projectDocuments.TryGetValue(project.Name, out var paths))
                paths.AddRange(documentPaths);
            else
                projectDocuments.Add(project.Name, documentPaths);
            if (excludedPaths.Count > 0)
                excludedDocuments[project.Id] = excludedPaths;
        }

        if (skipped.Count > 0)
            sink.WriteErrorLine(
                $"WARNING: Skipped {skipped.Count} document(s) that are not valid UTF-8/UTF-16 text (excluded from indexing): "
                + string.Join(", ", skipped.Take(10)) + (skipped.Count > 10 ? $", … +{skipped.Count - 10} more" : ""));

        return (map, contentMap, generatedDocs, projectDocuments, excludedDocuments, intermediateDocuments);
    }

    /// <summary>
    ///     The forward-slashed path of <paramref name="fullPath" /> inside the project's
    ///     intermediate directory, or <see langword="null" /> when the item lies outside it or
    ///     in a <c>bin/</c> or <c>obj/</c> directory below it (the redirected <c>OutputPath</c>
    ///     is <c>&lt;intermediate&gt;/bin/</c>).
    /// </summary>
    private static string? IntermediateRelativePath(string fullPath, string? intermediateDirectory)
    {
        if (intermediateDirectory == null ||
            PathNormalizer.TryGetRelativePathInside(fullPath, intermediateDirectory) is not { } relativePath ||
            relativePath == ".")
            return null;

        var forwardSlashed = PathNormalizer.ToForwardSlash(relativePath);
        return BuildOutputPaths.IsBuildOutputPath(forwardSlashed) ? null : forwardSlashed;
    }

    /// <summary>
    ///     Exposed for <see cref="WorkspaceFreshness.CheckFreshnessCheap" />, which re-hashes a
    ///     touched file without loading a full Roslyn workspace and must normalize bytes identically.
    ///     Returns <see langword="false" /> (rather than throwing) when <paramref name="rawBytes" />
    ///     is not valid UTF-8/UTF-16 text, so a file that has gone from source to binary (or to a
    ///     different encoding) since it was indexed reads as "changed", not as a crash.
    /// </summary>
    internal static bool TryNormalizeSourceBytesForFreshnessCheck(byte[] rawBytes, out byte[] normalized)
    {
        return TryNormalizeSourceBytes(rawBytes, out normalized);
    }

    /// <summary>
    ///     Normalizes raw file bytes to BOM-free UTF-8, or returns <see langword="false" /> when
    ///     the bytes aren't valid UTF-8/UTF-16 text (binary content, wrong encoding, a truncated
    ///     multi-byte sequence, etc.). Never throws on bad content — callers decide what "not
    ///     text" means for them (skip-and-warn during indexing, "stale" during a freshness check).
    /// </summary>
    private static bool TryNormalizeSourceBytes(byte[] rawBytes, out byte[] normalized)
    {
        if (rawBytes is [0xEF, 0xBB, 0xBF, ..])
        {
            var stripped = rawBytes.AsSpan(3);
            return TryDecodeAndReencode(Utf8NoBom, stripped, out normalized);
        }

        if (rawBytes is [0xFF, 0xFE, ..])
            return TryDecodeAndReencode(Utf16Le, rawBytes.AsSpan(2), out normalized);

        if (rawBytes is [0xFE, 0xFF, ..])
            return TryDecodeAndReencode(Utf16Be, rawBytes.AsSpan(2), out normalized);

        return TryDecodeAndReencode(Utf8NoBom, rawBytes, out normalized);
    }

    private static bool TryDecodeAndReencode(Encoding sourceEncoding, ReadOnlySpan<byte> bytes, out byte[] normalized)
    {
        try
        {
            var text = sourceEncoding.GetString(bytes);
            normalized = Utf8NoBom.GetBytes(text);
            return true;
        }
        catch (ArgumentException)
        {
            normalized = [];
            return false;
        }
    }

    private static string GetRelativePath(string fullPath, string normalizedRoot)
    {
        return PathNormalizer.ToGitRelativeFromNormalizedRoot(fullPath, normalizedRoot);
    }

    internal static string QuerySdkVersion(IOutputSink? output = null)
    {
        var sink = output ?? ConsoleOutputSink.Instance;
        try
        {
            var instances = MSBuildLocator.QueryVisualStudioInstances(new VisualStudioInstanceQueryOptions { DiscoveryTypes = DiscoveryType.DotNetSdk });

            return instances
                       .OrderByDescending(i => i.Version)
                       .FirstOrDefault()?.Version.ToString()
                   ?? UnknownValue;
        }
        catch (Exception ex)
        {
            sink.WriteErrorLine($"WARNING: Failed to detect MSBuild SDK version: {ex.Message}");
            return UnknownValue;
        }
    }

    private static Dictionary<string, string> BuildTargetFrameworkMap(Solution solution, string gitRoot, IOutputSink? output = null)
    {
        var sink = output ?? ConsoleOutputSink.Instance;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var project in solution.Projects)
        {
            if (project.FilePath == null || !File.Exists(project.FilePath))
            {
                map[project.Name] = UnknownValue;
                continue;
            }

            try
            {
                var tf = ProjectTargetFramework.Read(project.FilePath, gitRoot);
                map[project.Name] = tf ?? UnknownValue;
            }
            catch (Exception ex)
            {
                sink.WriteErrorLine($"WARNING: Failed to parse project file '{project.FilePath}' for TargetFramework: {ex.Message}");
                map[project.Name] = UnknownValue;
            }
        }

        return new Dictionary<string, string>(map, StringComparer.Ordinal);
    }

    private static Dictionary<string, string> BuildAssemblyNameMap(Solution solution)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var project in solution.Projects)
            map[project.Name] = project.AssemblyName;
        return map;
    }

    private static Dictionary<string, string> BuildProjectPathMap(Solution solution, string gitRoot)
    {
        var normalizedRoot = PathNormalizer.NormalizeRoot(gitRoot);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var project in solution.Projects)
        {
            if (!string.IsNullOrWhiteSpace(project.FilePath))
                map[project.Name] = GetRelativePath(project.FilePath, normalizedRoot);
        }
        return map;
    }

    private static Dictionary<string, IReadOnlyList<string>> BuildInternalsVisibleToMap(Solution solution)
    {
        var targetsByProject = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var project in solution.Projects)
        {
            HashSet<string>? targets = null;
            var parseOptions = project.ParseOptions as CSharpParseOptions;

            foreach (var document in project.Documents)
            {
                string? text = null;
                if (document.FilePath != null && File.Exists(document.FilePath))
                {
                    var rawBytes = File.ReadAllBytes(document.FilePath);
                    if (!TryNormalizeSourceBytes(rawBytes, out var normalized))
                        continue;
                    text = Encoding.UTF8.GetString(normalized);
                }
                else
                {
                    text = document.GetTextAsync().GetAwaiter().GetResult().ToString();
                }

                if (!text.Contains("InternalsVisibleTo", StringComparison.Ordinal))
                    continue;

                var tree = CSharpSyntaxTree.ParseText(text, parseOptions);
                if (tree.GetRoot() is not CompilationUnitSyntax root)
                    continue;

                foreach (var attrList in root.AttributeLists)
                {
                    if (attrList.Target is null || !string.Equals(attrList.Target.Identifier.ValueText, "assembly", StringComparison.Ordinal))
                        continue;

                    foreach (var attr in attrList.Attributes)
                    {
                        var lastName = attr.Name switch
                        {
                            SimpleNameSyntax simple => simple.Identifier.ValueText,
                            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
                            AliasQualifiedNameSyntax aliasQualified => aliasQualified.Name.Identifier.ValueText,
                            _ => null
                        };

                        if (lastName is not ("InternalsVisibleTo" or "InternalsVisibleToAttribute"))
                            continue;

                        string target = "*";
                        var firstArg = attr.ArgumentList?.Arguments.FirstOrDefault();
                        if (firstArg?.Expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
                        {
                            var raw = literal.Token.ValueText;
                            var comma = raw.IndexOf(',', StringComparison.Ordinal);
                            var simpleName = (comma >= 0 ? raw[..comma] : raw).Trim();
                            if (simpleName.Length > 0)
                                target = simpleName;
                        }

                        if (targets == null && !targetsByProject.TryGetValue(project.Name, out targets))
                        {
                            targets = new HashSet<string>(StringComparer.Ordinal);
                            targetsByProject[project.Name] = targets;
                        }

                        targets.Add(target);
                    }
                }
            }
        }

        return targetsByProject.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<string>)[.. kvp.Value.OrderBy(static t => t, StringComparer.Ordinal)],
            StringComparer.Ordinal);
    }

    private static Dictionary<string, ImmutableHashSet<string>> BuildProjectGraph(Solution solution)
    {
        var projectIdToName = solution.Projects.ToDictionary(p => p.Id, p => p.Name);

        var graph = new Dictionary<string, ImmutableHashSet<string>>(StringComparer.Ordinal);

        foreach (var project in solution.Projects)
        {
            var refs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pr in project.ProjectReferences)
                if (projectIdToName.TryGetValue(pr.ProjectId, out var name))
                    refs.Add(name);

            graph[project.Name] = refs.ToImmutableHashSet(StringComparer.Ordinal);
        }

        return graph;
    }

    /// <summary>
    ///     Per-project identity tokens for metadata references (NuGet packages,
    ///     framework assemblies). For <see cref="PortableExecutableReference" /> the
    ///     token is derived from the assembly metadata itself via
    ///     <see cref="AssemblyName.GetAssemblyName(string)" /> (name + version +
    ///     culture + public key token), so it is machine-independent and stable
    ///     across path moves; when the header cannot be read the token falls back
    ///     to file name + length + last-write time. Duplicates are removed and the
    ///     identities are sorted so the result is canonical per project.
    /// </summary>
    private static Dictionary<string, ImmutableArray<string>> BuildMetadataReferenceIdentities(Solution solution)
    {
        var map = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal);
        var tokensByPath = new Dictionary<string, string>(PathNormalizer.PathComparer);

        foreach (var project in solution.Projects)
        {
            var identities = new List<string>();
            foreach (var reference in project.MetadataReferences)
                if (reference is PortableExecutableReference pe)
                {
                    var path = pe.FilePath;
                    if (string.IsNullOrEmpty(path))
                    {
                        identities.Add(FallbackReferenceToken(path));
                    }
                    else
                    {
                        if (!tokensByPath.TryGetValue(path, out var token))
                            tokensByPath[path] = token = TryGetAssemblyIdentity(path) ?? FallbackReferenceToken(path);
                        identities.Add(token);
                    }
                }
                else
                    identities.Add(reference.Display ?? "unknown");

            map[project.Name] = [.. identities
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)];
        }

        return map;
    }

    /// <summary>
    ///     Per-project identity tokens for analyzer references. A file-backed
    ///     reference is identified by its file name and content hash, so an
    ///     analyzer upgrade that keeps the file name still changes the identity.
    ///     A file that cannot be read is recorded as <c>unreadable</c>.
    /// </summary>
    private static Dictionary<string, ImmutableArray<string>> BuildAnalyzerReferenceIdentities(Solution solution)
    {
        var map = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal);
        var tokensByPath = new Dictionary<string, string>(PathNormalizer.PathComparer);

        foreach (var project in solution.Projects)
        {
            var identities = new List<string>();
            foreach (var reference in project.AnalyzerReferences)
            {
                if (reference is AnalyzerFileReference fileReference &&
                    !string.IsNullOrEmpty(fileReference.FullPath) &&
                    File.Exists(fileReference.FullPath))
                {
                    var path = fileReference.FullPath;
                    if (!tokensByPath.TryGetValue(path, out var token))
                        tokensByPath[path] = token =
                            $"{Path.GetFileName(path)}|sha256={TryComputeFileHash(path) ?? "unreadable"}";
                    identities.Add(token);
                }
                else
                {
                    identities.Add(reference.Display ?? "unknown");
                }
            }

            map[project.Name] = [.. identities
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static x => x, StringComparer.Ordinal)];
        }

        return map;
    }

    /// <summary>
    ///     Per-project non-source documents mapped from their git-root-relative
    ///     (or <c>lurp-cache/</c>) path to the SHA-256 of their content. A file that
    ///     cannot be read is recorded as <c>unreadable</c> so a later successful read
    ///     changes the identity instead of hiding the change.
    /// </summary>
    private static Dictionary<string, IReadOnlyDictionary<string, string>> BuildTextDocumentHashes(
        Solution solution, string gitRoot, Func<Project, IEnumerable<TextDocument>> documents)
    {
        var map = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var cacheRoot = Path.GetFullPath(LurpCache.CacheRoot());

        foreach (var project in solution.Projects)
        {
            var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var document in documents(project))
            {
                if (string.IsNullOrEmpty(document.FilePath))
                    continue;

                var cacheRelative = LurpCache.TryGetCacheRelativePath(document.FilePath, cacheRoot);
                var relativePath = cacheRelative is not null
                    ? "lurp-cache/" + PathNormalizer.ToForwardSlash(cacheRelative)
                    : PathNormalizer.ToGitRelative(document.FilePath, gitRoot);
                hashes[relativePath] = TryComputeFileHash(document.FilePath) ?? "unreadable";
            }

            map[project.Name] = hashes;
        }

        return map;
    }

    private static string? TryComputeFileHash(string filePath)
    {
        try
        {
            return ComputeFileHash(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TryGetAssemblyIdentity(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            return null;

        try
        {
            // Fold a content hash into the identity so a same-version patch
            // (different bytes, unchanged assembly full name) yields a different
            // identity — otherwise it is invisible to SnapshotId and freshness.
            // The hash is content-derived and therefore deterministic, unlike
            // file mtime, preserving the "identical indexed state => identical
            // id" invariant.
            var fullName = AssemblyName.GetAssemblyName(filePath).FullName;
            return $"{fullName}|sha256={ComputeFileHash(filePath)}";
        }
        catch
        {
            return null;
        }
    }

    private static string ComputeFileHash(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string FallbackReferenceToken(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            return "unknown";

        try
        {
            var info = new FileInfo(filePath);
            return $"{info.Name}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch
        {
            return filePath;
        }
    }

    /// <summary>
    ///     Per-project fingerprint of the compilation inputs that shape which code
    ///     is compiled: optimization level, unsafe allowance, nullable context,
    ///     platform, diagnostic settings, language version, documentation mode,
    ///     and sorted preprocessor symbols. The result is a deterministic string.
    /// </summary>
    private static Dictionary<string, string> BuildCompilationOptionsFingerprints(Solution solution)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var project in solution.Projects)
        {
            var parts = new List<string>();

            var compilationOptions = project.CompilationOptions as CSharpCompilationOptions;
            if (compilationOptions != null)
            {
                parts.Add($"optimization={compilationOptions.OptimizationLevel}");
                parts.Add($"allowUnsafe={compilationOptions.AllowUnsafe}");
                parts.Add($"nullable={compilationOptions.NullableContextOptions}");
                parts.Add($"platform={compilationOptions.Platform}");
                parts.Add($"generalDiagnostic={compilationOptions.GeneralDiagnosticOption}");
                parts.Add($"warningLevel={compilationOptions.WarningLevel}");
                parts.Add($"reportSuppressed={compilationOptions.ReportSuppressedDiagnostics}");
                parts.Add($"specificDiagnostics={string.Join(",", compilationOptions.SpecificDiagnosticOptions.OrderBy(kvp => kvp.Key, StringComparer.Ordinal).Select(kvp => $"{kvp.Key}:{kvp.Value}"))}");
            }

            var parseOptions = project.ParseOptions as CSharpParseOptions;
            if (parseOptions != null)
            {
                parts.Add($"langVersion={parseOptions.LanguageVersion}");
                parts.Add($"documentationMode={parseOptions.DocumentationMode}");
                parts.Add($"defines={string.Join(",", parseOptions.PreprocessorSymbolNames.OrderBy(x => x, StringComparer.Ordinal))}");
            }

            map[project.Name] = string.Join("|", parts);
        }

        return map;
    }
}
