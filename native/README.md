# Glass Weather 原生内核

C# 原生版使用 .NET 10。小组件用 Win32 和 DirectComposition 绘制，设置使用独立 WPF 进程。

| 项目 | 用途 |
|---|---|
| `GlassWeather.Core` | 预报与实况数据源、融合、分钟降水订正、地点搜索、刷新调度、缓存、配置及日志 |
| `GlassWeather.Core.Cli` | 获取和打印指定坐标的融合结果。支持 `--json`，可用环境变量 `QWEATHER_HOST` 和 `QWEATHER_KEY` 启用和风数据源 |
| `GlassWeather.Widget` | 液态玻璃窗口、天气卡片、托盘、桌面层级和系统拖动 |
| `GlassWeather.Settings` | 原生设置窗口，随小组件构建发布 |
| `GlassWeather.Core.Tests` | Node 结果逐字段对照、配置及密钥兼容、缓存和调度测试 |

在仓库根目录运行以下命令。CLI 示例使用公开坐标，调试可传入临时 `--profile` 路径。

```powershell
dotnet build native/GlassWeather.sln -c Release
dotnet test native/GlassWeather.sln -c Release
node native/tools/golden/make-golden.js --check
dotnet run --project native/src/GlassWeather.Core.Cli -c Release -- 51.5074 -0.1278 --json "--profile=$env:TEMP\gw-native-cli"
```

Node 天气引擎或权重有变化时，运行 `node native/tools/golden/make-golden.js` 重新生成对照数据，再运行 xUnit 测试。`priors.json` 从 Electron 的源文件复制到 .NET 构建和发布目录，由 C# 在运行时读取。

权重实验尚未提交时，可单独生成工作区的对照数据，提交中的基准继续和已提交权重同步。

```powershell
$golden = Join-Path (Resolve-Path native/obj).Path 'working-golden'
node native/tools/golden/make-golden.js "--out=$golden/weather.json"
dotnet test native/tests/GlassWeather.Core.Tests -c Release "-p:WeatherGoldenDirectory=$golden"
```

## 试用原生小组件

从仓库根目录运行。使用演示地点和天气时加 `--preview`，窗体玻璃仍会随桌面背景变化。省略 `--preview` 后，可在隔离版设置里添加地点并获取实时天气。隔离模式下通过右键菜单打开设置。

```powershell
$widget = (Resolve-Path 'native/src/GlassWeather.Widget/bin/Release/net10.0-windows/GlassWeather.Widget.exe').Path
$profile = Join-Path $env:TEMP 'glass-weather-native-preview'
& $widget --preview --layer=top "--profile=$profile"
```

同一配置可再次运行程序并传入 `--show`、`--hide`、`--expanded=on`、`--layer=normal` 或 `--reset-position`。还可用 `--exit-after=30` 在 30 秒后退出测试窗口。离屏导图时用 `--preview --shot=<目录> --profile=<临时配置目录>`，输出两种尺寸和滚动底部的 BMP。

查看[原版与原生截图对照](progress/M4.md)及[窗口接入验收记录](progress/M3.md)。

## 日常入口

在 Windows 上，已切换的快捷方式和自启项指向 `%LOCALAPPDATA%\Programs\GlassWeather.Native\GlassWeather.Widget.exe`。仓库的 `启动天气组件.vbs` 和 `npm start` 优先使用这个安装。开发构建可用 `npm run pack` 发布到 `native/dist/GlassWeather`。

当前用户切换过程和备份位置见[切换记录](progress/M6.md)。

需要在另一台已有旧版入口的机器迁移时，先退出 Glass Weather，再运行以下命令。工具会先备份当前用户快捷方式和自启项。

```powershell
npm run pack
$backup = Join-Path (Resolve-Path native/obj).Path ("launch-backup-" + [Guid]::NewGuid().ToString("N"))
& native/tools/switch-to-native.ps1 -PublishDirectory native/dist/GlassWeather -BackupDirectory $backup
```

## 配置兼容

`ConfigStore.OpenAsync` 和 `WeatherService` 接受显式配置目录，支持 Electron 的配置及两个天气缓存。原生坐标保存在 `nativePosition`，Electron 坐标保存在 `position`。原生日志写入 `native.log`。

在同一个 Windows 用户下，原生版可用 Electron 的 `Local State` 解密旧和风 Key。普通保存会保留旧密文。原生版重新保存 Key 时采用 `dpapi-u:` 格式，Electron 无法解密这种新格式。两版共用配置期间，可继续使用现有的和风 Key。

[天气引擎验收记录](progress/M1.md) · [配置兼容验收记录](progress/M2.md) · [设置窗口接入记录](progress/M5.md)
