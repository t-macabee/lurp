namespace Lurp.Workspace;

internal sealed class SecondDegreeContextTierBuilder(ContextTierContext context) : IContextTierBuilder
{
    string IContextTierBuilder.Name => "second_degree_context";

    string IContextTierBuilder.InclusionReason => "Bounded upstream paths within the requested hop limit.";

    TierBindingScope IContextTierBuilder.BindingScope => TierBindingScope.CallerProjects;

    string? IContextTierBuilder.EmptyReason =>
        context.MaxHops < 2 ? "depth_bounded" : null;

    ContextTierContext IContextTierBuilder.Context => context;

    IEnumerable<ContextTierCandidate> IContextTierBuilder.EnumerateCandidates() =>
        context.MaxHops < 2 ? [] : context.Upstream.BuildCallers(2, context.MaxHops);
}
