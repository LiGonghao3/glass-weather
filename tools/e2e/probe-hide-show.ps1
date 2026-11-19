# Minimal probe: does a click still reach the widget after layer changes / hide+show / lock toggles?
# Run in a normal user session. Uses a throwaway profile. Prints one line per step.
param([string]$Exe, [string]$App)
$Repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Exe) { $Exe = Join-Path $Repo 'node_modules\electron\dist\electron.exe'; $App = $Repo }
$Prof = Join-Path $env:TEMP ('gw-probe-' + [guid]::NewGuid().ToString('N').Substring(0, 8)); New-Item -ItemType Directory $Prof | Out-Null
Add-Type -TypeDefinition @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class Q {
  [StructLayout(LayoutKind.Sequential)] public struct P { public int X; public int Y; }
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out P p);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
  [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(P p);
  [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint f);
  [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
  [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
  public static void Click() { mouse_event(2, 0, 0, 0, IntPtr.Zero); System.Threading.Thread.Sleep(60); mouse_event(4, 0, 0, 0, IntPtr.Zero); }
  public static string At(int x, int y) { P p; p.X = x; p.Y = y; IntPtr h = GetAncestor(WindowFromPoint(p), 2); int pid; GetWindowThreadProcessId(h, out pid); int ex = GetWindowLong(h, -20); return String.Format("pid={0} ex=0x{1:X}", pid, ex); }
}
'@
$cfg = '{"schemaVersion":3,"homeId":"a","trayHintShown":true,"layer":"desktop","expanded":false,"position":{"x":700,"y":220},"locations":[{"id":"a","name":"P1","lat":39.9,"lon":116.4,"region":"CN","kind":"coord"},{"id":"b","name":"P2","lat":31.2,"lon":121.5,"region":"CN","kind":"coord"}]}'
[IO.File]::WriteAllText((Join-Path $Prof 'config.json'), $cfg, (New-Object System.Text.UTF8Encoding($false)))
function A([string[]]$x) { $a = @(); if ($App) { $a += "`"$App`"" }; return $a + "--profile=`"$Prof`"" + $x }
function Cmd([string[]]$x) { Start-Process -FilePath $Exe -ArgumentList (A $x) -WindowStyle Hidden -Wait; Start-Sleep -Milliseconds 300 }
function Exp { Cmd @('--snapshot'); Start-Sleep -Milliseconds 300; (Get-Content (Join-Path $Prof 'state.json') -Raw | ConvertFrom-Json).expanded }
$orig = New-Object Q+P; [void][Q]::GetCursorPos([ref]$orig)
$sh = New-Object -ComObject Shell.Application; $sh.MinimizeAll(); Start-Sleep -Milliseconds 800
$env:GW_DIAG = '1'; Start-Process -FilePath $Exe -ArgumentList (A @()) | Out-Null; Remove-Item Env:GW_DIAG
Start-Sleep 9
$x = 878; $y = 318; $out = @()
function Step($name) {
  [void][Q]::SetCursorPos($x, $y); Start-Sleep -Milliseconds 400
  $at = [Q]::At($x, $y); $e0 = Exp; [void][Q]::SetCursorPos($x, $y); Start-Sleep -Milliseconds 300; [Q]::Click(); Start-Sleep -Milliseconds 700; $e1 = Exp
  $script:out += ("{0,-34} {1}  click {2}->{3}  {4}" -f $name, $at, $e0, $e1, $(if ($e0 -ne $e1) { 'OK' } else { 'NO CLICK' }))
  if ($e0 -ne $e1) { [void][Q]::SetCursorPos($x, $y); Start-Sleep -Milliseconds 300; [Q]::Click(); Start-Sleep -Milliseconds 700 }
}
Step 'fresh'
Cmd @('--layer=normal'); Step 'layer normal'
Cmd @('--layer=top'); Step 'layer top'
Cmd @('--layer=desktop'); Step 'layer desktop'
Cmd @('--position-locked=on'); Step 'locked on'
Cmd @('--position-locked=off'); Step 'locked off'
Cmd @('--show'); Step 'show while shown'
Cmd @('--hide'); Start-Sleep -Milliseconds 500; [void][Q]::SetCursorPos($x, $y); Start-Sleep -Milliseconds 400; $out += ("{0,-34} {1}" -f 'while hidden (under cursor)', [Q]::At($x, $y))
Cmd @('--show'); Step 'hide + show'
Cmd @('--hide'); Start-Sleep -Milliseconds 300; Cmd @('--show'); Start-Sleep -Milliseconds 300; Cmd @('--hide'); Start-Sleep -Milliseconds 300; Cmd @('--show'); Step 'hide/show x2'
Cmd @('--layer=top'); Step 'top after hide+show'
[void][Q]::SetCursorPos($orig.X, $orig.Y)
Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($Prof) } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
$sh.UndoMinimizeALL()
$out | Out-File (Join-Path $PSScriptRoot 'probe-report.txt') -Encoding utf8
Copy-Item (Join-Path $Prof 'main.log') (Join-Path $PSScriptRoot 'probe-main.log')
$out
