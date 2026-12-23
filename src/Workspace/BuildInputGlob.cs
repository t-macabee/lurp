using System.Text;
using System.Text.RegularExpressions;

namespace Lurp.Workspace;

internal sealed record BuildInputGlob(string Include, IReadOnlyList<string> Excludes)
{
    private const string KeyPrefix = "input-pattern:";
    private const char Separator = '|';

    public static BuildInputGlob Create(string projectDirectory, string include, IEnumerable<string> excludes) =>
        new(Absolute(projectDirectory, include),
            excludes.Select(exclude => Absolute(projectDirectory, exclude))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());

    public static bool IsKey(string key) => key.StartsWith(KeyPrefix, StringComparison.Ordinal);

    public string ToKey(string normalizedRoot) =>
        KeyPrefix + string.Join(Separator, Excludes.Prepend(Include)
            .Select(pattern => PathNormalizer.ToGitRelativeFromNormalizedRoot(pattern, normalizedRoot)));

    public static Func<string, bool> CompileKey(string key, string normalizedRoot)
    {
        var patterns = key[KeyPrefix.Length..].Split(Separator)
            .Select(pattern => ToRegex(Absolute(normalizedRoot, pattern))).ToArray();
        return fullPath =>
        {
            var path = PathNormalizer.ToForwardSlash(fullPath);
            return patterns[0].IsMatch(path) && !patterns.Skip(1).Any(exclude => exclude.IsMatch(path));
        };
    }

    private static string Absolute(string directory, string pattern) =>
        PathNormalizer.ToForwardSlash(Path.GetFullPath(PathNormalizer.ToForwardSlash(pattern.Trim()), directory));

    private static Regex ToRegex(string pattern)
    {
        var expression = new StringBuilder("^");
        var segments = pattern.Split('/');
        for (var index = 0; index < segments.Length; index++)
        {
            var isLast = index == segments.Length - 1;
            if (segments[index] == "**")
            {
                expression.Append(isLast ? ".*" : "(?:[^/]+/)*");
                continue;
            }

            var segment = isLast && segments[index] == "*.*" ? "*" : segments[index];
            expression.Append(Regex.Escape(segment).Replace("\\*", "[^/]*").Replace("\\?", "[^/]"));
            if (!isLast)
                expression.Append('/');
        }

        return new Regex(expression.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
