using System.Text;
using System.Text.Json;
using Lurp.Mcp;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Lurp.Tests.Mcp;

public sealed class InputDrainGateTests
{
    private static JsonRpcMessage Parse(string json) =>
        (JsonRpcMessage)JsonSerializer.Deserialize(json, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)))!;

    [Fact]
    public async Task EndOfInputWaitsForTrailingUnterminatedLine()
    {
        using var gate = new McpServeHandler.InputDrainGate();
        gate.Observe(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}"));
        using var started = new ManualResetEventSlim();
        var eof = Task.Factory.StartNew(() =>
        {
            started.Set();
            gate.EndOfInput();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        await Task.Delay(200);
        Assert.False(eof.IsCompleted);
        var message = Parse("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        gate.BeginMessage(message);
        gate.EndMessage();
        await eof.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task DuplicateRequestIdDoesNotAddExpectedResponse()
    {
        using var gate = new McpServeHandler.InputDrainGate();
        var line = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}\n";
        gate.Observe(Encoding.UTF8.GetBytes(line + line));
        var message = Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}");
        gate.BeginMessage(message);
        gate.EndMessage();
        gate.BeginMessage(message);
        gate.EndMessage();
        gate.EndResponse((JsonRpcMessageWithId)message);
        var eof = Task.Run(gate.EndOfInput);
        Assert.True(await Task.WhenAny(eof, Task.Delay(TimeSpan.FromMilliseconds(500))) == eof);
    }
}
