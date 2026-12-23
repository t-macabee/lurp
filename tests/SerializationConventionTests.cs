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
        AssertBound(page, expected);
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

    [Fact]
    public async Task MinimalApiReturnedDtoGetters_AreSerializationConvention()
    {
        CreateProject("Shared", new Dictionary<string, string>
        {
            ["Dtos.cs"] = """
                          [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Web")]

                          namespace Shared;

                          internal class Dto { public string Value { get; set; } }
                          internal class PureDto { public string Name { get; set; } }
                          internal class OkDto { public string Title { get; set; } }
                          internal class TaskDto { public int Id { get; set; } public Nested Child { get; set; } }
                          internal class Nested { public int Id { get; set; } }
                          internal class ValueTaskDto { public int Id { get; set; } }
                          internal class ListDto { public int Id { get; set; } }
                          internal class LocalDto { public int Id { get; set; } }
                          internal class GroupedDto { public int Id { get; set; } }
                          internal class TypedDto { public int Id { get; set; } }
                          internal class WrappedDto { public int Id { get; set; } }
                          internal class CreatedDto { public int Id { get; set; } }
                          internal class JsonDto { public int Id { get; set; } }
                          internal class BadDto { public int Id { get; set; } }
                          internal class HelperDto { public int Id { get; set; } }
                          internal class ControllerDto { public int Id { get; set; } }
                          internal class StatusDto { public int Id { get; set; } }
                          internal class ObjectResultDto { public int Id { get; set; } }
                          internal class DiscardedDto { public int Id { get; set; } }
                          internal class UnroutedDto { public int Id { get; set; } }
                          """
        });
        CreateProject("Web", new Dictionary<string, string>
        {
            ["Endpoints.cs"] = """
                               using System.Text.Json;
                               using Microsoft.AspNetCore.Builder;
                               using Microsoft.AspNetCore.Http;
                               using Microsoft.AspNetCore.Http.HttpResults;
                               using Microsoft.AspNetCore.Mvc;
                               using Shared;

                               namespace Web;

                               internal static class Endpoints
                               {
                                   internal static void Map(WebApplication app)
                                   {
                                       app.MapGet("/dto", (string json) => JsonSerializer.Deserialize<Dto>(json));
                                       app.MapGet("/pure", () => new PureDto { Name = "ok" });
                                       app.MapGet("/ok", () => Results.Ok(new OkDto { Title = "hi" }));
                                       app.MapGet("/task", async () => { await Task.Yield(); return new TaskDto(); });
                                       app.MapGet("/valuetask", () => ValueTask.FromResult(new ValueTaskDto()));
                                       app.MapGet("/list", () => new List<ListDto>());
                                       app.MapGet("/local", Local);
                                       app.MapGet("/typed", Handlers.Typed);
                                       app.MapGet("/wrapped", Handlers.Wrapped);
                                       app.MapGet("/created", () => Results.Created("/x", new CreatedDto()));
                                       app.MapGet("/json", () => Results.Json(new JsonDto()));
                                       app.MapGet("/bad", () => TypedResults.BadRequest(new BadDto()));
                                       app.MapGet("/helper", () => Handlers.Help());
                                       app.MapGet("/custom", () => new CustomResult());
                                       app.MapGet("/discard", (RequestDelegate)Handlers.Discard);
                                       MapDeferred(app, "/grouped");

                                       static LocalDto Local() => new();
                                   }

                                   private static void MapDeferred(WebApplication app, string path) =>
                                       app.MapGet(path, Handlers.Grouped);
                               }

                               internal static class Handlers
                               {
                                   internal static GroupedDto Grouped() => new();
                                   internal static Results<Ok<TypedDto>, NotFound> Typed() => TypedResults.Ok(new TypedDto());
                                   internal static Ok<WrappedDto> Wrapped() => Wrap(new WrappedDto());
                                   private static Ok<T> Wrap<T>(T value) => TypedResults.Ok(value);
                                   internal static IResult Help() => Results.NotFound(new HelperDto());
                                   internal static Task<DiscardedDto> Discard(HttpContext context) => Task.FromResult(new DiscardedDto());
                                   internal static UnroutedDto Unrouted() => new();
                               }

                               internal sealed class CustomResult : IResult
                               {
                                   public int Id { get; set; }
                                   public Task ExecuteAsync(HttpContext context) => Task.CompletedTask;
                               }

                               [Route("items")]
                               public class ItemsController : ControllerBase
                               {
                                   [HttpGet("ok")] public IActionResult Get() => Ok(new ControllerDto());
                                   [HttpGet("status")] public IActionResult Status() => StatusCode(418, new StatusDto());
                                   [HttpGet("result")] public IActionResult Result() => new ObjectResult(new ObjectResultDto());
                               }
                               """
        }, projectReferences: ["Shared"], frameworkReferences: ["Microsoft.AspNetCore.App"]);

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);

        (string Getter, bool Written)[] expected =
        [
            ("M:Shared.Dto.get_Value", true),
            ("M:Shared.PureDto.get_Name", true),
            ("M:Shared.OkDto.get_Title", true),
            ("M:Shared.TaskDto.get_Id", true),
            ("M:Shared.Nested.get_Id", true),
            ("M:Shared.ValueTaskDto.get_Id", true),
            ("M:Shared.ListDto.get_Id", true),
            ("M:Shared.LocalDto.get_Id", true),
            ("M:Shared.GroupedDto.get_Id", true),
            ("M:Shared.TypedDto.get_Id", true),
            ("M:Shared.WrappedDto.get_Id", true),
            ("M:Shared.CreatedDto.get_Id", true),
            ("M:Shared.JsonDto.get_Id", true),
            ("M:Shared.BadDto.get_Id", true),
            ("M:Shared.HelperDto.get_Id", true),
            ("M:Shared.ControllerDto.get_Id", true),
            ("M:Shared.StatusDto.get_Id", true),
            ("M:Shared.ObjectResultDto.get_Id", true),
            ("M:Shared.DiscardedDto.get_Id", false),
            ("M:Shared.UnroutedDto.get_Id", false),
            ("M:Web.CustomResult.get_Id", false),
            ("M:Shared.TaskDto.set_Id(System.Int32)", false)
        ];
        AssertBound(page, expected);
    }

    [Fact]
    public async Task ObjectReturnTypes_BindTheTypesOfTheReturnedExpressions()
    {
        CreateProject("Web", new Dictionary<string, string>
        {
            ["Dtos.cs"] = """
                          namespace Web;

                          internal class ObjDto { public string Q { get; set; } }
                          internal class CtlDto { public string Field { get; set; } }
                          internal class AsyncDto { public int Id { get; set; } }
                          internal class EarlyDto { public int Id { get; set; } }
                          internal class ValueTaskDto { public int Id { get; set; } }
                          internal class GroupDto { public int Id { get; set; } }
                          internal class LocalDto { public int Id { get; set; } }
                          internal class CastDto { public int Id { get; set; } }
                          internal class LeftDto { public int Id { get; set; } }
                          internal class RightDto { public int Id { get; set; } }
                          internal class ArmDto { public int Id { get; set; } }
                          internal class FallbackDto { public int Id { get; set; } }
                          internal class ActionResultDto { public int Id { get; set; } }
                          internal class CtlTaskDto { public int Id { get; set; } }
                          internal class FromResultDto { public int Id { get; set; } }
                          internal class ValueFromResultDto { public int Id { get; set; } }
                          internal class NewValueTaskDto { public int Id { get; set; } }
                          internal class NestedTaskDto { public int Id { get; set; } }
                          internal class NewActionResultDto { public int Id { get; set; } }
                          internal class ConvertedDto { public int Id { get; set; } }
                          internal class SourceDto
                          {
                              public int Id { get; set; }
                              public static explicit operator ConvertedDto(SourceDto source) => new();
                          }
                          internal class InLambdaDto { public int Id { get; set; } }
                          internal class InLocalFunctionDto { public int Id { get; set; } }
                          internal class DiscardedDto { public int Id { get; set; } }
                          internal class UnroutedDto { public int Id { get; set; } }
                          internal class NonActionDto { public int Id { get; set; } }
                          internal class UnusedDto { public int Id { get; set; } }
                          """,
            ["Endpoints.cs"] = """
                               using System;
                               using System.Threading.Tasks;
                               using Microsoft.AspNetCore.Builder;
                               using Microsoft.AspNetCore.Http;
                               using Microsoft.AspNetCore.Mvc;

                               namespace Web;

                               internal static class Endpoints
                               {
                                   internal static void Map(WebApplication app)
                                   {
                                       app.MapGet("/obj", object () => new ObjDto { Q = "q" });
                                       app.MapGet("/async", async Task<object> (int id) =>
                                       {
                                           if (id == 0)
                                               return new EarlyDto();
                                           await Task.Yield();
                                           return new AsyncDto();
                                       });
                                       app.MapGet("/valuetask", async ValueTask<object> () => { await Task.Yield(); return new ValueTaskDto(); });
                                       app.MapGet("/group", Handlers.Group);
                                       app.MapGet("/local", Local);
                                       app.MapGet("/cast", () => (object)new CastDto());
                                       app.MapGet("/conditional", object (bool left) => left ? new LeftDto() : new RightDto());
                                       app.MapGet("/switch", object (int id) => id switch { 1 => new ArmDto(), _ => Results.NotFound() });
                                       app.MapGet("/coalesce", object (string text) => (object)text ?? new FallbackDto());
                                       app.MapGet("/converted", object () => (ConvertedDto)new SourceDto());
                                       app.MapGet("/fromresult", Task<object> () => Task.FromResult<object>(new FromResultDto()));
                                       app.MapGet("/valuefromresult", () => ValueTask.FromResult((object)new ValueFromResultDto()));
                                       app.MapGet("/newvaluetask", () => new ValueTask<object>(new NewValueTaskDto()));
                                       app.MapGet("/nestedtask", () => new ValueTask<object>(Task.FromResult<object>(new NestedTaskDto())));
                                       app.MapGet("/custom", object () => new CustomResult());
                                       app.MapGet("/nested", object () =>
                                       {
                                           Func<object> lambda = () => new InLambdaDto();
                                           object Inner() => new InLocalFunctionDto();
                                           _ = lambda;
                                           _ = Inner();
                                           return 1;
                                       });
                                       app.MapGet("/discard", (RequestDelegate)Handlers.Discard);

                                       static object Local() { return new LocalDto(); }
                                   }
                               }

                               internal static class Handlers
                               {
                                   internal static object Group() => new GroupDto();
                                   internal static async Task<object> Discard(HttpContext context) { await Task.Yield(); return new DiscardedDto(); }
                                   internal static object Unrouted() => new UnroutedDto();
                               }

                               internal sealed class CustomResult : IResult
                               {
                                   public int Id { get; set; }
                                   public Task ExecuteAsync(HttpContext context) => Task.CompletedTask;
                               }

                               [Route("items")]
                               public class ItemsController : ControllerBase
                               {
                                   [HttpGet("a")] public object A() => new CtlDto { Field = "x" };
                                   [HttpGet("result")] public ActionResult<object> Result() => new ActionResultDto();
                                   [HttpGet("newresult")] public ActionResult<object> NewResult() => new ActionResult<object>(new NewActionResultDto());
                                   [HttpGet("task")] public async Task<object> Later() { await Task.Yield(); return new CtlTaskDto(); }
                                   [NonAction] public object Helper() => new NonActionDto();
                               }
                               """
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);

        AssertBound(page,
        [
            ("M:Web.ObjDto.get_Q", true),
            ("M:Web.CtlDto.get_Field", true),
            ("M:Web.AsyncDto.get_Id", true),
            ("M:Web.EarlyDto.get_Id", true),
            ("M:Web.ValueTaskDto.get_Id", true),
            ("M:Web.GroupDto.get_Id", true),
            ("M:Web.LocalDto.get_Id", true),
            ("M:Web.CastDto.get_Id", true),
            ("M:Web.LeftDto.get_Id", true),
            ("M:Web.RightDto.get_Id", true),
            ("M:Web.ArmDto.get_Id", true),
            ("M:Web.FallbackDto.get_Id", true),
            ("M:Web.ActionResultDto.get_Id", true),
            ("M:Web.CtlTaskDto.get_Id", true),
            ("M:Web.ConvertedDto.get_Id", true),
            ("M:Web.FromResultDto.get_Id", true),
            ("M:Web.ValueFromResultDto.get_Id", true),
            ("M:Web.NewValueTaskDto.get_Id", true),
            ("M:Web.NestedTaskDto.get_Id", true),
            ("M:Web.NewActionResultDto.get_Id", true),
            ("M:Web.SourceDto.get_Id", false),
            ("M:Web.CustomResult.get_Id", false),
            ("M:Web.InLambdaDto.get_Id", false),
            ("M:Web.InLocalFunctionDto.get_Id", false),
            ("M:Web.DiscardedDto.get_Id", false),
            ("M:Web.UnroutedDto.get_Id", false),
            ("M:Web.NonActionDto.get_Id", false),
            ("M:Web.UnusedDto.get_Id", false),
            ("M:Web.AsyncDto.set_Id(System.Int32)", false)
        ]);
    }

    [Fact]
    public async Task ObjectReturnTypes_FollowVariablesAndHelperMethods()
    {
        CreateProject("Web", new Dictionary<string, string>
        {
            ["Dtos.cs"] = """
                          namespace Web;

                          internal class VariableDto { public int Id { get; set; } }
                          internal class ReassignedDto { public int Id { get; set; } }
                          internal class CoalescedDto { public int Id { get; set; } }
                          internal class CapturedDto { public int Id { get; set; } }
                          internal class VarTaskDto { public int Id { get; set; } }
                          internal class HelperDto { public int Id { get; set; } }
                          internal class HelperLocalDto { public int Id { get; set; } }
                          internal class ChainDto { public int Id { get; set; } }
                          internal class AsyncHelperDto { public int Id { get; set; } }
                          internal class ConfiguredDto { public int Id { get; set; } }
                          internal class PassedDto { public int Id { get; set; } }
                          internal class RecursiveDto { public int Id { get; set; } }
                          internal class CtlVariableDto { public int Id { get; set; } }
                          internal class CtlHelperDto { public int Id { get; set; } }
                          internal class OverheardDto { public int Id { get; set; } }
                          internal class UnreturnedDto { public int Id { get; set; } }
                          internal class IgnoredArgumentDto { public int Id { get; set; } }
                          internal class UncalledDto { public int Id { get; set; } }
                          """,
            ["Endpoints.cs"] = """
                               using System;
                               using System.Threading.Tasks;
                               using Microsoft.AspNetCore.Builder;
                               using Microsoft.AspNetCore.Mvc;

                               namespace Web;

                               internal static class Endpoints
                               {
                                   internal static void Map(WebApplication app)
                                   {
                                       object captured = new CapturedDto();
                                       app.MapGet("/variable", object () => { object result = new VariableDto(); return result; });
                                       app.MapGet("/reassigned", object (bool other) =>
                                       {
                                           object result = 1;
                                           if (other)
                                               result = new ReassignedDto();
                                           return result;
                                       });
                                       app.MapGet("/coalesced", object () => { object result = null; result ??= new CoalescedDto(); return result; });
                                       app.MapGet("/captured", object () => captured);
                                       app.MapGet("/vartask", () => { var task = Task.FromResult<object>(new VarTaskDto()); return task; });
                                       app.MapGet("/helper", object () => Helpers.Build());
                                       app.MapGet("/helperlocal", object () => BuildLocal());
                                       app.MapGet("/chain", Helpers.Chain);
                                       app.MapGet("/asynchelper", async Task<object> () => await Helpers.BuildAsync());
                                       app.MapGet("/configured", async Task<object> () => await Helpers.BuildConfiguredAsync().ConfigureAwait(false));
                                       app.MapGet("/passed", object () => Helpers.Pass(new PassedDto(), new IgnoredArgumentDto()));
                                       app.MapGet("/recursive", object () => Helpers.Recursive(3));
                                       app.MapGet("/unreturned", object () =>
                                       {
                                           object other = new UnreturnedDto();
                                           object overheard = Helpers.Overheard();
                                           return other == overheard;
                                       });

                                       static object BuildLocal() => new HelperLocalDto();
                                   }
                               }

                               internal static class Helpers
                               {
                                   internal static object Build() => new HelperDto();
                                   internal static object Chain() => First();
                                   private static object First() { object value = Second(); return value; }
                                   private static object Second() => new ChainDto();
                                   internal static async Task<object> BuildAsync() { await Task.Yield(); return new AsyncHelperDto(); }
                                   internal static async Task<object> BuildConfiguredAsync() { await Task.Yield(); return new ConfiguredDto(); }
                                   internal static object Pass(object value, object ignored) => value;
                                   internal static object Recursive(int depth) => depth == 0 ? new RecursiveDto() : Recursive(depth - 1);
                                   internal static object Overheard() => new OverheardDto();
                                   internal static object Uncalled() => new UncalledDto();
                               }

                               [Route("items")]
                               public class ItemsController : ControllerBase
                               {
                                   [HttpGet("variable")] public object Variable() { object result = new CtlVariableDto(); return result; }
                                   [HttpGet("helper")] public ActionResult<object> Helper() => Build();
                                   private object Build() => new CtlHelperDto();
                               }
                               """
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);

        AssertBound(page,
        [
            ("M:Web.VariableDto.get_Id", true),
            ("M:Web.ReassignedDto.get_Id", true),
            ("M:Web.CoalescedDto.get_Id", true),
            ("M:Web.CapturedDto.get_Id", true),
            ("M:Web.VarTaskDto.get_Id", true),
            ("M:Web.HelperDto.get_Id", true),
            ("M:Web.HelperLocalDto.get_Id", true),
            ("M:Web.ChainDto.get_Id", true),
            ("M:Web.AsyncHelperDto.get_Id", true),
            ("M:Web.ConfiguredDto.get_Id", true),
            ("M:Web.PassedDto.get_Id", true),
            ("M:Web.RecursiveDto.get_Id", true),
            ("M:Web.CtlVariableDto.get_Id", true),
            ("M:Web.CtlHelperDto.get_Id", true),
            ("M:Web.OverheardDto.get_Id", false),
            ("M:Web.UnreturnedDto.get_Id", false),
            ("M:Web.IgnoredArgumentDto.get_Id", false),
            ("M:Web.UncalledDto.get_Id", false)
        ]);
    }

    [Fact]
    public async Task ControllerActionReturnTypes_AreSerializationConvention()
    {
        CreateProject("Web", new Dictionary<string, string>
        {
            ["Items.cs"] = """
                           using Microsoft.AspNetCore.Mvc;

                           namespace Web;

                           public class PlainDto { public int Id { get; set; } }
                           public class ActionDto { public int Id { get; set; } }
                           public class AsyncDto { public int Id { get; set; } }
                           public class InheritedDto { public int Id { get; set; } }
                           public class NonActionDto { public int Id { get; set; } }

                           public abstract class Crud<T> : ControllerBase
                           {
                               [HttpGet("inherited")] public T Inherited() => default;
                           }

                           [Route("items")]
                           public class ItemsController : Crud<InheritedDto>
                           {
                               [HttpGet("plain")] public PlainDto Plain() => new();
                               [HttpGet("action")] public ActionResult<ActionDto> Action() => new ActionDto();
                               [HttpGet("async")] public async Task<IEnumerable<AsyncDto>> Async() { await Task.Yield(); return []; }
                               [NonAction] public NonActionDto Helper() => new();
                           }
                           """
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        Assert.Equal(
            ["P:Web.ActionDto.Id", "P:Web.AsyncDto.Id", "P:Web.InheritedDto.Id", "P:Web.PlainDto.Id"],
            store.GetAnnotations(snapshot)
                .Where(static a => a is { Kind: "serialization_contract", Value: "implicit_write" })
                .Select(static a => a.SymbolId.Split('|')[0])
                .Order(StringComparer.Ordinal));
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, true, false, false, 200, null);
        AssertVerdict(page, "M:Web.PlainDto.get_Id", DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention);
        AssertVerdict(page, "M:Web.NonActionDto.get_Id", DeadCandidateStatus.UncertainDead, DeadCandidateReason.PublicSurface);
    }

    [Fact]
    public async Task RouteHandlerParameters_BindOnlyWhatTheRequestFills()
    {
        CreateProject("Web", new Dictionary<string, string>
        {
            ["Dtos.cs"] = """
                          using Microsoft.AspNetCore.Http;

                          namespace Web;

                          internal class Inferred { public Inferred() { } public Inferred(int id) { } public int Id { get; set; } public Nested Child { get; set; } }
                          internal class Nested { public int Id { get; set; } }
                          internal class AnyVerb { public int Id { get; set; } }
                          internal class DeleteBody { public int Id { get; set; } }
                          internal class Form { public int Id { get; set; } }
                          internal class ListItem { public int Id { get; set; } }
                          internal class Named { public int Id { get; set; } }
                          internal class Deferred { public int Id { get; set; } }
                          internal class WithService { public int Id { get; set; } }
                          internal class InPack { public int Id { get; set; } }
                          internal class GetService { public int Id { get; set; } }
                          internal class MixedVerb { public int Id { get; set; } }
                          internal class ExplicitOther { public int Id { get; set; } }
                          internal class Discarded { public int Id { get; set; } }
                          internal class Unrouted { public int Id { get; set; } }
                          internal class InjectedDep { public int Id { get; set; } }
                          internal class PackEntity { public int Id { get; set; } }
                          internal record Positional(int Id);
                          internal class Parsed
                          {
                              public int Id { get; set; }
                              public static bool TryParse(string text, out Parsed value) { value = null; return false; }
                          }
                          internal class Async
                          {
                              public int Id { get; set; }
                              public static ValueTask<Async> BindAsync(HttpContext context) => default;
                          }
                          internal class ByProps { public ByProps() { } public int Id { get; set; } public int Hidden { get; private set; } }
                          internal class Store
                          {
                              private readonly InjectedDep _dep;
                              public Store(InjectedDep dep) { _dep = dep; }
                              public List<PackEntity> Rows { get; set; }
                          }
                          internal class Pack
                          {
                              public Pack(Store store, InPack body) { }
                              public Store Store { get; set; }
                              public InPack Body { get; set; }
                          }
                          """,
            ["Endpoints.cs"] = """
                               using Microsoft.AspNetCore.Builder;
                               using Microsoft.AspNetCore.Http;
                               using Microsoft.AspNetCore.Mvc;

                               namespace Web;

                               internal static class Endpoints
                               {
                                   internal static void Map(WebApplication app)
                                   {
                                       app.MapPost("/inferred", (Inferred body) => 1);
                                       app.MapPost("/positional", (Positional body) => 1);
                                       app.Map("/any", (AnyVerb body) => 1);
                                       app.MapDelete("/delete", ([FromBody] DeleteBody body) => 1);
                                       app.MapPost("/form", ([FromForm] Form form) => 1);
                                       app.MapPost("/list", (List<ListItem> items) => 1);
                                       app.MapPut("/named", Handlers.Named);
                                       app.MapPost("/with-service", (WithService body, Store store) => 1);
                                       app.MapGet("/props", ([AsParameters] ByProps props) => 1);
                                       app.MapPost("/pack", ([AsParameters] Pack pack) => 1);
                                       app.MapGet("/get", (GetService service) => 1);
                                       app.MapMethods("/mixed", ["GET", "POST"], (MixedVerb service) => 1);
                                       app.MapPost("/parsed", (Parsed value) => 1);
                                       app.MapPost("/async", (Async value) => 1);
                                       app.MapPost("/explicit", ([FromBody] Nested body, ExplicitOther service) => 1);
                                       app.MapPost("/discard", (RequestDelegate)Handlers.Discard);
                                       MapDeferred(app, "/deferred");
                                   }

                                   private static void MapDeferred(WebApplication app, string path) =>
                                       app.MapPatch(path, (Deferred body) => 1);
                               }

                               internal static class Handlers
                               {
                                   internal static int Named(Named body) => 1;
                                   internal static Task Discard(HttpContext context) => Task.FromResult(new Discarded());
                                   internal static int Unrouted(Unrouted body) => 1;
                               }
                               """
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);

        AssertBound(page,
        [
            ("M:Web.Inferred.set_Id(System.Int32)", true),
            ("M:Web.Nested.set_Id(System.Int32)", true),
            ("M:Web.AnyVerb.set_Id(System.Int32)", true),
            ("M:Web.DeleteBody.set_Id(System.Int32)", true),
            ("M:Web.Form.set_Id(System.Int32)", true),
            ("M:Web.ListItem.set_Id(System.Int32)", true),
            ("M:Web.Named.set_Id(System.Int32)", true),
            ("M:Web.Deferred.set_Id(System.Int32)", true),
            ("M:Web.WithService.set_Id(System.Int32)", true),
            ("M:Web.ByProps.set_Id(System.Int32)", true),
            ("M:Web.InPack.set_Id(System.Int32)", true),
            ("M:Web.GetService.set_Id(System.Int32)", false),
            ("M:Web.MixedVerb.set_Id(System.Int32)", false),
            ("M:Web.Parsed.set_Id(System.Int32)", false),
            ("M:Web.Async.set_Id(System.Int32)", false),
            ("M:Web.ExplicitOther.set_Id(System.Int32)", false),
            ("M:Web.Discarded.set_Id(System.Int32)", false),
            ("M:Web.Unrouted.set_Id(System.Int32)", false),
            ("M:Web.InjectedDep.set_Id(System.Int32)", false),
            ("M:Web.PackEntity.set_Id(System.Int32)", false),
            ("M:Web.Inferred.#ctor", true),
            ("M:Web.Inferred.#ctor(System.Int32)", false),
            ("M:Web.Positional.#ctor(System.Int32)", true),
            ("M:Web.ByProps.#ctor", true),
            ("M:Web.ByProps.set_Hidden(System.Int32)", false),
            ("M:Web.Pack.#ctor(Web.Store,Web.InPack)", true),
            ("M:Web.Pack.set_Body(Web.InPack)", false),
            ("M:Web.Store.#ctor(Web.InjectedDep)", false),
            ("M:Web.Store.set_Rows(System.Collections.Generic.List{Web.PackEntity})", false),
            ("M:Web.Inferred.get_Id", false)
        ]);
    }

    [Fact]
    public async Task ControllerActionParameters_BindOnlyWhatTheRequestFills()
    {
        CreateProject("Web", new Dictionary<string, string>
        {
            ["Items.cs"] = """
                           using Microsoft.AspNetCore.Mvc;

                           namespace Web;

                           public class BodyDto { public int Id { get; set; } }
                           public class QueryDto { public int Id { get; set; } }
                           public class PlainDto { public int Id { get; set; } }
                           public class InheritedDto { public int Id { get; set; } }
                           public class ServiceDto { public int Id { get; set; } }
                           public class NonActionDto { public int Id { get; set; } }
                           public class ParsedDto
                           {
                               public int Id { get; set; }
                               public static bool TryParse(string text, out ParsedDto value) { value = null; return false; }
                           }

                           public abstract class Crud<T> : ControllerBase
                           {
                               [HttpPost("inherited")] public int Create(T item) => 1;
                           }

                           [Route("items")]
                           public class ItemsController : Crud<InheritedDto>
                           {
                               [HttpPost("body")] public int Body([FromBody] BodyDto item) => 1;
                               [HttpGet("query")] public int Query([FromQuery] QueryDto item) => 1;
                               [HttpGet("plain")] public int Plain(PlainDto item) => 1;
                               [HttpGet("parsed")] public int Parsed(ParsedDto item) => 1;
                               [HttpPost("service")] public int Service([FromServices] ServiceDto service) => 1;
                               [NonAction] public int Helper(NonActionDto item) => 1;
                           }
                           """
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        Assert.Equal(
            ["P:Web.BodyDto.Id", "P:Web.InheritedDto.Id", "P:Web.PlainDto.Id", "P:Web.QueryDto.Id"],
            store.GetAnnotations(snapshot)
                .Where(static a => a is { Kind: "serialization_contract", Value: "implicit_read" })
                .Select(static a => a.SymbolId.Split('|')[0])
                .Order(StringComparer.Ordinal));
    }

    private static void AssertBound(DeadCandidatePage page, (string Id, bool Bound)[] expected)
    {
        var actual = page.Candidates.ToDictionary(static c => c.SymbolId.Split('|')[0], static c => $"{c.Status}/{c.Reason}");
        var wrong = expected
            .Select(row => (row.Id,
                Expected: row.Bound
                    ? $"{DeadCandidateStatus.UncertainDead}/{DeadCandidateReason.SerializationConvention}"
                    : $"{DeadCandidateStatus.ProvedDead}/{DeadCandidateReason.NoIncomingLiveEdges}",
                Actual: actual.GetValueOrDefault(row.Id, "absent")))
            .Where(static row => row.Expected != row.Actual)
            .Select(static row => $"{row.Id}: expected {row.Expected}, got {row.Actual}")
            .ToList();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    private static void AssertVerdict(DeadCandidatePage page, string docCommentId, string status, string reason)
    {
        var candidate = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == docCommentId);
        Assert.True(candidate.Status == status && candidate.Reason == reason,
            $"{docCommentId}: expected {status}/{reason}, got {candidate.Status}/{candidate.Reason}");
    }
}
