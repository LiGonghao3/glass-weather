# Measure how long the widget (desktop layer) is hidden after Win+D.
#   powershell -ExecutionPolicy Bypass -File native/tools/showdesktop-test.ps1 -Exe <GlassWeather.Widget.exe> -Profile <temp dir> [-Rounds 3]
# Starts an ISOLATED widget (--profile, never the user's data), presses Win+D, samples the z-order every ~2 ms for 2.5 s,
# then presses Win+D again to bring the user's windows back. TELL THE USER BEFORE RUNNING IT (HANDOVER rule 3): it
# minimises every window twice per round. ASCII only (Windows PowerShell 5.1 reads BOM-less scripts as ANSI).
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Profile, [int]$Rounds = 3)
$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class Z {
    [DllImport("user32.dll")] public static extern IntPtr GetTopWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] public static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    public static IntPtr WidgetOf(uint pid) {
        IntPtr h = IntPtr.Zero;
        while ((h = FindWindowEx(IntPtr.Zero, h, "GlassWeatherWidget", null)) != IntPtr.Zero) {
            uint p; GetWindowThreadProcessId(h, out p); if (p == pid) return h;
        }
        return IntPtr.Zero;
    }
    // true when the widget is above Progman in the z-order (visible over the desktop)
    public static bool Above(IntPtr widget, IntPtr progman) {
        for (IntPtr h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, 2)) {
            if (h == widget) return true;
            if (h == progman) return false;
        }
        return false;
    }
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int size);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    static bool Cloaked(IntPtr h) { int c; return DwmGetWindowAttribute(h, 14, out c, 4) == 0 && c != 0; }
    static string Cls(IntPtr h) { var s = new System.Text.StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }
    // what the user sees at the widget: its own state, and the visible windows above it that overlap it
    public static string State(IntPtr widget) {
        RECT w; GetWindowRect(widget, out w);
        var s = "vis=" + IsWindowVisible(widget) + " cloak=" + Cloaked(widget) + " top=" + ((GetWindowLong(widget, -20) & 8) != 0);
        var over = new System.Collections.Generic.List<string>();
        for (IntPtr h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero && h != widget; h = GetWindow(h, 2)) {
            if (!IsWindowVisible(h) || IsIconic(h) || Cloaked(h)) continue;
            RECT r; GetWindowRect(h, out r);
            if (r.R <= w.L || r.L >= w.R || r.B <= w.T || r.T >= w.B) continue;
            over.Add(Cls(h) + ((GetWindowLong(h, -20) & 8) != 0 ? "(T)" : ""));
        }
        return s + " over=[" + string.Join(",", over) + "]";
    }
    public static void WinD() {
        keybd_event(0x5B, 0, 0, UIntPtr.Zero); keybd_event(0x44, 0, 0, UIntPtr.Zero);
        keybd_event(0x44, 0, 2, UIntPtr.Zero); keybd_event(0x5B, 0, 2, UIntPtr.Zero);
    }
}
'@

New-Item -ItemType Directory -Force -Path $Profile | Out-Null
$p = Start-Process -FilePath $Exe -ArgumentList "--profile=$Profile", '--pos=300,300', '--show', '--exit-after=120' -PassThru
$widget = [IntPtr]::Zero
for ($i = 0; $i -lt 50 -and $widget -eq [IntPtr]::Zero; $i++) { Start-Sleep -Milliseconds 200; $widget = [Z]::WidgetOf([uint32]$p.Id) }
if ($widget -eq [IntPtr]::Zero) { Stop-Process -Id $p.Id -Force; throw 'widget window not found' }
Start-Sleep -Seconds 2
$progman = [Z]::FindWindow('Progman', $null)
$sw = [Diagnostics.Stopwatch]::new()
try {
    for ($r = 1; $r -le $Rounds; $r++) {
        "round {0} before: {1}" -f $r, [Z]::State($widget)
        $last = ''
        $sw.Restart(); [Z]::WinD()
        while ($sw.Elapsed.TotalMilliseconds -lt 2500) {
            $now = [Z]::State($widget)
            if ($now -ne $last) { "  {0,7:N1} ms  {1}" -f $sw.Elapsed.TotalMilliseconds, $now; $last = $now }
            [Threading.Thread]::Sleep(1)
        }
        [Z]::WinD(); Start-Sleep -Milliseconds 1500   # bring the user's windows back
    }
} finally {
    Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
}
