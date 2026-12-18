using System.IO.MemoryMappedFiles;

namespace Lurp.Tests;

public sealed class TestFilesTests
{
    private static string NewDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lurp-testfiles-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [SkippableFact]
    public void DeleteFile_OpenSqliteConnection_Throws()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux guard test.");
        var dir = NewDirectory();
        try
        {
            var path = Path.Combine(dir, "index.db");
            using (var connection = TestDatabase.Open(path))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "CREATE TABLE t (x INTEGER);";
                command.ExecuteNonQuery();
            }

            using var open = TestDatabase.Open(path);
            var ex = Assert.Throws<IOException>(() => TestFiles.DeleteFile(path));
            Assert.Contains(path, ex.Message, StringComparison.Ordinal);
            Assert.True(File.Exists(path));
        }
        finally
        {
            TestDatabase.DeleteDirectory(dir);
        }
    }

    [SkippableFact]
    public void DeleteFile_ClosedConnection_Deletes()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux guard test.");
        var dir = NewDirectory();
        try
        {
            var path = Path.Combine(dir, "index.db");
            using (var connection = TestDatabase.Open(path))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "CREATE TABLE t (x INTEGER);";
                command.ExecuteNonQuery();
            }

            TestFiles.DeleteFile(path);
            Assert.False(File.Exists(path));
        }
        finally
        {
            TestDatabase.DeleteDirectory(dir);
        }
    }

    [SkippableFact]
    public void DeleteDirectory_OpenFileInside_Throws()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux guard test.");
        var dir = NewDirectory();
        try
        {
            var sub = Path.Combine(dir, "sub");
            Directory.CreateDirectory(sub);
            var path = Path.Combine(sub, "x.txt");
            using var stream = File.Create(path);
            var ex = Assert.Throws<IOException>(() => TestFiles.DeleteDirectory(dir));
            Assert.Contains(path, ex.Message, StringComparison.Ordinal);
            Assert.True(Directory.Exists(dir));
        }
        finally
        {
            TestDatabase.DeleteDirectory(dir);
        }
    }

    [SkippableFact]
    public void DeleteDirectory_SiblingPrefixHeld_Deletes()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux guard test.");
        var parent = NewDirectory();
        try
        {
            var target = Path.Combine(parent, "b");
            var sibling = Path.Combine(parent, "b-old");
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(sibling);
            var held = Path.Combine(sibling, "x.txt");
            using var stream = File.Create(held);

            TestFiles.DeleteDirectory(target);
            Assert.False(Directory.Exists(target));
        }
        finally
        {
            TestDatabase.DeleteDirectory(parent);
        }
    }

    [SkippableFact]
    public void DeleteFile_MappedFile_Throws()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux guard test.");
        var dir = NewDirectory();
        try
        {
            var path = Path.Combine(dir, "mapped.bin");
            File.WriteAllText(path, "data");
            var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            using var map = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
            using var view = map.CreateViewAccessor(0, 4);
            stream.Dispose();

            var ex = Assert.Throws<IOException>(() => TestFiles.DeleteFile(path));
            Assert.Contains("mapping", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TestDatabase.DeleteDirectory(dir);
        }
    }

    [SkippableFact]
    public void DeleteFile_WalModeShmHeld_Throws()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux guard test.");
        var dir = NewDirectory();
        try
        {
            var path = Path.Combine(dir, "index.db");
            using var connection = TestDatabase.Open(path);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE t (x INTEGER); INSERT INTO t VALUES (1);";
                command.ExecuteNonQuery();
            }

            var ex = Assert.Throws<IOException>(() => TestDatabase.Delete(path));
            Assert.True(ex.Message.Contains(path, StringComparison.Ordinal) ||
                        ex.Message.Contains(path + "-shm", StringComparison.Ordinal));
        }
        finally
        {
            TestDatabase.DeleteDirectory(dir);
        }
    }

    [SkippableFact]
    public void DeleteFile_ThroughSymlinkedFolder_Throws()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux guard test.");
        var root = NewDirectory();
        try
        {
            var real = Path.Combine(root, "real");
            var link = Path.Combine(root, "link");
            Directory.CreateDirectory(real);
            Directory.CreateSymbolicLink(link, real);
            var path = Path.Combine(real, "x.txt");
            using var stream = File.Create(path);

            Assert.Throws<IOException>(() => TestFiles.DeleteFile(Path.Combine(link, "x.txt")));
        }
        finally
        {
            TestDatabase.DeleteDirectory(root);
        }
    }

    [SkippableFact]
    public void DeleteWhileOpen_OpenFile_Deletes()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux guard test.");
        var dir = NewDirectory();
        try
        {
            var path = Path.Combine(dir, "x.txt");
            using var stream = File.Create(path);
            TestFiles.DeleteWhileOpen(path);
            Assert.False(File.Exists(path));
        }
        finally
        {
            TestDatabase.DeleteDirectory(dir);
        }
    }
}
