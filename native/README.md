# Glass Weather（原生版）

.NET 10。小组件用 Win32 + D3D11 + DirectComposition 绘制，设置是一个按需启动的独立 WPF 程序。

| 项目 | 用途 |
|---|---|
| `src/GlassWeather.Core` | 数据源、融合、本地偏差订正和降水概率校准、分钟降水订正、天气预警（`Alerts/`）、地名搜索和坐标偏移换算、多语言文案与单位换算（`Text/`）、刷新调度、缓存、配置和日志 |
| `src/GlassWeather.Core.Cli` | 打印某个坐标的各源读数和融合结果（`--json`；环境变量 `QWEATHER_HOST`/`QWEATHER_KEY` 启用和风） |
| `src/GlassWeather.Widget` | 液态玻璃卡片、托盘、桌面层级、系统拖动；着色器在 `Shaders/Glass.hlsl` |
| `src/GlassWeather.Settings` | 左侧导航分页设置窗口（`Pages/`，`SettingsTheme.xaml` 是它的全部样式） |
| `tests/GlassWeather.Core.Tests` | 与 Node 参考引擎逐字段对照、配置和密钥、缓存和调度测试 |
| `tools/install.ps1` | 发布并安装到 `%LOCALAPPDATA%\Programs\GlassWeather.Native`，重启小组件 |
| `tools/release.ps1` | 打包用户下载的 zip；加 `-Publish` 打标签并发布 GitHub Release（见下文「发布新版本」） |
| `tools/golden/make-golden.js` | 用 `src/core`（Node 参考引擎）生成对照数据 |
| `tools/settings-shot` | 把设置窗口整页渲染成 PNG，支持 `--page=locations\|sources\|appearance\|general\|about` 和 `--lang=<代码>` |
| `tools/widget-preview.mjs` | 生成 `--preview` 用的演示天气 |

## 构建、测试、安装

在仓库根目录：

```powershell
dotnet build native/GlassWeather.sln -c Release
dotnet test native/GlassWeather.sln -c Release
powershell -ExecutionPolicy Bypass -File native/tools/install.ps1
```

安装不需要管理员权限，不会动 `%APPDATA%\glass-weather` 里的配置。快捷方式和开机自启在设置窗口「通用」里开关。

## 发布新版本

版本号只在 `native/Directory.Build.props` 的 `<Version>` 里设置，按语义化版本 `主.次.修订`：只修问题升修订号，加功能或改配置格式升次版本号。

1. 改 `native/Directory.Build.props` 和根目录 `package.json` 的版本号（两处必须一致），在 `CHANGELOG.md` 顶部加 `## <版本> - <日期>` 一节，提交并推送到 `main`。
2. `powershell -ExecutionPolicy Bypass -File native/tools/release.ps1 -Publish`：跑测试，打包 `native/dist/release/GlassWeather-<版本>-win-x64.zip`（框架依赖，需要 .NET 10 桌面运行时）和 `.sha256`，打标签 `v<版本>`，再用 `gh` 发布 Release，CHANGELOG 里这一节就是发布说明。

不加 `-Publish` 只打包，不打标签也不上传，可以先在本地试。工作区不干净、`HEAD` 不是 `origin/main`、或者标签已经存在时，脚本会拒绝发布。

## 与 Node 参考引擎对照

`src/core` 是融合引擎的 Node 版本，回测和规则都先在它上面改，C# 引擎以它为准。`priors.json` 由 C# 在运行时直接读取。
Node 引擎或权重改动并提交后，重新生成对照数据再跑测试：

```powershell
node native/tools/golden/make-golden.js
dotnet test native/GlassWeather.sln -c Release
```

权重实验还没提交时，对照测试会因为工作区里的 `priors.json` 不同而失败，这是预期的。可以单独生成工作区的对照数据：

```powershell
$golden = Join-Path (Resolve-Path native/obj).Path 'working-golden'
node native/tools/golden/make-golden.js "--out=$golden/weather.json"
dotnet test native/tests/GlassWeather.Core.Tests -c Release "-p:WeatherGoldenDirectory=$golden"
```

## 试运行（隔离配置）

加 `--profile=<临时目录>` 就不会碰真实配置、开机自启、快捷方式和热键：

```powershell
$widget = (Resolve-Path 'native/src/GlassWeather.Widget/bin/Release/net10.0-windows/GlassWeather.Widget.exe').Path
& $widget --preview --layer=top "--profile=$env:TEMP\glass-weather-preview"
```

运行中再次启动并传 `--show`、`--hide`、`--expanded=on|off`、`--layer=desktop|top`、`--position-locked=on|off`、
`--click-through=on|off`、`--reset-position`、`--snapshot`（把当前画面存成配置目录下的 `widget.bmp`）会转给已在运行的实例。
`--menu=card|tray` 打开对应的右键菜单（调试用，不因失去焦点而关闭）；`--exit-after=30` 30 秒后退出；`--preview --shot=<目录>`（可加 `--lang=<代码>` 切换预览语言）用演示数据离屏输出紧凑、展开和展开到底的 BMP 及 `overflows.txt` 溢出检查报告；不加 `--preview`，就用 `--profile` 目录里的配置和天气缓存（检查真实数据的显示时用）。
调试时设环境变量 `GW_DEBUG_NO_EXCLUDE=1`，窗口就不会从截图里排除（此时玻璃会采到自己，只用于截屏检查）。

## 数据

`%APPDATA%\glass-weather`：`config.json`（原子写入，留 `.bak`，损坏时改名保留并从备份恢复；含 `language` 和 `units`，默认 `auto`）、`weather-cache.json`（融合结果，含每个地点的海拔）、
`sources-cache.json`（各源最近一次的原始结果）、`minutely-na.json`（没有分钟降水的地点）、`bias\<机场>.json`（本地学习，状态版本 2）、`native.log`（上限 1 MB）。窗口位置存在 `nativePosition`（物理像素和 DPI）。
和风 Key 用 DPAPI（当前用户）加密，格式 `dpapi-u:`；旧版留下的 `dpapi:` 格式会在启动时自动转存一次。
