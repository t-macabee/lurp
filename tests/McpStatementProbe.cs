using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Parity.Shared;
using Lurp.Storage;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Protocol;

namespace Lurp.Tests;

internal sealed class McpStatementProbe : IDisposable
{
    private static readonly Dictionary<string, (Type Tool, string Method)> Tools = new(StringComparer.Ordinal)
    {
        ["lurp_impact"] = (typeof(ImpactTool), nameof(ImpactTool.LurpImpact)),
        ["lurp_query"] = (typeof(QueryTool), nameof(QueryTool.LurpQuery)),
        ["lurp_get_symbol"] = (typeof(GetSymbolTool), nameof(GetSymbolTool.LurpGetSymbol)),
        ["lurp_context"] = (typeof(ContextTool), nameof(ContextTool.LurpContext))
    };

    private readonly StatementTrace _trace;

    public McpSessionContext Session { get; }
    public SqliteConnection Connection { get; }

    public McpStatementProbe(string[] sessionArgs)
    {
        Session = McpSessionContext.Create(sessionArgs);
        var prewarmed = Session.OpenReadStore();
        Connection = WriteObserver.GetStoreConnection(prewarmed);
        _trace = new StatementTrace(Connection);
        _trace.Start();
        prewarmed.Dispose();
    }

    public static void AssertZeroWindow(SqliteConnection connection)
    {
        using var probe = new StatementTrace(connection);
        probe.Start();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1;";
        command.ExecuteScalar();
        command.ExecuteScalar();
        Assert.Equal(2, probe.Statements.Count);
        probe.Clear();
        Assert.Empty(probe.Statements);
    }

    public static string[] SessionArgs(string solutionPath, string outputDir) =>
        [$"--solution={solutionPath}", $"--output-dir={outputDir}"];

    public TracedCall Trace(string toolName, Dictionary<string, object?> arguments)
    {
        var (toolType, methodName) = Tools[toolName];
        var tool = Activator.CreateInstance(toolType, Session)
                   ?? throw new InvalidOperationException($"Could not create {toolType.Name}.");
        var method = toolType.GetMethod(methodName)
                     ?? throw new InvalidOperationException($"No method {methodName} on {toolType.Name}.");
        Session.InvalidateFreshnessCache();
        _trace.Clear();
        object? result;
        try
        {
            result = method.Invoke(tool, Bind(method, arguments));
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }

        var statements = _trace.Statements.ToList();
        var payload = McpToolText.Of((CallToolResult)result!);
        var pooled = Session.OpenReadStore();
        Assert.Same(Connection, WriteObserver.GetStoreConnection(pooled));
        pooled.Dispose();
        return new TracedCall(statements, payload);
    }

    public static async Task AssertMcpParityAsync(string toolName, string[] sessionArgs, Dictionary<string, object?> arguments, string tracedPayload)
    {
        using var server = McpServeProcess.Start(LurpTool.Argv(["--mode=serve", .. sessionArgs]));
        var timeout = TimeSpan.FromSeconds(60);
        await server.Client.InitializeAsync("statement-parity", timeout);
        var result = await server.Client.CallToolAsync(toolName, arguments, timeout);
        var serverPayload = result.GetProperty("structuredContent").GetRawText();
        Assert.Equal(Comparable(tracedPayload), Comparable(serverPayload));
        Assert.Equal(0, server.Close(5000));
    }

    public static string Comparable(string json)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        if (node["freshness"] is JsonObject freshness)
            freshness.Remove("checked_at_utc");
        return node.ToJsonString();
    }

    private static object?[] Bind(MethodInfo method, Dictionary<string, object?> arguments)
    {
        var parameters = method.GetParameters();
        var values = new object?[parameters.Length];
        for (var index = 0; index < parameters.Length; index++)
        {
            var parameter = parameters[index];
            if (arguments.TryGetValue(parameter.Name!, out var value))
                values[index] = value;
            else if (parameter.ParameterType == typeof(CancellationToken))
                values[index] = CancellationToken.None;
            else if (parameter.HasDefaultValue)
                values[index] = parameter.DefaultValue is null or DBNull ? null : parameter.DefaultValue;
            else
                values[index] = null;
        }
        return values;
    }

    public void Dispose()
    {
        _trace.Dispose();
        Session.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

internal sealed record TracedCall(List<string> Statements, string Payload);
