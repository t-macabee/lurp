using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace ExtractorGate.App;

internal static partial class GeneratedInputs
{
    internal static BinderOptions? ReadOptions(IConfiguration configuration) => configuration.Get<BinderOptions>();

    [GeneratedRegex("a+")]
    internal static partial Regex SampleRegex();
}

internal sealed class BinderOptions
{
    public string? Name { get; set; }
}
