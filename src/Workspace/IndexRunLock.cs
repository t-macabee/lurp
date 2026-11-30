using System.Security.Cryptography;
using System.Text;

namespace Lurp.Workspace;

/// <summary>
/// Provides file-based locking for Lurp index runs, preventing concurrent indexing of the same
/// solution or database across both CLI and MCP entry points. Solution locks use the user cache.
/// Database locks are stored beside the database.
/// Lock files stay on disk after a run; only the open handle is the lock.
/// </summary>
internal static class IndexRunLock
{
    /// <summary>
    /// Normalize a path key for locking: resolve links, junctions, and substituted
    /// drives to their final on-disk path, then apply Windows case-folding.
    /// Two spellings of one path must hash to one lock file, or two runs can
    /// write the same database concurrently.
    /// </summary>
    public static string NormalizeKey(string fullPath) => PathIdentity.CanonicalKey(fullPath);

    /// <summary>
    /// Try to acquire a lock for the given key. Returns a FileStream if successful,
    /// or null if another process holds the lock. The returned stream should be disposed
    /// to release the lock. The lock file stays on disk after release; only the open
    /// handle is the lock.
    /// </summary>
    public static FileStream? TryAcquire(string key) => TryAcquirePath(GetLockFilePath(key));

    public static FileStream? TryAcquireDatabase(string databasePath) =>
        TryAcquirePath(GetDatabaseLockFilePath(databasePath));

    private static FileStream? TryAcquirePath(string lockPath)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
            }
            catch (IOException ex) when (IsLockConflict(ex))
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            throw new IOException($"Could not acquire index lock '{lockPath}': {ex.Message}", ex);
        }
    }

    private static bool IsLockConflict(IOException ex) => OperatingSystem.IsWindows()
        ? ex.HResult == unchecked((int)0x80070020) || ex.HResult == unchecked((int)0x80070021)
        : (OperatingSystem.IsLinux() && ex.HResult == 11) || (OperatingSystem.IsMacOS() && ex.HResult == 35);

    /// <summary>
    /// Compute the lock file path for a given key (for testing).
    /// </summary>
    public static string GetLockFilePath(string key)
    {
        var lockDir = Path.Combine(LurpCache.CacheRoot(), "locks");
        var lockName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(lockDir, lockName);
    }

    public static string GetDatabaseLockFilePath(string databasePath) =>
        PathIdentity.Canonicalize(databasePath) + ".lock";
}
