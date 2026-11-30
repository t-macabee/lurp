using System.Text.RegularExpressions;

namespace Lib;

public sealed record SharedPayload(string Value);

public static partial class LibRegex
{
    [GeneratedRegex("c+")]
    public static partial Regex Match();
}
