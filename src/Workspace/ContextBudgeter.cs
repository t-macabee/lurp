// Purpose: estimate per-tier token cost and produce the greedy-prefix tier order.
// Owns: tier costing and ordering only.
// Must not contain: capsule assembly logic or storage queries.

namespace Lurp.Workspace;

internal static class ContextBudgeter
{
    internal static int Apply(ContextCapsule capsule, IEnumerable<IContextTierBuilder> tiers, int budget, int anchorChars, BindingObservation observation)
    {
        var truncatedCategories = new List<string>();
        var omittedTiers = new List<TruncationEntry>();
        var admissionChars = 3L * budget + 2;
        var runningChars = (long)anchorChars;
        var budgetExhausted = runningChars > admissionChars;

        foreach (var tier in tiers)
        {
            var items = tier.Build();
            if (items.Count == 0)
            {
                var reason = tier.EmptyReason ?? (observation.IsUnobservable(tier.BindingScope) ? "unresolved" : "empty");
                omittedTiers.Add(new TruncationEntry(tier.Name, reason));
                continue;
            }

            if (budgetExhausted)
            {
                truncatedCategories.Add(tier.Name);
                omittedTiers.Add(new TruncationEntry(tier.Name, "budget_exhausted"));
                continue;
            }

            var tierChars = items.Sum(static item => (long)ContextAssembler.ItemChars(item));
            if (runningChars + tierChars <= admissionChars)
            {
                ContextAssembler.AddTierToCapsule(capsule, tier.Name, items);
                runningChars += tierChars;
                continue;
            }

            // Deliberate greedy-prefix policy: preserve the builder's relevance
            // order and never let a lower-priority item or tier leapfrog the
            // first item that cannot fit.
            foreach (var item in items)
            {
                var itemChars = (long)ContextAssembler.ItemChars(item);
                if (runningChars + itemChars > admissionChars)
                {
                    budgetExhausted = true;
                    break;
                }

                ContextAssembler.AddTierToCapsule(capsule, tier.Name, [item]);
                runningChars += itemChars;
            }

            truncatedCategories.Add(tier.Name);
            omittedTiers.Add(new TruncationEntry(tier.Name, "budget_exhausted"));
        }

        capsule.Truncated = truncatedCategories.Count > 0;
        capsule.TruncatedCategories = truncatedCategories;
        capsule.OmittedTiers = omittedTiers;
        return (int)(runningChars / ContextAssembler.CharsPerToken);
    }
}
