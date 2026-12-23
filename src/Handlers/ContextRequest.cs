using Lurp.Mcp;
using Lurp.Workspace;

namespace Lurp.Handlers;

internal sealed record ContextBinding(
    string? ResolvedSymbolId);

internal sealed record ContextRequest(
    string? Symbol,
    string? File,
    int? Line,
    ContextIntent Intent,
    int? ContentBudget,
    int MaxHops,
    string? Scope,
    IReadOnlyList<string> AffectedProjects,
    bool IncludeGenerated,
    bool CompletenessDetail)
{
    internal const int DefaultMaxHops = 3;
    internal const int DefaultBudget = 24_000;

    // A type anchor's callee/caller tiers scale with member fan-out, so a capsule
    // for a type routinely needs more room than a method anchor's. This default
    // only applies when the caller omits --content-budget=; an explicit budget is always
    // honored as-is.
    internal const int DefaultTypeAnchorBudget = 40_000;

    internal static (ContextRequest? Request, RequestError? Error) Parse(
        string? symbol,
        string? file,
        string? line,
        string? intent,
        string? contentBudget,
        string? maxHops,
        string? scope,
        string[]? affectedProjects,
        bool includeGenerated,
        bool completenessDetail)
    {
        var normalizedFile = HandlerBootstrap.NormalizeDocumentPath(file);
        var hasSymbol = !string.IsNullOrEmpty(symbol);
        var hasFileArg = !string.IsNullOrEmpty(normalizedFile);
        var hasLineArg = !string.IsNullOrEmpty(line);

        // D86: check half-pair first, then missing anchor, then both anchors.
        if (hasFileArg != hasLineArg)
            return (null, new RequestError(
                RequestErrorKind.HalfPair,
                FlagCatalog.File,
                SecondaryParameter: FlagCatalog.Line));

        if (!hasSymbol && !hasFileArg)
            return (null, new RequestError(
                RequestErrorKind.NoAnchor,
                FlagCatalog.Symbol,
                SecondaryParameter: FlagCatalog.File,
                TertiaryParameter: FlagCatalog.Line));

        if (hasSymbol && hasFileArg)
            return (null, new RequestError(
                RequestErrorKind.BothAnchors,
                FlagCatalog.Symbol,
                SecondaryParameter: FlagCatalog.File,
                TertiaryParameter: FlagCatalog.Line));

        var intentText = intent ?? "inspect";
        if (!ContextHandler.TryParseIntent(intentText, out var parsedIntent))
            return (null, new RequestError(
                RequestErrorKind.NotOneOf,
                FlagCatalog.Intent,
                Value: intentText,
                Allowed: FlagCatalog.Intent.AllowedValues));

        int? parsedBudget = null;
        if (!string.IsNullOrEmpty(contentBudget))
        {
            if (!RequestError.TryParsePositiveInt(contentBudget, DefaultBudget, FlagCatalog.ContentBudget, out var b, out var budgetError))
                return (null, budgetError);
            if (b > McpLimits.MaxPayloadBytes)
                return (null, new RequestError(RequestErrorKind.AboveMaximum, FlagCatalog.ContentBudget, Maximum: McpLimits.MaxPayloadBytes));
            parsedBudget = b;
        }

        if (!RequestError.TryParsePositiveInt(maxHops, DefaultMaxHops, FlagCatalog.MaxHops, out var parsedMaxHops, out var hopsError))
            return (null, hopsError);

        int? parsedLine = null;
        if (hasFileArg)
        {
            if (!RequestError.TryParsePositiveInt(line, 1, FlagCatalog.Line, out var ln, out var lineError))
                return (null, lineError);
            parsedLine = ln;
        }

        if (scope != null && string.IsNullOrEmpty(GraphQueryEngine.NormalizeScope(scope)))
            return (null, new RequestError(RequestErrorKind.EmptyPath, FlagCatalog.Scope));

        var projects = affectedProjects is { Length: > 0 }
            ? affectedProjects.Where(static v => !string.IsNullOrWhiteSpace(v)).ToArray()
            : [];

        return (new ContextRequest(
            symbol,
            normalizedFile,
            parsedLine,
            parsedIntent,
            parsedBudget,
            parsedMaxHops,
            scope,
            projects,
            includeGenerated,
            completenessDetail), null);
    }

    internal (ContextBinding? Binding, RequestError? Error) Bind(SqliteIndexStore store, string snapshotId)
    {
        if (!string.IsNullOrEmpty(File) && !store.DocumentExists(File, snapshotId))
            return (null, new RequestError(
                RequestErrorKind.DocumentNotFound,
                FlagCatalog.File,
                Message: DocumentMessages.NotFound(File, snapshotId)));

        string? resolvedSymbol = null;
        if (!string.IsNullOrEmpty(Symbol))
            resolvedSymbol = HandlerBootstrap.ResolveSymbolArg(store, Symbol, snapshotId, IncludeGenerated);

        return (new ContextBinding(resolvedSymbol), null);
    }
}
