# GlassSpike：原生玻璃 + 拖动 + 桌面层级原型

这是用来验证技术路线的**原型**，不是正式应用：卡片上的数据是写死的，没有托盘和设置窗口。
它要回答三个问题：
- 玻璃效果能否一比一复刻，并且做到实时、低占用；
- 拖动能否交给系统，做到稳定；
- "在桌面上"这个层级在 Windows 25H2 上怎么实现。

## 构建和运行

需要 .NET 10 SDK（`winget install Microsoft.DotNet.SDK.10`）。

```bash
cd native/spikes/GlassSpike
dotnet build -c Release
bin/Release/net10.0-windows/GlassSpike.exe --layer=desktop
```

日志写在 exe 旁边的 `spike.log`，每 5 秒记录一次帧率、CPU、内存和延迟。右键卡片可以切换层级、锁定位置，或者退出。

| 参数 | 作用 |
|---|---|
| `--layer=desktop\|normal\|top` | 显示层级，默认 top |
| `--pos=x,y` | 窗口左上角位置（物理像素） |
| `--bg-fps=N` | 背景变化时最多每秒重绘 N 次，默认 60；`0` 表示不限 |
| `--no-bg-wake` | 背景变化时不重绘（只用于测量采集本身的开销） |
| `--no-exclude` | 不把窗口排除在截图之外（只用于截屏检查，玻璃会采到自己） |
| `--no-passthrough` | 卡片以外的区域不做鼠标穿透 |
| `--shot=路径.bmp` | 2 秒后把渲染结果存成 BMP |
| `--diag` | 记录鼠标消息、命中测试、层级变化 |
| `--exit-after=N` | N 秒后自动退出 |

## 结构

| 文件 | 内容 |
|---|---|
| `Shaders/Glass.hlsl` | `src/renderer/glass.js` 的 HLSL 移植：裁剪 → 横向模糊 → 纵向模糊 → 合成（折射、色散、高光、阴影） |
| `GlassRenderer.cs` | D3D11 + DirectComposition 交换链（预乘 alpha），文字用 Direct2D/DirectWrite 画在同一块后台缓冲上 |
| `DesktopCapture.cs` | DXGI Desktop Duplication，在后台线程运行：只把脏矩形从 GPU 拷到 GPU；只在窗口附近有变化时唤醒渲染；有帧率上限 |
| `CardState.cs` | 高度缓动、果冻弹簧、拖动速度，常数照抄 `app.js` |
| `WidgetWindow.cs` | 窗口、命中测试、系统拖动循环、吸附、点击/拖动区分、悬停、层级、右键菜单 |
| `Program.cs` | 入口、渲染线程（空闲时睡眠，动画时跟随 vsync）、统计 |

## 已验证（2026-11-19，本机：RTX 4070 SUPER，2560×1440@279Hz，Windows 25H2）

- **玻璃**：画面和原版一致（模糊、边缘折射、色散、高光描边、阴影、文字）。窗口确实被排除在桌面采集之外，不会采到自己。
- **占用**（卡片背后是一直在变的画面：游戏或视频壁纸）：
  - 背景重绘上限 60 fps：约**单核 5–6%**；
  - 上限 30 fps：约**单核 2–4%**；
  - 对照 Electron 版：约 22%，而且它只有 15 fps。
  - 每帧 CPU 耗时 0.3 ms，背景变化到上屏 2–5 ms，悬停到上屏 0.2–2 ms。
  - 背景不动时没有新帧，不会重绘。
- **拖动**：按住卡片 → 进入系统移动循环 → 松开，位置分毫不差。点击能展开和收起；按下后抖动 2 px 仍然算点击。
- **鼠标穿透**：卡片以外的区域会把点击交给下面的窗口。
- **桌面层级**：`HWND_BOTTOM` 会落在 Progman 的正上方。在这台机器上，按"插到 Progman 上面那个窗口之后"的写法，`SetWindowPos` 会被拒绝（错误 5）。

## 踩到的坑

- 窗口带 `WS_EX_NOACTIVATE` 时，`DefWindowProc` 不会因为 `WM_NCLBUTTONDOWN` 进入移动循环。所以改成自己调用 `SC_MOVE`，WPF 的 `DragMove()` 也是这么做的。
- 显示器是 279Hz 时，Desktop Duplication 每次刷新都会给一帧。必须限制取帧频率，DXGI 会把中间的脏矩形合并累积，不会丢。
- 25H2 上按 Win+D 显示桌面后，前台窗口是 `ForegroundStaging` / `XamlExplorerHostIslandWindow`，**不是** Progman/WorkerW。原版靠前台窗口类名来判断已经失效，现在改成按 z 序判断：从上往下数，第一个在屏幕上的非置顶窗口是 Progman，就说明桌面正在显示。

## 还没验证

- **真正按 Win+D 时的"临时提到最上层"**：逻辑已经写好，但测试要模拟按键，会打断正在使用的程序，所以没在本机跑。
- **跨不同 DPI 的显示器拖动**：本机只有一块显示器。逻辑已经写好，抓住的点按逻辑坐标保持在光标下。
- **内存**：工作集 75–90 MB，高于 60 MB 的目标。计划用 NativeAOT、裁剪，以及把文字缓存成纹理来降低。
- **Windows 10**。
