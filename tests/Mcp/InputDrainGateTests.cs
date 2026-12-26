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
        using var gate = new McpServeHandler.InputDrainGate(Timeout.InfiniteTimeSpan);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedLineDoesNotBlockEndOfInputAfterTheActiveMessage(bool asynchronous)
    {
        using var gate = new McpServeHandler.InputDrainGate();
        const string active = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}";
        const string rejected =
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"lurp_status\",\"arguments\":{},\"arguments\":{}}}";
        gate.Observe(Encoding.UTF8.GetBytes($"{active}\n{rejected}\n"));
        var message = Parse(active);
        gate.BeginMessage(message);
        using var stop = new CancellationTokenSource();
        var eof = asynchronous
            ? gate.EndOfInputAsync(stop.Token).AsTask()
            : Task.Factory.StartNew(gate.EndOfInput, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Task.Delay(TimeSpan.FromMilliseconds(1500));
        Assert.False(eof.IsCompleted);

        gate.EndResponse((JsonRpcMessageWithId)message);
        gate.EndMessage();
        await eof.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverflowedLineCountsAsExpectedMessage(bool asynchronous)
    {
        using var gate = new McpServeHandler.InputDrainGate(Timeout.InfiniteTimeSpan);
        var overflowed = OverflowedNotification();
        const string request = "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}";
        gate.Observe(Encoding.UTF8.GetBytes($"{overflowed}\n{request}\n"));
        gate.BeginMessage(Parse(overflowed));
        gate.EndMessage();
        var eof = StartEndOfInput(gate, asynchronous);

        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.False(eof.IsCompleted);

        var message = Parse(request);
        gate.BeginMessage(message);
        gate.EndMessage();
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.False(eof.IsCompleted);

        gate.EndResponse((JsonRpcMessageWithId)message);
        await eof.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndOfInputWaitsForTrailingUnterminatedOverflowedLine(bool asynchronous)
    {
        using var gate = new McpServeHandler.InputDrainGate(Timeout.InfiniteTimeSpan);
        var overflowed = OverflowedNotification();
        gate.Observe(Encoding.UTF8.GetBytes(overflowed));
        var eof = StartEndOfInput(gate, asynchronous);

        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.False(eof.IsCompleted);

        gate.BeginMessage(Parse(overflowed));
        gate.EndMessage();
        await eof.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverflowedWhitespaceLineDoesNotDelayEndOfInput(bool asynchronous)
    {
        using var gate = new McpServeHandler.InputDrainGate();
        gate.Observe(Encoding.UTF8.GetBytes(new string(' ', OverflowedPayloadLength) + "\n"));

        await StartEndOfInput(gate, asynchronous).WaitAsync(TimeSpan.FromMilliseconds(500));
    }

    private const int OverflowedPayloadLength = 1_100_000;

    private static string OverflowedNotification() =>
        "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/test\",\"params\":{\"data\":\"" +
        new string('x', OverflowedPayloadLength) + "\"}}";

    private static Task StartEndOfInput(McpServeHandler.InputDrainGate gate, bool asynchronous) =>
        asynchronous
            ? gate.EndOfInputAsync(CancellationToken.None).AsTask()
            : Task.Factory.StartNew(gate.EndOfInput, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
