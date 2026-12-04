using Lurp.Storage;

namespace Lurp.Tests;

/// <summary>
///     T06 (finding N2a): a serializer binds public members of the type that a known entry point
///     reads or writes, without an attribute. Expected verdicts come from the serializer contracts:
///     System.Text.Json and Newtonsoft.Json deserialization set public instance properties that have
///     a public setter, serialization reads public instance properties that have a public getter,
///     Newtonsoft binds public instance fields, and an ignored member (STJ <c>[JsonIgnore]</c> with
///     the default condition <c>Always</c>, Newtonsoft <c>[JsonIgnore]</c>) is not bound.
/// </summary>
public sealed class SerializationConventionTests : IntegrationTestBase
{
    [Theory]
    [InlineData("JsonSerializer.Serialize(new OutboundOnly())", "M:App.OutboundOnly.set_Id(System.Int32)", "M:App.OutboundOnly.get_Id")]
    [InlineData("JsonSerializer.Deserialize<InboundOnly>(json)", "M:App.InboundOnly.get_Code", "M:App.InboundOnly.set_Code(System.Int32)")]
    public async Task ImplicitBinding_OnlyProtectsTheBoundAccessor(string call, string unused, string bound)
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["App.cs"] = $$"""
                         using System.Text.Json;

                         namespace App;

                         internal class OutboundOnly { public int Id { get; private set; } }
                         internal class InboundOnly { public int Code { private get; init; } }

                         internal static class Wire
                         {
                             internal static void Run(string json) => {{call}};
                         }
                         """
        });

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);

        AssertVerdict(page, bound, DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention);
        AssertVerdict(page, unused, DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
    }

    [Fact]
    public async Task DeserializedSetters_AreSerializationConvention_IgnoredSetterStaysDead()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Entry.cs"] = """
                           using System.Text.Json.Serialization;

                           namespace Sample;

                           internal class Entry
                           {
                               public int Id { get; set; }
                               public Inner Child { get; set; }
                               [JsonIgnore] public int Secret { get; set; }
                           }

                           internal class Inner
                           {
                               public string Name { get; set; }
                           }
                           """,
            ["Reader.cs"] = """
                            using System.Text.Json;

                            namespace Sample;

                            internal static class Reader
                            {
                                internal static Entry[] Read(string json) => JsonSerializer.Deserialize<Entry[]>(json);
                            }
                            """
        });

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);

        AssertVerdict(page, "M:Sample.Entry.set_Id(System.Int32)", DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention);
        AssertVerdict(page, "M:Sample.Entry.set_Child(Sample.Inner)", DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention);
        AssertVerdict(page, "M:Sample.Inner.set_Name(System.String)", DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention);
        AssertVerdict(page, "M:Sample.Entry.set_Secret(System.Int32)", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
    }

    [Fact]
    public async Task EntryPointShapes_BindTheMembersThatTheSerializerReadsOrWrites()
    {
        CreateProject("Dtos", new Dictionary<string, string>
        {
            ["Dtos.cs"] = """
                          [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("App")]

                          namespace Dtos;

                          internal class Shown
                          {
                              public int Value { get; } = 1;
                              public static int Static { get; set; }
                              public int this[int i] { get => i; set { } }
                          }

                          internal class ByType { public int A { get; set; } }

                          internal class DictValue { public int B { get; set; } }

                          internal class ListItem
                          {
                              public int C { get; set; }
                              public int D { get; private set; }
                          }

                          internal class BaseDto { public int Inherited { get; set; } }

                          internal class DerivedDto : BaseDto { }

                          internal class Wire
                          {
                              public int N { get; set; }
                              public int F;
                              [Newtonsoft.Json.JsonIgnore] public int Hidden { get; set; }
                          }
                          """
        }, ["Newtonsoft.Json@13.0.3"]);
        CreateProject("App", new Dictionary<string, string>
        {
            ["Reader.cs"] = """
                            using System.Collections.Generic;
                            using System.Text.Json;
                            using Dtos;

                            namespace App;

                            internal static class Reader
                            {
                                internal static void Run(string json)
                                {
                                    JsonSerializer.Serialize(new Shown());
                                    JsonSerializer.Deserialize(json, typeof(ByType));
                                    JsonSerializer.Deserialize<Dictionary<string, DictValue>>(json);
                                    JsonSerializer.Deserialize<List<ListItem>>(json);
                                    JsonSerializer.Deserialize<DerivedDto>(json);
                                    Newtonsoft.Json.JsonConvert.DeserializeObject<Wire>(json);
                                }
                            }
                            """
        }, ["Newtonsoft.Json@13.0.3"], projectReferences: ["Dtos"]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);

        const string convention = DeadCandidateReason.SerializationConvention;
        const string dead = DeadCandidateReason.NoIncomingLiveEdges;

        // Serialize reads public getters; a static property and an indexer are not bound.
        AssertVerdict(page, "M:Dtos.Shown.get_Value", DeadCandidateStatus.UncertainDead, convention);
        AssertVerdict(page, "M:Dtos.Shown.set_Static(System.Int32)", DeadCandidateStatus.ProvedDead, dead);
        AssertVerdict(page, "M:Dtos.Shown.set_Item(System.Int32,System.Int32)", DeadCandidateStatus.ProvedDead, dead);

        // Non-generic overload: the typeof argument names the type.
        AssertVerdict(page, "M:Dtos.ByType.set_A(System.Int32)", DeadCandidateStatus.UncertainDead, convention);

        // Collections bind their element type, dictionaries their value type.
        AssertVerdict(page, "M:Dtos.DictValue.set_B(System.Int32)", DeadCandidateStatus.UncertainDead, convention);
        AssertVerdict(page, "M:Dtos.ListItem.set_C(System.Int32)", DeadCandidateStatus.UncertainDead, convention);
        AssertVerdict(page, "M:Dtos.ListItem.set_D(System.Int32)", DeadCandidateStatus.ProvedDead, dead);

        // A base type's settable property is bound too.
        AssertVerdict(page, "M:Dtos.BaseDto.set_Inherited(System.Int32)", DeadCandidateStatus.UncertainDead, convention);

        // Newtonsoft binds public fields and skips [JsonIgnore].
        AssertVerdict(page, "M:Dtos.Wire.set_N(System.Int32)", DeadCandidateStatus.UncertainDead, convention);
        AssertVerdict(page, "F:Dtos.Wire.F", DeadCandidateStatus.UncertainDead, convention);
        AssertVerdict(page, "M:Dtos.Wire.set_Hidden(System.Int32)", DeadCandidateStatus.ProvedDead, dead);

        // The fact carries the call-site document, so incremental retirement follows the call.
        var implicitFacts = store.GetAnnotations(snapshot)
            .Where(a => a is { Kind: "serialization_contract", Value: "implicit_read" or "implicit_write" })
            .ToList();
        Assert.NotEmpty(implicitFacts);
        Assert.All(implicitFacts, a => Assert.EndsWith("Reader.cs", a.DocumentPath, StringComparison.Ordinal));
    }

    private static void AssertVerdict(DeadCandidatePage page, string docCommentId, string status, string reason)
    {
        var candidate = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == docCommentId);
        Assert.True(candidate.Status == status && candidate.Reason == reason,
            $"{docCommentId}: expected {status}/{reason}, got {candidate.Status}/{candidate.Reason}");
    }
}
