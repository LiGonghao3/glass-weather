# AGENTS.md — native/（Glass Weather 原生重写）

本文件写给在 `native/` 下工作的编码代理（Codex 等）。开始之前**必读**：

1. `native/README.md`：项目结构、构建、测试、安装。
2. `native/HANDOVER.md`：方案、规格、验收标准、踩过的坑（第 3 节）。**以它为准。**
3. `docs/native-rewrite-research.md`：为什么选这条路线。

Electron 版已经删除，原生版是唯一的版本。

## 硬性规则

- 引擎改动的顺序：先改 `src/core/`（Node 参考引擎）和 `test/` 并提交，再把 `native/tools/golden/BASELINE` 改成那个提交、重新生成对照数据，最后移植到 C#。`src/core/fusion/priors.json` 里的参数只按回测结果改（见 `docs/README.md`）。
- 工作区里有别人未提交的改动：不要 stash、reset、checkout 或切换分支；提交时只提交自己在 `native/` 下改的文件。
- 测试运行一律加 `--profile=<临时目录>`，不碰 `%APPDATA%\glass-weather` 里的真实数据、开机自启、快捷方式和热键。
- 会动鼠标、按 Win+D 或弹窗的测试：先告诉用户，用户在全屏程序或游戏里时不跑；每次按下鼠标前，先确认光标下面是被测窗口。
- 不在仓库里以 `workspace-write` 模式运行 DeepSeek Harness（dsh），它会让仓库里的 exe 全部崩溃。
- 小组件进程里不用 WPF、WinForms、WebView，不写轮询循环（HANDOVER 6.2 列出的两个例外除外）。拖动必须走系统移动循环（`SC_MOVE`）。
- 不复制 Rainmeter、Lively 的 GPL 代码。
- 要查 Electron 版原来的行为、常数或文案，用 `git show c30fc17:<路径>` 看原文件，不凭记忆写。

## 环境陷阱

- **Claude 桌面版是 MSIX 打包应用**：从它的命令行启动的进程写 `%APPDATA%` 时，写入会被重定向到 `%LOCALAPPDATA%\Packages\Claude_*\LocalCache\Roaming\` 下的私有副本，读的时候和真实目录合并；但**删除会直接作用到真实目录**。
  - 不要从代理命令行直接改、删 `%APPDATA%\glass-weather`。要看真实内容，用 `explorer.exe <脚本>` 启动一个脚本，它运行在打包环境之外。
  - 小组件发现自己运行在打包环境里时，会通过 `explorer.exe` 在外面重新启动自己；`native/tools/install.ps1` 也通过 `explorer.exe` 启动。
  - 2026-11-20 这个问题让真实配置丢过两个地点和和风 Key（已恢复）。
- 有些代理的沙箱会给工作目录加"低完整性"标签，之后目录里的程序会启动失败。恢复方法是删除这个标签，而不是改成"中"级别：在 UAC 关闭的系统上，任务栏以"高"级别运行，被降级的进程无法注册托盘图标。

## 界面设计

字体、字号、颜色、圆角、图标、文案、弹窗、交互、动效的规定都在 `design/`（先看 `design/README.md`）。**任何设计变动**都在同一个提交里更新对应页面，并在 `design/changes.md` 最上面加一条（2026-12-24 用户规定）；新素材按 `design/assets-licensing.md` 登记，不从图标库或别的应用复制。

## 多语言（i18n）扩展规范

界面和错误文案支持 8 种语言（`zh-Hans` / `zh-Hant` / `en` / `ja` / `ko` / `de` / `fr` / `es`，详见 `docs/settings-i18n.md`）。后续新增功能时必须遵守：

1. **禁止硬编码界面文案**：`GlassWeather.Settings` 与 `GlassWeather.Widget` 一律通过 `Tr.T(...)` / `Tr.Plural(...)` / `Tr.Maybe(...)` 取词（`StringsTests.InterfaceCodeHasNoChineseText` 会拦截硬编码中文）。
2. **8 份语言表与 `_context.json` 同步更新**：新增键必须同时写入 `native/src/GlassWeather.Core/Text/strings/{zh-Hans,zh-Hant,en,ja,ko,de,fr,es}.json` 及 `_context.json`（标明 UI 位置和占位符），并保持按键名排序。`StringsTests` 会强制校验键集一致、占位符一致、无多余未用键、`_context.json` 同步。
3. **引擎/校验错误统一经 `EngineText.Error(...)` 映射**：引擎内部保持中文错误信息以便与 Node 对照测试，但展示给用户前必须经 `EngineText.Error(...)` 映射为 `err.*` 字符串键，并在 `StringsTests.EngineTextCoversKnownErrorsWithoutLeakingChinese` 补测。
4. **卡片宽度与多语言溢出检查**：涉及卡片文案或布局改动时，用 `--preview --lang=<语言> --shot=<目录>` 跑 8 种语言截图并核对 `overflows.txt` 为空。

## 常用命令

```bash
dotnet build native/GlassWeather.sln -c Release
dotnet test native/GlassWeather.sln -c Release          # 引擎、配置、调度测试
node native/tools/golden/make-golden.js                 # Node 参考引擎变化后重新生成对照数据
npm test                                                # Node 参考引擎的测试（只运行，不修改）
powershell -ExecutionPolicy Bypass -File native/tools/install.ps1   # 安装并重启（会关掉用户正在用的小组件，先说）
```

## 什么叫完成

改动要附上：测试命令及完整输出、实测性能数字（HANDOVER 6.1 的预算）、与规格的偏差及原因。没有证据就不算完成。

不确定的地方（HANDOVER 第 8 节）先问用户，不要自己拍板。改动规格时，要在 HANDOVER 的「变更记录」里写清理由。
