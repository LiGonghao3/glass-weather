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
