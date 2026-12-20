# Package Glass Weather for users and, with -Publish, put it on GitHub as a release:
#   powershell -ExecutionPolicy Bypass -File native/tools/release.ps1            # build and package only
#   powershell -ExecutionPolicy Bypass -File native/tools/release.ps1 -Publish   # also tag v<version> and create the release
# The version comes from native/Directory.Build.props; CHANGELOG.md must have a "## <version>" section, which becomes
# the release notes. Output: native/dist/release/GlassWeather-<version>-win-x64.zip (self-contained) and its .sha256.
param([switch]$Publish, [switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$native = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$root = (Resolve-Path -LiteralPath (Join-Path $native '..')).Path
function Invoke-Git { & git -C $root @args; if ($LASTEXITCODE -ne 0) { throw "git $args failed" } }

$version = ([xml](Get-Content -LiteralPath (Join-Path $native 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Version '$version' in Directory.Build.props is not MAJOR.MINOR.PATCH" }
$tag = "v$version"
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

$out = Join-Path $native 'dist/release'
$app = Join-Path $out 'GlassWeather'
if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
# self-contained: users need no .NET install. The settings window is published into the same folder afterwards, so the
# two programs share one runtime (the widget's plus the WPF part only the settings window loads).
foreach ($project in 'GlassWeather.Widget', 'GlassWeather.Settings') {
    & dotnet publish (Join-Path $native "src/$project") -c Release -r win-x64 --self-contained -o $app --nologo -v quiet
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

$zip = Join-Path $out "GlassWeather-$version-win-x64.zip"
# entries are written one by one: Windows PowerShell's ZipFile.CreateFromDirectory stores "\" separators, which other
# unzip tools reject
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in Get-ChildItem -LiteralPath $app -Recurse -File) {
        $entry = 'GlassWeather/' + $file.FullName.Substring($app.Length + 1).Replace('\', '/')
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $archive.Dispose() }
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
$sha = "$zip.sha256"
[IO.File]::WriteAllText($sha, "$hash  $(Split-Path $zip -Leaf)`n")

$body = @"
$notes

### 下载和安装

1. 下载 ``GlassWeather-$version-win-x64.zip``，解压到任意文件夹（例如 ``%LOCALAPPDATA%\Programs\GlassWeather``）。
2. 运行 ``GlassWeather.Widget.exe``。快捷方式和开机自启在设置窗口「通用」里开关。
3. 64 位 Windows（在 Windows 11 上测试），不需要另装 .NET。

程序没有代码签名，第一次运行时 Windows 可能弹出「Windows 已保护你的电脑」：点「更多信息」→「仍要运行」。被拦截或报毒时的处理见 [README](https://github.com/LiGonghao3/glass-weather#下载和安装时可能遇到的情况)。

升级：退出小组件后用新版本的文件覆盖原文件夹。配置在 ``%APPDATA%\glass-weather``，不受影响。

SHA-256：``$hash``
"@
$notesFile = Join-Path $out 'notes.md'
[IO.File]::WriteAllText($notesFile, $body, (New-Object Text.UTF8Encoding $false))
Write-Output "Packaged $version ($built): $zip"

if ($Publish) {
    Invoke-Git tag -a $tag -m "Glass Weather $version"
    Invoke-Git push --quiet origin $tag
    & gh release create $tag $zip $sha --repo LiGonghao3/glass-weather --title "Glass Weather $version" --notes-file $notesFile --verify-tag
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed (tag $tag is pushed; rerun the gh command or delete the tag)" }
    Write-Output "Released $tag"
}
