namespace Lurp.Workspace;

public readonly record struct DocumentId
{
    public DocumentId(string relativePath)
    {
        RelativePath = PathNormalizer.ToForwardSlash(relativePath ?? "");
    }

    public string RelativePath { get; }

    public override string ToString()
    {
        return RelativePath;
    }
}
