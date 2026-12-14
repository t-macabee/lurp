using Lurp.Adapters;
using Lurp.Storage;
using Lurp.Workspace;
using Microsoft.Data.Sqlite;

namespace Lurp.Tests;

/// <summary>
///     Phase 1 adapter golden tests. Framework-based edges are asserted against a
///     persisted snapshot (Pattern A) except the Serialization edge, whose target is
///     an external type (System.String) and is therefore dropped by the snapshot
///     orphan filter — that one is asserted at extractor level (Pattern B).
/// </summary>
public sealed partial class GoldenAdapterTests : IntegrationTestBase
{
    private const string AspNetCoreFramework = "Microsoft.AspNetCore.App";

    private static readonly string[] RouteTargetFqns =
    [
        "global::App.ProbeController.AbstractAction",
        "global::App.ProbeController.PublicInstance"
    ];

    [Fact]
    public async Task AspNetCoreAdapter_ControllerActionProducesRoutesTo()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["ItemsController.cs"] = """
                                         using Microsoft.AspNetCore.Mvc;

                                         namespace App;

                                         [Route("api/[controller]")]
                                         public class ItemsController : ControllerBase
                                         {
                                             [HttpGet("{id}")]
                                             public Item Get(int id) => new Item();
                                         }

                                         public class Item
                                         {
                                             public int Id { get; set; }
                                         }
                                         """
            },
            frameworkReferences: [AspNetCoreFramework]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var routes = QueryEdges(snapshotId, "RoutesTo", Provenance.FrameworkDerived);
        var route = Assert.Single(routes);
        Assert.Equal("route://GET /api/Items/{id}", route.SourceSymbolId);
        Assert.Equal(ResolveSymbolId(snapshotId, "global::App.ItemsController.Get"), route.TargetSymbolId);
        Assert.Equal(new AspNetCoreAdapter().Version, route.ExtractorVersion);
        // Line 7: "    [HttpGet("{id}")]" (col 4) through line 8: "    public Item Get(int id) => new Item();" (col 42).
        Assert.Equal((7, 4, 8, 42),
            (route.SourceStartLine, route.SourceStartColumn, route.SourceEndLine, route.SourceEndColumn));

        // Boundary membership is recorded in snapshot_graph_nodes (D153).
        await using (var connection = new SqliteConnection($"Data Source={DbPath}"))
        {
            connection.Open();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @snapshotId AND node_id = @nodeId;";
            command.Parameters.AddWithValue("@snapshotId", snapshotId);
            command.Parameters.AddWithValue("@nodeId", "route://GET /api/Items/{id}");
            var actual = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(1L, actual);
        }
    }

    [Fact]
    public async Task AspNetCoreAdapter_RouteIds_AreTheRoutesAspNetCoreBuilds()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Controllers.cs"] = """
                                     using System.Threading.Tasks;
                                     using Microsoft.AspNetCore.Mvc;

                                     namespace App;

                                     [Route("api/[controller]")]
                                     public class UsersController : ControllerBase
                                     {
                                         [HttpGet("{id}")]
                                         public int Get(int id) => 1;

                                         [HttpGet("a")]
                                         [HttpGet("b")]
                                         public int Two() => 1;

                                         [HttpGet("~/root")]
                                         public int Root() => 1;

                                         [HttpHead("h")]
                                         public int Head() => 1;

                                         public int Plain() => 1;

                                         [AcceptVerbs("get", "POST", Route = "v")]
                                         public int Verbs() => 1;

                                         [HttpPost]
                                         [Route("both")]
                                         public int Both() => 1;

                                         [ActionName("Renamed")]
                                         [HttpGet("[action]")]
                                         public int Named() => 1;

                                         [HttpGet("[action]")]
                                         public Task<int> LoadAsync() => Task.FromResult(1);

                                         [HttpGet("[area]/x")]
                                         public int NoArea() => 1;
                                     }

                                     [Area("Admin")]
                                     [Route("[area]/[controller]")]
                                     public class PanelController : ControllerBase
                                     {
                                         [HttpGet("")]
                                         public int Index() => 1;
                                     }
                                     """
            },
            frameworkReferences: [AspNetCoreFramework]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var routes = QueryEdges(snapshotId, "RoutesTo", Provenance.FrameworkDerived);
        var expectedVersion = new AspNetCoreAdapter().Version;
        Assert.All(routes, r => Assert.Equal(expectedVersion, r.ExtractorVersion));

        var actual = routes
            .Select(r => (r.SourceSymbolId, r.TargetSymbolId))
            .OrderBy(p => p.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(p => p.TargetSymbolId, StringComparer.Ordinal)
            .ToArray();

        var expected = new (string Source, string Target)[]
            {
                ("route://GET /api/Users/{id}", ResolveSymbolId(snapshotId, "global::App.UsersController.Get")),
                ("route://GET /api/Users/a", ResolveSymbolId(snapshotId, "global::App.UsersController.Two")),
                ("route://GET /api/Users/b", ResolveSymbolId(snapshotId, "global::App.UsersController.Two")),
                ("route://GET /root", ResolveSymbolId(snapshotId, "global::App.UsersController.Root")),
                ("route://HEAD /api/Users/h", ResolveSymbolId(snapshotId, "global::App.UsersController.Head")),
                ("route://ANY /api/Users", ResolveSymbolId(snapshotId, "global::App.UsersController.Plain")),
                ("route://GET /api/Users/v", ResolveSymbolId(snapshotId, "global::App.UsersController.Verbs")),
                ("route://POST /api/Users/v", ResolveSymbolId(snapshotId, "global::App.UsersController.Verbs")),
                ("route://POST /api/Users/both", ResolveSymbolId(snapshotId, "global::App.UsersController.Both")),
                ("route://GET /api/Users/Renamed", ResolveSymbolId(snapshotId, "global::App.UsersController.Named")),
                ("route://GET /api/Users/Load", ResolveSymbolId(snapshotId, "global::App.UsersController.LoadAsync")),
                ("route://GET /Admin/Panel", ResolveSymbolId(snapshotId, "global::App.PanelController.Index"))
            }
            .OrderBy(p => p.Source, StringComparer.Ordinal)
            .ThenBy(p => p.Target, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task AspNetCoreAdapter_ControllerRuleAndInheritedActions_FollowAspNetCore()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Base.cs"] = """
                              using Microsoft.AspNetCore.Mvc;

                              namespace App;

                              [Route("api/[controller]")]
                              public abstract class ApiBase : ControllerBase
                              {
                                  [HttpGet("ping")]
                                  public int Ping() => 1;
                              }
                              """,
                ["Orders.cs"] = """
                                using Microsoft.AspNetCore.Mvc;

                                namespace App;

                                public class OrdersController : ApiBase
                                {
                                    [HttpGet("list")]
                                    public int List() => 1;
                                }

                                public class CustomersController : ApiBase
                                {
                                }
                                """,
                ["Others.cs"] = """
                                using Microsoft.AspNetCore.Mvc;

                                namespace App.Fake
                                {
                                    public class Controller { }
                                }

                                namespace App
                                {
                                    [Route("poco")]
                                    public class PocoController
                                    {
                                        public int Hello() => 1;
                                    }

                                    [Controller]
                                    [Route("attr")]
                                    public class ByAttr
                                    {
                                        public int Hi() => 1;
                                    }

                                    [NonController]
                                    [Route("nc")]
                                    public class NotOneController : ControllerBase
                                    {
                                        public int X() => 1;
                                    }

                                    [Route("int")]
                                    internal class InternalController : ControllerBase
                                    {
                                        public int I() => 1;
                                    }

                                    [Route("gen")]
                                    public class GenericController<T> : ControllerBase
                                    {
                                        public int G() => 1;
                                    }

                                    public class Outer
                                    {
                                        [Route("n")]
                                        public class NestedController : ControllerBase
                                        {
                                            public int N() => 1;
                                        }
                                    }

                                    [Route("fake")]
                                    public class FakeUser : App.Fake.Controller
                                    {
                                        public int F() => 1;
                                    }
                                }
                                """
            },
            frameworkReferences: [AspNetCoreFramework]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var routes = QueryEdges(snapshotId, "RoutesTo", Provenance.FrameworkDerived);
        var actual = routes
            .Select(r => (r.SourceSymbolId, r.TargetSymbolId))
            .OrderBy(p => p.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(p => p.TargetSymbolId, StringComparer.Ordinal)
            .ToArray();

        var expected = new (string Source, string Target)[]
            {
                ("route://GET /api/Orders/list", ResolveSymbolId(snapshotId, "global::App.OrdersController.List")),
                ("route://GET /api/Orders/ping", ResolveSymbolId(snapshotId, "global::App.ApiBase.Ping")),
                ("route://GET /api/Customers/ping", ResolveSymbolId(snapshotId, "global::App.ApiBase.Ping")),
                ("route://ANY /poco", ResolveSymbolId(snapshotId, "global::App.PocoController.Hello")),
                ("route://ANY /attr", ResolveSymbolId(snapshotId, "global::App.ByAttr.Hi"))
            }
            .OrderBy(p => p.Source, StringComparer.Ordinal)
            .ThenBy(p => p.Target, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expected, actual);

        var ordersPing = Assert.Single(routes, r => r.SourceSymbolId == "route://GET /api/Orders/ping");
        var customersPing = Assert.Single(routes, r => r.SourceSymbolId == "route://GET /api/Customers/ping");
        Assert.EndsWith("Orders.cs", ordersPing.SourceDocumentPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("Orders.cs", customersPing.SourceDocumentPath, StringComparison.OrdinalIgnoreCase);
    }

    // Regression: a class-level [Route] used to give every ordinary method a RoutesTo
    // edge, including private helpers and protected overrides. The expected set follows
    // ASP.NET Core 10's DefaultApplicationModelProvider.IsAction for the same methods.
    [Fact]
    public async Task AspNetCoreAdapter_OnlyActionMethodsGetRoutesTo()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["ProbeController.cs"] = """
                                         using System;
                                         using Microsoft.AspNetCore.Mvc;

                                         namespace App;

                                         public abstract class BaseProbe : ControllerBase
                                         {
                                             protected abstract int GetId();
                                             public abstract int AbstractAction();
                                             [NonAction] public virtual int NonActionOnBase() => 1;
                                         }

                                         [Route("api/probe")]
                                         public class ProbeController : BaseProbe, IDisposable
                                         {
                                             public int PublicInstance() => 1;
                                             public static int PublicStatic() => 1;
                                             private static bool PrivateStatic() => true;
                                             protected override int GetId() => 1;
                                             public override int AbstractAction() => 1;
                                             public override int NonActionOnBase() => 2;
                                             [NonAction] public int NonActionMethod() => 1;
                                             public int Generic<T>() => 1;
                                             public override string ToString() => "";
                                             public void Dispose() { }
                                             internal int InternalMethod() => 1;
                                         }
                                         """
            },
            frameworkReferences: [AspNetCoreFramework]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var routed = QueryEdges(snapshotId, "RoutesTo", Provenance.FrameworkDerived)
            .Select(e => e.TargetSymbolId)
            .Order(StringComparer.Ordinal)
            .ToList();
        var expected = RouteTargetFqns
            .Select(fqn => ResolveSymbolId(snapshotId, fqn))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(expected, routed);
    }

    [Fact]
    public async Task AspNetCoreAdapter_SilentHttpMethodAndSubclassedHttpGet_ProduceExpectedRoutes()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Controller.cs"] = """
                                    using Microsoft.AspNetCore.Mvc;

                                    namespace App;

                                    public sealed class CustomGetAttribute : HttpGetAttribute
                                    {
                                        public CustomGetAttribute(string template) : base(template) { }
                                    }

                                    [Route("api/[controller]")]
                                    public class MixedController : ControllerBase
                                    {
                                        [HttpGet]
                                        [HttpPost("x")]
                                        public int Mixed() => 1;

                                        [CustomGet("custom")]
                                        public int Custom() => 2;
                                    }
                                    """
            },
            frameworkReferences: [AspNetCoreFramework]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var mixedId = ResolveSymbolId(snapshotId, "global::App.MixedController.Mixed");
        var customId = ResolveSymbolId(snapshotId, "global::App.MixedController.Custom");
        var routes = QueryEdges(snapshotId, "RoutesTo", Provenance.FrameworkDerived)
            .Select(e => (e.SourceSymbolId, e.TargetSymbolId))
            .OrderBy(e => e.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(e => e.TargetSymbolId, StringComparer.Ordinal)
            .ToList();

        var expected = new (string Source, string Target)[]
            {
                ("route://GET /api/Mixed", mixedId),
                ("route://GET /api/Mixed/custom", customId),
                ("route://POST /api/Mixed/x", mixedId)
            }
            .OrderBy(e => e.Source, StringComparer.Ordinal)
            .ThenBy(e => e.Target, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(expected, routes);
    }

    [Fact]
    public async Task DependencyInjectionAdapter_AddScopedProducesRegisters()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Registration.cs"] = """
                                      using Microsoft.Extensions.DependencyInjection;

                                      namespace App;

                                      public interface IService { }
                                      public class Service : IService { }

                                      public static class Registration
                                      {
                                          public static void Configure(IServiceCollection services)
                                          {
                                              services.AddScoped<IService, Service>();
                                          }
                                      }
                                      """
            },
            frameworkReferences: [AspNetCoreFramework]);

        var snapshotId = await RunFullIndexAsync(DbPath);

        var registers = QueryEdges(snapshotId, "Registers", Provenance.FrameworkDerived);
        Assert.Equal(2, registers.Count);

        // Registration site anchors source to the enclosing method.
        Assert.Contains(registers, e =>
            e.SourceSymbolId == ResolveSymbolId(snapshotId, "global::App.Registration.Configure") &&
            e.TargetSymbolId == ResolveSymbolId(snapshotId, "global::App.Service"));

        // The interface-to-implementation relation is emitted as a second Registers edge.
        Assert.Contains(registers, e =>
            e.SourceSymbolId == ResolveSymbolId(snapshotId, "global::App.IService") &&
            e.TargetSymbolId == ResolveSymbolId(snapshotId, "global::App.Service"));

        foreach (var edge in registers)
        {
            Assert.Equal(new DependencyInjectionAdapter().Version, edge.ExtractorVersion);
            // Line 11: "        services.AddScoped<IService, Service>();" -> invocation spans col 8..47.
            Assert.Equal((11, 8, 11, 47),
                (edge.SourceStartLine, edge.SourceStartColumn, edge.SourceEndLine, edge.SourceEndColumn));
        }
    }

    /// <summary>
    ///     D8, S02-F8: top-level statements are owned by the compiler-made entry point, which Roslyn
    ///     displays as <c>&lt;top-level-statements-entry-point&gt;</c> of the type <c>Program</c>; a
    ///     lambda in a top-level statement is owned by the same entry point.
    /// </summary>
    [Fact]
    public async Task DependencyInjectionAdapter_TopLevelStatementAddScopedProducesRegisters()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Service.cs"] = """
                                 namespace App;

                                 public interface IService { }
                                 public class Service : IService { }
                                 public interface IK { }
                                 public class K : IK { }
                                 """,
                ["Program.cs"] = """
                                 using System;
                                 using Microsoft.Extensions.DependencyInjection;
                                 using App;

                                 IServiceCollection services = null!;
                                 services.AddScoped<IService, Service>();
                                 Action<IServiceCollection> configure = s => s.AddScoped<IK, K>();
                                 configure(services);
                                 """
            },
            frameworkReferences: [AspNetCoreFramework],
            msbuildProperties: new Dictionary<string, string> { ["OutputType"] = "Exe" });

        var snapshotId = await RunFullIndexAsync(DbPath);

        var entryPointId = ResolveSymbolId(snapshotId, "global::Program.<top-level-statements-entry-point>");
        var serviceId = ResolveSymbolId(snapshotId, "global::App.Service");
        var kId = ResolveSymbolId(snapshotId, "global::App.K");
        var expected = new[]
        {
            (entryPointId, serviceId),
            (ResolveSymbolId(snapshotId, "global::App.IService"), serviceId),
            (entryPointId, kId),
            (ResolveSymbolId(snapshotId, "global::App.IK"), kId)
        }.Order().ToList();

        var registers = QueryEdges(snapshotId, "Registers", Provenance.FrameworkDerived);
        Assert.Equal(expected, registers.Select(e => (e.SourceSymbolId, e.TargetSymbolId)).Order().ToList());
        Assert.All(registers, edge => Assert.Equal(new DependencyInjectionAdapter().Version, edge.ExtractorVersion));
    }

    /// <summary>
    ///     D28: a scan outside the modeled chain (here <c>AsSelf</c>) gives one placeholder for the
    ///     scanned assembly, from the Scan call. The placeholder is a Convention graph node. The
    ///     project App has the SDK default identity (version 1.0.0.0, neutral culture, no key).
    /// </summary>
    [Fact]
    public async Task DIConventionMatcher_UnmodeledScanProducesConventionPlaceholder()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Registration.cs"] = """
                                      using Microsoft.Extensions.DependencyInjection;
                                      using Scrutor;

                                      namespace App;

                                      public class App
                                      {
                                      }

                                      public static class Registration
                                      {
                                          public static void Configure(IServiceCollection services)
                                          {
                                              services.Scan(scan => scan
                                                  .FromAssemblyOf<App>()
                                                  .AddClasses()
                                                  .AsSelf()
                                                  .WithScopedLifetime());
                                          }
                                      }
                                      """
            },
            ["Scrutor@4.2.2"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var registers = QueryEdges(snapshotId, "Registers", Provenance.Convention);
        var edge = Assert.Single(registers);
        Assert.Equal(ResolveSymbolId(snapshotId, "global::App.Registration.Configure"), edge.SourceSymbolId);
        Assert.Equal("convention:assembly_scan:App, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", edge.TargetSymbolId);
        Assert.Equal(new DependencyInjectionAdapter().Version, edge.ExtractorVersion);

        // Boundary membership is recorded in snapshot_graph_nodes (D153).
        await using (var connection = new SqliteConnection($"Data Source={DbPath}"))
        {
            connection.Open();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @snapshotId AND node_id = @nodeId;";
            command.Parameters.AddWithValue("@snapshotId", snapshotId);
            command.Parameters.AddWithValue("@nodeId", edge.TargetSymbolId);
            var actual = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(1L, actual);
        }
    }

    [Fact]
    public async Task MediatRAdapter_RequestHandlerProducesHandles()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Ping.cs"] = """
                              using MediatR;

                              namespace App;

                              public class Ping : IRequest<string> { }

                              public class PingHandler : IRequestHandler<Ping, string>
                              {
                                  public Task<string> Handle(Ping request, CancellationToken ct) => Task.FromResult("pong");
                              }
                              """
            },
            ["MediatR@12.4.1"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var handles = QueryEdges(snapshotId, "Handles", Provenance.FrameworkDerived);
        var edge = Assert.Single(handles);
        Assert.Equal(ResolveSymbolId(snapshotId, "global::App.Ping"), edge.SourceSymbolId);
        Assert.Equal(ResolveSymbolId(snapshotId, "global::App.PingHandler.Handle"), edge.TargetSymbolId);
        Assert.Equal(new MediatRAdapter().Version, edge.ExtractorVersion);
        // Line 8: "    public Task<string> Handle(Ping request, CancellationToken ct) => Task.FromResult(\"pong\");" -> col 4..94.
        Assert.Equal((8, 4, 8, 94),
            (edge.SourceStartLine, edge.SourceStartColumn, edge.SourceEndLine, edge.SourceEndColumn));
    }

    [Fact]
    public async Task MediatRAdapter_Handles_TargetsTheImplementationOfEachInterface()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Handlers.cs"] = """
                                  using System.Threading;
                                  using System.Threading.Tasks;
                                  using MediatR;

                                  namespace App;

                                  public record Ping : IRequest<string>;
                                  public record Pong : IRequest<string>;

                                  public class Multi : IRequestHandler<Ping, string>, IRequestHandler<Pong, string>
                                  {
                                      public Task<string> Handle(Ping request, CancellationToken cancellationToken) => Task.FromResult("ping");
                                      public Task<string> Handle(Pong request, CancellationToken cancellationToken) => Task.FromResult("pong");
                                  }

                                  public record Q : IRequest;

                                  public class ExplicitHandler : IRequestHandler<Q>
                                  {
                                      Task IRequestHandler<Q>.Handle(Q request, CancellationToken cancellationToken) => Task.CompletedTask;
                                  }

                                  public record N : INotification;

                                  public abstract class BaseN<T> : INotificationHandler<T> where T : INotification
                                  {
                                      public Task Handle(T notification, CancellationToken cancellationToken) => Task.CompletedTask;
                                  }

                                  public class NHandler : BaseN<N> { }
                                  """
            },
            ["MediatR@12.4.1"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var handles = QueryEdges(snapshotId, "Handles", Provenance.FrameworkDerived);
        var expectedVersion = new MediatRAdapter().Version;
        Assert.All(handles, h => Assert.Equal(expectedVersion, h.ExtractorVersion));

        string FindSymbolId(Func<IndexedSymbolInfo, string, bool> predicate)
        {
            using var store = OpenStore(DbPath);
            try
            {
                foreach (var id in store.GetSymbolIdsInSnapshot(snapshotId))
                {
                    var info = store.GetSymbolInfo(id, snapshotId);
                    if (info != null && predicate(info, id))
                        return id;
                }
            }
            finally
            {
                store.Close();
            }

            throw new InvalidOperationException("Matching symbol not found.");
        }

        var pingHandleId = FindSymbolId((info, id) => info.FullyQualifiedName == "global::App.Multi.Handle" && id.Contains("App.Ping", StringComparison.Ordinal));
        var pongHandleId = FindSymbolId((info, id) => info.FullyQualifiedName == "global::App.Multi.Handle" && id.Contains("App.Pong", StringComparison.Ordinal));
        var explicitHandleId = FindSymbolId((info, _) => info.FullyQualifiedName != null && info.FullyQualifiedName.StartsWith("global::App.ExplicitHandler.", StringComparison.Ordinal) && info.FullyQualifiedName.EndsWith(".Handle", StringComparison.Ordinal));
        var baseNHandleId = FindSymbolId((info, _) => info.FullyQualifiedName != null && info.FullyQualifiedName.StartsWith("global::App.BaseN", StringComparison.Ordinal) && info.FullyQualifiedName.EndsWith(".Handle", StringComparison.Ordinal));

        var actual = handles
            .Select(h => (h.SourceSymbolId, h.TargetSymbolId))
            .OrderBy(p => p.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(p => p.TargetSymbolId, StringComparer.Ordinal)
            .ToArray();

        var expected = new (string Source, string Target)[]
            {
                (ResolveSymbolId(snapshotId, "global::App.Ping"), pingHandleId),
                (ResolveSymbolId(snapshotId, "global::App.Pong"), pongHandleId),
                (ResolveSymbolId(snapshotId, "global::App.Q"), explicitHandleId),
                (ResolveSymbolId(snapshotId, "global::App.N"), baseNHandleId)
            }
            .OrderBy(p => p.Source, StringComparer.Ordinal)
            .ThenBy(p => p.Target, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expected, actual);

        var nId = ResolveSymbolId(snapshotId, "global::App.N");
        var nEdge = Assert.Single(handles, h => h.SourceSymbolId == nId);
        Assert.EndsWith("Handlers.cs", nEdge.SourceDocumentPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EfCoreAdapter_DbContextDbSetProducesMapsTo()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Blogging.cs"] = """
                                  using Microsoft.EntityFrameworkCore;

                                  namespace App;

                                  public class Blog
                                  {
                                      public int Id { get; set; }
                                      public string? Name { get; set; }
                                  }

                                  public class AppDbContext : DbContext
                                  {
                                      public DbSet<Blog> Blogs { get; set; } = null!;
                                  }
                                  """
            },
            ["Microsoft.EntityFrameworkCore@10.0.1"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var mapsTo = QueryEdges(snapshotId, "MapsTo", Provenance.FrameworkDerived);
        var blog = ResolveSymbolId(snapshotId, "global::App.Blog");
        Assert.Equal(2, mapsTo.Count);
        Assert.Contains(mapsTo, edge => edge.SourceSymbolId == ResolveSymbolId(snapshotId, "global::App.AppDbContext.Blogs"));
        Assert.Contains(mapsTo, edge => edge.SourceSymbolId == ResolveSymbolId(snapshotId, "global::App.AppDbContext"));
        Assert.All(mapsTo, edge =>
        {
            Assert.Equal(blog, edge.TargetSymbolId);
            Assert.Equal(new EfCoreAdapter().Version, edge.ExtractorVersion);
        });
    }

    [Fact]
    public async Task EfCoreAdapter_InheritedGenericDbSetsMapOnlySolutionEntities()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["BaseContext.cs"] = """
                                     using Microsoft.EntityFrameworkCore;

                                     namespace App;

                                     public class BaseContext<T> : DbContext where T : class
                                     {
                                         public DbSet<T> Items { get; set; } = null!;
                                         public DbSet<System.Tuple<int>> ExternalItems { get; set; } = null!;
                                         private DbSet<HiddenWidget> PrivateItems { get; set; } = null!;
                                         public static DbSet<HiddenWidget> StaticItems { get; set; } = null!;
                                     }

                                     public class IntermediateContext<T> : BaseContext<T> where T : class;
                                     public class HiddenWidget;
                                     """,
                ["AppContext.cs"] = """
                                    namespace App;

                                    public class AppContext : IntermediateContext<Widget>;
                                    public class Widget;
                                    """
            },
            ["Microsoft.EntityFrameworkCore@10.0.1"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var dbSetId = ResolveSymbolId(snapshotId, "global::App.BaseContext<T>.Items");
        var mapsTo = QueryEdges(snapshotId, "MapsTo", Provenance.FrameworkDerived);
        Assert.DoesNotContain(mapsTo, e => e.SourceSymbolId == dbSetId);
        var edge = Assert.Single(mapsTo, e => e.SourceSymbolId == ResolveSymbolId(snapshotId, "global::App.AppContext"));
        Assert.Equal(ResolveSymbolId(snapshotId, "global::App.Widget"), edge.TargetSymbolId);
        Assert.EndsWith("AppContext.cs", edge.SourceDocumentPath, StringComparison.Ordinal);
        Assert.Equal(2, edge.SourceStartLine);
        Assert.DoesNotContain(mapsTo, e => e.TargetSymbolId.Contains("System.Tuple", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EfCoreAdapter_HasQueryFilterProducesQueryFilterAnnotation()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Blogging.cs"] = """
                                  using Microsoft.EntityFrameworkCore;

                                  namespace App;

                                  public class Blog
                                  {
                                      public int Id { get; set; }
                                      public bool IsDeleted { get; set; }
                                  }

                                  public class AppDbContext : DbContext
                                  {
                                      public DbSet<Blog> Blogs { get; set; } = null!;

                                      protected override void OnModelCreating(ModelBuilder modelBuilder)
                                      {
                                          modelBuilder.Entity<Blog>().HasQueryFilter(b => !b.IsDeleted);
                                      }
                                  }
                                  """
            },
            ["Microsoft.EntityFrameworkCore@10.0.1"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var blogId = ResolveSymbolId(snapshotId, "global::App.Blog");

        using (var store = OpenStore(DbPath))
        {
            var constraints = store.GetAnnotations(snapshotId)
                .Where(a => a.Kind == "ef_query_filter_constraint")
                .ToList();

            var annotation = Assert.Single(constraints);
            Assert.Equal(blogId, annotation.SymbolId);
            Assert.Equal("Blog: HasQueryFilter: b => !b.IsDeleted", annotation.Value);
            Assert.EndsWith("Blogging.cs", annotation.DocumentPath);
        }
    }

    [Fact]
    public async Task EfCoreAdapter_ModelBuilderAndConfigurations_GiveTheSameFacts()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Data.cs"] = """
                              using System.Collections.Generic;
                              using Microsoft.EntityFrameworkCore;

                              namespace App;

                              public class Blog
                              {
                                  public int Id { get; set; }
                                  public string Url { get; set; } = "";
                                  public List<Post> Posts { get; set; } = new();
                              }

                              public class Post
                              {
                                  public int Id { get; set; }
                                  public string Title { get; set; } = "";
                                  public Blog Blog { get; set; } = null!;
                              }

                              public class Tag
                              {
                                  public int Id { get; set; }
                                  public bool Hidden { get; set; }
                              }

                              public class Author
                              {
                                  public int Id { get; set; }
                              }

                              public class AppDb : DbContext
                              {
                                  public DbSet<Blog> Blogs { get; set; } = null!;

                                  protected override void OnModelCreating(ModelBuilder modelBuilder)
                                  {
                                      modelBuilder.Entity<Post>().HasIndex(p => p.Title).HasDatabaseName("IX_Title");
                                      modelBuilder.Entity<Blog>().HasIndex(b => b.Url).IsUnique();
                                      modelBuilder.Entity<Post>().HasIndex(p => new { p.Title, p.Id }).IsUnique().HasDatabaseName("UX_Post");
                                      modelBuilder.Entity<Blog>().HasMany(b => b.Posts).WithOne(p => p.Blog);
                                  }
                              }
                              """,
                ["Config.cs"] = """
                                using Microsoft.EntityFrameworkCore;
                                using Microsoft.EntityFrameworkCore.Metadata.Builders;

                                namespace App;

                                public class TwoConfig : IEntityTypeConfiguration<Tag>, IEntityTypeConfiguration<Author>
                                {
                                    public void Configure(EntityTypeBuilder<Tag> b)
                                    {
                                        b.HasQueryFilter(t => !t.Hidden);
                                    }

                                    public void Configure(EntityTypeBuilder<Author> b)
                                    {
                                    }
                                }

                                public class BlogConfig : IEntityTypeConfiguration<Blog>
                                {
                                    public void Configure(EntityTypeBuilder<Blog> b)
                                    {
                                        b.HasMany(x => x.Posts).WithOne();
                                    }
                                }
                                """
            },
            ["Microsoft.EntityFrameworkCore.Relational@10.0.13"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var appDbId = ResolveSymbolId(snapshotId, "global::App.AppDb");
        var appDbBlogsId = ResolveSymbolId(snapshotId, "global::App.AppDb.Blogs");
        var blogId = ResolveSymbolId(snapshotId, "global::App.Blog");
        var postId = ResolveSymbolId(snapshotId, "global::App.Post");
        var tagId = ResolveSymbolId(snapshotId, "global::App.Tag");
        var authorId = ResolveSymbolId(snapshotId, "global::App.Author");
        var twoConfigId = ResolveSymbolId(snapshotId, "global::App.TwoConfig");
        var blogConfigId = ResolveSymbolId(snapshotId, "global::App.BlogConfig");

        var mapsTo = QueryEdges(snapshotId, "MapsTo", Provenance.FrameworkDerived)
            .Select(e => (e.SourceSymbolId, e.TargetSymbolId))
            .OrderBy(p => p.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(p => p.TargetSymbolId, StringComparer.Ordinal)
            .ToList();
        var expectedMapsTo = new (string SourceSymbolId, string TargetSymbolId)[]
            {
                (appDbBlogsId, blogId),
                (appDbId, postId),
                (appDbId, blogId),
                (twoConfigId, tagId),
                (twoConfigId, authorId),
                (blogConfigId, blogId)
            }
            .OrderBy(p => p.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(p => p.TargetSymbolId, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(expectedMapsTo, mapsTo);

        var refs = QueryEdges(snapshotId, "References", Provenance.FrameworkDerived)
            .Select(e => (e.SourceSymbolId, e.TargetSymbolId))
            .OrderBy(p => p.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(p => p.TargetSymbolId, StringComparer.Ordinal)
            .ToList();
        var expectedRefs = new (string SourceSymbolId, string TargetSymbolId)[]
            {
                (appDbId, postId),
                (blogConfigId, postId)
            }
            .OrderBy(p => p.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(p => p.TargetSymbolId, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(expectedRefs, refs);

        using var store = OpenStore(DbPath);
        var annotations = store.GetAnnotations(snapshotId)
            .Select(a => (a.SymbolId, a.Kind, a.Value, File: Path.GetFileName(a.DocumentPath)))
            .OrderBy(a => a.SymbolId, StringComparer.Ordinal)
            .ThenBy(a => a.Kind, StringComparer.Ordinal)
            .ThenBy(a => a.Value, StringComparer.Ordinal)
            .ToList();
        var expectedAnnotations = new (string SymbolId, string Kind, string Value, string? File)[]
            {
                (blogId, "ef_unique_index_constraint", "Blog(Url)", "Data.cs"),
                (postId, "ef_unique_index_constraint", "Post(Title, Id) name=UX_Post", "Data.cs"),
                (tagId, "ef_query_filter_constraint", "Tag: HasQueryFilter: t => !t.Hidden", "Config.cs")
            }
            .OrderBy(a => a.SymbolId, StringComparer.Ordinal)
            .ThenBy(a => a.Kind, StringComparer.Ordinal)
            .ThenBy(a => a.Value, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(expectedAnnotations, annotations);
    }

    [Fact]
    public async Task SerializationAdapter_RecordsTheWireContractOfEachMember()
    {
        var test = new SerializationAdapterExtractorTest();
        try
        {
            var extraction = await test.ExtractAsync(
                new Dictionary<string, string>
                {
                    ["Contract.cs"] = """
                                      using System.Collections.Generic;
                                      using System.Runtime.Serialization;
                                      using System.Text.Json.Serialization;

                                      namespace App;

                                      public class Inner { }

                                      public class Dto
                                      {
                                          [JsonPropertyName("a")]
                                          public Inner A { get; set; } = new();

                                          [System.Text.Json.Serialization.JsonPropertyName("b")]
                                          public Inner B { get; set; } = new();

                                          [JsonIgnore]
                                          public Inner C { get; set; } = new();

                                          public Inner D { get; set; } = new();

                                          [JsonInclude]
                                          internal int E;

                                          [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                                          public string? F { get; set; }

                                          [JsonIgnore]
                                          [JsonPropertyName("g")]
                                          public int G { get; set; }

                                          [JsonIgnore(Condition = JsonIgnoreCondition.Always)]
                                          public int H { get; set; }

                                          [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
                                          public int I { get; set; }
                                      }

                                      public record RDto([property: JsonPropertyName("x")] int X);

                                      [DataContract]
                                      public class DcDto
                                      {
                                          [DataMember(Name = "w")]
                                          public int W { get; set; }

                                          [DataMember]
                                          public int V { get; set; }

                                          [IgnoreDataMember]
                                          public int U { get; set; }
                                      }

                                      public class Order { }

                                      [JsonSerializable(typeof(List<Order>))]
                                      internal partial class Ctx { }
                                      """
                },
                runAdapters: true);

            var annotations = extraction.Result.Annotations
                .Where(a => a.Kind == "serialization_contract")
                .Select(a => (a.SymbolId, a.Value))
                .OrderBy(a => a.SymbolId, StringComparer.Ordinal)
                .ThenBy(a => a.Value, StringComparer.Ordinal)
                .ToList();

            var expectedAnnotations = new (string SymbolId, string Value)[]
                {
                    (extraction.ResolveId("global::App.Dto.A"), "name=a"),
                    (extraction.ResolveId("global::App.Dto.B"), "name=b"),
                    (extraction.ResolveId("global::App.Dto.C"), "ignored"),
                    (extraction.ResolveId("global::App.Dto.E"), "included"),
                    (extraction.ResolveId("global::App.Dto.F"), "included"),
                    (extraction.ResolveId("global::App.Dto.G"), "ignored"),
                    (extraction.ResolveId("global::App.Dto.H"), "ignored"),
                    (extraction.ResolveId("global::App.Dto.I"), "included"),
                    (extraction.ResolveId("global::App.RDto.X"), "name=x"),
                    (extraction.ResolveId("global::App.DcDto.W"), "name=w"),
                    (extraction.ResolveId("global::App.DcDto.V"), "included"),
                    (extraction.ResolveId("global::App.DcDto.U"), "ignored")
                }
                .OrderBy(a => a.SymbolId, StringComparer.Ordinal)
                .ThenBy(a => a.Value, StringComparer.Ordinal)
                .ToList();
            Assert.Equal(expectedAnnotations, annotations);

            var serializationVersion = new SerializationAdapter().Version;
            var adapterEdges = extraction.Result.Edges
                .Where(e => e.ExtractorVersion == serializationVersion)
                .ToList();
            Assert.Equal(2, adapterEdges.Count);
            Assert.All(adapterEdges, e =>
            {
                Assert.Equal("References", e.Kind);
                Assert.Equal(Provenance.FrameworkDerived, e.Provenance);
                Assert.Equal(extraction.ResolveId("global::App.Ctx"), e.SourceSymbolId);
            });
            Assert.Contains(adapterEdges, e => e.TargetSymbolId.StartsWith("T:System.Collections.Generic.List`1|", StringComparison.Ordinal));
            Assert.Contains(adapterEdges, e => e.TargetSymbolId == extraction.ResolveId("global::App.Order"));
        }
        finally
        {
            test.Dispose();
        }
    }

    [Fact]
    public async Task SerializationAdapter_IgnoresAttributesTheSerializerIgnores()
    {
        var test = new SerializationAdapterExtractorTest();
        try
        {
            var extraction = await test.ExtractAsync(
                new Dictionary<string, string>
                {
                    ["Contract.cs"] = """
                                      using System.Runtime.Serialization;

                                      namespace App;

                                      public class NoContract
                                      {
                                          [DataMember]
                                          internal int A { get; set; }

                                          [System.Text.Json.Serialization.JsonPropertyName("b")]
                                          internal int B { get; set; }

                                          [IgnoreDataMember]
                                          public int C { get; set; }
                                      }

                                      [DataContract]
                                      public class WithContract
                                      {
                                          [DataMember]
                                          internal int D { get; set; }

                                          [DataMember]
                                          public static int Count { get; set; }

                                          [System.Text.Json.Serialization.JsonPropertyName("static")]
                                          public static int StaticJson { get; set; }
                                      }
                                      """
                },
                runAdapters: true);

            var annotations = extraction.Result.Annotations
                .Where(a => a.Kind == "serialization_contract")
                .Select(a => (a.SymbolId, a.Value))
                .OrderBy(a => a.SymbolId, StringComparer.Ordinal)
                .ThenBy(a => a.Value, StringComparer.Ordinal)
                .ToList();

            var expected = new (string SymbolId, string Value)[]
                {
                    (extraction.ResolveId("global::App.NoContract.C"), "ignored"),
                    (extraction.ResolveId("global::App.WithContract.D"), "included")
                }
                .OrderBy(a => a.SymbolId, StringComparer.Ordinal)
                .ThenBy(a => a.Value, StringComparer.Ordinal)
                .ToList();
            Assert.Equal(expected, annotations);
        }
        finally
        {
            test.Dispose();
        }
    }

    [Fact]
    public async Task SerializationAdapter_ReadsNewtonsoftAttributes()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["N1.cs"] = """
                            using Newtonsoft.Json;

                            namespace App;

                            public class N1
                            {
                                [JsonProperty("n")]
                                public int A { get; set; }

                                [JsonProperty]
                                private int B { get; set; }

                                [Newtonsoft.Json.JsonIgnore]
                                public int C { get; set; }

                                [JsonProperty("static")]
                                public static int Static { get; set; }
                            }
                            """
            },
            ["Newtonsoft.Json@13.0.3"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        using var store = OpenStore(DbPath);
        var annotations = store.GetAnnotations(snapshotId)
            .Where(a => a.Kind == "serialization_contract")
            .Select(a => (a.SymbolId, a.Value))
            .OrderBy(a => a.SymbolId, StringComparer.Ordinal)
            .ThenBy(a => a.Value, StringComparer.Ordinal)
            .ToList();

        var expected = new (string SymbolId, string Value)[]
            {
                (ResolveSymbolId(snapshotId, "global::App.N1.A"), "name=n"),
                (ResolveSymbolId(snapshotId, "global::App.N1.B"), "included"),
                (ResolveSymbolId(snapshotId, "global::App.N1.C"), "ignored"),
                (ResolveSymbolId(snapshotId, "global::App.N1.Static"), "name=static")
            }
            .OrderBy(a => a.SymbolId, StringComparer.Ordinal)
            .ThenBy(a => a.Value, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(expected, annotations);
    }

    [Fact]
    public async Task TestAdapter_TestProjectProducesTestedBy()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Calculator.cs"] = """
                                    namespace App;

                                    public class Calculator
                                    {
                                        public int Add(int a, int b) => a + b;
                                    }
                                    """
            });

        CreateProject("App.Tests",
            new Dictionary<string, string>
            {
                ["CalculatorTests.cs"] = """
                                         using Xunit;

                                         public class CalculatorTests
                                         {
                                             [Fact]
                                             public void Add()
                                             {
                                                 new App.Calculator().Add(1, 2);
                                             }
                                         }
                                         """
            },
            projectReferences: ["App"],
            packageReferences: ["xunit@2.9.3"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.FrameworkDerived);
        var edge = Assert.Single(testedBy);
        Assert.Equal(ResolveSymbolId(snapshotId, "global::App.Calculator"), edge.SourceSymbolId);
        Assert.Equal(ResolveSymbolId(snapshotId, "global::CalculatorTests.Add"), edge.TargetSymbolId);
        Assert.Equal(new TestAdapter().Version, edge.ExtractorVersion);
        // Line 4: "    [Fact]" (col 4) through line 8: "    }" (col 5).
        Assert.Equal((4, 4, 8, 5),
            (edge.SourceStartLine, edge.SourceStartColumn, edge.SourceEndLine, edge.SourceEndColumn));
    }

    [Fact]
    public async Task Phase3_TestAdapter_ExcludesExternalTypesBeforePersistence()
    {
        var test = new TestAdapterExtractorTest();
        try
        {
            var extraction = await test.ExtractAsync(
                new Dictionary<string, string>
                {
                    ["FullyQualifiedTests.cs"] = """
                                                 using Xunit;

                                                 public class FullyQualifiedTests
                                                 {
                                                     [Fact]
                                                     public void UsesFullyQualifiedName()
                                                     {
                                                         System.Linq.Enumerable.Range(0, 1);
                                                         Xunit.Assert.NotNull("external");
                                                     }
                                                 }
                                                 """
                },
                projectName: "App.Tests",
                runAdapters: true);

            var testedBy = extraction.EdgesOf("TestedBy", Provenance.FrameworkDerived);

            Assert.Empty(testedBy);
        }
        finally
        {
            test.Dispose();
        }
    }

    // ── R5 characterization tests ──────────────────────────────────────

    [Fact]
    public async Task Phase3_MediatR_StreamHandlerProducesHandles()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["StreamPing.cs"] = """
                                    using MediatR;

                                    namespace App;

                                    public class StreamPing : IStreamRequest<string> { }

                                    public class StreamPingHandler : IStreamRequestHandler<StreamPing, string>
                                    {
                                        public IAsyncEnumerable<string> Handle(StreamPing request, CancellationToken ct)
                                            => AsyncEnumerable.Empty<string>();
                                    }
                                    """
            },
            ["MediatR@12.4.1"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var handle = Assert.Single(QueryEdges(snapshotId, "Handles", Provenance.FrameworkDerived));
        Assert.Equal(ResolveSymbolId(snapshotId, "global::App.StreamPing"), handle.SourceSymbolId);
        Assert.Equal(ResolveSymbolId(snapshotId, "global::App.StreamPingHandler.Handle"), handle.TargetSymbolId);
        Assert.Empty(QueryEdges(snapshotId, "Registers", Provenance.FrameworkDerived));
        using var store = OpenStore(DbPath);
        Assert.DoesNotContain(store.GetAnnotations(snapshotId), a =>
            a is { Kind: "unmodeled_mediatr_pattern", Value: "IStreamRequestHandler" });
    }

    /// <summary>
    ///     Characterization (R5): <see cref="DeclaredBoundaries.Known" /> registry
    ///     contains exactly the expected entries. This is a lightweight staleness
    ///     check — if a new boundary is added or removed, this test forces a
    ///     conscious update.
    /// </summary>
    [Fact]
    public void DeclaredBoundaries_RegistryContainsExpectedEntries()
    {
        var expectedIds = new[]
        {
            "aspnetcore_other_endpoints",
            "di_external_extension",
            "di_hosted_service",
            "di_options",
            "ef_convention",
            "http_pipeline_tests",
            "intermediate_redirect_not_applied",
            "masstransit_consumer",
            "mediatr_exception_handler",
            "mediatr_pipeline_behavior",
            "mediatr_pre_post_processor",
            "mediatr_stream_handler",
            "minimal_api_endpoints",
            "multi_target_union",
            "non_csharp_projects",
            "razor_blazor",
            "shape_similarity",
            "source_generators",
            "static_abstract_dispatch"
        };

        var actualIds = DeclaredBoundaries.Known.Select(e => e.Id).OrderBy(id => id).ToList();
        var expected = expectedIds.OrderBy(id => id).ToList();

        Assert.Equal(expected, actualIds);
    }

    /// <summary>
    ///     T10 (N5): a test that starts the app through <c>WebApplicationFactory&lt;TEntryPoint&gt;</c>
    ///     reaches <c>TEntryPoint</c>, whether through a subclass that the test body constructs or
    ///     through an <c>IClassFixture</c> of the factory itself. Each site keeps its own type
    ///     argument, so <c>WebApplicationFactory&lt;Marker&gt;</c> does not link <c>Program</c>.
    /// </summary>
    [Fact]
    public async Task TestAdapter_WebApplicationFactory_LinksTheEntryPoint()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Program.cs"] = """
                             var app = Microsoft.AspNetCore.Builder.WebApplication.Create(args);
                             app.Run();

                             public partial class Program { }
                             """,
            ["Marker.cs"] = "namespace App; public class Marker { }"
        },
        frameworkReferences: [AspNetCoreFramework],
        msbuildProperties: new Dictionary<string, string> { ["OutputType"] = "Exe" });

        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                           using Microsoft.AspNetCore.Mvc.Testing;
                           using Xunit;

                           namespace App.Tests;

                           public sealed class AppFactory : WebApplicationFactory<Program> { }

                           public class SubclassTests
                           {
                               [Fact]
                               public void StartsSubclass() { using var factory = new AppFactory(); }
                           }

                           public class FixtureTests : IClassFixture<WebApplicationFactory<Program>>
                           {
                               [Fact]
                               public void UsesFixture() { }
                           }

                           public class DirectTests
                           {
                               [Fact]
                               public void StartsDirect() { using var factory = new WebApplicationFactory<Program>(); }

                               [Fact]
                               public void StartsMarker() { using var factory = new WebApplicationFactory<App.Marker>(); }

                               [Fact]
                               public void NoFactory() { }
                           }
                           """
        },
        ["xunit@2.9.3", "Microsoft.AspNetCore.Mvc.Testing@10.0.15"],
        projectReferences: ["App"],
        frameworkReferences: [AspNetCoreFramework]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var program = ResolveSymbolId(snapshot, "global::Program");
        var marker = ResolveSymbolId(snapshot, "global::App.Marker");
        var testedBy = QueryEdges(snapshot, "TestedBy", Provenance.FrameworkDerived);

        string Test(string name) => ResolveSymbolId(snapshot, $"global::App.Tests.{name}");
        var fromProgram = testedBy.Where(e => e.SourceSymbolId == program).Select(e => e.TargetSymbolId).Order().ToList();
        var fromMarker = testedBy.Where(e => e.SourceSymbolId == marker).Select(e => e.TargetSymbolId).Order().ToList();

        Assert.Equal(
            new[] { Test("SubclassTests.StartsSubclass"), Test("FixtureTests.UsesFixture"), Test("DirectTests.StartsDirect") }
                .Order().ToList(),
            fromProgram);
        Assert.Equal([Test("DirectTests.StartsMarker")], fromMarker);
        Assert.DoesNotContain(testedBy, e => e.TargetSymbolId == Test("DirectTests.NoFactory"));
    }

    [Fact]
    public async Task TestAdapter_NUnitSetupFixtures_FollowNamespaceAncestryWithinTheAssembly()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace App;
                public class Root { }
                public class Ns { }
                public class Oth { }
                public class FromConstructor { }
                public class FromField { }
                public class FromProperty { }
                public class FromBaseSetup { }
                public class FromTeardown { }
                """
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Setup.cs"] = """
                using NUnit.Framework;

                [SetUpFixture]
                public class RootSetup
                {
                    [OneTimeSetUp] public void Start() { _ = new App.Root(); }
                }

                [SetUpFixture]
                public abstract class SetupBase
                {
                    [OneTimeSetUp] public void StartBase() { _ = new App.FromBaseSetup(); }
                }

                namespace Outer
                {
                    public class NamespaceSetup : SetupBase
                    {
                        private readonly App.FromField _field = new();
                        public App.FromProperty Property { get; } = new();
                        public NamespaceSetup() { _ = new App.FromConstructor(); }
                        [OneTimeSetUp] public void Start() { _ = new App.Ns(); }
                        [OneTimeTearDown] public void Stop() { _ = new App.FromTeardown(); }
                    }
                }

                namespace Other
                {
                    [SetUpFixture]
                    public class OtherSetup
                    {
                        [OneTimeSetUp] public void Start() { _ = new App.Oth(); }
                    }
                }
                """,
            ["Tests.cs"] = """
                using NUnit.Framework;
                namespace Outer { public class OuterTests { [Test] public void T2() { } } }
                namespace Outer.Inner { public class InnerTests { [Test] public void T1() { } } }
                namespace OuterX { public class SiblingTests { [Test] public void T3() { } } }
                """
        }, ["NUnit@5.0.0"], projectReferences: ["App"]);
        CreateProject("Other.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                using NUnit.Framework;
                namespace Outer.Inner;
                public class ExternalTests { [Test] public void T4() { } }
                """
        }, ["NUnit@5.0.0"], projectReferences: ["App.Tests"]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, $"global::{name}");
        var inner = Id("Outer.Inner.InnerTests.T1");
        var outer = Id("Outer.OuterTests.T2");
        var sibling = Id("OuterX.SiblingTests.T3");

        var expected = new List<(string, string)>
        {
            (Id("App.Root"), inner), (Id("App.Root"), outer), (Id("App.Root"), sibling)
        };
        foreach (var type in new[] { "Ns", "FromConstructor", "FromField", "FromProperty", "FromBaseSetup" })
        {
            expected.Add((Id($"App.{type}"), inner));
            expected.Add((Id($"App.{type}"), outer));
        }

        Assert.Equal(expected.Order(), QueryEdges(snapshot, "TestedBy", Provenance.Convention)
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId)).Order());
        var rootSetup = Id("RootSetup");
        var namespaceSetup = Id("Outer.NamespaceSetup");
        var otherSetup = Id("Other.OtherSetup");
        var dependencies = QueryEdges(snapshot, "References", Provenance.FrameworkDerived)
            .Where(edge => edge.TargetSymbolId == rootSetup || edge.TargetSymbolId == namespaceSetup ||
                edge.TargetSymbolId == otherSetup)
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId)).Order();
        Assert.Equal(new[]
        {
            (inner, rootSetup), (outer, rootSetup), (sibling, rootSetup), (inner, namespaceSetup), (outer, namespaceSetup)
        }.Order(), dependencies);
    }

    [Fact]
    public async Task TestAdapter_SharedSetup_ReachesOnlyTestsOfItsFramework()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace App;
                public class FromNUnit { }
                public class FromMSTest { }
                public class FromXunit { }
                public class FromTUnit { }
                """
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                using Microsoft.VisualStudio.TestTools.UnitTesting;

                [assembly: Xunit.AssemblyFixture(typeof(XunitFixture))]

                [NUnit.Framework.SetUpFixture]
                public class NUnitFixture
                {
                    [NUnit.Framework.OneTimeSetUp] public void Start() { _ = new App.FromNUnit(); }
                }

                [TestClass]
                public class MSTestCases
                {
                    [AssemblyInitialize] public static void Start(TestContext _) { _ = new App.FromMSTest(); }
                    [TestMethod] public void Run() { }
                }

                public class XunitFixture
                {
                    public XunitFixture() { _ = new App.FromXunit(); }
                }

                public class TUnitHooks
                {
                    [TUnit.Core.Before(TUnit.Core.HookType.Assembly)]
                    public static void Start() { _ = new App.FromTUnit(); }
                }

                namespace Other
                {
                    public class NUnitCases { [NUnit.Framework.Test] public void Run() { } }
                    public class XunitCases { [Xunit.Fact] public void Run() { } }
                    public class TUnitCases { [TUnit.Core.Test] public void Run() { } }

                    public class SharedCases
                    {
                        [NUnit.Framework.Test, Xunit.Fact] public void Run() { }
                    }
                }
                """
        }, ["NUnit@5.0.0", "MSTest.TestFramework@4.5.2", "xunit.v3.extensibility.core@3.2.2", "TUnit.Core@1.78.0"],
            projectReferences: ["App"]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        string Id(string name) => ResolveSymbolId(snapshot, $"global::{name}");
        var expected = new[]
        {
            (Id("App.FromNUnit"), Id("Other.NUnitCases.Run")),
            (Id("App.FromNUnit"), Id("Other.SharedCases.Run")),
            (Id("App.FromMSTest"), Id("MSTestCases.Run")),
            (Id("App.FromXunit"), Id("Other.XunitCases.Run")),
            (Id("App.FromXunit"), Id("Other.SharedCases.Run")),
            (Id("App.FromTUnit"), Id("Other.TUnitCases.Run"))
        };
        Assert.Equal(expected.Order(), QueryEdges(snapshot, "TestedBy", Provenance.Convention)
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId)).Order());
    }

    [Fact]
    public async Task TestAdapter_MSTestAssemblySetup_ReachesEveryTest()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Models.cs"] = "namespace App; public class Once { } public class PerTest { } public class Cleanup { }"
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                using Microsoft.VisualStudio.TestTools.UnitTesting;

                [TestClass]
                public class Setup
                {
                    [AssemblyInitialize] public static void Start(TestContext _) { new App.Once(); }
                    [GlobalTestInitialize] public static void Before(TestContext _) { new App.PerTest(); }
                    [AssemblyCleanup] public static void Stop() { new App.Cleanup(); }
                }

                [TestClass] public class First { [TestMethod] public void Run() { } }
                [TestClass] public class Second { [TestMethod] public void Run() { } }
                """
        }, ["MSTest.TestFramework@4.5.2"], projectReferences: ["App"]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        AssertSetupReachesTests(snapshot, ["App.Once", "App.PerTest"], ["First.Run", "Second.Run"], Provenance.Convention);
    }

    [Fact]
    public async Task TestAdapter_XunitAssemblyFixtures_ReachEveryTest()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Models.cs"] = "public class Program { } namespace App { public class FromFixture { } }"
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                using Microsoft.AspNetCore.Mvc.Testing;
                using Xunit;

                [assembly: AssemblyFixture(typeof(F))]
                [assembly: AssemblyFixture(typeof(G))]

                public class F { public F() { _ = new App.FromFixture(); } }
                public class G : WebApplicationFactory<Program> { }
                public class First { [Fact] public void Run() { } }
                public class Second { [Fact] public void Run() { } }
                """
        }, ["xunit.v3.extensibility.core@3.2.2", "Microsoft.AspNetCore.Mvc.Testing@10.0.15"],
            projectReferences: ["App"], frameworkReferences: [AspNetCoreFramework]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        AssertSetupReachesTests(snapshot, ["App.FromFixture"], ["First.Run", "Second.Run"], Provenance.Convention);
        AssertSetupReachesTests(snapshot, ["Program"], ["First.Run", "Second.Run"], Provenance.FrameworkDerived);
    }

    [Fact]
    public async Task TestAdapter_XunitAssemblyFixture_DirectFactoryLinksTheEntryPoint()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Program.cs"] = "public class Program { }"
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                using Microsoft.AspNetCore.Mvc.Testing;
                using Xunit;

                [assembly: AssemblyFixture(typeof(WebApplicationFactory<Program>))]

                public class DirectAssemblyFixtureTests { [Fact] public void Run() { } }
                """
        }, ["xunit.v3.extensibility.core@3.2.2", "Microsoft.AspNetCore.Mvc.Testing@10.0.15"],
            projectReferences: ["App"], frameworkReferences: [AspNetCoreFramework]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        AssertSetupReachesTests(snapshot, ["Program"], ["DirectAssemblyFixtureTests.Run"], Provenance.FrameworkDerived);
    }

    [Fact]
    public async Task TestAdapter_TUnitSharedHooks_FollowExecutionScopes()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace App;
                public class AssemblyHook { }
                public class SessionHook { }
                public class EveryTestHook { }
                public class EveryClassHook { }
                public class EveryAssemblyHook { }
                public class InTestClassHook { }
                public class DiscoveryHook { }
                """
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                using TUnit.Core;

                public class Hooks
                {
                    [Before(HookType.Assembly)] public static void Assembly() { _ = new App.AssemblyHook(); }
                    [Before(HookType.TestSession)] public static void Session() { _ = new App.SessionHook(); }
                    [BeforeEvery(HookType.Test)] public static void EachTest() { _ = new App.EveryTestHook(); }
                    [BeforeEvery(HookType.Class)] public static void EachClass() { _ = new App.EveryClassHook(); }
                    [BeforeEvery(HookType.Assembly)] public static void EachAssembly() { _ = new App.EveryAssemblyHook(); }
                    [BeforeEvery(HookType.TestDiscovery)] public static void Discovery() { _ = new App.DiscoveryHook(); }
                }

                public class First
                {
                    [Before(HookType.Assembly)] public static void Start() { _ = new App.InTestClassHook(); }
                    [Test] public void Run() { }
                }

                public class Second { [Test] public void Run() { } }
                """
        }, ["TUnit.Core@1.78.0"], projectReferences: ["App"]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        AssertSetupReachesTests(snapshot,
            ["App.AssemblyHook", "App.SessionHook", "App.EveryTestHook", "App.EveryClassHook",
                "App.EveryAssemblyHook", "App.InTestClassHook"], ["First.Run", "Second.Run"], Provenance.Convention);
    }

    [Fact]
    public async Task TestAdapter_TUnitDiscoveryHookInTestClass_DoesNotReachTests()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Models.cs"] = "namespace App; public class Discovery { } public class ClassSetup { }"
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                using TUnit.Core;

                public class First
                {
                    [Before(HookType.TestDiscovery)] public static void Discover() { _ = new App.Discovery(); }
                    [Before(HookType.Class)] public static void Start() { _ = new App.ClassSetup(); }
                    [Test] public void Run() { }
                }

                public class Second { [Test] public void Run() { } }
                """
        }, ["TUnit.Core@1.78.0"], projectReferences: ["App"]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        AssertSetupReachesTests(snapshot, ["App.ClassSetup"], ["First.Run"], Provenance.Convention);
    }

    private void AssertSetupReachesTests(string snapshot, string[] productionNames, string[] testNames, string provenance)
    {
        var expected = from production in productionNames
                       from test in testNames
                       select (ResolveSymbolId(snapshot, $"global::{production}"),
                           ResolveSymbolId(snapshot, $"global::{test}"));
        Assert.Equal(expected.Order(), QueryEdges(snapshot, "TestedBy", provenance)
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId)).Order());
    }

    [Fact]
    public async Task TestAdapter_DerivedTestAttributes_MarkTestMethods()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Model.cs"] = "namespace App; public class Model;"
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                using Xunit;

                namespace App.Tests;

                public sealed class MyFactAttribute : FactAttribute { }
                public sealed class TestAttribute : Attribute { }

                public class T
                {
                    [SkippableFact]
                    public void Skippable() { new App.Model(); }

                    [MyFact]
                    public void Mine() { new App.Model(); }

                    [Test]
                    public void NotATest() { new App.Model(); }
                }
                """
        }, ["xunit@2.9.3", "Xunit.SkippableFact@1.5.61"], projectReferences: ["App"]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var production = ResolveSymbolId(snapshot, "global::App.Model");
        var testedBy = QueryEdges(snapshot, "TestedBy", Provenance.Convention);
        Assert.Equal(2, testedBy.Count);
        Assert.All(testedBy, edge => Assert.Equal(production, edge.SourceSymbolId));
        Assert.Contains(testedBy, edge => edge.TargetSymbolId == ResolveSymbolId(snapshot, "global::App.Tests.T.Skippable"));
        Assert.Contains(testedBy, edge => edge.TargetSymbolId == ResolveSymbolId(snapshot, "global::App.Tests.T.Mine"));
    }

    [Fact]
    public async Task TestAdapter_NUnitAndMSTestAttributes_MarkTestMethods()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                            namespace App;

                            public class E { }
                            public class F { }
                            public class C { }
                            public class T5 { }
                            """
        });

        CreateProject("App.NUnit", new Dictionary<string, string>
        {
            ["NUnitTests.cs"] = """
                                using NUnit.Framework;

                                namespace App.NUnit;

                                public class NUnitTests
                                {
                                    public static int[] Src = { 1 };

                                    [TestCase(1)]
                                    public void Case(int x) { new App.E(); }

                                    [TestCaseSource(nameof(Src))]
                                    public void Source(int x) { new App.F(); }
                                }
                                """
        },
        packageReferences: ["NUnit@5.0.0"],
        projectReferences: ["App"]);

        CreateProject("App.MsTest", new Dictionary<string, string>
        {
            ["MsTests.cs"] = """
                             using Microsoft.VisualStudio.TestTools.UnitTesting;

                             namespace App.MsTest;

                             [TestClass]
                             public class MsTests
                             {
                                 [DataTestMethod]
                                 [DataRow(1)]
                                 public void Data(int x) { new App.C(); }

                                 [TestMethod]
                                 public void Plain() { new App.T5(); }
                             }
                             """
        },
        packageReferences: ["MSTest.TestFramework@4.5.2"],
        projectReferences: ["App"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.Convention)
            .Select(e => (e.SourceSymbolId, e.TargetSymbolId))
            .OrderBy(e => e.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(e => e.TargetSymbolId, StringComparer.Ordinal)
            .ToList();

        var expected = new (string Source, string Target)[]
            {
                (ResolveSymbolId(snapshotId, "global::App.E"), ResolveSymbolId(snapshotId, "global::App.NUnit.NUnitTests.Case")),
                (ResolveSymbolId(snapshotId, "global::App.F"), ResolveSymbolId(snapshotId, "global::App.NUnit.NUnitTests.Source")),
                (ResolveSymbolId(snapshotId, "global::App.C"), ResolveSymbolId(snapshotId, "global::App.MsTest.MsTests.Data")),
                (ResolveSymbolId(snapshotId, "global::App.T5"), ResolveSymbolId(snapshotId, "global::App.MsTest.MsTests.Plain"))
            }
            .OrderBy(e => e.Source, StringComparer.Ordinal)
            .ThenBy(e => e.Target, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(expected, testedBy);
    }

    [Fact]
    public async Task TestAdapter_ProjectNamedTests_WithoutAFramework_IsNotATestProject()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["T1.cs"] = """
                        namespace App;

                        public class T1 { }
                        """
        });

        CreateProject("Foo.Tests", new Dictionary<string, string>
        {
            ["Checks.cs"] = """
                            using System;

                            namespace Foo.Tests;

                            public sealed class TestAttribute : Attribute { }

                            public class Checks
                            {
                                [Test]
                                public void Run() { new App.T1(); }
                            }
                            """
        },
        projectReferences: ["App"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.FrameworkDerived);
        Assert.Empty(testedBy);
    }

    [Fact]
    public async Task TestAdapter_TUnitProject_IsATestProject()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["T6.cs"] = """
                        namespace App;

                        public class T6 { }
                        """
        });

        CreateProject("Checks", new Dictionary<string, string>
        {
            ["C.cs"] = """
                       namespace Checks;

                       public class C
                       {
                           [TUnit.Core.Test]
                           public void Run() { new App.T6(); }
                       }
                       """
        },
        packageReferences: ["TUnit.Core@1.78.0"],
        projectReferences: ["App"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.Convention);
        var edge = Assert.Single(testedBy);
        Assert.Equal(ResolveSymbolId(snapshotId, "global::App.T6"), edge.SourceSymbolId);
        Assert.Equal(ResolveSymbolId(snapshotId, "global::Checks.C.Run"), edge.TargetSymbolId);
    }

    [Fact]
    public async Task TestAdapter_TestedBy_FollowsHelpersSetupAndTargetTypedNew()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                            namespace App;

                            public class A { }
                            public class B { }
                            public class C { }
                            public class D { }
                            public class E { }
                            public class F { }
                            public class G { }
                            public class H { }
                            public class Svc { public static void Run() { } }
                            """
        });

        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Fixture.cs"] = """
                             namespace App.Tests;

                             public static class Fixture
                             {
                                 public static object MakeG() => new App.G();
                             }

                             public class Holder
                             {
                                 public App.H Prop => new App.H();
                             }
                             """,
            ["CoverageTests.cs"] = """
                                   using Xunit;

                                   namespace App.Tests;

                                   public class CoverageTests
                                   {
                                       private readonly App.C _c = new App.C();

                                       public CoverageTests()
                                       {
                                           new App.D();
                                       }

                                       [Fact]
                                       public void TargetNew()
                                       {
                                           App.F f = new();
                                       }

                                       [Fact]
                                       public void ViaHelper()
                                       {
                                           Fixture.MakeG();
                                       }

                                       [Fact]
                                       public void ViaProperty()
                                       {
                                           _ = new Holder().Prop;
                                       }

                                       [Fact]
                                       public void ViaLocal()
                                       {
                                           Local();
                                           static void Local() { App.Svc.Run(); }
                                       }
                                   }
                                   """
        },
        packageReferences: ["xunit@2.9.3"],
        projectReferences: ["App"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var cId = ResolveSymbolId(snapshotId, "global::App.C");
        var dId = ResolveSymbolId(snapshotId, "global::App.D");
        var fId = ResolveSymbolId(snapshotId, "global::App.F");
        var gId = ResolveSymbolId(snapshotId, "global::App.G");
        var hId = ResolveSymbolId(snapshotId, "global::App.H");
        var svcId = ResolveSymbolId(snapshotId, "global::App.Svc");

        var targetNewId = ResolveSymbolId(snapshotId, "global::App.Tests.CoverageTests.TargetNew");
        var viaHelperId = ResolveSymbolId(snapshotId, "global::App.Tests.CoverageTests.ViaHelper");
        var viaPropertyId = ResolveSymbolId(snapshotId, "global::App.Tests.CoverageTests.ViaProperty");
        var viaLocalId = ResolveSymbolId(snapshotId, "global::App.Tests.CoverageTests.ViaLocal");

        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.FrameworkDerived)
            .Concat(QueryEdges(snapshotId, "TestedBy", Provenance.Convention))
            .Select(e => (e.SourceSymbolId, e.TargetSymbolId, e.Provenance))
            .OrderBy(e => e.SourceSymbolId, StringComparer.Ordinal)
            .ThenBy(e => e.TargetSymbolId, StringComparer.Ordinal)
            .ToList();

        var expected = new (string Source, string Target, string Provenance)[]
            {
                (cId, targetNewId, Provenance.Convention),
                (dId, targetNewId, Provenance.Convention),
                (fId, targetNewId, Provenance.Convention),
                (cId, viaHelperId, Provenance.Convention),
                (dId, viaHelperId, Provenance.Convention),
                (gId, viaHelperId, Provenance.Convention),
                (cId, viaPropertyId, Provenance.Convention),
                (dId, viaPropertyId, Provenance.Convention),
                (hId, viaPropertyId, Provenance.Convention),
                (cId, viaLocalId, Provenance.Convention),
                (dId, viaLocalId, Provenance.Convention),
                (svcId, viaLocalId, Provenance.FrameworkDerived)
            }
            .OrderBy(e => e.Source, StringComparer.Ordinal)
            .ThenBy(e => e.Target, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(expected, testedBy);
    }

    [Fact]
    public async Task TestAdapter_MethodGroupTargets_ReachProductionAndCertifyNoExecution()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Target.cs"] = """
                            namespace App;
                            public class Target
                            {
                                public void Run() { }
                            }
                            public class Unrelated
                            {
                                public void Run() { }
                            }
                            """
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                           using System;
                           using Xunit;

                           namespace App.Tests;

                           public static class Helper
                           {
                               public static void Invoke() => new App.Target().Run();
                           }

                           public class MethodGroupTests
                           {
                               [Fact]
                               public void Direct()
                               {
                                   Assert.Throws<InvalidOperationException>(new App.Target().Run);
                               }

                               [Fact]
                               public void ViaHelper()
                               {
                                   Assert.Throws<InvalidOperationException>(Helper.Invoke);
                               }

                               [Fact]
                               public void UnrelatedTest()
                               {
                               }
                           }
                           """
        }, projectReferences: ["App"], packageReferences: ["xunit@2.9.3"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        var target = ResolveSymbolId(snapshotId, "global::App.Target");
        var direct = ResolveSymbolId(snapshotId, "global::App.Tests.MethodGroupTests.Direct");
        var viaHelper = ResolveSymbolId(snapshotId, "global::App.Tests.MethodGroupTests.ViaHelper");

        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.Convention)
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId))
            .Order()
            .ToList();

        Assert.Equal(new[] { (target, direct), (target, viaHelper) }.Order(), testedBy);
        Assert.DoesNotContain(testedBy, pair => pair.Item1 == target && pair.Item2 == ResolveSymbolId(snapshotId, "global::App.Tests.MethodGroupTests.UnrelatedTest"));
    }

    [Fact]
    public async Task TestAdapter_SharedSolutionHelperCompilation_ReachesProductionAndConvergesIncrementally()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Services.cs"] = """
                              namespace App;
                              public class RealService { public static void Touch() { } }
                              public class SecondService { public static void Touch() { } }
                              public class UnrelatedService { public static void Touch() { } }
                              """
        });
        CreateProject("Fake.Tests", new Dictionary<string, string>
        {
            ["Library.cs"] = """
                             namespace Fake.Tests;
                             public static class LibraryService
                             {
                                 public static void Run() { }
                             }
                             """
        }, projectReferences: ["App"]);
        CreateProject("Helpers", new Dictionary<string, string>
        {
            ["Factory.cs"] = """
                             using System.Collections.Generic;

                             namespace Helpers;

                             public static class Factory
                             {
                                 public static void Run()
                                 {
                                     App.RealService.Touch();
                                     Fake.Tests.LibraryService.Run();
                                 }

                                 public static void Loop() => LoopBack();
                                 private static void LoopBack() => Loop();

                                 public static IEnumerable<object[]> Cases => [new object[] { new App.RealService() }];
                             }

                             public static class LocalService
                             {
                                 public static void Run() { }
                             }

                             public static class UnusedFactory
                             {
                                 public static void Run() => App.UnrelatedService.Touch();
                             }
                             """
        }, projectReferences: ["App", "Fake.Tests"], packageReferences: ["xunit@2.9.3"]);
        CreateProject("Tests", new Dictionary<string, string>
        {
            ["ServiceTests.cs"] = """
                                  using Xunit;

                                  namespace Tests;

                                  public class ServiceTests
                                  {
                                      [Fact]
                                      public void Direct()
                                      {
                                          Helpers.Factory.Run();
                                      }

                                      [Fact]
                                      public void ViaCycle()
                                      {
                                          Helpers.Factory.Loop();
                                      }

                                      [Theory, MemberData(nameof(Helpers.Factory.Cases), MemberType = typeof(Helpers.Factory))]
                                      public void ViaData(object item)
                                      {
                                      }
                                  }
                                  """
        }, projectReferences: ["Helpers"], packageReferences: ["xunit@2.9.3"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        var realService = ResolveSymbolId(snapshotId, "global::App.RealService");
        var secondService = ResolveSymbolId(snapshotId, "global::App.SecondService");
        var library = ResolveSymbolId(snapshotId, "global::Fake.Tests.LibraryService");
        var direct = ResolveSymbolId(snapshotId, "global::Tests.ServiceTests.Direct");
        var viaCycle = ResolveSymbolId(snapshotId, "global::Tests.ServiceTests.ViaCycle");
        var viaData = ResolveSymbolId(snapshotId, "global::Tests.ServiceTests.ViaData");

        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.FrameworkDerived)
            .Concat(QueryEdges(snapshotId, "TestedBy", Provenance.Convention))
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Provenance))
            .Order()
            .ToList();
        Assert.Equal(
            new[]
            {
                (realService, direct, Provenance.FrameworkDerived),
                (library, direct, Provenance.FrameworkDerived),
                (realService, viaData, Provenance.Convention)
            }.Order(),
            testedBy);
        Assert.DoesNotContain(testedBy, pair => pair.Item2 == viaCycle);

        WriteFile("Helpers", "Factory.cs", """
                                          using System.Collections.Generic;

                                          namespace Helpers;

                                          public static class Factory
                                          {
                                              public static void Run()
                                              {
                                                  App.SecondService.Touch();
                                              }

                                              public static void Loop() => LoopBack();
                                              private static void LoopBack() => Loop();

                                              public static IEnumerable<object[]> Cases => [new object[] { new App.RealService() }];
                                          }

                                          public static class LocalService
                                          {
                                              public static void Run() { }
                                          }

                                          public static class UnusedFactory
                                          {
                                              public static void Run() => App.UnrelatedService.Touch();
                                          }
                                          """);
        var incremental = await RunIncrementalIndexAsync();
        var cleanDb = DbPath + ".clean";
        var clean = await RunFullIndexAsync(cleanDb);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, incremental, cleanDb, clean);

        var updated = QueryEdges(incremental, "TestedBy", Provenance.FrameworkDerived)
            .Concat(QueryEdges(incremental, "TestedBy", Provenance.Convention))
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Provenance))
            .Order()
            .ToList();
        Assert.Equal(
            new[]
            {
                (secondService, direct, Provenance.FrameworkDerived),
                (realService, viaData, Provenance.Convention)
            }.Order(),
            updated);
    }

    [Fact]
    public async Task TestAdapter_StrongestPathGradesConventionSourcesAndStrongExecution()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                            namespace App;
                            public class TypeOnly { }
                            public class Constructed { }
                            public class Holder { public void Get() { } }
                            public class HelperCall { public static void Use() { } }
                            public class Mixed { public static void Use() { } }
                            public class DataOnly { }
                            public class SetupOnly { }
                            public class MethodGroupOnly { public static void Run() { } }
                            public class RejectedData { }
                            """
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                           using System;
                           using System.Collections.Generic;
                           using Xunit;

                           namespace App.Tests;

                           public class SetupFixture
                           {
                               public SetupFixture() { _ = new App.SetupOnly(); }
                           }

                           public static class Helper
                           {
                               public static void Call() => App.HelperCall.Use();
                           }

                           public class CoverTests : IClassFixture<SetupFixture>
                           {
                               public static IEnumerable<object[]> Rows => [[new App.DataOnly()]];
                               public IEnumerable<object[]> InstanceRows => [[new App.RejectedData()]];

                               [Fact] public void TypeOnlyTest() { App.TypeOnly? value = null; _ = value; }
                               [Fact] public void ConstructOnlyTest() { _ = new App.Constructed(); }
                               [Fact] public void DirectGet() { _ = new App.Holder().Get(); }
                               [Fact] public void OrdinaryHelper() { Helper.Call(); }
                               [Fact] public void WeakThenStrong() { _ = new App.Mixed(); App.Mixed.Use(); }
                               [Fact] public void StrongThenWeak() { App.Mixed.Use(); _ = new App.Mixed(); }
                               [Fact] public void MethodGroupOnly() { Action action = App.MethodGroupOnly.Run; _ = action; }

                               [Theory, MemberData(nameof(Rows))]
                               public void StaticData(object _) { }

                               [Theory, MemberData(nameof(InstanceRows))]
                               public void InstanceData(object _) { }
                           }
                           """
        }, projectReferences: ["App"], packageReferences: ["xunit@2.9.3"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        string Id(string name) => ResolveSymbolId(snapshotId, $"global::{name}");
        var testNames = new[]
        {
            "TypeOnlyTest", "ConstructOnlyTest", "DirectGet", "OrdinaryHelper", "WeakThenStrong",
            "StrongThenWeak", "MethodGroupOnly", "StaticData", "InstanceData"
        };
        var testIds = testNames.Select(name => Id($"App.Tests.CoverTests.{name}")).ToHashSet(StringComparer.Ordinal);
        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.FrameworkDerived)
            .Concat(QueryEdges(snapshotId, "TestedBy", Provenance.Convention))
            .ToList();

        var strong = testedBy.Where(edge => edge.Provenance == Provenance.FrameworkDerived)
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId))
            .Order()
            .ToList();
        Assert.Equal(
            new[]
            {
                (Id("App.Holder"), Id("App.Tests.CoverTests.DirectGet")),
                (Id("App.HelperCall"), Id("App.Tests.CoverTests.OrdinaryHelper")),
                (Id("App.Mixed"), Id("App.Tests.CoverTests.WeakThenStrong")),
                (Id("App.Mixed"), Id("App.Tests.CoverTests.StrongThenWeak"))
            }.Order(),
            strong);

        Assert.Equal(testedBy.Count, testedBy.Select(e => (e.SourceSymbolId, e.TargetSymbolId)).Distinct().Count());
        Assert.Contains(testedBy, e => e.Provenance == Provenance.Convention &&
            e.SourceSymbolId == Id("App.TypeOnly") && e.TargetSymbolId == Id("App.Tests.CoverTests.TypeOnlyTest"));
        Assert.Contains(testedBy, e => e.Provenance == Provenance.Convention &&
            e.SourceSymbolId == Id("App.Constructed") && e.TargetSymbolId == Id("App.Tests.CoverTests.ConstructOnlyTest"));
        Assert.Contains(testedBy, e => e.Provenance == Provenance.Convention &&
            e.SourceSymbolId == Id("App.MethodGroupOnly") && e.TargetSymbolId == Id("App.Tests.CoverTests.MethodGroupOnly"));
        Assert.Contains(testedBy, e => e.Provenance == Provenance.Convention &&
            e.SourceSymbolId == Id("App.DataOnly") && e.TargetSymbolId == Id("App.Tests.CoverTests.StaticData"));
        Assert.All(testIds, testId => Assert.Contains(testedBy, e =>
            e.Provenance == Provenance.Convention &&
            e.SourceSymbolId == Id("App.SetupOnly") && e.TargetSymbolId == testId));
        Assert.DoesNotContain(testedBy, e => e.SourceSymbolId == Id("App.RejectedData"));
        Assert.DoesNotContain(testedBy, e => e.SourceSymbolId == Id("App.Holder.Get"));
    }

    [Fact]
    public async Task TestAdapter_AccessorDirectionUsesOnlyTheSelectedAccessor()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Targets.cs"] = """
                             namespace App;
                             public static class ReadOnlyTarget { public static int Run() => 0; }
                             public static class WriteOnlyTarget { public static int Run() => 0; }
                             public static class AddTarget { public static void Run() { } }
                             public static class RemoveTarget { public static void Run() { } }
                             """
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                           using System;
                           using Xunit;
                           using App;

                           namespace App.Tests;

                           public class AccessorHost
                           {
                               public int P
                               {
                                   get => ReadOnlyTarget.Run();
                                   set => WriteOnlyTarget.Run();
                               }

                               public event Action Changed
                               {
                                   add => AddTarget.Run();
                                   remove => RemoveTarget.Run();
                               }
                           }

                           public class AccessorTests
                           {
                               private readonly AccessorHost _host = new();

                               [Fact] public void Getter() { _ = _host.P; }
                               [Fact] public void Setter() { _host.P = 1; }
                               [Fact] public void Increment() { _host.P++; }
                               [Fact] public void Subscribe() { _host.Changed += Handler; }
                               [Fact] public void Unsubscribe() { _host.Changed -= Handler; }
                               private static void Handler() { }
                           }
                           """
        }, projectReferences: ["App"], packageReferences: ["xunit@2.9.3"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        string Id(string name) => ResolveSymbolId(snapshotId, $"global::{name}");
        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.FrameworkDerived)
            .Concat(QueryEdges(snapshotId, "TestedBy", Provenance.Convention))
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Provenance))
            .Order()
            .ToList();

        var expected = new (string Source, string Target, string Provenance)[]
            {
                (Id("App.ReadOnlyTarget"), Id("App.Tests.AccessorTests.Getter"), Provenance.FrameworkDerived),
                (Id("App.WriteOnlyTarget"), Id("App.Tests.AccessorTests.Setter"), Provenance.FrameworkDerived),
                (Id("App.ReadOnlyTarget"), Id("App.Tests.AccessorTests.Increment"), Provenance.FrameworkDerived),
                (Id("App.WriteOnlyTarget"), Id("App.Tests.AccessorTests.Increment"), Provenance.FrameworkDerived),
                (Id("App.AddTarget"), Id("App.Tests.AccessorTests.Subscribe"), Provenance.FrameworkDerived),
                (Id("App.RemoveTarget"), Id("App.Tests.AccessorTests.Unsubscribe"), Provenance.FrameworkDerived)
            }
            .Order()
            .ToList();
        Assert.Equal(expected, testedBy);
    }

    [Fact]
    public async Task TestAdapter_AccessorTraversalHandlesRecursionSharedHelpersAndGradeUpgrades()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Targets.cs"] = """
                             namespace App;
                             public static class ReadTarget { public static int Run() => 0; }
                             public static class WriteTarget { public static int Run() => 0; }
                             public static class SharedTarget { public static void Run() { } }
                             """
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                           using Xunit;
                           using App;

                           namespace App.Tests;

                           public static class Shared
                           {
                               public static bool Touch()
                               {
                                   SharedTarget.Run();
                                   return true;
                               }
                           }

                           public class Host
                           {
                               public int P
                               {
                                   get => Shared.Touch() ? ReadTarget.Run() : P;
                                   set => WriteTarget.Run();
                               }
                           }

                           public class RecursiveAndHelper
                           {
                               private readonly Host _host = new();
                               [Fact] public void Getter() { _ = _host.P; }
                           }

                           public class WeakReaderThenStrongWriter
                           {
                               private readonly Host _host = new();
                               public WeakReaderThenStrongWriter() { _ = _host.P; }
                               [Fact] public void Run() { _host.P = 1; }
                           }

                           public class WeakWriterThenStrongReader
                           {
                               private readonly Host _host = new();
                               public WeakWriterThenStrongReader() { _host.P = 1; }
                               [Fact] public void Run() { _ = _host.P; }
                           }

                           public class WeakThenStrongSameAccessor
                           {
                               private readonly Host _host = new();
                               public WeakThenStrongSameAccessor() { _ = _host.P; }
                               [Fact] public void Run() { _ = _host.P; }
                           }
                           """
        }, projectReferences: ["App"], packageReferences: ["xunit@2.9.3"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        string Id(string name) => ResolveSymbolId(snapshotId, $"global::{name}");
        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.FrameworkDerived)
            .Concat(QueryEdges(snapshotId, "TestedBy", Provenance.Convention))
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Provenance))
            .Order()
            .ToList();

        var expected = new (string Source, string Target, string Provenance)[]
            {
                (Id("App.ReadTarget"), Id("App.Tests.RecursiveAndHelper.Getter"), Provenance.FrameworkDerived),
                (Id("App.SharedTarget"), Id("App.Tests.RecursiveAndHelper.Getter"), Provenance.FrameworkDerived),
                (Id("App.ReadTarget"), Id("App.Tests.WeakReaderThenStrongWriter.Run"), Provenance.Convention),
                (Id("App.SharedTarget"), Id("App.Tests.WeakReaderThenStrongWriter.Run"), Provenance.Convention),
                (Id("App.WriteTarget"), Id("App.Tests.WeakReaderThenStrongWriter.Run"), Provenance.FrameworkDerived),
                (Id("App.WriteTarget"), Id("App.Tests.WeakWriterThenStrongReader.Run"), Provenance.Convention),
                (Id("App.ReadTarget"), Id("App.Tests.WeakWriterThenStrongReader.Run"), Provenance.FrameworkDerived),
                (Id("App.SharedTarget"), Id("App.Tests.WeakWriterThenStrongReader.Run"), Provenance.FrameworkDerived),
                (Id("App.ReadTarget"), Id("App.Tests.WeakThenStrongSameAccessor.Run"), Provenance.FrameworkDerived),
                (Id("App.SharedTarget"), Id("App.Tests.WeakThenStrongSameAccessor.Run"), Provenance.FrameworkDerived)
            }
            .Order()
            .ToList();
        Assert.Equal(expected, testedBy);
    }

    [Fact]
    public async Task TestAdapter_ChangingATestFromReadToWriteReplacesTheStrongGetterLink()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Targets.cs"] = """
                             namespace App;
                             public static class ReadOnlyTarget { public static int Run() => 0; }
                             public static class WriteOnlyTarget { public static int Run() => 0; }
                             """
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                           using Xunit;
                           using App;

                           namespace App.Tests;

                           public class Host
                           {
                               public int P
                               {
                                   get => ReadOnlyTarget.Run();
                                   set => WriteOnlyTarget.Run();
                               }
                           }

                           public class PropertyTests
                           {
                               private readonly Host _host = new();
                               [Fact] public void Run() { _ = _host.P; }
                           }
                           """
        }, projectReferences: ["App"], packageReferences: ["xunit@2.9.3"]);

        RestoreSolution();
        var snapshot = await RunFullIndexAsync(DbPath);
        var runId = ResolveSymbolId(snapshot, "global::App.Tests.PropertyTests.Run");
        var readId = ResolveSymbolId(snapshot, "global::App.ReadOnlyTarget");
        var writeId = ResolveSymbolId(snapshot, "global::App.WriteOnlyTarget");
        var strong = QueryEdges(snapshot, "TestedBy", Provenance.FrameworkDerived)
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId))
            .Order()
            .ToList();
        Assert.Equal([(readId, runId)], strong);

        WriteFile("App.Tests", "Tests.cs", """
                                         using Xunit;
                                         using App;

                                         namespace App.Tests;

                                         public class Host
                                         {
                                             public int P
                                             {
                                                 get => ReadOnlyTarget.Run();
                                                 set => WriteOnlyTarget.Run();
                                             }
                                         }

                                         public class PropertyTests
                                         {
                                             private readonly Host _host = new();
                                             [Fact] public void Run() { _host.P = 1; }
                                         }
                                         """);
        var incremental = await RunIncrementalIndexAsync();
        var cleanDb = DbPath + ".clean";
        var clean = await RunFullIndexAsync(cleanDb);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, incremental, cleanDb, clean);

        var updated = QueryEdges(incremental, "TestedBy", Provenance.FrameworkDerived)
            .Concat(QueryEdges(incremental, "TestedBy", Provenance.Convention))
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId))
            .Order()
            .ToList();
        Assert.Equal([(writeId, runId)], updated);
    }

    [Fact]
    public async Task TestAdapter_PropertyDataProviderFollowsOnlyTheGetter()
    {
        CreateProject("App", new Dictionary<string, string>
        {
            ["Targets.cs"] = """
                             namespace App;
                             public static class Reader { public static int Run() => 0; }
                             public static class Writer { public static int Run() => 0; }
                             public static class ReplacementReader { public static int Run() => 0; }
                             """
        });
        CreateProject("App.Tests", new Dictionary<string, string>
        {
            ["Tests.cs"] = """
                           using System.Collections.Generic;
                           using Xunit;
                           using App;

                           namespace App.Tests;

                           public class DataTests
                           {
                               public static IEnumerable<object[]> Data
                               {
                                   get { yield return [Reader.Run()]; }
                                   set => Writer.Run();
                               }

                               [Theory, MemberData(nameof(Data))]
                               public void Theory(int value) { }

                               [Fact]
                               public void Assigns() { Data = [new object[] { 0 }]; }
                           }
                           """
        }, projectReferences: ["App"], packageReferences: ["xunit@2.9.3"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);
        string Id(string name) => ResolveSymbolId(snapshotId, $"global::{name}");
        var readerId = Id("App.Reader");
        var writerId = Id("App.Writer");
        var replacementId = Id("App.ReplacementReader");
        var theoryId = Id("App.Tests.DataTests.Theory");
        var assignsId = Id("App.Tests.DataTests.Assigns");

        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.FrameworkDerived)
            .Concat(QueryEdges(snapshotId, "TestedBy", Provenance.Convention))
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Provenance))
            .Order()
            .ToList();
        Assert.Equal(
            new[]
            {
                (readerId, theoryId, Provenance.Convention),
                (writerId, assignsId, Provenance.FrameworkDerived)
            }.Order(),
            testedBy);
        Assert.Contains(
            QueryEdges(snapshotId, "References", Provenance.FrameworkDerived),
            edge => edge.SourceSymbolId == theoryId && edge.TargetSymbolId == Id("App.Tests.DataTests.Data"));

        WriteFile("App.Tests", "Tests.cs", """
                                         using System.Collections.Generic;
                                         using Xunit;
                                         using App;

                                         namespace App.Tests;

                                         public class DataTests
                                         {
                                             public static IEnumerable<object[]> Data
                                             {
                                                 get { yield return [ReplacementReader.Run()]; }
                                                 set => Writer.Run();
                                             }

                                             [Theory, MemberData(nameof(Data))]
                                             public void Theory(int value) { }

                                             [Fact]
                                             public void Assigns() { Data = [new object[] { 0 }]; }
                                         }
                                         """);
        var incremental = await RunIncrementalIndexAsync();
        var cleanDb = DbPath + ".clean";
        var clean = await RunFullIndexAsync(cleanDb);
        SnapshotAssertions.CompareSnapshotsAreEquivalent(DbPath, incremental, cleanDb, clean);

        var updated = QueryEdges(incremental, "TestedBy", Provenance.FrameworkDerived)
            .Concat(QueryEdges(incremental, "TestedBy", Provenance.Convention))
            .Select(edge => (edge.SourceSymbolId, edge.TargetSymbolId, edge.Provenance))
            .Order()
            .ToList();
        Assert.Equal(
            new[]
            {
                (replacementId, theoryId, Provenance.Convention),
                (writerId, assignsId, Provenance.FrameworkDerived)
            }.Order(),
            updated);
        Assert.DoesNotContain(updated, edge => edge.SourceSymbolId == readerId);
    }

    [Fact]
    public async Task TestAdapter_UncalledTestPropertyGetter_DoesNotProduceTestedBy()
    {
        CreateProject("App",
            new Dictionary<string, string>
            {
                ["Prod.cs"] = """
                              namespace App;
                              public class UnusedFromTestProp { }
                              public class UnusedFromHelperProp { }
                              public class UsedFromInit { }
                              public class UsedFromRead { }
                              """
            });

        CreateProject("App.Tests",
            new Dictionary<string, string>
            {
                ["Tests.cs"] = """
                               using Xunit;
                               using App;

                               namespace App.Tests;

                               public class Helper
                               {
                                   public UnusedFromHelperProp HelperProp => new UnusedFromHelperProp();
                                   public UsedFromInit InitProp { get; } = new UsedFromInit();
                               }

                               public class PropertyTests
                               {
                                   public UnusedFromTestProp UnusedProp => new UnusedFromTestProp();
                                   public UsedFromRead ReadProp => new UsedFromRead();

                                   [Fact]
                                   public void Run()
                                   {
                                       _ = new Helper();
                                       _ = ReadProp;
                                   }
                               }
                               """
            },
            projectReferences: ["App"],
            packageReferences: ["xunit@2.9.3"]);

        RestoreSolution();
        var snapshotId = await RunFullIndexAsync(DbPath);

        var usedInitId = ResolveSymbolId(snapshotId, "global::App.UsedFromInit");
        var usedReadId = ResolveSymbolId(snapshotId, "global::App.UsedFromRead");
        var testId = ResolveSymbolId(snapshotId, "global::App.Tests.PropertyTests.Run");

        var testedBy = QueryEdges(snapshotId, "TestedBy", Provenance.Convention)
            .Select(e => (e.SourceSymbolId, e.TargetSymbolId))
            .OrderBy(e => e.SourceSymbolId, StringComparer.Ordinal)
            .ToList();

        var expected = new (string Source, string Target)[]
            {
                (usedInitId, testId),
                (usedReadId, testId)
            }
            .OrderBy(e => e.Source, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(expected, testedBy);
    }
}

/// <summary>Pattern B host for the Serialization adapter golden test.</summary>
public sealed class SerializationAdapterExtractorTest : InMemoryTestBase
{
}

/// <summary>Pattern B host for the Test adapter regression test.</summary>
public sealed class TestAdapterExtractorTest : InMemoryTestBase
{
}
