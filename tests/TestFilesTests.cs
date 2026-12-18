using System.Collections.Immutable;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Data.Sqlite;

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

    [SkippableFact]
    public void DeleteFile_DisposedPooledConnection_Deletes()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux guard test.");
        var dir = NewDirectory();
        try
        {
            var path = Path.Combine(dir, "index.db");
            using (var connection = new SqliteConnection($"Data Source={path}"))
            using (var command = connection.CreateCommand())
            {
                connection.Open();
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

    [Fact]
    public async Task RawDeletesAreBanned()
    {
        var root = FindRepositoryRoot();
        var assetsPath = Path.Combine(root, "tests", "obj", "project.assets.json");
        using var assets = JsonDocument.Parse(File.ReadAllText(assetsPath));
        var packageFolder = assets.RootElement.GetProperty("packageFolders").EnumerateObject().First().Name;
        var library = assets.RootElement.GetProperty("libraries").EnumerateObject()
            .Single(p => p.Name.StartsWith("Microsoft.CodeAnalysis.BannedApiAnalyzers/", StringComparison.Ordinal));
        var libraryPath = library.Value.GetProperty("path").GetString()!;
        const string analyzerPrefix = "analyzers/dotnet/cs/";
        var analyzerPaths = library.Value.GetProperty("files").EnumerateArray()
            .Select(f => f.GetString()!)
            .Where(f => f.StartsWith(analyzerPrefix, StringComparison.Ordinal) && f.EndsWith(".dll", StringComparison.Ordinal))
            .Where(f => f[analyzerPrefix.Length..].IndexOf('/') < 0)
            .Select(f => Path.Combine(packageFolder, libraryPath, f))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        var analyzers = analyzerPaths
            .SelectMany(p => new AnalyzerFileReference(p, new AnalyzerLoader()).GetAnalyzers(LanguageNames.CSharp))
            .ToImmutableArray();
        Assert.NotEmpty(analyzers);

        var source = """
            using System.IO;

            namespace Lurp.Tests
            {
                internal static class TestFiles
                {
                    internal static void DeleteFile(string path) { }
                }
            }

            public class Probe
            {
                public static void M1(string p) => File.Delete(p);
                public static void M2(string p) => Directory.Delete(p);
                public static void M3(string p) => Directory.Delete(p, true);
                public static void M4(string p) => new FileInfo(p).Delete();
                public static void M5(string p) => new DirectoryInfo(p).Delete();
                public static void M6(string p) => new DirectoryInfo(p).Delete(true);
                public static void M7(string p) => Lurp.Tests.TestFiles.DeleteFile(p);
            }
            """;

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => MetadataReference.CreateFromFile(p))
            .ToList();
        var compilation = CSharpCompilation.Create(
            "BanProbe",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var banned = new BannedSymbolsText(Path.Combine(root, "tests", "BannedSymbols.txt"));
        var analyzerOptions = new AnalyzerOptions(ImmutableArray.Create<AdditionalText>(banned));
        var diagnostics = await compilation
            .WithAnalyzers(analyzers, analyzerOptions)
            .GetAnalyzerDiagnosticsAsync();
        var reported = diagnostics.Where(d => d.Id == "RS0030").ToList();

        Assert.Equal(6, reported.Count);
        var lines = reported
            .Select(d => d.Location.GetLineSpan().StartLinePosition.Line + 1)
            .OrderBy(l => l)
            .ToList();
        Assert.Equal([13, 14, 15, 16, 17, 18], lines);
    }

    [SkippableFact]
    public void DeleteFile_RecreatedAfterMappedDelete_Deletes()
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
            TestFiles.DeleteWhileOpen(path);
            File.WriteAllText(path, "new");

            TestFiles.DeleteFile(path);
            Assert.False(File.Exists(path));
        }
        finally
        {
            TestDatabase.DeleteDirectory(dir);
        }
    }

    [SkippableFact]
    public void DeleteDirectory_DeletedButMappedFileInside_Throws()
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
            TestFiles.DeleteWhileOpen(path);

            var ex = Assert.Throws<IOException>(() => TestFiles.DeleteDirectory(dir));
            Assert.Contains(dir, ex.Message, StringComparison.Ordinal);
            Assert.True(Directory.Exists(dir));
        }
        finally
        {
            TestDatabase.DeleteDirectory(dir);
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tests", "BannedSymbols.txt")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class AnalyzerLoader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath)
        {
        }

        public Assembly LoadFromPath(string fullPath) => Assembly.LoadFrom(fullPath);
    }

    private sealed class BannedSymbolsText : AdditionalText
    {
        private readonly string _path;
        private readonly SourceText _text;

        public BannedSymbolsText(string path)
        {
            _path = path;
            _text = SourceText.From(File.ReadAllText(path));
        }

        public override string Path => _path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => _text;
    }
}
