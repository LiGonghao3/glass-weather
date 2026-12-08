# 原生重写：需求梳理与成熟方案调研

> **历史文档**：原生重写已于 2026-11-20 完成，这里是当时的需求梳理和方案选择。现状见 [docs/README.md](README.md)。

状态：讨论稿（2026-11-19）。**还没有写任何代码**，先把需求定下来，再决定怎么做。

---

## 1. 现有功能清单（从 Electron 版读出来的，作为"至少要做到"的基线）

| 方面 | 现在的行为 | 来源 |
|---|---|---|
| 外观 | 340 宽的圆角卡片（r=28），紧凑 176 高，展开 600 高；四周留 28px 画阴影 | `src/main.js` 布局常量 |
| 玻璃 | 实时抓取卡片背后的屏幕 → 模糊 → 边缘透镜折射、RGB 色散、高光、阴影；拖动时果冻形变；窗口用 `WDA_EXCLUDEFROMCAPTURE` 把自己排除在截图之外 | `src/renderer/glass.js`、SPEC.md |
| 交互 | 点击展开/收起；右上圆点或滚轮切换地点；拖动移动，靠近工作区边缘 18px 内吸附；位置锁定；右键菜单 | README「操作」 |
| 显示层级 | 在桌面上（默认，显示桌面时临时提到最上）／普通窗口／始终置顶（可开鼠标穿透，经过时淡出） | `src/desktop-layer.js`、`watchDesktopHost()` |
| 系统集成 | 托盘菜单、单实例（再次启动＝显示）、开机自启、`Ctrl+Alt+W`、命令行 `--layer= --reset-position --show --hide`、首次运行托盘提示、修复失效的快捷方式 | `src/main.js` |
| 设置窗口 | 地点（搜索／经纬度含度分秒）、常用地点、数据源面板、和风 Host+Key 及测试、权重、导入导出、打开数据目录、复制诊断信息 | `src/settings/*` |
| 数据 | `%APPDATA%\glass-weather\config.json`：原子写入、滚动 `.bak`、损坏时改名保留并从备份恢复、读不到时不覆盖并重试、schema v3 迁移 | `src/config.js`、`src/core/fsx.js` |
| 天气引擎 | Open-Meteo 多模式 + 和风 + HKO/NWS/DWD；稳健融合（MAD 剔除离群、同族模型分票、陈旧数据降权）、分钟降水订正；缓存和失败沿用 | `src/core/` |

**一个兼容性坑（已在本机确认）**：和风 Key 存的是 `dpapi:` + Electron `safeStorage` 的密文，开头是 `v10`，也就是 Chromium 的 OSCrypt 格式：真正的 AES-GCM 密钥放在 `Local State` 文件里，那个密钥再用 DPAPI 加密。C# 版要读旧 Key，就得先从 `Local State` 解出 AES 密钥，再用它解 `v10` 密文。没有这一步，用户就得重新输入 Key。

---

## 2. 成熟软件是怎么做的

### 2.1 Rainmeter（最接近我们的场景：可点、可拖的桌面小组件；C++ 开源）

读的是 `Library/Skin.cpp` 和 `Library/System.cpp`（master 分支）。

- **窗口**：`WS_POPUP` + `WS_EX_LAYERED | WS_EX_TOOLWINDOW`，没有父窗口，也没有 owner。用 Direct2D 画到离屏位图，再用 `UpdateLayeredWindow(ULW_ALPHA)` 按像素 alpha 提交。透明像素天然点不到，不需要轮询鼠标位置来决定能不能点。
- **拖动（关键）**：Rainmeter 自己**不**写拖动循环。
  - `WM_NCHITTEST` 在可拖区域返回 `HTCAPTION`，交给系统自带的"移动窗口"模态循环（`SC_MOVE`）。
  - 吸附和"不出屏幕"都放在 `WM_WINDOWPOSCHANGING` 里改 `x/y`：吸附距离 10px，按 DPI 缩放；吸附到工作区和其他皮肤；按住 Ctrl/Shift 时不吸附。
  - 点击和拖动的区分：进入 `WM_ENTERSIZEMOVE` 才算拖动；没拖动就补发一个 `WM_NCLBUTTONUP`，让点击照常生效。
  - 拖动期间临时打开"拖动时显示窗口内容"，结束后恢复。
  - 拖完会把窗口从显示器边界往里挪 2px，避免跨显示器时 DPI 换算选错显示器。
- **"在桌面上"层级**：
  - 用 `SetWindowPos(HWND_BOTTOM)` 或插到隐藏的 helper 窗口后面。
  - 在 `WM_WINDOWPOSCHANGING` 里强制 `SWP_NOZORDER`，别人改不动它的层级。
  - "显示桌面"的检测是 `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` 加 250ms 定时器（显示桌面期间改成 100ms）。检测到后把皮肤插到最后一个置顶窗口后面。
  - 专门处理了 Windows 11 24H2 的新桌面结构：用 `user32!GetCurrentMonitorTopologyId` 是否存在来判断是否 24H2+，在新结构里图标宿主是 `Progman` 本身。
- **鼠标穿透／悬停**：
  - 穿透是动态加减 `WS_EX_TRANSPARENT`，按住修饰键时可以抓住穿透中的皮肤。
  - 悬停用 `TrackMouseEvent(TME_LEAVE)`，另有 500ms 轮询兜底。
  - 淡入淡出用 10ms 定时器调整整体透明度。
- **DPI**：位置存成与 DPI 无关的"虚拟坐标"，运行时换算成物理坐标；每个窗口跟踪自己所在显示器的 DPI。
- **健壮性**：处理了睡眠/唤醒、会话切换、工作区变化、显示器变化，每次都重新取 `GetShellWindow()`，所以 explorer 重启后能自愈。

### 2.2 Wallpaper Engine / Lively（动态壁纸：在图标**下面**，本身不可点）

- **本机实测**（Windows 25H2）：`Progman` 下面依次是 `SHELLDLL_DefView`（图标）和一个子窗口 `WorkerW`，Wallpaper Engine 的 `WPEVideoWallpaper` 挂在这个 `WorkerW` 下面。也就是说，24H2 以后 `WorkerW` 从顶层窗口变成了 `Progman` 的子窗口。网上很多老教程（"给 Progman 发 0x052C 再找顶层 WorkerW"）在新系统上已经不适用。
- **技术栈**：Wallpaper Engine 是原生 DX11 渲染器，界面和网页壁纸用 CEF（安装目录里有 `libcef.dll`）。Lively 是 WinUI 3 + Windows App SDK，网页壁纸用 WebView2/CefSharp，视频用 mpv/vlc。
- **全屏时暂停**：Lively 判断"显示器被覆盖"的条件是有窗口最大化，或者覆盖了 ≥95% 屏幕，或者用 50px 网格算出未被覆盖的部分 ≤5%。候选窗口会排除隐藏、cloaked、工具窗口和不可激活的窗口。Wallpaper Engine 用按应用的规则来暂停。
- **对我们的意义**：壁纸方案（挂到 `WorkerW` 里）**不适合**小组件。挂进去以后窗口在图标下面，收不到鼠标，只能靠钩子转发输入，这正是 Wallpaper Engine 一直在打补丁的地方。小组件应该像 Rainmeter 那样，做一个**顶层窗口压在 z 序底部**。
- 没查到的：Lively 具体的挂载代码，以及它怎么转发鼠标（`InputUtil.cs` 还没读）。我们不走壁纸路线，所以不影响结论。

### 2.3 macOS 桌面小组件（"macOS 式交互"的出处）

- 直接拖到桌面任意位置，没有单独的"编辑模式"才能拖。在壁纸上按住 Control 点击 →「编辑小组件」是用来添加和删除的。
- 被窗口挡住时，点一下壁纸，所有窗口让开，小组件露出来。"变暗"选项有三种：自动（有窗口在前面时变成单色，桌面显示时恢复彩色）、始终、从不。
- 尺寸是固定的几档，在右键菜单里切换。
- Apple HIG 的小组件页面这次没能读到正文，网格吸附之类的细节没有核实。

### 2.4 Windows 11 小组件面板

只能在系统面板里显示（Adaptive Cards，有大/中/小三档，可点区域数量有上限），不能放到桌面上。可以借鉴它的版式规范（16px 边距、4px 网格），技术上没有可用的部分。

### 2.5 玻璃效果相关的系统能力（learn.microsoft.com）

- **系统亚克力**：`DwmSetWindowAttribute(DWMWA_SYSTEMBACKDROP_TYPE = DWMSBT_TRANSIENTWINDOW)`，需要 Windows 11 22621+。
  - 文档写明：**窗口失去激活时会变成纯色**，省电模式下也会变纯色。小组件本来就不抢焦点（不激活），所以系统亚克力在我们这里**多半一直是纯色**。这一点需要做个小原型实测。
  - 文档没有说明无边框（`WS_POPUP`）窗口和自定义圆角的情况。`DWMWA_WINDOW_CORNER_PREFERENCE` 只有"默认／圆／小圆"几档，给不了 28px 的圆角。
- **自绘玻璃**（现在的效果）：用 `Windows.Graphics.Capture` 按显示器截图，或者用 DXGI Desktop Duplication，再加 D3D11 着色器；窗口用 `WDA_EXCLUDEFROMCAPTURE`（Win10 2004+）把自己排除。C# 可以通过 Vortice/CsWinRT 完成，不需要 C++。
- **.NET 版本**：.NET 8 已经在 **2026-11-10 停止支持**，当前 LTS 是 **.NET 10**（支持到 2028-11）。本机只装了 .NET 8 运行时，**没装任何 SDK，也没装 VS 和 Windows SDK**。

---

## 3. 对照：Electron 版的拖动为什么不稳（推测，未逐项验证）

| 我们的做法 | Rainmeter 的做法 |
|---|---|
| 主进程每 8ms 读一次光标，再 `setBounds`，自己模拟一个移动循环 | 交给系统的 `SC_MOVE` 模态循环，系统负责跟随光标、捕获鼠标、松开 |
| 坐标用 DIP（逻辑像素）。跨不同缩放的显示器时，Electron 要做 DIP↔物理像素换算，窗口容易跳动或尺寸变化 | 拖动中直接用物理像素，DPI 只在吸附距离和存盘时换算；拖完挪离边界 2px |
| 点击还是拖动，要靠渲染进程和主进程之间的 IPC 加 400ms 兜底来判断，存在竞态 | 进入 `WM_ENTERSIZEMOVE` 才算拖动，判断全在一个窗口过程里完成 |
| 鼠标能不能点卡片，靠每 40ms 轮询光标和渲染进程上报的区域 | 按像素 alpha 命中测试，系统自动处理 |
| 几次"冻住"都是 Chromium 的问题（隐藏后收不到按键、遮挡跟踪） | 不存在这一层 |

结论：原生重写**确实能**从根上解决拖动问题，但前提是照 Rainmeter 的思路把拖动交给系统，不能把 Electron 的轮询循环原样翻译成 C#。

---

## 4. 我们怎么学（建议的学习方法）

1. **读源码，只读关键函数**：Rainmeter 的 `Skin::OnNcHitTest / OnSysCommand / OnEnterSizeMove / OnWindowPosChanging / ChangeZPos`，以及 `System::CheckDesktopState / GetDesktopIconsHostWindow`。这些就是我们要做的事情的标准答案。
2. **观察正在运行的软件**：用小脚本列出窗口层级、样式和 z 序（本文 2.2 的数据就是这样拿到的）。装上 Rainmeter 后，对照它在 Win+D、拖动、跨屏时窗口属性怎么变。
3. **按风险做小原型，每个只验证一件事，各自独立、几十到几百行**：
   - **原型 A：拖动**。`HTCAPTION` 加系统移动循环、吸附、点击和拖动的区分。在两块不同缩放的显示器之间来回拖，跑现有的 e2e 测试脚本。
   - **原型 B：桌面层级**。z 序压底、显示桌面时提起；在 25H2 上测 Win+D、点击壁纸、explorer 重启。
   - **原型 C：玻璃**。系统亚克力在不激活的窗口上是否真的变纯色；自绘方案（截图加着色器）的 CPU/GPU 占用。
   - **原型 D**（可以并行）：把融合引擎移植到 C#，用 Node 版生成"标准答案"文件逐项比对（金标准测试）。
4. 原型都过了，再定技术栈，开始正式重写。

---

## 5. 需要你拍板的问题

1. **玻璃效果**：保留现在的自绘液态玻璃（折射、色散、果冻；代价是要截屏，组件在截图里不可见，工作量大），还是改用系统亚克力（简单、省电，但只有模糊没有折射，而且可能因为窗口不激活一直是纯色）？
2. **拖动方式**：像 Rainmeter / macOS 那样随时按住直接拖（推荐），还是加一个"编辑模式"，进去以后才能拖？
3. **一张卡还是多张**：保持一张卡、内部切换城市，还是像 macOS / Rainmeter 那样每个城市一张独立的卡，可以分别摆放？
4. **系统范围**：只支持 Windows 11 22H2 及以上（系统亚克力和 24H2 桌面结构都按 Win11 做），还是也要照顾 Windows 10？
5. **三种显示层级**（桌面上／普通／置顶 + 穿透）都保留吗？
6. **开发环境**：可以安装 .NET 10 SDK 吗（winget，约 200MB）？目前只有运行时，没法编译。

---

## 6. 用户的回答（2026-11-19）和据此定下的方案

回答：
- 现在的玻璃有"先录屏再计算"的感觉，光标放上去有延迟、卡手。要实时、像 iOS 原生那样顺滑。
- 拖动手感和玻璃效果要和原版一致。
- 功能保持原样，只重写内核。要实时渲染、轻、占用低，并且有一定扩展性。
- Windows 10 顺手就支持；开发方式由我来定。

### 6.1 现在为什么"卡手"（已从代码和本机测量确认）

- **背景是一路视频流**：`getDisplayMedia` → `<video>` → 每帧上传成 WebGL 纹理。静止时只有 **15 fps**，拖动时才升到 60（`src/renderer/app.js` 的 `startCapture / setFps`），而且视频管线本身还有延迟。这就是"录屏感"的来源。
- **悬停靠轮询**：主进程每 40ms 读一次光标，再经 IPC 通知渲染进程。
- **本机实测**（空闲时）：4 个 electron 进程，工作集合计 **约 560 MB**，CPU 约 **单核 22%**（5 秒采样）。

### 6.2 能做到多"实时"（诚实的边界）

- iOS 的玻璃是在系统合成器内部算的，所以零延迟。Windows 不允许往 DWM 里塞自定义着色器。系统亚克力虽然在合成器里，但做不了折射和色散，窗口不激活时还会变纯色，所以达不到"和原版一致"。
- 能做到的最好效果：
  - **背景**：用 DXGI Desktop Duplication 直接拿 GPU 纹理，跟显示器刷新率同步，只在画面变化时才有新帧，延迟约 1 个刷新周期（60Hz 下 16ms，144Hz 下 7ms）。全程在 GPU 上，没有视频编解码，也没有 CPU 拷贝。
  - **悬停、展开、拖动、果冻**：全部在本进程按 vsync 驱动，零 IPC、零轮询，鼠标消息即时响应。
  - **待原型实测**：拖动过程中，玻璃里的背景会不会比窗口位置晚一帧（"游动"）。

### 6.3 技术方案

| 部分 | 选择 | 理由 |
|---|---|---|
| 语言／运行时 | C# / **.NET 10 LTS** | .NET 8 已停止支持 |
| 小组件窗口 | 纯 Win32 窗口，经 CsWin32 调用 | 不用 WPF/WinUI，最轻，也没有中间框架再来"吃"鼠标消息 |
| 渲染 | D3D11 + DirectComposition（预乘 alpha 交换链），文字和图标用 Direct2D/DirectWrite 画在同一块表面上；绑定库用 Vortice.Windows | GLSL 着色器几乎可以一比一翻成 HLSL，玻璃效果一致 |
| 背景采集 | DXGI Desktop Duplication；窗口设 `WDA_EXCLUDEFROMCAPTURE` | 没有黄色边框、不需要授权，Win8+ 都有；画面不变时零开销；被窗口完全挡住时停采 |
| 拖动 | 照 Rainmeter：`HTCAPTION` + 系统 `SC_MOVE` 循环，吸附放在 `WM_WINDOWPOSCHANGING`；用 `WM_MOVING` 的位置差算速度，驱动果冻和色散 | 系统负责光标捕获、多屏和 DPI，手感一致又稳 |
| 桌面层级 | 照 Rainmeter：顶层窗口压到 z 序底部 + `EVENT_SYSTEM_FOREGROUND` 钩子 + 低频兜底；兼容 24H2 前后两种桌面结构 | 不挂进 `WorkerW`，否则点不到 |
| 设置窗口 | 单独的 WPF 程序（.NET 10 Fluent 主题），按需启动，用命名管道和小组件通信 | 小组件进程里不加载 WPF，常驻占用低 |
| 天气引擎 | **移植成 C# 类库**（不用 Node 侧车） | Node 侧车要多一个约 80MB 的 node.exe 和一个常驻进程，和"轻"冲突；Node 自带的 fetch 还不走系统代理。引擎只有约 1400 行纯逻辑，好移植 |
| 一致性 | Node 版对测试素材和若干录制的完整响应生成标准答案 JSON，C# 测试逐字段比对（容差 1e-9） | 证明"行为一样" |
| 配置 | 同一个 `config.json`：原子写、`.bak`、损坏保留、读不到不覆盖、v1→v3 迁移全部照搬；旧和风 Key 通过 `Local State` → DPAPI → AES-GCM 解出来，新 Key 直接用 DPAPI | 现有地点和 Key 无缝带过来 |
| 扩展性 | 分层：Core（引擎，无 UI）／Shell（窗口、层级、托盘）／Render（玻璃和卡片控件）／Settings；数据源接口化；卡片内容由小型控件树描述 | 以后加新数据源或新卡片样式时，不用动窗口和渲染层 |
| 目标 | 空闲 CPU < 1%，工作集 < 60 MB（现在约 560 MB），悬停响应在 1 帧以内 | 原型阶段实测 |

### 6.4 Windows 10

D3D11、DirectComposition、Desktop Duplication、托盘、热键在 Win10 上都能用。`WDA_EXCLUDEFROMCAPTURE` 需要 Win10 2004 及以上，没有它玻璃会采到自己，所以 **最低支持 Win10 2004**。设置窗口在 Win10 上没有 Mica，用纯色。代价很小，所以做上；但本机是 Win11，Win10 需要找一台虚拟机或另一台电脑来验证。

### 6.5 开源情况和"要不要逆向"

| 软件 | 是否开源 | 怎么学 |
|---|---|---|
| Rainmeter | 开源，GPL-2.0，C++ | 直接读源码（已读关键部分，见 2.1） |
| Lively Wallpaper | 开源，GPL-3.0，C# | 按需读 |
| TranslucentTB（本机已装） | 开源，GPL-3.0，C++ | 系统合成效果相关，按需读 |
| Wallpaper Engine | 闭源商业软件 | 只做黑盒观察 |
| macOS / Windows 11 小组件 | 系统组件，闭源 | 看官方文档和实际行为 |

**不需要逆向。** 我们要的技术点都在开源的 Rainmeter 里。闭源软件用"黑盒观察"就够了：看窗口层级、样式、z 序，用 PresentMon 之类的工具测帧延迟。这样合法，也足够。反汇编 Wallpaper Engine 可能违反它的许可协议，而且它解决的是壁纸问题，和小组件不是一回事。另外，GPL 代码**只学思路、不复制代码**，否则我们的项目也得改用 GPL。

### 6.6 下一步：原型（各自独立，都放在 `native/spikes/`，不碰 Electron 版）

1. **玻璃**：Desktop Duplication + D3D11 + DirectComposition，把现有着色器一比一移植过来。测量空闲和视频背景下的 CPU/GPU 占用、背景延迟，以及拖动时会不会"游动"。
2. **拖动**：`HTCAPTION` + 系统移动循环 + 吸附 + 点击/拖动区分 + 果冻。在两块不同缩放的显示器间来回拖，跑 e2e 脚本。
3. **桌面层级**：Win+D、点击壁纸、explorer 重启、24H2 结构。
4. **引擎移植**加标准答案测试（可以和 1–3 并行）。

原型达标后，再拼成正式应用。

### 6.6.1 原型结果（2026-11-19，`native/spikes/GlassSpike/`，详见其中的 README）

- **玻璃（原型 1）通过**：着色器一比一移植，画面一致。
  - 占用：背景一直在变（游戏、视频壁纸）时，重绘上限 60 fps 约单核 5–6%，上限 30 fps 约 2–4%；Electron 版是 22%，而且只有 15 fps。
  - 延迟：背景变化到上屏 2–5 ms。
  - 内存：工作集 75–90 MB，**超过目标**，后续用 NativeAOT 和文字纹理缓存来压。
- **拖动（原型 2）通过**（本机单显示器）：按 Rainmeter 的做法交给系统移动循环。
  - 注意：带 `WS_EX_NOACTIVATE` 的窗口需要自己调用 `SC_MOVE`。
  - 点击和拖动区分正确；卡片外的区域可以点穿。
- **桌面层级（原型 3）部分通过**：
  - `HWND_BOTTOM` 会落在 Progman 正上方。"插到 Progman 上面那个窗口之后"在本机会被拒绝（错误 5）。
  - 25H2 显示桌面时，前台窗口不再是 Progman，所以改成按 z 序判断"桌面是否正在显示"。**这部分要等你实际按 Win+D 验证。**

### 6.7 引擎还在变（2026-11-19 收到权重训练会话的通知）

主工作区里 `src/core/` 有一批未提交的改动，约 250 行，再加上新的 `providers/metar.js`（149 行）：
- **priors.js**：
  - 预报：每个源一票，`om_best` 权重为 0。
  - 实况：按反方差加权。观测源的权重是 `W_models·σmean²/σo²`，其中 σo² 由距离、高差、观测时长决定；超过 180 分钟的观测丢弃。
- **fuse.js**：
  - 温度、湿度、风、气压分字段加权。
  - 观测温度按 Open-Meteo 的 `elevation` 做海拔订正。
  - 两个服务报同一站时平分一票。
  - 报告每行多了 `obs` 字段。
- **数据源**：新增 METAR（aviationweather.gov，60 km 内最近的机场）；HKO、NWS、Bright Sky 返回 `obs`，和风标记为 `observed: true`。
- **测试**：47 项，新素材是 `test/fixtures/metar-*.json`。设置页也有小改动。

对移植的影响：
- 引擎是**活靶子**。移植时锁定一个 Node 版本（以提交号为准），标准答案从这个版本生成。之后 Node 每改一次，C# 都要跟一次，标准答案测试负责发现两边不一致。
- **建议**：把 priors 里的可调参数（各源权重、s0、c、k、180 分钟上限等）挪进一个共享的 `priors.json`，两个引擎都读它。以后训练只改数据、不改代码，C# 就不用跟。这一步要改 Node 版的 priors.js，属于权重训练会话的范围，已经向它提议，由它决定。
- 原型 4（引擎移植）等这批改动提交后再开始，前三个原型不受影响。
- **更新（同日）**：权重训练会话已经采纳上面的建议。可调参数挪进了 `src/core/fusion/priors.json`（schemaVersion 1），`priors.js` 只负责读这个文件和保存公式，47 项测试通过；改动还没提交。C# 引擎直接读同一个 `priors.json`，公式照 `priors.js` 移植：
  - σmean² = var·(rho + (1−rho)/n)，n 是模型族的数量；
  - σo² = s0 + c·√d + (½·lapse·Δz)²（Δz 项只用于温度）+ k·ageMin；
  - 观测权重 = W_models·σmean²/σo²，没有模型时取 1/σo²；
  - 同一测站被两个服务同时报告时，两者平分一份权重。
