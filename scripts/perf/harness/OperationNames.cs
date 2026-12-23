namespace Lurp.PerfHarness;

internal static class OperationNames
{
    public const string FullIndex = "full_index";
    public const string NoopIncremental = "noop_incremental";
    public const string IncrementalOneFile = "incremental_1_file";
    public const string IncrementalTwentyFiles = "incremental_20_files";
    public const string Search = "search";
    public const string Grep = "grep";
    public const string SymbolMetadata = "symbol_metadata";
    public const string Outline = "outline";
    public const string Navigate = "navigate";
    public const string GetSymbol = "get_symbol";
    public const string GetAnnotationsDocument = "get_annotations.document";
    public const string GrepIgnoreCase = "grep.ignore_case";
    public const string Diff = "diff";
    public const string FreshnessAutoUntouched = "symbol_metadata.freshness_auto_untouched";
    public const string FreshnessHashUntouched = "symbol_metadata.freshness_hash_untouched";
    public const string DeadCandidates = "dead_candidates";
    public const string McpStatusDefault = "mcp_status.default";
    public const string McpStatusFull = "mcp_status.full";
    public const string FreshnessAutoTouched = "symbol_metadata.freshness_auto_touched";
    public const string FreshnessHashTouched = "symbol_metadata.freshness_hash_touched";
    public const string FreshnessAutoNewFile = "symbol_metadata.freshness_auto_new_file";

    public static readonly string[] RequiredOperations =
    [
        FullIndex, NoopIncremental, Search, Grep, SymbolMetadata, DeadCandidates
    ];

    public static readonly string[] Directions = ["upstream", "downstream"];
    public static readonly int[] Depths = [3, 6];
    public static readonly string[] MiddleReads =
    [
        Search, Grep, SymbolMetadata, Outline, Navigate, GetSymbol, GetAnnotationsDocument, GrepIgnoreCase
    ];

    public static string Impact(string direction, int depth, string role) => $"impact.{direction}.d{depth}.{role}";
    public static string ContextDefault(string role) => $"context.default.{role}";
    public static string ContextMaxHops6(string role) => $"context.maxhops6.{role}";

    public static IReadOnlyList<string> All()
    {
        var names = new List<string> { FullIndex, NoopIncremental, IncrementalOneFile, IncrementalTwentyFiles };
        foreach (var role in Session.AnchorRoles)
        {
            foreach (var direction in Directions)
                foreach (var depth in Depths)
                    names.Add(Impact(direction, depth, role));
            names.Add(ContextDefault(role));
            names.Add(ContextMaxHops6(role));
        }

        names.AddRange(MiddleReads);
        names.Add(Diff);
        names.Add(FreshnessAutoUntouched);
        names.Add(FreshnessHashUntouched);
        names.Add(DeadCandidates);
        names.Add(McpStatusDefault);
        names.Add(McpStatusFull);
        names.Add(FreshnessAutoTouched);
        names.Add(FreshnessHashTouched);
        names.Add(FreshnessAutoNewFile);
        return names;
    }
}
