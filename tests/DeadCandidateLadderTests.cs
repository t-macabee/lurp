using System.Reflection;
using Lurp.Storage;
using Lurp.Tests.Docs;

namespace Lurp.Tests;

/// <summary>
///     Pins the full dead-candidate suppression ladder and response text
///     (<see cref="DeadCandidateLadder.Ladder" />, <see cref="DeadCandidateLadder.Response" />)
///     to the shared dead-candidate vocabulary, so a kind removed from
///     <see cref="DeadCandidateLiveness" /> cannot linger in <c>docs/CLI_REFERENCE.md</c>.
/// </summary>
public sealed class DeadCandidateLadderTests
{
    [Fact]
    public void CliReference_HasTheLadderAndResponseSections()
    {
        var path = Path.Combine(TestRepoRoot.Find(), "docs/CLI_REFERENCE.md");
        var text = File.ReadAllText(path).Replace("\r\n", "\n");

        Assert.Equal("\n" + DeadCandidateLadder.Ladder + "\n", DocSections.Extract(text, "dead-candidates:ladder"));
        Assert.Equal("\n" + DeadCandidateLadder.Response + "\n", DocSections.Extract(text, "dead-candidates:response"));
    }

    [Fact]
    public void Ladder_NamesExactlyTheSharedLiveKindsAndStrongProvenance()
    {
        var text = DeadCandidateLadder.Ladder;

        foreach (var kind in DeadCandidateLiveness.LiveEdgeKinds)
            Assert.Contains(kind, text);

        Assert.Equal(["compiler_proved", "framework_derived"], DeadCandidateLiveness.StrongProvenance);

        // B25 output: the ladder names the type-use kinds too.
        foreach (var kind in DeadCandidateLiveness.TypeUseEdgeKinds)
            Assert.Contains(kind, text);

        // The parenthesised list right after "no incoming LIVE edge" names the live kinds.
        const string anchor = "no incoming LIVE edge (";
        var start = text.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(start >= 0, $"ladder is missing '{anchor}'");
        start += anchor.Length;
        var end = text.IndexOf(')', start);
        Assert.True(end > start, "ladder has no closing ')' after the live-kind list");
        var listed = text.Substring(start, end - start);

        // An exact compare catches a removed kind, a reordered list and a duplicate; a
        // substring check would miss all three.
        Assert.Equal(DeadCandidateLiveness.LiveEdgeKinds, listed.Split(", "));

        const string strongAnchor = "of strong provenance (";
        var strongStart = text.IndexOf(strongAnchor, StringComparison.Ordinal);
        Assert.True(strongStart >= 0, $"ladder is missing '{strongAnchor}'");
        strongStart += strongAnchor.Length;
        var strongEnd = text.IndexOf(')', strongStart);
        Assert.True(strongEnd > strongStart, "ladder has no closing ')' after the strong-provenance list");
        var strongListed = text.Substring(strongStart, strongEnd - strongStart);
        Assert.Equal(DeadCandidateLiveness.StrongProvenance, strongListed.Split(", "));

        // F14: the ladder states the reference rule, not a project-name rule.
        Assert.Contains("references a test framework", text);
    }

    [Fact]
    public void Response_NamesTheLiveProvenanceRankCount()
    {
        Assert.Contains(
            $"live_provenance_rank[{DeadCandidateLiveness.StrongProvenance.Count}]",
            DeadCandidateLadder.Response);
    }

    // Mirrors the check order in DeadCandidateStore.GetDeadCandidatesPage; change both together.
    private static readonly string[] LadderReasonCodesInOrder =
    {
        DeadCandidateReason.BindingIncompleteness,
        DeadCandidateReason.EntryPointConvention,
        DeadCandidateReason.ExternalInterfaceImplementation,
        DeadCandidateReason.PublicSurface,
        DeadCandidateReason.GeneratedExcluded,
        DeadCandidateReason.TestHarness,
        DeadCandidateReason.PossibleDispatch,
        DeadCandidateReason.FrameworkConvention,
        DeadCandidateReason.NameCandidate,
        DeadCandidateReason.RuntimeUnknown,
        DeadCandidateReason.EfConvention,
        DeadCandidateReason.SerializationConvention,
        DeadCandidateReason.RuntimeFinalizer,
        DeadCandidateReason.NoIncomingLiveEdges
    };

    [Fact]
    public void Ladder_SuppressionLadder_NamesReasonCodesInCodeOrder()
    {
        var text = DeadCandidateLadder.Ladder;

        const string startAnchor = "Suppression ladder";
        const string endAnchor = "Default excludes";
        var start = text.IndexOf(startAnchor, StringComparison.Ordinal);
        var end = text.IndexOf(endAnchor, StringComparison.Ordinal);
        Assert.True(start >= 0, $"ladder is missing '{startAnchor}'");
        Assert.True(end > start, $"ladder is missing '{endAnchor}' after '{startAnchor}'");

        var slice = text.Substring(start, end - start);
        Assert.Contains("If the included candidate has no incoming LIVE edge, first check step (10).", slice);

        var previous = -1;
        foreach (var code in LadderReasonCodesInOrder)
        {
            var position = slice.IndexOf(code, StringComparison.Ordinal);
            Assert.True(position >= 0, $"ladder is missing the reason code '{code}'");
            Assert.True(position > previous, $"reason code '{code}' is out of code order in the ladder");
            previous = position;
        }

        // The order list and the reason constants must be the same set, so a new reason
        // cannot be added without the ladder and this test.
        var constCodes = typeof(DeadCandidateReason)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(
            constCodes.SetEquals(LadderReasonCodesInOrder),
            "the ladder reason list must be exactly the DeadCandidateReason constants");
    }

    [Fact]
    public void Ladder_SerializationRule_NamesTheOptInAttributes()
    {
        var text = DeadCandidateLadder.Ladder;

        Assert.Contains("JsonInclude", text);
        Assert.Contains("JsonProperty", text);
        Assert.Contains("DataMember", text);
        Assert.DoesNotContain("attribute-free", text);
    }
}
