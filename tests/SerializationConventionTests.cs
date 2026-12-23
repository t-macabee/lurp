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

    [Fact]
    public async Task JsonDeserializeAndLazyParameterlessConstructors_AreNotProvedDead()
    {
        CreateProject("Demo", new Dictionary<string, string>
        {
            ["Types.cs"] = """
                           namespace Demo;

                           internal class JsonDto
                           {
                               public JsonDto() { }
                               public JsonDto(int r) { }
                               public Nested Child { get; set; }
                           }

                           internal class Nested { public Nested() { } }

                           internal class Written { public Written() { } }

                           internal abstract class AbstractDto { public AbstractDto() { } }

                           internal class LazyMade { public LazyMade() { } public LazyMade(int r) { } }

                           internal class LazyFlag { public LazyFlag() { } }

                           internal class LazyMode { public LazyMode() { } }

                           internal class LazyFactory { public LazyFactory() { } }

                           internal class LazyValue { public LazyValue() { } }
                           """,
            ["Orphan.cs"] = """
                            using System.Text.Json;

                            namespace Demo;

                            internal class Orphan
                            {
                                public Orphan() { }
                                internal static object Read(string json) => JsonSerializer.Deserialize<Orphan>(json);
                            }
                            """,
            ["Use.cs"] = """
                         using System;
                         using System.Text.Json;
                         using System.Threading;

                         namespace Demo;

                         internal static class Use
                         {
                             internal static void Run(string json, Written written)
                             {
                                 JsonSerializer.Deserialize<JsonDto>(json);
                                 JsonSerializer.Deserialize<AbstractDto>(json);
                                 JsonSerializer.Serialize(written);
                                 _ = new Lazy<LazyMade>().Value;
                                 _ = new Lazy<LazyFlag>(true).Value;
                                 Lazy<LazyMode> mode = new(LazyThreadSafetyMode.None);
                                 _ = new Lazy<LazyFactory>(() => null).Value;
                                 _ = new Lazy<LazyValue>((LazyValue)null).Value;
                             }
                         }
                         """
        });

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);

        const string serialization = DeadCandidateReason.SerializationConvention;
        const string framework = DeadCandidateReason.FrameworkConvention;
        const string dead = DeadCandidateReason.NoIncomingLiveEdges;
        (string Id, string Status, string Reason)[] expected =
        [
            ("M:Demo.JsonDto.#ctor", DeadCandidateStatus.UncertainDead, serialization),
            ("M:Demo.JsonDto.#ctor(System.Int32)", DeadCandidateStatus.ProvedDead, dead),
            ("M:Demo.Nested.#ctor", DeadCandidateStatus.UncertainDead, serialization),
            ("M:Demo.Written.#ctor", DeadCandidateStatus.ProvedDead, dead),
            ("M:Demo.AbstractDto.#ctor", DeadCandidateStatus.ProvedDead, dead),
            ("M:Demo.Orphan.#ctor", DeadCandidateStatus.UncertainDead, serialization),
            ("T:Demo.Orphan", DeadCandidateStatus.ProvedDead, dead),
            ("M:Demo.LazyMade.#ctor", DeadCandidateStatus.UncertainDead, framework),
            ("M:Demo.LazyMade.#ctor(System.Int32)", DeadCandidateStatus.ProvedDead, dead),
            ("M:Demo.LazyFlag.#ctor", DeadCandidateStatus.UncertainDead, framework),
            ("M:Demo.LazyMode.#ctor", DeadCandidateStatus.UncertainDead, framework),
            ("M:Demo.LazyFactory.#ctor", DeadCandidateStatus.ProvedDead, dead),
            ("M:Demo.LazyValue.#ctor", DeadCandidateStatus.ProvedDead, dead)
        ];
        var actual = page.Candidates.ToDictionary(static c => c.SymbolId.Split('|')[0], static c => (c.Status, c.Reason));
        Assert.Equal(expected, expected.Select(row =>
            actual.TryGetValue(row.Id, out var verdict) ? (row.Id, verdict.Status, verdict.Reason) : (row.Id, "absent", "absent")));
    }

    [Fact]
    public async Task DeserializerConstructorChoice_DecidesTheConstructorVerdict()
    {
        CreateProject("Demo", new Dictionary<string, string>
        {
            ["Types.cs"] = """
                           using System.Collections.Generic;

                           namespace Demo;

                           internal class Leaf { public int Size { get; set; } }
                           internal class ParameterLeaf { public int Size { get; set; } }
                           internal class Parent { public Parent(ParameterLeaf leaf) { Leaf = leaf; } public ParameterLeaf Leaf { get; } }
                           internal record Positional(int Id);
                           internal class TwoCtors { public TwoCtors(int id) { } public TwoCtors(int id, int b) { } }
                           internal struct PlainStruct { public PlainStruct(int id) { Id = id; } public int Id { get; set; } }
                           internal class StjPrivate { private StjPrivate() { } }
                           internal class StjAttributed
                           {
                               public StjAttributed() { }
                               [System.Text.Json.Serialization.JsonConstructor] public StjAttributed(int id) { }
                           }
                           internal class StjList : List<int> { public StjList() { } }
                           internal class StjMap : Dictionary<string, Leaf> { public StjMap() { } }
                           internal class StjCopyList : List<int> { public StjCopyList(IEnumerable<int> items) : base(items) { } }
                           internal class Holder { public PropertyList Items { get; set; } }
                           internal class PropertyList : List<Leaf> { public PropertyList() { } }

                           internal class NewtonOne { public NewtonOne(int id) { } }
                           internal class NewtonPrivate { private NewtonPrivate() { } }
                           internal class NewtonPrivateAndPublic { private NewtonPrivateAndPublic() { } public NewtonPrivateAndPublic(int id) { } }
                           internal class NewtonAttributed
                           {
                               public NewtonAttributed() { }
                               [Newtonsoft.Json.JsonConstructor] public NewtonAttributed(int id) { }
                           }
                           internal struct NewtonReadOnlyStruct { public NewtonReadOnlyStruct(int id) { Id = id; } public int Id { get; } }
                           internal struct NewtonWritableStruct { public NewtonWritableStruct(int id) { Id = id; } public int Id { get; set; } }
                           internal class NewtonList : List<int> { public NewtonList() { } public NewtonList(IEnumerable<int> items) : base(items) { } }
                           internal class NewtonCopyList : List<int> { public NewtonCopyList(IEnumerable<int> items) : base(items) { } }
                           """,
            ["Use.cs"] = """
                         using System.Text.Json;
                         using Newtonsoft.Json;
                         using Stj = System.Text.Json.JsonSerializer;

                         namespace Demo;

                         internal static class Use
                         {
                             internal static void Run(string json)
                             {
                                 Stj.Deserialize<Parent>(json);
                                 Stj.Deserialize<Positional>(json);
                                 Stj.Deserialize<TwoCtors>(json);
                                 Stj.Deserialize<PlainStruct>(json);
                                 Stj.Deserialize<StjPrivate>(json);
                                 Stj.Deserialize<StjAttributed>(json);
                                 Stj.Deserialize<StjList>(json);
                                 Stj.Deserialize<StjMap>(json);
                                 Stj.Deserialize<StjCopyList>(json);
                                 Stj.Deserialize<Holder>(json);
                                 JsonConvert.DeserializeObject<NewtonOne>(json);
                                 JsonConvert.DeserializeObject<NewtonPrivate>(json);
                                 JsonConvert.DeserializeObject<NewtonPrivateAndPublic>(json);
                                 JsonConvert.DeserializeObject<NewtonAttributed>(json);
                                 JsonConvert.DeserializeObject<NewtonReadOnlyStruct>(json);
                                 JsonConvert.DeserializeObject<NewtonWritableStruct>(json);
                                 JsonConvert.DeserializeObject<NewtonList>(json);
                                 JsonConvert.DeserializeObject<NewtonCopyList>(json);
                             }
                         }
                         """
        }, ["Newtonsoft.Json@13.0.3"]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);

        const string enumerableOfInt = "(System.Collections.Generic.IEnumerable{System.Int32})";
        (string Id, bool Called)[] expected =
        [
            ("M:Demo.Parent.#ctor(Demo.ParameterLeaf)", true),
            ("M:Demo.ParameterLeaf.set_Size(System.Int32)", true),
            ("M:Demo.Positional.#ctor(System.Int32)", true),
            ("M:Demo.TwoCtors.#ctor(System.Int32)", false),
            ("M:Demo.TwoCtors.#ctor(System.Int32,System.Int32)", false),
            ("M:Demo.PlainStruct.#ctor(System.Int32)", false),
            ("M:Demo.StjPrivate.#ctor", false),
            ("M:Demo.StjAttributed.#ctor", false),
            ("M:Demo.StjAttributed.#ctor(System.Int32)", true),
            ("M:Demo.StjList.#ctor", true),
            ("M:Demo.StjMap.#ctor", true),
            ("M:Demo.StjCopyList.#ctor" + enumerableOfInt, false),
            ("M:Demo.PropertyList.#ctor", true),
            ("M:Demo.NewtonOne.#ctor(System.Int32)", true),
            ("M:Demo.NewtonPrivate.#ctor", true),
            ("M:Demo.NewtonPrivateAndPublic.#ctor", false),
            ("M:Demo.NewtonPrivateAndPublic.#ctor(System.Int32)", true),
            ("M:Demo.NewtonAttributed.#ctor", false),
            ("M:Demo.NewtonAttributed.#ctor(System.Int32)", true),
            ("M:Demo.NewtonReadOnlyStruct.#ctor(System.Int32)", true),
            ("M:Demo.NewtonWritableStruct.#ctor(System.Int32)", false),
            ("M:Demo.NewtonList.#ctor", true),
            ("M:Demo.NewtonList.#ctor" + enumerableOfInt, false),
            ("M:Demo.NewtonCopyList.#ctor" + enumerableOfInt, true)
        ];
        var actual = page.Candidates.ToDictionary(static c => c.SymbolId.Split('|')[0], static c => $"{c.Status}/{c.Reason}");
        var wrong = expected
            .Select(row => (row.Id,
                Expected: row.Called
                    ? $"{DeadCandidateStatus.UncertainDead}/{DeadCandidateReason.SerializationConvention}"
                    : $"{DeadCandidateStatus.ProvedDead}/{DeadCandidateReason.NoIncomingLiveEdges}",
                Actual: actual.GetValueOrDefault(row.Id, "absent")))
            .Where(static row => row.Expected != row.Actual)
            .Select(static row => $"{row.Id}: expected {row.Expected}, got {row.Actual}")
            .ToList();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public async Task CollectionOfItself_DoesNotHangTheIndex()
    {
        CreateProject("Demo", new Dictionary<string, string>
        {
            ["Tree.cs"] = """
                          using System.Collections.Generic;
                          using System.Text.Json;

                          namespace Demo;

                          internal class Tree : List<Tree> { public Tree() { } }

                          internal static class Use
                          {
                              internal static object Read(string json) => JsonSerializer.Deserialize<Tree>(json);
                              internal static string Write(Tree tree) => JsonSerializer.Serialize(tree);
                          }
                          """
        });

        var snapshot = await Task.Run(() => RunFullIndexAsync(DbPath)).WaitAsync(TimeSpan.FromSeconds(60));
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);

        AssertVerdict(page, "M:Demo.Tree.#ctor", DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention);
    }

    private static void AssertVerdict(DeadCandidatePage page, string docCommentId, string status, string reason)
    {
        var candidate = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == docCommentId);
        Assert.True(candidate.Status == status && candidate.Reason == reason,
            $"{docCommentId}: expected {status}/{reason}, got {candidate.Status}/{candidate.Reason}");
    }
}
