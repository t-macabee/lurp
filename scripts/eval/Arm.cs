namespace Lurp.Eval;

internal enum EvalArm
{
    A,
    B,
    C
}

internal static class EvalArms
{
    private static readonly string[] Common = ["lurp_status", "lurp_refresh"];

    internal static EvalArm Parse(string text) => text switch
    {
        "A" => EvalArm.A,
        "B" => EvalArm.B,
        "C" => EvalArm.C,
        _ => throw new EvalException($"unknown arm: {text}")
    };

    internal static string Name(EvalArm arm) => arm.Map(
        EvalArm.A, "A",
        EvalArm.B, "B",
        EvalArm.C, "C");

    internal static IReadOnlyList<string> ToolNames(EvalArm arm)
    {
        var specific = arm switch
        {
            EvalArm.A => new[] { "lurp_context" },
            EvalArm.B => new[] { "lurp_impact", "lurp_get_symbol" },
            EvalArm.C => new[] { "lurp_query" },
            _ => throw new ArgumentOutOfRangeException(nameof(arm))
        };
        return Common.Concat(specific).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static bool Allows(EvalArm arm, string toolName) =>
        ToolNames(arm).Contains(toolName, StringComparer.Ordinal);
}

internal static class EvalArmExtensions
{
    internal static TResult Map<TResult>(this EvalArm arm, EvalArm a, TResult va, EvalArm b, TResult vb, EvalArm c, TResult vc) =>
        arm switch
        {
            EvalArm.A => va,
            EvalArm.B => vb,
            EvalArm.C => vc,
            _ => throw new ArgumentOutOfRangeException(nameof(arm))
        };
}

internal sealed class EvalException(string message) : Exception(message);
