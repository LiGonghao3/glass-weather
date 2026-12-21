# 参与开发

## 构建和测试

需要 .NET 10 SDK；Node 参考引擎的测试需要 Node.js。

```powershell
dotnet build native/GlassWeather.sln -c Release
dotnet test native/GlassWeather.sln -c Release
powershell -ExecutionPolicy Bypass -File native/tools/install.ps1   # 安装 / 更新并重启小组件
npm test                                                             # Node 参考引擎（src/core）的测试
```

原生程序的结构、发布流程、调试参数见 [native/README.md](native/README.md)。

## 项目结构

- `native/`：原生程序（C# / .NET 10）。Win32 小组件、D3D11 玻璃、WPF 设置窗口、C# 天气引擎和测试。
- `src/core/`：天气引擎的 Node 版本，权重训练和 C# 引擎的对照测试都以它为准。
  - `providers/`：Open-Meteo、和风、香港天文台、NWS、DWD、METAR
  - `fusion/`：稳健融合、参数（`priors.json`，C# 版运行时直接读取）、本地偏差订正（`bias.js`）、降水概率校准（`popcal.js`）、分钟降水订正
- `test/`：Node 引擎测试和数据源样本。
- `design/`：界面规范和素材（字体、字号、颜色、图标、文案、弹窗、素材授权），先看[索引](design/README.md)。
- `docs/`：回测记录和调研，先看[索引](docs/README.md)。
- `tools/`：回测脚本（`backtest*`，每次回测的规则写在 `PREREG.md`）、测站研究（`stations/`）、大陆范围网格的生成（`geo/`）。

## 调试工具

- `node tools/fuse-cli.js <纬度> <经度> [--json]`：不启动界面，查看某个坐标的各源读数和融合结果（C# 版：`native/src/GlassWeather.Core.Cli`）。
- 小组件 `--snapshot`：让正在运行的实例把当前画面存成配置目录下的 `widget.bmp`（小组件不会出现在普通截图里）。
- `python tools/backtest.py`：回测 #1；之后的回测在 `tools/backtest2/` 到 `tools/backtest7/`，用法写在各自的文档开头。

## 注意事项

- 测试运行一律加 `--profile=<临时目录>`，不会碰真实配置，也不会改快捷方式、开机自启和全局热键。
- 会移动鼠标或按 Win+D 的测试，不要在全屏程序或游戏运行时跑。
- 用编码代理开发时的环境问题，见 [native/AGENTS.md](native/AGENTS.md)。
