using System.Diagnostics.CodeAnalysis;

namespace Lurp.Storage;

internal static class SearchKinds
{
    internal static IReadOnlyList<string> Values { get; } = [.. DeadCandidateLiveness.CandidateKinds, BoundaryNodeInfo.Kind];

    internal static string Text { get; } = string.Join(", ", Values);

    internal static bool TryParse(string? input, [NotNullWhen(true)] out string? canonical)
    {
        canonical = Values.FirstOrDefault(value => string.Equals(input, value, StringComparison.OrdinalIgnoreCase));
        return canonical != null;
    }
}
