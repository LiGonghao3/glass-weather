# Interaction check for GlassSpike: drag, click (expand/collapse), 2 px jitter = click, margin pass-through.
# Takes over the mouse for ~4 s. Every press first checks that the spike window is under the cursor.
# Run only when the user agreed and is not in a fullscreen app/game. Usage: ./spike-input-test.ps1 -Dir <exe folder>
# ASCII-only on purpose (Windows PowerShell 5.1 reads BOM-less files as ANSI). The exe folder comes in as -Dir.
param([Parameter(Mandatory)][string]$Dir, [string]$Extra = '', [int]$X = 300, [int]$Y = 300)
$src = @'
using System; using System.Text; using System.Runtime.InteropServices; using System.Threading;
public static class T {
  [StructLayout(LayoutKind.Sequential)] struct MI { public int dx, dy, data; public uint flags, time; public IntPtr extra; }
  [StructLayout(LayoutKind.Sequential)] struct IN { public uint type; public MI mi; }
  public struct POINT { public int X, Y; }
  [DllImport("user32")] static extern uint SendInput(uint n, IN[] i, int size);
  [DllImport("user32")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32")] public static extern bool GetCursorPos(out POINT p);
  [DllImport("user32")] static extern IntPtr WindowFromPoint(POINT p);
  [DllImport("user32", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32")] static extern int GetSystemMetrics(int i);
  // primary button: physical left unless the user swapped the buttons (SM_SWAPBUTTON)
  static uint PDown(){ return GetSystemMetrics(23) != 0 ? 8u : 2u; } static uint PUp(){ return GetSystemMetrics(23) != 0 ? 16u : 4u; }
  public static bool Swapped(){ return GetSystemMetrics(23) != 0; }
  static void Btn(uint f){ var a = new IN[1]; a[0].type = 0; a[0].mi.flags = f; if (SendInput(1, a, Marshal.SizeOf(typeof(IN))) != 1) throw new Exception("SendInput failed, sizeof(INPUT)=" + Marshal.SizeOf(typeof(IN))); }
  public static string ClassAt(int x, int y){ var s = new StringBuilder(128); GetClassName(WindowFromPoint(new POINT{X=x,Y=y}), s, 128); return s.ToString(); }
  public static bool Over(int x, int y){ return ClassAt(x, y) == "GlassSpikeWidget"; }
  // every press first checks that the spike is under the cursor, so a failed start never clicks the user's desktop
  public static bool Drag(int x0,int y0,int dx,int dy,int steps,int ms){ SetCursorPos(x0,y0); Thread.Sleep(80); if (!Over(x0,y0)) return false; Btn(PDown()); Thread.Sleep(60);
    for(int i=1;i<=steps;i++){ SetCursorPos(x0+dx*i/steps, y0+dy*i/steps); Thread.Sleep(ms);} Thread.Sleep(60); Btn(PUp()); return true; }
  public static bool Click(int x,int y){ SetCursorPos(x,y); Thread.Sleep(80); if (!Over(x,y)) return false; Btn(PDown()); Thread.Sleep(50); Btn(PUp()); return true; }
}
'@
Add-Type -TypeDefinition $src
$argsList = @('--layer=top', "--pos=$X,$Y", '--exit-after=10') + ($Extra -split ' ' | Where-Object { $_ })
$p = Start-Process (Join-Path $Dir 'GlassSpike.exe') -ArgumentList $argsList -PassThru
Start-Sleep -Milliseconds 1500
"buttons swapped: " + [T]::Swapped()
$orig = New-Object T+POINT; [T]::GetCursorPos([ref]$orig) | Out-Null
$cx = $X + 198; $cy = $Y + 128            # a point on the compact card (at 100% scale)
"drag:   " + [T]::Drag($cx, $cy, 400, 150, 40, 8)
Start-Sleep -Milliseconds 700
$cx += 400; $cy += 150
"click1: " + [T]::Click($cx, $cy); Start-Sleep -Milliseconds 900
"click2: " + [T]::Click($cx, $cy); Start-Sleep -Milliseconds 500
"jitter: " + [T]::Drag($cx, $cy, 2, 1, 2, 10); Start-Sleep -Milliseconds 500
"margin class at card+(-20,-20): " + [T]::ClassAt($cx - 198 - 8, $cy - 128 - 8)
[T]::SetCursorPos($orig.X, $orig.Y) | Out-Null
$p.WaitForExit(15000) | Out-Null
Get-Content (Join-Path $Dir 'spike.log') | Where-Object { $_ -notmatch 'adapter|dda:' }
