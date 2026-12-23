namespace Lurp.Workspace;

internal sealed class RecordedBuildInputs
{
    private readonly IReadOnlyDictionary<string, string> _stored;
    private readonly HashSet<string> _extraExtensions;
    private readonly List<Func<string, bool>> _globs;

    public RecordedBuildInputs(IReadOnlyDictionary<string, string> stored, string normalizedRoot)
    {
        _stored = stored;
        _extraExtensions = WorkspaceBuildInputs.ExtraInputExtensions(stored.Keys);
        _globs = stored.Keys.Where(BuildInputGlob.IsKey)
            .Select(key => BuildInputGlob.CompileKey(key, normalizedRoot)).ToList();
    }

    public bool IsSnapshotInput(string fullPath)
    {
        var extension = Path.GetExtension(fullPath);
        return extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
               (extension.Length > 0 && _extraExtensions.Contains(extension)) ||
               _globs.Any(matches => matches(fullPath));
    }

    public static bool IsPrecheckOnlyInput(string fullPath)
    {
        var extension = Path.GetExtension(fullPath);
        return extension.Equals(".razor", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".cshtml", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".resx", StringComparison.OrdinalIgnoreCase);
    }

    public bool TryGetHash(string relativePath, out string hash) => _stored.TryGetValue(relativePath, out hash!);
}
