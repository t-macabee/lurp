using System.Text.Json;
using Lurp.Storage;
using Lurp.Workspace;
using System.Text.RegularExpressions;

namespace Lurp.Tests;

public sealed class ModelViewStampTests
{
    private const string SiteUrl = "https://t-macabee.github.io/lurp/";

    public static TheoryData<string> PageFiles()
    {
        var data = new TheoryData<string>();
        foreach (var page in ReadPages())
            data.Add(page.File);
        return data;
    }

    [Fact]
    public void PageList_MatchesThePagesInDocs()
    {
        var root = TestRepoRoot.Find();
        var listed = ReadPages().Select(static page => page.File).ToArray();
        var onDisk = Directory.GetFiles(Path.Combine(root, "docs"), "MODEL_VIEW*.html")
            .Select(static path => Path.GetFileName(path))
            .Order(StringComparer.Ordinal);

        Assert.Equal(listed.Order(StringComparer.Ordinal), onDisk);
        Assert.Equal("MODEL_VIEW.html", listed[0]);
        Assert.Matches(@"(?m)^## \[What the model sees\]\(" + Regex.Escape(SiteUrl + listed[0]) + @"\)\r?$",
            File.ReadAllText(Path.Combine(root, "README.md")));
    }

    [Theory]
    [MemberData(nameof(PageFiles))]
    public void ReadmeLine_MatchesThePageStamps(string file)
    {
        var page = ReadPage(file);
        var line = ReadmeLine(file);
        var footer = Regex.Match(page, """(?s)<footer class="chart-footer">(?<value>.*?)</footer>""").Groups["value"].Value;

        AssertStamp(file, "tool version", line, @"\bLurp (?<value>\d+\.\d+\.\d+) index",
            page, @"<b>tool</b> (?<value>\d+\.\d+\.\d+)</span>");
        AssertStamp(file, "source commit", line, @" at `(?<value>[0-9a-f]+)`", footer, @"at commit <code>(?<value>[0-9a-f]+)</code>");
        AssertStamp(file, "project count", line, @"\b(?<value>\d+) projects\)", page, @"<b>projects</b> (?<value>\d+)</span>");
        Assert.DoesNotContain("with uncommitted source changes", footer, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(PageFiles))]
    public void PageMeta_HasCurrentSchemaAndExtractorVersions(string file)
    {
        var page = ReadPage(file);
        Assert.Contains($"<span><b>schema</b> v{MigrationRunner.LatestVersion}</span>", page, StringComparison.Ordinal);
        foreach (var extractor in ExtractorRegistry.All)
        {
            var name = System.Net.WebUtility.HtmlEncode(extractor.Name);
            var version = System.Net.WebUtility.HtmlEncode(extractor.Version);
            Assert.Contains($"<span><b>{name}</b> {version}</span>", page, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(PageFiles))]
    public void PageSwitcher_LinksEveryListedPage(string file)
    {
        var nav = Regex.Match(ReadPage(file), """<nav class="view-switch"[^>]*>(?<value>.*?)</nav>""").Groups["value"].Value;
        var links = Regex.Matches(nav, """<a href="(?<file>[^"]+)"(?<current> aria-current="page")?>(?<label>[^<]+)</a>""")
            .Select(static link => (link.Groups["file"].Value, link.Groups["label"].Value, link.Groups["current"].Success));
        var expected = ReadPages().Select(page => (page.File, page.Label, page.File == file));

        Assert.Equal(expected, links);
    }

    private static string ReadPage(string file) =>
        File.ReadAllText(Path.Combine(TestRepoRoot.Find(), "docs", file));

    private static string ReadmeLine(string file)
    {
        var readme = File.ReadAllText(Path.Combine(TestRepoRoot.Find(), "README.md"));
        var section = Regex.Match(readme, @"(?ms)^## \[What the model sees\]\([^\r\n]+\)\r?\n(?<value>.*?)(?=^## )").Groups["value"].Value;
        var line = Regex.Match(section, @"(?m)^- \[[^\]]+\]\(" + Regex.Escape(SiteUrl + file) + @"\)(?<value>[^\r\n]+)").Groups["value"].Value;
        Assert.True(line.Length > 0, $"README has no '- [<label>]({SiteUrl}{file})' line under 'What the model sees'.");
        return line;
    }

    private static (string File, string Label)[] ReadPages()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(TestRepoRoot.Find(), "scripts/model-view/pages.json")));
        return json.RootElement.GetProperty("pages").EnumerateArray()
            .Select(static page => (page.GetProperty("file").GetString()!, page.GetProperty("label").GetString()!))
            .ToArray();
    }

    private static void AssertStamp(string file, string name, string readme, string readmePattern, string page, string pagePattern)
    {
        var expected = Regex.Match(readme, readmePattern).Groups["value"].Value;
        var actual = Regex.Match(page, pagePattern).Groups["value"].Value;

        Assert.True(expected.Length > 0 && expected == actual,
            $"{file} {name}. README: '{expected}'. Page: '{actual}'.");
    }
}
