using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using GlassWeather.Core;
using GlassWeather.Core.Fusion;
using GlassWeather.Core.Providers;

const string usage = "Usage: GlassWeather.Core.Cli <lat> <lon> [--json] [--alerts] [--profile=<directory>]";
Console.OutputEncoding = Encoding.UTF8;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var positional = new List<string>();
var json = false;
var alertsOnly = false;
for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (arg is "--help" or "-h") { Console.WriteLine(usage); return 0; }
    if (arg == "--json") json = true;
    else if (arg == "--alerts") alertsOnly = true;
    // The CLI is stateless. Accept the isolated profile argument used by the headless test commands.
    else if (arg.StartsWith("--profile=", StringComparison.Ordinal) && arg.Length > "--profile=".Length) { }
    else if (arg.StartsWith("--", StringComparison.Ordinal)) return UsageError("Unknown or incomplete option: " + arg);
    else positional.Add(arg);
}

if (positional.Count != 2 || !double.TryParse(positional[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
    !double.TryParse(positional[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) ||
    !double.IsFinite(lat) || !double.IsFinite(lon) || Math.Abs(lat) > 90 || Math.Abs(lon) > 180)
    return UsageError("Latitude/longitude must be valid numbers (lat -90..90, lon -180..180)");

var host = Environment.GetEnvironmentVariable("QWEATHER_HOST");
var key = Environment.GetEnvironmentVariable("QWEATHER_KEY");
var credentials = !string.IsNullOrEmpty(host) && !string.IsNullOrEmpty(key) ? new QWeatherCredentials(host, key) : null;
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    if (alertsOnly)
    {
        // official warnings in force here (no fusion): which services cover the position, and what they say
        var result = await new GlassWeather.Core.Alerts.AlertService().FetchAsync(lat, lon, stop.Token);
        var options = new JsonSerializerOptions(WeatherJson.Options) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        Console.WriteLine(JsonSerializer.Serialize(result, options));
        return 0;
    }
    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var batch = await new WeatherClient().FetchAsync(new(lat, lon), now, credentials, includeExtras: false, token: stop.Token);
    if (!batch.Sources.Any(s => !s.Flag("error") && !s.Flag("na")))
    {
        var errors = batch.Sources.Where(s => s.Flag("error")).Select(s => $"{s.Text("label") ?? s.Text("source")}: {s.Text("error")}").ToArray();
        Console.Error.WriteLine(errors.Length == 0 ? "All weather sources failed" : string.Join("; ", errors));
        return 1;
    }
    var fused = new WeatherFusion(FusionPriors.LoadDefault()).Fuse(batch.Sources, new(
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), batch.TzOffset, Elevation: batch.Elevation));
    if (json)
    {
        var options = new JsonSerializerOptions(WeatherJson.Options) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        Console.WriteLine(JsonSerializer.Serialize(fused, options));
    }
    else PrintTable(fused);
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static string Fmt(double? value, int digits = 1) => value?.ToString($"F{digits}", CultureInfo.InvariantCulture) ?? "—";

static void PrintTable(FusedWeather weather)
{
    Console.WriteLine("Sources:");
    Console.WriteLine("  Label  Temp °C  Status  Share  Observation");
    foreach (var s in weather.Sources)
    {
        var obs = s.Obs is { } o ? $"obs {o.DistKm} km, Δz {o.Dz} m, {o.AgeMin} min old" : "";
        Console.WriteLine($"  {s.Label ?? s.Source}  {Fmt(s.Temp)}  {s.Status}  {s.Share * 100:F1}%  {obs}".TrimEnd());
    }

    var c = weather.Current;
    Console.WriteLine();
    if (!c.HasValue()) Console.WriteLine("Fused current: no usable current data");
    else
    {
        var spread = c.Num("spread") is { } value ? " ±" + Fmt(value) : "";
        var dir = c.NonEmpty("windDir") is { } windDir ? " " + windDir : "";
        var scale = c.Num("windScale") is { } beaufort ? $" (B{beaufort})" : "";
        Console.WriteLine($"Fused current: {Fmt(c.Num("temp"))}°C{spread}, humidity {Fmt(c.Num("humidity"), 0)}%, wind {Fmt(c.Num("wind"))} km/h{dir}{scale}, category {c.NonEmpty("catZh") ?? c.Text("cat") ?? "—"}");
    }

    Console.WriteLine("\nNext 6 hours:");
    if (weather.Hourly.Count == 0) Console.WriteLine("  (no hourly data)");
    foreach (var h in weather.Hourly.Take(6))
        Console.WriteLine($"  {DateTimeOffset.FromUnixTimeMilliseconds(h.T + weather.TzOffset * 1000L):yyyy-MM-dd HH:mm}  {Fmt(h.Temp)}°C");
    Console.WriteLine("\nNext 3 days:");
    if (weather.Daily.Count == 0) Console.WriteLine("  (no daily data)");
    foreach (var d in weather.Daily.Take(3))
        Console.WriteLine($"  {d.Text("date")}  max {Fmt(d.Num("max"))}°C  min {Fmt(d.Num("min"))}°C");
}

static int UsageError(string error)
{
    Console.Error.WriteLine(error);
    Console.Error.WriteLine(usage);
    return 2;
}
