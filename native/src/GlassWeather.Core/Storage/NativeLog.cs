using System.Globalization;
using System.Text;

namespace GlassWeather.Core.Storage;

public sealed class NativeLog(string profile, TimeProvider? time = null)
{
    private const int MaxBytes = 1024 * 1024;
    private readonly string path = Path.Combine(profile, "native.log");
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly SemaphoreSlim gate = new(1);

    public async Task AppendAsync(string message, CancellationToken token = default)
    {
        var stamp = clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        var line = $"{stamp} {message.Replace('\r', ' ').Replace('\n', ' ')}\n";
        if (Encoding.UTF8.GetByteCount(line) > MaxBytes)
            line = $"{stamp} [oversized log entry]\n";
        var bytes = Encoding.UTF8.GetBytes(line);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            await using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096,
                FileOptions.Asynchronous);
            if (stream.Length + bytes.Length > MaxBytes)
            {
                var retained = new byte[Math.Min(stream.Length, MaxBytes - bytes.Length)];
                stream.Seek(-retained.Length, SeekOrigin.End);
                var partial = stream.Position > 0;
                await stream.ReadExactlyAsync(retained, token).ConfigureAwait(false);
                var start = partial ? Array.IndexOf(retained, (byte)'\n') + 1 : 0;
                if (partial && start == 0) start = retained.Length;
                var tail = Encoding.UTF8.GetString(retained.AsSpan(start));
                await stream.DisposeAsync().ConfigureAwait(false);
                await AtomicFile.WriteAsync(path, tail + line, token).ConfigureAwait(false);
            }
            else
            {
                stream.Seek(0, SeekOrigin.End);
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }

    internal async Task TryAppendAsync(string message)
    {
        try { await AppendAsync(message).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Diagnostics deliberately use an allowlist of machine and configuration status fields.
    public static string Diagnostics(ConfigStore config) => string.Join(Environment.NewLine,
        "Glass Weather Native", $"OS {Environment.OSVersion.Version}", $".NET {Environment.Version}",
        $"Schema {config.Data.Num("schemaVersion")}", $"Recovery {config.Recovered ?? "none"}",
        $"Locations {config.WeatherPreferences().Locations.Count}", $"QWeather key configured {config.Data.Get("qweather").Flag("keyEnc")}");
}
