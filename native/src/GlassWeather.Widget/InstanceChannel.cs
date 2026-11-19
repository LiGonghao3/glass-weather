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

    public void Listen(Action<string[]> onCommand, Action<string> log) => listener = ListenAsync(onCommand, log);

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
                log("Could not receive command: " + ex.GetType().Name);
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener?.GetAwaiter().GetResult();
        stop.Dispose();
        if (Primary) mutex.ReleaseMutex();
        mutex.Dispose();
    }
}
