# Build and install Glass Weather for the current user (no admin rights):
#   powershell -ExecutionPolicy Bypass -File native/tools/install.ps1
# Publishes to native/dist/GlassWeather, closes a running widget, copies the files to
# %LOCALAPPDATA%\Programs\GlassWeather.Native and starts the widget again. Settings in %APPDATA%\glass-weather are
# never touched. Shortcuts and autostart are managed from the settings window.
param([switch]$NoStart)
$ErrorActionPreference = 'Stop'
$native = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$publish = Join-Path $native 'dist/GlassWeather'
$install = Join-Path $env:LOCALAPPDATA 'Programs/GlassWeather.Native'
$target = Join-Path $install 'GlassWeather.Widget.exe'

# a fresh publish folder: robocopy /MIR below would otherwise carry over files of older layouts (e.g. settings/)
if (Test-Path -LiteralPath $publish) { Remove-Item -LiteralPath $publish -Recurse -Force }
& dotnet publish (Join-Path $native 'src/GlassWeather.Widget') -c Release -o $publish --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
$required = @('GlassWeather.Widget.exe', 'GlassWeather.Widget.dll', 'GlassWeather.Settings.exe', 'GlassWeather.Settings.dll', 'Shaders/Glass.hlsl', 'priors.json')
foreach ($name in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $publish $name) -PathType Leaf)) { throw "Incomplete publish: $name" }
}

# close the running widget and settings window politely (WM_CLOSE saves the position), force after 5 s
$running = @(Get-Process GlassWeather.Widget, GlassWeather.Settings -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($install, [StringComparison]::OrdinalIgnoreCase) })
foreach ($p in $running) { & taskkill.exe /PID $p.Id | Out-Null }
foreach ($p in $running) { if (!$p.WaitForExit(5000)) { Stop-Process -Id $p.Id -Force } }

New-Item -ItemType Directory -Path $install -Force | Out-Null
& robocopy.exe $publish $install /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE)" }
foreach ($name in $required) {
    if ((Get-FileHash -LiteralPath (Join-Path $publish $name)).Hash -ne (Get-FileHash -LiteralPath (Join-Path $install $name)).Hash) {
        throw "Installed file failed verification: $name"
    }
}
# Start through explorer.exe: launched directly from a packaged app's shell (e.g. the Claude desktop app) the widget would
# run with that package's identity and its %APPDATA% writes would land in the package's private LocalCache.
if ($NoStart) {
    Write-Output "Installed (not started): $target"
} else {
    Start-Process -FilePath explorer.exe -ArgumentList "`"$target`""
    Write-Output "Installed and started: $target"
}
