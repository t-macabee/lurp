namespace Lurp.Workspace;

internal static class DeclaredBoundaries
{
    internal static readonly IReadOnlyList<BoundaryEntry> Known =
    [
        new(
            "di_hosted_service",
            "Hosted-service registration form AddHostedService<T> is not fully modeled: the concrete type " +
            "is resolved but the runtime activation semantics of the hosted-service lifecycle are not captured."
        ),
        new(
            "di_options",
            "Options-pattern registration Configure<T>/AddOptions<T> is not fully modeled: the options type is " +
            "resolved but the configuration-binding semantics are not captured."
        ),
        new(
            "di_external_extension",
            "An external IServiceCollection extension method was detected but could not be analyzed: " +
            "the method lives outside the solution so its registration semantics are unknown."
        ),
        new(
            "masstransit_consumer",
            "MassTransit consumer registration is not modeled: no adapter exists to emit consumer-wiring " +
            "edges for AddConsumer or endpoint configuration."
        ),
        new(
            "ef_convention",
            "The index does not model all EF Core conventions. EF Core can use fields, properties and " +
            "property accessors of an EF-mapped entity or a base class of one by reflection. " +
            "Instance constructors must belong to the entity type itself or to an EF mapping source type. " +
            "Configuration assembly scans are modeled only for typeof(T).Assembly, Assembly.GetExecutingAssembly(), " +
            "or the context's GetType().Assembly, with an omitted or null predicate."
        ),
        new(
            "shape_similarity",
            "Semantic sibling similarity is not modeled: consistency audits requiring comparison against " +
            "'similar' implementations are unsupported. Use the proved neighborhood instead — " +
            "implementations of a shared interface, shared base types and overrides, callers/callees, " +
            "and containing-declaration siblings."
        ),
        new(
            "mediatr_stream_handler",
            "Legacy MediatR stream handler annotation: " +
            "the implementing type was detected but no Handles edge was emitted."
        ),
        new(
            "mediatr_pipeline_behavior",
            "MediatR pipeline behavior (IPipelineBehavior) is not modeled: the implementing type was detected " +
            "but no edge was emitted. Pipeline behaviors affect all requests passing through the pipeline."
        ),
        new(
            "mediatr_exception_handler",
            "MediatR exception handler (IRequestExceptionHandler) is not modeled: the implementing type was " +
            "detected but no edge was emitted."
        ),
        new(
            "mediatr_pre_post_processor",
            "MediatR pre/post processor (IRequestPreProcessor or IRequestPostProcessor) is not modeled: " +
            "the implementing type was detected but no edge was emitted."
        ),
        new(
            "source_generators",
            "Source generators run, and their output is indexed as generated documents. " +
            "Generator diagnostics, including generator failures (CS8784, CS8785), are not stored: " +
            "Roslyn 5.12 exposes them only through a non-public workspace API. A failed generator can show as " +
            "`compiler_error` binding incompleteness in user code that uses its missing output. " +
            "An analyzer or generator assembly that the hosted Roslyn does not load is reported as a warning " +
            "and as `analyzer_load_failed` binding incompleteness for its project. " +
            "A compile item that an MSBuild target wrote into the project's intermediate directory is indexed as a " +
            "generated document. A compile item under `bin/`, or under `obj/` outside the intermediate directory, " +
            "is excluded and counted as `excluded_document` binding incompleteness. " +
            "The mapping from generated code back to its input (for example `#line` directives) is not modeled."
        ),
        new(
            "razor_blazor",
            "Generated C# from the Razor source generator is indexed as generated documents. " +
            "`.razor` and `.cshtml` source and the mapping from generated code back to markup are not modeled."
        ),
        new(
            "minimal_api_endpoints",
            "Minimal API routes are modeled for Map, MapGet, MapPost, MapPut, MapDelete, MapPatch, MapMethods and MapFallback with MapGroup prefixes. " +
            "Lurp reads constants, static readonly field initializers, single-assignment locals, and the arguments of statically bound solution methods and the group prefixes returned by them. " +
            "A route part that it cannot read is the segment `?`. " +
            "No route is recorded when the handler is a delegate value that Lurp cannot resolve, or when the registration is reached only through a virtual or interface call, a delegate or reflection. " +
            "Lurp records the route of the bound call, not the route that a source-generator interceptor registers. " +
            "Filters added with AddEndpointFilter<T> are modeled; filter instances, filter delegates and filter factories are not."
        ),
        new(
            "aspnetcore_other_endpoints",
            "SignalR hubs (MapHub), gRPC services (MapGrpcService), health checks (MapHealthChecks), Razor Pages, static assets, other library endpoint extensions, and conventional controller routes (MapControllerRoute) are not modeled: no RoutesTo edge is recorded for them."
        ),
        new(
            "http_pipeline_tests",
            "A test that starts the app through `WebApplicationFactory<TEntryPoint>`, or a type derived from it, " +
            "gets a `TestedBy` edge from `TEntryPoint`. Assembly setup and namespace setup can also start the factory. " +
            "Handlers, controllers and services that the test reaches only " +
            "through an HTTP request get no `TestedBy` edge from it: a request URL does not bind statically to its handler."
        ),
        new(
            "multi_target_union",
            "Multi-target projects are indexed as one union snapshot over every declared target framework: the " +
            "declared TFM list is recorded per project, and declarations and symbols from all target frameworks " +
            "are stored together in one snapshot. The index does not record which target framework a declaration " +
            "came from, so a construct present in only one target framework cannot be told apart by a consumer " +
            "from one present in all of them."
        ),
        new(
            "non_csharp_projects",
            "F# and VB projects are out of scope: MSBuildWorkspace skips non-C# languages and the skip is " +
            "reported as a warning, so symbols and relationships declared in those projects are absent from " +
            "the graph."
        ),
        new(
            "intermediate_redirect_not_applied",
            "A project's build files set the intermediate output path after Lurp's redirect (or assign " +
            "CustomBeforeMicrosoftCommonTargets in the project file), so its design-time build files are written " +
            "under its own obj/ directory in the target tree. The project's own build hooks do take effect; the " +
            "indexed compilation is not affected."
        ),
        new(
            "static_abstract_dispatch",
            "Static-abstract interface dispatch is not modeled as a direct edge to the implementation: a generic " +
            "method constrained to an interface with a static abstract member is extracted as a Calls edge to " +
            "the interface member, but the implementing type selected at dispatch time is not emitted as a relation."
        )
    ];

    internal static BoundaryEntry? FindById(string id)
    {
        return Known.FirstOrDefault(entry => entry.Id == id);
    }

    internal static string UncertaintyDescription(string edgeKind, bool local = false)
    {
        if (local)
            return "Unmodeled construct: this registration has unresolved runtime behavior at its source.";
        return $"Unmodeled construct: a '{edgeKind}' edge carries 'runtime_unknown' provenance because the " +
               "construct is listed in DeclaredBoundaries.Known as deliberately not fully modeled. " +
               "The concrete type was resolved but the runtime activation/registration semantics are not captured. " +
               $"See DeclaredBoundaries.Known for the full, closed list of declared boundaries ({Known.Count} entries).";
    }

    internal sealed record BoundaryEntry(
        string Id,
        string UncertaintyReason
    );
}
