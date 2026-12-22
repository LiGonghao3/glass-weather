using GlassWeather.Core.Storage;
using System.Runtime.Versioning;
using Xunit;

namespace GlassWeather.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class CrashReportTests : IDisposable
{
    private readonly string profile = Directory.CreateTempSubdirectory("gw-crash-").FullName;
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    public void Dispose() => Directory.Delete(profile, recursive: true);

    private static Exception Thrown(string message, Exception? inner = null)
    {
        try { throw new InvalidOperationException(message, inner); }
        catch (Exception e) { return e; }
    }

    [Fact]
    public void NeverContainsMessagesOrFolders()
    {
        var error = Thrown(@"secret-place 12.3456 C:\Users\someone\key", new HttpRequestException("https://api.example/?key=abc"));
        CrashReport.From(error, "widget", Now).Save(profile);
        var report = CrashReport.Read(profile, Now)!;
        foreach (var text in new[] { report.Text(), Uri.UnescapeDataString(report.IssueUrl("?")), File.ReadAllText(Path.Combine(profile, "crash.json")) })
        {
            foreach (var secret in new[] { "secret-place", "12.3456", "someone", "api.example", "abc", @":\" }) Assert.DoesNotContain(secret, text);
            Assert.Contains("InvalidOperationException", text);
            Assert.Contains("HttpRequestException", text);
            Assert.Contains(nameof(Thrown), text);
        }
    }

    [Fact]
    public void TheSameCrashAsksOnce()
    {
        var error = Thrown("a");
        CrashReport.From(error, "widget", Now).Save(profile);
        Assert.False(CrashReport.Read(profile, Now)!.Notified);
        CrashReport.MarkNotified(profile, CrashReport.Read(profile, Now)!);
        CrashReport.From(error, "widget", Now.AddHours(1)).Save(profile);
        Assert.True(CrashReport.Read(profile, Now.AddHours(1))!.Notified);
        CrashReport.From(new ArgumentException(), "widget", Now.AddHours(2)).Save(profile);
        Assert.False(CrashReport.Read(profile, Now.AddHours(2))!.Notified);
        Assert.Null(CrashReport.Read(profile, Now.AddDays(30)));
        // reported: the same crash is not offered again, a different one is
        CrashReport.MarkReported(profile, CrashReport.Read(profile, Now.AddHours(2))!);
        CrashReport.From(new ArgumentException(), "widget", Now.AddHours(3)).Save(profile);
        Assert.True(CrashReport.Read(profile, Now.AddHours(3)) is { Notified: true, Reported: true });
        CrashReport.From(error, "widget", Now.AddHours(4)).Save(profile);
        Assert.True(CrashReport.Read(profile, Now.AddHours(4)) is { Notified: false, Reported: false });
    }

    [Fact]
    public void DamagedOrMissingFilesAreNoReport()
    {
        Assert.Null(CrashReport.Read(profile, Now));
        foreach (var text in new[] { "", "null", "{}", "[1", "{\"Time\":\"x\"}" })
        {
            File.WriteAllText(Path.Combine(profile, "crash.json"), text);
            Assert.Null(CrashReport.Read(profile, Now));
            File.WriteAllText(Path.Combine(profile, "running.json"), text);
            Assert.Null(new RunMarker(profile, 1, Now).Unfinished);
        }
    }

    [Fact]
    public void LongStacksStillMakeAShortLink()
    {
        var report = new CrashReport(Now, "widget", "0.3.1", "10.0", "X", Enumerable.Repeat("at Some.Very.Long.Name<T>(String text) " + new string('x', 100), 60).ToArray());
        Assert.InRange(report.IssueUrl("?").Length, 1000, 6000);
    }

    [Fact]
    public void MarkerRemembersOnlyARunThatDidNotFinish()
    {
        new RunMarker(profile, 7, Now).Finished();
        var second = new RunMarker(profile, 8, Now);
        Assert.Null(second.Unfinished);
        Assert.Equal((8, Now, CrashReport.AppVersion), new RunMarker(profile, 9, Now.AddHours(1)).Unfinished);
    }

    [Fact]
    public void ReadsBothKindsOfWindowsCrashEvents()
    {
        const string head = "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System>";
        const string error = head + "<EventID>1000</EventID><TimeCreated SystemTime='2026-12-22T11:59:01Z'/></System><EventData>" +
            "<Data Name='AppName'>GlassWeather.Widget.exe</Data><Data>1</Data><Data>2</Data><Data>nvwgf2umx.dll</Data><Data>3</Data><Data>4</Data>" +
            "<Data>c0000005</Data><Data>00000000000012ab</Data><Data>0x1f4</Data></EventData></Event>";
        const string runtime = head + "<EventID Qualifiers='0'>1026</EventID><TimeCreated SystemTime='2026-12-22T11:59:00Z'/><Execution ProcessID='500'/></System>" +
            "<EventData><Data>Application: GlassWeather.Widget.exe\nDescription: The process was terminated due to an unhandled exception.\n" +
            "Exception Info: System.IO.IOException: secret C:\\Users\\someone\n   at A.B(Int32) in D:\\x\\F.cs:line 12\n   at C.D()\n</Data></EventData></Event>";
        WindowsCrashLog.Entry one = WindowsCrashLog.Parse(error)!, two = WindowsCrashLog.Parse(runtime)!;
        Assert.Equal((500, 500), (one.Pid, two.Pid));
        Assert.Equal(("nvwgf2umx.dll 0xC0000005", "IOException"), (one.Error, two.Error));
        var report = WindowsCrashLog.Combine([two, one], "widget", "0.3.0")!;
        Assert.Equal("nvwgf2umx.dll 0xC0000005", report.Error);
        Assert.Equal(["nvwgf2umx.dll+0x12ab", "at A.B(Int32) (F.cs:12)", "at C.D()"], report.Stack);
        Assert.Equal("IOException", WindowsCrashLog.Combine([two], "widget", "0.3.0")!.Error);
        Assert.Equal("0xC0000005", WindowsCrashLog.Parse(runtime.Replace("System.IO.IOException: secret", "exception code c0000005, "))!.Error);
        Assert.Equal("NativeCrash", WindowsCrashLog.Combine([WindowsCrashLog.Parse(runtime.Replace("Exception Info", "Stack"))!], "widget", "0.3.0")!.Error);
        Assert.Null(WindowsCrashLog.Combine([], "widget", "0.3.0"));
        Assert.Null(WindowsCrashLog.Parse("<x/>"));
    }

    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long GetTimestamp() => Seconds;
        public override long TimestampFrequency => 1;
    }

    [Fact]
    public void RepeatedMessagesAreCountedNotWritten()
    {
        var clock = new Clock();
        var lines = new List<string>();
        var log = new RepeatLog(lines.Add, clock);
        for (; clock.Seconds < 600; clock.Seconds++) log.Write("lost");
        log.Write("other");
        Assert.Equal(["lost", "other"], lines);
        log.Write("lost");
        Assert.Equal("lost (+599 since the last entry)", lines[^1]);
        Assert.Equal([250, 500, 1000, 2000, 2000], Enumerable.Range(1, 5).Select(n => RepeatLog.RetryDelay(n).TotalMilliseconds));
    }
}
