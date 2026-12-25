namespace Lurp.Shared;

internal static class TextLines
{
    internal static List<string> SplitLines(string text)
    {
        var parts = text.Split('\n');
        var count = parts.Length;
        if (count > 1 && text.EndsWith('\n'))
            count--;
        var result = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var line = parts[i];
            if (line.EndsWith('\r'))
                line = line[..^1];
            result.Add(line);
        }
        return result;
    }
}
