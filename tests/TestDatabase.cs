using Lurp.Workspace;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

internal static class TestDatabase
{
    /// <summary>Opens a non-pooled connection to the database at <paramref name="path" />.</summary>
    internal static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        return connection;
    }

    /// <summary>Opens a non-pooled, read-only connection to the database at <paramref name="path" />.</summary>
    internal static SqliteConnection OpenReadOnly(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        return connection;
    }

    /// <summary>Clears the connection pools, then deletes <paramref name="path" /> and its <c>-wal</c> and <c>-shm</c> files.</summary>
    internal static void Delete(string path)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(path)) TestFiles.DeleteFile(path);
        if (File.Exists(path + "-wal")) TestFiles.DeleteFile(path + "-wal");
        if (File.Exists(path + "-shm")) TestFiles.DeleteFile(path + "-shm");
    }

    /// <summary>Clears the connection pools, then deletes <paramref name="directory" /> and its content. A locked file throws.</summary>
    internal static void DeleteDirectory(string directory)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) TestFiles.DeleteDirectory(directory);
    }

    /// <summary>Clears the connection pools, then deletes the product cache directory of the solution at <paramref name="solutionPath" />. A locked file throws.</summary>
    internal static void DeleteSolutionCache(string solutionPath)
    {
        DeleteDirectory(LurpCache.ResolveSolutionCacheDir(solutionPath));
    }
}
