# Glass Weather 原生重写：交接文档与验收要求

> **2026-12-09**：第 5 节的里程碑 M1–M6 和第 9 节的 B 方案移植都已完成，正文是当时的交接说明，保留作对照；现在的结构和用法看 [README.md](README.md)，文档索引看 [docs/README.md](../docs/README.md)。**末尾的变更记录一直在更新。**
>
> **现状（2026-11-20）**：原生版已经是唯一的版本。Electron 版（`src/main.js`、`src/renderer/`、`src/settings/`、`src/config.js` 等）、
> 原型 `native/spikes/` 和各阶段报告 `native/progress/` 都已删除；本文提到它们的地方，要看原文请到提交 `c30fc17` 之前的历史里找
> （例如 `git show c30fc17:src/renderer/app.js`）。当时保留的 `src/core/`（Node 参考引擎）和 `test/` 也已在 2026-12-28 删除，原文在提交 `ec24418`；4.9 节和第 9 节的对照流程不再适用。
> 着色器现在在 `src/GlassWeather.Widget/Shaders/Glass.hlsl`，安装用 `tools/install.ps1`。

写于 2026-11-19，作者是 Claude（总设计）。接手的人或代理（Codex 等）**先通读本文**，再读：
- `docs/native-rewrite-research.md`：为什么这么选，成熟软件是怎么做的；
- `native/spikes/GlassSpike/README.md`：原型实测数据。

本文的"要求"都是**验收标准**：做不到就不算完成。如果有更好的做法，可以改，但要在本文末尾的「变更记录」里写明改了什么、为什么改，并附上实测数据。

---

## 0. 一页摘要

- **目标**：把 Electron 版小组件重写成原生 Windows 程序（C# / .NET 10），**外观和交互与原版一致**，同时做到实时渲染、轻量、低占用、可扩展。
  - Electron 版保留在原处（`src/`），新版本验收通过之前**不改、不删**。
- **现状**：
  - 已经做完三个原型，在 `native/spikes/GlassSpike/`：玻璃、拖动、桌面层级。已验证的点见第 3 节。
  - 天气引擎移植还没开始，**已经可以开始**：
    - 权重训练的改动已提交到分支 `feat/weights-metar-native`；
    - 移植基线是提交 **`3707553`**（共享的 `priors.json`、METAR、观测距离和海拔订正，Node 测试 47 项通过）；
    - 原生相关的工作也在这个分支上（`5891948` 起），后续继续提交到这里。
  - 用户暂时不想动前端，所以正式应用要等用户说开始才做。
- **接下来**：按第 5 节的里程碑 M1 → M6 依次做。每个里程碑都有验收清单，**过了一个再做下一个**。

---

## 1. 不可违背的规则

1. **只在 `native/` 里工作。**
   - 不改 `src/`、`test/`、`tools/`、`docs/weight-training-plan.md`、`docs/current-weights.md`、`docs/training-spec.md`、`docs/data-sources.md`、根目录的 `.gitignore`。这些属于 Electron 版和权重训练。
   - 唯一的例外：`src/core/fusion/priors.json` 由权重训练维护，原生引擎**只读不写**。
2. **用户数据**：
   - 位置：`%APPDATA%\glass-weather\`。
   - 开发和测试一律加 `--profile=<临时目录>`，不碰真实配置，不改快捷方式、开机自启和全局热键。
3. **会动鼠标或弹出窗口的测试**（模拟输入、Win+D、显示桌面）：
   - 运行前必须先告诉用户；
   - 用户在全屏程序或游戏里时不跑；
   - 每次按下鼠标前，都要确认光标下面确实是被测窗口。
4. **DeepSeek Harness（dsh）**：不要在仓库里用 `--permission-mode workspace-write` 运行。它会给目录打上低完整性标签，导致仓库里的所有 exe 崩溃。要委托它干活，就在仓库外的副本里做。
5. **提交**：只提交 `native/` 下自己改的文件。工作区里可能有别的会话未提交的改动（比如 `docs/*`、`src/core/*`），不要动，也不要 stash、reset 或切换分支。
6. **不复制 GPL 代码**：Rainmeter 和 Lively 是 GPL 协议，只学思路，代码自己写。
7. **完成的标准是实测通过，不是"看起来写好了"**：每个里程碑都要附上测试输出和实测数字。

---

## 2. 已定的技术方案

| 部分 | 决定 | 不要改成 |
|---|---|---|
| 运行时 | .NET 10 LTS（SDK 10.0.404 已装） | .NET 8（已停止支持） |
| 小组件窗口 | 纯 Win32（P/Invoke），`WS_POPUP` + `WS_EX_TOOLWINDOW \| WS_EX_NOACTIVATE \| WS_EX_NOREDIRECTIONBITMAP \| WS_EX_LAYERED` | WPF、WinUI、WinForms、WebView2 |
| 渲染 | D3D11 + DirectComposition（预乘 alpha 交换链，FLIP_SEQUENTIAL，帧延迟可等待对象，最大帧延迟 1）；文字和图标用 Direct2D/DirectWrite 画在同一块表面上；绑定库用 Vortice.Windows 3.8.x | GDI、`UpdateLayeredWindow` 软件路径 |
| 背景采集 | DXGI Desktop Duplication，后台线程运行，只拷脏矩形和移动矩形（GPU→GPU），有帧率上限；窗口设 `WCA_EXCLUDED_FROM_DDA`，只排除出桌面复制（设置失败时退回 `WDA_EXCLUDEFROMCAPTURE`） | Windows.Graphics.Capture（Win10 上有黄框）、BitBlt |
| 拖动 | 系统移动循环（`SC_MOVE`）；位置、阈值和锁定在 `WM_WINDOWPOSCHANGING` 里处理 | 自己轮询光标再 `SetWindowPos`（Electron 版就是这么做的，所以拖不稳） |
| 桌面层级 | `SetWindowPos(HWND_BOTTOM)`；按 z 序判断是否正在显示桌面，是就临时置顶 | 挂到 `WorkerW` 或 `Progman` 下当子窗口；把 owner 设成桌面；插到别的进程的窗口后面 |
| 设置窗口 | 单独的 WPF 程序（`GlassWeather.Settings.exe`，.NET 10 Fluent 主题），按需启动，用命名管道和小组件通信 | 在小组件进程里加载 WPF |
| 天气引擎 | C# 类库 `GlassWeather.Core`，逐模块移植 `src/core/`；用 Node 版生成的标准答案做测试 | Node 侧车 |
| 测试 | xUnit；标准答案 JSON 由 `native/tools/golden/*.js` 调用 Node 版生成 | — |

建议的目录结构：

```
native/
  GlassWeather.sln
  src/GlassWeather.Core/        天气引擎 + 配置 + 日志（不依赖任何 UI）
  src/GlassWeather.Widget/      小组件 exe（Win32 + D3D）
  src/GlassWeather.Settings/    设置窗口 exe（WPF）
  src/GlassWeather.Ipc/         两个进程共用的命名管道消息定义
  tests/GlassWeather.Core.Tests/
  tools/golden/                 生成标准答案的 Node 脚本
  spikes/                       原型（只作参考，不进正式构建）
```

---

## 3. 原型已经证明的结论（`native/spikes/GlassSpike/`）

测试环境：独立显卡，2560×1440 高刷新率显示器，Windows 11 25H2。

| 结论 | 证据 |
|---|---|
| 玻璃着色器可以一比一移植，画面一致 | `--shot` 截图与原版对比 |
| 背景一直在变时：上限 60 fps 约单核 5–6%，上限 30 fps 约 2–4%；Electron 约 22% | `spike.log` 里的 stats 行 |
| 每帧 CPU 0.3 ms；背景变化到上屏 2–5 ms；悬停到上屏 0.2–2 ms | 同上 |
| 系统移动循环拖动：落点准确；点击和 2 px 抖动都算点击 | `spikes/tools/spike-input-test.ps1` |
| `WS_EX_LAYERED` + DComp 能正常显示；卡片外的区域切换 `WS_EX_TRANSPARENT` 后可以点穿 | `--no-exclude` 截屏；`WindowFromPoint` |
| `HWND_BOTTOM` 会落在 Progman 正上方 | `--diag` 日志："next window down is Progman" |

**原型阶段踩到的坑**（正式代码必须照此处理）：
1. **带 `WS_EX_NOACTIVATE` 的窗口，`DefWindowProc` 收到 `WM_NCLBUTTONDOWN(HTCAPTION)` 不会进入移动循环。** 要自己处理：`WM_NCLBUTTONDOWN` → 调用 `DefWindowProc(hwnd, WM_SYSCOMMAND, SC_MOVE|HTCAPTION, lParam)`。
2. **显示器刷新率很高时，Desktop Duplication 每次刷新都会给一帧。** 必须限制取帧频率（默认 60，高精度等待计时器），中间的脏矩形 DXGI 会自动累积。
3. **`SetWindowPos` 插到别的进程窗口之后，会失败并返回错误 5**（在关闭 UAC 的系统上测到；任务栏在另一个 z-order band）。所以只用 `HWND_BOTTOM` / `HWND_TOP` / `HWND_TOPMOST` / `HWND_NOTOPMOST`。
4. **25H2 上 Win+D 之后，前台窗口是 `ForegroundStaging` / `XamlExplorerHostIslandWindow`**，不是 Progman/WorkerW。判断"桌面正在显示"要看 z 序：从上往下，跳过隐藏、cloaked、置顶和自己的窗口，第一个碰到的是 Progman 就说明桌面正在显示。
5. **不要用 CS_DBLCLKS**，否则快速的第二次点击会变成双击。右键要自己处理 `WM_NCRBUTTONDOWN`/`UP`，否则会弹出系统菜单。
6. **弹出菜单需要一个能成为前台的 owner 窗口**（小组件本身不激活）：用一个隐藏的 owner 窗口，先 `SetForegroundWindow(owner)`，再 `TrackPopupMenuEx`，最后 `PostMessage(owner, WM_NULL)`。
7. **用 `SendInput` 写测试时**：x64 上 `INPUT` 结构体是 **40 字节**（多一个字段就会被系统静默拒绝）；还要按 `SM_SWAPBUTTON` 选主键。
8. **Claude 桌面版（MSIX）里启动的进程，`%APPDATA%` 的写入会进它的私有 LocalCache，删除却会作用到真实目录。** 不要从代理命令行改、删用户数据；要读真实文件，用 `explorer.exe` 启动脚本。小组件发现自己带着包身份时，会通过 explorer 在外面重新启动（`Program.InsidePackage`）。
9. **Windows PowerShell 5.1 会把没有 BOM 的 .ps1 当成 ANSI 读**，路径里的"桌面"会变成乱码。测试脚本只用 ASCII，路径通过参数传进去。
10. **卡片自己 `Present` 也会让 Desktop Duplication 给出一帧，脏矩形就是卡片的位置，哪怕窗口已从采集中排除**（Windows 11 26300）。脏矩形只说明"可能变了"，要和已有的拷贝逐像素比较才能决定是否重绘，否则会自己唤醒自己。
11. **`AcquireNextFrame` 等待期间一直锁着它的 D3D 设备。** 采集必须用单独的设备，否则桌面静止时渲染线程会被卡住（实测最长 2.5 s）。

**原型里需要在正式代码里改掉的地方**：
- 文字每帧都重新排版：改成文字变化时才排版，并缓存成纹理。
- 菜单 owner 和小组件共用一个窗口类：分开注册。
- 只支持和渲染设备在同一块显卡上的显示器。
- 没处理屏幕旋转，也没处理 `DXGI_ERROR_DEVICE_REMOVED`（显卡驱动重置）。
- 交换链的 Resize 和渲染线程之间有竞态（目前靠在渲染线程里应用"待处理尺寸"规避，要改成正式的线程模型）。

---

## 4. 功能规格（与 Electron 版对齐）

所有常数都以 Electron 源码为准。下面列出出处，**移植时打开对应文件逐项对照**，不要凭记忆写。

### 4.1 卡片尺寸与布局（`src/main.js`、`src/renderer/style.css`、`src/renderer/app.js`）

- 布局：PAD = 28，卡片宽 340，紧凑高 176，展开高 600，圆角 28，玻璃 bezel 26。单位都是逻辑像素，乘以 DPI/96 换成物理像素。
- 紧凑态各元素的位置、字号、颜色以 `style.css` 为准：
  - `.place`、`.dots`、`.temp`（58px Light，° 为 34px）、`.bigicon`（74px）、`.cond`、`.nowcast`、`.metrics`（四列 1fr 1fr 1.25fr 1.15fr）。
- 展开态：
  - 分钟降水条形图（有数据时）、逐小时（25 格，每格 42px 宽，滚轮横向滚动）、7 日预报（温度条的渐变色用 `tempColor`）、详情 3×2 宫格、底部数据源说明，以及刷新和设置两个按钮。
  - `.more` 区域超出时可以纵向滚动。
- 文案、格式化规则逐字照抄 `app.js` 的 `renderLoc` / `renderMore` / `sourceTag` / `ago` / `aqiColor` / `tempColor`，包括：
  - "未来 12 小时降水概率较低"；
  - "· n 个数据源 ±x.x°"；
  - 数据源占比；
  - "测试权重"标记。
- 字体按顺序回退：Segoe UI Variable Display → Segoe UI Variable Text → Segoe UI → Microsoft YaHei UI。文字带阴影 `0 1px 2px rgba(0,0,0,.22)`。
- 图标：`src/renderer/icons.js` 里是 SVG。用 `ID2D1DeviceContext5::CreateSvgDocument` 直接渲染（Win10 1703+），不要手描。
- 动画：
  - 切换城市：旧页面淡出并左移或右移 24px，新页面从反方向进入，时长 0.28–0.32 s，曲线 `cubic-bezier(.2,.8,.2,1)`；
  - 展开提示箭头只在悬停时显示，展开时旋转 180°；
  - 刷新按钮在加载中转圈；
  - 锁定位置时拖动：卡片抖一下，并提示"位置已锁定 · 右键可解锁"，1.6 s 后消失。
- 没有地点时：显示"还没有设置常用地址 / 点击这里打开设置"，点击打开设置。

### 4.2 玻璃（`src/renderer/glass.js` → `spikes/GlassSpike/Shaders/Glass.hlsl`）

- 着色器已经移植，**数学上不得改动**。参数取自 `config.glass`：blur 4、refraction 1、dispersion 0.14、tint 0.07、dark 0.35；拖动时额外色散 = clamp(速度/2200, 0, 1) × 0.35。
- 果冻弹簧：k = 220，c = 15；位移目标 −速度 × 0.006，限制在 ±10；缩放 ±5% / 2.5%；速度平滑公式 v = 0.6v + 0.4·瞬时速度；松手后速度按 e^(−10t) 衰减。原型的 `CardState.cs` 已经照抄。
- 高度缓动 e^(−14t)，透明度缓动 e^(−12t)。
- "始终置顶 + 鼠标穿透 + fadeLocked"三者同时开启时，悬停时透明度降到 0.22。
- 背景重绘上限默认 60 fps。以下情况停止采集：小组件隐藏、系统锁屏或睡眠、卡片被别的窗口完全挡住（用 `DwmGetWindowAttribute` 或可见区域判断，参考 Lively 的 95% 覆盖规则）。

### 4.3 交互（`src/main.js`、`app.js`，以及原型的 `WidgetWindow.cs`）

| 操作 | 行为 |
|---|---|
| 左键点卡片 | 位移小于 4 逻辑 px 算点击：点在紧凑区，或卡片未展开时，切换展开/收起；展开时确保卡片不超出屏幕（`ensureOnScreen`） |
| 左键拖卡片 | 系统移动循环；被抓住的点始终保持在光标下（逻辑坐标，跨 DPI 也成立）；松手后吸附：卡片边缘距工作区 10px 边距在 18px 以内就吸过去（左、右、上） |
| 锁定位置时拖动 | 窗口不动，抖一下并提示 |
| 圆点 | 点击切换到对应地点；悬停时圆点放大、底板变亮 |
| 滚轮 | 在逐小时区域内横向滚动；在展开区域内纵向滚动；其他地方切换地点（350 ms 防抖） |
| 右键 | 菜单：立即刷新、锁定位置、显示层级（单选）、鼠标穿透（仅"始终置顶"时可用）、重置位置、设置…、隐藏小组件 |
| 悬停 | 事件驱动（`TrackMouseEvent`）：进入卡片的那一帧就显示悬停效果 |
| 卡片外区域 | 光标进入时设 `WS_EX_TRANSPARENT`；光标回到卡片上或离开窗口时取消（期间允许 10ms 定时器检查，这是唯一允许的鼠标轮询） |

### 4.4 显示层级

- **在桌面上**（默认）：`HWND_BOTTOM`；在 `WM_WINDOWPOSCHANGING` 里给非自身发起的 z 序变化加 `SWP_NOZORDER`。桌面正在显示时临时置顶，离开后取消置顶再回到 `HWND_BOTTOM`。触发时机：`EVENT_SYSTEM_FOREGROUND`、最小化开始/结束、窗口 cloak/uncloak（之后 30 ms 一次、共 25 次的短时复查）和 z 序变化（`EVENT_OBJECT_REORDER`，只做一次检查），外加 1 s 兜底定时器。
- ~~**普通窗口**~~：2026-11-21 删除（没有使用场景）。旧配置和 `--layer=normal` 按"在桌面上"处理。
- **始终置顶**：`HWND_TOPMOST`。只有这个层级允许开鼠标穿透。
- explorer 重启时（`TaskbarCreated` 消息）重新应用层级，并重新添加托盘图标。

### 4.5 系统集成（`src/main.js`）

- **单实例**：用命名 mutex（`Local\io.github.glassweather.widget`）。第二个实例通过命名管道把命令行参数转发给第一个实例，然后退出。参数：`--show`、`--hide`、`--reset-position`、`--layer=`、`--position-locked=on|off`、`--click-through=on|off`、`--snapshot`；不带参数就是显示小组件。
- **托盘**（`Shell_NotifyIcon`）：
  - 单击切换显示/隐藏；
  - 菜单同右键菜单，另加"设置…"、"开机自启"、"重置位置"、"退出"；
  - 首次运行弹一次气泡提示"图标在 ^ 里"，之后在配置里记 `trayHintShown`。
- **全局热键**：`RegisterHotKey`，默认 Ctrl+Alt+W，切换显示/隐藏；配置 `hotkey` 可换（`Core/Storage/Hotkey.cs`），`none` 不注册。隔离运行（`--profile`）时不注册。
- **开机自启**：写 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 的 `io.github.glassweather.widget`。
  - 本机现在有两个值指向 Electron：`GlassWeather` 和 `io.github.glassweather.widget`。
  - **切换到原生版之前不要改它们**。切换时把这两个值都换成原生 exe（只保留一个），这一步要用户确认。
- **快捷方式**：开始菜单和桌面的 `Glass Weather.lnk`，可以修复失效的目标。不设 AppUserModelID（2026-12-23 起，见变更记录）。
- **电源事件**：睡眠或锁屏时停止采集；唤醒或解锁后恢复，并在 5 s 后刷新天气。`WM_DISPLAYCHANGE` 或 DPI 变化时重建采集，并检查位置是否还在屏幕内。
- **"隐藏"**：可以真正调用 `ShowWindow(SW_HIDE)`。Electron 版那些规避 Chromium 问题的写法，原生版不需要。

### 4.6 设置窗口（`src/settings/*`，WPF 独立程序）

功能逐项对齐 `settings.html` 和 `settings.js`：
- **我的地点**：列表、★ 常用、排序、删除；搜索（和风 + OSM，最后用 Open-Meteo 兜底）；坐标输入，支持十进制、度分秒、"北纬23度7分45秒"三种格式，解析规则见 `src/settings/coords.js`，要移植并配测试；区域选择 CN / OTHER。
- **数据源 API**：和风 Host + Key、测试连接、保存、清除；"其他平台"列表（`registry.publicInfo`）。
- **数据源面板**：选择地点、按预报时段切换，展示每个源的状态、权重和占比；用户权重；刷新间隔 10/15/30 分钟。
- **玻璃效果**滑块和"恢复默认"；**其他**：层级、锁定位置、鼠标穿透、开机自启、开始菜单和桌面快捷方式、导出/导入配置、打开数据文件夹、复制诊断信息。
- 配置恢复提示条（`recovered` 为 backup、defaults 或 unreadable 时）。
- 首次运行（没有任何配置）时自动打开设置。

### 4.7 配置与数据兼容（`src/config.js`、`src/core/fsx.js`）

文件：`%APPDATA%\glass-weather\config.json`、`config.json.bak`、`weather-cache.json`、`sources-cache.json`。

- **读**：读出错时，按错误分三类处理：
  - 文件不存在：首次运行；
  - IO 错误（被杀毒软件或索引占用）：最多重试 12 次，退避 100–400 ms；仍失败就标记"不可读"，**之后绝不写这个文件**，每 2 s 重试一次，最长 10 分钟，期间的修改先挂起，能读了再应用；
  - JSON 损坏：把原文件改名为 `config.json.corrupt-<毫秒时间戳>` 保留，然后读 `.bak`。
  - 允许文件开头带 UTF-8 BOM。
- **写**：
  - 原子写入：写临时文件 `config.json.tmp-<8位hex>` → fsync → rename；遇到 EPERM/EBUSY/EACCES 时退避重试，最多 8 次；跨卷失败时退回拷贝。
  - 写之前，如果现有文件是合法 JSON，先复制成 `.bak`。
  - 启动时清理残留的临时文件。
- **schemaVersion = 3**，迁移规则 1→2、2→3 照抄 `MIGRATIONS`。迁移前把原文件备份为 `config.json.v<旧版本>.bak`。
- **合并默认值**：顶层浅合并；`qweather`、`weights`、`glass`、`providers` 四个对象做一层深合并。默认值照抄 `DEFAULTS`。
- **未知字段原样保留**，不能丢（Electron 版可能还会读写同一个文件）。
- **窗口位置**：Electron 存的 `position` 是 DIP 坐标。原生版写到**新字段** `nativePosition: {x, y, dpi}`（物理像素），不覆盖 `position`；没有 `nativePosition` 时，用 `position` × 缩放比例换算一次。
- **和风 Key**：
  - 解密旧值：`keyEnc = "dpapi:" + base64(...)`，解码后的内容以 `v10` 开头，是 Chromium OSCrypt 格式：12 字节 nonce + 密文 + 16 字节 tag，算法 AES-256-GCM。
  - AES 密钥取自 `%APPDATA%\glass-weather\Local State` 里的 `os_crypt.encrypted_key`：base64 解码后去掉开头的 `DPAPI` 5 个字节，再用 `ProtectedData.Unprotect`（CurrentUser）解开。
  - 读到旧格式的 Key 后**不要改写**它，保证 Electron 版还能读。只有用户在原生版里重新保存 Key 时，才写新格式 `dpapi-u:` + base64(DPAPI CurrentUser)，并在 README 里说明：Electron 版读不了新格式的 Key。
  - 也要支持 `plain:` + base64。
- **导出/导入**：导出时去掉 Key 和 position；导入时校验经纬度、拒绝更高的 schemaVersion、迁移，并保留本机的 Key。
- **日志**：写 `%APPDATA%\glass-weather\native.log`，不和 Electron 的 `main.log` 混在一起，保留最近 1 MB。诊断信息里不能包含 Key、Host、坐标和地名。

### 4.8 天气引擎（`src/core/` → `GlassWeather.Core`）

- **基线**：提交 `3707553`（分支 `feat/weights-metar-native`），写进 `native/tools/golden/BASELINE`。开始前先运行 `git log --oneline -- src/core`：如果 `3707553` 之后 `src/core/` 又有新提交，就以最新的那个为基线，并在变更记录里注明。
- **逐文件移植**：`codes.js`、`http.js`、`fsx.js`、`geo/geocode.js`、`providers/*`（openmeteo、qweather、hko、nws、brightsky、metar、registry）、`fusion/fuse.js`、`fusion/priors.js`、`fusion/nowcast.js`、`service.js`。
- **priors.json**：**运行时直接读** `src/core/fusion/priors.json` 的同一份内容，打包时复制进安装目录。不要把数字抄进 C# 代码。
- **HTTP**：用 `HttpClient`（默认走系统代理），超时 10 s，超时的错误文案是"请求超时"。
- **调度**：常用地点每 `refreshMinutes` 分钟刷新，其他地点 60 分钟；失败 3 分钟后重试；切换到某个地点时，数据超过 15 分钟就刷新。
- **单个数据源失败时**：沿用它最近一次成功的数据，最长 6 小时；模型类的"当前值"从逐小时序列重新取。
- **缓存**：缓存文件格式和 Electron 版一致（双方可以互相读）。
- **时间**：全部用 Unix 毫秒（`long`）。日期按 `tzOffset` 换算成本地日期，**不要**用 `DateTime.Now` 的本机时区。
- **浮点**：用 `double`。排序、取中位数、`Math.Round` 的语义要和 JS 一致：JS 的 `Math.round` 是 0.5 向上取整，C# 默认是银行家舍入，要写 `Math.Floor(x + 0.5)`。

### 4.9 一致性测试（"融合结果与 Node 版一致"的定义）

1. `native/tools/golden/make-golden.js`：
   - 读取 `test/fixtures/*` 和测试里的人造输入；
   - 依次调用 Node 版的 parse、`fuse()`、`applyNowcast()`；
   - 把**输入和输出**都写成 `native/tests/golden/*.json`。
   - 至少覆盖：`test/fusion.test.js`、`test/providers.test.js` 里每个用例的输入；各数据源测试素材的解析结果；再加 10 组随机生成的多源输入（固定随机种子）。
2. C# 测试读取同样的输入，逐字段比较：数值误差 ≤ 1e-9；字符串、分类、状态、数组顺序完全一致。
3. `test/fusion.test.js`、`test/providers.test.js`、`test/config.test.js` 里的每一条断言都要移植成 xUnit 测试，通过数与 Node 版一致（目前 Node 版是 47 项）。
4. Node 版引擎以后再改时：重新生成标准答案 → C# 测试变红 → 跟着改。

---

## 5. 里程碑与验收

### M1　引擎移植（GlassWeather.Core）
- [x] BASELINE 写明了基线提交号；
- [x] 标准答案生成脚本可以重复运行，输出稳定；
- [x] `dotnet test` 全部通过：标准答案一致（1e-9），并且 Node 测试的每一条断言都有对应；
- [x] 小命令行 `GlassWeather.Core.Cli <lat> <lon> [--json]` 的输出与 `node tools/fuse-cli.js` 在同一时刻对比，字段一致（实时数据允许因请求时间不同而有差异，要记录对比结果）。

### M2　配置与数据兼容
- [x] `test/config.test.js` 的每一种场景都有 C# 测试：损坏、备份恢复、不可读不覆盖、迁移、导入导出、BOM、临时文件清理；
- [ ] 用**用户真实配置的拷贝**（复制到临时目录）测试：地点、权重、玻璃参数、和风 Key（能解出来，并且用它请求和风成功）全部读出；写回后，Electron 版读这份拷贝依然正常。

### M3　小组件外壳
- [ ] 由原型演进而来，第 3 节列出的"需要改掉的地方"全部改掉；
- [ ] 托盘、单实例与参数转发、热键、开机自启（隔离模式下不注册）、快捷方式、电源事件、explorer 重启、显示器热插拔、跨显卡的显示器；
- [ ] **Win+D 和"显示桌面"实测**：在桌面层级下，显示桌面时小组件可见、可点；切回窗口后回到桌面层；
- [ ] **多显示器且不同缩放下的拖动**：需要用户提供两块屏，或者用虚拟显示器验证，抓住的点不漂移；
- [ ] 显卡驱动重置（`dxcap -forcetdr` 或类似方法）之后能自动恢复。

### M4　卡片界面
- [ ] 第 4.1 节列出的全部元素和动画；
- [ ] **视觉对比**：
  - 用 Electron 的 `npx electron . --debug-snapshot --profile=<tmp>` 生成 `debug/compact.png`、`expanded.png`；
  - 原生版用相同的配置和缓存数据，以 `--shot` 输出同样两张图；
  - 两组并排放进 `native/tests/visual/`，元素位置偏差 ≤ 2px，字号和颜色一致；
  - 差异列成清单交给用户确认。

### M5　设置程序
- [ ] 第 4.6 节的功能全部可用；
- [ ] 保存后小组件即时生效（通过命名管道），并且只在地点、Host、Key、权重变化时才触发刷新；
- [ ] 坐标解析测试：移植 `coords.js` 的规则，用例不少于 15 个。

### M6　打包、交付、切换
- [ ] 安装包：每用户安装，不需要管理员权限；卸载时不删 `%APPDATA%\glass-weather`；安装包里带 priors.json；
- [ ] `native/README.md`：构建、运行、测试、目录结构、与 Electron 共存和切换的方法；
- [ ] e2e 交互测试：把 `tools/e2e` 的思路移植到 `native/tools/e2e`，覆盖 3 种层级 × 是否锁定 × 是否显示，外加 Win+D、长时间被遮挡、长时间隐藏；
- [x] **切换**：用户确认后，把开机自启和快捷方式指向原生版。Electron 版是否删除，由用户决定。

---

## 6. 质量要求

### 6.1 性能预算（必须实测并写进每个里程碑的报告）

| 场景 | 预算 |
|---|---|
| 背景静止、无交互 | CPU < 0.5% 单核，每秒 0 帧 |
| 背景一直在变（视频、游戏） | 默认上限 60 fps 时 ≤ 6% 单核；提供 30 fps 选项 |
| 拖动、展开动画 | 跟随显示器刷新率，每帧 CPU < 0.5 ms，不掉帧 |
| 悬停或点击到画面变化 | ≤ 1 帧 |
| 内存 | 工作集目标 < 60 MB，硬上限 100 MB（原型 75–90 MB：用 NativeAOT、裁剪、文字纹理缓存来压） |
| 冷启动到第一帧 | < 500 ms |
| 设置程序 | 关闭后进程退出，不常驻 |

### 6.2 代码要求

- 小组件进程里**不允许**：WPF、WinForms、WebView、任何"每隔 N 毫秒检查一下"的循环。第 4.3 节的 10ms 穿透定时器和第 4.4 节的 1 s 层级兜底，是仅有的两个例外；第 4.4 节由事件触发、有次数上限的短时复查（30 ms × 25 次）不算常驻轮询。
- UI 线程上任何一次处理都不能超过 8 ms。网络、文件 IO 和引擎计算都放到后台。
- 所有 COM 和 D3D 对象都要释放；设备丢失后要能重建。
- 新增 NuGet 依赖要在变更记录里说明理由。现在允许的：Vortice.*、xUnit、Microsoft.Windows.CsWin32（如果要用的话）。
- 注释写"为什么"，不写"做了什么"；踩过的坑要在对应代码旁边注明。

### 6.3 交付报告

每完成一个里程碑，在 `native/progress/Mx.md` 写：
- 做了什么；
- 测试命令和完整输出；
- 实测的性能数字；
- 和本文要求的偏差，以及原因；
- 还没做的事。

不允许只写"已完成"、不给证据。

---

## 7. 给验收人（Claude 或用户）的检查清单

- [ ] `git diff --stat` 只有 `native/` 下的改动；
- [ ] `dotnet build -c Release` 没有警告（spikes 目录除外），`dotnet test` 全部通过；
- [ ] 标准答案测试的基线提交号就是当前 `src/core/` 的版本，不是过期的；
- [ ] 抽查 3 处常数：果冻弹簧 k=220/c=15、吸附 10/18、色散 /2200×0.35；
- [ ] 拖动代码里没有轮询光标再 `SetWindowPos` 的循环；
- [ ] 小组件进程没有引用 WPF；
- [ ] 用真实配置的拷贝跑一次，地点和 Key 都在；
- [ ] 性能数字是在背景一直变化的条件下测的（开着视频或游戏）；
- [ ] 视觉对比图存在，并且差异已经列明。

---

## 8. 没有定论的问题（遇到时先问用户）

1. 背景重绘上限默认 60 还是 30？60 更跟手，30 更省电。建议默认 60，在设置里可选。
2. 切换到原生版后，Electron 版删不删？
3. 新格式的和风 Key 让 Electron 版读不了，用户能否接受？（切换之后可以接受；共存期间不要改写 Key）
4. Windows 10 的验证环境：虚拟机还是另一台电脑？

## 9. B 方案移植任务（2026-11-20，给 C# 会话）

Node 参考引擎已按 [plan-b-local.md](../docs/plan-b-local.md) 和 [backtest-2.md](../docs/backtest-2.md) 改完，对照数据 `native/tests/golden/weather.json` 已重新生成。**现在 C# 的对照测试会失败，这是预期的**，要按下面的清单把 C# 引擎追平。逐行对照 Node 的实现移植，不要自己重新设计。

| Node 文件 | 要移植的内容 |
|---|---|
| `src/core/fusion/priors.json` | schemaVersion 2：删掉 `assumedObs` 等字段；新增 `current.obsWeighting`、`current.obsModelCorr`、`bias` 段；`forecast.perSource.om_cma = 0` |
| `src/core/fusion/priors.js` | `obsToModelRatio`（带相关系数）、`OBS_WEIGHTING` |
| `src/core/fusion/fuse.js` | 没有 `region` 参数；只有带 `obs` 的源才算观测；`obsWeighting` 默认 `vote`，可以按次覆盖；温度权重乘 `lw` / `lwMax` / `lwMin`；报告里带 `bias` |
| `src/core/fusion/bias.js`（新） | 整个模块：状态是纯 JSON，可以一对一移植。测试照 `test/bias.test.js` 写一份 xUnit 版（偏差模块不在对照数据里，因为它的状态是可变的） |
| `src/core/providers/openmeteo.js` | `modelsFor(loc)` 不再需要区域参数（已进对照数据）；`fetchModels` 在 `loc.elev` 有值时带上 `elevation` |
| `src/core/providers/metar.js` | `nearbyStations` 的 `maxKm` / `limit` 参数；`history(ids, hours)` |
| `src/core/providers/qweather.js`、`geo/geocode.js` | 去掉区域判断和搜索结果里的 `region` |
| `src/core/service.js` | 分钟降水：有 Key 就请求，返回空则 30 天不再请求，报错则 1 天不再请求（`minutely-na.json`）。本地订正流程：200 km 内最近的机场；每 3 小时在机场位置抓一次各源预报；补抓机场报文；`record` → `update` → `prune` → 保存到 `%APPDATA%\glass-weather\bias\<ICAO>.json`；目录超过 20 MB 时按最久未用的删到 15 MB；`applyToSources` 之后再 `fuse`；`clearLearning()`。这一步任何错误都不能让刷新失败 |
| 设置界面（第 5 步） | 删掉区域下拉框和地点列表里的"大陆 / 其他"；数据源面板显示订正状态（`bias.status`：active / learning / none / off）和订正量、依据的机场、距离、样本数；"清除学习数据"按钮调用 `clearLearning` |

验收：`dotnet test` 全部通过（含新的对照数据）；旧配置里的 `region` 字段原样保留但不再读取；本地存储有上限；截图展示订正状态。

**状态（2026-11-20）：已移植完成**，见变更记录同日条目。

---

## 变更记录

| 日期 | 谁 | 改了什么 | 为什么 |
|---|---|---|---|
| 2026-11-19 | Claude | 初版 | — |
| 2026-11-19 | Claude | 写明引擎基线 `3707553` 和工作分支 `feat/weights-metar-native` | 权重训练的改动已提交 |
| 2026-11-20 | Codex | 移植天气引擎和配置层，保留已提交基线，标准答案额外核对工作区里的和风区域规则 | 当前 `src/core/` 最后提交仍是 `3707553`，可重复核对现用规则和权重。实测与差异见 M1 报告（已删除，见 `git show a8ac6f3^:native/progress/M1.md`） 和 M2 报告（已删除，见 `git show a8ac6f3^:native/progress/M2.md`） |
| 2026-11-20 | Codex | 测试项目使用 xUnit、VSTest 适配器及 Microsoft.NET.Test.Sdk。运行时使用系统 DPAPI | 用 `dotnet test` 执行一致性及配置验收，配置密钥沿用 Windows 当前用户保护 |
| 2026-11-20 | Codex | 接入 Win32 小组件、原版天气卡片布局和独立 WPF 设置程序，新增隔离预览和离屏截图 | 用户确认开始移植前端。构建、画面对照与未验证项见 M3 报告（已删除，见 `git show a8ac6f3^:native/progress/M3.md`）、M4 报告（已删除，见 `git show a8ac6f3^:native/progress/M4.md`）、M5 报告（已删除，见 `git show a8ac6f3^:native/progress/M5.md`） |
| 2026-11-20 | Codex | 原生设置通过配置文件变更通知生效，两个原生进程用写入锁合并配置修改 | 可与 Electron 文件兼容，避免原生窗口位置与设置同时保存覆盖不同字段。命令转发使用当前用户的命名管道。 |
| 2026-11-20 | Codex | 用户确认切换。把桌面、开始菜单和当前用户开机自启切到已部署的 Win32 小组件，并更新仓库启动入口 | 关闭 Electron 日常进程并避免重复自启。迁移、隔离验证及备份见 M6 报告（已删除，见 `git show a8ac6f3^:native/progress/M6.md`） |
| 2026-11-20 | Claude | 设置窗口按原版 `src/settings/*` 重写：`SettingsTheme.xaml/.cs`（CSS 变量、控件样式、Mica 背景）+ `SettingsWindow.cs`（文案逐字照抄，结构和交互对应 settings.html/js）；窗口 560×760；补回开机自启、开始菜单和桌面快捷方式开关 | 用户要求恢复原来那版。对照工具：`tools/settings-reference.cjs`（原版整页截图）、`tools/settings-shot`（WPF 整页截图） |
| 2026-11-20 | Claude | 小组件和 install.ps1 不再在打包应用（Claude 桌面版）环境里运行，而是通过 explorer.exe 重新启动 | 在 Claude 里启动的小组件把设置写进了 MSIX 私有副本，同时清理时删掉了真实目录里的 `Local State`；开机后真实配置只剩 2 个地点、和风 Key 解不开。已从私有副本恢复，见对话记录 |
| 2026-11-20 | Claude | 删除 Electron 版、原型、Electron 对照工具和阶段报告；着色器和图标移进 `src/GlassWeather.Widget`；`switch-to-native.ps1` 换成 `tools/install.ps1`；旧格式和风 Key 启动时自动转存为 `dpapi-u:`，不再依赖 Chromium 的 `Local State` | 用户要求只保留原生版、保持代码简洁 |
| 2026-11-20 | Claude | 小组件：卡片内容缓存成图层，只在内容或动画变化时重画；着色器每个进程只编译一次；渲染出错不再退出；忽略陌生的命令行参数；单实例管道启动时就开始监听；滚轮每格 100 px；位置检查改回 main.js 规则（启动和显示器变化时校验，展开时只调 Y）；菜单文案和顺序对齐 main.js，托盘加回"开机自启"；首次运行托盘提示；GC 改为非并发、ConserveMemory=7 | 审查结论见本次对话；同位置、同配置实测：CPU 7.3% → 4.3%，工作集 136 → 108 MB（仍超 100 MB 上限，下一步 NativeAOT） |
| 2026-11-20 | Claude | 新增第 9 节：B 方案的移植清单；Node 引擎和对照数据已按回测 #2 更新 | 用户要求按 plan-b-local.md 推进 |
| 2026-11-20 | Claude | B 方案移植到 C#（第 9 节逐项）：`FusionPriors` 读 schema 2（`obsWeighting`、`obsModelCorr`、`bias` 段）；`WeatherFusion` 去掉区域，只有带测站位置的源算观测，`vote`/`variance` 可按次覆盖，温度权重乘 `lw`/`lwMax`/`lwMin`，报告带 `bias`；新增 `Fusion/BiasCorrection.cs`（bias.js 一对一，状态 JSON 与 Node 同形）；Open-Meteo `Select(loc)` 无区域、机场点带 `elevation`；METAR `NearbyStationsAsync(maxKm, limit)` + `HistoryAsync`；和风、地名搜索去掉区域；`WeatherService` 加分钟降水 N/A 记忆（`minutely-na.json`，空 30 天 / 报错 1 天）和本地订正流程（`bias\<ICAO>.json`，20 MB 修到 15 MB，`ClearLearningAsync`，任何错误只记进 `errors`）；设置窗口删掉区域下拉框和"大陆/其他"，数据源每行显示订正状态、订正量、机场、距离、样本数，加"清除学习数据"；CLI 去掉 `--region` | 测试 124 项全过（原 100 项含 61 个对照场景 + `BiasTests` 17 项照 `test/bias.test.js` + `ServiceBiasTests` 7 项）。实网（北京，临时 profile）：学到 ZBAA 26.6 km，72 h 报文、78 条待评分预报，单站文件 8.5 KB。与 Node 的差异：①清除学习数据走配置字段 `biasClearedAt`（设置程序先删目录，小组件看到字段变化再清内存并刷新），因为两个进程之间没有现成的方法调用；②订正这一步用一个信号量串行，因为 C# 里多个地点会并行刷新、可能共用一个机场。截图（含一份用人造学习值演示"已生效"）在会话共享笔记目录 `plan-b-port-*.png` |
| 2026-11-20 | Claude | 本地订正两处安全措施（Node `4824c3e` 先改，C# 跟进）：每个学习键记最新样本的时间 `t`，超过 `bias.staleDays`（7 天）后订正量和成绩系数按 `memoryDays` 逐渐减弱；超出合理范围的实测不入库、也挡不住同一小时的正常报文，预报误差超过 `bias.maxErrorC`（15 °C）不学习。设置窗口"数据源"挪到第二节、"数据源 API"第三节 | 用户指出：长期没有新数据时旧订正会一直按原样生效（可能已换季），坏报文会把偏差带偏。两个数都是安全阈值，不是拟合出来的（priors `bias.safetyNote`）。对照数据只有表头变了（基线 `4824c3e`），C# 测试 128 项全过，Node 偏差测试 21 项全过 |
| 2026-11-20 | Claude | 逐小时降水概率的本地校准（回测 #3 第 9 节；Node `b2f0933` 先改，C# 跟进）：`PopCalibration.cs`（popcal.js 一对一）按"源 × 时效 × 概率档"学最近机场实际报降水的频率，按时间衰减（45 天）、n0 = 3、搬到用户地点乘 0.57、每档时效有闸门、7 天以内；`Metar.Wet` 按回测 #3 第 2 节判断每份报文是否有降水，历史报文全部保留（没有气温的也留着判断晴雨）；状态和气温订正存在同一个机场文件里；设置里每个源一行显示气温和降水概率两项订正 | 回测 #3：普通地点降水概率的 Brier 分数改进约 17%，没有一个大洲变差。日降水概率、卡片晴雨图标、融合规则都没改。`PopCalibration.cs` 和 `PopCalibrationTests.cs`、Node `test/popcal.test.js` 由 DeepSeek 按规格写、Claude 审阅；对照数据新增 31 个晴雨判断用例，C# 与 Node 一致 |
| 2026-11-21 | Claude | 本地成绩权重随样本数逐步生效（Node 先改，C# 跟进）：`lw = 1 + n/(n+n0)·freshness·(½ + ½·inv/mean − 1)`，n 是该源该档成绩自己的样本数，n0 沿用 `bias.n0` = 12 | 实际运行中，只有 1–2 次对比时和风在一个地点就拿到 47% 的气温权重。回测 #2 只验证了积累 45 天之后的成绩权重，没验证刚开始的阶段。现在 1 个样本只走 8% 的步子，12 个走一半。C# 146 项、Node 全部通过 |
| 2026-11-21 | Claude | 删除"普通窗口"层级（设置、右键菜单、托盘菜单、`--layer`）；Win+D 闪烁：除前台变化外，再监听最小化、cloak 和 z 序变化事件，事件后短时复查。新增 `tools/showdesktop-test.ps1`（隔离实例、按 Win+D、每约 2 ms 采样窗口状态） | 用户反馈：没有用途；桌面层级下 Win+D 时小组件消失约 1 秒再出现。原因：25H2 的显示桌面是动画，前台事件到达时窗口还在最小化，此时检查失败，只能等 1 s 兜底。实测（同一台机器）：旧版被桌面盖住约 840 ms；只加复查后约 30 ms；再加 z 序变化事件后桌面不再盖住小组件（30–40 ms 内直接置顶）。还原窗口后回到桌面层正常。C# 146 项通过 |
| 2026-11-21 | Claude | 地名搜索：结果按"名字和输入有多吻合"排序（`Geo/PlaceRanking.cs`，不看来源），Nominatim 和 Photon 合并查询，同一地点（300 m 内且名字互相包含）只留一条，每条结果标出类型（大学 / 小区 / 车站 / 行政区 …）；比较前繁体转简体（Windows `LCMapStringEx`） | 用户反馈搜具体地点不准。实测原因：和风的城市搜索按部分名字匹配，"北京大学"返回北京各区、"万科城市花园"返回日本的"…城市"，10 条全排在前面，OSM 找到的正确地点被挤到最后；另外 Photon 只在 Nominatim 没结果时才用，而 Nominatim 的域名在中国大陆被污染（解析到 Facebook 地址），不开代理的用户等于只剩和风。改后北京大学、清华附中、万科城市花园、广州塔、东京塔、台北101、Empire State Building 的第一条都是正确地点；搜"海淀"仍是行政区在前。测试 154 项通过（`SearchTests` 8 项由 DeepSeek 按规格写、Claude 审阅）。Node 的 `geo/geocode.js` 没改（产品不用它） |
| 2026-11-21 | Claude | 逐日天气图标：每个源的日类别从"当天最坏的一个小时"改为"白天 08–18 时天空等级的中位数"（有降水的小时照旧决定雨雪），`WeatherCodes.DailyCategory`，Open-Meteo、NWS、Bright Sky 都用（Node `7457c23` 先改） | 回测 #4（`docs/backtest-4.md`）：当天图标命中率 37% → 51%，提前 1–6 天高 10–14 个点，各大洲不变差。实况和逐小时的天空规则、晴雨规则都没改（回测 #4 判定不改）。NWS、Bright Sky 没有回测过，为了各源定义一致一起改。对照数据新增 1 个场景，C# 155 项通过 |
| 2026-11-21 | Claude | 晴雨判断（回测 #5，Node `3bf5e47` 先改）：逐小时要 50% 的权重说下雨才画雨，逐日要 70%；一个源当天降水总量 ≥ 0.2 mm 才算它"雨"（有 ≥ 20 个逐小时降水量时；否则照旧"任何一个小时下雨"）；实况仍用 40%（没检验）。模型的 51/53/55 代码显示为"小雨"而不是"毛毛雨"（用户选择，未经检验） | 回测 #5：卡片显示有雨的小时约是实际的 2 倍、雨天约 2 倍；改后逐小时 ETS +0.031，逐日 +0.113，各大洲不变差。真下雨时 87% 是雨、13% 是毛毛雨。C# 158 项通过，对照数据新增 `fuseCategory`、`fromWmo` 的记录 |
| 2026-11-21 | Claude | 卡片图标按类别表里的 `Icon` 字段取图（小雨 → rain、暴雨 → heavyRain、冻雨 → sleet、小雪/大雪/暴雪 → snow），不再用类别名本身 | 用户反馈"有降水概率的云没有雨的标志，有的一片云有的两片云"：这 6 个类别没有同名图，落到了"unknown"（一片云）。回测 #5 把模型的小量降水代码改成小雨之后，大部分雨的小时都是它。Electron 版也有同样的问题。离屏截图确认小雨显示为带雨滴的云 |
| 2026-11-22 | Claude | 卡片显示规则（用户选择）：逐小时和 7 日预报里，只要显示了降水概率（≥ 20%），图标就画雨；本来是降水类别的保留自己的图（大雨、雪等）。"现在"那一格和大图标不变。曾短暂改为显示"报雨的预报占比"（`rainShare`），用户要具体降水概率，已撤回（`71022ec`、`53fa5d3`） | 用户觉得"有降水概率却没有雨的图标"有歧义，宁可图标和概率一致。只改显示，融合出的类别和晴雨规则（回测 #5）不变。代价：画雨的次数会比实际下雨多（回测 #5 测过），用户接受 |
| 2026-11-29 | Claude | 本地订正（回测 #6，Node 先改，C# 跟进）：每个时长档记录档内每个小时、最新一次抓取为准；α = 1/(memoryDays × segmentHours)；闸门和成绩平均只算有权重的源；气温闸门门槛 48 → 24；评过分的预报立即清掉；状态版本 2（旧文件保留偏差表，闸门清零）；没有变化时不写状态文件。数据源面板的 `shares` 改为真正的气温权重（含成绩系数和离群剔除，按小时、按天平均），显示一位小数，权重为 0 的源显示"不参与" | 用户发现未来权重一直不变；检查 9 天的真实数据后发现只学到开机时段、闸门算进了不参与的源 |
| 2026-11-29 | Claude | 海拔（回测 #7，Node 先改，C# 跟进）：高差折扣 k = 0.25 · exp(−\|Δz\|/400 m)；海拔按坐标自动取得并存进结果（`elevation`），请求失败沿用上次的，未知就是未知（不再当成 0 m，`bias.status` = `height`）；机场没有登记高度时用地形数据；海拔只在后台用，设置里不显示也不能填 | 用户指出：产品不能要求用户确认海拔 |
| 2026-11-29 | Claude | 手动输入的坐标在中国大陆时自动从 GCJ-02 换算回真实位置（`Geo/MapOffset.cs`、`Geo/mainland.txt`，由 `tools/geo/mainland.py` 生成）；搜索结果和已保存的地点不动 | 国内地图（含谷歌街道图）的坐标都有几百米偏移，用户分不清来源；用户选择自动换算、不询问 |
| 2026-12-09 | Claude | 卡片：只因降水概率 ≥ 20% 而画的降水图标按温度选雨、雨夹雪或雪（逐小时看该小时气温，逐日看最高最低温的平均；≤ 0 °C 雪，< 2 °C 雨夹雪），"X 点前后可能有雨"也按该小时的降水类别或温度说雨、雨夹雪或雪 | 乌鲁木齐 −10 °C、降水概率 20% 的小时画成了雨滴 |
| 2026-12-10 | Claude | 天气预警（`Core/Alerts/`，设计见 `docs/alerts.md`）：读世界气象组织登记的各国官方 CAP 订阅源，按所在国家选源（`Geo/countries.txt`，`tools/geo/countries.py`），再按多边形、中国区县代码（`Geo/cn-counties.txt`，`tools/geo/cnzones.py` 生成）、整个香港、美国 NWS 按坐标查询四种方式判断是否覆盖该地点；处理更新和解除；结果写进每个地点的 `alerts`。卡片：有预警时展开面板最上面多一块"天气预警"，收起时地点名后面加色标；没有预警时不变。CLI 加 `--alerts` | 用户要求：预警放在温度下面、降水块上面，不依赖和风（收费，且没配置的用户用不了）；地震不做。**没有先改 Node 引擎**：预警不参与融合，没有对照数据可比（与地名搜索同理）。欧洲 MeteoAlarm、澳大利亚、日本等还没覆盖（`docs/alerts.md` 末尾） |
| 2026-12-10 | Claude | 设置界面与多语言（docs/settings-i18n.md）：设置窗口改为左侧导航分页并精简文案；界面支持 8 种语言（`Core/Text`：`Tr`、`Languages`、`Units`、`EngineText`，字符串表 `Text/strings/*.json`）；卡片、菜单、托盘不再写死中文，"与 Electron 版逐字一致"的要求从此作废；新增单位设置；引擎（Node 与 C#）在 `cat` 之外输出细分词 `detail`，`cat` 不变，对照数据已重新生成；预警按界面语言选 CAP 的原文版本，中国气象局类型在非中文界面翻译 | 重构设置界面并支持多语言与单位切换 |
| 2026-12-10 | Gemini | 地点搜索与多语言收尾：OSM 搜索加 4 s 超时、1.2 s 宽限与 5 分钟失效冷却；Nominatim 加 `namedetails=1` 实现跨语言排序/去重，且仅搜索添加且未改名的地点随界面语言切换名称；Open-Meteo 空结果按输入文字脚本回退重试；补全香港天文台 18 种预警信号翻译（`alert.type.hko.*`）；补上 `--lang=`、卡片无裁剪溢出检查（`overflows.txt`）、`StringsTests.NoUnusedKeys` 和 `strings/_context.json` | 解决搜索耗时与跨语言一致性，完成多语言文档列明的剩余验收项 |
| 2026-12-10 | Gemini | 地点搜索双网优化与 `install.ps1 -NoStart`：`PlaceSearch` 拆分 Nominatim 6 s / Photon 3 s 超时，区分城市搜索软冷却与硬失效冷却；`WeatherClient.SearchAsync` 并行起跑 Open-Meteo（350 ms 先行窗 + 1.8 s 宽限），Open-Meteo HTTP 200 无结果时不再误报断网；`OpenMeteo` 补充约 50 个世界主要城市中文别名表、按人口降序排列并在简体中文界面转简；`install.ps1` 增加 `-NoStart` | 兼顾大陆无代理直连（200 ms 级可用城市搜索）与代理/海外（保留 POI 与多语言名） |
| 2026-12-10 | Gemini | HTTP 瞬态容错与预警短冷却：`WeatherHttp` 与 `AlertHttp` 改用 `SocketsHttpHandler`（`ConnectTimeout` 5 s、`PooledConnectionLifetime` 2 min、单次 10 s 超时，对连接/读取异常、单次超时及 HTTP `408`/`500`/`502`/`503`/`504` 自动重试 1 次，不重试 `4xx`/`304`/调用方取消）；`AlertService` 将单条 CAP 文档瞬态失败冷却从 30 分钟缩短为 5 分钟，持久化错误（如 404/解析失败）维持 30 分钟。新增 `HttpResilienceTests`（4 项，总计 304/304 通过） | 应对大陆直连 CloudFront（`severeweather.wmo.int`）偶发建连卡死、长驻桌面组件切网/切代理复用死连接，以及单条预警偶发丢包被封半小时的问题。双网 A/B 实测：大陆无代理 CMA RSS 5 轮冷连从旧版 0/5（均卡满 15 s）提升为 1/5（7.3 s 成功，失败轮次快速回落至 ~10.25 s），5 城预报全源可用（北京 3.3 s、柏林 3.1 s、纽约 5.1 s、东京 1.7 s、香港 15.2 s 重试后 11/11 成功）；代理/海外 CMA RSS 3/3（129–268 ms）、4 城预警与 5 城预报（1.1–3.2 s）均无回归 |
| 2026-12-11 | Gemini | 免 Key 双源地名翻译链与全量翻译审计/防线：① `PlaceNames` 清洗 `;` 分号双语中文名（如 `纽约;紐約`），显示增加 `es`/`fr`/`de` → `en` 及 `zh-Hant` ↔ `zh-Hans` 离线回退；② `OpenMeteo` 保存 GeoNames `geoId`，跨脚本回退命中后按 `/v1/get?id=&language=` 补译界面语言并作为 `ResolvePlaceNamesAsync` 大陆直连免 Key 兜底；③ `RequestLanguage.Photon("es")` 回退 `"en"`，Photon 提取 `osmId` 并保留跨脚本首位命中别名，Nominatim 冷却时并行合并 Open-Meteo 译名，`PlaceRanking.Rank` 正分并列优先含当前界面语言/多语言表的条目；④ 坐标校验错误（13 条 `err.coord.*`）与剪贴板错误（`err.clipboard`）全面多语言化，修正 `fr.json`（`card.offline` 漏翻、`card.sources.spread.one` 单复数、菜单层级术语）、`es.json`（`untilDay` 缺 `de`、`wireIcing`/`nowcast.stops`/`clickThrough.hint`）与 `de.json`（`alert.type.freeze` 重名）；⑤ `StringsTests` 增加 `_context.json` 键集同步、`EngineText` 全量防中文泄漏、全 `WeatherCodes` 覆盖检查，并在 `native/AGENTS.md` 写入多语言扩展规范 | 解决西语等语言下地名缺译/被和风或 Photon 覆盖回中文的问题，彻底不依赖和风 API，并防止后续功能扩展漏翻。验证：C# 310/310（0 警告）、Node 96/96、golden `--check`、8 语言卡片预览 0 字节溢出，无 Key 双网实测（北京/上海/海淀区/清华大学/东京）在无代理和代理下西语地名全部正确 |
| 2026-12-11 | Gemini | 修复跨文字搜索排序反转（如简体中文搜 `Bangkok`/`Paris` 被印尼/美国同名小镇反超）：`OpenMeteo` 与 `QWeather` 跨脚本命中（如拉丁查询译成中文名 `曼谷`/`巴黎`）保留查询词作为 `Aliases`，同时清洗 Nominatim 地址描述里的 `/` `;` 双语项并转简 Open-Meteo 行政区名。新增 `SearchTests` 用例（311/311 通过） | 跨文字查询时大城市被翻译成目标文字导致与查询词零字符重叠、评分掉到 0，反被没有译名的小镇（评分 4.0）顶上第一。双网实测 12/12（中/日/韩界面搜 `Bangkok`/`Paris`/`London`/`Tokyo`）首位全准且地址栏不再出现 `泰国;泰國` |
| 2026-12-11 | Gemini | 8 语言 48 组跨语种矩阵收尾：`OpenMeteo` 对人口首位异拼外名（如西/法语搜 `London`→`Londres`、德语搜 `Tokyo`→`Tokio`）保留原查询词别名；`PlaceSearch.Photon` 仅对拉丁名写入 `Names[lang]` 并保护首位行政/城市译名；`WeatherClient` 在 OSM 无多语言 Nominatim 结果时总是合并 Open-Meteo 译名（修复 `en`/`de`/`fr` 无代理搜 `曼谷` 被云南 `曼谷布科山` 顶掉）。新增 `SearchTests`（312/312 通过） | 全 8 门语言 × 跨语种双网实测：代理/海外 24/24 全中，大陆无代理 23/24 首条全中（`en/de/fr/es` 搜 `曼谷` 全出 `Bangkok`、`de` 搜 `Tokyo` 出 `Tokio`、`es` 搜 `London` 出 `Londres`） |
| 2026-12-11 | Gemini | 收尾卡片最后 2 处翻译边角：`CardPainter` 无数据态 `lastError` 经 `EngineText.Error` 逐段去重翻译；`EngineText.Pollutant` 将和风空气质量首要污染物（`pm2p5`/`臭氧`/`细颗粒物` 等）统一规范为国际化学符号 `PM2.5`/`PM10`/`O₃`/`NO₂`/`SO₂`/`CO` | 消除非中文界面下首次离线报错和和风首要污染物透出中文的可能；`StringsTests` 补测（312/312 通过） |
| 2026-12-11 | Claude | 数据源页重排与三个 API 平台：Node 先加 `providers/owm.js`、`tomorrow.js`、`weatherapi.js`（提交 557bd60，对照数据 71 组），C# 跟进 `Providers/OpenWeatherMap.cs`、`Tomorrow.cs`、`WeatherApi.cs`；每个平台是一个类模型的预报源，只有用户存了 Key 才用，权重走 `P.forecast.default`，`priors.json` 未改；Key 按平台加密存在 `apiKeys.{owm,tio,wapi}`（导出和导入都去掉）；Tomorrow.io 每个地点最多 30 分钟请求一次（免费额度每小时 25 次），间隔内复用上次结果、从逐小时重算“现在”，也不参与机场学习。设置的数据源页：融合权重放最上，加“打开学习数据文件夹”；和风不再单独一块，与 OpenWeatherMap、Tomorrow.io、WeatherAPI.com 并列在“API 平台”里，每行有获取 Key 和价格链接，存好后只显示状态和测试/修改/移除，输入框只在添加或修改时出现；“当地平台”（官方、免 Key、覆盖范围内自动用）放在其下 | 用户要求：和风只是 API 选项之一，加入其他平台并给官网和定价链接；修掉存好 Key 后输入框还在、提示“已保存”的问题。验证：Node 全部通过，golden `--check`，C# 315/315，设置页 8 种语言截图，卡片 8 种语言 0 字节溢出 |
| 2026-12-11 | Claude | 数据源页收尾：移除 API Key 前用窗口内确认框（危险样式）；“权重倍率”只列在某个地点参与过、已配置 Key 或倍率已改过的源（还没有结果时全列）；截图工具加 `--edit=<qw|owm|tio|wapi>` 打开 Key 编辑区；小组件和设置窗口补地名前先在 `name-lookups/` 里占位（`Geo/PlaceNameClaims.cs`，2 分钟过期），同一地点同一语言不再两边各查一次；测试集合 `Tr` 改为不与其他测试并行（`LanguageCollection.cs`），修掉预警测试偶发读到别的界面语言 | 用户要求把设置页的遗留项全部做完。验证：C# 318/318 连跑 3 次，8 种语言设置截图与卡片 0 字节溢出 |
| 2026-12-11 | Claude | 素材授权核对：卡片小图标 pin、gear、refresh、chevron 原先改自 Feather（MIT）和 Material Icons（Apache-2.0），且未附许可声明，现已换成自己画的（`Assets/Icons.json`）；天气图标和程序图标确认为原创；字体只按名字引用系统字体，不分发。来源和规则写进 `docs/assets-licensing.md` | 用户要求开源前确认图标、字体没有版权问题。验证：卡片预览截图（4 个图标都经 D2D 渲染检查），C# 318/318 |
| 2026-12-11 | Claude | 新建 `design/`，集中界面规范和素材说明，由 Claude 维护：`assets-licensing.md`（从 `docs/` 移来）、`copy.md`（原 `docs/settings-i18n.md` 第 1 节）、`dialogs.md`（原第 4.1 节，原处留链接）、`foundations.md`（从代码整理出的字体、字号、颜色、圆角现行数值和待整理的不一致）、`icons.md`（图标文件、画法、修改步骤）、`tools/icon-sheet.py` 和 `images/` 预览图；`native/AGENTS.md` 加"界面设计"一节 | 用户要求把设计相关资料集中到 `design/` 文件夹，为开源做准备。只改文档和注释，代码行为不变 |
| 2026-12-11 | Claude | 字号、颜色、圆角收成固定档位：卡片 `Widget/Design.cs`（`CardType` 58/34 + 16/13/12/11/10，`Palette` 含全部颜色和温度、AQI、预警色阶，字号是 `TextSize` 类型，写数字编译不过）；右键菜单和设置窗口用 Windows 11 字号阶梯（`Core/Text/Typography.cs` 的 `FluentType` 12/14/20/28，设置窗口 `Settings/Design.cs` 的 `Ramp`、`Radii` 控件 4 / 卡片 8）；新增 `DesignTests` 拦截定义处以外的字号、颜色、圆角。规范见 `design/foundations.md` | 用户要求整理前端设计规范。验证：C# 320/320，卡片 8 种语言 0 溢出，设置窗口中文、德文 5 页和确认框截图前后对比 |
| 2026-12-11 | Gemini | 多语言字体统一优化（接续上条）：`Core/Text/Typography.cs` 新增 `UiFonts` 按字号映射 `Segoe UI Variable Small`（≤12）/ `Text`（13–19）/ `Display`（≥20，Win10 回退 `Segoe UI`），`Languages.cs` 为 8 种语言定义完整 CJK UI 回退链；小组件新增 `Widget/FontFallback.cs`（`IDWriteFontFallbackBuilder` 按假名/谚文/注音/汉字分域回退，混排汉字在首选字体缺字时整段切换避免同词混字，卡片与右键菜单共用）；卡片 10 px 顶部标签改 `Medium`（500）防 CJK 跳 700 糊字；设置窗口去掉 `TextFormattingMode.Display` 改用 `Ideal` 亚像素排版、补齐 `SmallFont` 与「关于」页 `DisplayFont`、语言下拉项按各自语种设 `Language`/`FontFamily`；`DesignTests` 新增字体名集中检查。同步更新 `design/foundations.md`、`design/assets-licensing.md` | 用户反馈其他语言字体显得廉价、风格不统一。验证：Release 构建 0 警告，C# 322/322、Node 全过，8 语言卡片 0 溢出、8 语言设置窗口与卡片 2× 前后截图确认拉丁字距、日韩繁中混排及繁中标题字重均改善 |
| 2026-12-12 | Claude | 卡片 7 日预报：最低温、最高温两列不再写死 22 / 30 px，改为按这 7 天里最宽的文字定宽（不小于原值），多出的宽度从温度条里扣 | 用户反馈乌鲁木齐的最低温显示成 `-1…`：`-13°` 约 30 px，放不进 22 px 的列。演示数据没有零下温度，溢出检查没覆盖到。验证：用真实天气缓存离屏截图 `-18°` 完整显示；C# 322/322，8 种语言预览 0 溢出（正常温度下布局不变） |
| 2026-12-12 | Claude | 字体检查后的修正：卡片上含汉字、假名或谚文的文字最小 11 px（`CardType.For`，原来 10 px 的指标名、详情说明、标签、降水概率）；中文、繁中、日文页脚「数据源（按权重）：」类文案改为不带括号的写法；日文 `card.detail.sun`、韩文 `card.air.usStandard` 缩短以放进 11 px；设置窗口数据源表格的说明行里，数字后的空格换成不换行空格 | 用户要求检查 Gemini 的字体方案。100% 缩放下 10 px 的中日韩字已经糊了（德文同字号清楚）；「）：」连用空出一大块；表格把 `14 km` 拆成两行。字体选择、光学档位、回退、字距都核对过，不改。验证：C# 322/322，8 种语言卡片 0 溢出，设置页中英截图 |
| 2026-12-12 | Claude | 卡片顶部地点名称 13 → 16 px（`CardType.Title`，SemiBold），定位图标 12 → 14 px；顶部改为地点名称、预警标签、数据源提示的顺序，数据源提示用剩下的空间（不足 40 px 不显示） | 用户要求地点名称调大、各语言风格统一：用已有的 `Title` 档，不加新字号。放大后原来排在预警前面的数据源提示会把预警标签挤掉，预警更重要，所以调换顺序。验证：C# 322/322，8 种语言卡片 0 溢出，8 种语言顶部截图预警都完整显示 |
| 2026-12-12 | Claude | 新建 `design/typography.md`：字体（光学版本、各语言汉字字体、混排）、字号（卡片、右键菜单、设置窗口）、字重、中日韩最小 11 px、字距、排版细节（数字和单位不拆行、数字前后空格、全角标点、放不下时的处理、顶部的排序）、渲染、检查；`foundations.md` 只留颜色、圆角、尺寸。索引、`docs/settings-i18n.md` 和代码注释的链接已改 | 用户要求把字体设计规范放进 `design/`。只改文档和注释，代码行为不变；C# 322/322 |
| 2026-12-12 | Claude | 「关于」页的数据来源：免 Key 的来源一直列出（新增 GeoNames，CC BY 4.0）；和风、OpenWeatherMap、Tomorrow.io、WeatherAPI.com 只在存了 Key 时列出，按各自条款的原文署名；列表在 `Render()` 里重建，Key 变化后自动更新。规则写进 `design/assets-licensing.md` 第 5 节 | 用户指出原来写死了和风、漏了另外三个平台。验证：C# 322/322；无 Key、只有和风、OpenWeatherMap + Tomorrow.io 三种配置的「关于」页截图 |
| 2026-12-12 | Claude | 卡片页脚的平台署名：这一页用到 Tomorrow.io 或 OpenWeatherMap 的数据时，展开后的页脚在数据源列表下各加一行「Powered by Tomorrow.io」「Weather data provided by OpenWeather」，可点击打开官网（`CardPainter.Attributions`、`PanelGeometry.Links`、`CardAction.Link`，悬停画下划线） | 两家条款要求署名在数据旁边或应用看得见的地方，Tomorrow.io 还要求点击打开官网；只在「关于」页署名不够。OpenWeatherMap 的标志还没放（官方素材和规则没查到）。验证：C# 322/322，8 种语言预览 0 溢出，用加了两个平台的天气缓存截图中、英、德页脚；悬停和点击没有实测 |
| 2026-12-12 | Claude | 空气质量：详情格子只写等级（去掉首要污染物和 `card.air.usStandard`、`card.aqi.separator` 两个键）；英、德、法、西、日、繁中的第 3 级和繁中第 4 级换成短说法；紧凑态「146 等级」放不下时只显示数字 | 用户发现格子底下的小字显示不全。演示数据 AQI 是 44，溢出检查没覆盖到；用 146/180/250/350 四档 × 8 种语言实测，原来第 3 级以上多数语言两处都被截断，改后 0 溢出（只剩法文、西文「· 9 sources ±2,6°」一处，原有问题，另外处理） |
| 2026-12-13 | Claude | 设置窗口「外观」页重排：每个玻璃参数单独一行（分组行、分隔线），名称 14 px 在左，数值右对齐、滑块固定 240 宽在右（`Ui.SliderSetting`）；「恢复默认」单独一行靠右。数据源页的权重倍率仍用紧凑的 `Ui.SliderRow`，两者共用 `SliderParts` | 用户反馈外观页拥挤：5 个滑块挤在一行里、行距 2 px、名称 12 px，和其他页面的一项一行不一致。验证：C# 322/322，中、英、德、日外观页截图 |
| 2026-12-13 | Claude | 设置窗口导航：蓝色选中条改成导航栏上方一根共用的条（`SettingsWindow.MoveIndicator`），切换页面时 300 ms 滑到新的一项，路上前端先走、条被拉长，到位缩回 16 px；系统关掉动画时直接跳。时长和比例在 `Design.cs` 的 `Motion`，规则写进 design/foundations.md 第 3a 节 | 用户要求切页时选中条迁移过去。验证：离屏逐帧采样了下移、上移和中途改目标三种情况，位置和长度连续、无跳变；首尾静态截图位置正确；C# 322/322 |
| 2026-12-13 | Claude | 选中条动效改成先快后慢：新文件 `SlidingIndicator.cs` 按帧驱动条的两端（前端立刻出发，后端晚 50 ms），曲线 cubic-bezier(0.2, 0.8, 0.2, 1)；导航竖条和标签页下划线（`Ui.Tabs`，原来是每个标签自己的下边框）都用它。各页面在窗口空闲时预先建好（`Page.IsBuilt`） | 用户反馈原来的缓入缓出不跟手，并要求左右切换的标签也这样动。验证：离屏逐帧采样导航上下移、中途改目标、标签左右移，均连续；地点页静态截图下划线位置正确；C# 322/322 |
| 2026-12-13 | Claude | 开关圆点滑动（`Ui.Toggle`，200 ms，`Motion.FastOutEase`）；数据源页时段标签只建一次，下划线能滑了；当地平台开关在列表重建时沿用原控件 | 用户确认选中条的效果，要求数据源页时段标签和开关也这样动。验证：离屏逐帧采样时段标签 0→2、开关开/关（保存触发重建期间不中断）；通用页静态截图开关位置正确；C# 322/322 |
| 2026-12-13 | Claude | 开关 200 → 250 ms（选中条保持 280 ms）；地点上移、下移加换位动效（重建前记位置，重建后各行从原处滑到新处，被移动的行用 `CardLifted` 不透明色抬起）；`SettingsWindow` 的 config.json 监视只在内容真的变了时才刷新页面（原来自己保存后约 200 ms 必定整页再刷一次） | 用户反馈开关稍快，地点行上下移没有动效。验证：离屏逐帧采样上移、下移两次换位，位置连续，被移动的行在上层；C# 322/322 |
| 2026-12-13 | Claude | 删除地点：行先淡出（150 ms），再收起高度（260 ms，晚 70 ms 开始），下面的行跟着上移；动画放完才保存，重建后各行已在原位，不跳 | 用户要求删除不要直接消失。验证：三个地点删中间一个，离屏逐帧采样高度、透明度、下一行位置连续；C# 322/322 |
| 2026-12-13 | Claude | 按钮改成 Windows 11 原生按钮的做法：模板三层底色（常态 / 悬停 / 按下），用 VisualStateManager 切换，状态间 83 ms 交叉淡化、按下瞬间生效，按下时文字 70%；边框换成底边更深的 `ButtonEdge` / `AccentEdge`；Tab 键焦点框 `ButtonFocus`；各样式用 `ButtonLook.HoverFill` / `PressedFill` 设底色（普通、次要、主按钮三套）。去掉了旧的 `Tag="fixed"` 悬停开关 | 用户问按钮是否廉价。原来按下无反馈、悬停把白底换成淡灰、主按钮无反应、无焦点框。验证：4 种按钮 × 常态 / 悬停 / 按下 / 禁用 / 焦点状态截图；通用页实际按钮截图；C# 322/322 |
| 2026-12-13 | Claude | 设置窗口整体打磨：Windows 11 细滚动条（覆盖在内容上，悬停变宽，主页面静止后淡出）；有 Mica 时用 WindowChrome 把背景延伸到标题栏，自绘图标和标题、系统按钮保留，最大化时收边；切页时新页面上浮 16 px 淡入；`Ui.Details` 改成折叠卡片（整行按钮、箭头翻转、高度展开）；链接悬停才有下划线；关于页加应用图标（icon.ico 作为资源嵌入设置程序）；`RowButton` 改为基于按钮模板，有悬停和按下效果 | 用户要求界面更精致；数据源页内容顺序按要求不动。验证：真实窗口截图确认标题栏和 Mica；离屏逐帧采样切页、展开收起；滚动条宽窄截图；C# 322/322 |
| 2026-12-13 | Claude | 设置窗口加浅色 / 深色 / 跟随系统（配置 `settingsTheme`，外观页「设置窗口」组，立刻生效，跟随系统时监听 Windows 切换）；深色改成中性层次。下拉框（三态底色、Fluent 箭头、列表下落淡入、选中项强调色竖条）、提示气泡、确认弹窗进出场、开关悬停 / 按下、输入框悬停 / 输入底色、Windows 11 滑块圆盘（权重倍率行距加大）。规则见 design/foundations.md 3.1、3.3、3.6、3.7 | 用户要求打磨剩余控件并加深色模式；滑块先出对比图，用户确认。验证：C# 322/322；深色、浅色各页离屏截图，权重倍率展开截图看行距 |
| 2026-12-14 | Claude | 天气现象补全。引擎（Node 先改并提交 dc07c45，对照数据基线改到它，再移植 C#）：NWS 文字、METAR、OpenWeatherMap、Bright Sky 报的龙卷、冰雹、烟、飑、火山灰、大风作为细分词 `detail` 挂在原类别下（原来被并进雷阵雨、霾、阴、多云或丢掉）；香港天文台 80–82、90–93 和和风 900/901（风、湿度、温度提示）不再算作晴或多云。卡片：「现在」融合风速 ≥ 6 级且天气晴到阴时显示「大风」；有专门图标的细分词和类别用自己的图标（`CardContent.Icon`）。新画 13 个天气图标（少云重画），8 种语言新增 6 个 `wx.*` 词 | 用户发现图标库没有大风，要求把被并掉的天气全部补上。验证：Node 全过、golden `--check`、C# 323/323；改了预览数据截卡片看「大风」和新图标，截完恢复 |
| 2026-12-21 | Claude | 发布：版本号只在 `native/Directory.Build.props` 设置；`tools/release.ps1` 打包自带运行时的 zip（win-x64，约 62 MB），`-Publish` 打标签并发 GitHub Release；设置窗口从 `settings/` 子文件夹移到小组件旁边（`Program.OpenSettings`、`GeneralPage.WidgetExe`、Widget.csproj 的复制目标随之改） | 用户要求下载即用、不另装 .NET。两个程序放在同一个文件夹才能共用一份运行时，否则要各带一份。程序没有代码签名，SmartScreen 会提示 |
| 2026-12-22 | Claude | 安装、更新、卸载（0.3.0）：Velopack 一键安装包（装到 `%LOCALAPPDATA%\GlassWeather`，无向导）和免安装 zip；小组件每天检查更新（配置 `autoUpdate`），后台下载后托盘通知，点通知打开「关于」，「更新并重启」；设置「通用」加卸载，系统「已安装的应用」的卸载项改指向同一个对话框（`--uninstall`），可选同时删除配置（默认保留，删除要二次确认）。小组件进程新增一个每天一次的定时器（检查更新），不是轮询；Velopack 的钩子在 `Main` 最前面。环境变量 `GLASSWEATHER_PROFILE`、`GLASSWEATHER_UPDATE_FEED` 只用于测试安装包。安装版启动时把指向别的副本（0.2.x 解压目录）的开机自启和快捷方式改指向自己，否则删掉旧文件夹后它们会失效 | 用户要求安装像普通软件一样一个 exe、检查到更新弹系统通知、两个卸载入口统一。没有代码签名（用户决定），SmartScreen 照旧提示。验证：C# 323/323；测试身份 `GlassWeatherTest` 在本机实装 0.3.0 → 自动发现并下载 0.3.1 → 托盘通知 → 点通知打开「关于」→ 应用更新后以 0.3.1 重启、卸载项仍指向对话框 → 从系统卸载项删除数据并卸载（目录、配置、注册表、快捷方式全部清除）→ 重装后从设置卸载并保留数据（配置保留）；用户自己的安装、配置和开机自启不受影响；自启和快捷方式的迁移只有单元测试（实测会改掉用户自己的自启） |
| 2026-12-22 | Claude | 内存调查，不改代码。0.2.1 隔离配置（`--profile`）冷启动 90 s，同机连测：私有工作集（任务管理器「内存」）60–76 MB，私有提交 132–150 MB，另占约 51 MB 显存；`--preview`（同样的玻璃，不跑天气引擎）约 34 MB。托管堆约 10 MB，前 90 s 没有发生过 GC。此前记的"150 MB"是总工作集，含共享的显卡驱动映像（NVIDIA 两个 DLL 就有约 190 MB）。试过的做法都在 ±8 MB 的波动之内，没有可测收益：关 TieredPGO、`DOTNET_GCgen0size=2MB`、ReadyToRun 发布 | 用户要求在不损功能的前提下精简内存。实测已在 6.1 的 100 MB 硬上限内，接近 60 MB 目标；剩下的大头是显卡驱动、.NET 运行时和 TLS/HTTP 栈，代码层面没有安全的精简点。README「轻量」写的是任务管理器的数字 |
| 2026-12-22 | Claude | README 截图：`design/tools/readme-shots.py` 生成曼谷、洛杉矶、斯图加特三张卡片图和一张数据源页，中英文各一套。另有三张动图（背景在动、拖动、展开）。为此给 `--shot` 加 `--film=<json>`（固定时间步逐帧渲染，`CardState.Clock` 只为它可替换）、 `--backdrop=<BMP>`（以图代替桌面，200% 渲染），`--preview` 优先读配置目录里的 `preview.json`，`settings-shot` 加 `--scale`；离屏截图混合底色时改为截断到 255（原来最亮的描边会溢出成杂色，只影响截图） | 用户要求 README 配图，并备好英文 README 用的一套。各城市的数据源组成按引擎实测填写，天气是演示数据。验证：C# 330/330，8 种语言预览 0 溢出，6 张卡片图 0 溢出 |
| 2026-12-22 | Claude | 0.3.1 稳定性：① 展开高度跟随屏幕可用高度（`CardState.OpenH`、`Core/Display/CardPlacement.cs`），展开上移和收起回原位由渲染线程每步通知、界面线程移动窗口；② 竖屏旋转（`ScreenRotation`，约定同微软 DXGIDesktopDuplication 示例）；找显示器改为按句柄，卡片中心在屏幕外时不再退回软件渲染；③ 抓屏失败按 0.25–2 s 退避，相同日志 10 分钟一条（`RepeatLog`）；④ 正在降水时改写「可能在几点停」（连续两小时干才算停），新增 `card.nowcast.easing` / `lasting`；⑤ 崩溃反馈，见 `native/README.md`「数据」一节 | 用户确认的 0.3.1 清单；卡片大小不做成选项、反馈后这一行消失且不重复提交，都是用户要求。验证：C# 345/345；真实窗口逐帧记录 6 组展开、收起；旋转四个方向逐像素一致，并做了去掉旋转就对不上的反例；占满系统抓屏名额 12 s 只写 1 行日志，释放后恢复；四种真实崩溃、任务管理器结束、正常退出共 7 组；8 种语言 0 溢出。未验证：真实竖屏显示器 |
| 2026-12-22 | Claude | 全天的雪量等级按累计量：`dailyCat` / `DailyCategory` 在每小时降水量够 20 个、最强降水是雪时，按下雪小时的合计定级（priors `precipCall.snowDayMm` = 2.5 / 5 / 10 mm）；雨不变 | 用户发现连续降雪时全天等级偏轻。回测 #8（docs/backtest-8.md）：雪的等级命中率 61.0 % → 73.5 %，三个大洲都显著变好；雨没有可靠改善，不改。对照数据 73 组，C# 346/346 |
| 2026-12-23 | Claude | 显示 / 隐藏快捷键可选（配置 `hotkey`，设置「通用」→「小组件」，「关于」页原来那行去掉）：Ctrl+Alt+W / G / H、Alt+Shift+W、无。选中时设置窗口先试着注册一次，被占用就提示并退回。崩溃反馈去掉「复制」，只留 GitHub | 用户要求。不提供 Ctrl+Alt+Q / E / M：Ctrl+Alt 在很多欧洲键盘上等于 AltGr，会挡住 @ € µ。验证：C# 347/347；用 `GLASSWEATHER_PROFILE` 起一个独立副本，在真实设置窗口里依次切换 5 项，逐次检查系统里哪些组合被占用；崩溃通知在 Windows 通知日志里有送达记录，点击后打开「关于」 |
| 2026-12-23 | Claude | 天气图标：新增小雨 `lightRain`（2 条线），中雨仍是 3 条；毛毛雨改为 5 条细短线；雪点半径 2.4 → 3（暴雪、雨夹雪 2.8） | 用户要求。7 日预报只有图标没有文字，原来小雨和中雨共用一个图标，分不出来。验证：深、浅背景各看 44 px 和 24 px；8 种语言截图 0 溢出；C# 347/347 |
| 2026-12-23 | Claude | 更新来源改为 `ReleaseSource`：不再用 GitHub API；GitHub 不通时版本文件走 jsDelivr 上的 `updates` 分支副本，更新包走副本里列出的镜像（目前还没有镜像）；失败后 6 小时重试；新增状态 `notDownloaded`。清理：删掉没有调用的 `StateFresh`、`WindText`、`PublicData`、`SetPositionAsync`、两个 user32 声明、5 条 `unit.wind.*` 字符串，以及 Node 端 `stateFresh`、`COMPASS_ZH` | 用户的网络里检查更新一直 403；用户要求 GitHub 被墙时也要考虑。直连实测：GitHub 更新包连不上，jsDelivr 能通。验证：本地模拟 6 种网络（被墙有 / 无镜像、限次后恢复、跳过版本、登录页加下载卡住、镜像内容被改），结果都对；跳版本后 418 个文件与正式包一致；C# 347/347 |
| 2026-12-23 | Claude | 天气通知（`Core/Notify/WeatherNotices.cs`，配置 `notify`，状态 `notices.json`，设置「通用」→「小组件」一个开关）：橙 / 红预警；有分钟级降水时 30 分钟内下雨；没有时未来 4 小时内概率 ≥ 70%。点通知，卡片展开并浮到最前 10 秒（`WidgetWindow.Peek`）。规则和依据见 `docs/notifications.md` | 用户要求；没有和风 Key 的用户也要有。验证：19 项规则测试，C# 366/366；用去掉夜间限制的临时副本实测了真实的美国洪水预警和基多的降雨通知，并模拟点击。实测发现融合后的逐小时没有降水量，原来的雨量条件永远不成立，已改为只看概率 |
| 2026-12-23 | Claude | 小组件启动时清掉进程的 AppUserModelID，exe 说明改为「Glass Weather」 | 通知顶部显示的是 `io.github.glassweather.widget`：Velopack 的快捷方式用另一个编号，Windows 找不到对应名称。独立小程序实测四种做法，只有不设编号时名称和图标总是对的 |
| 2026-12-23 | Claude | 12 小时制（`units.clock`，`Units.TimeText` / `HourText` / `HourShort`）；`auto` 单位跟随手动选的语言（`Units.Auto`）；逐小时列宽随文字加大；英文 README；版本 0.4.0 | 用户要求。规则见 docs/settings-i18n.md 5.7。8 种语言渲染检查过；法语、西语的风向和来源数仍有截断，早就有，和这次无关 |
| 2026-12-23 | Claude | 「今天」一行只算此刻到当地午夜（`Fusion/Today.cs`，参考 `src/core/fusion/today.js`，在本地订正之前执行，缓存里仍是原始数据）；分钟降水的强弱用逐小时代码的分界（`Nowcast`） | 雪上午停了，中午「今天」仍是大雪 99 %；雨也一样。回测 #10（docs/backtest-10.md）：四个时刻、六个大洲都显著变好，没有新参数。对照数据 76 组，C# 382/382 |
| 2026-12-23 | Claude | 本地学习不再把「没有一个有权重的来源提到降水」的小时从 0 % 往上修（`PopCalibration.ApplyToSources` / `popcal.js`）；投票规则不变 | 乌鲁木齐 25 小时里 16 个晴、阴的小时画成了雪。回测 #11（docs/backtest-11.md）：这种小时真有雨雪的只占 0.1 %，Brier 各大洲都没有变差。同时试了所有类别共用的「先种类、再取中间」投票，雷雨和雾变差，不采用。C# 384/384 |
| 2026-12-23 | Claude | 逐小时和 7 日预报的图标只看投票，去掉「概率 ≥ 20 % 就画雨雪」（`ForecastIcon`），取代 2026-11-22 的规则；概率仍从 20 % 起显示数字；版本 0.4.1 | 用户决定：不靠调门槛。2026-12-07 至 22 日、79 个机场的重放：逐小时有没有雨雪的正确率 86.7 % → 90.5 %，误报 13626 → 7808，漏报 1852 → 3210（docs/backtest-11.md C） |
| 2026-12-23 | Claude | 天气预警可以点开发布页面（`AlertService.PageOf`，`WeatherAlert.Web`，`alert-sources.json` 的 `page`）；预警区块悬停压下、点击有波纹（`CardState.Press` / `Ripple`，`Glass.hlsl` 的 `Pressed`，`CardPainter.DrawPressed`）；鼠标离开时若卡片已被别的窗口盖住，清除悬停状态 | 用户要求。规则见 docs/alerts.md 和 design/foundations.md 1.2。静止时画面与 0.4.1 逐像素一致；真实鼠标 15 项通过。版本 0.4.2 |
| 2026-12-28 | Claude | 删除 Node 参考引擎（`src/core/`、`test/`、`package.json`、`tools/fuse-cli.js`、`native/tools/golden/`），以后引擎只改 C#。`priors.json` 移到 `Core/Fusion/`，数据源样本移到 `native/tests/fixtures/`；对照数据保留，改由 `GoldenTests.UpdateGolden` 更新；补 `ProviderRequestTests`（Node 端 `providers-net` 的 3 项） | 用户决定：移植早已完成，每次改引擎要写两遍。算法没有改动，对照数据的 77 组结果不变。C# 389/389 |
| 2027-01-02 | LLLfish、Claude | 卡片不再从所有截图里排除：`WDA_EXCLUDEFROMCAPTURE` 换成 `WCA_EXCLUDED_FROM_DDA`（`SetWindowCompositionAttribute`，未公开接口），只排除出 DXGI 桌面复制；设置失败时退回原来的标记。删掉「关于」页的截图说明和 `GW_DEBUG_NO_EXCLUDE` | NVIDIA App 遇到 `WDA_EXCLUDEFROMCAPTURE` 的窗口会拒绝录制桌面（issue 1）。新标记由 LLLfish 在 PR 2 里找到；PR 原来还带录制时自动隐藏，实测卡片显示着也能录，用户决定只留新标记、不加开关。代价：共享屏幕时会看到卡片；用桌面复制的录屏软件仍拍不到它。验证（Windows 11 26300，RTX 4070 SUPER）：旧标记被 NVIDIA App 拒绝，新标记正常录制，录像里有卡片；同一静止背景下玻璃与旧版逐像素相同；GDI 截图里旧版没有卡片、新版有；重绘次数与旧版相同。C# 389/389。Windows 10 未测 |
| 2027-01-02 | Claude | 修复空闲时一直重绘：① 脏矩形碰到卡片区域时，用 GPU 把新画面和已有拷贝逐像素比较（`PixelDifference`，`Glass.hlsl` 的 `PS_Differs` + 遮挡查询，没有阈值），真的不同才唤醒渲染；② 采集改用单独的 D3D 设备，桌面拷贝通过带键互斥的共享纹理交给渲染设备（`DesktopCapture`），采集设备丢失时重建整套图形；③ 补上两处以前被循环掩盖的唤醒问题：`WM_SETTINGCHANGE` 改变展开高度后唤醒，悬停透明度在唤醒之前设好 | 卡片自己的 `Present` 会产生新的一帧，于是约 59 次/秒地唤醒自己。只做 ① 时，静止背景下 60 次悬停有 40 次没有画面：`AcquireNextFrame` 锁着共用的设备；做了 ② 后 60 次全部正常（每次 85–89 帧）。实测（26300，RTX 4070 SUPER，2560×1440，279 Hz）：静止时重绘 58.9 → 0 次/秒，CPU 4.5 % → 约 0；每 250 ms 只改一个像素的一级颜色，31 次改动全部触发重绘；背后有移动画面时 447 次判断与 CPU 回读逐一核对，0 次错；拖动 278 fps，展开、悬停、波纹 239–264 fps，结束后都回到 0；收起、展开、"收起时下方画面变了再展开"的玻璃与修改前逐字节相同，`--backdrop` 离屏图（含三种旋转）也相同。拖动、悬停、波纹由测试代码直接驱动，没有用真实鼠标。背后一直在动时 CPU 5.2 % 和 5.6 %，修改前 5.3 %（按 CPU 周期计，交替测量）：采集设备关掉了驱动的工作线程，不关时是 7.5 %，超出 6 % 的预算。采集设备丢失后的重建没有实测。合并时补上：共享拷贝创建到一半失败就全部释放，下一帧重建（原来会一直没有背景）；故意失败 5 次后画面恢复，与正常时逐像素相同。与截图改动合并后重测：静止 CPU 13.3 % → 0.4 %，收起、展开的画面与合并前逐像素相同，专用工作集 34 → 38 MB。`dotnet test` 389/389。版本 0.4.3 |
