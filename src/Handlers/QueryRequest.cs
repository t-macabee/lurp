using Lurp.Storage;

namespace Lurp.Handlers;

internal sealed record QueryBinding(string ResolvedSymbolId);

internal sealed record QueryRequest(
    string? Symbol,
    string? File,
    int? Line,
    bool IncludeGenerated)
{
    internal static (QueryRequest? Request, RequestError? Error) Parse(
        string? symbol,
        string? file,
        string? line,
        bool includeGenerated)
    {
        var normalizedFile = HandlerBootstrap.NormalizeDocumentPath(file);
        var hasSymbol = !string.IsNullOrEmpty(symbol);
        var hasFileArg = !string.IsNullOrEmpty(normalizedFile);
        var hasLineArg = !string.IsNullOrEmpty(line);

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

        int? parsedLine = null;
        if (hasFileArg)
        {
            if (!RequestError.TryParsePositiveInt(line, 1, FlagCatalog.Line, out var parsed, out var lineError))
                return (null, lineError);
            parsedLine = parsed;
        }

        return (new QueryRequest(symbol, normalizedFile, parsedLine, includeGenerated), null);
    }

    internal (QueryBinding? Binding, RequestError? Error) Bind(SqliteIndexStore store, string snapshotId)
    {
        if (!string.IsNullOrEmpty(Symbol))
            return (new QueryBinding(HandlerBootstrap.ResolveSymbolArg(store, Symbol, snapshotId, IncludeGenerated)), null);

        var resolved = store.NavigateToLocation(File!, Line!.Value, snapshotId, IncludeGenerated)?.SymbolId;
        if (string.IsNullOrEmpty(resolved))
            return (null, new RequestError(
                RequestErrorKind.NoSymbolAtLocation,
                FlagCatalog.File,
                File: File,
                Line: Line));

        return (new QueryBinding(resolved), null);
    }
}
