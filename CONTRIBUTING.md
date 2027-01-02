# 参与开发

## 构建和测试

需要 .NET 10 SDK。

```powershell
dotnet build native/GlassWeather.sln -c Release
dotnet test native/GlassWeather.sln -c Release
powershell -ExecutionPolicy Bypass -File native/tools/install.ps1   # 安装 / 更新并重启小组件
```

原生程序的结构、发布流程、调试参数见 [native/README.md](native/README.md)。

## 项目结构

```
native/        程序（C# / .NET 10）：小组件、设置窗口、天气引擎、测试、打包和发布脚本
docs/          算法说明、回测记录和调研
design/        界面规范和素材
tools/         数据和研究脚本（Python），不参与构建
```

- `native/`：结构见 [native/README.md](native/README.md)。天气引擎在 `native/src/GlassWeather.Core/`：
  - `Providers/`：Open-Meteo、和风、香港天文台、NWS、DWD、METAR
  - `Fusion/`：稳健融合、参数（`priors.json`）、本地偏差订正（`BiasCorrection.cs`）、降水概率校准（`PopCalibration.cs`）、分钟降水订正
- `docs/`：先看[索引](docs/README.md)，第一节是现在的引擎一页看完。
- `design/`：字体、字号、颜色、图标、文案、弹窗、素材授权，先看[索引](design/README.md)。
- `tools/`
  - `backtest.py`、`backtest2/` 到 `backtest7/`：七次回测，规则写在各自的 `PREREG.md` 或对应文档开头；`priors.json` 的参数出自这里
  - `calibrate/`：实况观测的权重标定
  - `geo/`：生成程序里用的国家网格、中国县级区划网格、大陆范围和预警来源表
  - `stations/`：非机场测站的研究（[station-sources.md](docs/station-sources.md)，尚未用到产品里；回测 #7 用了其中的数据）
- 本地数据不进仓库：`debug/`（回测下载的数据和结果）、`tools/*/.cache/`（下载缓存）。

## 调试工具

- `dotnet run --project native/src/GlassWeather.Core.Cli -- <纬度> <经度> [--json]`：不启动界面，查看某个坐标的各源读数和融合结果。
- 小组件 `--snapshot`：让正在运行的实例把当前画面存成配置目录下的 `widget.bmp`。
- `python tools/backtest.py`：回测 #1；之后的回测在 `tools/backtest2/` 到 `tools/backtest7/`，用法写在各自的文档开头。

## 注意事项

- 测试运行一律加 `--profile=<临时目录>`，不会碰真实配置，也不会改快捷方式、开机自启和全局热键。
- 会移动鼠标或按 Win+D 的测试，不要在全屏程序或游戏运行时跑。
- 用编码代理开发时的环境问题，见 [native/AGENTS.md](native/AGENTS.md)。
