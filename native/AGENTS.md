# AGENTS.md — native/（Glass Weather 原生重写）

本文件写给在 `native/` 下工作的编码代理（Codex 等）。开始之前**必读**：

1. `native/HANDOVER.md`：方案、规格、里程碑、验收标准。**以它为准。**
2. `native/spikes/GlassSpike/README.md`：原型实测和踩过的坑。
3. `docs/native-rewrite-research.md`：为什么选这条路线。

## 硬性规则

- 只改 `native/`。`src/`、`test/`、`tools/`、`docs/` 和根目录的 `.gitignore` 属于 Electron 版和权重训练，**不能改**。`src/core/fusion/priors.json` 只读。
- 工作区里有别人未提交的改动：不要 stash、reset、checkout 或切换分支；提交时只提交自己在 `native/` 下改的文件。
- 测试运行一律加 `--profile=<临时目录>`，不碰 `%APPDATA%\glass-weather` 里的真实数据、开机自启、快捷方式和热键。
- 会动鼠标、按 Win+D 或弹窗的测试：先告诉用户，用户在全屏程序或游戏里时不跑；每次按下鼠标前，先确认光标下面是被测窗口。
- 不在仓库里以 `workspace-write` 模式运行 DeepSeek Harness（dsh），它会让仓库里的 exe 全部崩溃。
- 小组件进程里不用 WPF、WinForms、WebView，不写轮询循环（HANDOVER 6.2 列出的两个例外除外）。拖动必须走系统移动循环（`SC_MOVE`）。
- 不复制 Rainmeter、Lively 的 GPL 代码。
- 和 Electron 版行为对齐时，**打开对应的 JS/CSS 源文件逐项对照**，常数和文案照抄，不凭记忆写。

## 常用命令

```bash
dotnet build native/spikes/GlassSpike -c Release      # 原型
dotnet test native/tests/GlassWeather.Core.Tests        # 引擎和配置测试（M1 之后才有）
node native/tools/golden/make-golden.js                 # 重新生成标准答案（M1 之后才有）
npm test                                                # Node 版测试，作为对照（只运行，不修改）
```

## 什么叫完成

一个里程碑要满足 HANDOVER 第 5 节的全部勾选项，并且在 `native/progress/Mx.md` 里附上：测试命令及完整输出、实测性能数字、与规格的偏差及原因。没有证据就不算完成。

不确定的地方（HANDOVER 第 8 节）先问用户，不要自己拍板。改动规格时，要在 HANDOVER 的「变更记录」里写清理由。
