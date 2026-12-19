using Lurp.Mcp;
using Lurp.Workspace;
using System.Text.Json;

namespace Lurp.Handlers;

internal static class GetSymbolHandler
{
    internal const int DefaultContextLines = 3;

    internal static readonly string[] ViewNames = ["metadata", "signature", "body", "declaration", "containing-type", "surrounding"];
    internal static readonly string[] ExplicitSourceViews = [.. ViewNames.Where(static name => name is "signature" or "body" or "declaration" or "surrounding")];
    internal static readonly string[] McpViewNames = ["summary", "source", .. ExplicitSourceViews];
    public static void Run(string[] args, IOutputSink output)
    {
        var symbolArg = HandlerBootstrap.RequireFlag(args, FlagCatalog.Symbol, "get-symbol");
        var viewArg = HandlerBootstrap.RequireFlag(args, FlagCatalog.View, "get-symbol",
            "  Valid values: metadata, signature, body, declaration, containing-type, surrounding");

        var contextLinesArg = HandlerBootstrap.GetArgValue(args, "--context-lines=");
        var includeGenerated = args.Contains("--include-generated");

        HandlerBootstrap.WithStore(args, HandlerBootstrap.GetArgValue(args, "--snapshot="), (store, snapshotId) =>
        {
            var view = ResolveViewSelection(viewArg!, contextLinesArg);
            symbolArg = HandlerBootstrap.ResolveSymbolArg(store, symbolArg!, snapshotId, includeGenerated);

            // Resolved once for every view: the raw-source views carry freshness on
            // stderr plus the exit code only, while the metadata view additionally
            // embeds the block in its JSON payload.
            var freshness = HandlerBootstrap.ResolveFreshness(args, store, snapshotId, output);
            WriteRequestedView(store, view, symbolArg!, snapshotId, viewArg!, includeGenerated, freshness, output);
        }, output);
    }

    internal static ViewSelection ResolveViewSelection(string viewArg, string? contextLinesArg)
    {
        var contextLines = HandlerBootstrap.ParseNonNegativeIntArg(contextLinesArg, "--context-lines=") ?? DefaultContextLines;
        if (contextLines > McpLimits.MaxContextLines)
            HandlerBootstrap.Fail($"ERROR: --context-lines must be <= {McpLimits.MaxContextLines}.");
        var selection = TrySelectView(viewArg, contextLines);
        if (selection != null)
            return selection;

        HandlerBootstrap.Fail($"ERROR: Unknown view kind '{viewArg}'." + Environment.NewLine +
                              "  Valid values: metadata, signature, body, declaration, containing-type, surrounding");
        return new ViewSelection(ViewKind.Declaration, false, false, false, 3);
    }

    internal static ViewSelection? TrySelectView(string viewArg, int contextLines) => viewArg.ToLowerInvariant() switch
    {
        "metadata" => new ViewSelection(ViewKind.Declaration, true, false, false, DefaultContextLines),
        "signature" => new ViewSelection(ViewKind.Signature, false, false, false, DefaultContextLines),
        "body" => new ViewSelection(ViewKind.Body, false, false, false, DefaultContextLines),
        "declaration" => new ViewSelection(ViewKind.Declaration, false, false, false, DefaultContextLines),
        "containing-type" => new ViewSelection(ViewKind.Declaration, false, true, false, DefaultContextLines),
        "surrounding" => new ViewSelection(ViewKind.Declaration, false, false, true, contextLines),
        _ => null
    };

    private static void WriteRequestedView(IDeclarationStore store, ViewSelection view, string symbolArg, string snapshotId, string viewArg, bool includeGenerated, FreshnessStamp freshness, IOutputSink output)
    {
        if (view.IsMetadataView)
            WriteMetadataView(store, symbolArg, snapshotId, freshness, output);
        else if (view.IsContainingType)
            WriteContainingTypeView(store, symbolArg, snapshotId, includeGenerated, output);
        else if (view.IsSurrounding)
            WriteSurroundingView(store, symbolArg, snapshotId, view.ContextLines, includeGenerated, output);
        else
            WriteSourceView(store, symbolArg, snapshotId, view.ViewKind, viewArg, includeGenerated, output);
    }

    private static void WriteMetadataView(IDeclarationStore store, string symbolArg, string snapshotId, FreshnessStamp freshness, IOutputSink output)
    {
        var info = store.GetSymbolInfo(symbolArg, snapshotId);
        if (info == null) HandlerBootstrap.Fail($"ERROR: Symbol '{symbolArg}' not found in snapshot '{snapshotId}'.");

        var locations = store.GetDeclarationLocations(symbolArg, snapshotId, includeGenerated: true);

        var payload = SurfacePayloads.SymbolMetadata(info!, locations, snapshotId, freshness);
        var json = JsonSerializer.Serialize(payload, HandlerBootstrap.IndentedJson);

        output.WriteLine(json);
    }

    private static void WriteContainingTypeView(IDeclarationStore store, string symbolArg, string snapshotId, bool includeGenerated, IOutputSink output)
    {
        var source = store.GetContainingTypeSource(symbolArg, snapshotId, includeGenerated);
        if (source == null) HandlerBootstrap.Fail($"ERROR: Containing type source not found for symbol '{symbolArg}'.");
        output.Write(source);
    }

    private static void WriteSurroundingView(IDeclarationStore store, string symbolArg, string snapshotId, int contextLines, bool includeGenerated, IOutputSink output)
    {
        var source = store.GetSurroundingLines(symbolArg, snapshotId, contextLines, includeGenerated);
        if (source == null) HandlerBootstrap.Fail($"ERROR: Surrounding lines not found for symbol '{symbolArg}'.");
        output.Write(source);
    }

    private static void WriteSourceView(IDeclarationStore store, string symbolArg, string snapshotId, ViewKind viewKind, string viewArg, bool includeGenerated, IOutputSink output)
    {
        var source = store.GetSymbolSource(symbolArg, snapshotId, viewKind, includeGenerated);
        if (source == null) HandlerBootstrap.Fail($"ERROR: Source not found for symbol '{symbolArg}' with view '{viewArg}'.");
        output.Write(source);
    }

    internal sealed record ViewSelection(ViewKind ViewKind, bool IsMetadataView, bool IsContainingType, bool IsSurrounding, int ContextLines);
}