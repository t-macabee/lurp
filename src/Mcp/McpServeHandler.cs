using Lurp.Mcp.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

namespace Lurp.Mcp;

internal static class McpServeHandler
{
    /// <summary>How long shutdown waits for an in-flight index run to stop.</summary>
    internal static readonly TimeSpan ShutdownIndexWait = TimeSpan.FromSeconds(30);

    /// <summary>Read tools registered on every serve session.</summary>
    internal static readonly Type[] ReadToolTypes =
    [
        typeof(ContextTool),
        typeof(GetSourceTool),
        typeof(OutlineTool),
        typeof(NavigateTool),
        typeof(FindSymbolTool),
        typeof(SearchTool),
        typeof(ImpactTool),
        typeof(DiffTool),
        typeof(GetSymbolTool),
        typeof(AnnotationsTool),
        typeof(DiagnosticsTool),
        typeof(GrepTool),
        typeof(StatusTool),
        typeof(TimingsTool),
        typeof(RefreshTool),
        typeof(DeadCandidatesTool),
        typeof(QueryTool),
    ];

    /// <summary>Write tools registered only behind <c>--enable-write-tools</c>.</summary>
    internal static readonly Type[] WriteToolTypes = [typeof(IndexTool), typeof(RetractAnnotationTool)];

    public static async Task Run(string[] args)
    {
        var enableWriteTools = args.Contains("--enable-write-tools");

        await using var session = McpSessionContext.Create(args);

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
        var endOfInput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new EofObservingStream(Console.OpenStandardInput(), () => endOfInput.TrySetResult());
        var mcp = builder.Services.AddMcpServer()
            .WithStreamServerTransport(input, Console.OpenStandardOutput())
            .WithRequestFilters(filters => filters
                .AddCallToolFilter(McpArgumentGuard.Filter)
                .AddListToolsFilter(McpToolSchema.ListToolsFilter))
            // The cast selects WithTools(IEnumerable<Type>). Without it the generic
            // WithTools<TTool>(TTool target) overload binds the array as one tool instance
            // and registers no tool.
            .WithTools((IEnumerable<Type>)ReadToolTypes);

        // Write tools are opt-in: an agent that follows prompt-injected text must
        // not be able to start an index run or hard-delete annotations by default.
        if (enableWriteTools)
        {
            mcp.WithTools((IEnumerable<Type>)WriteToolTypes);
        }

        var host = builder.Build();

        // Resolve before RunAsync: RunAsync disposes the host, so the service
        // provider is unusable once it returns.
        var indexState = host.Services.GetRequiredService<McpIndexSessionState>();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        _ = endOfInput.Task.ContinueWith(
            _ => lifetime.StopApplication(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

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

    private sealed class EofObservingStream : Stream
    {
        private readonly Stream _inner;
        private readonly Action _onEnd;
        private int _signaled;

        internal EofObservingStream(Stream inner, Action onEnd)
        {
            _inner = inner;
            _onEnd = onEnd;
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
            if (read == 0)
                Signal();
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = _inner.Read(buffer);
            if (read == 0)
                Signal();
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                Signal();
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int ReadByte()
        {
            var value = _inner.ReadByte();
            if (value == -1)
                Signal();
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

        private void Signal()
        {
            if (Interlocked.Exchange(ref _signaled, 1) == 0)
                _onEnd();
        }
    }
}
