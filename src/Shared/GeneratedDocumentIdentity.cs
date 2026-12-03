using Microsoft.CodeAnalysis;
using DocumentId = Lurp.Workspace.DocumentId;

namespace Lurp.Shared;

internal static class GeneratedDocumentIdentity
{
    /// <summary>
    ///     The generator segment of a compile item that an MSBuild target wrote into the
    ///     project's intermediate directory (for example <c>AssemblyInfo.cs</c>, gRPC output
    ///     or Aspire project metadata).
    /// </summary>
    internal const string MsBuildIntermediateGenerator = "msbuild/obj";

    private const string GeneratedSegment = "~generated/";

    /// <summary>
    ///     Whether <paramref name="relativePath" /> is a generated document id. Such a path
    ///     names no file in the repository, so a check that reads documents from disk skips it.
    /// </summary>
    internal static bool IsGeneratedPath(string relativePath) =>
        relativePath.StartsWith(GeneratedSegment, StringComparison.Ordinal) ||
        relativePath.Contains("/" + GeneratedSegment, StringComparison.Ordinal);

    /// <summary>
    ///     The document-id prefix shared by every generated document of a project. Project
    ///     membership is stored by project name, so projects that share a name can only be
    ///     told apart by this directory-derived prefix.
    /// </summary>
    internal static string? ProjectPrefix(Project project, string gitRoot)
    {
        var projectDirectory = Path.GetDirectoryName(project.FilePath);
        if (string.IsNullOrEmpty(projectDirectory))
            return null;

        var relativeDirectory = PathNormalizer.ToGitRelative(projectDirectory, gitRoot);
        var prefix = relativeDirectory == "." ? "" : relativeDirectory + "/";
        return $"{prefix}{GeneratedSegment}{project.Name}/";
    }

    /// <summary>
    ///     The id of an MSBuild-written compile item:
    ///     <c>&lt;project dir&gt;/~generated/&lt;project&gt;/msbuild/obj/&lt;path in the intermediate directory&gt;</c>.
    ///     The id does not hold the intermediate directory, so it is the same on every machine.
    /// </summary>
    internal static DocumentId CreateIntermediate(Project project, string intermediateRelativePath, string gitRoot)
    {
        var prefix = ProjectPrefix(project, gitRoot) ?? throw new InvalidOperationException(
            $"Cannot locate the project directory for intermediate item '{intermediateRelativePath}' in project '{project.Name}'.");
        return new DocumentId(
            $"{prefix}{MsBuildIntermediateGenerator}/{PathNormalizer.ToForwardSlash(intermediateRelativePath)}");
    }

    internal static (DocumentId Id, string Generator) Create(
        Project project, SourceGeneratedDocument document, string gitRoot)
    {
        var hint = PathNormalizer.ToForwardSlash(document.HintName);
        var path = PathNormalizer.ToForwardSlash(document.FilePath ?? "");
        var suffix = "/" + hint;
        var segments = path.EndsWith(suffix, StringComparison.Ordinal)
            ? path[..^suffix.Length].Split('/', StringSplitOptions.RemoveEmptyEntries)
            : [];

        if (segments.Length < 2)
            throw new InvalidOperationException(
                $"Cannot identify the generator for hint '{document.HintName}' in project '{project.Name}'.");

        var prefix = ProjectPrefix(project, gitRoot) ?? throw new InvalidOperationException(
            $"Cannot locate the project directory for hint '{document.HintName}' in project '{project.Name}'.");
        var generator = segments[^2] + "/" + segments[^1];
        return (new DocumentId($"{prefix}{generator}/{hint}"), generator);
    }
}
