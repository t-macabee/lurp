namespace Lurp.Workspace;

internal enum ContextAssemblyMode
{
    Full,
    Briefing,
    Selected
}

public readonly record struct ContextSectionSet(
    bool Contracts,
    bool DirectCallees,
    bool DirectCallers,
    bool RegisteredImplementations,
    bool RelevantTests,
    bool SurroundingSource,
    bool Paths)
{
    public static ContextSectionSet All => new(true, true, true, true, true, true, true);

    public bool IsAll =>
        Contracts && DirectCallees && DirectCallers && RegisteredImplementations && RelevantTests && SurroundingSource && Paths;

    public bool IncludesMapped(string name) => name switch
    {
        "contracts" => Contracts,
        "direct_callees" => DirectCallees,
        "direct_callers" => DirectCallers,
        "registered_implementations" => RegisteredImplementations,
        "surrounding_source" => SurroundingSource,
        _ => false
    };
}

internal static class ContextSections
{
    public const string Vocabulary =
        "contracts, direct_callees, direct_callers, registered_implementations, relevant_tests, surrounding_source, paths or all";

    public static bool TryParse(string list, out ContextSectionSet set, out string? badValue)
    {
        set = default;
        badValue = null;

        var parts = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        bool contracts = false, callees = false, callers = false, registered = false, tests = false, surrounding = false, paths = false;
        foreach (var part in parts)
        {
            switch (part.ToLowerInvariant())
            {
                case "contracts":
                    contracts = true;
                    break;
                case "direct_callees":
                    callees = true;
                    break;
                case "direct_callers":
                    callers = true;
                    break;
                case "registered_implementations":
                    registered = true;
                    break;
                case "relevant_tests":
                    tests = true;
                    break;
                case "surrounding_source":
                    surrounding = true;
                    break;
                case "paths":
                    paths = true;
                    break;
                case "all":
                    contracts = true;
                    callees = true;
                    callers = true;
                    registered = true;
                    tests = true;
                    surrounding = true;
                    paths = true;
                    break;
                default:
                    badValue = part;
                    return false;
            }
        }

        set = new ContextSectionSet(contracts, callees, callers, registered, tests, surrounding, paths);
        return true;
    }
}
