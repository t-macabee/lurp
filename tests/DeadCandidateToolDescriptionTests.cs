using System.ComponentModel;
using System.Reflection;
using System.Text.RegularExpressions;
using Lurp.Mcp.Tools;
using Lurp.Storage;

namespace Lurp.Tests;

/// <summary>
///     Pins the short, model-facing <c>lurp_dead_candidates</c> tool description.
///     The full suppression ladder and the response field list live in
///     <see cref="DeadCandidateLadder.Ladder" /> and <see cref="DeadCandidateLadder.Response" />
///     (tested in <see cref="DeadCandidateLadderTests" />), which feed
///     <c>docs/CLI_REFERENCE.md</c>.
/// </summary>
public sealed class DeadCandidateToolDescriptionTests
{
    // The tool description goes into every tools/list of a client that does not defer
    // tool schemas, so it has a hard size limit (mitigation P04).
    private const int MaxDescriptionLength = 799;

    // The status and reason vocabulary of the response contract
    // (docs/CLI_REFERENCE.md, dead-candidates section: frozen handler-enums).
    private static readonly string[] Statuses =
        ["proved_dead", "uncertain_dead", "unresolved", "uncertain"];

    private static readonly string[] Reasons =
    [
        "no_incoming_live_edges", "binding_incompleteness", "public_surface", "ef_convention",
        "serialization_convention", "framework_convention", "possible_dispatch", "name_candidate",
        "runtime_unknown", "generated_excluded", "test_harness", "entry_point_convention",
        "external_interface_implementation", "runtime_finalizer"
    ];

    private static string ReadDescription()
    {
        var method = typeof(DeadCandidatesTool).GetMethod(
            "LurpDeadCandidates",
            BindingFlags.Public | BindingFlags.Instance)!;
        var attribute = method.GetCustomAttribute<DescriptionAttribute>()!;
        return attribute.Description;
    }

    private static bool ContainsToken(string text, string token) =>
        Regex.IsMatch(text, $@"(?<![\w-]){Regex.Escape(token)}(?![\w-])");

    [Fact]
    public void Description_IsTheToolDescriptionConstant()
    {
        Assert.Equal(DeadCandidateLadder.ToolDescription, ReadDescription());
    }

    [Fact]
    public void Description_FitsTheLengthLimit()
    {
        var length = ReadDescription().Length;
        Assert.True(
            length <= MaxDescriptionLength,
            $"the lurp_dead_candidates description has {length} characters; the limit is {MaxDescriptionLength}");
    }

    [Fact]
    public void Description_NamesEveryStatusAndReason()
    {
        var text = ReadDescription();

        foreach (var status in Statuses)
            Assert.True(ContainsToken(text, status), $"description is missing the status '{status}'");
        foreach (var reason in Reasons)
            Assert.True(ContainsToken(text, reason), $"description is missing the reason '{reason}'");

        // The hand-written lists above must be the contract constants, so a new status or
        // reason cannot be added without this description.
        Assert.True(ConstantValues(typeof(DeadCandidateStatus)).SetEquals(Statuses));
        Assert.True(ConstantValues(typeof(DeadCandidateReason)).SetEquals(Reasons));
    }

    [Fact]
    public void Description_StatesTheInterpretationRules()
    {
        var text = ReadDescription();

        // The candidate definition: no incoming live edge of strong provenance.
        Assert.Contains("no incoming live edge of strong provenance", text, StringComparison.Ordinal);
        foreach (var provenance in DeadCandidateLiveness.StrongProvenance)
            Assert.Contains(provenance, text, StringComparison.Ordinal);
        foreach (var kind in DeadCandidateLiveness.CandidateKinds)
            Assert.Contains(kind, text, StringComparison.Ordinal);

        // The default exclusions and the parameters that lift them.
        foreach (var parameter in new[] { "include_public", "include_generated", "include_tests" })
            Assert.True(ContainsToken(text, parameter), $"description is missing the parameter '{parameter}'");
        // F14: the description states the reference rule, not a project-name rule.
        Assert.Contains("reference a test framework", text, StringComparison.Ordinal);

        Assert.Contains("Liveness is one hop", text, StringComparison.Ordinal);

        // The full ladder is in the CLI reference, not in the description.
        Assert.Contains("--mode=dead-candidates", text, StringComparison.Ordinal);
        Assert.Contains("CLI reference", text, StringComparison.Ordinal);
        Assert.DoesNotContain("docs/CLI_REFERENCE.md", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Description_PaginationText_MatchesLivenessConstants()
    {
        var expectedSuffix =
            $"Keyset pagination via limit/cursor ordered by symbol_id ASC; limit default {DeadCandidateLiveness.DefaultPageSize} max {DeadCandidateLiveness.MaxPageSize}.";
        Assert.EndsWith(expectedSuffix, DeadCandidateLadder.ToolDescription, StringComparison.Ordinal);
        Assert.EndsWith(expectedSuffix, ReadDescription(), StringComparison.Ordinal);
    }

    [Fact]
    public void ParameterDescriptions_DocumentFilterSemantics()
    {
        var method = typeof(DeadCandidatesTool).GetMethod(
            "LurpDeadCandidates",
            BindingFlags.Public | BindingFlags.Instance)!;

        string ReadParamDescription(string name)
        {
            var param = method.GetParameters().Single(p => p.Name == name);
            var attr = param.GetCustomAttribute<DescriptionAttribute>();
            Assert.NotNull(attr);
            Assert.False(string.IsNullOrWhiteSpace(attr.Description));
            return attr.Description;
        }

        Assert.Contains("assembly", ReadParamDescription("project"), StringComparison.OrdinalIgnoreCase);

        var documentDesc = ReadParamDescription("document");
        Assert.Contains("forward-slash", documentDesc, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("relative", documentDesc, StringComparison.OrdinalIgnoreCase);

        var kindDesc = ReadParamDescription("kind");
        foreach (var kind in DeadCandidateLiveness.CandidateKinds)
            Assert.Contains(kind, kindDesc, StringComparison.Ordinal);
    }

    private static HashSet<string> ConstantValues(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToHashSet(StringComparer.Ordinal);
}
