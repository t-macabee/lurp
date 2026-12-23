using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Mcp;
using Lurp.Workspace;

namespace Lurp.Handlers;

internal static class QueryHandler
{
    public static void Run(string[] args, IOutputSink output)
    {
        var (request, outputMode) = Parse(args);

        HandlerBootstrap.WithStore(args, HandlerBootstrap.GetArgValue(args, "--snapshot="), (store, snapshotId) =>
        {
            Execute(args, request, outputMode, store, snapshotId, output);
        }, output);
    }

    internal static void Run(string[] args, SqliteIndexStore store, IOutputSink output)
    {
        var (request, outputMode) = Parse(args);

        HandlerBootstrap.WithStore(store, HandlerBootstrap.GetArgValue(args, "--snapshot="), (store, snapshotId) =>
        {
            Execute(args, request, outputMode, store, snapshotId, output);
        }, output);
    }

    private static (QueryRequest Request, OutputMode OutputMode) Parse(string[] args)
    {
        var (request, parseError) = QueryRequest.Parse(
            HandlerBootstrap.GetArgValue(args, "--symbol="),
            HandlerBootstrap.NormalizeDocumentPath(HandlerBootstrap.GetArgValue(args, "--file=")),
            HandlerBootstrap.GetArgValue(args, "--line="),
            HandlerBootstrap.GetArgValue(args, "--direction="),
            HandlerBootstrap.GetArgValue(args, "--relations="),
            HandlerBootstrap.GetArgValue(args, "--dispatch="),
            HandlerBootstrap.GetArgValue(args, "--projects="),
            args.Contains("--exclude-tests"),
            HandlerBootstrap.GetArgValue(args, "--name-contains="),
            HandlerBootstrap.GetArgValue(args, "--scope="),
            HandlerBootstrap.GetArgValue(args, "--group-by="),
            HandlerBootstrap.GetArgValue(args, "--evidence="),
            HandlerBootstrap.GetArgValue(args, "--evidence-name-contains="),
            HandlerBootstrap.GetArgValue(args, "--limit="),
            HandlerBootstrap.GetArgValue(args, "--cursor="),
            args.Contains("--include-generated"));
        if (parseError != null)
            HandlerBootstrap.Fail(parseError.FormatCli());
        if (request!.Limit > McpLimits.MaxLimit)
            HandlerBootstrap.Fail($"ERROR: --limit must be <= {McpLimits.MaxLimit}.");

        return (request, HandlerBootstrap.ParseOutputMode(args));
    }

    private static void Execute(string[] args, QueryRequest request, OutputMode outputMode,
        SqliteIndexStore store, string snapshotId, IOutputSink output)
    {
        var snapshot = store.LoadSnapshotMetadata(snapshotId);
        var (binding, bindError) = request.Bind(store, snapshotId, snapshot);
        if (bindError != null)
            HandlerBootstrap.Fail(bindError.FormatCli());

        var freshness = FreshnessJson.Cheap(HandlerBootstrap.ResolveFreshness(args, store, snapshotId, output, snapshot));
        QueryResponse response;
        try
        {
            response = BuildResponse(store, snapshotId, snapshot, request, binding!, freshness,
                candidate => CliOutputWriter.MeasureBytes(outputMode, () => candidate, () => BuildJsonlMeta(candidate),
                    CliOutputWriter.JsonlItemTypes["query"], PageItems(candidate)),
                PageByteCap.MaxBytes, pinned: false, CancellationToken.None);
        }
        catch (QueryCursorMismatchException ex)
        {
            HandlerBootstrap.Fail(QueryRequest.CursorError(ex).FormatCli());
            return;
        }

        CliOutputWriter.Write(outputMode, output,
            () => WriteSummary(response, output),
            () => response,
            () => BuildJsonlMeta(response),
            CliOutputWriter.JsonlItemTypes["query"],
            PageItems(response));
    }

    internal static QueryResponse BuildResponse(
        SqliteIndexStore store,
        string snapshotId,
        SnapshotRow? snapshot,
        QueryRequest request,
        QueryBinding binding,
        object freshness,
        Func<QueryResponse, int> measureBytes,
        int budget,
        bool pinned,
        CancellationToken token)
    {
        var engine = new GraphQueryEngine(store, store, snapshotId, request.IncludeGenerated, store, snapshot);
        var relations = new HashSet<string>(request.Relations, StringComparer.Ordinal);
        var anchor = engine.DescribeAnchor(binding.ResolvedSymbolId, token);

        QueryResponse response;
        if (request.Direction == null)
        {
            var facets = engine.ComputeFacets(binding.ResolvedSymbolId, relations, request.IncludeDirect, request.IncludePolymorphic, token);
            var counts = engine.ComputeCounts(binding.ResolvedSymbolId, facets.Excluded, token);
            response = new QueryResponse(snapshotId, freshness,
                pinned ? true : null, anchor, facets.Facets, counts.Unresolved, counts.Unmodeled, facets.Scan,
                null, null, null, null, PageEnvelope.Keyset(0, null, null, null));
        }
        else
        {
            var directions = request.Direction switch
            {
                QueryDirections.Both => new[] { ImpactDirection.Upstream, ImpactDirection.Downstream },
                QueryDirections.Outgoing => new[] { ImpactDirection.Downstream },
                _ => new[] { ImpactDirection.Upstream }
            };
            var selection = engine.Select(binding.ResolvedSymbolId, directions,
                relations, request.IncludeDirect, request.IncludePolymorphic,
                new GraphQueryEngine.QueryNodeFilter(binding.ProjectAssemblies, request.ExcludeTests, request.NameContains, request.Scope),
                request.GroupBy, token);
            var counts = engine.ComputeCounts(binding.ResolvedSymbolId, selection.Excluded, token);
            var pageRequest = new QueryPageRequest(snapshotId, binding.Fingerprint, anchor, freshness,
                counts.Unresolved, counts.Unmodeled, request.Limit, request.GroupBy,
                request.Evidence, request.EvidenceNameContains);
            var evidence = request.Evidence == QueryEvidenceLevels.None
                ? null
                : new QueryEvidence(store, snapshotId, request.IncludeGenerated, request.Evidence);
            response = QueryPaging.BuildPage(selection, pageRequest, binding.Cursor, evidence, measureBytes, budget, token);
            if (pinned)
                response = response with { pinned = true };
        }

        return response;
    }

    private static IEnumerable<object> PageItems(QueryResponse response)
    {
        if (response.groups != null)
            return response.groups;
        return response.rows ?? Array.Empty<QueryRow>();
    }

    private static void WriteSummary(QueryResponse response, IOutputSink output)
    {
        var anchor = response.anchor;
        output.WriteLine($"query {anchor.fqn ?? anchor.symbol_id}");
        output.WriteLine($"  {anchor.kind} {(anchor.project == null ? "(external)" : $"in {anchor.project}")}, {anchor.line_count} line(s) in {anchor.spans.Count} span(s)");
        foreach (var span in anchor.spans)
            output.WriteLine($"  {span.document}:{span.start_line}-{span.end_line}");
        if (response.facets != null)
        {
            foreach (var facet in response.facets)
                output.WriteLine($"  {facet.direction} {facet.relation}: {facet.symbols} symbol(s), {facet.relationships} relationship(s), {facet.sites} site(s){(facet.exact ? "" : " (lower bound)")}");
        }
        if (response.counts is { } counts)
        {
            var unit = response.groups != null ? "group(s)" : "row(s)";
            var remaining = response.page.remaining is { } value
                ? value.ToString(CultureInfo.InvariantCulture)
                : "unknown";
            output.WriteLine($"  matched: {counts.symbols.matched} symbol(s), {counts.relationships.matched} relationship(s), {counts.sites.matched} site(s); excluded: {counts.symbols.excluded} symbol(s), {counts.relationships.excluded} relationship(s), {counts.sites.excluded} site(s); shown: {response.page.returned} {unit}, remaining: {remaining}");
            foreach (var group in response.groups ?? [])
            {
                var parts = new List<string> { group.direction };
                if (group.project != null)
                    parts.Add(group.project);
                if (group.relation != null)
                    parts.Add(group.relation);
                if (group.dispatch_route != null)
                    parts.Add(group.dispatch_route);
                output.WriteLine($"  {string.Join(" ", parts)}: {group.symbols} symbol(s), {group.relationships} relationship(s), {group.sites} site(s){(group.exact && group.sites_exact ? "" : " (lower bound)")}");
            }
            foreach (var row in response.rows ?? [])
                output.WriteLine($"  {row.direction} {row.relation} {row.dispatch_route} {row.symbol.fqn ?? row.symbol.symbol_id} [{row.provenance}] sites={row.site_count}{(row.shortened == true ? " (shortened)" : "")}");
            if (response.sources is { } sources)
                output.WriteLine($"  sources: {sources.Count} span(s), {sources.Sum(static source => source.text.Length)} char(s)");
        }
        output.WriteLine($"  unresolved: {response.unresolved.relationships} relationship(s), {response.unresolved.sites} site(s), {response.unresolved.unlocated} unlocated{(response.unresolved.exact ? "" : " (lower bound)")}");
        foreach (var entry in response.unmodeled)
            output.WriteLine($"  unmodeled {entry.source} {entry.scope}: {entry.sites} site(s){(entry.exact ? "" : " (lower bound)")}");
        if (response.scan.stop_reason != null)
            output.WriteLine($"  scan stopped: {response.scan.stop_reason}, {response.scan.pending_edges} edge(s) pending");
        if (response.page.page_end != null)
            output.WriteLine($"  page ended at {response.page.page_end}");
    }

    private static JsonObject BuildJsonlMeta(QueryResponse response)
    {
        var meta = JsonSerializer.SerializeToNode(response, HandlerBootstrap.CompactJson)!.AsObject();
        meta.Remove("rows");
        meta.Remove("groups");
        return meta;
    }
}
