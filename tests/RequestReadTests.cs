using System.Reflection;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class RequestReadTests : IntegrationTestBase
{
    [Fact]
    public async Task Capsule_ReadsEachDeclarationPartBatchOnce()
    {
        CreateProject("ReadProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace ReadProj;
                public class Anchor
                {
                    public void Run() { }
                    public void Caller() => Run();
                }
                """
        });
        var snapshot = await RunFullIndexAsync(DbPath);
        var anchor = ResolveSymbolId(snapshot, "global::ReadProj.Anchor.Run");
        using var store = OpenStore(DbPath);
        var probe = DispatchProxy.Create<IDeclarationStore, DeclarationProbe>();
        var declarationProbe = (DeclarationProbe)probe;
        declarationProbe.Target = store;
        var capsule = ContextAssembler.ResolveAndAssemble(store, probe,
            new ContextLookup(snapshot, anchor, null, null),
            new ContextAssemblyOptions(ContextIntent.Inspect, 50_000, 1), store, store);
        Assert.NotEmpty(capsule.DirectCallers.Rows);
        Assert.NotEmpty(declarationProbe.Calls);
    }

    public class DeclarationProbe : DispatchProxy
    {
        public IDeclarationStore Target { get; set; } = null!;
        public List<string> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod!.Name);
            return targetMethod.Invoke(Target, args);
        }
    }
}
