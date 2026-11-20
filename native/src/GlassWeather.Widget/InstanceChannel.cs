using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GlassWeather.Widget;

internal sealed class InstanceChannel : IDisposable
{
    private const string AppId = "io.github.glassweather.widget";
    private readonly Mutex mutex;
    private readonly CancellationTokenSource stop = new();
    private readonly string name;
    private Task? listener;

    public InstanceChannel(WidgetOptions options)
    {
        name = options.Isolated ? AppId + "." + Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(options.Profile).ToUpperInvariant()))[..12]) : AppId;
        mutex = new Mutex(initiallyOwned: true, @"Local\" + name, out var owned);
        Primary = owned;
        // Listen right away: a second launch during startup (autostart + a double-click) must not time out.
        if (Primary) listener = ListenAsync(Deliver, _ => { });
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<string[]> early = new();
    private Action<string[]>? handler;
    private Action<string>? logger;
    private void Deliver(string[] args)
    {
        if (Volatile.Read(ref handler) is { } h) h(args);
        else early.Enqueue(args);
    }

    public bool Primary { get; }

    public async Task ForwardAsync(string[] args)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var connection = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await connection.ConnectAsync(timeout.Token).ConfigureAwait(false);
        await JsonSerializer.SerializeAsync(connection, args, cancellationToken: timeout.Token).ConfigureAwait(false);
        await connection.FlushAsync(timeout.Token).ConfigureAwait(false);
    }

    public void Listen(Action<string[]> onCommand, Action<string> log)
    {
        logger = log;
        Volatile.Write(ref handler, onCommand);
        while (early.TryDequeue(out var args)) onCommand(args);
    }

    private async Task ListenAsync(Action<string[]> onCommand, Action<string> log)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var connection = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await connection.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                using var reader = new StreamReader(connection, Encoding.UTF8);
                var buffer = new char[4096];
                var read = await reader.ReadBlockAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
                if (read == 0 || read == buffer.Length) continue;
                var args = JsonSerializer.Deserialize<string[]>(buffer.AsSpan(0, read));
                if (args != null) onCommand(args);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or ArgumentException or JsonException or OperationCanceledException)
            {
                (logger ?? log)("Could not receive command: " + ex.GetType().Name);
            }
        }
    }

    private bool disposed;
    public void Dispose()
    {
        // may run twice: Program releases the instance early when it restarts itself outside a package
        if (disposed) return;
        disposed = true;
        stop.Cancel();
        listener?.GetAwaiter().GetResult();
        stop.Dispose();
        if (Primary) mutex.ReleaseMutex();
        mutex.Dispose();
    }
}
