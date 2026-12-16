// Purpose: estimate per-tier token cost and produce the greedy-prefix tier order.
// Owns: tier costing and ordering only.
// Must not contain: capsule assembly logic or storage queries.

namespace Lurp.Workspace;

internal static class ContextBudgeter
{
    private const int MaterializationBlockSize = 25;

    internal static int Apply(ContextCapsule capsule, ContextTierContext context, IEnumerable<IContextTierBuilder> tiers, int budget, int anchorChars, BindingObservation observation)
    {
        var truncatedCategories = new List<string>();
        var omittedTiers = new List<TruncationEntry>();
        var admissionChars = 3L * budget + 2;
        var runningChars = (long)anchorChars;
        var budgetExhausted = runningChars > admissionChars;

        foreach (var tier in tiers)
        {
            context.ThrowIfCancellationRequested();
            if (budgetExhausted)
            {
                if (!context.HasEligibleCandidate(tier))
                {
                    var reason = tier.EmptyReason ?? (observation.IsUnobservable(tier.BindingScope) ? "unresolved" : "empty");
                    omittedTiers.Add(new TruncationEntry(tier.Name, reason));
                    continue;
                }

                truncatedCategories.Add(tier.Name);
                omittedTiers.Add(new TruncationEntry(tier.Name, "budget_exhausted"));
                continue;
            }

            var sawAny = false;
            var cut = false;
            using var candidates = context.EnumerateEligibleCandidates(tier, MaterializationBlockSize).GetEnumerator();
            while (true)
            {
                context.ThrowIfCancellationRequested();
                var block = new List<ContextTierCandidate>(MaterializationBlockSize);
                while (block.Count < MaterializationBlockSize)
                {
                    context.ThrowIfCancellationRequested();
                    if (!candidates.MoveNext())
                        break;
                    block.Add(candidates.Current);
                }
                if (block.Count == 0)
                    break;
                sawAny = true;
                var items = context.MaterializeCandidates(block);
                // Deliberate greedy-prefix policy: preserve the builder's relevance
                // order and never let a lower-priority item or tier leapfrog the
                // first item that cannot fit.
                foreach (var item in items)
                {
                    context.ThrowIfCancellationRequested();
                    var itemChars = (long)ContextAssembler.ItemChars(item);
                    if (runningChars + itemChars > admissionChars)
                    {
                        budgetExhausted = true;
                        cut = true;
                        break;
                    }

                    ContextAssembler.AddTierToCapsule(capsule, tier.Name, [item]);
                    runningChars += itemChars;
                }

                if (cut || block.Count < MaterializationBlockSize)
                    break;
            }

            if (!sawAny)
            {
                var reason = tier.EmptyReason ?? (observation.IsUnobservable(tier.BindingScope) ? "unresolved" : "empty");
                omittedTiers.Add(new TruncationEntry(tier.Name, reason));
                continue;
            }

            if (cut)
            {
                truncatedCategories.Add(tier.Name);
                omittedTiers.Add(new TruncationEntry(tier.Name, "budget_exhausted"));
            }
        }

        capsule.Truncated = truncatedCategories.Count > 0;
        capsule.TruncatedCategories = truncatedCategories;
        capsule.OmittedTiers = omittedTiers;
        return (int)(runningChars / ContextAssembler.CharsPerToken);
    }
}
