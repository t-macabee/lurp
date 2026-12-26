using Lurp.Mcp.Tools;
using Lurp.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lurp.Mcp;

internal static class McpServeHandler
{
    /// <summary>How long shutdown waits for an in-flight index run to stop.</summary>
    internal static readonly TimeSpan ShutdownIndexWait = TimeSpan.FromSeconds(30);

    /// <summary>Read tools registered on every serve session.</summary>
    internal static readonly Type[] ReadToolTypes =
    [
        typeof(ContextTool),
        typeof(SearchTool),
        typeof(ImpactTool),
        typeof(DiffTool),
        typeof(GetSymbolTool),
        typeof(DiagnosticsTool),
        typeof(StatusTool),
        typeof(DeadCandidatesTool),
        typeof(QueryTool),
    ];

    /// <summary>Write tools registered only behind <c>--enable-write-tools</c>.</summary>
    internal static readonly Type[] WriteToolTypes = [typeof(IndexTool)];

    public static Task Run(string[] args, Stream input, Stream output) =>
        Run(args, input, output, warmWorkspaceFactory: null);

    internal static async Task Run(string[] args, Stream input, Stream output, Func<WarmWorkspaceCache>? warmWorkspaceFactory)
    {
        var enableWriteTools = args.Contains("--enable-write-tools");

        await using var session = McpSessionContext.Create(args);
        using var warmWorkspace = enableWriteTools
            ? (warmWorkspaceFactory?.Invoke() ?? new WarmWorkspaceCache())
            : null;

        // Empty builder on purpose: the host must not read the target repo's
        // appsettings*.json, DOTNET_*/LURP_* environment configuration, or the
        // command-line arguments as host configuration. The session parses the
        // launch arguments it needs itself.
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging(logging =>
        {
            logging.ClearProviders();
            logging.SetMinimumLevel(LogLevel.Warning);
            logging.AddConsole();
        });
        builder.Services.Configure<ConsoleLoggerOptions>(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

        builder.Services.AddSingleton(session);
        builder.Services.AddSingleton<McpIndexSessionState>();
        using var inputGate = new InputDrainGate();
        var observingInput = new EofObservingStream(input, inputGate);
        var mcp = builder.Services.AddMcpServer()
            .WithStreamServerTransport(observingInput, output)
            .WithMessageFilters(filters => filters
                .AddIncomingFilter(next =>
                    async (context, cancellationToken) =>
                    {
                        inputGate.BeginMessage(context.JsonRpcMessage);
                        try
                        {
                            if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } request &&
                                FindInvalidParams(request.Params) is { } message)
                            {
                                await context.Server.SendMessageAsync(new JsonRpcError
                                {
                                    Id = request.Id,
                                    Error = new JsonRpcErrorDetail
                                    {
                                        Code = (int)McpErrorCode.InvalidParams,
                                        Message = message
                                    }
                                }, cancellationToken);
                                return;
                            }
                            await next(context, cancellationToken);
                        }
                        finally
                        {
                            inputGate.EndMessage();
                        }
                    })
                .AddOutgoingFilter(next =>
                    async (context, cancellationToken) =>
                    {
                        try
                        {
                            await next(context, cancellationToken);
                        }
                        finally
                        {
                            if (context.JsonRpcMessage is JsonRpcResponse or JsonRpcError)
                                inputGate.EndResponse((JsonRpcMessageWithId)context.JsonRpcMessage);
                        }
                    }))
            .WithRequestFilters(filters => filters
                .AddCallToolFilter(McpArgumentGuard.Filter)
                .AddListToolsFilter(McpToolSchema.ListToolsFilter))
            .WithSubscriptionsListenHandler((context, cancellationToken) =>
                HandleSubscriptionsListenAsync(context, inputGate, cancellationToken))
            // The cast selects WithTools(IEnumerable<Type>). Without it the generic
            // WithTools<TTool>(TTool target) overload binds the array as one tool instance
            // and registers no tool.
            .WithTools((IEnumerable<Type>)ReadToolTypes);

        // Write tools are opt-in: an agent that follows prompt-injected text must
        // not be able to start an index run or hard-delete annotations by default.
        if (enableWriteTools)
        {
            builder.Services.AddSingleton(warmWorkspace!);
            mcp.WithTools((IEnumerable<Type>)WriteToolTypes);
        }

        var host = builder.Build();

        // Resolve before RunAsync: RunAsync disposes the host, so the service
        // provider is unusable once it returns.
        var indexState = host.Services.GetRequiredService<McpIndexSessionState>();

        await host.RunAsync();

        // The stdio transport returns when the client disconnects. Do not let the
        // process exit while a background index run still writes: cancel it and
        // wait a bounded time. A run that outlives the wait leaves an incomplete
        // snapshot that the next successful index run prunes.
        var backgroundTask = indexState.Current?.BackgroundTask;
        if (backgroundTask != null)
        {
            indexState.CancelCurrent();
            try
            {
                // The background task catches its own exceptions, so only the wait can time out.
                await backgroundTask.WaitAsync(ShutdownIndexWait);
            }
            catch (TimeoutException)
            {
            }
        }
    }

    private static async ValueTask<EmptyResult> HandleSubscriptionsListenAsync(
        RequestContext<SubscriptionsListenRequestParams> context,
        InputDrainGate inputGate,
        CancellationToken cancellationToken)
    {
        var requested = context.Params?.Notifications ?? new SubscriptionsListenNotifications();
        var capabilities = context.Server.ServerOptions.Capabilities;
        var granted = new SubscriptionsListenNotifications
        {
            ToolsListChanged = requested.ToolsListChanged == true && (capabilities?.Tools?.ListChanged ?? true) ? true : null,
            PromptsListChanged = requested.PromptsListChanged == true && capabilities?.Prompts?.ListChanged == true ? true : null,
            ResourcesListChanged = requested.ResourcesListChanged == true && capabilities?.Resources?.ListChanged == true ? true : null,
            ResourceSubscriptions = requested.ResourceSubscriptions is { Count: > 0 } && capabilities?.Resources?.Subscribe == true
                ? [.. requested.ResourceSubscriptions]
                : null
        };
        var parameters = JsonSerializer.SerializeToNode(
            new SubscriptionsAcknowledgedNotificationParams { Notifications = granted },
            McpJsonUtilities.DefaultOptions) as JsonObject ?? new JsonObject();
        var meta = new JsonObject();
        var requestId = context.JsonRpcRequest.Id.Id;
        if (requestId is string text)
            meta[MetaKeys.SubscriptionId] = text;
        else if (requestId is long number)
            meta[MetaKeys.SubscriptionId] = number;
        parameters["_meta"] = meta;
        var notification = new JsonRpcNotification
        {
            Method = NotificationMethods.SubscriptionsAcknowledgedNotification,
            Params = parameters
        };
        if (context.JsonRpcRequest.Context?.RelatedTransport is { } relatedTransport)
            notification.Context = new JsonRpcMessageContext { RelatedTransport = relatedTransport };
        await context.Server.SendMessageAsync(notification, cancellationToken).ConfigureAwait(false);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, inputGate.InputClosed);
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        return new EmptyResult();
    }

    private static string? FindInvalidParams(JsonNode? parameters) => parameters switch
    {
        null => null,
        JsonObject values => values["arguments"] is null or JsonObject
            ? null
            : "Invalid params: arguments must be a JSON object.",
        _ => "Invalid params: params must be a JSON object."
    };

    private sealed class EofObservingStream : Stream
    {
        private readonly Stream _inner;
        private readonly InputDrainGate _gate;

        internal EofObservingStream(Stream inner, InputDrainGate gate)
        {
            _inner = inner;
            _gate = gate;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read > 0)
            {
                _gate.Observe(buffer.AsSpan(offset, read));
                return read;
            }
            if (read == 0 && count > 0 && _gate.HasUnterminatedLine)
            {
                buffer[offset] = (byte)'\n';
                _gate.Observe(buffer.AsSpan(offset, 1));
                return 1;
            }
            if (read == 0)
                _gate.EndOfInput();
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = _inner.Read(buffer);
            if (read > 0)
            {
                _gate.Observe(buffer[..read]);
                return read;
            }
            if (read == 0 && !buffer.IsEmpty && _gate.HasUnterminatedLine)
            {
                buffer[0] = (byte)'\n';
                _gate.Observe(buffer[..1]);
                return 1;
            }
            if (read == 0)
                _gate.EndOfInput();
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0)
            {
                _gate.Observe(buffer.Span[..read]);
                return read;
            }
            if (read == 0 && !buffer.IsEmpty && _gate.HasUnterminatedLine)
            {
                buffer.Span[0] = (byte)'\n';
                _gate.Observe(buffer.Span[..1]);
                return 1;
            }
            if (read == 0)
                await _gate.EndOfInputAsync(cancellationToken).ConfigureAwait(false);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int ReadByte()
        {
            var value = _inner.ReadByte();
            if (value >= 0)
            {
                _gate.Observe([(byte)value]);
                return value;
            }
            if (_gate.HasUnterminatedLine)
            {
                _gate.Observe([(byte)'\n']);
                return (byte)'\n';
            }
            _gate.EndOfInput();
            return value;
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class InputDrainGate : IDisposable
    {
        private const int MaxObservedLineBytes = 1024 * 1024;
        private readonly TimeSpan _idleFallback;
        private readonly Lock _lock = new();
        private readonly CancellationTokenSource _inputClosed = new();
        private readonly SemaphoreSlim _stateChanged = new(0);
        private readonly HashSet<RequestId> _pendingResponseIds = [];
        private readonly List<byte> _line = [];
        private int _expectedMessages;
        private int _handledMessages;
        private int _activeMessages;
        private int _expectedResponses;
        private int _sentResponses;
        private bool _hasNonWhitespace;
        private bool _lineOverflow;
        private bool _endOfInput;
        private bool _completed;

        internal InputDrainGate(TimeSpan? idleFallback = null)
        {
            _idleFallback = idleFallback ?? TimeSpan.FromSeconds(1);
        }

        internal CancellationToken InputClosed => _inputClosed.Token;

        internal bool HasUnterminatedLine
        {
            get
            {
                lock (_lock)
                    return _hasNonWhitespace;
            }
        }

        internal void Observe(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
                return;
            List<byte[]>? lines = null;
            lock (_lock)
            {
                foreach (var value in bytes)
                {
                    if (value == (byte)'\n')
                    {
                        var line = TakeLineLocked();
                        if (line is not null)
                            (lines ??= []).Add(line);
                    }
                    else if (!_lineOverflow)
                    {
                        if (_line.Count >= MaxObservedLineBytes)
                        {
                            _lineOverflow = true;
                            _line.Clear();
                        }
                        else
                        {
                            _line.Add(value);
                        }
                        if (value is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\v' or (byte)'\f'))
                            _hasNonWhitespace = true;
                    }
                }
            }
            if (lines is not null)
                foreach (var line in lines)
                    RecordLine(line);
        }

        private byte[]? TakeLineLocked()
        {
            byte[]? line = null;
            if (_hasNonWhitespace)
            {
                if (_lineOverflow)
                    _expectedMessages++;
                else
                    line = _line.ToArray();
            }
            _line.Clear();
            _hasNonWhitespace = false;
            _lineOverflow = false;
            return line;
        }

        private void RecordLine(byte[] line)
        {
            if (!IsJsonRpcMessage(Encoding.UTF8.GetString(line)))
                return;
            lock (_lock)
            {
                _expectedMessages++;
                TryComplete();
            }
            _stateChanged.Release();
        }

        internal void BeginMessage(JsonRpcMessage message)
        {
            lock (_lock)
            {
                _activeMessages++;
                if (message is JsonRpcRequest request && request.Method != "subscriptions/listen" &&
                    _pendingResponseIds.Add(request.Id))
                    _expectedResponses++;
            }
            _stateChanged.Release();
        }

        internal void EndMessage()
        {
            lock (_lock)
            {
                _activeMessages--;
                _handledMessages++;
                TryComplete();
            }
            _stateChanged.Release();
        }

        internal void EndResponse(JsonRpcMessageWithId message)
        {
            lock (_lock)
            {
                if (_pendingResponseIds.Remove(message.Id))
                {
                    _sentResponses++;
                    TryComplete();
                }
            }
            _stateChanged.Release();
        }

        internal void EndOfInput()
        {
            byte[]? line = null;
            lock (_lock)
            {
                if (!_endOfInput)
                    line = TakeLineLocked();
            }
            if (line is not null)
                RecordLine(line);
            var cancel = false;
            lock (_lock)
            {
                if (!_endOfInput)
                {
                    _endOfInput = true;
                    cancel = true;
                    TryComplete();
                }
            }
            if (cancel)
                _inputClosed.Cancel();
            while (true)
            {
                bool waitIdle;
                lock (_lock)
                {
                    if (_completed)
                        return;
                    waitIdle = _activeMessages == 0;
                }
                if (waitIdle)
                {
                    if (_stateChanged.Wait(_idleFallback))
                        continue;
                    lock (_lock)
                    {
                        if (_completed)
                            return;
                        if (_activeMessages > 0)
                            continue;
                        _completed = true;
                        return;
                    }
                }
                _stateChanged.Wait();
            }
        }

        internal async ValueTask EndOfInputAsync(CancellationToken cancellationToken)
        {
            byte[]? line = null;
            lock (_lock)
            {
                if (!_endOfInput)
                    line = TakeLineLocked();
            }
            if (line is not null)
                RecordLine(line);
            var cancel = false;
            lock (_lock)
            {
                if (!_endOfInput)
                {
                    _endOfInput = true;
                    cancel = true;
                    TryComplete();
                }
            }
            if (cancel)
                _ = _inputClosed.CancelAsync();
            while (true)
            {
                bool waitIdle;
                lock (_lock)
                {
                    if (_completed)
                        return;
                    waitIdle = _activeMessages == 0;
                }
                if (waitIdle)
                {
                    if (await _stateChanged.WaitAsync(_idleFallback, cancellationToken).ConfigureAwait(false))
                        continue;
                    lock (_lock)
                    {
                        if (_completed)
                            return;
                        if (_activeMessages > 0)
                            continue;
                        _completed = true;
                        return;
                    }
                }
                await _stateChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private static bool IsJsonRpcMessage(string line)
        {
            try
            {
                return JsonSerializer.Deserialize(line, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage))) is JsonRpcMessage;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private void TryComplete()
        {
            if (_completed || !_endOfInput)
                return;
            if (_handledMessages < _expectedMessages || _sentResponses < _expectedResponses)
                return;
            _completed = true;
        }

        public void Dispose()
        {
            _inputClosed.Dispose();
            _stateChanged.Dispose();
        }
    }
}
