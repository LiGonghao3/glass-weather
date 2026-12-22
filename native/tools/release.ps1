# Package Glass Weather for users and, with -Publish, put it on GitHub as a release:
#   powershell -ExecutionPolicy Bypass -File native/tools/release.ps1            # build and package only
#   powershell -ExecutionPolicy Bypass -File native/tools/release.ps1 -Publish   # also tag v<version> and create the release
# The version comes from native/Directory.Build.props; CHANGELOG.md must have a "## <version>" section, which becomes
# the release notes. Packaging is Velopack (vpk: dotnet tool install -g vpk --version <the Velopack package's version>):
# native/dist/release/vpk/ gets GlassWeather-win-Setup.exe (one-click install to %LOCALAPPDATA%\GlassWeather),
# GlassWeather-win-Portable.zip, the full and delta update packages and the release feed (releases.win.json) that the
# widget's Updater reads from the latest GitHub release.
#   -Test -TestVersion 0.3.1 a test build: package id GlassWeatherTest, title "Glass Weather Test", into native/dist/test,
#                            no tests, no download of earlier releases, no publishing (see native/README.md)
param([switch]$Publish, [switch]$SkipTests, [switch]$Test, [string]$TestVersion)
$ErrorActionPreference = 'Stop'
$native = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$root = (Resolve-Path -LiteralPath (Join-Path $native '..')).Path
function Invoke-Git { & git -C $root @args; if ($LASTEXITCODE -ne 0) { throw "git $args failed" } }

$version = ([xml](Get-Content -LiteralPath (Join-Path $native 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Version '$version' in Directory.Build.props is not MAJOR.MINOR.PATCH" }
if ($Test) {
    if ($Publish) { throw '-Test builds are never published' }
    if ($TestVersion) { $version = $TestVersion }
    $SkipTests = $true
}
$packId = if ($Test) { 'GlassWeatherTest' } else { 'GlassWeather' }
$packTitle = if ($Test) { 'Glass Weather Test' } else { 'Glass Weather' }
$env:PATH += ";$env:USERPROFILE\.dotnet\tools"
if (!(Get-Command vpk -ErrorAction SilentlyContinue)) { throw 'vpk not found: dotnet tool install -g vpk' }
$tag = "v$version"
if (!$Test) {
$pkgVersion = (Get-Content -LiteralPath (Join-Path $root 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json).version
if ($pkgVersion -ne $version) { throw "package.json says $pkgVersion, Directory.Build.props says ${version}: bump both" }

# release notes: the CHANGELOG section of this version, up to the next "## "
$changelog = Get-Content -LiteralPath (Join-Path $root 'CHANGELOG.md') -Encoding UTF8
$start = -1
for ($i = 0; $i -lt $changelog.Count; $i++) { if ($changelog[$i] -match "^## $([regex]::Escape($version))(\s|$)") { $start = $i; break } }
if ($start -lt 0) { throw "CHANGELOG.md has no '## $version' section" }
$end = $changelog.Count
for ($i = $start + 1; $i -lt $changelog.Count; $i++) { if ($changelog[$i] -match '^## ') { $end = $i; break } }
$notes = ($changelog[($start + 1)..($end - 1)] -join "`n").Trim()
} else { $notes = "Test build $version" }

if ($Publish) {
    if (Invoke-Git status --porcelain) { throw 'Working tree is not clean: commit first' }
    Invoke-Git fetch --quiet --tags origin
    if ((Invoke-Git rev-parse HEAD) -ne (Invoke-Git rev-parse origin/main)) { throw 'HEAD is not origin/main: push (or pull) first' }
    if (Invoke-Git tag --list $tag) { throw "Tag $tag already exists: bump the version in Directory.Build.props" }
}

if (!$SkipTests) {
    & dotnet test (Join-Path $native 'GlassWeather.sln') -c Release --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
}

$out = Join-Path $native $(if ($Test) { 'dist/test' } else { 'dist/release' })
$app = Join-Path $out 'GlassWeather'
$vpkOut = Join-Path $out 'vpk'
# a test build keeps vpk/ (earlier test versions there give the delta packages and the feed); the app folder is fresh
if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }
if (!$Test -and (Test-Path -LiteralPath $out)) { Remove-Item -LiteralPath $out -Recurse -Force }
# self-contained: users need no .NET install. The settings window is published into the same folder afterwards, so the
# two programs share one runtime (the widget's plus the WPF part only the settings window loads).
foreach ($project in 'GlassWeather.Widget', 'GlassWeather.Settings') {
    & dotnet publish (Join-Path $native "src/$project") -c Release -r win-x64 --self-contained -o $app --nologo -v quiet "-p:Version=$version"
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish $project failed" }
}
$required = @('GlassWeather.Widget.exe', 'GlassWeather.Widget.dll', 'GlassWeather.Settings.exe', 'GlassWeather.Settings.dll',
    'Shaders/Glass.hlsl', 'priors.json', 'hostfxr.dll', 'coreclr.dll', 'PresentationFramework.dll')
foreach ($name in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $app $name) -PathType Leaf)) { throw "Incomplete publish: $name" }
}
Get-ChildItem -LiteralPath $app -Recurse -Filter *.pdb | Remove-Item -Force
$built = (Get-Item -LiteralPath (Join-Path $app 'GlassWeather.Widget.exe')).VersionInfo.ProductVersion
if (!$built.StartsWith($version)) { throw "Built exe reports version $built, expected $version" }

# the latest release's full package, so vpk can make a delta package. Through gh, which is signed in: vpk download asks
# GitHub anonymously, and that is refused after 60 requests an hour from one address.
if (!$Test) {
    New-Item -ItemType Directory -Force -Path $vpkOut | Out-Null
    & gh release download --repo LiGonghao3/glass-weather --pattern '*-full.nupkg' --dir $vpkOut
    if ($LASTEXITCODE -ne 0) { throw 'Could not download the latest release for the delta package' }
}
$icon = Join-Path $native 'src/GlassWeather.Widget/Assets/icon.ico'
# shortcuts: only the Start menu one; the desktop shortcut and autostart are switches in the settings window
& vpk pack --packId $packId --packVersion $version --packDir $app --mainExe GlassWeather.Widget.exe --packTitle $packTitle `
    --packAuthors 'Glass Weather' --icon $icon --shortcuts StartMenuRoot -o $vpkOut
if ($LASTEXITCODE -ne 0) { throw 'vpk pack failed' }

$setup = Join-Path $vpkOut "$packId-win-Setup.exe"
$portable = Join-Path $vpkOut "$packId-win-Portable.zip"
$assets = @($setup, $portable, (Join-Path $vpkOut "$packId-$version-full.nupkg"), (Join-Path $vpkOut 'releases.win.json'),
    (Join-Path $vpkOut 'RELEASES'), (Join-Path $vpkOut 'assets.win.json'))
$delta = Join-Path $vpkOut "$packId-$version-delta.nupkg"
if (Test-Path -LiteralPath $delta) { $assets += $delta }
foreach ($a in $assets) { if (!(Test-Path -LiteralPath $a -PathType Leaf)) { throw "vpk output missing: $a" } }
$sums = Join-Path $vpkOut 'SHA256SUMS.txt'
$lines = foreach ($f in $setup, $portable) { "$((Get-FileHash -LiteralPath $f -Algorithm SHA256).Hash.ToLowerInvariant())  $(Split-Path $f -Leaf)" }
[IO.File]::WriteAllText($sums, (($lines -join "`n") + "`n"))
$assets += $sums
$setupMb = [math]::Round((Get-Item -LiteralPath $setup).Length / 1MB)

$body = @"
$notes

### 下载和安装

下载 ``GlassWeather-win-Setup.exe``（约 $setupMb MB），双击即可：自动装到 ``%LOCALAPPDATA%\GlassWeather``，在开始菜单里添加快捷方式并启动小组件。不需要管理员权限，不需要另装 .NET。以后的版本会自动下载，在通知里点一下就能更新。

不想安装：下载 ``GlassWeather-win-Portable.zip``，解压到任意文件夹，运行里面的 ``Glass Weather.exe``，同样会自动更新。

卸载：Windows 设置 →「应用」→「已安装的应用」，或者设置窗口 →「通用」→「卸载」。

程序没有代码签名，第一次运行时 Windows 可能弹出「Windows 已保护你的电脑」：点「更多信息」→「仍要运行」。被拦截或报毒时的处理见 [README](https://github.com/LiGonghao3/glass-weather#常见问题)。

文件的 SHA-256 见 ``SHA256SUMS.txt``。
"@
$notesFile = Join-Path $out 'notes.md'
[IO.File]::WriteAllText($notesFile, $body, (New-Object Text.UTF8Encoding $false))
Write-Output "Packaged $packId $version ($built): $setup"

if ($Publish) {
    Invoke-Git tag -a $tag -m "Glass Weather $version"
    Invoke-Git push --quiet origin $tag
    & gh release create $tag @assets --repo LiGonghao3/glass-weather --title "Glass Weather $version" --notes-file $notesFile --verify-tag
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed (tag $tag is pushed; rerun the gh command or delete the tag)" }

    # The copy of the feed for networks that cannot reach GitHub (ReleaseSource.cs): the only file of the branch "updates",
    # read through jsDelivr (up to 12 hours behind). $mirrors: addresses that serve the packages, {version} and {file}
    # filled in by the widget; upload the .nupkg files there before running this.
    $mirrors = @()
    $list = ($mirrors | ForEach-Object { '"' + $_ + '"' }) -join ','
    $copy = Join-Path $out 'releases.win.json'
    $feed = [IO.File]::ReadAllText((Join-Path $vpkOut 'releases.win.json'))
    [IO.File]::WriteAllText($copy, $feed.Substring(0, $feed.IndexOf('{') + 1) + "`"Mirrors`":[$list]," + $feed.Substring($feed.IndexOf('{') + 1))
    $blob = Invoke-Git hash-object -w --no-filters $copy
    $env:GIT_INDEX_FILE = Join-Path $out 'updates.index'   # a tree of its own; the checkout is not touched
    try { Invoke-Git update-index --add --cacheinfo "100644,$blob,releases.win.json"; $tree = Invoke-Git write-tree }
    finally { Remove-Item Env:GIT_INDEX_FILE }
    $parent = & git -C $root ls-remote origin refs/heads/updates | ForEach-Object { ($_ -split "`t")[0] }
    if ($parent) { Invoke-Git fetch --quiet origin updates }
    $commit = if ($parent) { Invoke-Git commit-tree $tree -p $parent -m "Feed of $tag" } else { Invoke-Git commit-tree $tree -m "Feed of $tag" }
    Invoke-Git push --quiet origin "${commit}:refs/heads/updates"
    Write-Output "Released $tag"
}
