namespace Lurp.Workspace;

public readonly record struct DocumentId
{
    public DocumentId(string relativePath)
    {
        RelativePath = PathNormalizer.ToForwardSlash(relativePath ?? "");
    }

    public string RelativePath { get; }

    internal static DocumentId FromSourcePath(string path, string normalizedRoot) =>
        new(Path.IsPathRooted(path) ? PathNormalizer.ToGitRelativeFromNormalizedRoot(path, normalizedRoot) : path);

    public override string ToString()
    {
        return RelativePath;
    }
}
