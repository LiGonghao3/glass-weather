<#
  Glass Weather end-to-end interaction test (Windows).

  Drives the REAL app with real (synthetic) mouse input and checks every combination of
    window layer (desktop / normal / top) x position lock (off / on) x visibility (shown / hidden) = 12 states,
  transitions between them (in order, then a seeded random walk), "show desktop" (Win+D) on the desktop layer,
  and click-through on the always-on-top layer.

  Run it in a normal user session (double-click run-e2e.cmd, or `powershell -ExecutionPolicy Bypass -File e2e.ps1`).
  Don't run it from a sandboxed agent shell: sandboxed processes may get a private view of %APPDATA% and %TEMP%.
  It uses its own throwaway profile folder, so your settings are never touched. While it runs it minimizes all
  windows and moves the mouse; afterwards windows and the cursor are restored. Before every click/drag/wheel it
  checks that the window under the cursor really is the test widget, so it can't click into other programs.

  Exit code 0 = all checks passed. The report is printed and saved next to this script (e2e-report.txt).
#>
param(
  [string]$Exe,                 # electron.exe (dev) or "Glass Weather.exe" (packaged)
  [string]$App,                 # app folder for the dev build; empty for the packaged exe
  [int]$Seed = 7,
  [int]$RandomSteps = 30,
  [switch]$KeepOpen,
  [switch]$Diag                 # write the app's internal [diag] events to main.log in the test profile
)
$ErrorActionPreference = 'Stop'
$Repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Exe) { $Exe = Join-Path $Repo 'node_modules\electron\dist\electron.exe'; $App = $Repo }
$Prof = Join-Path $env:TEMP ('gw-e2e-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $Prof | Out-Null

Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -TypeDefinition @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class W {
  [StructLayout(LayoutKind.Sequential)] public struct P { public int X; public int Y; }
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out P p);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
  [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint f, IntPtr e);
  [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(P p);
  [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint f);
  [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern IntPtr FindWindow(string c, string n);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  public static void Down() { mouse_event(0x2, 0, 0, 0, IntPtr.Zero); }
  public static void Up() { mouse_event(0x4, 0, 0, 0, IntPtr.Zero); }
  public static void RDown() { mouse_event(0x8, 0, 0, 0, IntPtr.Zero); }
  public static void RUp() { mouse_event(0x10, 0, 0, 0, IntPtr.Zero); }
  public static void Move(int dx, int dy) { mouse_event(0x1, dx, dy, 0, IntPtr.Zero); }
  public static void Wheel(int delta) { mouse_event(0x800, 0, 0, unchecked((uint)delta), IntPtr.Zero); }
  public static void Esc() { keybd_event(0x1B, 0, 0, IntPtr.Zero); keybd_event(0x1B, 0, 2, IntPtr.Zero); }
  public static int PidAt(int x, int y) { P p; p.X = x; p.Y = y; IntPtr h = GetAncestor(WindowFromPoint(p), 2); int pid; GetWindowThreadProcessId(h, out pid); return pid; }
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  // Electron draws its popup menus as its own (Chromium) windows, not classic #32768 menus:
  // count the app's visible top-level windows; an open menu adds one
  public static int Visible(int pid) { int n = 0; EnumWindows((h, l) => { int p; GetWindowThreadProcessId(h, out p); if (p == pid && IsWindowVisible(h)) n++; return true; }, IntPtr.Zero); return n; }
}
'@

$report = New-Object System.Collections.Generic.List[string]
$script:pass = 0; $script:fail = 0; $script:skip = 0
function Log($s) { $report.Add($s); Write-Host $s }
function Check($name, [bool]$ok, $info = '') { if ($ok) { $script:pass++; Log "  PASS $name $info" } else { $script:fail++; Log "  FAIL $name $info" } }
function Skip($name, $why) { $script:skip++; Log "  SKIP $name ($why)" }

function AppArgs([string[]]$extra) { $a = @(); if ($App) { $a += "`"$App`"" }; $a += "--profile=`"$Prof`""; return $a + $extra }
function Cmd([string[]]$extra) { Start-Process -FilePath $Exe -ArgumentList (AppArgs $extra) -WindowStyle Hidden -Wait; Pump 250 }
function Pump($ms) { $end = [DateTime]::Now.AddMilliseconds($ms); while ([DateTime]::Now -lt $end) { [System.Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 15 } }
function State {
  $f = Join-Path $Prof 'state.json'; $before = if (Test-Path $f) { (Get-Item $f).LastWriteTimeUtc } else { [DateTime]::MinValue }
  Cmd @('--snapshot')
  for ($i = 0; $i -lt 40; $i++) { if ((Test-Path $f) -and (Get-Item $f).LastWriteTimeUtc -gt $before) { break }; Pump 50 }
  return Get-Content $f -Raw | ConvertFrom-Json
}

# --- setup: own profile, two places, known position; minimise everything; a small window that holds the foreground
$config = @{ schemaVersion = 3; homeId = 'a'; trayHintShown = $true; layer = 'desktop'; expanded = $false; cityIndex = 0
  position = @{ x = 700; y = 220 }
  locations = @(@{ id = 'a'; name = 'E2E One'; lat = 39.9; lon = 116.4; region = 'CN'; kind = 'coord' },
                @{ id = 'b'; name = 'E2E Two'; lat = 31.2; lon = 121.5; region = 'CN'; kind = 'coord' }) }
[IO.File]::WriteAllText((Join-Path $Prof 'config.json'), ($config | ConvertTo-Json -Depth 6), (New-Object System.Text.UTF8Encoding($false)))

$orig = New-Object W+P; [void][W]::GetCursorPos([ref]$orig)
$shell = New-Object -ComObject Shell.Application
$shell.MinimizeAll(); Start-Sleep -Milliseconds 800
$form = New-Object System.Windows.Forms.Form
$form.Text = 'Glass Weather e2e (foreground holder)'; $form.StartPosition = 'Manual'
$form.Location = New-Object System.Drawing.Point(20, 20); $form.Size = New-Object System.Drawing.Size(320, 90); $form.TopMost = $false
$form.Show(); Pump 300
function Front { $form.Activate(); [void][W]::SetForegroundWindow($form.Handle); Pump 300 }

Log "Glass Weather e2e  exe=$Exe  profile=$Prof  seed=$Seed"
if ($Diag) { $env:GW_DIAG = '1' }
Start-Process -FilePath $Exe -ArgumentList (AppArgs @()) | Out-Null
Remove-Item Env:GW_DIAG -ErrorAction SilentlyContinue
$appPid = $null
for ($i = 0; $i -lt 60; $i++) {
  Pump 500
  $appPid = (Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($Prof) -and $_.CommandLine -notmatch '--type=' -and $_.CommandLine -notmatch '--snapshot' } | Select-Object -First 1).ProcessId
  if ($appPid -and (Test-Path (Join-Path $Prof 'main.log')) -and (Select-String -Path (Join-Path $Prof 'main.log') -Pattern 'ok weather' -Quiet)) { break }
}
if (-not $appPid) { Log 'FATAL app did not start'; exit 2 }
Pump 2500   # first render + regions report

function CardPoint($s) { return @{ x = [int]$s.bounds.x + 28 + 150; y = [int]$s.bounds.y + 28 + 70 } }
# The widget is click-through until the cursor rests on the card (the app polls the cursor), so hover first.
function OnWidget($pt) { [void][W]::SetCursorPos($pt.x, $pt.y); Pump 300; return ([W]::PidAt($pt.x, $pt.y) -eq $appPid) }
function Mark($s) { Add-Content -Path (Join-Path $Prof 'main.log') -Value "$(Get-Date -Format o) [e2e] $s" -Encoding UTF8 }
function Click($pt) { Mark "click $($pt.x),$($pt.y)"; [void][W]::SetCursorPos($pt.x, $pt.y); Pump 200; [W]::Down(); Pump 60; [W]::Up(); Pump 700 }

function Apply($layer, $locked, $shown) {
  Cmd @("--layer=$layer"); Cmd @("--position-locked=$(if ($locked) {'on'} else {'off'})"); Cmd @($(if ($shown) {'--show'} else {'--hide'}))
  Front
}

function Verify($layer, $locked, $shown, $label, [switch]$Quick) {
  $s = State
  Check "$label visible=$shown" ([bool]$s.visible -eq $shown) "(got $($s.visible))"
  Check "$label layer=$layer" ($s.layer -eq $layer) "(got $($s.layer))"
  Check "$label topmost" ([bool]$s.topmost -eq ($layer -eq 'top' -or [bool]$s.lifted)) "(real=$($s.topmost) electron=$($s.alwaysOnTop) lifted=$($s.lifted))"
  $pt = CardPoint $s
  Mark "verify $label"
  if (-not $shown) { Check "$label hidden widget not under cursor" (-not (OnWidget $pt)); return }
  if (-not (OnWidget $pt)) { Check "$label widget is under the cursor" $false "(pid at point $([W]::PidAt($pt.x, $pt.y)), app $appPid)"; return }
  [void][W]::SetCursorPos($pt.x, $pt.y); Pump 250
  $h = State; Check "$label hover -> interactive" ([bool]$h.interactive) "(hover=$($h.hover) regions=$($h.regions))"
  # click toggles expanded, second click restores
  $e0 = [bool]$h.expanded; Click $pt; $a = State; Check "$label click toggles" ([bool]$a.expanded -ne $e0) "($e0->$($a.expanded))"
  Click (CardPoint $a); $b = State; Check "$label click restores" ([bool]$b.expanded -eq $e0) "(->$($b.expanded))"
  if ($Quick) { return }
  # wheel switches the location and back
  $c0 = [int]$b.cityIndex; $pt = CardPoint $b; [void][W]::SetCursorPos($pt.x, $pt.y); Pump 200
  [W]::Wheel(-120); Pump 600; $w1 = State; Check "$label wheel switches place" ([int]$w1.cityIndex -ne $c0) "($c0->$($w1.cityIndex))"
  Pump 400; [W]::Wheel(120); Pump 600; $w2 = State; Check "$label wheel back" ([int]$w2.cityIndex -eq $c0) "(->$($w2.cityIndex))"
  # drag left then back (moves only when not locked)
  $pt = CardPoint $w2; $x0 = [int]$w2.bounds.x
  [void][W]::SetCursorPos($pt.x, $pt.y); Pump 200; [W]::Down(); for ($i = 0; $i -lt 10; $i++) { [W]::Move(-8, 0); Pump 25 }; [W]::Up(); Pump 700
  $d1 = State
  if ($locked) { Check "$label locked: drag does not move" ([Math]::Abs([int]$d1.bounds.x - $x0) -le 2) "($x0->$($d1.bounds.x))" }
  else { Check "$label drag moves" ([int]$d1.bounds.x -le $x0 - 30) "($x0->$($d1.bounds.x))" }
  Check "$label not stuck dragging" (-not [bool]$d1.dragging)
  $pt = CardPoint $d1
  [void][W]::SetCursorPos($pt.x, $pt.y); Pump 200; [W]::Down(); for ($i = 0; $i -lt 10; $i++) { [W]::Move(8, 0); Pump 25 }; [W]::Up(); Pump 700
  $d2 = State; Check "$label drag back" ([Math]::Abs([int]$d2.bounds.x - $x0) -le 25) "(->$($d2.bounds.x), start $x0)"
  # still clickable after dragging
  $e1 = [bool]$d2.expanded; Click (CardPoint $d2); $d3 = State; Check "$label click after drag" ([bool]$d3.expanded -ne $e1)
  Click (CardPoint $d3); [void](State)
  # right-click menu opens and closes
  $pt = CardPoint $d3; [void][W]::SetCursorPos($pt.x, $pt.y); Pump 300; $n0 = [W]::Visible($appPid); [W]::RDown(); Pump 50; [W]::RUp()
  $open = $false; for ($i = 0; $i -lt 30 -and -not $open; $i++) { Pump 50; $open = ([W]::Visible($appPid) -gt $n0) }
  Check "$label right-click menu opens" $open
  if ($open) { [W]::Esc(); Pump 500; Check "$label menu closes" ([W]::Visible($appPid) -le $n0) }
  Front
}

$layers = @('desktop', 'normal', 'top')
try {
  Log '== 12 states in order'
  foreach ($L in $layers) { foreach ($lock in @($false, $true)) { foreach ($vis in @($true, $false)) {
    $label = "[$L lock=$([int]$lock) shown=$([int]$vis)]"
    Log $label; Apply $L $lock $vis; Verify $L $lock $vis $label
  } } }

  Log '== desktop layer + show desktop (Win+D)'
  foreach ($lock in @($false, $true)) {
    Apply 'desktop' $lock $true
    $shell.ToggleDesktop(); Pump 1500
    $s = State; Check "[desktop lock=$([int]$lock)] lifted while desktop is shown" ([bool]$s.lifted -and [bool]$s.topmost)
    $pt = CardPoint $s
    if (OnWidget $pt) { $e0 = [bool]$s.expanded; Click $pt; $a = State; Check "[desktop lock=$([int]$lock)] click while desktop shown" ([bool]$a.expanded -ne $e0); Click (CardPoint $a); [void](State) }
    else { Check "[desktop lock=$([int]$lock)] widget under cursor while desktop shown" $false }
    $shell.ToggleDesktop(); Pump 1200; Front; Pump 600
    $s = State; Check "[desktop lock=$([int]$lock)] back under windows after restore" (-not [bool]$s.lifted -and -not [bool]$s.topmost) "(lifted=$($s.lifted) topmost=$($s.topmost))"
    Verify 'desktop' $lock $true "[desktop lock=$([int]$lock) after Win+D]" -Quick
  }

  Log '== always on top + click-through'
  Apply 'top' $false $true; Cmd @('--click-through=on'); Front
  $s = State; $pt = CardPoint $s; [void][W]::SetCursorPos($pt.x, $pt.y); Pump 300; $s = State
  Check '[top click-through] not interactive' (-not [bool]$s.interactive)
  Check '[top click-through] clicks pass through' (-not (OnWidget $pt))
  Cmd @('--click-through=off'); Front; Verify 'top' $false $true '[top click-through off again]' -Quick

  Log '== long occlusion / long hidden (Chromium used to stop delivering clicks afterwards)'
  foreach ($L in @('desktop', 'normal')) {
    Apply $L $false $true
    $cover = New-Object System.Windows.Forms.Form
    $cover.Text = 'Glass Weather e2e (covers the widget)'; $cover.WindowState = 'Maximized'; $cover.Show(); $cover.Activate(); Pump 12000
    $cover.Close(); Front; Pump 800
    Verify $L $false $true "[$L after 12 s fully covered]" -Quick
  }
  Apply 'desktop' $false $false; Pump 10000; Apply 'desktop' $false $true
  Verify 'desktop' $false $true '[desktop after 10 s hidden]' -Quick

  Log "== random walk ($RandomSteps steps, seed $Seed)"
  $rng = New-Object System.Random $Seed
  for ($k = 1; $k -le $RandomSteps; $k++) {
    $L = $layers[$rng.Next(3)]; $lock = $rng.Next(2) -eq 1; $vis = $rng.Next(4) -ne 0
    $label = "[step $k $L lock=$([int]$lock) shown=$([int]$vis)]"
    Log $label; Apply $L $lock $vis
    if ($L -eq 'desktop' -and $vis -and $rng.Next(3) -eq 0) { $shell.ToggleDesktop(); Pump 900; $shell.ToggleDesktop(); Pump 900; Front }
    Verify $L $lock $vis $label -Quick
  }
}
finally {
  [void][W]::SetCursorPos($orig.X, $orig.Y)
  if (-not $KeepOpen) { Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($Prof) } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue } }
  $form.Close(); $shell.UndoMinimizeALL()
  Log "TOTAL pass=$($script:pass) fail=$($script:fail) skip=$($script:skip)"
  $report | Out-File -FilePath (Join-Path $PSScriptRoot 'e2e-report.txt') -Encoding utf8
  Copy-Item (Join-Path $Prof 'main.log') (Join-Path $PSScriptRoot 'e2e-main.log') -ErrorAction SilentlyContinue
}
exit $(if ($script:fail -eq 0) { 0 } else { 1 })
