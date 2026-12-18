using System.Text.Json;
using System.Text.Json.Nodes;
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
            args.Contains("--include-generated"));
        if (parseError != null)
            HandlerBootstrap.Fail(parseError.FormatCli());

        return (request!, HandlerBootstrap.ParseOutputMode(args));
    }

    private static void Execute(string[] args, QueryRequest request, OutputMode outputMode,
        SqliteIndexStore store, string snapshotId, IOutputSink output)
    {
        var (binding, bindError) = request.Bind(store, snapshotId);
        if (bindError != null)
            HandlerBootstrap.Fail(bindError.FormatCli());

        var snapshot = store.LoadSnapshotMetadata(snapshotId);
        var engine = new GraphQueryEngine(store, store, snapshotId, request.IncludeGenerated, store, snapshot);
        var anchor = engine.DescribeAnchor(binding!.ResolvedSymbolId, CancellationToken.None);
        var facets = engine.ComputeFacets(binding.ResolvedSymbolId, CancellationToken.None);
        var counts = engine.ComputeCounts(binding.ResolvedSymbolId, facets.Scan.stop_reason == null, CancellationToken.None);
        var freshness = HandlerBootstrap.ResolveFreshness(args, store, snapshotId, output, snapshot);

        var response = new QueryResponse(snapshotId, FreshnessJson.Cheap(freshness), null, anchor, facets.Facets,
            counts.Unresolved, counts.Unmodeled, facets.Scan);

        CliOutputWriter.Write(outputMode, output,
            () => WriteSummary(response, output),
            () => response,
            () => BuildJsonlMeta(response),
            CliOutputWriter.JsonlItemTypes["query"],
            Array.Empty<object>());
    }

    private static void WriteSummary(QueryResponse response, IOutputSink output)
    {
        var anchor = response.anchor;
        output.WriteLine($"query {anchor.fqn ?? anchor.symbol_id}");
        output.WriteLine($"  {anchor.kind} in {anchor.project}, {anchor.line_count} line(s) in {anchor.spans.Count} span(s)");
        foreach (var span in anchor.spans)
            output.WriteLine($"  {span.document}:{span.start_line}-{span.end_line}");
        foreach (var facet in response.facets)
            output.WriteLine($"  {facet.direction} {facet.relation}: {facet.symbols} symbol(s), {facet.relationships} relationship(s), {facet.sites} site(s){(facet.exact ? "" : " (lower bound)")}");
        output.WriteLine($"  unresolved: {response.unresolved.relationships} relationship(s), {response.unresolved.sites} site(s), {response.unresolved.unlocated} unlocated{(response.unresolved.exact ? "" : " (lower bound)")}");
        foreach (var entry in response.unmodeled)
            output.WriteLine($"  unmodeled {entry.source} {entry.scope}: {entry.sites} site(s){(entry.exact ? "" : " (lower bound)")}");
        if (response.scan.stop_reason != null)
            output.WriteLine($"  scan stopped: {response.scan.stop_reason}, {response.scan.pending_edges} edge(s) pending");
    }

    private static JsonObject BuildJsonlMeta(QueryResponse response) =>
        JsonSerializer.SerializeToNode(response, HandlerBootstrap.CompactJson)!.AsObject();
}
