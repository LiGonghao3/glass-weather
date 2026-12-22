using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlassWeather.Core.Storage;

/// <summary>
/// The last crash of either program, kept as <c>crash.json</c> in the profile and offered to the user until they report it. It
/// never leaves the computer by itself. It holds only what a stranger may read: version, Windows version, the error's type
/// and code, and the method names on the stack; no error messages, since those can carry a place, an address or a file path.
/// </summary>
public sealed partial record CrashReport(DateTimeOffset Time, string Program, string Version, string Windows, string Error,
    IReadOnlyList<string> Stack, bool Notified = false, bool Reported = false)
{
    private const string FileName = "crash.json";
    private const string Issues = "https://github.com/LiGonghao3/glass-weather/issues/new";
    private const int MaxLines = 60, MaxUrl = 6000;
    /// <summary>An older crash is no longer worth asking about.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(14);

    /// <summary>The program's version with a short commit id, e.g. 0.3.0+73866d9.</summary>
    public static string AppVersion { get; } = ShortVersion(
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "");

    internal static string ShortVersion(string version)
    {
        var plus = version.IndexOf('+');
        return plus > 0 ? version[..Math.Min(version.Length, plus + 8)] : version;
    }

    public static CrashReport From(Exception error, string program, DateTimeOffset now)
    {
        var name = new StringBuilder();
        var stack = new List<string>();
        for (var e = error; e != null && stack.Count < MaxLines; e = e.InnerException)
        {
            if (name.Length > 0) { name.Append(" <- "); stack.Add("--- " + e.GetType().FullName); }
            name.Append(e.GetType().Name).Append(CultureInfo.InvariantCulture, $" 0x{e.HResult:X8}");
            foreach (var line in (e.StackTrace ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (stack.Count < MaxLines) stack.Add(WithoutFolder(line));
        }
        return new(now, program, AppVersion, Environment.OSVersion.Version.ToString(), name.ToString(), stack);
    }

    /// <summary>A crash as Windows recorded it (WindowsCrashLog).</summary>
    internal static CrashReport FromWindows(DateTimeOffset time, string program, string version, string error, IEnumerable<string> stack) =>
        new(time, program, version, Environment.OSVersion.Version.ToString(), error, stack.Take(MaxLines).ToArray());

    internal static string WithoutFolder(string stackLine) => SourcePath().Replace(stackLine, " (${file}:${line})");

    // " in D:\folder\File.cs:line 12" (a build with debug symbols) -> " (File.cs:12)"
    [GeneratedRegex(@" in (?:.*[\\/])?(?<file>[^\\/:]+):line (?<line>\d+)$")]
    private static partial Regex SourcePath();

    /// <summary>Saves the report over the last one. The same crash again neither notifies nor asks for a report a second time.</summary>
    public void Save(string profile)
    {
        try
        {
            var last = Read(profile, Time);
            var same = last != null && last.Error == Error && last.Version == Version && last.Program == Program &&
                last.Stack.FirstOrDefault() == Stack.FirstOrDefault();
            Write(profile, this with { Notified = same && last!.Notified, Reported = same && last!.Reported });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static CrashReport? Read(string profile, DateTimeOffset now)
    {
        try
        {
            var report = JsonSerializer.Deserialize<CrashReport>(File.ReadAllBytes(Path.Combine(profile, FileName)));
            return report is { Error: not null, Stack: not null } && now - report.Time < Kept ? report : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return null; }
    }

    public static void MarkNotified(string profile, CrashReport report)
    {
        try { Write(profile, report with { Notified = true }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static void MarkReported(string profile, CrashReport report)
    {
        try { Write(profile, report with { Notified = true, Reported = true }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // called while the process is going down: plain and synchronous
    private static void Write(string profile, CrashReport report)
    {
        Directory.CreateDirectory(profile);
        File.WriteAllBytes(Path.Combine(profile, FileName), JsonSerializer.SerializeToUtf8Bytes(report));
    }

    /// <summary>The report as the issue shows it.</summary>
    public string Text()
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Glass Weather {Version} · {Program} · Windows {Windows}\n");
        text.Append(CultureInfo.InvariantCulture, $"{Time.UtcDateTime:yyyy-MM-dd HH:mm} UTC\n{Error}\n");
        foreach (var line in Stack) text.Append(line).Append('\n');
        return text.ToString();
    }

    /// <summary>GitHub's "new issue" page with this report filled in; nothing is sent until the user submits it there.</summary>
    public string IssueUrl(string question)
    {
        var title = Uri.EscapeDataString($"Crash: {Error} ({Version})");
        var lines = Text().TrimEnd('\n').Split('\n').ToList();
        while (true)
        {
            var url = $"{Issues}?title={title}&body={Uri.EscapeDataString($"{question}\n\n\n```\n{string.Join('\n', lines)}\n```\n")}";
            if (url.Length <= MaxUrl || lines.Count <= 4) return url;
            lines.RemoveAt(lines.Count - 1);
        }
    }
}

/// <summary>
/// Notices the crashes the program cannot record itself: a file says it is running, and is removed on a normal exit. When
/// the file is still there at the next start, Windows' own application log says whether that run crashed; a run ended by a
/// shutdown, the Task Manager or an update left nothing there and is not a crash.
/// </summary>
public sealed class RunMarker
{
    private readonly string path;
    /// <summary>The run before this one when it did not end normally.</summary>
    public (int Pid, DateTimeOffset Started, string Version)? Unfinished { get; }

    public RunMarker(string profile, int pid, DateTimeOffset now)
    {
        path = Path.Combine(profile, "running.json");
        try
        {
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
                Unfinished = (doc.RootElement.GetProperty("pid").GetInt32(), doc.RootElement.GetProperty("started").GetDateTimeOffset(),
                    doc.RootElement.GetProperty("version").GetString() ?? "");   // an update may have come in between
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException) { }
        try
        {
            Directory.CreateDirectory(profile);
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new { pid, started = now, version = CrashReport.AppVersion }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Finished()
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
