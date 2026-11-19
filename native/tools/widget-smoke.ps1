param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$Profile
)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$Profile = [IO.Path]::GetFullPath($Profile)
$realProfile = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'glass-weather'
if ($Profile.TrimEnd('\') -eq $realProfile.TrimEnd('\')) { throw 'Use an isolated temporary profile.' }

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class GlassSmoke {
    [StructLayout(LayoutKind.Sequential)] struct R { public int L,T,Rt,B; }
    [StructLayout(LayoutKind.Sequential)] struct MI { public int Len; public R Monitor, Work; public int Flags; }
    delegate bool Each(IntPtr h, IntPtr p);
    [DllImport("user32")] static extern bool EnumWindows(Each callback, IntPtr value);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int size);
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr hwnd, out R rect);
    [DllImport("user32")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MI info);
    [DllImport("user32")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32")] static extern bool PostMessage(IntPtr h, uint m, IntPtr wp, IntPtr lp);
    static string ClassOf(IntPtr h) {
        var s = new StringBuilder(128);
        GetClassName(h,s,s.Capacity);
        return s.ToString();
    }
    public static bool IsForegroundFullScreen() {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return false;
        string c = ClassOf(h);
        if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd") return false;
        R r;
        var mi = new MI { Len = Marshal.SizeOf(typeof(MI)) };
        if (!GetWindowRect(h,out r) || !GetMonitorInfo(MonitorFromWindow(h,2),ref mi)) return true;
        return r.L <= mi.Monitor.L && r.T <= mi.Monitor.T && r.Rt >= mi.Monitor.Rt && r.B >= mi.Monitor.B;
    }
    public static IntPtr WidgetOf(int pid) {
        IntPtr result = IntPtr.Zero;
        EnumWindows((h,unused) => {
            int p;
            GetWindowThreadProcessId(h,out p);
            if (p != pid || ClassOf(h) != "GlassWeatherWidget") return true;
            result = h;
            return false;
        },IntPtr.Zero);
        return result;
    }
    public static void Close(IntPtr hwnd) { PostMessage(hwnd,0x10,IntPtr.Zero,IntPtr.Zero); }
    public static int LogicalHeight(IntPtr hwnd) {
        R r;
        if (!GetWindowRect(hwnd,out r) || r.Rt == r.L) return 0;
        return (int)Math.Round((r.B-r.T)*396.0/(r.Rt-r.L));
    }
}
'@

if ([GlassSmoke]::IsForegroundFullScreen()) {
    Write-Output 'SKIP: foreground window covers the display.'
    exit 3
}
New-Item -ItemType Directory -Force -Path $Profile | Out-Null
$profileArg = '--profile="' + $Profile + '"'
$foreground = [GlassSmoke]::GetForegroundWindow()
$timer = [Diagnostics.Stopwatch]::StartNew()
$widget = Start-Process -FilePath $Exe -ArgumentList @($profileArg,'--preview','--layer=normal','--exit-after=15') -WindowStyle Hidden -PassThru
$hwnd = [IntPtr]::Zero
function Wait-Visible([bool]$expected) {
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    do {
        if ($widget.HasExited) { throw ('Widget exited early with code ' + $widget.ExitCode) }
        $script:hwnd = [GlassSmoke]::WidgetOf($widget.Id)
        if ($hwnd -ne [IntPtr]::Zero -and [GlassSmoke]::IsWindowVisible($hwnd) -eq $expected) { return }
        Start-Sleep -Milliseconds 25
    } while ([DateTime]::UtcNow -lt $deadline)
    throw ('Timed out waiting for visible=' + $expected)
}
function Send-Widget([string]$option) {
    $command = Start-Process -FilePath $Exe -ArgumentList @($profileArg,$option) -WindowStyle Hidden -PassThru
    if (!$command.WaitForExit(5000) -or $command.ExitCode -ne 0) { throw ('Command failed: ' + $option) }
}
function Wait-Height([int]$expected) {
    $deadline = [DateTime]::UtcNow.AddSeconds(4)
    do {
        if ([Math]::Abs([GlassSmoke]::LogicalHeight($hwnd) - $expected) -le 1) { return }
        Start-Sleep -Milliseconds 25
    } while ([DateTime]::UtcNow -lt $deadline)
    throw ('Timed out waiting for height=' + $expected)
}
try {
    Wait-Visible $true
    Write-Output ('Window visible after ' + [Math]::Round($timer.Elapsed.TotalMilliseconds, 1) + ' ms')
    Write-Output ('Foreground preserved: ' + ([GlassSmoke]::GetForegroundWindow() -eq $foreground))
    if ([GlassSmoke]::GetForegroundWindow() -eq $hwnd) { throw 'The widget became the foreground window.' }
    Write-Output 'Widget did not take foreground focus.'
    Start-Sleep -Milliseconds 900
    $widget.Refresh()
    $working = [Math]::Round($widget.WorkingSet64 / 1MB, 1)
    $cpu = $widget.TotalProcessorTime.TotalMilliseconds
    $sample = [Diagnostics.Stopwatch]::StartNew()
    Start-Sleep -Milliseconds 1500
    $widget.Refresh()
    $pct = [Math]::Round(100 * ($widget.TotalProcessorTime.TotalMilliseconds - $cpu) / $sample.Elapsed.TotalMilliseconds, 2)
    Write-Output ("Visible working set: " + $working + " MiB; single-core CPU over sampled desktop: " + $pct + "%")
    Send-Widget '--hide'
    Wait-Visible $false
    Write-Output 'Forwarded --hide: hidden'
    Send-Widget '--show'
    Wait-Visible $true
    Write-Output 'Forwarded --show: visible'
    Wait-Height 232
    Send-Widget '--expanded=on'
    Wait-Height 656
    Write-Output 'Forwarded --expanded=on: expanded window height 656 DIP'
    Send-Widget '--expanded=off'
    Wait-Height 232
    Write-Output 'Forwarded --expanded=off: compact window height 232 DIP'
} finally {
    if (!$widget.HasExited -and $hwnd -ne [IntPtr]::Zero) { [GlassSmoke]::Close($hwnd) }
    if (!$widget.WaitForExit(4000)) { Stop-Process -Id $widget.Id }
}
if ($widget.ExitCode -ne 0) { exit 1 }
