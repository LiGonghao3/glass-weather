# Glass Weather（原生版）

.NET 10。小组件用 Win32 + D3D11 + DirectComposition 绘制，设置是一个按需启动的独立 WPF 程序。

| 项目 | 用途 |
|---|---|
| `src/GlassWeather.Core` | 数据源、融合、本地偏差订正和降水概率校准、分钟降水订正、天气预警（`Alerts/`）、地名搜索和坐标偏移换算、多语言文案与单位换算（`Text/`）、刷新调度、缓存、配置和日志 |
| `src/GlassWeather.Core.Cli` | 打印某个坐标的各源读数和融合结果（`--json`；环境变量 `QWEATHER_HOST`/`QWEATHER_KEY` 启用和风） |
| `src/GlassWeather.Widget` | 液态玻璃卡片、托盘、桌面层级、系统拖动；着色器在 `Shaders/Glass.hlsl` |
| `src/GlassWeather.Settings` | 左侧导航分页设置窗口（`Pages/`，`SettingsTheme.xaml` 是它的全部样式） |
| `tests/GlassWeather.Core.Tests` | 与 Node 参考引擎逐字段对照、配置和密钥、缓存和调度测试 |
| `tools/install.ps1` | 开发用：发布并安装到 `%LOCALAPPDATA%\Programs\GlassWeather.Native`，重启小组件（不经过安装包，不会自动更新） |
| `tools/release.ps1` | 用 Velopack 打包安装包、免安装 zip 和更新包；加 `-Publish` 打标签并发布 GitHub Release（见下文「发布新版本」） |
| `tools/golden/make-golden.js` | 用 `src/core`（Node 参考引擎）生成对照数据 |
| `tools/settings-shot` | 把设置窗口整页渲染成 PNG，支持 `--page=locations\|sources\|appearance\|general\|about`、`--lang=<代码>`、`--click=<按钮的文案键>`（先点这个按钮）和 `--scale=2`（200% 清晰度） |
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
2. `powershell -ExecutionPolicy Bypass -File native/tools/release.ps1 -Publish`：跑测试，自带运行时发布两个程序，用 [Velopack](https://velopack.io)（`vpk`，`dotnet tool install -g vpk --version <Velopack 包的版本>`）打包，打标签 `v<版本>`，再用 `gh` 发布 Release，CHANGELOG 里这一节就是发布说明。

产物在 `native/dist/release/vpk/`，全部上传到 Release：

| 文件 | 用途 |
|---|---|
| `GlassWeather-win-Setup.exe` | 一键安装到 `%LOCALAPPDATA%\GlassWeather`，加开始菜单快捷方式并启动。`--installto <目录>` 装到别处，`--silent` 不启动 |
| `GlassWeather-win-Portable.zip` | 免安装版，同样能自动更新 |
| `GlassWeather-<版本>-full.nupkg`、`-delta.nupkg`、`releases.win.json`、`RELEASES`、`assets.win.json` | 更新源，见下文「更新从哪里来」 |
| `SHA256SUMS.txt` | 安装包和 zip 的校验值 |

打包前脚本会下载上一个 Release 的完整包来生成增量包；0.3.0 之前的版本没有，就只有完整包。
不加 `-Publish` 只打包，不打标签也不上传，可以先在本地试。工作区不干净、`HEAD` 不是 `origin/main`、或者标签已经存在时，脚本会拒绝发布。

### 更新从哪里来

`ReleaseSource`（小组件）按顺序试，15 秒读不到版本文件、下载 30 秒没有数据，就换下一处：

| | 先试 | 不通时 |
|---|---|---|
| 版本文件 `releases.win.json`（版本号和校验值） | 最新 Release 的直接下载地址 | `updates` 分支里的副本，经 jsDelivr 读取（最多晚 12 小时） |
| 更新包 `.nupkg` | 该版本 Release 的直接下载地址 | 副本里 `Mirrors` 列出的镜像地址 |

- 不用 GitHub API：匿名查询按出口 IP 每小时限 60 次，共用代理或公司网络时很容易用完。
- `updates` 分支由 `release.ps1 -Publish` 生成，只有这一个文件，不要手动合并。
- **加镜像**：把 `.nupkg` 传到镜像站，再把地址写进 `release.ps1` 的 `$mirrors`，例如 `https://example.com/v{version}/{file}`。已安装的 0.3.2 及以后版本不用更新就能用上。包都按版本文件里的 SHA-256 核对，内容不对会被拒绝。目前还没有镜像，GitHub 完全连不上的用户能知道有新版本，但下载不了。
- 不要把更新包放到 jsDelivr：它的规则禁止存放 Windows 程序和压缩包。
- 增量包只给上一个版本用；跳过版本的用户下载完整包。增量包里「没变」的文件不带校验，用在更旧的版本上会漏掉中间版本的改动。

### 安装、更新、卸载怎么工作

- 安装后的目录：`Update.exe`、`current\`（程序）、`packages\`（下载的更新包）。`Installation`（Core）据此判断是安装版、免安装版还是开发构建；开发构建不检查更新。
- 更新：`Updater`（小组件）启动 1 分钟后检查，以后每天一次（失败后 1 小时再试），配置 `autoUpdate` 为 `false` 时只在「关于」里手动检查。下载好后托盘通知一次（`updateNotified` 记住版本），点通知打开「关于」，「更新并重启」通过实例通道发 `--apply-update`。状态写在配置目录的 `update.json`，「关于」页监视它。下载好但没点更新的版本，下次启动时 Velopack 自动装上。
- 卸载：Velopack 写的系统卸载项 `UninstallString` 在每次启动和每次更新后被改成 `GlassWeather.Settings.exe --uninstall`，所以「已安装的应用」里卸载和设置窗口里卸载是同一个对话框（`Uninstaller`）。确认后：通知小组件退出，删除指向安装目录的开机自启和快捷方式，按选择删除配置目录，最后运行 `Update.exe --uninstall --silent`。
- 从解压版换到安装版：安装版启动时，把指向别处 `GlassWeather.Widget.exe` 的开机自启和「Glass Weather」快捷方式改指向自己（`Installation.AdoptStartupAndShortcuts`；设了 `GLASSWEATHER_PROFILE` 的测试安装不做）。

### 测试安装包（不碰自己的安装）

```powershell
powershell -ExecutionPolicy Bypass -File native/tools/release.ps1 -Test -TestVersion 0.3.0
Copy-Item native/dist/test/vpk/GlassWeatherTest-win-Setup.exe native/dist/test/Setup-0.3.0.exe
powershell -ExecutionPolicy Bypass -File native/tools/release.ps1 -Test -TestVersion 0.3.1
$env:GLASSWEATHER_PROFILE = "$env:TEMP\gw-test-profile"
$env:GLASSWEATHER_UPDATE_FEED = (Resolve-Path native/dist/test/vpk).Path
& native/dist/test/Setup-0.3.0.exe --installto "$env:TEMP\gw-test-install"
```

`-Test` 用包名 `GlassWeatherTest`、标题「Glass Weather Test」，系统卸载项和开始菜单快捷方式都和正式版分开；`GLASSWEATHER_PROFILE` 换掉默认配置目录（实例通道也随之分开，可以和自己的小组件同时运行）；`GLASSWEATHER_UPDATE_FEED` 让更新从本地文件夹读取。装好的 0.3.0 一分钟后发现 0.3.1。开机自启的注册表值和正式版同名，测试时不要在设置里开关它。

## 与 Node 参考引擎对照

`src/core` 是融合引擎的 Node 版本，回测和规则都先在它上面改，C# 引擎以它为准。`priors.json` 由 C# 在运行时直接读取。
Node 引擎或权重改动并提交后，重新生成对照数据再跑测试：

```powershell
node native/tools/golden/make-golden.js
dotnet test native/GlassWeather.sln -c Release
```

权重实验还没提交时，对照测试会因为工作区里的 `priors.json` 不同而失败，这是预期的。可以单独生成工作区的对照数据：

```powershell
$golden = Join-Path $env:TEMP 'working-golden'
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
`--shot` 再加 `--backdrop=<24 位 BMP>`，会把这张图当作桌面，按 200% 渲染带折射的玻璃，`--pos=x,y` 是卡片窗口在图里的位置；`--profile` 目录里有 `preview.json` 时，`--preview` 用它代替内置的演示数据。`--film=<json>` 按固定时间步逐帧渲染拖动和展开（格式见 `GraphicsHost.RenderFilm`），用来做动图。`--backdrop-turns=1|2|3` 把同一张图按竖放、倒放的显示器那样交给显卡，结果必须和不加时逐像素相同（检查 `PS_Crop` 的旋转）。README 的截图和动图就是这样生成的：`python design/tools/readme-shots.py`（中文、英文各一套）。
调试时设环境变量 `GW_DEBUG_NO_EXCLUDE=1`，窗口就不会从截图里排除（此时玻璃会采到自己，只用于截屏检查）。`GW_DEBUG_WORKAREA=左,上,右,下` 模拟这么大的屏幕可用区域，用来检查矮屏上的展开。`--crash=start|ui|thread|native`（只在有 `--profile` 时生效）让程序以这种方式崩溃，用来检查崩溃反馈。

## 数据

`%APPDATA%\glass-weather`：`config.json`（原子写入，留 `.bak`，损坏时改名保留并从备份恢复；含 `language` 和 `units`，默认 `auto`）、`weather-cache.json`（融合结果，含每个地点的海拔）、
`sources-cache.json`（各源最近一次的原始结果）、`minutely-na.json`（没有分钟降水的地点）、`bias\<机场>.json`（本地学习，状态版本 2）、`native.log`（上限 1 MB）、`crash.json`（最近一次崩溃，见下）、`running.json`（运行标记，正常退出时删除）。窗口位置存在 `nativePosition`（物理像素和 DPI）。
崩溃反馈（`Core/Storage/CrashReport.cs`）：托管异常由两个程序自己写进 `crash.json`；驱动等原生崩溃程序来不及记，下次启动时发现 `running.json` 还在，就按进程号去 Windows 应用程序日志里找（`WindowsCrashLog`，事件 1000 和 1026），找不到说明是关机、结束进程或更新，不算崩溃。小组件启动 3 秒后用托盘通知提示一次；启动就失败时直接打开「关于」页。同一版本的同一种崩溃只提示一次，反馈过就不再出现（只有 GitHub 一条路，2026-12-23 用户决定，不提供复制）；14 天后作废。不记异常消息，因为里面可能有地点、网址或路径。
和风 Key 用 DPAPI（当前用户）加密，格式 `dpapi-u:`；旧版留下的 `dpapi:` 格式会在启动时自动转存一次。
