using System.Globalization;
using System.Text.Json;
using Lurp.Workspace;

namespace Lurp.Handlers;

internal static class AnnotationHandler
{
    internal const int DefaultLimit = 100;

    public static void RunAnnotate(string[] args, IOutputSink output)
    {
        var symbolArg = HandlerBootstrap.RequireFlag(args, FlagCatalog.Symbol, "annotate");
        var kindArg = HandlerBootstrap.RequireFlag(args, FlagCatalog.AnnotationKind, "annotate");
        var valueArg = HandlerBootstrap.RequireFlag(args, FlagCatalog.Value, "annotate");

        HandlerBootstrap.WithWritableStore(args, HandlerBootstrap.GetArgValue(args, "--snapshot="), (store, snapshotId) =>
        {
            var resolvedSymbol = HandlerBootstrap.ResolveSymbolArg(store, symbolArg!, snapshotId, includeGenerated: true);
            var annotationId = store.SaveUserAnnotation(snapshotId, resolvedSymbol, kindArg!, valueArg!);

            output.WriteLine(JsonSerializer.Serialize(new
            {
                status = "ok",
                snapshot_id = snapshotId,
                symbol_id = resolvedSymbol,
                kind = kindArg,
                value = valueArg,
                annotation_id = annotationId
            }, HandlerBootstrap.IndentedJson));
        }, output);
    }

    public static void RunRetractAnnotation(string[] args, IOutputSink output)
    {
        var rawId = HandlerBootstrap.RequireFlag(args, FlagCatalog.AnnotationId, "retract-annotation");
        if (!long.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var annotationId) || annotationId < 1)
            HandlerBootstrap.Fail("ERROR: --annotation-id must be a positive integer.");

        HandlerBootstrap.WithWritableStore(args, HandlerBootstrap.GetArgValue(args, "--snapshot="), (store, snapshotId) =>
        {
            bool deleted;
            try
            {
                deleted = store.TryRetractAnnotation(snapshotId, annotationId);
            }
            catch (ArgumentException ex)
            {
                HandlerBootstrap.Fail($"ERROR: {ex.Message}");
                return;
            }

            if (!deleted)
                HandlerBootstrap.Fail($"ERROR: annotation_id {annotationId} not found in snapshot '{snapshotId}'.");

            output.WriteLine(JsonSerializer.Serialize(new
            {
                status = "ok",
                snapshot_id = snapshotId,
                annotation_id = annotationId,
                retracted = true
            }, HandlerBootstrap.IndentedJson));
        }, output);
    }

    public static void RunGetAnnotations(string[] args, IOutputSink output)
    {
        var symbolArg = HandlerBootstrap.GetArgValue(args, "--symbol=");
        var documentArg = HandlerBootstrap.NormalizeDocumentPath(HandlerBootstrap.GetArgValue(args, "--document="));
        var kindArg = HandlerBootstrap.GetArgValue(args, "--kind=");
        var cursorArg = HandlerBootstrap.GetArgValue(args, "--cursor=");
        var outputMode = HandlerBootstrap.ParseOutputMode(args);

        if (!string.IsNullOrEmpty(symbolArg) && !string.IsNullOrEmpty(documentArg))
            HandlerBootstrap.Fail("ERROR: --symbol and --document are mutually exclusive; provide one or neither.");

        var hasSymbol = !string.IsNullOrEmpty(symbolArg);
        var hasDocument = !string.IsNullOrEmpty(documentArg);
        var kindFilter = string.IsNullOrEmpty(kindArg) ? null : kindArg;

        var limit = HandlerBootstrap.ParsePositiveIntArg(args, "--limit=", DefaultLimit);

        HandlerBootstrap.WithStore(args, HandlerBootstrap.GetArgValue(args, "--snapshot="), (store, snapshotId) =>
        {
            string? resolvedSymbol = null;
            string? normalizedDocument = null;

            if (hasSymbol)
            {
                resolvedSymbol = HandlerBootstrap.ResolveSymbolArg(store, symbolArg!, snapshotId, includeGenerated: true);
            }
            else if (hasDocument)
            {
                normalizedDocument = documentArg;
                // Distinguish "no annotations here" from "no such document"
                var docs = store.GetDocumentVersionIdsByPath(snapshotId);
                if (!docs.ContainsKey(normalizedDocument!))
                    HandlerBootstrap.Fail($"ERROR: {DocumentMessages.NotFound(normalizedDocument!, snapshotId)}");
            }

            var cursor = HandlerBootstrap.DecodeCursor(cursorArg, AnnotationCursor.TryDecode);

            AnnotationPage page;
            try
            {
                page = store.GetAnnotationsPage(snapshotId, resolvedSymbol, normalizedDocument, kindFilter, limit, cursor);
            }
            catch (ArgumentException ex)
            {
                HandlerBootstrap.Fail($"ERROR: {ex.Message}");
                return;
            }

            var freshness = HandlerBootstrap.ResolveFreshness(args, store, snapshotId, output);

            var annotations = page.Items.Select(SurfacePayloads.AnnotationRow).ToList();

            var pageEnvelope = PageEnvelope.Keyset(annotations.Count, page.TotalCount, page.NextCursor,
                page.NextCursor is null ? null : PageEnds.Limit, cursor?.Consumed ?? 0);

            var meta = new
            {
                snapshot_id = snapshotId,
                symbol_id = resolvedSymbol,
                document = normalizedDocument,
                kind = kindFilter,
                page = pageEnvelope,
                freshness = FreshnessJson.Cheap(freshness)
            };

            CliOutputWriter.Write(outputMode, output, () =>
            {
                foreach (var a in annotations)
                    output.WriteLine($"{a.kind,-24} {a.symbol_id}  {a.value}  doc={a.document_path ?? "<null>"}");
                output.WriteLine($"-- {annotations.Count}/{page.TotalCount} annotation(s){(page.NextCursor != null ? "; more available (--cursor)" : "")}");
            },
            () => new { snapshot_id = snapshotId, symbol_id = resolvedSymbol, document = normalizedDocument, kind = kindFilter, annotations, page = pageEnvelope, freshness = FreshnessJson.Cheap(freshness) },
            () => meta,
            CliOutputWriter.JsonlItemTypes["get-annotations"],
            annotations);
        }, output);
    }
}
