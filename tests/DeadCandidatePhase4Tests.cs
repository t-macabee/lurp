using Lurp.Storage;

namespace Lurp.Tests;

public sealed class DeadCandidatePhase4Tests : IntegrationTestBase
{
    [Fact]
    public async Task SerializationCallbacksFollowTheRulesOfEachSerializer()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["App.cs"] = """
                         using System.Runtime.Serialization;
                         using System.Text.Json.Serialization;

                         namespace Sample;

                         internal class Dto
                         {
                             [Newtonsoft.Json.Serialization.OnError]
                             private void ErrorHandler(StreamingContext context, Newtonsoft.Json.Serialization.ErrorContext error) { }

                             [OnDeserialized]
                             private static void StaticCallback(StreamingContext context) { }
                         }

                         internal class Callbacked : IJsonOnSerialized
                         {
                             public void OnSerialized() { }
                         }
                         """
        }, ["Newtonsoft.Json@13.0.3"]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var annotations = store.GetAnnotations(snapshot).Where(a => a.Kind == "serialization_contract").ToArray();
        Assert.Equal(2, annotations.Length);
        Assert.Contains(annotations, a => a.SymbolId == ResolveSymbolId(snapshot, "global::Sample.Dto.ErrorHandler"));
        Assert.Contains(annotations, a => a.SymbolId == ResolveSymbolId(snapshot, "global::Sample.Callbacked.OnSerialized"));
        Assert.DoesNotContain(annotations, a => a.SymbolId == ResolveSymbolId(snapshot, "global::Sample.Dto.StaticCallback"));

        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);
        CheckVerdict("global::Sample.Dto.ErrorHandler", DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention);
        CheckVerdict("global::Sample.Dto.StaticCallback", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
        CheckVerdict("global::Sample.Callbacked.OnSerialized", DeadCandidateStatus.UncertainDead, DeadCandidateReason.ExternalInterfaceImplementation);

        void CheckVerdict(string fqn, string status, string reason)
        {
            var id = ResolveSymbolId(snapshot, fqn);
            var candidate = Assert.Single(page.Candidates, c => c.SymbolId == id);
            Assert.Equal(status, candidate.Status);
            Assert.Equal(reason, candidate.Reason);
        }
    }

    [Theory]
    [InlineData("internal")]
    [InlineData("public")]
    public async Task RuntimeConventionsTakePrecedenceOverPublicSurface(string accessibility)
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["App.cs"] = $$"""
                         namespace Sample;
                         internal class Context { public int Set { get; } }
                         internal class Entity { public Entity() {} internal int Value { get; set; } }
                         internal class Configuration { public Configuration() {} }
                         internal class UnmodeledHandler { public UnmodeledHandler() {} }
                         internal class Serializer
                         {
                             public Serializer() {}
                             private void OnRead() {}
                             private void Unused() {}
                         }
                         {{accessibility}} class Options
                         {
                             public Options() {}
                             public int Value { get; set; }
                             public int Field;
                             public void Unused() {}
                         }
                         internal class Service { public Service() {} }
                         internal class Handler { public Handler() {} public void Handle() {} }
                         {{accessibility}} class Controller { public Controller() {} public void Action() {} }
                         """
        });

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, $"global::Sample.{name}");
        store.SaveAnnotations(snapshot,
        [
            new(Id("UnmodeledHandler"), "unmodeled_mediatr_pattern", "fixture", "src/App/App.cs"),
            new(Id("Serializer.OnRead"), "serialization_contract", "included", "src/App/App.cs"),
            new(SymbolId.Compose("M:Sample.Serializer.#ctor", SymbolId.Parse(Id("Serializer")).AssemblyIdentity),
                "serialization_contract", "included", "src/App/App.cs"),
            new(Id("Options"), "options_binding", "configured", "src/App/App.cs"),
            new(Id("Controller"), "framework_activation", "mvc_controller", "src/App/App.cs")
        ]);
        store.SaveEdges(snapshot,
        [
            Edge(Id("Context.Set"), Id("Entity"), EdgeKind.MapsTo),
            Edge(Id("Configuration"), Id("Entity"), EdgeKind.MapsTo),
            Edge(Id("Context"), Id("Service"), EdgeKind.Registers),
            Edge(Id("Context"), Id("Handler.Handle"), EdgeKind.Handles)
        ]);

        var includePublic = accessibility == "public";
        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, includePublic, false, false, 200, null);
        Check(DeadCandidateReason.EfConvention, "P:Context.Set", "T:Configuration", "M:Configuration.#ctor",
            "M:Entity.#ctor",
            "P:Entity.Value", "M:Entity.get_Value", "M:Entity.set_Value(System.Int32)");
        Check(DeadCandidateReason.SerializationConvention, "M:Serializer.#ctor", "M:Serializer.OnRead");
        Check(DeadCandidateReason.FrameworkConvention, "T:UnmodeledHandler", "M:UnmodeledHandler.#ctor",
            "M:Options.#ctor", "P:Options.Value", "M:Options.get_Value", "M:Options.set_Value(System.Int32)",
            "F:Options.Field", "M:Service.#ctor", "M:Handler.#ctor", "M:Controller.#ctor");
        Check(includePublic ? DeadCandidateReason.PublicSurface : DeadCandidateReason.NoIncomingLiveEdges, "M:Options.Unused");
        Check(DeadCandidateReason.NoIncomingLiveEdges, "M:Serializer.Unused");
        if (includePublic)
        {
            var defaultPage = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);
            Assert.DoesNotContain(defaultPage.Candidates, c =>
                c.SymbolId.Split('|')[0] is "M:Sample.Controller.#ctor" or "M:Sample.Options.set_Value(System.Int32)");
        }

        void Check(string reason, params string[] expected)
        {
            foreach (var name in expected)
            {
                var docId = $"{name[..2]}Sample.{name[2..]}";
                var candidate = Assert.Single(page.Candidates, c => c.SymbolId.Split('|')[0] == docId);
                Assert.Equal(reason, candidate.Reason);
                Assert.Equal(reason == DeadCandidateReason.NoIncomingLiveEdges
                    ? DeadCandidateStatus.ProvedDead : DeadCandidateStatus.UncertainDead, candidate.Status);
            }
        }

        static EdgeRecord Edge(string source, string target, EdgeKind kind) => new()
        {
            SourceSymbolId = source,
            TargetSymbolId = target,
            Kind = kind.ToString(),
            Provenance = Provenance.FrameworkDerived,
            ExtractorVersion = "fixture"
        };
    }

    /// <summary>
    ///     C# specification, records: Equals, GetHashCode and the copy constructor use every instance field,
    ///     PrintMembers reads public instance fields and properties, Deconstruct reads positional properties. None of
    ///     them reads a static member or an indexer, calls a setter, or calls another method of the record.
    /// </summary>
    [Fact]
    public async Task RecordDataMembersAreNotProvedDead()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["App.cs"] = """
                         namespace Sample;
                         internal sealed record Positional(int Value);
                         internal readonly record struct ValueRecord(int Value);
                         internal sealed record Nominal
                         {
                             internal int Field;
                             public int Value { get { return 1; } set { } }
                             internal static int Shared { get { return 1; } }
                             internal int this[int index] { get { return index; } }
                             internal void Unused() {}
                         }
                         internal sealed record Dead(int Value);
                         internal sealed class Plain { internal int Value { get { return 1; } } }
                         public static class Use
                         {
                             public static object Go() => new object[]
                             {
                                 new Positional(1), new ValueRecord(1), new Nominal(), new Plain()
                             };
                         }
                         """
        });

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var actual = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null).Candidates
            .Select(c => $"{SymbolId.DocCommentIdOf(c.SymbolId)} {c.Status} {c.Reason}").ToArray();

        const string uncertain = $"{DeadCandidateStatus.UncertainDead} {DeadCandidateReason.FrameworkConvention}";
        const string dead = $"{DeadCandidateStatus.ProvedDead} {DeadCandidateReason.NoIncomingLiveEdges}";
        string[] expected =
        [
            $"F:Sample.Nominal.Field {uncertain}",
            $"M:Sample.Dead.#ctor(System.Int32) {dead}",
            $"M:Sample.Nominal.Unused {dead}",
            $"M:Sample.Nominal.get_Item(System.Int32) {dead}",
            $"M:Sample.Nominal.get_Shared {dead}",
            $"M:Sample.Nominal.get_Value {uncertain}",
            $"M:Sample.Nominal.set_Value(System.Int32) {dead}",
            $"M:Sample.Plain.get_Value {dead}",
            $"P:Sample.Dead.Value {uncertain}",
            $"P:Sample.Nominal.Item(System.Int32) {dead}",
            $"P:Sample.Nominal.Shared {dead}",
            $"P:Sample.Nominal.Value {uncertain}",
            $"P:Sample.Plain.Value {dead}",
            $"P:Sample.Positional.Value {uncertain}",
            $"P:Sample.ValueRecord.Value {uncertain}",
            $"T:Sample.Dead {dead}"
        ];
        Assert.Equal(expected, actual.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task PublicRecordDataMembersUseFrameworkConventionWhenIncluded()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["App.cs"] = """
                         namespace Sample;
                         public sealed record OrderDto(int Id)
                         {
                             public int Field;
                             public int Value { get { return 1; } set { } }
                             public void Unused() {}
                         }
                         """
        });

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        var defaultPage = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);
        Assert.Empty(defaultPage.Candidates);

        var publicPage = store.GetDeadCandidatesPage(snapshot, null, null, null, true, false, false, 200, null);
        var actual = publicPage.Candidates
            .Select(c => $"{SymbolId.DocCommentIdOf(c.SymbolId)} {c.Status} {c.Reason}")
            .Order(StringComparer.Ordinal)
            .ToArray();

        const string framework = $"{DeadCandidateStatus.UncertainDead} {DeadCandidateReason.FrameworkConvention}";
        const string surface = $"{DeadCandidateStatus.UncertainDead} {DeadCandidateReason.PublicSurface}";
        string[] expected =
        [
            $"F:Sample.OrderDto.Field {framework}",
            $"M:Sample.OrderDto.#ctor(System.Int32) {surface}",
            $"M:Sample.OrderDto.Unused {surface}",
            $"M:Sample.OrderDto.get_Value {framework}",
            $"M:Sample.OrderDto.set_Value(System.Int32) {surface}",
            $"P:Sample.OrderDto.Id {framework}",
            $"P:Sample.OrderDto.Value {framework}",
            $"T:Sample.OrderDto {surface}"
        ];
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task LinkedDeclarationsShareLivenessAndPreferTheOwningProject()
    {
        const string path = "src/ZOwner/Shared.cs";
        CreateProject("ZOwner", new Dictionary<string, string>
        {
            ["Shared.cs"] = """
                            namespace Shared;
                            internal class Helper
                            {
                                internal static void Used() {}
                                internal static void Recursive() => Recursive();
                                internal static int Value { get; set; }
                            }
                            """
        }, msbuildProperties: new Dictionary<string, string> { ["AssemblyName"] = "ZOwner.Assembly" });
        CreateProject("AConsumer", new Dictionary<string, string>
        {
            ["Consumer.cs"] = """
                              namespace Shared;
                              internal class Consumer
                              {
                                  internal void Use() => Helper.Used();
                                  internal int Read() => Helper.Value;
                              }
                              """
        });
        var csproj = Path.Combine(TestDir, "src", "AConsumer", "AConsumer.csproj");
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace("</Project>",
            """<ItemGroup><Compile Include="../ZOwner/Shared.cs" Link="Shared.cs" /></ItemGroup></Project>"""));

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        var owner = store.GetDeadCandidatesPage(snapshot, "ZOwner.Assembly", null, "Method", false, false, false, 200, null);
        var lowerCaseOwner = store.GetDeadCandidatesPage(snapshot, "zowner.assembly", null, "Method", false, false, false, 200, null);
        Assert.NotEmpty(owner.Candidates);
        Assert.Equal(owner.Candidates.Select(c => c.SymbolId), lowerCaseOwner.Candidates.Select(c => c.SymbolId));
        var ownerDeadMethods = owner.Candidates.Where(c => c.Status == DeadCandidateStatus.ProvedDead)
            .Select(c => SymbolId.DocCommentIdOf(c.SymbolId)).ToArray();
        Assert.Equal(["M:Shared.Helper.Recursive", "M:Shared.Helper.set_Value(System.Int32)"], ownerDeadMethods);
        Assert.DoesNotContain(owner.Candidates, c => SymbolId.DocCommentIdOf(c.SymbolId) is
            "M:Shared.Helper.Used" or "M:Shared.Helper.get_Value");

        var ownerTypes = store.GetDeadCandidatesPage(snapshot, "ZOwner.Assembly", null, "Type", false, false, false, 200, null);
        Assert.Empty(ownerTypes.Candidates);
        Assert.Contains("|ZOwner.Assembly,", store.NavigateToLocation(path, 4, snapshot)!.SymbolId);

        OutlineCursor? cursor = null;
        var entries = new List<string>();
        do
        {
            var page = store.GetDeclarationsOutline(path, snapshot, false, 1, cursor)!;
            Assert.Equal(6, page.TotalCount);
            entries.Add(Assert.Single(page.Items).SymbolId);
            cursor = page.NextCursor is { } next
                ? Assert.IsType<OutlineCursor>(OutlineCursor.TryDecode(next))
                : null;
        } while (cursor != null);
        Assert.Equal(6, entries.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(6, entries.Count);
        Assert.All(entries, id => Assert.Contains("|ZOwner.Assembly,", id));
    }

    [Fact]
    public async Task LinkedDeclarationsShareConventionEvidence()
    {
        CreateProject("ZOwner", new Dictionary<string, string>
        {
            ["Shared.cs"] = """
                            namespace Shared;
                            internal class RunConfig { public RunConfig() {} }
                            internal class PlainConfig { public PlainConfig() {} }
                            internal class Dto { public int Value { get; set; } }
                            """
        });
        CreateProject("AConsumer", new Dictionary<string, string>
        {
            ["Consumer.cs"] = """
                              namespace Shared;
                              [System.AttributeUsage(System.AttributeTargets.Class)]
                              internal sealed class UseConfigAttribute : System.Attribute
                              {
                                  public UseConfigAttribute(System.Type type) {}
                              }
                              [UseConfig(typeof(RunConfig))]
                              internal class Consumer
                              {
                                  internal object? Read(string json) => System.Text.Json.JsonSerializer.Deserialize<Dto>(json);
                              }
                              """
        });
        var csproj = Path.Combine(TestDir, "src", "AConsumer", "AConsumer.csproj");
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace("</Project>",
            """<ItemGroup><Compile Include="../ZOwner/Shared.cs" Link="Shared.cs" /></ItemGroup></Project>"""));

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        foreach (var project in new[] { "AConsumer", "ZOwner" })
        {
            var page = store.GetDeadCandidatesPage(snapshot, project, null, null, false, false, false, 200, null);
            Check("M:Shared.RunConfig.#ctor", DeadCandidateStatus.UncertainDead, DeadCandidateReason.FrameworkConvention);
            Check("P:Shared.Dto.Value", DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention);
            Check("M:Shared.Dto.set_Value(System.Int32)", DeadCandidateStatus.UncertainDead, DeadCandidateReason.SerializationConvention);
            Check("M:Shared.Dto.get_Value", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
            Check("M:Shared.PlainConfig.#ctor", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);

            void Check(string docId, string status, string reason)
            {
                var candidate = Assert.Single(page.Candidates, c => SymbolId.DocCommentIdOf(c.SymbolId) == docId);
                Assert.Equal($"{project} {docId} {status} {reason}", $"{project} {docId} {candidate.Status} {candidate.Reason}");
            }
        }
    }

    [Theory]
    [InlineData("AOwner", "ZConsumer")]
    [InlineData("ZOwner", "AConsumer")]
    public async Task LinkedDeclarationsShareUnmodeledAssemblyScanVerdict(string owner, string consumer)
    {
        CreateProject(owner, new Dictionary<string, string>
        {
            ["Shared.cs"] = """
                            namespace S;
                            internal interface IScanTarget { }
                            internal class ScanTargetWorker : IScanTarget { public ScanTargetWorker() { } }
                            internal abstract class AbstractWorker { }
                            """
        });
        CreateProject(consumer, new Dictionary<string, string>
        {
            ["Consumer.cs"] = """
                              using Microsoft.Extensions.DependencyInjection;
                              namespace S;
                              public static class Setup
                              {
                                  public static void Add(IServiceCollection services) =>
                                      services.Scan(x => x.FromAssemblyOf<IScanTarget>()
                                          .AddClasses(c => c.AssignableTo<IScanTarget>()).AsImplementedInterfaces());
                              }
                              """
        }, packageReferences: ["Scrutor@4.2.2", "Microsoft.Extensions.DependencyInjection@9.0.0"]);
        LinkFile(consumer, owner, "Shared.cs");
        RestoreSolution();

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        foreach (var project in new[] { owner, consumer })
        {
            var page = store.GetDeadCandidatesPage(snapshot, project, null, null, false, false, false, 200, null);
            foreach (var docId in new[] { "T:S.ScanTargetWorker", "M:S.ScanTargetWorker.#ctor" })
            {
                var candidate = CheckVerdict(page, project, docId, DeadCandidateStatus.Unresolved, DeadCandidateReason.BindingIncompleteness);
                var uncertainty = Assert.Single(candidate.Uncertainties);
                Assert.Contains($"assembly scan of {consumer} ", uncertainty.Description, StringComparison.Ordinal);
                Assert.Contains(candidate.SymbolId, uncertainty.SymbolIds);
            }

            CheckVerdict(page, project, "T:S.AbstractWorker", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
        }
    }

    [Theory]
    [InlineData("AExe", "ZLib")]
    [InlineData("ZExe", "ALib")]
    public async Task LinkedDeclarationsShareEntryPointVerdict(string exe, string library)
    {
        CreateProject(exe, new Dictionary<string, string>
        {
            ["Tool.cs"] = """
                          namespace S;
                          internal static class Tool
                          {
                              private static void Main() { }
                              private static void Unused() { }
                          }
                          """
        }, msbuildProperties: new Dictionary<string, string> { ["OutputType"] = "Exe" });
        CreateProject(library, new Dictionary<string, string>
        {
            ["Library.cs"] = "namespace S; internal static class Library { }"
        });
        LinkFile(library, exe, "Tool.cs");

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        foreach (var project in new[] { exe, library })
        {
            var page = store.GetDeadCandidatesPage(snapshot, project, null, null, false, false, false, 200, null);
            CheckVerdict(page, project, "T:S.Tool", DeadCandidateStatus.UncertainDead, DeadCandidateReason.EntryPointConvention);
            CheckVerdict(page, project, "M:S.Tool.Main", DeadCandidateStatus.UncertainDead, DeadCandidateReason.EntryPointConvention);
            CheckVerdict(page, project, "M:S.Tool.Unused", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
        }
    }

    [Theory]
    [InlineData("AOwner", "ZConsumer")]
    [InlineData("ZOwner", "AConsumer")]
    public async Task LinkedDeclarationsShareProjectBindingIncompleteness(string owner, string consumer)
    {
        CreateProject(owner, new Dictionary<string, string>
        {
            ["Shared.cs"] = "namespace S; internal class Shared { internal void Unused() { } }",
            ["OwnerOnly.cs"] = "namespace S; internal class OwnerOnly { internal void Unused() { } }"
        });
        CreateProject(consumer, new Dictionary<string, string>
        {
            ["Consumer.cs"] = "namespace S; internal class Consumer { }"
        }, msbuildProperties: new Dictionary<string, string> { ["AssemblyName"] = $"{consumer}.Assembly" });
        LinkFile(consumer, owner, "Shared.cs");

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        store.SaveBindingIncompleteness(snapshot,
        [
            new BindingIncompletenessRecord(consumer, null, BindingIncompletenessReason.AnalyzerLoadFailed, 2, "0.0.0")
        ]);

        var expected = BindingIncompletenessReason.Describe(BindingIncompletenessReason.AnalyzerLoadFailed, 2, consumer);
        foreach (var project in new[] { owner, $"{consumer}.Assembly" })
        {
            var page = store.GetDeadCandidatesPage(snapshot, project, null, null, false, false, false, 200, null);
            foreach (var docId in new[] { "T:S.Shared", "M:S.Shared.Unused" })
            {
                var candidate = CheckVerdict(page, project, docId, DeadCandidateStatus.Unresolved, DeadCandidateReason.BindingIncompleteness);
                var uncertainty = Assert.Single(candidate.Uncertainties);
                Assert.Equal(expected, uncertainty.Description);
                Assert.Equal([candidate.SymbolId], uncertainty.SymbolIds);
            }
        }

        var ownerPage = store.GetDeadCandidatesPage(snapshot, owner, null, null, false, false, false, 200, null);
        CheckVerdict(ownerPage, owner, "M:S.OwnerOnly.Unused", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
    }

    [Theory]
    [InlineData("AOwner", "ZConsumer")]
    [InlineData("ZOwner", "AConsumer")]
    public async Task LinkedDeclarationsShareExternalMemberVerdict(string owner, string consumer)
    {
        CreateProject(owner, new Dictionary<string, string>
        {
            ["Shared.cs"] = """
                            namespace S;
                            internal class Worker
                            #if CONSUMER
                                : System.IDisposable
                            #endif
                            {
                                public void Dispose() { }
                                public void Idle() { }
                            }
                            """
        });
        CreateProject(consumer, new Dictionary<string, string>
        {
            ["Consumer.cs"] = "namespace S; internal class Consumer { }"
        }, msbuildProperties: new Dictionary<string, string> { ["DefineConstants"] = "CONSUMER" });
        LinkFile(consumer, owner, "Shared.cs");

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        foreach (var project in new[] { owner, consumer })
        {
            var page = store.GetDeadCandidatesPage(snapshot, project, null, null, false, false, false, 200, null);
            CheckVerdict(page, project, "M:S.Worker.Dispose", DeadCandidateStatus.UncertainDead, DeadCandidateReason.ExternalInterfaceImplementation);
            CheckVerdict(page, project, "M:S.Worker.Idle", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
        }
    }

    [Theory]
    [InlineData("AOwner", "ZConsumer")]
    [InlineData("ZOwner", "AConsumer")]
    public async Task LinkedDeclarationsSharePublicSurfaceVerdict(string owner, string consumer)
    {
        CreateProject(owner, new Dictionary<string, string>
        {
            ["Friendly.cs"] = """
                              namespace S;
                              internal static class Friendly
                              {
                                  internal static void Help() { }
                                  private static void Hidden() { }
                              }
                              """,
            ["OwnerOnly.cs"] = "namespace S; internal static class OwnerOnly { internal static void Unused() { } }"
        });
        CreateProject(consumer, new Dictionary<string, string>
        {
            ["Consumer.cs"] = """[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Outside")]"""
        });
        LinkFile(consumer, owner, "Friendly.cs");

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        string[] exposed = ["T:S.Friendly", "M:S.Friendly.Help"];
        foreach (var project in new[] { owner, consumer })
        {
            var defaultPage = store.GetDeadCandidatesPage(snapshot, project, null, null, false, false, false, 200, null);
            Assert.DoesNotContain(defaultPage.Candidates, c => exposed.Contains(SymbolId.DocCommentIdOf(c.SymbolId)));
            CheckVerdict(defaultPage, project, "M:S.Friendly.Hidden", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);

            var publicPage = store.GetDeadCandidatesPage(snapshot, project, null, null, true, false, false, 200, null);
            foreach (var docId in exposed)
                CheckVerdict(publicPage, project, docId, DeadCandidateStatus.UncertainDead, DeadCandidateReason.PublicSurface);
        }

        var ownerPage = store.GetDeadCandidatesPage(snapshot, owner, null, null, false, false, false, 200, null);
        CheckVerdict(ownerPage, owner, "M:S.OwnerOnly.Unused", DeadCandidateStatus.ProvedDead, DeadCandidateReason.NoIncomingLiveEdges);
    }

    private void LinkFile(string project, string sourceProject, string fileName)
    {
        var csproj = Path.Combine(TestDir, "src", project, $"{project}.csproj");
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace("</Project>",
            $"""<ItemGroup><Compile Include="../{sourceProject}/{fileName}" Link="{fileName}" /></ItemGroup></Project>"""));
    }

    private static DeadCandidateEntry CheckVerdict(DeadCandidatePage page, string project, string docId, string status, string reason)
    {
        var candidate = Assert.Single(page.Candidates, c => SymbolId.DocCommentIdOf(c.SymbolId) == docId);
        Assert.Equal($"{project} {docId} {status} {reason}", $"{project} {docId} {candidate.Status} {candidate.Reason}");
        return candidate;
    }
}
