using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace GlassWeather.Core.Storage;

/// <summary>
/// Reads from Windows' application log how a program crashed. Two entries may exist: "Application Error" 1000 names the
/// module and exception code (missing when Windows Error Reporting is off), ".NET Runtime" 1026 has the managed stack.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class WindowsCrashLog
{
    private const uint QueryChannelPath = 0x1, QueryReverse = 0x200, RenderEventXml = 1;
    [LibraryImport("wevtapi", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint EvtQuery(nint session, string path, string query, uint flags);
    [LibraryImport("wevtapi")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtNext(nint results, uint size, out nint item, uint timeout, uint flags, out uint returned);
    [LibraryImport("wevtapi", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtRender(nint context, nint item, uint flags, uint bufferBytes, [Out] char[]? buffer, out uint used, out uint properties);
    [LibraryImport("wevtapi")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtClose(nint handle);

    /// <summary>The crash of process <paramref name="pid"/> since <paramref name="since"/>, or null when Windows recorded none.</summary>
    public static CrashReport? Find(int pid, DateTimeOffset since, string program, string version)
    {
        var from = since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var results = EvtQuery(0, "Application", "*[System[((Provider[@Name='Application Error'] and EventID=1000) or " +
            $"(Provider[@Name='.NET Runtime'] and EventID=1026)) and TimeCreated[@SystemTime>='{from}']]]", QueryChannelPath | QueryReverse);
        if (results == 0) return null;
        var entries = new List<Entry>();
        try
        {
            for (var i = 0; i < 200 && EvtNext(results, 1, out var item, 1000, 0, out _); i++)
            {
                try
                {
                    EvtRender(0, item, RenderEventXml, 0, null, out var bytes, out _);
                    var buffer = new char[bytes / 2 + 1];
                    if (EvtRender(0, item, RenderEventXml, (uint)buffer.Length * 2, buffer, out _, out _) &&
                        Parse(new string(buffer).TrimEnd('\0')) is { } entry && entry.Pid == pid) entries.Add(entry);
                }
                finally { EvtClose(item); }
            }
        }
        finally { EvtClose(results); }
        return Combine(entries, program, version);
    }

    internal sealed record Entry(int Pid, DateTimeOffset Time, bool FromRuntime, string? Error, string[] Stack);

    internal static CrashReport? Combine(IReadOnlyList<Entry> entries, string program, string version) => entries.Count == 0 ? null
        : CrashReport.FromWindows(entries.Min(e => e.Time), program, version,
            entries.OrderBy(e => e.FromRuntime).Select(e => e.Error).FirstOrDefault(e => e != null) ?? "NativeCrash",
            entries.OrderBy(e => e.FromRuntime).SelectMany(e => e.Stack));

    internal static Entry? Parse(string xml)
    {
        try
        {
            var root = XDocument.Parse(xml).Root!;
            var ns = root.Name.Namespace;
            var system = root.Element(ns + "System")!;
            var time = DateTimeOffset.Parse(system.Element(ns + "TimeCreated")!.Attribute("SystemTime")!.Value,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            var data = root.Element(ns + "EventData")!.Elements(ns + "Data").Select(d => d.Value).ToArray();
            if (system.Element(ns + "EventID")!.Value == "1026")
            {
                // "Exception Info: System.X: message" or "Exception Info: exception code c0000005, ...": never the message
                var info = ExceptionInfo().Match(data[0]);
                var error = info.Groups["code"].Success ? "0x" + info.Groups["code"].Value.ToUpperInvariant()
                    : info.Groups["type"].Success ? info.Groups["type"].Value[(info.Groups["type"].Value.LastIndexOf('.') + 1)..] : null;
                return new(int.Parse(system.Element(ns + "Execution")!.Attribute("ProcessID")!.Value, CultureInfo.InvariantCulture), time, true, error,
                    data[0].Split('\n', StringSplitOptions.TrimEntries).Where(l => l.StartsWith("at ", StringComparison.Ordinal))
                        .Select(CrashReport.WithoutFolder).ToArray());
            }
            // in order: program, version, time stamp, module, version, time stamp, exception code, offset, process id (hex)
            if (data.Length < 9) return null;
            var id = data[8].StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? data[8][2..] : data[8];
            return new(int.Parse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture), time, false,
                $"{data[3]} 0x{data[6].ToUpperInvariant()}", [$"{data[3]}+0x{data[7].TrimStart('0')}"]);
        }
        catch (Exception e) when (e is XmlException or NullReferenceException or FormatException or IndexOutOfRangeException or OverflowException) { return null; }
    }

    [GeneratedRegex(@"^Exception Info: (?:exception code (?<code>[0-9a-fA-F]+)|(?<type>[\w.+`]+))", RegexOptions.Multiline)]
    private static partial Regex ExceptionInfo();
}
