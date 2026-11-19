# Desktop-layer check: prints the on-screen z-order (top -> Progman) and the spike's layer log.
# KNOWN LIMIT: Shell.Application.ToggleDesktop() had no effect when run from an agent shell on 25H2, so the
# "desktop shown" step does not really show the desktop. Use a real Win+D (keyboard) instead - and only when the
# user is not in a fullscreen app/game, because it hides every window.
param([Parameter(Mandatory)][string]$Dir)
$src = @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class Z {
  [DllImport("user32", CharSet=CharSet.Unicode)] static extern IntPtr FindWindow(string c, string n);
  [DllImport("user32")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
  [DllImport("user32")] static extern IntPtr GetTopWindow(IntPtr h);
  [DllImport("user32")] static extern int GetWindowLong(IntPtr h, int i);
  [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int size);
  [DllImport("user32", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  static string Cls(IntPtr h){ var s = new StringBuilder(128); GetClassName(h, s, 128); return s.ToString(); }
  static bool OnScreen(IntPtr h){ int v = 0; return IsWindowVisible(h) && (DwmGetWindowAttribute(h, 14, out v, 4) != 0 || v == 0); }
  // on-screen windows from the top down to Progman; marks the widget
  public static string Dump(){
    var sb = new StringBuilder();
    for (IntPtr h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, 2)) {
      string c = Cls(h);
      if (c == "Progman") { sb.Append("[Progman]"); break; }
      if (!OnScreen(h)) continue;
      bool top = (GetWindowLong(h, -20) & 8) != 0;
      sb.Append(c == "GlassSpikeWidget" ? "<<WIDGET" + (top ? "(T)" : "") + ">> " : c + (top ? "(T)" : "") + " ");
    }
    return sb.ToString(); }
}
'@
Add-Type -TypeDefinition $src
$p = Start-Process (Join-Path $Dir 'GlassSpike.exe') -ArgumentList '--layer=desktop', '--pos=300,300', '--exit-after=12', '--diag' -PassThru
Start-Sleep -Milliseconds 1500
"start:            " + [Z]::Dump()
$shell = New-Object -ComObject Shell.Application
$shell.ToggleDesktop(); Start-Sleep -Milliseconds 1500
"desktop shown:    " + [Z]::Dump()
$shell.ToggleDesktop(); Start-Sleep -Milliseconds 1500
"desktop restored: " + [Z]::Dump()
$p.WaitForExit(15000) | Out-Null
Get-Content (Join-Path $Dir 'spike.log') | Where-Object { $_ -match 'layer|desktop|lifted|place|insert' }
