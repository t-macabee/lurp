using System.ComponentModel;
using Lurp.Workspace;
using ModelContextProtocol;

namespace Lurp.Mcp;

/// <summary>
///     Upper bounds for tool parameters that feed traversal or response size.
///     A caller that asks for more gets <c>InvalidParams</c> instead of a request
///     whose latency and memory are set by the client.
/// </summary>
internal static class McpLimits
{
    [Description("First-page groups on `lurp_impact`")]
    public const int MaxImpactGroups = ImpactPaging.MaxFirstPageGroups;

    /// <remarks>
    ///     The same cap bounds CLI <c>--output=json</c> and <c>--output=jsonl</c> pages of
    ///     <c>impact</c>, <c>context --tier=</c> and <c>dead-candidates</c>.
    /// </remarks>
    [Description("UTF-8 bytes of `content[0].text` on a `lurp_impact` page, a `lurp_context` tier page, a `lurp_dead_candidates` page and a `lurp_query` page")]
    public const int MaxPageBytes = PageByteCap.MaxBytes;

    [Description("`limit` and `tier_limit` on every tool except `lurp_dead_candidates`; `max_documents`, `max_mismatches` and the length of `documents` on `lurp_status`")]
    public const int MaxLimit = 500;

    [Description("`limit` on `lurp_dead_candidates`")]
    public const int MaxDeadCandidatesLimit = DeadCandidateLiveness.MaxPageSize;

    [Description("`max_depth` on `lurp_impact`")]
    public const int MaxMaxDepth = 20;

    [Description("`max_hops` on `lurp_context`")]
    public const int MaxMaxHops = 20;

    [Description("`snippet_tokens` on `lurp_search`")]
    public const int MaxSnippetTokens = 2_000;

    [Description("`symbols` entries on `lurp_get_symbol`")]
    public const int MaxSymbols = 50;

    /// <remarks>
    ///     Bounds the manifest parts only. The JSON appears in both <c>content[0].text</c>
    ///     and <c>structuredContent</c>, and client size limits apply to both copies.
    ///     MCP clients cut larger results without counting them (Claude Code: 4 × its
    ///     25,000-token limit, in characters).
    /// </remarks>
    [Description("`max_bytes` on `lurp_status` (UTF-8 bytes)")]
    public const int MaxStatusBytes = 400_000;

    [Description("`max_bytes` on every read tool except `lurp_status`, and `content_budget` on `lurp_context` (UTF-8 bytes)")]
    public const int MaxPayloadBytes = 400_000;

    [Description("Default `max_bytes` on every read tool except `lurp_status` (UTF-8 bytes)")]
    public const int DefaultPayloadBytes = PageByteCap.MaxBytes;

    [Description("`context_lines` on `lurp_get_source`, `lurp_get_symbol` and CLI `--context-lines=`")]
    public const int MaxContextLines = 475;

    internal const string MaxBytesDescription = "Ceiling in UTF-8 bytes for the compact JSON payload: default 40000, at most 400000. Paged and source tools fill to it; a reply that cannot fit fails naming the actual and allowed bytes.";

    public static int ResolvePayloadBudget(int? maxBytes) =>
        RequirePositiveAtMost(maxBytes, DefaultPayloadBytes, MaxPayloadBytes, "max_bytes");

    /// <summary>
    ///     Uses the default when no value is supplied and validates the resolved value
    ///     against the inclusive range from 1 to <paramref name="max" />.
    /// </summary>
    public static int RequirePositiveAtMost(int? value, int defaultValue, int max, string name)
    {
        var resolved = value ?? defaultValue;
        if (resolved < 1)
            throw new McpProtocolException($"{name} must be a positive integer.", McpErrorCode.InvalidParams);

        RequireAtMost(resolved, max, name);
        return resolved;
    }

    public static int? RequireOptionalPositiveAtMost(int? value, int max, string name)
    {
        if (value == null)
            return null;
        if (value.Value < 1)
            throw new McpProtocolException($"{name} must be a positive integer.", McpErrorCode.InvalidParams);

        RequireAtMost(value, max, name);
        return value;
    }

    /// <summary>
    ///     Rejects a value above <paramref name="max" /> with the MCP invalid-params
    ///     code. Null and below-maximum values pass through untouched.
    /// </summary>
    public static void RequireAtMost(int? value, int max, string name)
    {
        if (value.HasValue && value.Value > max)
            throw new McpProtocolException($"{name} must be <= {max}.", McpErrorCode.InvalidParams);
    }
}
