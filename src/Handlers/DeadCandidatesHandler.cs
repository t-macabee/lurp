using Lurp.Workspace;

namespace Lurp.Handlers;

internal static class DeadCandidatesHandler
{
    public static void Run(string[] args, IOutputSink output)
    {
        var projectArg = HandlerBootstrap.GetArgValue(args, "--project=");
        var documentArg = HandlerBootstrap.NormalizeDocumentPath(HandlerBootstrap.GetArgValue(args, "--document="));
        var kindArg = HandlerBootstrap.GetArgValue(args, "--kind=");
        var statusArg = HandlerBootstrap.GetArgValue(args, "--status=");
        var cursorArg = HandlerBootstrap.GetArgValue(args, "--cursor=");
        var includePublic = args.Contains("--include-public");
        var includeGenerated = args.Contains("--include-generated");
        var includeTests = args.Contains("--include-tests");
        var outputMode = HandlerBootstrap.ParseOutputMode(args);

        if (!string.IsNullOrEmpty(kindArg) && !DeadCandidateLiveness.IsCandidateKind(kindArg))
            HandlerBootstrap.Fail($"ERROR: --kind must be one of: {DeadCandidateLiveness.CandidateKindsText} (case-insensitive). Got '{kindArg}'.");

        string? statusFilter = null;
        if (!string.IsNullOrEmpty(statusArg) && !DeadCandidateStatus.TryGetCanonical(statusArg, out statusFilter))
            HandlerBootstrap.Fail($"ERROR: --status must be one of: {DeadCandidateStatus.AllText} (case-insensitive). Got '{statusArg}'.");

        var limit = HandlerBootstrap.ParsePositiveIntArg(args, "--limit=", DeadCandidateLiveness.DefaultPageSize);
        if (limit > DeadCandidateLiveness.MaxPageSize)
            HandlerBootstrap.Fail($"ERROR: --limit must be <= {DeadCandidateLiveness.MaxPageSize}.");

        var projectFilter = string.IsNullOrEmpty(projectArg) ? null : projectArg;
        var documentFilter = string.IsNullOrEmpty(documentArg) ? null : documentArg;
        var kindFilter = string.IsNullOrEmpty(kindArg) ? null : kindArg;

        HandlerBootstrap.WithStore(args, HandlerBootstrap.GetArgValue(args, "--snapshot="), (store, snapshotId) =>
        {
            var cursor = HandlerBootstrap.DecodeCursor(cursorArg, DeadCandidateCursor.TryDecode);

            DeadCandidatePage page;
            try
            {
                page = store.GetDeadCandidatesPage(snapshotId, projectFilter, documentFilter, kindFilter, includePublic, includeGenerated, includeTests, limit, cursor, statusFilter);
            }
            catch (ArgumentException ex)
            {
                HandlerBootstrap.Fail($"ERROR: {ex.Message}");
                return;
            }

            var freshness = HandlerBootstrap.ResolveFreshness(args, store, snapshotId, output);
            var filters = DeadCandidatePayload.Filters(projectFilter, documentFilter, kindFilter, includePublic, includeGenerated, includeTests, statusFilter);
            var freshnessJson = FreshnessJson.Cheap(freshness);
            var itemType = CliOutputWriter.JsonlItemTypes["dead-candidates"];
            page = DeadCandidatePayload.Fit(page, candidate => CliOutputWriter.MeasureBytes(outputMode,
                () => DeadCandidatePayload.Envelope(candidate, filters, snapshotId, freshnessJson),
                () => DeadCandidatePayload.Meta(candidate, filters, snapshotId, freshnessJson),
                itemType,
                outputMode == OutputMode.Jsonl ? DeadCandidatePayload.Candidates(candidate) : []));

            CliOutputWriter.Write(outputMode, output, () =>
            {
                foreach (var e in page.Candidates)
                {
                    var line = e.Locations.FirstOrDefault()?.StartLine;
                    var loc = e.DocumentPath == null ? "<no-doc>" : line is { } l ? $"{e.DocumentPath}:{l}" : e.DocumentPath;
                    output.WriteLine($"{e.Kind,-12} {e.Accessibility ?? "unknown",-18} {e.Fqn ?? e.SymbolId}  {loc}  {e.Reason}  {e.Status}");
                }
                output.WriteLine($"-- {page.Candidates.Count}/{page.DeadCount + page.UncertainCount + page.UnresolvedCount} dead candidate(s) shown (proved:{page.DeadCount} uncertain:{page.UncertainCount} unresolved:{page.UnresolvedCount} total candidates:{page.CandidateCount}){(page.NextCursor != null ? "; more available (--cursor)" : "")}");
            },
            () => DeadCandidatePayload.Envelope(page, filters, snapshotId, freshnessJson),
            () => DeadCandidatePayload.Meta(page, filters, snapshotId, freshnessJson),
            itemType,
            outputMode == OutputMode.Jsonl ? DeadCandidatePayload.Candidates(page) : []);
        }, output);
    }
}
