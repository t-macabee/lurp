using Lurp.Storage;

namespace Lurp.Tests;

public sealed class RequestParserCallTests : IntegrationTestBase
{
    [Fact]
    public async Task MinimalApiParameters_CallTheParserThatTheFrameworkChooses()
    {
        CreateProject("Web", new Dictionary<string, string>
        {
            ["Types.cs"] = """
                           using System.Reflection;
                           using Microsoft.AspNetCore.Http;

                           namespace Web;

                           internal class Plain { public int Id { get; set; } public static bool TryParse(string s, out Plain v) { v = null; return true; } }
                           internal class Query { public static bool TryParse(string s, out Query v) { v = null; return true; } }
                           internal class FormValue { public int Id { get; set; } public static bool TryParse(string s, out FormValue v) { v = null; return true; } }
                           internal class Element { public static bool TryParse(string s, out Element v) { v = null; return true; } }
                           internal struct Optional { public static bool TryParse(string s, out Optional v) { v = default; return true; } }
                           internal class Member { public static bool TryParse(string s, out Member v) { v = null; return true; } }
                           internal class Pack { public Member Value { get; set; } }
                           internal class Deferred { public static bool TryParse(string s, out Deferred v) { v = null; return true; } }
                           internal class TwoParsers
                           {
                               public static bool TryParse(string s, out TwoParsers v) { v = null; return true; }
                               public static bool TryParse(string s, IFormatProvider f, out TwoParsers v) { v = null; return true; }
                           }
                           internal class Explicit : IParsable<Explicit>
                           {
                               static Explicit IParsable<Explicit>.Parse(string s, IFormatProvider f) => null;
                               static bool IParsable<Explicit>.TryParse(string s, IFormatProvider f, out Explicit v) { v = null; return true; }
                           }
                           internal class ParserBase<T> { public static bool TryParse(string s, out T v) { v = default; return true; } }
                           internal class Inherited : ParserBase<Inherited> { }
                           internal class Both
                           {
                               public static bool TryParse(string s, out Both v) { v = null; return true; }
                               public static ValueTask<Both> BindAsync(HttpContext c) => default;
                           }
                           internal class BothFromQuery
                           {
                               public static bool TryParse(string s, out BothFromQuery v) { v = null; return true; }
                               public static ValueTask<BothFromQuery> BindAsync(HttpContext c) => default;
                           }
                           internal class TwoBinders
                           {
                               public static ValueTask<TwoBinders> BindAsync(HttpContext c) => default;
                               public static ValueTask<TwoBinders> BindAsync(HttpContext c, ParameterInfo p) => default;
                           }
                           internal class ExplicitBinder : IBindableFromHttpContext<ExplicitBinder>
                           {
                               static ValueTask<ExplicitBinder> IBindableFromHttpContext<ExplicitBinder>.BindAsync(HttpContext c, ParameterInfo p) => default;
                           }
                           internal class Body { public static bool TryParse(string s, out Body v) { v = null; return true; } }
                           internal class BodyElement { public static bool TryParse(string s, out BodyElement v) { v = null; return true; } }
                           internal class Service { public static bool TryParse(string s, out Service v) { v = null; return true; } }
                           internal class Unrouted { public static bool TryParse(string s, out Unrouted v) { v = null; return true; } }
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
                                       app.MapPost("/plain", (Plain v) => 1);
                                       app.MapPost("/query", ([FromQuery] Query v) => 1);
                                       app.MapPost("/form", ([FromForm] FormValue v) => 1);
                                       app.MapGet("/array", (Element[] v) => 1);
                                       app.MapGet("/optional", (Optional? v) => 1);
                                       app.MapGet("/pack", ([AsParameters] Pack v) => 1);
                                       app.MapGet("/two", (TwoParsers v) => 1);
                                       app.MapGet("/explicit", (Explicit v) => 1);
                                       app.MapGet("/inherited", (Inherited v) => 1);
                                       app.MapGet("/both", (Both v) => 1);
                                       app.MapGet("/both-query", ([FromQuery] BothFromQuery v) => 1);
                                       app.MapGet("/binders", (TwoBinders v) => 1);
                                       app.MapGet("/explicit-binder", (ExplicitBinder v) => 1);
                                       app.MapPost("/body", ([FromBody] Body v) => 1);
                                       app.MapPost("/body-elements", (BodyElement[] v) => 1);
                                       app.MapPost("/service", ([FromServices] Service v) => 1);
                                       MapDeferred(app, "/deferred");
                                   }

                                   private static void MapDeferred(WebApplication app, string path) =>
                                       app.MapGet(path, (Deferred v) => 1);

                                   internal static int Handle(Unrouted v) => 1;
                               }
                               """
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);
        const string http = "Microsoft.AspNetCore.Http.HttpContext";
        string[] called =
        [
            "M:Web.Plain.TryParse(System.String,Web.Plain@)",
            "M:Web.Query.TryParse(System.String,Web.Query@)",
            "M:Web.FormValue.TryParse(System.String,Web.FormValue@)",
            "M:Web.Element.TryParse(System.String,Web.Element@)",
            "M:Web.Optional.TryParse(System.String,Web.Optional@)",
            "M:Web.Member.TryParse(System.String,Web.Member@)",
            "M:Web.Deferred.TryParse(System.String,Web.Deferred@)",
            "M:Web.TwoParsers.TryParse(System.String,System.IFormatProvider,Web.TwoParsers@)",
            "M:Web.Explicit.System#IParsable{Web#Explicit}#TryParse(System.String,System.IFormatProvider,Web.Explicit@)",
            "M:Web.ParserBase`1.TryParse(System.String,`0@)",
            $"M:Web.Both.BindAsync({http})",
            "M:Web.BothFromQuery.TryParse(System.String,Web.BothFromQuery@)",
            $"M:Web.TwoBinders.BindAsync({http},System.Reflection.ParameterInfo)",
            $"M:Web.ExplicitBinder.Microsoft#AspNetCore#Http#IBindableFromHttpContext{{Web#ExplicitBinder}}#BindAsync({http},System.Reflection.ParameterInfo)"
        ];
        Assert.Equal(
            called.Select(static target => ("M:Web.Endpoints.Map(Microsoft.AspNetCore.Builder.WebApplication)", target)).Order(),
            FrameworkCalls(store, snapshot));

        var page = store.GetDeadCandidatesPage(snapshot, null, null, null, false, false, false, 200, null);
        var dead = page.Candidates.Where(static c => c.Status == DeadCandidateStatus.ProvedDead)
            .Select(static c => c.SymbolId.Split('|')[0]).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain(called, dead.Contains);
        string[] uncalled =
        [
            "M:Web.TwoParsers.TryParse(System.String,Web.TwoParsers@)",
            "M:Web.Both.TryParse(System.String,Web.Both@)",
            $"M:Web.BothFromQuery.BindAsync({http})",
            $"M:Web.TwoBinders.BindAsync({http})",
            "M:Web.Body.TryParse(System.String,Web.Body@)",
            "M:Web.BodyElement.TryParse(System.String,Web.BodyElement@)",
            "M:Web.Service.TryParse(System.String,Web.Service@)",
            "M:Web.Unrouted.TryParse(System.String,Web.Unrouted@)",
            "M:Web.Plain.set_Id(System.Int32)",
            "M:Web.FormValue.set_Id(System.Int32)"
        ];
        Assert.All(uncalled, id => Assert.Contains(id, dead));
    }

    [Fact]
    public async Task ControllerActionParameters_CallTryParseFromTheAction()
    {
        CreateProject("Web", new Dictionary<string, string>
        {
            ["Items.cs"] = """
                           using Microsoft.AspNetCore.Http;
                           using Microsoft.AspNetCore.Mvc;

                           namespace Web;

                           public class Key
                           {
                               public static bool TryParse(string s, out Key v) { v = null; return true; }
                               public static ValueTask<Key> BindAsync(HttpContext c) => default;
                           }
                           public class Listed { public static bool TryParse(string s, out Listed v) { v = null; return true; } }
                           public class Body { public static bool TryParse(string s, out Body v) { v = null; return true; } }
                           public class Helper { public static bool TryParse(string s, out Helper v) { v = null; return true; } }

                           [Route("items")]
                           public class ItemsController : ControllerBase
                           {
                               [HttpGet("one")] public int One(Key key) => 1;
                               [HttpGet("many")] public int Many([FromQuery] List<Listed> keys) => 1;
                               [HttpPost("body")] public int Post([FromBody] Body body) => 1;
                               [NonAction] public int Skip(Helper helper) => 1;
                           }
                           """
        }, frameworkReferences: ["Microsoft.AspNetCore.App"]);

        var snapshot = await RunFullIndexAsync(DbPath);
        using var store = OpenStore(DbPath);

        Assert.Equal(
            [
                ("M:Web.ItemsController.Many(System.Collections.Generic.List{Web.Listed})", "M:Web.Listed.TryParse(System.String,Web.Listed@)"),
                ("M:Web.ItemsController.One(Web.Key)", "M:Web.Key.TryParse(System.String,Web.Key@)")
            ],
            FrameworkCalls(store, snapshot));
    }

    private static List<(string Source, string Target)> FrameworkCalls(SqliteIndexStore store, string snapshot) =>
        store.GetEdges(snapshot)
            .Where(static e => e is { Kind: "Calls", Provenance: Provenance.FrameworkDerived })
            .Select(static e => (e.SourceSymbolId.Split('|')[0], e.TargetSymbolId.Split('|')[0]))
            .Order()
            .ToList();
}
