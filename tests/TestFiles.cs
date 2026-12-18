using System.Diagnostics.CodeAnalysis;

namespace Lurp.Tests;

[SuppressMessage("MicrosoftCodeAnalysisBannedApiAnalyzers", "RS0030", Justification = "TestFiles is the guarded delete choke point.")]
internal static class TestFiles
{
    internal static void DeleteFile(string path)
    {
        Guard(path, directory: false);
        File.Delete(path);
    }

    internal static void DeleteDirectory(string path, bool recursive = true)
    {
        Guard(path, directory: true);
        Directory.Delete(path, recursive);
    }

    internal static void DeleteWhileOpen(string path)
    {
        File.Delete(path);
    }

    private static void Guard(string target, bool directory)
    {
        if (!OperatingSystem.IsLinux())
            return;

        var resolvedTarget = ResolvePath(Path.GetFullPath(target));
        var held = new List<(string Path, string Kind)>();

        foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            try
            {
                var link = new FileInfo(entry).LinkTarget;
                if (string.IsNullOrEmpty(link))
                    continue;
                if (Matches(resolvedTarget, ResolvePath(link), directory))
                    held.Add((link, "file descriptor"));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        foreach (var line in File.ReadLines("/proc/self/maps"))
        {
            var path = ExtractMapsPath(line);
            if (path == null)
                continue;
            if (Matches(resolvedTarget, ResolvePath(path), directory))
                held.Add((path, "memory mapping"));
        }

        if (held.Count > 0)
        {
            var details = string.Join("; ", held.Select(h => $"{h.Path} ({h.Kind})"));
            throw new IOException($"Cannot delete '{target}': still held open by this process: {details}");
        }
    }

    private static bool Matches(string target, string held, bool directory)
    {
        if (!directory)
            return string.Equals(target, held, StringComparison.Ordinal);
        var prefix = target.EndsWith(Path.DirectorySeparatorChar) ? target : target + Path.DirectorySeparatorChar;
        return string.Equals(target, held, StringComparison.Ordinal) || held.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static string ResolvePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)!;
        var parts = fullPath[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        foreach (var part in parts)
        {
            var next = Path.Combine(current, part);
            try
            {
                var info = new FileInfo(next);
                if (info.LinkTarget != null)
                {
                    var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved != null)
                    {
                        current = ResolvePath(resolved.FullName);
                        continue;
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            current = next;
        }
        return current;
    }

    private static string? ExtractMapsPath(string line)
    {
        var index = 0;
        for (var field = 0; field < 5; field++)
        {
            while (index < line.Length && char.IsWhiteSpace(line[index]))
                index++;
            while (index < line.Length && !char.IsWhiteSpace(line[index]))
                index++;
        }
        while (index < line.Length && char.IsWhiteSpace(line[index]))
            index++;
        if (index >= line.Length)
            return null;
        var path = line[index..].Trim();
        if (!path.StartsWith(Path.DirectorySeparatorChar))
            return null;
        const string deleted = " (deleted)";
        if (path.EndsWith(deleted, StringComparison.Ordinal))
            path = path[..^deleted.Length];
        return path;
    }
}
