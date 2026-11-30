using Microsoft.CodeAnalysis;
using DocumentId = Lurp.Workspace.DocumentId;

namespace Lurp.Shared;

internal static class GeneratedDocumentIdentity
{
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
        return $"{prefix}~generated/{project.Name}/";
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

        var projectDirectory = Path.GetDirectoryName(project.FilePath);
        if (string.IsNullOrEmpty(projectDirectory))
            throw new InvalidOperationException(
                $"Cannot locate the project directory for hint '{document.HintName}' in project '{project.Name}'.");

        var prefix = ProjectPrefix(project, gitRoot)!;
        var generator = segments[^2] + "/" + segments[^1];
        return (new DocumentId($"{prefix}{generator}/{hint}"), generator);
    }
}
