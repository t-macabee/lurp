namespace Lurp.Storage;

/// <summary>
///     Single owner of the user-facing schema mismatch and unreadable database texts (without the CLI <c>ERROR: </c> prefix).
/// </summary>
internal static class SchemaVersionMessages
{
    public static string Older(string dbPath, int actualVersion, int expectedVersion) =>
        $"Index database at {dbPath} uses schema v{actualVersion}; this Lurp needs v{expectedVersion}. Run 'lurp --mode=index' to update it.";

    public static string Newer(string dbPath, int actualVersion, int expectedVersion) =>
        $"Index database at {dbPath} uses schema v{actualVersion}, newer than this Lurp (v{expectedVersion}). Update Lurp.";

    public static string Unreadable(string dbPath, string reason) =>
        $"Index database at {dbPath} is not readable ({reason}). Delete {dbPath} and run 'lurp --mode=index' to rebuild it.";
}
