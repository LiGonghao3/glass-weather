param(
    [Parameter(Mandatory = $true)][string]$PublishDirectory,
    [Parameter(Mandatory = $true)][string]$BackupDirectory
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$publish = (Resolve-Path -LiteralPath $PublishDirectory).Path
$backup = [IO.Path]::GetFullPath($BackupDirectory)
$oldElectron = Join-Path $repo 'node_modules/electron/dist/electron.exe'
$programs = [Environment]::GetFolderPath('Programs')
$desktop = [Environment]::GetFolderPath('DesktopDirectory')
$roaming = [Environment]::GetFolderPath('ApplicationData')
$local = [Environment]::GetFolderPath('LocalApplicationData')
if (!$local -or !$roaming -or !$desktop -or !$programs) { throw 'User shell folders are unavailable.' }
$install = Join-Path $local 'Programs/GlassWeather.Native'
$target = Join-Path $install 'GlassWeather.Widget.exe'
$marker = Join-Path $install 'native-default'
$required = @('GlassWeather.Widget.exe', 'GlassWeather.Widget.dll', 'GlassWeather.Widget.runtimeconfig.json',
    'settings/GlassWeather.Settings.exe', 'Shaders/Glass.hlsl', 'priors.json')
foreach ($name in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $publish $name) -PathType Leaf)) { throw "Incomplete native publish: $name" }
}
if (Test-Path -LiteralPath $backup) { throw 'Use a new directory for the cutover backup.' }

$shell = New-Object -ComObject WScript.Shell
$primaryLinks = @((Join-Path $desktop 'Glass Weather.lnk'), (Join-Path $programs 'Glass Weather.lnk'))
$folders = @($desktop, $programs, [Environment]::GetFolderPath('Startup'),
    (Join-Path $roaming 'Microsoft/Internet Explorer/Quick Launch/User Pinned/TaskBar'))
$paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($link in $primaryLinks) { [void]$paths.Add($link) }
foreach ($folder in $folders) {
    if (!$folder -or !(Test-Path -LiteralPath $folder -PathType Container)) { continue }
    Get-ChildItem -LiteralPath $folder -File -Filter '*.lnk' | ForEach-Object {
        try { $shortcut = $shell.CreateShortcut($_.FullName) } catch { return }
        $linkTarget = [string]$shortcut.TargetPath
        $hasOldRepo = $linkTarget -eq $oldElectron -and
            ([string]$shortcut.Arguments).IndexOf($repo, [StringComparison]::OrdinalIgnoreCase) -ge 0
        $hasWidget = $linkTarget -eq $target -or
            ($linkTarget.StartsWith((Join-Path $repo 'native') + '\', [StringComparison]::OrdinalIgnoreCase) -and
            [IO.Path]::GetFileName($linkTarget) -in @('GlassWeather.Widget.exe', 'GlassWeather.DesktopPreview.exe'))
        if ($hasOldRepo -or $hasWidget) { [void]$paths.Add($_.FullName) }
    }
}

$links = @()
foreach ($path in ($paths | Sort-Object)) {
    $exists = Test-Path -LiteralPath $path -PathType Leaf
    if ($exists) {
        $old = $shell.CreateShortcut($path)
        $linkTarget = [string]$old.TargetPath
        if ($linkTarget -ne $target -and $linkTarget -ne $oldElectron -and
            !$linkTarget.StartsWith((Join-Path $repo 'native') + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw "Unexpected shortcut target: $path"
        }
    }
    $links += [pscustomobject]@{ Path = $path; Backup = if ($exists) { "$($links.Count).lnk" } else { $null } }
}

$runPath = 'Software\Microsoft\Windows\CurrentVersion\Run'
$id = 'io.github.glassweather.widget'
$legacyId = 'GlassWeather'
$run = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($runPath, $true)
if ($null -eq $run) { throw 'The current-user Run registry key is unavailable.' }
try {
    $values = @{}
    foreach ($name in @($id, $legacyId)) {
        if ($run.GetValueNames() -contains $name) {
            $value = $run.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            if ($value -isnot [string] -or
                ($value.IndexOf($oldElectron, [StringComparison]::OrdinalIgnoreCase) -lt 0 -and
                $value.IndexOf($target, [StringComparison]::OrdinalIgnoreCase) -lt 0)) {
                throw "Unexpected current-user Run entry: $name"
            }
            $values[$name] = [pscustomobject]@{ Value = $value; Kind = $run.GetValueKind($name).ToString() }
        }
    }

    New-Item -ItemType Directory -Path $backup | Out-Null
    foreach ($link in $links) {
        if ($link.Backup) { Copy-Item -LiteralPath $link.Path -Destination (Join-Path $backup $link.Backup) }
    }
    $saved = [pscustomobject]@{ Links = $links; Run = $values; Install = $install }
    $saved | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $backup 'launch-entries.json') -Encoding UTF8

    New-Item -ItemType Directory -Path $install -Force | Out-Null
    if ((Get-Item -LiteralPath $install).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'The native install folder is a reparse point.'
    }
    Get-ChildItem -LiteralPath $publish | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $install -Recurse -Force
    }
    foreach ($name in $required) {
        $expected = (Get-FileHash -LiteralPath (Join-Path $publish $name)).Hash
        $actual = (Get-FileHash -LiteralPath (Join-Path $install $name)).Hash
        if ($actual -ne $expected) { throw "Installed file failed verification: $name" }
    }

    $hadMarker = Test-Path -LiteralPath $marker -PathType Leaf
    $changed = [Collections.Generic.List[object]]::new()
    try {
        foreach ($link in $links) {
            $changed.Add($link)
            $shortcut = $shell.CreateShortcut($link.Path)
            $shortcut.TargetPath = $target
            $shortcut.Arguments = ''
            $shortcut.WorkingDirectory = $install
            $shortcut.IconLocation = "$target,0"
            $shortcut.Save()
            $verify = $shell.CreateShortcut($link.Path)
            if ($verify.TargetPath -ne $target -or $verify.Arguments) { throw "Shortcut did not save: $($link.Path)" }
        }
        if ($values.Count -gt 0) {
            $command = '"' + $target + '"'
            $run.SetValue($id, $command, [Microsoft.Win32.RegistryValueKind]::String)
            if ($run.GetValue($id) -ne $command) { throw 'The native autostart entry did not save.' }
            $run.DeleteValue($legacyId, $false)
            if ($run.GetValueNames() -contains $legacyId) { throw 'The duplicate autostart entry still exists.' }
        }
        if (!$hadMarker) { New-Item -ItemType File -Path $marker | Out-Null }
    }
    catch {
        foreach ($link in $changed) {
            if ($link.Backup) { Copy-Item -LiteralPath (Join-Path $backup $link.Backup) -Destination $link.Path -Force }
            elseif (Test-Path -LiteralPath $link.Path) { Remove-Item -LiteralPath $link.Path }
        }
        foreach ($name in @($id, $legacyId)) {
            if ($values.ContainsKey($name)) {
                $prior = $values[$name]
                $run.SetValue($name, $prior.Value, [Microsoft.Win32.RegistryValueKind]$prior.Kind)
            }
            else { $run.DeleteValue($name, $false) }
        }
        if (!$hadMarker -and (Test-Path -LiteralPath $marker)) { Remove-Item -LiteralPath $marker }
        throw
    }

    Write-Output "Native executable: $target"
    foreach ($link in $links) { Write-Output "Shortcut verified: $($link.Path)" }
    if ($values.Count -gt 0) { Write-Output "One native autostart entry: $id" }
    Write-Output "Previous launch entries backed up: $backup"
}
finally { $run.Dispose() }
