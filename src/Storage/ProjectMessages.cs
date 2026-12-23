namespace Lurp.Shared;

internal static class ProjectMessages
{
    public static string NotFound(string project, string snapshotId) =>
        $"Project '{project}' not found in snapshot '{snapshotId}'.";
}
